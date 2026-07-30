using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Task = System.Threading.Tasks.Task;

namespace BreakpointSyncVs
{
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("Breakpoint Sync VS Exporter", "Exports Visual Studio debugger stop/restart state to JSON", "1.5")]
    [Guid(PackageGuidString)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.ShellInitialized_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class BreakpointSyncPackage : AsyncPackage
    {
        public const string PackageGuidString = "2b78d963-4f71-4146-95f7-e43c16ef1dfb";

        private DTE2 _dte;
        private DebuggerEvents _debuggerEvents;
        private CommandEvents _commandEvents;
        private Timer _timer;
        private string _lastFingerprint = string.Empty;
        private int _isExporting;

        // Monotonic lifecycle action sent to VS Code.
        // This is event-driven, not timer-driven, so VS Code can react once per stop/restart event.
        private long _vsCodeLifecycleActionSequence;
        private string _lastVsCodeLifecycleAction = "none";
        private string _lastVsCodeLifecycleEvent = null;
        private string _lastVsCodeLifecycleReason = null;
        private string _lastVsCodeLifecycleAtUtc = null;
        private DateTimeOffset _restartCommandObservedUntilUtc = DateTimeOffset.MinValue;
        private DateTimeOffset _lastRestartLifecycleRecordedAtUtc = DateTimeOffset.MinValue;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            _dte = await GetServiceAsync(typeof(DTE)) as DTE2;
            if (_dte == null)
            {
                ActivityLog.TryLogError("BreakpointSyncVs", "Could not get DTE service.");
                return;
            }

            try
            {
                // Important: keep this object in a field. Otherwise COM event subscriptions can be garbage-collected.
                _debuggerEvents = _dte.Events.DebuggerEvents;
                _debuggerEvents.OnEnterBreakMode += OnEnterBreakMode;
                _debuggerEvents.OnEnterRunMode += OnEnterRunMode;
                _debuggerEvents.OnEnterDesignMode += OnEnterDesignMode;

                // Debug.Restart is sometimes reported by the debugger event stream as a stop followed by a run.
                // Listening to command execution lets us mark the upcoming stop as part of a restart, so VS Code
                // does not stop its debugger before the restart signal arrives.
                _commandEvents = _dte.Events.CommandEvents;
                _commandEvents.BeforeExecute += OnCommandBeforeExecute;
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogError("BreakpointSyncVs", "Could not subscribe to debugger events: " + ex);
            }

            // Timer is only a fallback. State changes are normally exported immediately by debugger events.
            _timer = new Timer(_ =>
            {
                JoinableTaskFactory.RunAsync(async () => await ExportIfChangedAsync("timer"))
                    .FileAndForget("BreakpointSyncVs/ExportIfChanged");
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

            await ExportIfChangedAsync("initial");
            ActivityLog.TryLogInformation("BreakpointSyncVs", "Breakpoint Sync debugger stop-state exporter initialized.");
        }

        private void OnEnterBreakMode(dbgEventReason Reason, ref dbgExecutionAction ExecutionAction)
        {
            JoinableTaskFactory.RunAsync(async () => await ExportIfChangedAsync("OnEnterBreakMode: " + Reason))
                .FileAndForget("BreakpointSyncVs/OnEnterBreakMode");
        }

        private void OnEnterRunMode(dbgEventReason Reason)
        {
            // Visual Studio raises OnEnterRunMode for normal continue/go and sometimes for restart.
            // A restart may also have been detected earlier from the Debug.Restart command.
            if (IsRestartReason(Reason) || IsRestartCommandPending())
            {
                RecordRestartLifecycleAction("OnEnterRunMode", Reason.ToString());
            }

            JoinableTaskFactory.RunAsync(async () => await ExportIfChangedAsync("OnEnterRunMode: " + Reason))
                .FileAndForget("BreakpointSyncVs/OnEnterRunMode");
        }

        private void OnEnterDesignMode(dbgEventReason Reason)
        {
            // Restart in Visual Studio can look like DesignMode/stop followed by RunMode.
            // If the stop belongs to a restart, keep the exported lifecycle action as restart.
            if (IsRestartReason(Reason) || IsRestartCommandPending())
            {
                RecordRestartLifecycleAction("OnEnterDesignMode", Reason.ToString());
            }
            else
            {
                RecordVsCodeLifecycleAction("stop", "OnEnterDesignMode", Reason.ToString());
            }

            JoinableTaskFactory.RunAsync(async () => await ExportIfChangedAsync("OnEnterDesignMode: " + Reason))
                .FileAndForget("BreakpointSyncVs/OnEnterDesignMode");
        }

        private void OnCommandBeforeExecute(string Guid, int ID, object CustomIn, object CustomOut, ref bool CancelDefault)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var commandName = TryGetCommandName(Guid, ID);
            if (IsRestartCommand(commandName, Guid, ID))
            {
                // Do not export immediately here. Visual Studio restart often produces a transient design/stop
                // transition. This marker tells the next debugger transition to export restart instead of stop.
                _restartCommandObservedUntilUtc = DateTimeOffset.UtcNow.AddSeconds(8);
                ActivityLog.TryLogInformation("BreakpointSyncVs", "Debug restart command observed: " + (commandName ?? (Guid + ":" + ID)));
            }
        }

        private string TryGetCommandName(string commandGuid, int commandId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            try
            {
                var command = _dte?.Commands?.Item(commandGuid, commandId);
                return command?.Name;
            }
            catch
            {
                return null;
            }
        }

        private bool IsRestartCommandPending()
        {
            return DateTimeOffset.UtcNow <= _restartCommandObservedUntilUtc;
        }

        private static bool IsRestartCommand(string commandName, string commandGuid, int commandId)
        {
            // DTE command names are normally invariant, for example Debug.Restart, even on localized VS installs.
            return !string.IsNullOrWhiteSpace(commandName) &&
                   commandName.IndexOf("Restart", StringComparison.OrdinalIgnoreCase) >= 0 &&
                   commandName.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsRestartReason(dbgEventReason reason)
        {
            // Use string matching so the code remains robust across EnvDTE enum/version differences.
            return reason.ToString().IndexOf("Restart", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void RecordRestartLifecycleAction(string sourceEvent, string reason)
        {
            var now = DateTimeOffset.UtcNow;
            if ((now - _lastRestartLifecycleRecordedAtUtc).TotalMilliseconds < 3000)
            {
                ActivityLog.TryLogInformation("BreakpointSyncVs", "Suppressed duplicate restart lifecycle action from " + sourceEvent + ": " + reason);
                return;
            }

            _lastRestartLifecycleRecordedAtUtc = now;
            _restartCommandObservedUntilUtc = DateTimeOffset.MinValue;
            RecordVsCodeLifecycleAction("restart", sourceEvent, reason);
        }

        private void RecordVsCodeLifecycleAction(string action, string sourceEvent, string reason)
        {
            _lastVsCodeLifecycleAction = action;
            _lastVsCodeLifecycleEvent = sourceEvent;
            _lastVsCodeLifecycleReason = reason;
            _lastVsCodeLifecycleAtUtc = DateTimeOffset.UtcNow.ToString("o");
            Interlocked.Increment(ref _vsCodeLifecycleActionSequence);
        }

        private async Task ExportIfChangedAsync(string reason)
        {
            if (Interlocked.Exchange(ref _isExporting, 1) == 1)
                return;

            try
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync();

                if (_dte == null)
                    return;

                var debugState = ReadDebugState();
                var breakpoints = ReadSourceBreakpoints();

                var fingerprintSource = BuildFingerprint(debugState, breakpoints);
                var fingerprint = Sha256(fingerprintSource);

                if (fingerprint == _lastFingerprint)
                    return;

                var outputFile = ResolveOutputFile();
                var directory = Path.GetDirectoryName(outputFile);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var json = BuildJson(debugState, breakpoints);
                AtomicWrite(outputFile, json);
                _lastFingerprint = fingerprint;

                ActivityLog.TryLogInformation(
                    "BreakpointSyncVs",
                    "Exported debugger state to " + outputFile +
                    "; reason=" + reason +
                    "; stoppedAtBreakpoint=" + debugState.StoppedAtBreakpoint);
            }
            catch (Exception ex)
            {
                ActivityLog.TryLogError("BreakpointSyncVs", ex.ToString());
            }
            finally
            {
                Interlocked.Exchange(ref _isExporting, 0);
            }
        }

        private DebugStateDto ReadDebugState()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var state = new DebugStateDto
            {
                CurrentMode = "unknown",
                IsBreakMode = false,
                LastBreakReason = null,
                StoppedAtBreakpoint = false,
                LastHitBreakpoint = null,
                VsCodeAction = ReadVsCodeAction()
            };

            var debugger = _dte.Debugger;
            if (debugger == null)
                return state;

            try
            {
                var currentMode = debugger.CurrentMode;
                state.CurrentMode = currentMode.ToString();
                state.IsBreakMode = currentMode == dbgDebugMode.dbgBreakMode;
            }
            catch
            {
                state.CurrentMode = "unknown";
                state.IsBreakMode = false;
            }

            try
            {
                var lastBreakReason = debugger.LastBreakReason;
                state.LastBreakReason = lastBreakReason.ToString();
                state.StoppedAtBreakpoint = state.IsBreakMode && lastBreakReason == dbgEventReason.dbgEventReasonBreakpoint;
            }
            catch
            {
                state.LastBreakReason = null;
                state.StoppedAtBreakpoint = false;
            }

            if (state.StoppedAtBreakpoint)
            {
                try
                {
                    var lastHit = debugger.BreakpointLastHit;
                    state.LastHitBreakpoint = ToBreakpointDto(lastHit);
                }
                catch
                {
                    state.LastHitBreakpoint = null;
                }
            }

            // Keep lifecycle information independent from current debugger mode.
            // It represents the latest stop/restart event that VS Code may mirror.
            state.VsCodeAction = ReadVsCodeAction();

            return state;
        }

        private DebugLifecycleActionDto ReadVsCodeAction()
        {
            return new DebugLifecycleActionDto
            {
                Sequence = Interlocked.Read(ref _vsCodeLifecycleActionSequence),
                Action = string.IsNullOrWhiteSpace(_lastVsCodeLifecycleAction) ? "none" : _lastVsCodeLifecycleAction,
                SourceEvent = _lastVsCodeLifecycleEvent,
                Reason = _lastVsCodeLifecycleReason,
                AtUtc = _lastVsCodeLifecycleAtUtc
            };
        }

        private List<BreakpointDto> ReadSourceBreakpoints()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var result = new List<BreakpointDto>();
            var debugger = _dte.Debugger;
            if (debugger == null || debugger.Breakpoints == null)
                return result;

            foreach (Breakpoint bp in debugger.Breakpoints)
            {
                var dto = ToBreakpointDto(bp);
                if (dto != null)
                    result.Add(dto);
            }

            return result
                .OrderBy(x => x.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Line)
                .ThenBy(x => x.Column)
                .ToList();
        }

        private static BreakpointDto ToBreakpointDto(Breakpoint bp)
        {
            if (bp == null)
                return null;

            try
            {
                if (string.IsNullOrWhiteSpace(bp.File))
                    return null;

                if (bp.FileLine <= 0)
                    return null;

                return new BreakpointDto
                {
                    File = bp.File,
                    Line = bp.FileLine,
                    Column = bp.FileColumn <= 0 ? 1 : bp.FileColumn,
                    Enabled = bp.Enabled,
                    Condition = string.IsNullOrWhiteSpace(bp.Condition) ? null : bp.Condition,
                    Name = string.IsNullOrWhiteSpace(bp.Name) ? null : bp.Name
                };
            }
            catch
            {
                // Function breakpoints and engine-specific breakpoints may not expose source file information.
                return null;
            }
        }

        private static string ResolveOutputFile()
        {
            var value = Environment.GetEnvironmentVariable("BREAKPOINT_SYNC_FILE");

            if (string.IsNullOrWhiteSpace(value))
                value = Environment.GetEnvironmentVariable("BREAKPOINT_SYNC_FILE", EnvironmentVariableTarget.User);

            if (string.IsNullOrWhiteSpace(value))
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                value = Path.Combine(profile, "BreakpointSync", "breakpoints.json");
            }

            return Environment.ExpandEnvironmentVariables(value);
        }

        private static void AtomicWrite(string outputFile, string content)
        {
            var directory = Path.GetDirectoryName(outputFile);
            if (string.IsNullOrEmpty(directory))
                directory = Environment.CurrentDirectory;

            var tempFile = Path.Combine(directory, Path.GetFileName(outputFile) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(tempFile, content, new UTF8Encoding(false));

            try
            {
                if (File.Exists(outputFile))
                    File.Replace(tempFile, outputFile, null);
                else
                    File.Move(tempFile, outputFile);
            }
            catch
            {
                // Some VM shared folders do not support File.Replace. Fall back to delete + move.
                if (File.Exists(outputFile))
                    File.Delete(outputFile);
                File.Move(tempFile, outputFile);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempFile))
                        File.Delete(tempFile);
                }
                catch
                {
                    // best effort cleanup
                }
            }
        }

        private static string BuildFingerprint(DebugStateDto debugState, List<BreakpointDto> breakpoints)
        {
            var sb = new StringBuilder();
            sb.Append(debugState.CurrentMode).Append('|')
              .Append(debugState.IsBreakMode).Append('|')
              .Append(debugState.LastBreakReason ?? string.Empty).Append('|')
              .Append(debugState.StoppedAtBreakpoint).Append('|')
              .Append(debugState.VsCodeAction?.Sequence ?? 0).Append('|')
              .Append(debugState.VsCodeAction?.Action ?? string.Empty).Append('|')
              .Append(debugState.VsCodeAction?.SourceEvent ?? string.Empty).Append('|')
              .Append(debugState.VsCodeAction?.Reason ?? string.Empty).Append('|')
              .Append(debugState.VsCodeAction?.AtUtc ?? string.Empty).Append('|');

            if (debugState.LastHitBreakpoint != null)
            {
                AppendBreakpointFingerprint(sb, debugState.LastHitBreakpoint);
            }

            foreach (var bp in breakpoints)
            {
                sb.Append('\n');
                AppendBreakpointFingerprint(sb, bp);
            }

            return sb.ToString();
        }

        private static void AppendBreakpointFingerprint(StringBuilder sb, BreakpointDto b)
        {
            sb.Append(b.File).Append('|')
              .Append(b.Line).Append('|')
              .Append(b.Column).Append('|')
              .Append(b.Enabled).Append('|')
              .Append(b.Condition ?? string.Empty).Append('|')
              .Append(b.Name ?? string.Empty);
        }

        private static string Sha256(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? string.Empty));
                var sb = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static string BuildJson(DebugStateDto debugState, List<BreakpointDto> breakpoints)
        {
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"schemaVersion\": 3,");
            sb.AppendLine("  \"source\": \"visualstudio2022\",");
            sb.Append("  \"exportedAtUtc\": ");
            AppendJsonString(sb, DateTimeOffset.UtcNow.ToString("o"));
            sb.AppendLine(",");

            sb.AppendLine("  \"debugger\": {");
            sb.Append("    \"currentMode\": "); AppendJsonString(sb, debugState.CurrentMode); sb.AppendLine(",");
            sb.Append("    \"isBreakMode\": "); sb.Append(debugState.IsBreakMode ? "true" : "false"); sb.AppendLine(",");
            sb.Append("    \"lastBreakReason\": "); AppendNullableJsonString(sb, debugState.LastBreakReason); sb.AppendLine(",");
            sb.Append("    \"stoppedAtBreakpoint\": "); sb.Append(debugState.StoppedAtBreakpoint ? "true" : "false"); sb.AppendLine(",");
            sb.Append("    \"lastHitBreakpoint\": ");
            if (debugState.LastHitBreakpoint == null)
            {
                sb.AppendLine("null,");
            }
            else
            {
                AppendBreakpointObject(sb, debugState.LastHitBreakpoint, 4, false);
                sb.AppendLine(",");
            }

            sb.AppendLine("    \"vscodeAction\": {");
            AppendDebugLifecycleActionObject(sb, debugState.VsCodeAction, 6);
            sb.AppendLine();
            sb.AppendLine("    }");
            sb.AppendLine("  },");

            sb.AppendLine("  \"breakpoints\": [");
            for (var i = 0; i < breakpoints.Count; i++)
            {
                AppendBreakpointObject(sb, breakpoints[i], 4, true);
                if (i < breakpoints.Count - 1)
                    sb.Append(",");
                sb.AppendLine();
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static void AppendDebugLifecycleActionObject(StringBuilder sb, DebugLifecycleActionDto action, int indentSpaces)
        {
            var indent = new string(' ', indentSpaces);
            if (action == null)
            {
                action = new DebugLifecycleActionDto
                {
                    Sequence = 0,
                    Action = "none"
                };
            }

            sb.Append(indent).Append("\"sequence\": "); sb.Append(action.Sequence); sb.AppendLine(",");
            sb.Append(indent).Append("\"action\": "); AppendJsonString(sb, action.Action ?? "none"); sb.AppendLine(",");
            sb.Append(indent).Append("\"sourceEvent\": "); AppendNullableJsonString(sb, action.SourceEvent); sb.AppendLine(",");
            sb.Append(indent).Append("\"reason\": "); AppendNullableJsonString(sb, action.Reason); sb.AppendLine(",");
            sb.Append(indent).Append("\"atUtc\": "); AppendNullableJsonString(sb, action.AtUtc);
        }

        private static void AppendBreakpointObject(StringBuilder sb, BreakpointDto bp, int indentSpaces, bool leadingIndent)
        {
            var indent = new string(' ', indentSpaces);
            var inner = new string(' ', indentSpaces + 2);

            if (leadingIndent)
                sb.Append(indent);

            sb.AppendLine("{");
            sb.Append(inner).Append("\"file\": "); AppendJsonString(sb, bp.File); sb.AppendLine(",");
            sb.Append(inner).Append("\"line\": "); sb.Append(bp.Line); sb.AppendLine(",");
            sb.Append(inner).Append("\"column\": "); sb.Append(bp.Column); sb.AppendLine(",");
            sb.Append(inner).Append("\"enabled\": "); sb.Append(bp.Enabled ? "true" : "false"); sb.AppendLine(",");
            sb.Append(inner).Append("\"condition\": "); AppendNullableJsonString(sb, bp.Condition); sb.AppendLine(",");
            sb.Append(inner).Append("\"name\": "); AppendNullableJsonString(sb, bp.Name); sb.AppendLine();
            sb.Append(indent).Append("}");
        }

        private static void AppendNullableJsonString(StringBuilder sb, string value)
        {
            if (value == null)
                sb.Append("null");
            else
                AppendJsonString(sb, value);
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            if (value == null)
            {
                sb.Append("null");
                return;
            }

            sb.Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32)
                            sb.Append("\\u" + ((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    if (_debuggerEvents != null)
                    {
                        _debuggerEvents.OnEnterBreakMode -= OnEnterBreakMode;
                        _debuggerEvents.OnEnterRunMode -= OnEnterRunMode;
                        _debuggerEvents.OnEnterDesignMode -= OnEnterDesignMode;
                    }

                    if (_commandEvents != null)
                    {
                        _commandEvents.BeforeExecute -= OnCommandBeforeExecute;
                    }
                }
                catch
                {
                    // best effort unsubscribe
                }

                _debuggerEvents = null;
                _commandEvents = null;
                _timer?.Dispose();
                _timer = null;
            }

            base.Dispose(disposing);
        }

        private sealed class DebugStateDto
        {
            public string CurrentMode { get; set; }
            public bool IsBreakMode { get; set; }
            public string LastBreakReason { get; set; }
            public bool StoppedAtBreakpoint { get; set; }
            public BreakpointDto LastHitBreakpoint { get; set; }
            public DebugLifecycleActionDto VsCodeAction { get; set; }
        }

        private sealed class DebugLifecycleActionDto
        {
            public long Sequence { get; set; }
            public string Action { get; set; }
            public string SourceEvent { get; set; }
            public string Reason { get; set; }
            public string AtUtc { get; set; }
        }

        private sealed class BreakpointDto
        {
            public string File { get; set; }
            public int Line { get; set; }
            public int Column { get; set; }
            public bool Enabled { get; set; }
            public string Condition { get; set; }
            public string Name { get; set; }
        }
    }
}

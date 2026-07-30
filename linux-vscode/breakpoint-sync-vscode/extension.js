const vscode = require('vscode');
const fs = require('fs');
const path = require('path');

let watcher;
let debounceTimer;
let output;
let lastStatus = 'Not started';
let lastTarget;
let extensionContext;
let lastHandledLifecycleSequence = 0;
let pendingStopTimer;
let lastDebugSessionInfo;

function activate(context) {
  extensionContext = context;
  output = vscode.window.createOutputChannel('Breakpoint Sync');
  context.subscriptions.push(output);

  lastHandledLifecycleSequence = context.globalState.get('breakpointSync.lastHandledLifecycleSequence', 0);

  context.subscriptions.push(vscode.commands.registerCommand('breakpointSync.reload', async () => {
    await readAndSync('manual reload', { handleLifecycleActions: true });
  }));

  context.subscriptions.push(vscode.commands.registerCommand('breakpointSync.showStatus', async () => {
    vscode.window.showInformationMessage(`Breakpoint Sync: ${lastStatus}`);
    output.show(true);
  }));

  context.subscriptions.push(vscode.debug.onDidStartDebugSession(session => {
    rememberDebugSession(session);
  }));

  if (vscode.debug.activeDebugSession) {
    rememberDebugSession(vscode.debug.activeDebugSession);
  }

  context.subscriptions.push(vscode.workspace.onDidChangeConfiguration(event => {
    if (event.affectsConfiguration('breakpointSync.sharedFile')) {
      startWatcher(context);
    }
  }));

  startWatcher(context);
}

function deactivate() {
  if (watcher) {
    watcher.dispose();
    watcher = undefined;
  }

  if (debounceTimer) {
    clearTimeout(debounceTimer);
    debounceTimer = undefined;
  }

  cancelPendingStop();
}

function startWatcher(context) {
  if (watcher) {
    watcher.dispose();
    watcher = undefined;
  }

  const sharedFile = getSharedFile();
  if (!sharedFile) {
    setStatus('No shared file configured. Set breakpointSync.sharedFile.');
    return;
  }

  const directory = path.dirname(sharedFile);
  const basename = path.basename(sharedFile);
  const pattern = new vscode.RelativePattern(vscode.Uri.file(directory), basename);

  watcher = vscode.workspace.createFileSystemWatcher(pattern, false, false, false);
  context.subscriptions.push(watcher);

  watcher.onDidCreate(() => scheduleRead('file created', { handleLifecycleActions: true }), null, context.subscriptions);
  watcher.onDidChange(() => scheduleRead('file changed', { handleLifecycleActions: true }), null, context.subscriptions);
  watcher.onDidDelete(() => scheduleRead('file deleted', { handleLifecycleActions: true }), null, context.subscriptions);

  setStatus(`Watching ${sharedFile}`);

  // Initial read imports current breakpoint state, but it does not execute stale stop/restart actions.
  scheduleRead('initial read', { handleLifecycleActions: false });
}

function scheduleRead(reason, options = {}) {
  if (debounceTimer) {
    clearTimeout(debounceTimer);
  }

  debounceTimer = setTimeout(async () => {
    debounceTimer = undefined;
    await readAndSync(reason, options);
  }, 250);
}

async function readAndSync(reason, options = {}) {
  const sharedFile = getSharedFile();
  if (!sharedFile) {
    setStatus('No shared file configured.');
    return;
  }

  try {
    let snapshot;
    let shouldHaveHalYieldBreakpoint = false;
    let reportedCount = 0;
    let lifecycleAction = emptyLifecycleAction();

    if (fs.existsSync(sharedFile)) {
      const raw = await fs.promises.readFile(sharedFile, 'utf8');
      snapshot = JSON.parse(raw);
      const breakpoints = Array.isArray(snapshot.breakpoints) ? snapshot.breakpoints : [];
      const debuggerState = snapshot && snapshot.debugger ? snapshot.debugger : {};

      reportedCount = breakpoints.length;
      shouldHaveHalYieldBreakpoint = debuggerState.stoppedAtBreakpoint === true;
      lifecycleAction = readLifecycleAction(debuggerState);
    } else {
      setStatus(`${reason}: shared file does not exist, treating as no Visual Studio breakpoint stop`);
    }

    const actionWillBeHandled = shouldHandleLifecycleAction(lifecycleAction, options);

    if (!options.handleLifecycleActions && lifecycleAction.sequence > lastHandledLifecycleSequence) {
      await markLifecycleActionHandled(lifecycleAction.sequence);
      log(`Primed lifecycle action sequence ${lifecycleAction.sequence} on ${reason}; no stop/restart command executed.`);
    }

    if (shouldHaveHalYieldBreakpoint) {
      const result = await ensureHalYieldBreakpoint();
      setStatus(`${reason}: Visual Studio is stopped at a breakpoint; breakpoints=${reportedCount}; ${result}`);
    } else {
      const removed = await removeHalYieldBreakpoint();
      const shouldContinue = removed > 0 &&
        getConfig().get('continueAfterRemovingBreakpoint', true) &&
        !actionWillBeHandled;

      if (shouldContinue) {
        await continueDebugging();
        setStatus(`${reason}: Visual Studio is no longer stopped at a breakpoint; removed ${removed} hal_yield breakpoint(s), continued debugging`);
      } else if (removed > 0) {
        setStatus(`${reason}: Visual Studio is not stopped at a breakpoint; removed ${removed} hal_yield breakpoint(s)`);
      } else {
        setStatus(`${reason}: Visual Studio is not stopped at a breakpoint; breakpoints=${reportedCount}; no hal_yield breakpoint needed`);
      }
    }

    if (actionWillBeHandled) {
      await performLifecycleAction(lifecycleAction, reason);
    } else if (shouldIgnoreLifecycleAction(lifecycleAction, options)) {
      await markLifecycleActionHandled(lifecycleAction.sequence);
      log(`${reason}: ignored Visual Studio lifecycle action '${lifecycleAction.action}' because breakpointSync.debuggerLifecycleBehavior is doNothing.`);
    }
  } catch (error) {
    setStatus(`Failed to process shared breakpoint file: ${error.message || error}`);
  }
}

function shouldHandleLifecycleAction(lifecycleAction, options) {
  if (!options.handleLifecycleActions) {
    return false;
  }

  if (!lifecycleAction || lifecycleAction.sequence <= lastHandledLifecycleSequence) {
    return false;
  }

  const action = normalizeLifecycleAction(lifecycleAction.action);
  if (action !== 'stop' && action !== 'restart') {
    return false;
  }

  return getDebuggerLifecycleBehavior() === 'sync';
}

function shouldIgnoreLifecycleAction(lifecycleAction, options) {
  if (!options.handleLifecycleActions) {
    return false;
  }

  if (!lifecycleAction || lifecycleAction.sequence <= lastHandledLifecycleSequence) {
    return false;
  }

  const action = normalizeLifecycleAction(lifecycleAction.action);
  return (action === 'stop' || action === 'restart') && getDebuggerLifecycleBehavior() === 'doNothing';
}

async function performLifecycleAction(lifecycleAction, reason) {
  const action = normalizeLifecycleAction(lifecycleAction.action);

  if (action === 'restart') {
    cancelPendingStop();

    try {
      const result = await restartDebuggingRobustly();
      setStatus(`${reason}: mirrored Visual Studio debugger restart to VS Code; ${result}`);
    } catch (error) {
      log(`Lifecycle restart failed: ${error.message || error}`);
    } finally {
      await markLifecycleActionHandled(lifecycleAction.sequence);
    }

    return;
  }

  if (action === 'stop') {
    const delayMs = Math.max(0, Number(getConfig().get('debuggerStopGracePeriodMs', 1200)) || 0);
    cancelPendingStop();

    if (delayMs > 0) {
      setStatus(`${reason}: Visual Studio debugger stop received; waiting ${delayMs} ms in case it is part of a restart`);

      pendingStopTimer = setTimeout(async () => {
        pendingStopTimer = undefined;
        try {
          await vscode.commands.executeCommand('workbench.action.debug.stop');
          setStatus(`${reason}: mirrored Visual Studio debugger stop to VS Code`);
        } catch (error) {
          log(`Lifecycle stop failed: ${error.message || error}`);
        }
      }, delayMs);

      await markLifecycleActionHandled(lifecycleAction.sequence);
      return;
    }

    try {
      await vscode.commands.executeCommand('workbench.action.debug.stop');
      setStatus(`${reason}: mirrored Visual Studio debugger stop to VS Code`);
    } catch (error) {
      log(`Lifecycle stop failed: ${error.message || error}`);
    } finally {
      await markLifecycleActionHandled(lifecycleAction.sequence);
    }
  }
}

function cancelPendingStop() {
  if (pendingStopTimer) {
    clearTimeout(pendingStopTimer);
    pendingStopTimer = undefined;
    log('Cancelled pending VS Code debugger stop because a restart was detected.');
  }
}

function rememberDebugSession(session) {
  if (!session || !session.configuration) {
    return;
  }

  lastDebugSessionInfo = {
    workspaceFolder: session.workspaceFolder || (vscode.workspace.workspaceFolders && vscode.workspace.workspaceFolders[0]),
    configuration: JSON.parse(JSON.stringify(session.configuration))
  };

  log(`Remembered VS Code debug session '${session.name}'.`);
}

async function restartDebuggingRobustly() {
  const activeSession = vscode.debug.activeDebugSession;

  if (lastDebugSessionInfo && lastDebugSessionInfo.configuration) {
    if (activeSession) {
      try {
        await vscode.debug.stopDebugging(activeSession);
      } catch (error) {
        log(`Stopping active debug session before restart failed: ${error.message || error}`);
      }

      await sleep(350);
    }

    await vscode.debug.startDebugging(lastDebugSessionInfo.workspaceFolder, lastDebugSessionInfo.configuration);
    return 'stopped current session and started the last remembered debug configuration';
  }

  if (activeSession) {
    await vscode.commands.executeCommand('workbench.action.debug.restart');
    return 'sent VS Code restart command to active debug session';
  }

  await vscode.commands.executeCommand('workbench.action.debug.start');
  return 'no remembered session existed, so VS Code start command was sent';
}

function sleep(ms) {
  return new Promise(resolve => setTimeout(resolve, ms));
}

async function markLifecycleActionHandled(sequence) {
  if (!sequence || sequence <= lastHandledLifecycleSequence) {
    return;
  }

  lastHandledLifecycleSequence = sequence;
  if (extensionContext) {
    await extensionContext.globalState.update('breakpointSync.lastHandledLifecycleSequence', sequence);
  }
}

function readLifecycleAction(debuggerState) {
  const action = debuggerState && debuggerState.vscodeAction ? debuggerState.vscodeAction : {};
  return {
    sequence: Number(action.sequence) || 0,
    action: normalizeLifecycleAction(action.action),
    sourceEvent: typeof action.sourceEvent === 'string' ? action.sourceEvent : null,
    reason: typeof action.reason === 'string' ? action.reason : null,
    atUtc: typeof action.atUtc === 'string' ? action.atUtc : null
  };
}

function emptyLifecycleAction() {
  return {
    sequence: 0,
    action: 'none',
    sourceEvent: null,
    reason: null,
    atUtc: null
  };
}

function normalizeLifecycleAction(value) {
  const action = String(value || 'none').trim();
  if (action === 'stop' || action === 'restart') {
    return action;
  }

  return 'none';
}

function getDebuggerLifecycleBehavior() {
  const value = getConfig().get('debuggerLifecycleBehavior', 'sync');
  return value === 'doNothing' ? 'doNothing' : 'sync';
}

async function ensureHalYieldBreakpoint() {
  const target = await resolveTargetLocation();
  lastTarget = target;

  const existing = findBreakpointsAt(target.uri, target.line);
  if (existing.length > 0) {
    return `hal_yield breakpoint already exists at ${target.uri.fsPath}:${target.line + 1}`;
  }

  const position = new vscode.Position(target.line, target.character);
  const location = new vscode.Location(target.uri, position);
  vscode.debug.addBreakpoints([new vscode.SourceBreakpoint(location, true)]);

  log(`Added hal_yield breakpoint at ${target.uri.fsPath}:${target.line + 1}`);
  return `added hal_yield breakpoint at ${target.uri.fsPath}:${target.line + 1}`;
}

async function removeHalYieldBreakpoint() {
  const target = lastTarget || await tryResolveTargetLocation();
  if (!target) {
    log('Could not resolve hal_yield target while removing; nothing removed.');
    return 0;
  }

  const breakpoints = findBreakpointsAt(target.uri, target.line);
  if (breakpoints.length === 0) {
    return 0;
  }

  vscode.debug.removeBreakpoints(breakpoints);
  log(`Removed ${breakpoints.length} hal_yield breakpoint(s) at ${target.uri.fsPath}:${target.line + 1}`);
  return breakpoints.length;
}

async function continueDebugging() {
  try {
    await vscode.commands.executeCommand('workbench.action.debug.continue');
  } catch (error) {
    log(`Continue command failed or no debug session was paused: ${error.message || error}`);
  }
}

function findBreakpointsAt(uri, zeroBasedLine) {
  const targetPath = normalizePath(uri.fsPath);

  return vscode.debug.breakpoints.filter(bp => {
    if (!(bp instanceof vscode.SourceBreakpoint)) {
      return false;
    }

    return normalizePath(bp.location.uri.fsPath) === targetPath &&
      bp.location.range.start.line === zeroBasedLine;
  });
}

async function resolveTargetLocation() {
  const target = await tryResolveTargetLocation();
  if (!target) {
    const config = getConfig();
    const fileName = config.get('targetFileName', 'hal_sched.cpp');
    const functionName = config.get('targetFunction', 'hal_yield');
    throw new Error(`Could not find function ${functionName}() inside ${fileName} in the current VS Code workspace.`);
  }

  return target;
}

async function tryResolveTargetLocation() {
  const config = getConfig();
  const fileName = config.get('targetFileName', 'hal_sched.cpp');
  const functionName = config.get('targetFunction', 'hal_yield');
  const exclude = config.get('searchExclude', '**/{.git,node_modules,build,out,bin,obj}/**');

  const candidates = await vscode.workspace.findFiles(`**/${fileName}`, exclude, 50);
  if (!candidates || candidates.length === 0) {
    return undefined;
  }

  // Prefer the shortest path first. This usually picks the source file over generated/build copies.
  candidates.sort((a, b) => a.fsPath.length - b.fsPath.length || a.fsPath.localeCompare(b.fsPath));

  for (const uri of candidates) {
    try {
      const document = await vscode.workspace.openTextDocument(uri);
      const location = findFunctionBreakpointLocation(document.getText(), functionName);
      if (location) {
        return {
          uri,
          line: location.line,
          character: location.character
        };
      }
    } catch (error) {
      log(`Could not inspect candidate ${uri.fsPath}: ${error.message || error}`);
    }
  }

  return undefined;
}

function findFunctionBreakpointLocation(text, functionName) {
  const regex = new RegExp(`\\b${escapeRegExp(functionName)}\\s*\\(`, 'g');
  let match;

  while ((match = regex.exec(text)) !== null) {
    const openParen = text.indexOf('(', match.index);
    const closeParen = findMatching(text, openParen, '(', ')');
    if (closeParen < 0) {
      continue;
    }

    const openBrace = findDefinitionOpeningBrace(text, closeParen + 1);
    if (openBrace < 0) {
      continue;
    }

    const lines = text.split(/\r?\n/);
    const bodyStart = offsetToLineCharacter(text, openBrace);

    for (let line = bodyStart.line + 1; line < lines.length; line++) {
      const trimmed = lines[line].trim();
      if (!trimmed || trimmed.startsWith('//') || trimmed.startsWith('/*') || trimmed.startsWith('*')) {
        continue;
      }

      if (trimmed.startsWith('}')) {
        break;
      }

      return {
        line,
        character: Math.max(0, lines[line].search(/\S/))
      };
    }

    // Empty body fallback: put the breakpoint on the opening brace line.
    return {
      line: bodyStart.line,
      character: bodyStart.character
    };
  }

  return undefined;
}

function findDefinitionOpeningBrace(text, start) {
  let i = start;

  while (i < text.length) {
    const c = text[i];

    if (c === '{') {
      return i;
    }

    if (c === ';') {
      return -1;
    }

    // Stop if we clearly reached another preprocessor directive before a body.
    if (c === '#' && (i === 0 || text[i - 1] === '\n')) {
      return -1;
    }

    i++;
  }

  return -1;
}

function findMatching(text, openIndex, openChar, closeChar) {
  if (openIndex < 0 || text[openIndex] !== openChar) {
    return -1;
  }

  let depth = 0;
  for (let i = openIndex; i < text.length; i++) {
    const c = text[i];
    if (c === openChar) depth++;
    if (c === closeChar) depth--;
    if (depth === 0) return i;
  }

  return -1;
}

function offsetToLineCharacter(text, offset) {
  let line = 0;
  let lineStart = 0;

  for (let i = 0; i < offset; i++) {
    if (text[i] === '\n') {
      line++;
      lineStart = i + 1;
    }
  }

  return {
    line,
    character: offset - lineStart
  };
}

function getSharedFile() {
  const value = getConfig().get('sharedFile', '');
  return typeof value === 'string' ? value.trim() : '';
}

function getConfig() {
  return vscode.workspace.getConfiguration('breakpointSync');
}

function normalizePath(value) {
  return String(value).replace(/\\/g, '/');
}

function escapeRegExp(value) {
  return String(value).replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function setStatus(message) {
  lastStatus = message;
  log(message);
}

function log(message) {
  const timestamp = new Date().toISOString();
  output.appendLine(`[${timestamp}] ${message}`);
}

module.exports = {
  activate,
  deactivate
};

# Breakpoint Sync

Sync debugger state from **Visual Studio 2022 on Windows** to **Visual Studio Code on Linux/Ubuntu** through a shared JSON file.

When Visual Studio hits a breakpoint, the VS Code extension sets a breakpoint inside `hal_sched.cpp::hal_yield()`.  
When Visual Studio continues, the VS Code extension removes that breakpoint and optionally continues execution.  
When Visual Studio stops or restarts debugging, VS Code can stop/restart its debugger too.

## Projects

```text
windows-vs2022/
  Visual Studio 2022 extension

linux-vscode/breakpoint-sync-vscode/
  VS Code extension
```

## Requirements

- Visual Studio 2022
- Visual Studio workload: **Visual Studio extension development**
- VS Code on Linux/Ubuntu
- A shared folder visible from both Windows and Linux

Example shared file paths:

```text
Windows: <PATH_TO_SHARED_FOLDER>\breakpoint-sync\breakpoints.json
Linux:   <PATH_TO_SHARED_FOLDER>/breakpoint-sync/breakpoints.json
```

Both paths must point to the same physical file.

## Build the Visual Studio extension

On Windows:

```bat
cd windows-vs2022
build-release.cmd
```

Install the generated VSIX:

```text
windows-vs2022\BreakpointSyncVs\bin\Release\BreakpointSyncVs.vsix
```

## Configure Visual Studio

Set the JSON export path:

```powershell
[Environment]::SetEnvironmentVariable(
  "BREAKPOINT_SYNC_FILE",
  "<PATH_TO_SHARED_FOLDER>\breakpoint-sync\breakpoints.json",
  "User"
)
```

Restart Visual Studio after setting the variable.

## Install the VS Code extension

On Linux:

```bash
code --install-extension linux-vscode/breakpoint-sync-vscode/breakpoint-sync-vscode-*.vsix --force
```

Or install it from VS Code:

```text
Extensions → ... → Install from VSIX
```

## Configure VS Code

Add this to `settings.json`:

```json
{
  "breakpointSync.sharedFile": "<PATH_TO_SHARED_FOLDER>/breakpoint-sync/breakpoints.json",
  "breakpointSync.targetFileName": "hal_sched.cpp",
  "breakpointSync.targetFunction": "hal_yield",
  "breakpointSync.continueAfterRemovingBreakpoint": true,
  "breakpointSync.debuggerLifecycleBehavior": "sync",
  "breakpointSync.debuggerStopGracePeriodMs": 1200
}
```

### `breakpointSync.debuggerLifecycleBehavior`

```text
sync
  Default. VS Code mirrors Visual Studio stop/restart events.

doNothing
  VS Code ignores Visual Studio stop/restart events.
```

### `breakpointSync.debuggerStopGracePeriodMs`

Delay before VS Code stops its debugger after Visual Studio stops.  
This prevents a Visual Studio restart from being misinterpreted as a normal stop.

Example:

```json
"breakpointSync.debuggerStopGracePeriodMs": 1200
```

## Usage

1. Start the debugger in VS Code.
2. Start the debugger in Visual Studio 2022.
3. When Visual Studio hits a breakpoint, VS Code sets a breakpoint in `hal_sched.cpp::hal_yield()`.
4. When Visual Studio continues, VS Code removes that breakpoint and optionally continues.
5. When Visual Studio stops/restarts debugging, VS Code mirrors that behavior if enabled.

## Notes

- The VS Code extension only watches the shared JSON file. It does not connect to Visual Studio directly.
- The Windows file path from Visual Studio is not used for Linux breakpoint placement.
- The VS Code workspace must contain `hal_sched.cpp`.
- This version uses file watching only. Some VM shared folders may not forward file-change events reliably.

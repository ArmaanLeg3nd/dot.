# dot.

dot. is a small Windows widget for Codex activity and the system checks you want nearby. It runs as a desktop widget or as a companion to a Windhawk taskbar button.

## Build and run

Use Windows 10 or 11 with the 64-bit .NET Framework desktop runtime. From the repository root, run:

```powershell
.\build.ps1 -Run
```

The build produces `bin\dot.exe` and uses the C# compiler included with .NET Framework. Use `.\build.ps1 -Run -Demo` for sample activity or `.\build.ps1 -TestInline` for the Windows smoke tests. The broader compatibility suite is `.\build.ps1 -Test`.

## The widget

| Page | What it shows |
| --- | --- |
| **Activity** | Local Codex chats grouped by project, including archives and projectless chats. Open a chat to see agent activity, results, clickable file references, or a separate workflow graph with the files changed by each agent. |
| **System** | CPU, memory, and disk space. Matching executable names are grouped in the process table. Expand a group for individual PIDs. Ports lists TCP and UDP endpoints and their owners. Services watches local endpoints, and Tools includes folder sizes, file locks, command resolution, startup review, and resource alerts. |
| **AI Usage** | Reported allowance windows, time until reset, saved resets and their expiries, and token history through the installed Codex App Server. Sign in through Codex. dot. finds the Microsoft Store installation automatically in desktop and Windhawk modes. You can also select a standalone `codex.exe`. |
| **Recovery** | Windows restore points, pending Windows Update restarts, and optional backup status. Choose a restic snapshots export or a JSON file with `source` and `lastSuccessfulBackupUtc` to show backup information. |

Click the pill to open the overview. Working chats, requests for attention, and completed results open directly. Open a highlighted utility alert from the overview to inspect it. Settings control the idle metric, animations, and whether the standalone widget starts at sign-in. The desktop widget and graph follow the Windows scale of their display.

dot. reads local Codex rollouts from `CODEX_HOME` or `%USERPROFILE%\.codex` and leaves those files intact. A chat appears when Codex records it locally. Utility settings are stored in `%LOCALAPPDATA%\DotWidget`, and workspace settings use a `.dot-widget` folder.

## Optional Windhawk taskbar button

On x64 Windows 11, use a horizontal taskbar with centered buttons and Windows Widgets turned off. Use one mod in the Widgets slot at a time.

1. Build `dot.exe` and place it in `%LOCALAPPDATA%\DotWidget\Windhawk`. You can also set **Companion executable** to the executable’s full path.
2. In Windhawk, create a local mod using [dot-widget-taskbar.wh.cpp](windhawk/dot-widget-taskbar.wh.cpp), then compile and enable it.
3. Click the status pill at the leading end of the primary taskbar. The panel follows the primary display and uses that display’s scale. Click outside the panel or click the pill again to dismiss it.

Set the pill width and offsets in Windhawk. Set the expanded panel’s horizontal offset and taskbar gap from the widget’s **Panel position** settings. For troubleshooting, launch `dot.exe --taskbar-open`.

## Credits

Built from [Orbit E(volved)](https://github.com/ArmaanLeg3nd/orbit-e), which started with [subagent-view by ctx-o1](https://github.com/ctx-o1/subagent-view). The Windhawk taskbar host lookup adapts the [Taskbar Media Widget by uMk0](https://windhawk.net/mods/taskbar-media-widget).

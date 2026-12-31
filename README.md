# EMS — Remote Connection Manager for Windows

[中文文档](README_CN.md)

EMS is a Windows desktop tool for remote operations. It manages SSH / RDP connections in one place, with a built-in terminal, an SFTP file manager, and an embedded **MCP (Model Context Protocol) server** that lets AI assistants run commands and transfer files on servers you have connected to.

## Screenshots

**RDP remote desktop** (resolution auto-matches the visible area)

![RDP remote desktop](Docs/Rdp.png)

**RDP + SSH combo** (remote desktop tab + command terminal tab, shared credentials)

![RDP + SSH combo](Docs/Rdp+Ssh.png)

**SSH terminal** (embedded terminal with OSC 133 shell integration)

![SSH terminal](Docs/Ssh.png)

**SSH + file manager** (Explorer-style SFTP browsing, drag & drop / copy & paste / transfer queue)

![SSH + file manager](Docs/Ssh+FileManage.png)

## Features

### Connection management
- Server groups with account/password inheritance; default port follows the connection type
- **SSH**: embedded terminal (XTerm.NET) with OSC 133 shell integration for precise command output capture and exit codes
- **RDP**: embedded ActiveX remote desktop control (mstscax); resolution auto-matches the visible area; background warm-up at startup eliminates the first-load freeze
- **RDP + SSH combo**: remote desktop tab + command terminal tab (lazy-loaded SSH side connection), shared credentials

### File management (SSH)
- Single-pane Explorer-style SFTP browsing: rubber-band selection, drag & drop, copy & paste
- Icon view uses real system color icons with automatic wrapping
- Upload/download queue with progress; recursive folder transfer (including empty directories)
- Remote text editing (AvalonEdit)

### MCP tool layer
In-process MCP server (Streamable HTTP, loopback only). Endpoint:

```
http://localhost:<port>/mcp
```

The port is configured in app settings (`McpPort`, 0 = disabled). Available tools:

| Tool | Description |
|---|---|
| `list_connected_servers` | List connected servers (name / ID / command capability / file capability) |
| `run_command` | Run a short command; returns output and exit code synchronously |
| `start_long_command` | Start a long-running command (build, tail -f, ...); returns a session ID |
| `read_command_output` | Read long-command output incrementally or in full by session ID |
| `send_interrupt` | Send Ctrl+C to the interactive terminal |
| `abort_long_command` | Force-end the long command holding the shell and release the slot |
| `upload_file` | Upload files/folders (recursive, overwrite on name conflict) |
| `download_file` | Download files/folders (recursive, overwrite on name conflict) |
| `set_file_permission` | Set remote permissions (chmod on Linux / icacls approximation on Windows) |

Notes:
- Only servers the user has manually connected to in the UI are exposed; command assistance and file transfer both require an SSH connection
- File tools use the SFTP channel; Windows server paths accept `C:\x`, `C:/x`, and `/C:/x` (normalized automatically)
- Command output is segmented precisely via OSC 133 markers; if injection fails, it degrades to "echo filtering + idle completion" mode (usable, but exit codes are unreliable)
- The injection script adapts to the shell dialect (bash uses `PS0` + `PROMPT_COMMAND`, zsh uses the `preexec`/`precmd` function arrays, PowerShell overrides `prompt`) and is idempotent, so hooks never accumulate across re-injections; the readiness probe keys on the same marker family that completion relies on, which prevents the "terminal looks fine but every MCP call reports the shell is busy" deadlock
- If the markers stop arriving mid-session (user reset their hooks, dropped into a sub-shell), the connection demotes itself back to the mode with an idle fallback and schedules re-injection, so a command can never pin the pty slot by waiting for an end marker that will not come
- "Shell is busy" errors name the holder (session ID, seconds held, command excerpt); release it immediately with `abort_long_command`
- On Windows OpenSSH servers the integration script is written via SFTP and loaded with `iex`, compatible with the Restricted execution policy
- PowerShell has no PS0, so Windows output is segmented by anchoring on the current command's own echo, discarding the scrollback history conpty repaints before each command
- `run_command`/`start_long_command` reject bare `exit`/`quit` (they would end the interactive shell); if the shell does exit unexpectedly, the session is rebuilt automatically on the same TCP connection
- Windows permission mapping: owner→`OWNER RIGHTS`, group→`BUILTIN\Users`, other→`Everyone`, keeping inherited ACEs (never cleared, to avoid locking the file against further ACL edits)
- The SFTP channel runs its own 15s keep-alive and is reconnected on demand before each call: SFTP is a separate TCP connection with no sustained traffic, so cloud NAT/firewalls silently reap it and SSH.NET raises no event (symptom: "connected" but files not transferable). Reconnect reuses the same client instance so cached UI services stay valid
- Shell integration injection no longer gives up permanently after one SFTP hiccup or shell rebuild: it retries on a backoff window, and only while holding the pty slot so it cannot corrupt a running command's output

## Enabling SSH on Windows servers

Command assistance, file transfer, and the RDP+SSH combo tabs all require OpenSSH Server on the target Windows machine.

**Step 1 — install PowerShell 7.7 or later** on the target server. Earlier 7.6.x builds can crash at startup (see below), and 5.1 lacks the shell-integration behaviour EMS relies on:

```powershell
winget install --id Microsoft.PowerShell --source winget
```

**Step 2 — enable SSH.** Run [OpenSSH.ps1](OpenSSH.ps1) from the repository root **as Administrator** on the target server (idempotent, safe to re-run):

1. Install OpenSSH Server (skipped if already installed)
2. Set `sshd` to automatic startup and start it
3. Set the default shell to PowerShell 7 (falls back to 5.1 if not installed)
4. Allow inbound TCP port 22 in the firewall (skipped if the rule exists)

```powershell
# On the target Windows server (elevated PowerShell)
.\OpenSSH.ps1
```

**Step 3 — point the default shell at PowerShell 7.** Run [update_powershell7.ps1](update_powershell7.ps1) **as Administrator** after installing PowerShell 7.7. It is needed when `OpenSSH.ps1` ran before PowerShell 7 was installed (step 3 above then fell back to Windows PowerShell 5.1), or when `pwsh` is not on `PATH`. The script resolves `pwsh` from `PATH` first, then common install locations (`Program Files\PowerShell\7`, the Devolutions bundle), writes the result to `HKLM:\SOFTWARE\OpenSSH\DefaultShell`, and prints the path it chose (idempotent, safe to re-run):

```powershell
# On the target Windows server (elevated PowerShell)
.\update_powershell7.ps1
```

If no PowerShell 7 installation is found it fails with instructions instead of writing a broken path. Reconnect the SSH session afterwards to pick up the new shell.

Then enable SSH support for that server in EMS (check "Supports SSH" on an RDP entry, or add an SSH connection directly) to use the terminal, file manager, and MCP assistance.

## Tech stack

| Component | Purpose |
|---|---|
| .NET 10 (`net10.0-windows`) + WPF / WinForms interop | Desktop UI |
| SSH.NET 2025.1.0 | SSH / SFTP / interactive shell |
| XTerm.NET 3.0.2 | Terminal emulation |
| MSTSCLib ActiveX interop | RDP remote desktop |
| ModelContextProtocol.AspNetCore 1.2.0 | In-process MCP server (Kestrel) |
| EF Core + SQLite | Local data (servers/groups/config) with automatic schema creation and lightweight migrations |
| AvalonEdit | Remote text editing |

## Build & run

Requirements: Windows + .NET 10 SDK.

```powershell
# Run in development
dotnet run --project EMS

# Publish (win-x64, framework-dependent)
dotnet publish EMS -c Release -r win-x64 --self-contained false
```

Unit tests:

```powershell
dotnet test EMS.Tests
```

> Tip: avoid `dotnet build` on the main project while the app is running (file locks); building the test project is unaffected.

## Project layout

```
EMS.slnx
├─ EMS/                        # Main app (WPF)
│  ├─ Services/
│  │  ├─ Connections/          # SSH/RDP connections, shell integration capture, long-command sessions
│  │  ├─ Mcp/                  # MCP server and tool definitions
│  │  └─ Sftp/                 # SFTP browsing, transfer queue
│  ├─ ViewModels/              # MVVM view models (tabs, server tree, main window)
│  ├─ Common/                  # Terminal control, path formatting, pure logic
│  ├─ Models/ Data/            # Entities and EF Core data access
│  ├─ Dialogs/                 # Edit/settings dialogs
│  └─ ActiveX/                 # RDP interop DLLs
├─ EMS.Tests/                  # xUnit tests (capture state machine, path conversion, ...)
└─ Docs/                       # Screenshots
```

## MCP client configuration

```json
{
  "mcpServers": {
    "EMS": {
      "type": "http",
      "url": "http://localhost:8791/mcp"
    }
  }
}
```

Connect to the target servers in the EMS UI first; the AI can then assist with operations through the tools above.

### Note for AI integrations

EMS (MCP) is a server terminal connection tool supporting Windows (PowerShell) and Linux. It is **not always running** — an "unavailable" MCP status in the AI client does not necessarily mean the tool is truly unavailable; EMS may simply not be started yet or was just restarted. **Probe the MCP service before use** (e.g. call `list_connected_servers` once) to confirm availability before proceeding. If the probe fails, ask the user to start EMS and connect to servers instead of declaring the tools unusable.

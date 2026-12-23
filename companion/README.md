# Orimovo MX Companion

MX Agents 1.8.5 and MX Superwhisper 1.1.5 read a per-user status feed. No new key assignments are required. Use Agents on Dev Desk to see signals. A known session keeps its workspace. Unmatched sessions and desktop signals only appear in the combined view. A desktop tile opens the app and does not identify a particular conversation.

## Setup

Install the Logitech packages from the matching platform archive. Use Python 3.9 or later, current Codex and Claude Code CLIs on PATH, and desktop clients that support local tools. Windows needs a native Python installation with pythonw.exe. Run as your usual user. From the extracted companion directory on Mac run

```sh
python3 -IB install.py service hooks desktop codex claude chatgpt
python3 -IB service.py status
```

On Windows x64 use PowerShell

```powershell
py -3 -IB install.py service hooks desktop codex claude chatgpt
py -3 -IB service.py status
```

The service step installs the files at ~/.mx-keypad/companion and starts the program at login via launchd or a Windows Startup shortcut. Omit unneeded clients. The hooks step configures both CLIs. For only one, omit hooks and run the installed setup_hooks.py with --provider Codex or --provider Claude and --apply.

1. In Codex open /hooks or Settings → Hooks. Review the nine entries that run ~/.mx-keypad/companion/hooks.py with Codex. Approve only those you trust. Automatic status requires approval.
2. Open fresh CLI sessions and relaunch Claude Desktop and the ChatGPT desktop host when convenient. Enable MX Keypad in a local ChatGPT chat if prompted. The ChatGPT step uses the local Codex marketplace. It requires a desktop host that shares that marketplace. Web and mobile chats have no connection to this service.
3. Ask the local tool client to run mx_health. To test a tile, ask it to call mx_signal with status Input, then Idle to clear. In a shared client select the MX Keypad plugin for ChatGPT or orimovo-mx for Codex.

## What it reports

Codex and Claude Code hooks signal session and subagent activity, permission requests and completion. Desktop tools report only on request. They do not monitor the conversation. Desktop signals expire after 90 seconds. Running sessions expire after five minutes without events and attention requests after 15 minutes. The existing session reader remains available when the service stops.

On the Superwhisper toggle a blue dot indicates the app process is running. Grey indicates it was not detected. The companion records the latest control request, not proof of recording. Native app dictation remains separate. The companion never opens the microphone.

The local file queue accepts only provider, ID, parent ID, status and timestamp. The hook discards prompt and tool content. The service has no network listener and keeps no transcript history. Settings backups can contain sensitive information. Keep ~/.mx-keypad/backups and the .mx-*.bak files beside the original hook settings private.

## Remove

Use the same interpreter and only the components you installed. Run from the companion directory. On Windows substitute py -3 for python3 and sign out after removal to end the service.

```sh
python3 -IB install.py --remove hooks desktop codex claude chatgpt service
```

This retains backups and local files for recovery. It leaves keypad layouts alone.

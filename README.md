# Orimovo MX Keypad

[![Build MX Keypad](https://github.com/orimovo/mx-keypad/actions/workflows/build.yml/badge.svg)](https://github.com/orimovo/mx-keypad/actions/workflows/build.yml)

Five independent Logi Options+ plugins and an optional local [companion](companion/README.md) for the MX Creative Keypad.

| Plugin | Controls |
| --- | --- |
| MX Agents | Codex and Claude sessions, subagents, usage, contextual actions and GitHub workflows |
| MX Terminal | Terminal window picker and new windows |
| MX Spotify | Album artwork, playback and volume |
| MX Superwhisper | Dictation controls |
| MX Budsy | Budsy MX client on Mac, Windows audio settings and optional Galaxy Buds Client integration |

## Install

Open [Actions](https://github.com/orimovo/mx-keypad/actions/workflows/build.yml), choose a successful main build and download the artifact for Apple Silicon or Windows x64. Extract it before installing. Each contains five verified .lplug4 files, checksums and the companion. Use Logitech's plugin tool, for example `logiplugintool install MXAgents.lplug4`, approve the local plugin in Options+ and assign actions to your keys. Back up existing plugins with the same names first. The packages do not include a personal profile.

The companion requires Python 3.9+ and the relevant app clients. Desktop ChatGPT signals are explicit. Installing the companion does not replace any keypad pages. Some desktop controls require macOS Accessibility or Automation permission. Mac helpers are ad hoc signed. The Mac earbud client needs a separate Budsy MX build. Windows Superwhisper expects Ctrl+Win. Features depend on the installed app and platform. GitHub actions use your local gh login. Configure up to two [local workspaces with custom names, PNG icons and nine workflow slots](companion/PROFILES.md). New installs start with no GitHub owners or workflows. If upgrading from the original example layout, reassign your workspace and CI keys in Options+.

On the ChatGPT desktop profile, assign the Codex Model, Thinking, Mode, Approval, Context, Usage folder and Dictate actions. The Mac reader matches the selected conversation to one local Codex session. Model shows session status, and an explicit companion app signal appears on usage. An ambiguous selection cannot enable model or mode changes. Cloud-only conversations without a matching local session have limited controls.

Suggested chat layout for Codex or Claude

| Left | Centre | Right |
| --- | --- | --- |
| Model | Thinking | Mode |
| New chat | Agents | Dictate |
| Approval | Context | Usage folder |

Approval opens the picker. The shield caption uses visible settings or local session metadata when available. Context invokes a native compact command only when the app exposes one for the selected chat. It never types or sends a message. During dictation the same position may show Cancel. The Usage folder shows snapshot age, the provider link and two rows of remaining, consumed and reset values. Missing limits are marked unavailable.

## Build

Use .NET 10 SDK, Python 3.12 and Xcode command line tools on macOS 14+ or PowerShell 7 and the .NET Framework 4.8 developer pack on Windows x64.

1. Run `dotnet tool install LogiPluginTool --tool-path .tools --version 6.5.0.3944`.
2. Run `python -IB -m unittest discover -s companion`.
3. Run `zsh build_helpers.zsh` on Mac or `./windows/build_helpers.ps1` on Windows.
4. Run `python -B build.py`. Find verified packages in `dist/`.

The workflow runs on main pushes, pull requests, version tags and manual dispatch. It uses hosted runners and needs no personal credentials. Build verification does not exercise physical keypad presses or live desktop applications.

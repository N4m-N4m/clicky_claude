# Clicky for Windows

Clicky is an AI buddy that lives in your system tray. Hold a keyboard shortcut
and talk, or press **Ctrl+Alt+Space** and type. Clicky sees your screen,
answers (out loud or as text), points at things with a little blue cursor, and
can hand bigger jobs to agents that work on your behalf.

## What You Need

Everything runs on your machine. The AI runs on **your Claude subscription**
(Pro/Max) through the Claude Code CLI you are already signed in to: no API key.
Voice works offline with free local engines; cloud voices are optional.

| Part | Default (free, no keys) | Optional |
|------|------------------------|----------|
| AI | Claude via Claude Code (`claude` signed in to your subscription) | Codex CLI (ChatGPT sign-in) |
| Speech to text | Whisper on this PC (`base.en`, downloaded once, ~140 MB) | AssemblyAI key |
| Voice | Windows built-in voices | ElevenLabs key |
| Agents' extra tools | Your claude.ai connectors (Gmail, Calendar, Drive…) | Any MCP server in your Claude Code setup |

Make sure `ANTHROPIC_API_KEY` is **not** set in your environment: Claude Code
would bill that key instead of your subscription (Clicky also removes it from
the processes it starts).

## Setting Up

1. Install [Claude Code](https://claude.com/claude-code), run `claude`, then
   `/login` with your Claude account. Check with `claude -p "hi"`.
2. Install the .NET SDK 10 or newer and
   Python 3.10+ with `pip install mcp` (for Clicky's agent tools).
3. Build the app once: `.\publish-dev.ps1 -Shortcuts`. This creates
   `dist\Clicky\Clicky.App.exe` plus **Clicky** shortcuts in the Start menu
   and on the Desktop; start Clicky from those from now on. Re-run the script
   after pulling changes. (`.\run.cmd` still runs straight from source.)
4. In the first-run Settings, keep **Claude (your subscription)**. Keys are
   optional: leave them empty to use the free local engines.
5. Hold **Ctrl+Alt** and talk, or press **Ctrl+Alt+Space** and type.

Claude Code's sign-in expires every few weeks; when Claude Code warns you,
run `claude auth login`. For scheduled tasks that must keep working
unattended, create a long-lived token with `claude setup-token` and set it as
the user environment variable `CLAUDE_CODE_OAUTH_TOKEN`.

## Using Clicky

| You want to… | Do this |
|--------------|---------|
| Ask about your screen by voice | Hold **Ctrl+Alt**, talk, release |
| Ask by typing | **Ctrl+Alt+Space** (or tray > **Ask…**), type, Enter. Shift+Enter = new line, Esc = close |
| Hear a typed answer | Tick **Speak reply** in the island |
| Show Clicky what you mean | **AltGr + Right Win** (or **Draw** in the island, tray > **Mark screen…**): draw with the **Pen** or drag **Box** selections, then **Done** (Enter) and ask. P / B switch tools, Ctrl+Z undoes, Esc cancels. The marks stay visible (and in Clicky's screenshot) until you close the island |
| Learn something step by step | Switch the island to **Guide** (or say "guide me through …" / "walk me through …", tray > **Guide me…**). A step card shows each step and Clicky points at it; when you do the step (click, shortcut, or typing then a pause) Clicky checks the screen and moves on. **Skip step** / **Stop** on the card |
| Hand over a task | Switch the island to **Do**, or say "task …" / "agent …" |
| Use a saved agent | Type `@research …`, `@daily-brief`, `@inbox-triage`, `@desktop-operator …` |
| Stop running tasks | Tray > **Stop tasks** |
| Read past task results | Tray > **Task results** |
| Switch model | Tray > **Model** (Claude Sonnet/Opus/Haiku, or Codex models) |

The island is excluded from screen capture, so Clicky sees the app behind it.

**The island.** Clicky Claude lives in a glass pill at the top of the screen that only appears when something is happening: an orange level meter while it listens, the spark while it thinks, your question or its answer while it works, and a short peek of the reply when a voice turn ends (hover to keep it, click to read it in full). Ctrl+Alt+Space, the tray's **Ask…** or a click on the pill expands it into the card where you type and read. Esc or clicking elsewhere shrinks it back to the pill while Claude is still working, or hides it. With Windows' "Animation effects" off, it changes shape without animating. To try the motion without a model call, start the app with `CLICKY_ISLAND_DEMO=1`.

### Agent tasks

A task runs in its own `claude -p` process on your subscription, in
`%APPDATA%\Clicky\agent` with:

- **Clicky's tools** (MCP server `hermes-clicky-plugin/clicky_mcp.py`): `look`
  (screenshot), `point` (blue cursor), `act` (click, type, keys, open apps/URLs,
  focus windows).
- Web search/fetch and file reading without asking.
- Anything else (shell commands, editing files…) asks you first in Clicky's
  **Allow / Deny** window.
- Every desktop action asks you too (permission tier `CLICKY_PERMISSION_TIER`,
  default `confirmBeforeAction`). Passwords, payments, purchases and deleting
  are always blocked.

Edit `%APPDATA%\Clicky\agent\CLAUDE.md` to change how all agents behave, and
add your own agents as `%APPDATA%\Clicky\agent\.claude\agents\<name>.md`
(Claude Code subagent format). Agent tasks use Opus by default
(`agentModel` in `%APPDATA%\Clicky\settings.json`).

### Scheduled tasks

```powershell
windows\scripts\schedule-clicky-task.ps1 -Name "Morning brief" -Task "@daily-brief" -At 07:45 -Weekdays
windows\scripts\schedule-clicky-task.ps1 -List
windows\scripts\schedule-clicky-task.ps1 -Remove -Name "Morning brief"
```

A scheduled task runs `Clicky.App.exe --task "…"`: the running Clicky picks it
up (or starts), notifies you when it is done and saves the result under
`%APPDATA%\Clicky\agent\results`.

### Driving Clicky from other tools

| Command | Effect |
|---------|--------|
| `Clicky.App.exe --ask` | Open the island's card |
| `Clicky.App.exe --prompt "text" [--speak]` | Ask without stealing focus |
| `Clicky.App.exe --task "text"` | Start an agent task |
| `Clicky.App.exe --mark` | Start drawing on the screen |
| `Clicky.App.exe --guide "text" [--speak]` | Start a step-by-step guide |

These talk to the running Clicky over a named pipe that only your Windows user
can open.

### Clicky's tools in your own Claude Code sessions

```powershell
claude mcp add clicky -- python G:\path\to\repo\hermes-clicky-plugin\clicky_mcp.py
```

Confirmations still appear in Clicky, so keep Clicky running.

## Privacy

- Analytics are off unless `CLICKY_ANALYTICS=1`; update checks are off unless
  `CLICKY_APPCAST_URL` is set.
- Screenshots go only to Claude (through Claude Code). Local speech never leaves
  the PC. Cloud keys, if you add them, are encrypted with Windows DPAPI.

## System Requirements

- Windows 10 version 2004 or later (Windows 11 recommended)
- .NET 10 or newer (runtime for builds, SDK for development)
- Claude Code (`claude`) on `PATH`, signed in
- Python 3.10+ with the `mcp` package, for agent tools
- A microphone, for voice

## About the `worker/` Directory

The `worker/` directory contains a Cloudflare Worker proxy used by the Mac
reference implementation. The Windows build does not use the worker. It talks
to the local Codex app-server for LLM calls and directly to AssemblyAI and
ElevenLabs for speech.

## Building From Source

### Prerequisites

- [.NET SDK](https://dotnet.microsoft.com/download) 10 or newer
- [Claude Code](https://claude.com/claude-code), signed in to your Claude subscription
- Optional: [Inno Setup 6](https://jrsoftware.org/isinfo.php) for building the installer

### Run Locally

From the repository root:

```powershell
.\run.cmd
```

Equivalent command:

```powershell
dotnet run --project windows\src\Clicky.App\Clicky.App.csproj -c Release
```

### Build and Test

```powershell
dotnet build windows\Clicky.sln
dotnet test windows\Clicky.sln
python -m unittest discover -s hermes-clicky-plugin/tests
```

Opt-in live tests (they use your subscription / download the speech model):
`CLICKY_LIVE_CLAUDE=1` and `CLICKY_LIVE_SPEECH=1` before `dotnet test`.

### Publish a Local Single-File Build

```powershell
.\publish-dev.ps1
```

Output:

- `Clicky.App.exe` in the repository root
- Release build artifacts under `windows\src\Clicky.App\bin\Release\`

Unsigned local single-file builds may be blocked by Windows Smart App Control.
For development, prefer `.\run.cmd`.

## Project Layout

```text
windows/
  Clicky.sln
  src/
    Clicky.App/          # WPF host, tray icon, settings window
    Clicky.Companion/    # Push-to-talk state machine, settings/secrets stores
    Clicky.Audio/        # Microphone capture + resampler
    Clicky.Capture/      # Multi-monitor screenshot capture
    Clicky.Hotkey/       # Global keyboard hook (Ctrl+Alt chord)
    Clicky.Overlay/      # Transparent click-through cursor overlay
    Clicky.Api/          # Claude Code (chat + agent tasks), Codex, speech engines
    Clicky.Bridge/       # JSON-RPC desktop bridge (observe, point, act) for agents
    Clicky.Pointing/     # Pointing parser and evaluation helpers
  tests/
    Clicky.Tests/
```

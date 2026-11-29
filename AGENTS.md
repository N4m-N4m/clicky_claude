# Ralph Agent Instructions

## Overview

Ralph is an autonomous AI agent loop that runs AI coding tools (Amp or Claude Code) repeatedly until all PRD items are complete. Each iteration is a fresh instance with clean context.

## Commands

```bash
# Run Ralph with Claude Code
./ralph.sh --tool claude [max_iterations]
```

## Key Files

- `ralph.sh` - The bash loop that spawns fresh AI instances (supports `--tool amp` or `--tool claude`)
- `prompt.md` - Instructions given to each AMP instance
- `CLAUDE.md` - Instructions given to each Claude Code instance
- `CODEX.md` - Instructions given to each Codex instance when Ralph is run against Codex
- `prd.json` - PRD formattion built with React Flow. It's designed for presentations - click through to reveal each step with animations.

## Patterns

- Each iteration spawns a fresh AI instance (Amp or Claude Code) with clean context
- Memory persists via git history, `progress.txt`, and `prd.json`
- Stories should be small enough to complete in one context window
- Always update AGENTS.md with discovered patterns for future iterations
- Keep `CODEX.md` aligned with `CLAUDE.md` when the Ralph loop instructions change so Codex runs follow the same workflow
- For Windows pointing regressions, use the tray `Desktop Smoke Test` fixture and inspect `%APPDATA%\Clicky\point-debug` plus `%APPDATA%\Clicky\debug.log`; keep compositor-dependent checks out of normal CI.
- Keep default Windows tests deterministic: use fake provider/capture/overlay seams for full-turn coverage, and reserve visible desktop/WPF compositor validation for the tray smoke fixture.
- Windows semantic pointing is being reset in PRD US-045 through US-050. Do not add more verifier/locator/prompt layers to the current implementation; first delete the failed layered stack, then rebuild from the documented protocol and real screenshot fixture evaluation.
- The Windows pointing redesign contract is `windows/docs/pointing-redesign.md`; follow it before changing semantic pointing behavior.
- The redesigned Windows pointing implementation is behind `CompanionManager`'s `useRedesignedPointingProtocol` constructor switch. `Clicky.App` enables it by default via `App.UseRedesignedPointingProtocolByDefault`; keep the switch for deterministic tests/comparison, and use `PointingTurnResult` / `PointIntent` as the single point-decision source in that path.
- Windows turn timing evidence is logged with `[TURN]` lines in `%APPDATA%\Clicky\debug.log`. Use the tray `Provider Timing Diagnostics` item to compare text-only LLM, image LLM, capture, and TTS timings before blaming overlay rendering or model vision.
- Semantic pointing fixture evidence lives under `windows/tests/Clicky.Tests/Fixtures/pointing/`; add real screenshot-style PNGs plus allowed/distractor polygons there, and run `SemanticPointingEvaluationTests` before changing map/UI pointing behavior.
- Hermes plugin action audit logging lives in `hermes-clicky-plugin/audit_log.py`; it is append-only JSONL, redacts credentials/full typed text by default, and supports disabled/minimized modes for privacy.
- Hermes post-action verification lives in `hermes-clicky-plugin/post_action_verification.py`; keep it deterministic through injected observation seams and stop automation on failed/uncertain/blockedByPrompt outcomes instead of guessing.
- Hermes scoped autopilot policy lives in `hermes-clicky-plugin/scoped_autopilot.py`; keep it as deterministic session/gating data only. It must group audit records by `sessionId`, route every step through permission and safety decisions, and stop on timeout/max-steps/scope violations/blocked actions/failed verification/user cancel without executing desktop actions itself.
- The Windows LLM default is Claude through the local Claude Code CLI (`ClaudeCodeClient`): one pre-started `claude -p` stream-json process per turn, history sent as text, only current screenshots attached. Never use `--bare` (it ignores the subscription sign-in) and never read Claude OAuth tokens directly. `LlmProviderCatalog` is the single provider/model list.
- Agent tasks (`AgentTaskRunner`/`AgentTaskManager`) run in `%APPDATA%\Clicky\agent` with the Clicky MCP server (`hermes-clicky-plugin/clicky_mcp.py`); risky tools go through `--permission-prompt-tool mcp__clicky__approve`, which shows Clicky's Allow/Deny window via the `ClickyCommandChannel` pipe (`confirm`).
- The Windows `Clicky.Bridge.exe` executes real input. Only `clicky_mcp.py` may locate it; library code and tests must use an injected/fake bridge (`CLICKY_BRIDGE_COMMAND` backstop in tests).
- Speech engines sit behind `ISpeechTranscriber` / `ISpeechSynthesizer`; `SpeechServices` resolves Automatic to the cloud service when its key is saved, otherwise local Whisper / Windows voices.

- Windows UI tokens and shared controls live in `windows/src/Clicky.App/Themes/Clicky.xaml` (merged in App.xaml): Claude orange `#D97757` is the single accent, warm neutrals for text, and the `GlassCard` style for every floating surface. Don't re-declare colour brushes per window; add a token there.
- The typed prompt is `IslandWindow` (the dynamic island at the top of the cursor's monitor, replacing PromptBoxWindow). Its geometry is driven by `Spring` from a `CompositionTarget.Rendering` loop that stops when settled; keep motion zero at rest and honour `SystemParameters.ClientAreaAnimation`. `CLICKY_ISLAND_DEMO=1` plays a scripted turn for checking motion without a model call. Design renders: `DesignData::Island*` (pill) and `DesignData::Prompt*` (card).
- The companion cursor (`Clicky.Overlay/CompanionCursorControl`) runs all motion from one `CompositionTarget.Rendering` loop that stops when settled; a 60 Hz poll timer only reads the mouse. Follow physics live in `CursorFollowMotion` (rubber-band spring with saturating pull; tune its constants there), and `Spring` (shared with the island) lives in Clicky.Overlay. States come in through `OverlayWindowManager.SetCursorState/SetInputLevel/SetGuideStep/FinishGuideSteps`; `CLICKY_ISLAND_DEMO=1` also plays the cursor states, steps and one point.
- The island is the app's only main surface: pill → card → full panel (sidebar with sessions, Knowledge/Prompt and inert "Soon" rows, Quit at the bottom; Settings top right). MainWindow and SettingsWindow are gone; their content lives in `SettingsView`, `KnowledgeView` and `SessionView`, hosted by `IslandWindow`. The island is created once in `App.CreateIsland` and never rebuilt (a settings save rebuilds only the manager). First run opens the panel on Settings (`OpenFirstRun`); closing it quits. Design renders: `DesignData::Panel*`.
- Sessions are JSON files under `%APPDATA%\Clicky\sessions` (`SessionStore`); `SessionRecorder` records a turn when the view model returns to Idle after Processing (asks) or the agent stops (tasks). Switching sessions calls `CompanionManager.ReplaceConversation` so Claude's memory follows the session.
- Theme text fields (`Field`, `SecretField`) must not template-bind `Padding` onto their border: TextBox/PasswordBox already apply it to the text, and doing both doubles it.
- All projects target `net10.0-windows10.0.19041.0`.

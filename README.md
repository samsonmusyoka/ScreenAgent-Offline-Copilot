# ScreenAgent

**An offline-first Windows desktop copilot that sees, understands and operates your screen — with an invisible meeting/interview overlay, grounded RAG, career intelligence, and a safety-first self-driving auto-type engine.**

> ScreenAgent is a productivity assistant, not a guarantee of employment or interview success. Follow the rules of every platform you use. Only automate work you are authorized to perform.

## Highlights

- **Full desktop control:** GDI capture, Windows.Media.Ocr, UI Automation and FlaUI-compatible primitives; SendInput mouse/keyboard; apps, tabs, files, media, scheduler and a 12-step recovery agent loop.
- **Invisible overlay:** `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED`, `WDA_EXCLUDEFROMCAPTURE` (legacy fallback), click-through, benign title, and automatic hide during screen sharing.
- **Meeting copilot:** microphone + WASAPI loopback, Vosk offline STT (optional OpenAI-compatible cloud STT), live transcript, dynamic insights, question-gated auto-answer, structured notes and follow-up email drafts.
- **17-type interview engine:** STAR/CARL, coding, system design, situational, case study, product sense, data analysis and more — grounded in your resume, stories, achievements, KB and target JD. Salary numbers are never invented.
- **Career workspace:** resume/profile import, job descriptions, skill gaps, match scores, company research, prep plans, follow-up prediction, interview reviews and six job providers (three keyless defaults).
- **Auto-type engine:** off/suggest/confirm/auto-draft/auto-send, per-app policies, OCR fallback, immutable hard blocklist, confirmation strip, DPAPI-encrypted snapshots, undo, variation retry, duplicate guard, PII confirmation, rate limits, verified send controls, panic and audit logs.
- **Security by default:** API keys and all SQLite JSON payloads use Windows DPAPI (current-user); no telemetry; local-only paired browser bridge; encrypted profile/salary/jobs/history/transcripts/auto-type state; delete data from `%APPDATA%\ScreenAgent`.
- **10-tab WPF UI + tray + global shortcuts.** Optional MV3 browser extension connects only to loopback.

## Requirements

- Windows 10 2004+ / Windows 11 (64-bit)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- Optional: a local [Vosk model](https://alphacephei.com/vosk/models) folder (set in Settings)
- Optional: an OpenAI-compatible LLM endpoint (OpenAI, OpenRouter, Groq, Ollama, etc.). Local Ollama requires no key; cloud keys are DPAPI-protected.

## Portable install (no .NET required)

Download **[ScreenAgent.exe](https://github.com/samsonmusyoka/ScreenAgent-Offline-Copilot/releases/download/v1.0.0/ScreenAgent.exe)** (Windows 10/11 x64, ~241 MB), verify it against [ScreenAgent.exe.sha256](https://github.com/samsonmusyoka/ScreenAgent-Offline-Copilot/releases/download/v1.0.0/ScreenAgent.exe.sha256), and run it. The self-contained executable bundles the .NET runtime; no installer or separate .NET installation is needed. Windows SmartScreen may warn because the binary is not yet code-signed.

## Build and run

```powershell
git clone https://github.com/samsonmusyoka/ScreenAgent.git
cd ScreenAgent
dotnet restore ScreenAgent.sln
dotnet build -c Release
dotnet run --project src/ScreenAgent.App
```

The app starts in the tray. Use **Open ScreenAgent** from the tray menu. No API key is required for the offline rules, classifier, hashing embeddings, OCR or document tools; an LLM improves open-ended answers and planning.

## First-run setup

1. Open **Settings** and configure an OpenAI-compatible base URL/model. For Ollama, use `http://localhost:11434/v1` and your installed model. Click **Save settings**; keys are encrypted and never displayed.
2. For offline meeting transcription, download a Vosk model, unzip it, and set its **model folder** (the folder containing `am`, `conf`, etc.). Start a meeting copilot; the visible recording indicator and status must show listening.
3. Open **Profile**, import a PDF/DOCX/TXT/MD resume, add STAR stories/achievements and your target salary range.
4. In **Jobs**, search keyless providers, save matches, load one into a JD, review gaps and build a prep plan.
5. In **Auto-Type**, choose a mode and scan surfaces. **Off** and **Suggest** never type. **Auto-draft** never sends. **Auto-send** requires explicit per-app opt-in and a first-send confirmation; terminals always require confirmation and never auto-send.
6. For browser page reading, load `src/BrowserExtension` unpacked at `chrome://extensions`, then pair it using the port/token shown by ScreenAgent. The bridge binds only to `127.0.0.1`.

## Architecture

```
ScreenAgent.sln
├─ src/ScreenAgent.Core      models, infrastructure, capture/input, safety, executor,
│                            copilot, interview, jobs, RAG, auto-type, scheduler
├─ src/ScreenAgent.App       WPF host, 10 tabs, overlay, tray, hotkeys, confirmations
├─ src/ScreenAgent.Tests     xUnit deterministic/unit + fake-input integration tests
└─ src/BrowserExtension      optional MV3 loopback WebSocket bridge
```

Data lives in `%APPDATA%\ScreenAgent`: `settings.json`, encrypted `screenagent.db`, rotating logs, and exports. Sensitive database payloads are individually DPAPI-sealed. To erase everything, close ScreenAgent and delete that folder (or each app section through the UI where available).

## Shortcuts

| Shortcut | Action |
|---|---|
| Ctrl+Enter | Focus command bar |
| Ctrl+Shift+Enter | Get/answer |
| Ctrl+\ | Toggle overlay |
| Ctrl+R / Ctrl+Left / Ctrl+Right | Clear context / move overlay (bindings in settings) |
| Ctrl+Alt+Space | Push-to-talk binding |
| **Ctrl+Alt+Q** | **Kill switch** |
| Tab | Top insight |
| Ctrl+Alt+A / F / J / P | Answer / follow-ups / jobs / profile |
| Ctrl+Alt+T | Cycle auto-type mode |
| Ctrl+Alt+Z | Undo last auto-type |
| Ctrl+Alt+Shift+T | Auto-type panic |

Global bindings are registered at startup; platform conflicts can be changed in `settings.json` (`hotkeys`).

## Safety model

- Risky/outward-facing actions go through confirmation; dry-run mode resolves plans without executing.
- Sliding-window action, click, social and character limits; separate auto-type and auto-send quotas.
- Immutable embedded `autotype_safety_blocklist.json`: password, PIN, OTP, CVV/CVC, card, SSN, banking, UAC, credential windows and protected processes are blocked in **both** detection and execution.
- A DPAPI-encrypted snapshot is mandatory before typing. Undo restores the prior field value. Sending requires a freshly detected, labelled send control and post-click verification; failure leaves the draft in place.
- The kill switch cancels linked work immediately and stops audio, STT, TTS, auto-answer and auto-type.
- ScreenAgent never telemetry-reports. Do not share your settings/database without reviewing their sensitivity.

## Tests

```powershell
dotnet test -c Release
```

Tests cover all 17 classifier categories, hard-coded answer strategies, salary non-invention, DPAPI payload encryption, immutable blocklist, no-refusal decomposition, cron, deterministic humanized typing, surface hard blocks, terminal auto-type restrictions, RFC 6455 handshake, confirmation strips and kill-switch cancellation.

## Troubleshooting

- **“dotnet not found”** — install .NET 8 SDK and reopen the terminal.
- **No transcript** — set the Vosk model folder, verify a working microphone/output device, and check the Meetings status. WASAPI loopback captures output audio, not protected/exclusive streams.
- **Overlay still visible in a recording tool** — use the built-in stealth audit. Capture exclusion is enforced with `SetWindowDisplayAffinity`; some tools may use capture paths that ignore it. Hiding via the overlay hotkey is the final fallback.
- **OCR is slow/empty** — install Windows English OCR language support; UIA still works. OCR fallback surfaces are low-confidence and require confirmation.
- **Browser bridge not connected** — keep ScreenAgent running, load the unpacked extension, enter the exact port/token, and ensure no other app occupies the port. Invalid tokens are rejected.
- **Auto-type blocked** — read the reason in the Auto-Type tab/log. Protected fields, denylisted apps, suggest-only policy, low confidence or missing confirmation are intentional. Never disable the hard blocklist.
- **LLM errors** — the app logs the HTTP status and uses deterministic offline logic. Check base URL/model/network. Keys are never logged.
- **Job provider errors** — keyless providers can rate-limit; optional providers require their own keys/credentials. Provider failures are surfaced without discarding successful results.

## Responsible use / license

Use only on systems and accounts you own or are authorized to automate. Respect platform terms, meeting-recording consent, privacy and accessibility laws. Do not use ScreenAgent for credential capture, covert surveillance, exam misconduct, impersonation or social engineering.

MIT License — see [LICENSE](LICENSE). Contributions welcome; please include tests for safety-relevant changes.

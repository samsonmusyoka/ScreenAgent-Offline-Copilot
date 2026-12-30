# ScreenAgent Feature Parity Checklist

Status legend: **PASS** = implemented and covered by build/tests or deterministic code inspection; **MANUAL** = implemented, requires a live Windows/device check; **PARTIAL** = available but not fully equivalent to every example in the specification.

| Section 9 requirement | Status | Evidence |
|---|---|---|
| Invisible overlay excluded from capture | PASS | `OverlayNative`, `StealthService`, `OverlayWindow`; WDA_EXCLUDEFROMCAPTURE + legacy affinity, non-activating styles |
| Stealth audit, typing, disguise, screen-share auto-hide | PASS / MANUAL | `StealthService` audit + watcher; humanized planner tested |
| Dual audio capture and visible recording state | PASS / MANUAL | `MeetingAudioService` WaveInEvent + WASAPI loopback conversion; UI status |
| Offline STT and live transcript | PASS / MANUAL | `TranscriptionService`, Vosk + optional cloud; extractor unit path; device/model needed |
| Live insights and question-gated auto-answer | PASS | `LiveInsightsService`, `AutoAnswerEngine`; off by default, confidence/addressing gates, interview low-risk restriction |
| Notes, action items, decisions, follow-up email | PASS | `NotesService` heuristic + optional LLM; MD/TXT/DOCX/PDF export |
| RAG documents, embeddings, citations | PASS | `KnowledgeBaseService` TXT/MD/PDF/DOCX, local 384-d embeddings, cosine + lexical, encrypted persistence |
| Modes and scheduler | PASS | 11 modes; 5-field cron/in-process scheduler, encrypted jobs |
| Humanized typing | PASS | `HumanizedTypingPlanner` deterministic seeds, typo/backspace/rest/tap modes |
| Browser bridge local-only and paired | PASS / MANUAL | RFC6455 loopback listener, token check, MV3 extension |
| Kill switch | PASS | `SafetyGuard.Kill`, linked CTS, test cancellation |
| 17-type classifier and strategy rules | PASS | All 17 types + 8 formats, tests and hard-coded `AnswerStrategyRules` |
| Salary non-invention | PASS | Deterministic salary composer, test with/without saved range |
| Profile/resume/skills/stories/achievements | PASS | `ProfileService`, DPAPI persistence, RAG reindex |
| JD parsing, match, gaps, prep, research | PASS | `JobDescriptionService`; rule + optional LLM, target indexing |
| Job providers, save/dismiss/apply/compare/schedule | PASS / MANUAL | Remotive, RemoteOK, Arbeitnow (keyless); USAJobs, Adzuna, JSearch (keyed); live network/provider terms apply |
| Follow-up prediction and interview review | PASS | Rules + optional LLM; encrypted review |
| Surface detector + OCR fallback + hard blocklist | PASS | `QuestionSurfaceDetector`; UIA and low-confidence OCR fallback, detection-time immutable block checks |
| Persistence/duplicate guard | PASS | `SurfaceStateRecord`, encrypted, tested via terminal path |
| Auto-type policy, allow/deny lists, app policies | PASS | `AutoTypeOrchestrator.ResolvePolicy`, settings per-app and global |
| Confirmation strip and countdown | PASS / MANUAL | `BuildStrip` required-field test, WPF overlay buttons |
| Mandatory snapshot, undo, variation retry | PASS | `AutoTypeSnapshot` persisted before typing; undo/retry APIs |
| Verified send control | PASS / MANUAL | fresh scan, labelled button check, post-click field verification |
| Multi-turn context, language/length mirroring | PASS | surface conversation context, detected language and per-surface word budgets |
| Existing-content policy | PASS | append/replace, duplicate content guard |
| PII extra confirmation | PASS | email/phone/SSN/card/IBAN detector, confirmation reasons |
| Rate limits, panic, log, live pill | PASS | SafetyGuard counters, panic, encrypted log, status pill |
| Tap-to-type and degradation | PASS | low-confidence human typing degrades to tap mode |
| 10-tab WPF UI, tray, overlay | PASS | `MainWindow` all 10 tabs, NotifyIcon, `OverlayWindow` |
| All specified shortcuts fully rebindable in UI | PARTIAL | Core hotkey registration supports main actions and settings dictionary; dedicated in-app rebinding editor is not present |
| Full MVVM separation | PARTIAL | service layer is separated; WPF views use code-behind rather than a dedicated ViewModel per tab |
| Calendar sync | PARTIAL | primitive returns an explicit unavailable message; no third-party calendar connector is configured |
| Production packaging/installers | PARTIAL | Release build and source release; no signed MSIX/installer pipeline |

## Validation

- `dotnet build -c Release`: see final release workflow output.
- `dotnet test -c Release`: deterministic suite (classifier, safety, encryption, auto-type, bridge, scheduler/typing).
- Live audio/OCR/capture/send/browser pairing require manual Windows verification; no claim is made that device-specific behavior was exercised in CI.

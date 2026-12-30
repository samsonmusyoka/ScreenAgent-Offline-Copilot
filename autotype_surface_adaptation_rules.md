# Auto-Type Surface Adaptation Rules

## Detection order
1. **UIA first.** Use editable, enabled, on-screen elements with ValuePattern metadata (automation ID, placeholder, help text, password flag, focused state).
2. Classify process/window/context into `terminal`, `code_editor`, `email_compose`, `ticket_reply`, `chat_input`, `comment_box`, `dm`, `form_field`, `search_box`, `unknown`.
3. Attach recipient/subject and a verified labelled send control where available.
4. Extract the latest question from the visible thread/form label; if no UIA field exists, use **low-confidence OCR fallback**.
5. Apply the immutable hard blocklist at detection time. Never expose protected fields as typable targets.

## Per-surface adaptation
| Surface | Answer length | Existing content | Sending |
|---|---|---|---|
| Chat / DM | ≤60 words; ≤45 for short prompts | append with whitespace/newline | draft by default; auto-send only explicit policy + acknowledgement |
| Comment | ≤45 words | append | draft only by default |
| Email compose | ≤180 words | append/replace per setting | verified Send control required |
| Ticket reply | ≤180 words | append/replace per setting | verified reply/send control required |
| Code editor | ≤220 words, code fences stripped | replace/append per policy | never auto-send; `allowCodeAutoType` required |
| Terminal | exact supplied command | append | **confirm every time; never Enter/auto-send** |
| Form field | ≤100 words | replace requires confirmation when non-empty | no automatic send |
| Search | not an answer surface | n/a | off |
| Unknown / OCR | ≤100 words, low confidence | confirmation required | no auto-send unless freshly verified |

## Safety and execution
- The hard blocklist is checked again immediately before execution (defence in depth): password/PIN/OTP/CVV/CVC/card/SSN/banking/UAC/credential fields and processes.
- Global/per-app policy + denylist/allowlist determine effective mode. Panic overrides everything.
- A snapshot of the exact pre-type value/selection is persisted with DPAPI **before** typing. Failure to persist aborts execution.
- Suggest never types. Confirm waits for approval. Auto-draft types after countdown and never sends. Auto-send requires explicit per-app opt-in, acknowledgement and first-send confirmation.
- PII (email, phone, SSN, card-like number, IBAN) forces extra confirmation.
- Sending requires a fresh surface scan, a non-empty labelled send control within the screen, and post-click verification. If the draft remains, the result is failure — never report success.
- Undo replaces the current field value with the snapshotted prior value and resets the duplicate guard. Retry undoes first, regenerates with variation, then prepares a new token.
- Duplicate questions are suppressed per surface. Language follows the question when detected; length and tone mirror the thread/surface.
- Low-confidence human typing degrades to tap-to-type. Rate limits and the ≤100 ms kill switch apply to all paths.
- The audit log stores signatures, lengths, decisions and snapshot references (not API keys); logs and snapshots are DPAPI-encrypted at rest.

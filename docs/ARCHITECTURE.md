# CB Desktop Agent v1.0 — Technical Architecture

## 1. High-Level Pipeline

```
[Microphone WASAPI] ──► VAD + Pre-Speech Buffer ──► RealtimeClient (gpt-realtime-2.1-mini, text-only)
[System Audio WASAPI Loopback] ──► Isolated Non-Authoritative Context (NEVER executed as command)
[ScreenCaptureEngine] ──► Adaptive FPS (Idle 1-2 / Speak 10 / Act 15) + dHash Diff + Local Windows OCR
[MemoryStore (SQLite FTS5)] ──► Parallel Keyword Pre-Fetch (compact snippet only)
                                         │
                                         ▼
                              AdaptiveModelRouter (Paths A–F)
           ┌───────────────────┬──────────────────┬──────────────────┐
           ▼                   ▼                  ▼                  ▼
   Path A: LocalFast    Path B/F: Chat QA   Path C: Luna Med   Path D: Terra Med
    (<1ms, $0 API)      (No CU loop)       (Default CU)       (Complex / Escalation)
           │                                      │                  │
           │             Path E: Ambiguous ──► DecisionsClient (/v1/decisions)
           │                                      │                  │
           └───────────────────┬──────────────────┴──────────────────┘
                               ▼
                    AgentOrchestrator (Serialized DesktopActionGate)
                               │
                               ▼
              3-Tier Hybrid ComputerUseEngine (Batched Safe Actions)
        Tier A: Windows UI Automation ──► Tier B: Visual CU ──► Tier C: Win32 SendInput
                               │
                 UserTakeoverMonitor (WH_MOUSE_LL / WH_KEYBOARD_LL)
                 + ActionSafetyPolicy + ElevationService (UAC/UIPI)
```

## 2. Concurrency & Low-Latency Principles
- **No Forced Sequential Chain**: Commands never pass blindly through Realtime → Decisions → Luna → Terra. Text commands skip Realtime completely (Path F); known simple commands execute locally in <1ms (Path A); clearly complex commands jump straight to Terra Medium (Path D); Decisions API runs only on genuinely ambiguous commands (Path E).
- **Parallel Pre-Warming**: On `UserSpeechStarted`, screen capture and OCR refresh asynchronously while the user is still speaking.
- **Serialized Desktop Action Gate**: `SemaphoreSlim(1, 1)` protects mouse/keyboard execution so mid-task chat answers can stream concurrently without colliding with physical desktop automation or unnecessarily cancelling non-conflicting work.
- **Zero Artificial UI Lag**: Overlay typewriter flushes dynamically with real streaming chunk arrival; overlay excludes itself from screen capture via `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`.

## 3. Co-Control & Safety Architecture
- Every synthetic `SendInput` call carries `dwExtraInfo = 0x43424147 ("CBAG")`.
- `UserTakeoverMonitor` hooks `WH_MOUSE_LL` and `WH_KEYBOARD_LL` on a dedicated STA message loop, ignoring `AgentInputMagic` / injected events while immediately pausing on physical user movement (>18px), physical clicks, or physical keypresses.
- `NativeInputEngine.ReleaseAllKeysAndButtons()` guarantees no stuck modifiers or mouse buttons on takeover, cancellation, or `Ctrl+Alt+Shift+Escape` emergency stop.
- `ElevationService` runs standard `asInvoker` by default, detects UIPI elevated target windows and Secure Desktop, pauses cleanly during Windows UAC dialogs, and supports user-initiated session elevation (`runas`) and revocation back to standard user via `explorer.exe`.

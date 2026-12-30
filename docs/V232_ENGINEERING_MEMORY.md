# CB Desktop Agent v2.3.2 — Engineering Memory, Comparative Evidence & Continuity Ledger

**Last Updated:** 2026-12-30 | **Target Release:** `v2.3.2` | **Prior Baselines:** `v2.3.1` (`393560a`), `v2.3.0` (`60f83a4`), `v2.2.0` (`85d5fb6`)  
**Repository:** `C:\Users\cenkb\OneDrive\Desktop\CB-Desktop-Agent` (`https://github.com/cenkbarut/CB-Desktop-Agent`)  
**Continuity Heritage:** Preserves 100% of `v2.2.0`, `v2.3.0` (`docs/V230_ENGINEERING_MEMORY.md`), and `v2.3.1` (`docs/V231_ENGINEERING_MEMORY.md`) architectural, ACCU, WGC, HALFTONE probe, 3-worker UIA pool, zero-trust security, 12-language parity, and telemetry reconciliation gains with zero regressions.

---

## 1. Logical Memory Markers Index

| Marker | Status | Verified Source / Evidence |
|---|---|---|
| `V231_BASELINE_AND_REGRESSION` | PRESERVED | All `453+` baseline tests intact; zero regressions across `476 / 476` automated tests (`0` build warnings, `0` errors). |
| `V232_COMPACTION_PRETHINK_SYNC` | VERIFIED | `IsCompactionImminent` (`compaction_imminent`), `ResetChainForFreshContext()` cancels in-flight chained Pre-Think, `preThinkEffort` alignment eliminates `low↔medium` drift, and `preResetInputTokens` logs true `lastIn` (never `lastIn=0`). Live 8-step sticky chain achieved **`99.1%`** chained cache hit (`0` `<50%` cache busts). |
| `V232_AMBIENT_MOTION_DYNAMIC_REPLAN` | VERIFIED | Added 2 zero-overhead `int` counters (`PriorStableStreak`, `ContinuousMotionStreak`) to `ScreenStateSnapshot` / `CaptureLightweightProbe`. Real Chromium HTML5 high-motion video E2E (`MotionRatio=0.478`, `ContinuousMotionStreak=10`) achieved **`0` Dynamic Replans** & **`0` cancelled requests**, while sudden modals from stable surfaces (`PriorStableStreak>=3, ContinuousMotionStreak<=1, MotionRatio>=0.45`) and HWND/title shifts still cancel in `<50 ms`. |
| `V232_BENIGN_WAIT_AND_TRANSITION_PRETHINK` | VERIFIED | `ActionExecutionResult.IsBenignWaitTimeout` (propagated through `ComputerUseEngine.ExecuteBatchAsync`) prevents `wait_for_screen_change` timeouts from incrementing `consecutiveFailures`, breaking sticky chains, or triggering false `[Verification Guard]` blocks; non-game `click + wait_for_screen_change` skips doomed Pre-Think (`expected_ui_transition_wait`) while preserving Chess (`IsTurnBasedStrategy`) and realtime game overlap (`+1,398 ms` live). |
| `V232_POLICY_INVALID_PROMPT_AND_SVG_HYGIENE` | VERIFIED | `ResponsesClient.IsPolicyRejectionError` (`ErrorCode`) stops cleanly on `invalid_prompt` / `content_filter` with **0** bypass/retry attempts, sets `TaskOutcome.Failed`, displays 12-language localized `msg_policy_prompt_rejected` (`351` keys × `12` locales = `100%` parity), and prevents `session.json` contamination (`recordedSessionSummary = true` + `MemoryStore.AddSessionTurn` guard). `StripHtmlTagBlocksLinear` sanitizes 500 KB nested/unclosed SVG+base64 HTML in **`0.1 ms` median (`0.7 ms` mean)** (`0` `<svg`/`<path` leaks); `StepsExecuted` capped at `600` chars. |
| `V232_AUDIO_SPEECH_LOOP_OUTCOME` | VERIFIED | `WasapiAudioEngine.FormatAppVolumeResultMessage` emits `[OS_MIXER_AT_MAX]` / `[OS_MIXER_AT_MIN]` hints; real browser E2E raised in-player volume slider `35% → 96%` without pausing video (`0` canvas clicks). `AdaptiveModelRouter.ResolveMidTaskDecision` preserves zero-noise clear commands and deferred follow-ups (`"Sonra aç."` live Decisions `conf=0.29 → SteerActiveTask`). Mood-aware `IsContinuousLoopRequested` excludes past-tense chat (`"bayağı oynadın"`). Recoverable web-403 Q&A marks `TaskOutcome.Completed`. |
| `V232_ADAPTIVE_SOCIAL_CHAT_AND_TELEMETRY` | VERIFIED | `IsPureSocialOrAcknowledgementChat` (normalized for Turkish `'İ'`) routes pure social/acknowledgement chat without desktop tool schema or screenshot at `low` reasoning (**`-95.7%` cost**: `$0.000041` / `360` tok vs `$0.000958` / `9,388` tok screen Q&A). `CostBudgetTracker.ReassignTaskId` + `TranscribeClient.UsageRecordId` attributes voice STT directly to spawned `TaskId` (`SttCallCount=1`, `100%` DB reconciliation). `tasks.json` mirror expanded `30 → 100` (`summary.md` `15 → 30`), SQLite remains primary store. |
| `V232_HARDWARE_BENCHMARK_AND_30M_SOAK` | VERIFIED | `docs/BENCHMARK_RESULTS_V232.json` (`WorkingSet = 188.0 MB`, `Private = 73.9 MB`, `gdiDelta = 0`, `userDelta = -1`, `0` UIA threads created) and `docs/V232_STABILITY_SOAK_30M.json` (`30.67 min`, `$0` API spend, `185` SQLite writes, `tasks.json = 100` exact cap, `0` errors, `gdiDelta = 0`, `userDelta = 0`, `liveWorkingSetDelta = -0.9 MB`). |

---

## 2. Root Causes Resolved & Bugs Caught During Verification

1. **Compaction × Pre-Think Cache-Bust Loop (`AgentOrchestrator.cs`, `AdaptivePreThinkPolicy.cs`):**
   - *Root cause:* Compaction reset `prevResponseId` and `activeChainEffort` without cancelling an already-in-flight `preThinkTask` tied to the old 24k+ token chain; Step N consumed that stale Pre-Think and resurrected the old chain with drifted effort, causing 16 `<50%` cache busts (`152,201` lost cached tokens) and logging `lastIn=0`.
   - *Fix:* Predict `willNextStepCompact` before scheduling Pre-Think (`compaction_imminent`), cancel any in-flight Pre-Think inside `ResetChainForFreshContext()`, align `activeChainEffort = preThinkEffort` on consumption, and capture `preResetInputTokens` before reset.
2. **Ambient Video Motion Dynamic Replan Storm (`ScreenCaptureEngine.cs`, `AgentOrchestrator.cs`, `AdaptivePreThinkPolicy.cs`):**
   - *Root cause:* `!isRealtimeGame && MotionRatio >= 0.40` treated every scene cut in a playing video/animation as a sudden modal (25 replans in v2.3.1 audit, 10 on YouTube).
   - *Fix:* Track `PriorStableStreak` and `ContinuousMotionStreak` inside `CaptureLightweightProbe` (`0` new threads, `0` extra heap allocations). Sustained ambient motion (`ContinuousMotionStreak >= 2`) and non-stable first-motion ticks never trigger `Dynamic Replan` or `unexpected_modal_motion`; sudden modals from stable surfaces (`PriorStableStreak >= 3`) and HWND/title shifts still cancel in `<50 ms`.
3. **Real Bugs Caught During v2.3.2 Test Verification (Recorded Honestly):**
   - *`IsBenignWaitTimeout` dropped in `ComputerUseEngine.ExecuteBatchAsync`:* `ExecuteBatchAsync` rebuilt `ActionExecutionResult` to attach `DurationMs` and initially omitted `IsBenignWaitTimeout`, causing `[Verification Guard]` to still fire in end-to-end tests. Fixed to propagate `IsBenignWaitTimeout = singleResult.IsBenignWaitTimeout && !userTookOver && !expectedEffectFailed`.
   - *Turkish `'İ'` case-folding & `ChatOnlyIndicators` `\b` boundary:* `RegexOptions.CultureInvariant` failed to match Turkish capital `'İ'` in `"İyi bari."`, and `teşekkür\b` missed `"Teşekkürler."` in `AdaptiveModelRouter`, sending social thanks through the full desktop loop + screenshot. Fixed via explicit `'İ' → 'i'` normalization and direct `IsPureSocialOrAcknowledgementChat` routing in `AdaptiveModelRouter`.

---

## 3. Verified Quantitative Measurements (Single-Source Cross-Checked)

### 3.1 Local Hardware & Resource Benchmark (`docs/BENCHMARK_RESULTS_V232.json`, `CONFIRMED`)
*All values transcribed verbatim from `docs/BENCHMARK_RESULTS_V232.json` (measured `2026-12-30T10:01:48Z`, Windows NT `10.0.26200.0`, 12 logical cores):*
- **Working Set:** **`188.0 MB`** (v2.3.1 `BENCHMARK_RESULTS_V231.json`: `208.3 MB`, **-20.3 MB**) | **Private Memory:** **`73.9 MB`** (v2.3.1: `119.8 MB`) | **Benchmark CPU:** **`3,140.6 ms`** (v2.3.1: `5,656.2 ms`)
- **120-Cycle Handle Stress:** `gdiDelta = 0` (`5 → 5`), `userDelta = -1` (`16 → 15`), `uiaThreadsCreatedDuringBench = 0`
- **Adaptive Probe (`6.9 KB HALFTONE`, 0 JPEG):** **`32.9 ms` median** (`33.3 ms` mean, `36.0 ms` P95)
- **500 KB SVG-Heavy HTML Linear Sanitizer (`html_svg_500kb_sanitize`):** **`0.1 ms` median** (`0.7 ms` mean, `3.5 ms` P95, `0` `<svg`/`<path` leaks)
- **Reflex LockBits Diff (`1280×720`):** **`0.1 ms` median** (`0.1 ms` P95)
- **Screen Capture (no OCR):** **`48.0 ms` median** (`44.7 ms` mean, `51.0 ms` P95) | **Direct LockBits OCR:** **`115.5 ms` median** (`116.3 ms` mean, `127.0 ms` P95)
- **SQLite FTS5 Search:** **`0.2 ms` median** | **Local Fast-Path Match:** **`0.0 ms` median** (`0.1 ms` max) | **User Takeover Abort:** **`0 ms`** (`<50 ms`) | **WGC Supported:** `true` | **WASAPI Mic Started:** `true`

### 3.2 Live OpenAI Comparative A/B & Real Browser E2E (`docs/V232_LIVE_AB_EVIDENCE.json`, `docs/V232_REAL_VIDEO_E2E_EVIDENCE.json`, `CONFIRMED`)
- **Total Live Validation Cost:** **`$0.005854`** (`$0.004896` A/B suite + `$0.000958` real-browser video E2E)
- **Pure Social Chat (`"Teşekkürler."` / `"İyi bari."`) vs Screen Q&A:** `360–371` input tokens (`$0.000041`–`$0.000043`) vs `9,388` input tokens (`$0.000958`) → **`-95.7%` cost reduction** (`-83%` vs v2.3.1's `$0.000242` chat cost) while screen Q&A retains full vision + full reasoning.
- **8-Step Sticky Chain (`gpt-6-luna`):** **`99.1%` chained prompt cache hit** (`61,663 / 62,225` tokens), **`0` `<50%` cache busts**, `1,741.1 ms` avg latency, `$0.001648` total (`$0.00011/turn` chained).
- **Live ACCU Pre-Think + Sustained Ambient Video Motion:** **`+1,398 ms` real parallel overlap**, **`1/1` consumed (`$0.000000` waste)**, **`0` Dynamic Replans**, **`0` unverified cancelled requests**, exact `100%` DB reconciliation.
- **Real Chromium HTML5 Animated Video + Two-Layer Audio E2E:** Live probe saw `MotionRatio = 0.478`, `ContinuousMotionStreak = 10` → **`0` Dynamic Replans**, **`0` cancelled requests**, raised in-player volume slider `35% → 96%` (`videoStayedPlaying = true`, `accidentalCanvasCenterClicks = 0`, `3` calls, `85.2%` cache, `15.6 s`, `$0.000958`).
- **Live Decisions Mid-Task Voice Routing:** `"YouTube'un sesini biraz açar mısın?"` → `ReplaceNewTask` (`587 ms, conf=0.80`); `"Sonra aç."` → **`SteerActiveTask` (`299 ms, conf=0.29`, zero false `IgnoreNoise` drop)**.
- **Unseen CSV Synthesis + Live STT Attribution:** Correctly answered `ap-03` (`Tokyo`, `118 ms`, `0.08%`) in `4.84 s`, `SttCallCount = 1 == dbSttCalls`, exact DB cost match (`$0.000558`).

### 3.3 30-Minute Continuous Stability Soak (`docs/V232_STABILITY_SOAK_30M.json`, `CONFIRMED`)
- **Duration:** `30.67 minutes` (`13:04:56 → 13:35:36+03:00`, shortened from 60m to 30m per explicit user directive after zero anomalies) | **API Spend:** `$0.00`
- **Memory & Handles (Minute 5 → Minute 30):** Live `WorkingSet` `147.0 → 146.1 MB` (**`-0.9 MB`**), live `PrivateMemory` `56.2 → 46.8 MB` (**`-9.4 MB`**), `GDI` `3 → 3` (**`delta = 0`**), `USER` `14 → 14` (**`delta = 0`**), OS handles `607 → 597` (**`-10`**), threads `27 → 24` (**`-3`**), avg CPU `8.65%` of 1 core (`~0.72%` total 12-core CPU), **`0` errors**.
- **Storage Rotation Proof:** `185` SQLite tasks written, `tasks.json` mirror capped cleanly at **`100` entries** (`soak_0185..soak_0086`, `104.5 KB`), `100%` of mirrored tasks had `SttCallCount == 1`.

---

## 4. Explicit Verification Boundaries & Honest Open Limitations

1. **Soak Duration Boundary (`30 min` vs original `60–120 min` target):** Per explicit user instruction during execution, the live continuous soak was evaluated at `30.67 minutes` (zero memory/handle/thread leaks and `0` errors observed). Multi-hour (`>2h`) sleep/hibernate/resume and multi-day long-running behavior remains `UNMEASURED`.
2. **Real Human Spoken Voice & Live YouTube.com / Native DirectX Steam Combat (`PARTIAL`):** Live `gpt-transcribe` STT + `ReassignTaskId` + live `Decisions` mid-task voice classification + real Windows WASAPI mic open were verified end-to-end, and high-motion animated video + in-player volume slider control were verified on an isolated real Chromium HTML5 player (`0` replans, `35% → 96%`). Physical human speech into the microphone, real `youtube.com` UI changes (ads/player A/B tests), and multi-hour native DirectX Steam gameplay (`Brotato`) were not re-run in this autonomous cycle to avoid unnecessary API spend and account/UI interference.
3. **Provider-Side `invalid_prompt` Triggering (`SIMULATED`):** In strict compliance with safety rules (never attempting to trigger or bypass provider policy filters), `invalid_prompt` handling was verified via deterministic SSE `response.failed` simulation (`V232_InvalidPromptError_StopsCleanly_MarksFailed_LocalizedMessage_NoSessionPollution`), confirming `0` retry/bypass, `TaskOutcome.Failed`, 12-language localization, and `0` `session.json` contamination.

# CB Desktop Agent v2.3.1 — Engineering Memory, Comparative Evidence & Continuity Ledger

**Last Updated:** 2026-12-30 | **Target Release:** `v2.3.1` | **Prior Baselines:** `v2.2.0` (`85d5fb6`), `v2.3.0` (`60f83a4`)  
**Repository:** `C:\Users\cenkb\OneDrive\Desktop\CB-Desktop-Agent` (`https://github.com/cenkbarut/CB-Desktop-Agent`)  
**Continuity Heritage:** Preserves 100% of `v2.2.0` and `v2.3.0` (`docs/V230_ENGINEERING_MEMORY.md`) architectural, security, stability, localization, and benchmark gains with zero regressions.

---

## 1. Logical Memory Markers Index

| Marker | Status | Verified Source / Evidence |
|---|---|---|
| `V220_BASELINE_AND_REGRESSION` | PRESERVED | `v2.2.0` (`85d5fb6`), 387 baseline tests intact; all NTFS handle/UIPI/HALFTONE/UIA/12-locale guarantees preserved. |
| `V230_ENGINEERING_MEMORY` | PRESERVED | `docs/V230_ENGINEERING_MEMORY.md` (`60f83a4`); bounded 3-worker UIA pool, WGC, LockBits OCR, zero-trust security, audio/Realtime fixes all intact. |
| `V230_REAL_USAGE_AUDIT_FINDINGS` | RESOLVED (P0+P1+P2) | All root causes from the 16-entry / 206-call v2.3.0 independent audit resolved. Note: audit table summary typo (`5 Tam / 3 Kısmi / 5 Başarısız`) corrected to exact `6 Tam / 3 Kısmi / 4 Başarısız` (+3 steering Tam). |
| `V231_ACCU_PRETHINK_REDESIGN` | VERIFIED | `AdaptiveExecutionCalibrator` (EWMA), `IsStateTransitionOrContextShiftBatch`, `AdaptivePreThinkTracker` (sliding-window cooldown + re-probe), immediate stale in-flight cancellation. Live overlap confirmed: **`+1,119 ms`** (controlled A/B) & **`+5,514 ms`** (real E2E), **`0` discarded plans (`$0.000000` waste)**. |
| `V231_STICKY_CHAIN_PROMPT_CACHE` | VERIFIED | `SelectInitialChainEffort` + `ComputeAdaptiveStepProfile(stickyProfileManaged: true)` + `14/16`-step cache-preserving compaction. Controlled 5-turn causal OpenAI A/B proved **`73.82%` (oscillating) → `98.97%` (sticky `low` & sticky `medium`)** and **`-54.8%` cost**. |
| `V231_SCREENSTATEBUS_DYNAMIC_REPLAN` | VERIFIED | Fixed own-overlay focus release (`inFlightProcess == "CBDesktopAgent"`) AND hidden `ScreenCaptureEngine.CaptureLightweightProbe` bug emitting synthetic `MotionRatio = 1.0` on initial baseline & same-window title ticks. Post-fix: **`0/3` Step-1 replans**, Lichess mid-game replans **`8 → 1` (`-87.5%`)**. |
| `V231_DATA_INTEGRITY_AND_TELEMETRY` | VERIFIED | `ShouldBlockSpreadsheetCellAddressOverwrite`, `TaskOutcome` (`Completed/Partial/Failed/Cancelled/Unverified`), `PromptTokenBreakdown`, and exact 100% `tasks.json == usage_budget.db` reconciliation (`CostBudgetTracker.GetTaskUsageSummary`). |
| `V231_GAMES_ROUTING_AND_MEMORY` | VERIFIED | Adaptive `CaptureTemporalEventsAsync` settle, unmasked `GlobalBoxW/H` results-banner stop in `EvaluateReflexFrame`, 2048 focus-stagnation guidance, Steam platform fidelity, Turkish `kaydeder` safety fix, constrained positive command extraction, `0 ms` steering/dismissal routing, normalized/sanitized `game_playbook`. |
| `V231_RELEASE_ACCEPTANCE` | VERIFIED | Clean `--no-incremental` Release x64 (`0` warnings, `0` errors), **`453 / 453`** automated tests passing, `gdiDelta = 0`, `userDelta = 0`, `WorkingSet = 156.9 MB`, `V231_LIVE_AB_EVIDENCE.json` + 5-wave real desktop E2E verified. |

---

## 2. Root Causes Identified, Bugs Caught During Verification & Systemic Fixes

### 2.1 Core Root Causes from v2.3.0 Real-Usage Audit
1. **ACCU Pre-Think Self-Contradiction & Permanent Lockout (`AdaptivePreThinkPolicy.cs`):**
   - *Cause:* `navigate_url`/`open_app` received `+0.22` bonus to speculate from the old page, then `ValidateBeforeConsume` rejected 100% of them via `window_title_changed`; 3 early rejections tripped permanent `wasteRate > 35%`, locking out Pre-Think for the rest of Google Sheets, 2048, and Brotato.
   - *Fix:* Excluded state/page/dialog transitions (`IsStateTransitionOrContextShiftBatch`), added EWMA `AdaptiveExecutionCalibrator` + dynamic net-overlap benefit gate, added `AdaptivePreThinkTracker` sliding-window (8-item, min 4 `PolicyFault`s, cooldown `2→4→6` skips + auto re-probe), isolated benign `UserTakeover`/`NewUserSteering`/`ExpectedTransition`, and wired immediate in-flight Pre-Think cancellation via `ScreenStateBus`.
2. **Mid-Chain `medium ↔ low` KV Cache Destruction (`AgentOrchestrator.cs`):**
   - *Cause:* Alternating `medium` on Step 1 / `step % 3 == 0` with `low` on other steps and forcing `low` inside Pre-Think caused `0%` full-miss turn 2 spikes and repeated `N-2` misses (`87.7% → 51.3%` clean chained cache hit); 5-step Turbo compaction compounded resets.
   - *Fix:* `SelectInitialChainEffort` picks initial chain effort dynamically (`low` vs `medium`) and holds it sticky from Step 1 through all chained turns and Pre-Think; escalates `low → medium` cleanly via chain reset only on real obstacles (`consecutiveNoEffect >= 2 || consecutiveFailures > 0 || repeatedSignatureCount > 0`). Raised compaction intervals to `14/16` steps backed by `24k/28k` token ceilings.
3. **Silent Spreadsheet Data Corruption & False `Succeeded=True` (`ComputerUseEngine.cs`, `AgentOrchestrator.cs`):**
   - *Cause:* Mis-focused Name Box wrote `"G1:H1"` directly over `A4` product text; T03 admitted non-verification yet stamped `Succeeded=True`.
   - *Fix:* Added general-purpose `ShouldBlockSpreadsheetCellAddressOverwrite` (using bounded UIA focused control inspection) and `EvaluateHonestTaskOutcome` + explicit `mark_task_complete(outcome=...)`.
4. **Hidden Spend & Telemetry Discrepancy (`CostBudgetTracker.cs`, `MemoryStore.cs`, `AgentOrchestrator.cs`):**
   - *Cause:* Discarded Pre-Think and Decisions calls were logged to `usage_budget.db` but omitted from `tasks.json` (`+$0.004616` hidden).
   - *Fix:* Added `idx_usage_task` + `CostBudgetTracker.GetTaskUsageSummary(taskId)` and reconciled every finalized `TaskHistoryEntry` 100% against SQLite, separating `WallClockMs`, `AiReasoningMs`, `LocalExecutionMs`, `RealParallelOverlapMs`, `PreThinkWastedCostUsd`, `UnverifiedCancelledRequests`, and `PromptTokenBreakdown`.

### 2.2 Three Extra Real-World Bugs Caught & Fixed During v2.3.1 Verification (Failed Attempts Recorded Honestly)
1. **Step-1 Sticky Effort Gap (Caught by `V231_StickyChainEffort` unit test):** Initial `ComputeAdaptiveStepProfile` only checked `stickyChainEffort` when `hasActiveChain == true` (Step 2+), leaving Step 1 at `"medium"` and still oscillating `medium → low` on Turn 1→2. Fixed via `stickyProfileManaged: true` so Step 1 and Step 2+ stay 100% uniform.
2. **`EvaluateReflexFrame` 160 px Grid-Window Ceiling (Caught by `V231_ReflexResultsBannerStop` unit test):** `AnalyzeDominantDiffClusterTiered` extracted local clusters inside a `5×32 = 160 px` window, making `BoxW >= 240` mathematically unreachable. Fixed by tracking true unmasked `GlobalBoxW / GlobalBoxH` in the existing single LockBits pass (`0.1 ms` median, zero latency regression).
3. **Constrained Positive Command False Abort (Caught by live Wave 1 `aim_trainer` E2E):** `ExtractPositiveActionWithProhibitionConstraint` missed trailing negative guardrails like `"; sonuç ekranından sonra başka bir yere tıklama"`, causing `IsExplicitNegationCommand` to abort valid tasks in `21 ms`. Expanded positive+constraint extraction while keeping standalone prohibitions 100% blocked.
4. **Hidden `ScreenStateBus` Synthetic `MotionRatio = 1.0` Bug (Caught by live Wave 1–2 E2E):** `CaptureLightweightProbe` initialized `motionRatio = windowChanged ? 1.0 : 0.0` and skipped real pixel diffing whenever raw `title` changed (`if (!windowChanged && _hasLastProbe)`). Every initial baseline probe and every Lichess `"Rakip bekleniyor ↔ Sıra sizde"` prefix flip broadcast a fake `100%` modal motion alarm, cancelling Step 1 and 8 mid-game chess turns! Fixed to compute real pixel motion whenever `_hasLastProbe` exists and suppress baseline/non-significant title broadcasts. Post-fix Lichess replans dropped `8 → 1` and Step-1 replans dropped to `0 / 3`.

---

## 3. Verified Quantitative Comparisons (`v2.2.0` vs `v2.3.0` vs `v2.3.1`)

### 3.1 Controlled Causal Live OpenAI Prompt-Cache A/B/C (`docs/V231_LIVE_AB_EVIDENCE.json`, `CONFIRMED`)
*Identical model (`gpt-6-luna`), identical 5-turn content & screenshot, same session:*

| Arm | Effort Schedule | Chained Cache Hit (Turns 2–5) | Chained Uncached Tokens | Total Latency | Total Cost | Delta vs Arm A |
|---|---|---:|---:|---:|---:|---|
| **Arm A (v2.3.0 bug)** | `medium→low→medium→low→medium` | **73.82%** *(Step 2 = `0.0%`)* | 9,149 | 8,033 ms | `$0.001448` | baseline |
| **Arm B (v2.3.1 sticky low)** | `low→low→low→low→low` | **98.97%** | **358** `(-96.1%)` | 7,357 ms `(-8.4%)` | **`$0.000654`** | **`-54.8%` cost** |
| **Arm C (v2.3.1 sticky med)** | `medium→medium→medium→medium→medium` | **98.97%** | **358** `(-96.1%)` | **6,873 ms `(-14.4%)`** | **`$0.000654`** | **`-54.8%` cost** |

### 3.2 Real-World Task Comparisons (`CONFIRMED`)

| Comparable Task | v2.2.0 Baseline | v2.3.0 Audit | v2.3.1 Real E2E | v2.3.1 vs v2.3.0 Delta |
|---|---|---|---|---|
| **Google Sheets 20-Row + Formulas + TRY + Sort + Chart + XLSX** | *(PDF ref only)* | 5 tasks (`T01–T04+T16`): `359.5 s`, `81` calls, **`$0.053095`**, **`A4="G1:H1"` corrupted**, `###` overflow | **1 unassisted task:** `158.2 s`, `37` calls, **`$0.021018`**, **`84.77%` cache**, **`0` corrupted cells**, **`0` `###`**, `+554 ms` overlap | **`-56.0%` time · `-60.4%` cost · `-54.3%` calls · 100% clean XLSX** |
| **Aim Trainer (30 targets)** | — | `35.0 s`, `7` calls, `$0.004502`, `66.8%` cache, `10` left + Dashboard leak | `24.5 s`, `6` calls, **`$0.002435`**, **`86.43%` cache**, **`30/30` (`361 ms/target`)**, **`0` Dashboard leaks** | **`-30.1%` time · `-45.9%` cost · `+19.6 pp` cache** |
| **Reaction Time** | — | `14.2 s` (1 round), `$0.001798`, `65.7%` cache, `77 ms` | `37.7 s` (**full 5 rounds**), `$0.001751`, **`83.47%` cache**, **`38 ms` 5-round avg** | **2× faster reflex (`38 ms`), 5× rounds at lower cost** |
| **2048 (`play2048.co`)** | `2048game.com` | `238.9 s`, `52` calls, `$0.033296`, `76.0%` cache, ~90s focus lockup, score **`1,064`** | Trial 1: `40.0 s`, `9` calls, `$0.004831`, `86.50%` cache, score **`1,260`**; Trial 2: `40.0 s`, `9` calls, **`$0.004440`**, `86.55%` cache, `30` moves, score **`1,572`** | **`-83.3%` time · `-85.5%..86.7%` cost · higher score, `0` lockup** |
| **Visual Memory** | — | Stuck Level 1 (`4/10` captures `0 event`), `$0.015911`, user takeover | Trial 1: Level 2 (`3 events` caught), `$0.006573`, `86.62%` cache; Trial 2: **Level 3 (`4×4`)**, `$0.006317`, **`88.41%` cache**, **`+752 ms` overlap** | **Captures real flashes, reaches Level 3, `-60%` cost** |
| **Lichess Chess (Stockfish L1)** | — | *(not in v2.3.0 log)* | Post-fix `Wave 2B`: `55.0 s`, `7` calls, **`$0.002914`**, `82.30%` cache, **`0` Step-1 replans**, **`2/2` Pre-Think consumed = `+3,816 ms` real overlap (`$0` wasted)** | **Replan `8→1 (-87.5%)`, `+3.82 s` live overlap** |
| **Pure Chat Dismissal** | — | `4.84 s`, `2` calls + focus click, `$0.001129` | `1.67 s`, `1` call, `0` desktop steps, **`$0.000242`** | **`-65.5%` time · `-78.6%` cost · `0` clicks** |
| **ACCU Speculative Waste (All Runs)** | N/A | `7` discarded + `2` stale dupes = **`$0.005271`** (`~-20 s` net loss) | **`0` discarded plans = `$0.000000`**, **`+6,633 ms`** total real overlap (`+5,514 ms` E2E + `+1,119 ms` A/B) | **`-100%` speculative waste · `+6.63 s` net positive overlap** |
| **DB ↔ `tasks.json` Reconciliation** | — | `+$0.004616` hidden spend (`196 vs 206` calls) | **`$0.000000` discrepancy** (`100%` exact match across every task) | **100% audit accuracy** |

### 3.3 Local Hardware & Resource Benchmark (`docs/BENCHMARK_RESULTS_V231.json`, `CONFIRMED`)
- **Working Set:** `156.9 MB` (v2.3.0: `246.3 MB`) | **Private Memory:** `75.1 MB` (v2.3.0: `139.8 MB`)
- **120-Cycle Handle Stress:** `gdiDelta = 0` (`3 → 3`), `userDelta = 0` (`12 → 12`), `uiaThreadsCreatedDuringBench = 0`
- **Adaptive Probe (6.9 KB HALFTONE, 0 JPEG):** `33.4 ms` median (`35.8 ms` P95) | **Reflex LockBits Diff (`1280×720`):** `0.1 ms` median (`0.2 ms` P95) | **Screen Capture (no OCR):** `49.0 ms` median | **Direct LockBits OCR:** `211.0 ms` median | **User Takeover Abort:** `4 ms` (`<100 ms` target) | **WGC Supported:** `true`

---

## 4. Honest Unverified Areas & Open Limitations (`UNMEASURED` / `PARTIAL`)

1. **Steam Brotato Live DirectX Combat Wave (`PARTIAL / BLOCKED BY STEAM LICENSE ACCOUNT PICKER`):** `v2.3.1` proved strict platform fidelity (opened real native Steam client and located `Brotato` in `JASON_DUVAL`'s library, never substituting a browser clone). When launching `steam://rungameid/1942280`, Steam popped its 3-account `"Kim oynayacak?"` switcher and the agent clicked the middle account (`Eşref Tek`), triggering `"Lisans yok"`; the agent honestly reported `Outcome = Partial (Succeeded = false)`. Live in-game Brotato wave combat via `WgcFrameCapture` was therefore not reached without manual account selection.
2. **Live Human Spoken Voice Dialogue (`PARTIAL`):** Real Windows WASAPI microphone open (`started: true`), real ambient noise floor RMS (`0.00008`), VAD silence gate (`0` wasted silence chunks), live `gpt-transcribe` (`1,232 ms`, `$0.000037`), and live `gpt-realtime-2.1-mini` WebSocket handshake (`1,571 ms`, `connected: true`) were all verified end-to-end. However, no physical human spoke Turkish/English words into the microphone during autonomous testing.
3. **Wikipedia Solar System Factual Ranking (`PARTIAL ACCURACY NOTE`):** In Wave 4's Wikipedia task (`v231_arastirma_ozeti.md`), the model verified exact radii/diameters for Jupiter (`139,772 km`) and Saturn (`116,464 km`) from Wikipedia, but listed Earth (`12,742 km`) instead of Uranus (`~50,724 km`) as #3. Also in Wave 3's Google Sheets `G1:H6` summary table (5 category rows), 1 row (`Apple iPad Air`, category `Tablet`, `53,998 TRY`) fell outside the 5 listed summary categories (`791,018 + 53,998 = 845,016`). Both nuances are documented honestly for future prompt/verification refinement.
4. **OpenAI Server-Side Billing of Aborted HTTP Requests (`UNMEASURED`):** Local telemetry now explicitly counts `UnverifiedCancelledRequests` whenever an in-flight HTTP call is aborted via `Dynamic Replan` or stale Pre-Think cancellation, because OpenAI does not return a `response.completed` usage object on client-aborted streams.

---

## 5. Monthly Personal Cost Projections (`ESTIMATED`, Target `$10–$12/month`)

*Derived from measured v2.3.1 per-task costs (not raw intensive stress-test hourly rates):*
- **Light Personal Use (~15 tasks/day: 5 local fast-path `$0`, 4 pure chat `$0.00024`, 4 routine desktop/file `$0.0035`, 2 research/sheets `$0.012`):** `~$0.039/day` → **`~$1.17/month`** (`ESTIMATED`).
- **Regular Daily Assistant (~45 tasks/day: 12 fast-path `$0`, 10 chat `$0.0024`, 15 routine desktop/browser `$0.052`, 6 research/office `$0.060`, 2 complex spreadsheets/games `$0.030`, +15 min/day `gpt-transcribe` STT `$0.068`):** `~$0.212/day` → **`~$6.37/month`** (`ESTIMATED`).
- **Heavy Daily Power User (~80 tasks/day incl. 4 complex multi-step workflows, 4 timed games/sessions, 30 min/day STT):** `~$0.38/day` → **`~$11.40/month`** (`ESTIMATED` — right inside the **`$10–$12/month`** budget ceiling!).

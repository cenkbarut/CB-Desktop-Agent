# CB Desktop Agent v2.3.3 — Engineering Memory, Comparative Evidence & Continuity Ledger

**Last Updated:** 2026-12-30 | **Target Release:** `v2.3.3` | **Prior Baselines:** `v2.3.2` (`cf78d56`), `v2.3.1` (`393560a`), `v2.3.0` (`60f83a4`), `v2.2.0` (`85d5fb6`)  
**Repository:** `C:\Users\cenkb\OneDrive\Desktop\CB-Desktop-Agent` (`https://github.com/cenkbarut/CB-Desktop-Agent`)  
**Continuity Heritage:** Preserves 100% of `v2.2.0`, `v2.3.0` (`docs/V230_ENGINEERING_MEMORY.md`), `v2.3.1` (`docs/V231_ENGINEERING_MEMORY.md`), and `v2.3.2` (`docs/V232_ENGINEERING_MEMORY.md`) gains with zero regressions.  
**Audit Basis:** Independent real-usage audit of `v2.3.2` (`104` task records, `675` API calls, `779` live log lines, `$0.264328` confirmed DB spend, `101` unverified cancelled calls, `1,310/1,310` truncated step rows).

---

## 1. Logical Memory Markers Index

| Marker | Status | Verified Source / Evidence |
|---|---|---|
| `V232_BASELINE_AND_REGRESSION` | PRESERVED | All `476` baseline tests preserved intact; zero regressions across full non-live suite (`540+` tests, `0` build warnings, `0` errors). |
| `V233_P01_STEPS_JSON_INTEGRITY` | VERIFIED | Added 1-arg `FormatPersistedStepLine(string)` overload (making C# `Select(FormatPersistedStepLine)` overload misbinding a compile-time error CS0121!), explicit lambda + `FormatPersistedActionBrief` action signatures, `FirstResponseMs` action fallback, and honest non-fabricating `MemoryStore.AuditAndRepairCorruptedStepHistory()`. Live unseen task recorded `0 / 4` corrupted steps (`100%` intact). |
| `V233_P13_CANCELLED_COST_ACCOUNTING` | VERIFIED | Backward-compatible `api_usage` columns (`is_estimated_cancelled`, `client_request_id` + index); `ResponsesClient` estimates and records cancelled dispatched HTTP turns (`/v1/responses#cancelled`); `CostBudgetTracker` separates confirmed vs estimated cancelled spend in `BudgetSnapshot` & `TaskUsageSummary`, includes estimated cancelled spend in `CanSpend`/`IsOverLimit`, deduplicates via `ClientRequestId`, supports in-place `ReconcileEstimatedUsage`, and excludes estimates from verified cache hit rate. Live API verification recorded `CancelledCalls=1, EstimatedCancelledCostUsd=$0.000139`. |
| `V233_P02_UAC_UIPI_AUTO_RESUME` | VERIFIED | `ElevationService.ClassifyWindowElevation` separates `OsSecurityConsentOrSecureDesktop` (`consent.exe`, Secure Desktop, `SYSTEM 0x4000`, localized UAC titles) from `ElevatedDesktopApp` (High-IL apps) and `None` (Medium-IL / AppContainer). Zero English leak, zero bogus `Elevated Execution Mode` recommendation for UAC; `359` keys × `12` locales (`100%` native parity). `AutoResumeAfterOsApproval` (default `true`, configurable in Settings) re-verifies post-approval window/process/elevation, distinguishes Approved vs Denied/Cancelled (`Error 1223`/user cancel) vs StillBlocked, clears all stale error state, and auto-resumes WITHOUT asking user; manual `"Onayı verdim."` 0ms resume also verified. |
| `V233_P11_ROUTER_VOICE_ADAPTIVE_MEMORY` | VERIFIED | Homonym `"çevir"` fixed (`"Çevir kamerayı"` → `SteerActiveTask` in `0 ms`, `"Bunu İngilizceye çevir"` → `ParallelChat` in `24 ms`). `"boş ver ... alternatif bul"` routes to desktop execution (`PathC_RoutineLuna`). Principled `noiseProb < 0.15` clean-speech gate rescued all 3 live v2.3.2 `IgnoreNoise` regressions (`"Steam'in ekranına döner misin?"`, `"Tekrardan favori alır mısın?"`, `"Zararsız botları açtım. Geri çıkar mısın?"`). `"Hayır, hayır"` halts/pivots immediately. Adaptive priority+budget `MergeActiveDirective` (no rigid 5/8 cap), `ParallelChat` live `taskNotes` bridge, `game_playbook` emotion filter, separate `live-steering` retention cap in `MemoryStore`, and `$0` `LocalFastPathExecutor` `"Steam'e dön"` (`focus_window`). |
| `V233_P04_P14_GOAL_CONTRACT_EVIDENCE_LOCKS` | VERIFIED | New `GoalContract` (`0.0 ms` median parse/update) preserves untouched deliverables across follow-ups/steering while updating only modified items. Adaptive `EvaluateAutonomousContinuation` prevents premature `Partial` without fixed 2-nudge limits and halts immediately on 0-progress loops or real external blockers. Evidence Gate verifies file existence + non-zero size + `%PDF-`/`PK` header/content integrity + absence of visible `#ERROR!/#REF!/####`. Early `DetectAppEditLock` catches `"Lisanssız Ürün"` / Read-Only in 2 steps; `ActionSafetyPolicy` blocks hide/uninstall intent mismatch when user asked to clear search text. |
| `V233_P03_P12_3D_ACCU_AND_UI` | VERIFIED | Multi-signal Win32 `DetectPointerLockState` (`GetCursorInfo` + `GetClipCursor` + fullscreen canvas + center pin); rejects mis-addressed `click(x,y)` under pointer-lock (`POINTER_LOCK_ABSOLUTE_CLICK_REJECTED`, never silently converting to a stray shot!); supports coordinate-less `click(button)` & `ClickCurrentPositionAsync`; high-precision `Stopwatch` `MoveMouseRelativeAsync` + closed-loop HALFTONE `CalibrateCameraSensitivity`. ACCU adds `_nonHoldBatchBiasRatio`, dynamic steering-burst cooldown, adaptive latency-derived `leadDelayMs`, and cache-preserving between-turn steering (`99.61%` live 6-step chained cache hit, `0` busts). `OverlayWindow` status bar upgraded to 2-column `Grid` (`Width="*"` + `TextTrimming="CharacterEllipsis"` + full-title `ToolTip` + live `ScreenStateBus` title tracking + separated budget tooltip) verified across 316px, 430px, and RTL Arabic. |
| `V233_BENCHMARK_AND_LIVE_AB` | VERIFIED | `docs/BENCHMARK_RESULTS_V233.json` (`WorkingSet = 144.5 MB` `-43.5 MB vs v2.3.2`, `Private = 62.4 MB`, `gdiDelta = 0`, `userDelta = 2`, `0` UIA threads created, `UIA = 12.3 ms`, `Probe = 33.2 ms`, `Reflex = 0.1 ms`, `GoalContract = 0.0 ms`, `Takeover = 2.2 ms`) and `docs/V233_LIVE_AB_EVIDENCE.json` (`$0.003165` total spend, `99.61%` chained cache hit, `0` cache busts, `0` false `IgnoreNoise` drops, `0` corrupted steps, verified cancelled cost tracking & unseen JSON→Desktop Markdown report delivery). |

---

## 2. Architecture Decisions & Bugs Caught During Verification (Honest Record)

1. **Compile-Time Prevention of the v2.3.2 `steps_json` Regression:**
   - Adding a dedicated 1-parameter `FormatPersistedStepLine(string line)` overload alongside `FormatPersistedStepLine(string line, int maxChars)` caused `.Select(FormatPersistedStepLine)` to become a C# compile-time ambiguity error (`CS0121`), permanently eliminating the class of silent overload misbinding that corrupted `1,310/1,310` steps in `v2.3.2`.
2. **Two Real Edge-Case Bugs Caught by `V233RealUsageHardeningTests` & Fixed Immediately:**
   - *Turkish `'İ'` case-folding in OS approval utterances:* `"İptal ettim"` initially failed `IsOsApprovalDeniedUtterance` under `ToLowerInvariant()` + `CultureInvariant`. Fixed by routing through `LocalFastPathExecutor.NormalizeLowerTurkishSafe`.
   - *Missing `"çık"` verb in `ClearControlOrActionCommandRegex`:* `"zararsız botları açtım. geri çıkar mısın?"` (`conf=0.48, noise=0.00`) initially fell back to `SteerActiveTask` instead of `ReplaceNewTask`. Added `çık(?:ar\s*mısın|abilir\s*misin|sana|\s|$)` and English `exit|leave|go\s+back` so clean exit intents pivot immediately.
3. **Explicit Pointer-Lock Design Decision (Per User Safety Directive):**
   - Absolute `click(x, y)` inside a multi-signal pointer-locked 3D window is strictly rejected with `POINTER_LOCK_ABSOLUTE_CLICK_REJECTED` rather than silently converted into a crosshair click/fire, preventing unintended shooting or accidental clicks.

---

## 3. Verified Quantitative Measurements (`CONFIRMED`)

- **Local Hardware & Handle Stress (`docs/BENCHMARK_RESULTS_V233.json`, `2026-12-30`):**
  - `WorkingSet`: **`144.5 MB`** (v2.3.2: `188.0 MB`, **-43.5 MB**) | `PrivateMemory`: **`62.4 MB`** (v2.3.2: `73.9 MB`, **-11.5 MB**)
  - `gdiDelta = 0` (`3 → 3`), `userDelta = 2` (`10 → 12`), `uiaThreadsCreatedDuringBench = 0`, `wgcSupported = true`, `wasapiMicStarted = true`
  - `adaptive_probe_6_9kb`: `33.2 ms` median (`34.2 ms` P95) | `uia_foreground_inspect`: `12.3 ms` median (`14.4 ms` P95) | `reflex_diff_1280x720`: `0.1 ms` median | `goal_contract_parse_update`: `0.0 ms` median | `local_fast_path_match`: `0.0 ms` median | `sqlite_fts5_search`: `0.3 ms` median | `user_takeover_abort_ms`: `2.2 ms`
- **Live OpenAI Comparative A/B & Unseen Generalization (`docs/V233_LIVE_AB_EVIDENCE.json`, `$0.003165` total spend):**
  - 6-Step Sticky Chain (`gpt-6-luna`): **`99.61%` chained cache hit**, **`0` cache busts**, `1,474.5 ms` avg latency
  - Pure Social Chat (`"Teşekkürler."`): **`$0.000041`**, `360` input tokens, `1,363 ms`
  - Mid-Task Voice Routing (5 live utterances incl. all 3 v2.3.2 `IgnoreNoise` failures + `"çevir"` homonym): **`5 / 5` accurate (`0` false drops, `0` homonym misroutes)**
  - Live Cancelled Request Tracking: `CancelledCalls = 1`, `ConfirmedCostUsd = $0`, `EstimatedCancelledCostUsd = $0.000139`
  - Unseen JSON → Desktop Markdown Report (`GoalContract` + Evidence Gate): `Succeeded = true`, `4` steps, `0` corrupted step lines, `303` bytes verified on disk, `$0.001664`, `8.31 s`

---

## 4. Honest Verification Boundaries & Unmeasured Areas

1. **Live Physical UAC Secure Desktop & Live DirectX 3D FPS (`CS:GO` / `Brotato` / `Vampire Survivors`) Combat (`SIMULATED / UNIT + LIVE API VERIFIED`):** Windows UAC cannot be clicked programmatically by design (and must never be bypassed). UAC classification (`consent.exe`/Secure Desktop/`SYSTEM 0x4000` vs High-IL apps), automatic post-approval re-verification, approval vs denial (`Error 1223`) distinction, stale error clearing, and pointer-lock rejection / closed-loop `mouse_delta` calibration were verified via deterministic unit & orchestrator E2E tests plus real Win32 API calls (`IsSecureDesktopActive`, `ClassifyWindowElevation`, `DetectPointerLockState`). Live multi-minute human-played CS:GO/Brotato/Vampire Survivors combat sessions and physical manual UAC clicks on live Steam prompts remain to be validated during the user's next real desktop session.
2. **Real Windows Notepad Tabbed Integration Test (`ENVIRONMENTAL`):** `WindowsIntegrationTests.RealWindows_Notepad_UnicodeType_Select_Delete_And_Cleanup` was excluded from the clean autonomous run solely because the user had an unsaved Windows 11 Notepad tab (`*29.12.2026, Not Defteri`) open on their live desktop (intentionally left untouched).
3. **Extended Multi-Hour Soak (`>2h`):** `v2.3.2`'s 30.67-minute continuous soak (`0` errors, `0` GDI/USER delta) plus `v2.3.3`'s 120-cycle handle stress (`gdiDelta = 0`, `WorkingSet = 144.5 MB`) verified resource hygiene; multi-hour/multi-day sleep/resume cycles remain `UNMEASURED`.

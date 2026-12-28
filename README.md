# CB Desktop Agent v1.6.0

**Developed by Cenk Barut**  
Target Platform: Windows 10 (Build 19041+) & Windows 11 x64 (.NET 10 / WPF)

Modern, multilingual, economical, adaptive Windows AI Computer Use Agent powered by your own OpenAI API key (BYOK), with **text-only animated streaming responses** (AI voice output / TTS permanently disabled).

## What's New in v1.6.0

- **Universal Dynamic-Title Normalization & Continuous Local `rapid_click` (R1):** `IsSignificantTitleChange` normalizes live-ticking tab counters (`55 cookies` ↔ `11,088 cookies`, clock timers, percentages, currency tickers, Chromium memory usage badges) while preserving real page/tab/episode navigation — eliminating false `Pre-Action Stale Guard` aborts and premature `rapid_click` stops. Adds `rapid_click(continuous=true)` (`~45–50 CPS` local `$0` burst with zero cloud freezes until stopped, Takeover, or page navigation).
- **Strict Single-Resolution Coordinate Space Invariant (R2):** Removes mid-task `1280 px` ↔ `960 px` resolution switching so every full-screen snapshot, UIA `click=(x,y)`, and `TASK_SCRATCHPAD` entry stays on the exact same 1:1 coordinate grid (`0` scale drift).
- **Option A Hybrid Routing (0 ms Idle Decisions) & Smart `negation-guard` (R3):** 100% of typed commands and full 4+ word spoken commands bypass the blind text-only Decisions API (`-300..1000 ms` latency), going straight to `gpt-6-luna` with screen + tools (or 0 ms read-only chat for clear questions like `"ne buldun?"` / `"şu ana kadar ne yaptın?"`), permanently eliminating toolless chatbot refusals on `"bu testi yapar mısın?"` and `"evet hadi hızlıca"`. Reserves Decisions strictly for short 1–3 word voice mic-noise gating (`"Tam kroma."`) and parallel mid-task free-form speech classification. Refines `negation-guard` so conversational assistant feedback (`"bana birdaha böyle sorular yazma"`) never triggers robotic cancellation while preserving 100% strict desktop action prohibitions.
- **Smooth Single-Tab Browser Research & Obstacle Persistence (R4):** `navigate_url` waits cleanly past placeholder titles (`"Yeni Sekme"`, `"New Tab"`, `"Adsız"`, `"about:blank"`) until the real destination page loads; opens ONE research tab (`new_tab=true`) and reuses it (`new_tab=false`) instead of spawning duplicate Google tabs; adds tab-switch & clipboard-copy settle plus a smart search-result link-click peek to prevent stale-guard round-trip waste; resets the fruitless search counter whenever a real article/site is opened and read; enforces dismissing cookie/ad banners and scrolling to read full content before summarizing.
- **Accurate Task Outcome Accounting & Anti-Passive Prompts (R5):** Records `live-steering` updates cleanly as `Succeeded = true`, accurately marks verified direct-text answers and Option A conversational replies as succeeded (while keeping `VERIFICATION_GUARD` 100% strict after errors), and explicitly forbids passive `"click Start / send a screenshot"` responses.

## What's New in v1.5.0

- **Smooth, Tab-Preserving Browser Research Engine (`navigate_url` & Clean UIA Tab Strip, Q1):** Adds a dedicated zero-race `navigate_url(url, new_tab)` action using atomic clipboard Omnibox pasting (strictly blocking `javascript:`, `data:`, `file:`, `shell:` schemes), filters `EnumerateBrowserTabs` strictly to the top browser tab strip (excluding in-page DOM tabs like `"İngilizce"`, `"Türkçe"`, `"Desktop"`, `"Mobile"`), adds exact 1-based `browser_tabs(mode="switch", tab_index=N)`, preserves user tabs via `new_tab=true` during web research, and enforces a 12/18-step web-search budget guard so dead-end searches pause cleanly instead of looping for 90 steps.
- **Zero-Gap Temporal Sequence & Double-Count Lock (`click_sequence_before_watch`, Q2):** Executes the previous level's answer clicks locally (`75 ms`/click) and transitions with `0 ms` cloud gap straight into recording the next level's flashes; adds spatial+timing fade-out lock (`ShouldRecordTemporalFlashEvent`) so white→gray tile decay never double-counts a single flash as two events.
- **Local High-Speed Burst Clicker & Stroop/Visual-Reasoning Guard (`rapid_click`, Q3):** Adds `rapid_click` (`~45–50 CPS` local `$0` burst clicking with instant stop on User Takeover, window switch, or results-screen transition), preserves `reasoning.effort = "medium"` on Stroop/Color Match, Verbal Memory, quiz, and survey pages (and whenever actions repeat), and trims routine Step 2+ capture latency via `960 px` routine scaling and smart `2600 ms` UIA cache TTL.
- **Explicit User Obedience & `$0` Cursor-Aside Move (Q4):** Explicit user requests to move the cursor aside (`"İmreci çek bakayım bir, boş yere"`, `"İmleci boş bir yere götür sadece"`, `"Fareyi kenara çek"`) are honored in `<10 ms` at `$0` via `move(empty_margin)` instead of being refused by generic efficiency rules; YouTube volume adjustments use native `ArrowDown`/`ArrowUp` directly.
- **Instant `$0` Stops, Polite Turkish Fast-Paths & Mid-Task Status ParallelChat (Q5):** Catches emphatic natural Turkish stops (`"Tamam, yeterli diyorum. Yeterli, yapmana gerek yok."`, `"Neyse dur bekle."`, `"Neyse dur dur dur..."`) in `<1 ms` at `$0`; adds `<5 ms` / `$0` fast-paths for `"Bir de bir yeni sekme açar mısın?"`, `"Bir videuyu durdur"`, `"Bir aşağı in bakayım"`, `"Bi yukarı çık"`, and Turkish `'İ'`-initial commands; routes mid-task check-ins (`"Bulamadın mı?"`, `"Bitti mi?"`, `"Ne durumdasın?"`) to instant `ParallelChat` without interrupting active work; routes pure read-only/capability/opinion questions directly to lightweight chat (`0` Decisions calls).
- **Live UIA-Aware Dynamic STT Hints (Q6):** Extracts visible foreground button and tab labels locally at `$0` into the `gpt-transcribe` domain hint prompt, reducing real-world voice mishearings (e.g., `"Save score"`, `"Try again"`, `"Aim Trainer"`, `"Sequence Memory"`, `"Click Speed"`, `"Kanal D"`).

## What's New in v1.4.0

- **Strict Goal Lock & Proactive Obstacle Clearing (P1):** Auto-dismisses blocking Windows shell flyouts (`ShellExperienceHost` Notification/Calendar/Start panels) in `<80 ms` via `ESC` + task-window focus recovery before burning cloud turns, blocks accidental off-task browser tab-strip clicks during single-page tasks, and clears in-path web pop-ups/cookie banners/ads while keeping 3rd-party send, payment, permanent delete, and security confirmations 100% enforced.
- **Deterministic Browser Tab Engine (`browser_tabs` + `middle_click`, P2):** Enumerates all visible browser tabs via UIA, supports `list`, `switch`, `close_matching`, and `keep_only` with Turkish/STT-tolerant fuzzy matching (e.g., `"Kanal D"` ↔ `"kanalda"`), **verifies every keep target exists before closing a single tab** (0 blind destruction), closes unwanted tabs cleanly right-to-left, and blocks `"Diğer sekmeleri kapat"` / `"Close other tabs"` whenever keeping 2+ tabs.
- **Temporal Storyboard Root-Cause Fixes (P3):** Rejects placeholder `(0, 0)` `click_first` coordinates (eliminating accidental clicks on Tab #1), locks full-screen 1:1 coordinate scaling across `IsTemporalStoryboard` frames (eliminating post-storyboard click offset drift), aborts cleanly on unexpected tab/window shifts, and exits early once flashes settle.
- **Upgraded Dominant-Cluster Reflex Motor (`watch_and_click_change`, P4):** Adds atomic `click_first_x/y`, pre-click frame diffing, noise-immune `AnalyzeDominantDiffCluster` bullseye centering (immune to ticking `"Remaining N"` HUD counters), automatic stop on full-page/results transitions (`>=30%` diff), and keeps Step 1 strategy reasoning at `medium` even in Turbo mode (`~50–110 ms`/target at `$0` local cost).
- **Memory Isolation, Compaction, Anti-Hallucination & Loop-Escape Guards (P5):** Stops legacy pixel-click recipe poisoning in `MemoryStore`, fixes back-to-back double compaction via `stepsSinceCompaction` and recursive `session.json` prefix nesting, consumes applied steering updates cleanly, blocks hallucinated `mark_task_complete` calls right after unresolved hard errors (`VERIFICATION_GUARD`), and injects failed-method blacklists so the agent pivots cleanly to alternatives.
- **Mid-Task Noise Gate, Critique Filtering & Polite Turkish `$0` Fast-Paths (P6):** Blocks low-confidence (`<0.55`) `replace_new_task` STT glitches from killing active tasks, filters Turkish/English post-task failure critiques (`"Görev başarısız"`, `"kapatmadı"`, `"didn't close"`) out of desktop routing, and runs natural Turkish navigation commands (`"Bir geri gel bakayım"`, `"Bir sayfa yenile"`, `"Bir tane yeni sekme açar mısın?"`, `"Kapattığım sekmeyi geri aç"`, `"Sonraki/önceki sekmeye geç"`) in `<5 ms` at `$0`.

## What's New in v1.3.0

- **Hybrid Physical Keystroke Engine & Auto Paste-Block Recovery (M1):** Standard ASCII & punctuation (`,`, `.`, `;`, `'`, `?`, `!`) now emit genuine Windows virtual-key + Shift events via `VkKeyScanEx` (while Turkish diacritics & Unicode stay layout-independent via `KEYEVENTF_UNICODE`), eliminating dropped commas/periods in strict Chromium/React apps and typing tests. Supports explicit `type_text(mode='keystrokes')` AND automatically falls back to physical keystrokes when a target app ignores `Ctrl+V` clipboard paste.
- **Temporal Event & Storyboard Vision Tool (M2 — `capture_temporal_events`):** Laptop-cool ROI-only ~20 FPS local capture (`\$0` API cost) records fleeting visual events — flashing memory tiles, disappearing Windows toasts/error pop-ups, quick UI transitions — into ONE numbered Storyboard grid + exact chronological 1:1 `click=(x,y)` coordinate ledger in a single turn (with optional `click_first_x/y` trigger right before recording starts).
- **Zero-Cost Local Visual Reflex Engine (M3 — `watch_and_click_change`):** Executes `~50–180 ms` local reactions inside an authorized window ROI (`mode='fixed'` for color/state triggers, `mode='centroid'` with last-click exclusion radius for spawning targets/pop-ups) under strict `UserTakeoverMonitor` & foreground window locks; natural speed phrases (`seri`, `çabuk`, `anında`, `refleks`, `hızlıca`) enable `Instant` cursor moves cleanly.
- **Short Visual Chain Compaction (M4):** Compacts continuous/turbo visual chains every 5 steps (8 steps / 18k tokens normally) while preserving `TASK_SCRATCHPAD`, eliminating multi-screenshot prefill bloat (`-350..500 ms`/turn).
- **Turkish Conversational Commentary Routing (M5):** Separates 1st-person narration, praise, and commentary (`açacağım`, `geçemedik`, `helal olsun`, `güzel geçti`) cleanly into lightweight chat (`0` Decisions calls, `OK=True`) while keeping explicit imperatives (`hadi başla`) on direct desktop execution.

## What's New in v1.2.5

- **Event-Driven Lightweight Watcher & Pre-Action Stale Guard:** Replaces 15 FPS redundant JPEG/OCR background captures during `Acting`/`Thinking` with a lightweight title+dHash watcher (`ScreenEpoch`, cutting background CPU by ~60–80%) and aborts stale visual clicks before moving the cursor if the page/tab navigated while the model was thinking (while safely ignoring unread badge ticks like `(1)` → `(2)`).
- **Interaction-Prioritized, State-Aware UIA:** Ranks browser `TabItem`s first (with `[selected]` state tags), adds `[checked]`/`[unchecked]`/`[expanded]`/`[collapsed]` states, deduplicates overlapping controls, and raises prompt control visibility to 36 items — dramatically speeding up multi-tab and complex-UI workflows.
- **Async Diagnostics Writer & Grounding Discipline:** Moves `diagnostics.log` disk I/O to a bounded background channel and reinforces zero-hallucination grounding + UIA-first tab control rules.
- **Live Voice UX Fixes & New \$0 Local Fast-Paths:** Preserves actionable follow-ups after repeated negations/abandonment (`"tıklama ona, boş ver. Geri gel..."`), routes read-only screen questions (`"Brave'de ne var?"`, `"ChatGPT ne yazmış?"`) straight to lightweight Q&A (`OK=True`, 0 Decisions overhead), filters low-confidence (`<0.45`) STT steering glitches, distinguishes opening an empty social reply box from sending a message (all real sends/posts remain 100% confirmation-gated), and adds instant `<20 ms` / `\$0` fast paths (`Alt+Left/Right`, `F5`, `Ctrl+T`, `Win+Left/Right`).

## What's New in v1.2.4

- **Zero Double-Wait & Faster Early-Wake (`wait`):** Early-wake threshold lowered from `900 ms` to `350 ms` (probing at `160 ms`), redundant `160 ms` post-click settle eliminated (`0 ms`) whenever a batch already ended with `wait`/`wait_for_screen_change`, fresh wait probe snapshots reused (<140 ms), and normal click/key verify delays tightened (`95 ms` / `45 ms`).
- **Smarter Multi-Action Batch & Wait Hygiene:** Encourages batching all visible independent/sequential actions on the same screen into a single turn and omits unnecessary `wait(...)` calls after local typing, key presses, checkbox clicks, or scrolling (`reasoning.effort = "medium"` strictly preserved).
- **Parallel Perception, Smart OCR & Faster Routine JPEG:** Screen capture and open-window enumeration run concurrently; heavy Windows OCR (~140 ms) is skipped on rich UIA windows (browsers, VS Code, Explorer, Office) while preserved for sparse UIA canvases/games/PDFs; routine turns use fast Bilinear downscaling + leaner JPEG while obstacle/crop turns retain HighQualityBicubic.
- **HTTP/2 Keep-Alive & Direct Routing Polish:** Shared `SocketsHttpHandler` enables HTTP/2 multiplexing, keep-alive pings, and `gzip`/`brotli` compression; clear edit/update/sort/filter desktop verbs bypass the `Decisions API` hop directly into `gpt-6-luna (medium)`.

## What's New in v1.2.3

- **Dynamic Section Completeness Discipline:** Before advancing multi-item pages, forms, checklists, or practice suites (`Next`, `Save & Next`, `Continue`, `İleri`), the agent scans the entire active view and completes all actionable unfinished items first, logging only genuinely non-GUI skips in `progress_note` (\$0 extra cached cost).
- **Interrupted Task Progress Memory:** Unique visited window/page contexts and accumulated `progress_note` milestones are automatically persisted into `tasks.json`, `summary.md`, and `session.json` even when a long run ends via User Takeover, `"dur"` cancellation, loop breaker, or stagnation pause — so follow-up `"what did you do so far?"` questions recall the entire run accurately.
- **HTML5 & Modern UI Drag-and-Drop Engine:** `DragAsync` now emits an 8 px `dragstart` threshold nudge followed by 10–18 smoothly blended waypoints and a 70 ms drop-zone settle so Chromium, React DnD, SortableJS, Kanban boards, and Windows Explorer recognize drags reliably.
- **Boundary-Safe Coordinate Clamping & Tab-Resilient `focus_window`:** `scroll`, `move`, and `drag` safely clamp edge-boundary coordinates (`click` tolerates <=16 px off-by-one rounding while still guarding wild coordinates); `focus_window` falls back across compound site segments and inferred browser/editor suffixes (`- Brave`, `- Chrome`, `- Edge`, `- Visual Studio Code`) if a tab title changes.
- **Workspace Editing Delete Polish & Accurate Change Telemetry:** Preserves 100% strict confirmation/blocking for `Shift+Delete`, permanent deletes, File Explorer, email, messaging, social, and AI apps while avoiding false `delete_selection`/item-edit blocks inside non-sensitive web/editor workspaces; `wait_for_screen_change` logs true change causes (`reason=window_change` / `diff` / `dhash_bits`).

## What's New in v1.2.2

- **Progress-Driven Workflow Continuity:** Long multi-page workflows actively making progress are never arbitrarily halted at step 35; pausing triggers only on genuine stagnation (10 consecutive zero-progress turns) or at a 90-step upper ceiling.
- **Turkish Verb Inflections & Affirmative Continuation Routing:** Commands like `"tıklayıp tüm testleri yap dur diyene kadar"` route directly to desktop execution with zero unnecessary chat detours, and follow-up affirmations (`"evet başla"`, `"izin veriyorum"`) inherit desktop tools and continuous-loop intent seamlessly.
- **Ellipsis-Tolerant Window Focusing & Accurate Upload Signatures:** `focus_window` handles truncated `OPEN WINDOWS` titles (`…` / `[proc]`) on the first attempt, and ping-pong signatures include typed text/line ranges so sequential multi-file uploads (`PNG` → `TXT`) never false-trigger cycle warnings.

## What's New in v1.2.1

- **Ultra-Compact Non-Blocking Floating HUD:** 52×52 orb, slim 316px card (~60% less screen area), icon-first micro control dock that fits strictly inside the card width, 1-click minimize-to-orb (`—`), auto-hiding text command box on `Enter`/`Esc` (so idle auto-shrink works cleanly), and multi-monitor DPI-aware screen-edge clamping.
- **Live Multilingual Step-by-Step Chain Strip:** Shows up to 3 compact live steps (`✓` done / `▸` active) in the user's language at \$0 extra API calls while a task runs, automatically collapsing when finished.
- **Accurate Completion Verification:** Successful OS/UIA deterministic actions (`ui_invoke`, `media_state`, `volume_*`, local file tools) and tasks with verified prior steps never have their `mark_task_complete` summary overwritten by `"Sonuç doğrulanamadı."`.
- **Multi-Session Media Control & WASAPI Audio Resilience:** `media_state(pause)` pauses ALL actively playing Windows SMTC sessions cleanly even when multiple apps are open or screen tracking is off; default mic selection prioritizes `Role.Console`/`Multimedia` (preventing Windows Communications ducking / Bluetooth HFP audio cuts) with automatic capture recovery on device switches.

## What's New in v1.2

- **Process-Aware Safety Policy & Strict 3rd-Party/Payment Confirmation:** Local editors and IDEs (VS Code, Notepad, Word, Excel, Obsidian) are never falsely blocked as messaging boxes when file titles contain words like `Gmail`, `Chat`, or `YouTube`. Task-scoped local file writes/updates run smoothly without nagging, while outbound sends/submissions on Gmail, WhatsApp, Telegram, Instagram, social platforms, 3rd-party AI chats (ChatGPT/Claude/DeepSeek/Gemini), payments/cards, permanent deletes, and security changes always require explicit confirmation.
- **Seamless Focus Continuity & Open-Window Awareness:** Auto-restores focus if the overlay briefly holds it, keeps taskbar/Start shell windows out of `LastExternalWindowHandle`, updates expected targets smoothly across intentional mid-batch window switches (`Alt+Tab`, `open_app`, `Ctrl+O`/`Ctrl+S`, taskbar clicks), and provides `OPEN WINDOWS` context to eliminate blind window switching.
- **Full-Frame Vision Diff & Universal App/Path Resolver:** 64-bit dHash covers both left and right halves of the screen, click verification checks whole-screen changes first, `open_app` expands `%USERPROFILE%`/`Desktop`/`Documents`/`Downloads` and resolves running or installed apps (`VS Code`, `Telegram`, App Paths), and Notepad WinUI `Ctrl+F`/`Ctrl+H` typing works natively.
- **Task Scratchpad, Smart Compaction & Ping-Pong Loop Breaker:** Preserves accumulated working-memory facts across 12-step / token-threshold compaction resets, detects and pivots out of `A ↔ B` oscillation cycles, and adds a non-continuous soft step checkpoint.
- **Safe General Local File & Clipboard Tools:** User-profile-scoped `list_directory`, `read_text_file`, `write_text_file`, and `read_clipboard` tools cut file/report/code workflow steps and API cost by 75–90%.
- **Delta-Prompt Token Economy & True Terra Escalation Gate:** Chained turns omit already-sent static context (~55–60% fewer new input tokens/step) and skip redundant screenshots after pure local file operations; local policy/path/focus notices never trigger unnecessary `gpt-6.1-terra` escalations.

## Architecture Overview

- **`src/CBDesktopAgent.Core`**: Core engine library (`net10.0-windows10.0.19041.0`)
  - `Audio/WasapiAudioEngine.cs`: Independent WASAPI Microphone + WASAPI Loopback System Audio capture, 24 kHz PCM16 resampler, energy VAD, noise gate, pre-speech ring buffer.
  - `Vision/ScreenCaptureEngine.cs`: Adaptive FPS monitor (Idle/Speaking/Acting), multi-monitor/DPI capture, perceptual hash/diff filtering, high-res regional crop, native `Windows.Media.Ocr`, `WDA_EXCLUDEFROMCAPTURE` overlay exclusion.
  - `Automation/`: 3-Tier Hybrid Computer Use Engine (`UiAutomationEngine`, `ComputerUseEngine`, `NativeInputEngine` via Win32 `SendInput` with `AgentInputMagic` tag, `UserTakeoverMonitor` via `WH_MOUSE_LL`/`WH_KEYBOARD_LL` + `Ctrl+Alt+Shift+Escape` emergency stop).
  - `OpenAI/`: Verified 2026 clients — `RealtimeClient` (`gpt-realtime-2.1-mini`, `output_modalities: ["text"]`), `DecisionsClient` (`POST /v1/decisions`, `gpt-6-luna`), `ResponsesClient` (`POST /v1/responses`, SSE streaming, `reasoning.effort: "medium"` for `gpt-6-luna` and `gpt-6.1-terra`, `prompt_cache_key`, native `computer_use` with structured batch fallback), `OpenAiPricingCatalog`, `ModelConnectionValidator`.
  - `Orchestration/`: `AdaptiveModelRouter` (Paths A–F), `LocalFastPathExecutor`, `AgentOrchestrator` (parallel perception, serialized Desktop Action Gate, bounded desktop loop with scoped steering and Terra escalation), `MetricsCollector` (Mean/Median/P95).
  - `Storage/`: `MemoryStore` (SQLite + FTS5 + resilient `memory/` mirror files + context compaction + JSON export) & `CostBudgetTracker` (SQLite usage ledger + daily/monthly USD guardrails).
  - `Security/`: `DpapiSecretStore` (Windows DPAPI CurrentUser encryption + secret redaction), `ActionSafetyPolicy` (high-impact confirmation gating + on-screen prompt-injection guard), `ElevationService` (session-based UAC Elevated Execution Mode respecting UIPI & Secure Desktop).
  - `Localization/`: `LocalizationService` + 12 embedded UTF-8 JSON locales (`tr, en, de, fr, es, it, pt, ru, hy, ar [RTL], zh, ja`).
- **`src/CBDesktopAgent.App`**: WPF desktop application (`CBDesktopAgent.exe`)
  - Floating always-on-top minimalist orb overlay (`OverlayWindow`), 9-step BYOK setup wizard (`SetupWizardWindow`), 12-tab settings window (`SettingsWindow`), task history drawer (`HistoryDrawerWindow`), and System Tray service (`TrayIconService`).
- **`src/CBDesktopAgent.Tests`**: xUnit automated unit tests + live Windows 11 integration tests + local pipeline benchmarks.

## Test conditions

The Windows tests use a temporary Notepad tab and a disposable local browser profile (Chrome or Edge). Run them on an unlocked desktop without concurrent input. With BYOK configured, the live tests use billable API requests and synthetic fixture data. Without BYOK they are reported as skipped. The browser game fixture checks input and state changes on a local page.

## Reproducible Build, Test & Packaging

Requirements: `.NET 10 SDK` (x64) and `Inno Setup 6` (optional, for `CBDesktopAgent_Setup.exe`).

```powershell
# 1. Build Release x64 and run the unit, Windows, replay, benchmark and live API tests
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 2. Publish self-contained win-x64 release (CBDesktopAgent.exe) and compile CBDesktopAgent_Setup.exe
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
```

## Developer Documentation (`docs/`)

- [ARCHITECTURE.md](docs/ARCHITECTURE.md) — Modular system design, concurrency, and data flow
- [API_INTEGRATION.md](docs/API_INTEGRATION.md) — Verified 2026 OpenAI endpoints, schemas, caching, and pricing
- [TEST_PERFORMANCE_COST_SECURITY_REPORT.md](docs/TEST_PERFORMANCE_COST_SECURITY_REPORT.md) — Live Windows 11 test evidence, Mean/Median/P95 benchmarks, cost analysis, security assessment, and known technical limitations

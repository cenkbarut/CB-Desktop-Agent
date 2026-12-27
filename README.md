# CB Desktop Agent v1.0

**Developed by Cenk Barut**  
Target Platform: Windows 10 (Build 19041+) & Windows 11 x64 (.NET 10 / WPF)

Modern, multilingual, economical, adaptive Windows AI Computer Use Agent powered by your own OpenAI API key (BYOK), with **text-only animated streaming responses** (AI voice output / TTS permanently disabled).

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

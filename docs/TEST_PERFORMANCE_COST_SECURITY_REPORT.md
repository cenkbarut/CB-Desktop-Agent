# CB Desktop Agent v1.0 — Test, Performance, Cost & Security Report

Date: 2026-12-26 | Developer: Cenk Barut

## 1. Test Environment & Evidence Scope

- **Live OS Tested**: Windows 11 Home 64-bit (Version 10.0.26300.0), AMD Ryzen 5 5600 (6C/12T), 16 GB RAM.
- **SDK / Build**: .NET 10.0.405 SDK, Release x64, Self-Contained `win-x64`, Inno Setup 6.7.3.
- **Automated Test Results**: **15 / 15 PASSED** (0 failures, 0 skipped) in ~6.3s.
  - **8 Core Unit Tests** (`CoreUnitTests.cs`): DPAPI encryption & secret redaction, Safety policy & prompt-injection guard, SQLite FTS5 + missing-mirror-file resilience + context compaction, 2026 OpenAI pricing math & daily/monthly budget blocking, Adaptive Model Router Paths A–F & Terra escalation, 12-language completeness + Arabic RTL, MetricsCollector Mean/Median/P95, No-TTS/No-raw-persistence invariants.
  - **6 Live Windows 11 Integration Tests** (`WindowsIntegrationTests.cs`): Live screen capture + dHash diff + JPEG + native `Windows.Media.Ocr` + regional crop, live WASAPI microphone device enumeration + live Windows UI Automation inspection, live Elevation/Secure Desktop check, live `WH_MOUSE_LL`/`WH_KEYBOARD_LL` `UserTakeoverMonitor` synthetic-input discrimination (verifying agent `SendInput` does not false-trigger user takeover), isolated temp file/folder Unicode operations, and live Notepad end-to-end Unicode typing (`Türkçe şğüöçıİ`), Save (`Ctrl+S`), Select All (`Ctrl+A`), Delete (`Backspace`), and clean close.
  - **1 Live Windows 11 Benchmark Test** (`PerformanceBenchmarkTests.cs`): Real multi-sample local pipeline timing.

## 2. Measured Local Performance Report (Real Windows 11 Data)

| Metric | Samples (n) | Mean (ms) | Median (ms) | P95 (ms) | Min / Max (ms) |
| :--- | :---: | :---: | :---: | :---: | :---: |
| `local_fast_path_match` | 50 | < 0.1 | < 0.1 | < 0.1 | 0 / 0 |
| `sqlite_fts5_search` (40 entries) | 25 | 0.3 | 0.3 | 0.3 | 0.3 / 0.4 |
| `screen_capture_no_ocr` (Full Screen + Diff + JPEG Q82) | 15 | 62.7 | 62.0 | 85.0 | 45 / 85 |
| `screen_capture_with_ocr` (Full Screen + `Windows.Media.Ocr`) | 5 | 164.2 | 159.0 | 194.0 | 144 / 194 |
| `uia_foreground_inspect` (Live Window Tree) | 10 | 80.7 | 66.1 | 203.0 | 63.4 / 203 |

- Local capture throughput without OCR supports ~15.9 FPS (meeting the 15–20 FPS Acting target on CPU/integrated graphics without GPU dependency).
- Test runner private memory: **48.7 MB** (live `CBDesktopAgent.exe` idle footprint verified separately after publish).

## 3. Unverified / Cloud-Dependent Metrics (Honest Distinction)
Because no paid user OpenAI API key was supplied during automated build verification, the following metrics are **not yet live-measured** and must be verified with a live BYOK key:
- Live cloud latency for `gpt-realtime-2.1-mini`, `/v1/decisions`, `gpt-6-luna`, and `gpt-6.1-terra`.
- Live cloud-driven complex browser/installer task success rate, false-click rate, and Terra recovery rate.
- Live prompt cache hit rate and actual monthly OpenAI invoice totals across real user workloads.
- Physical Huawei MateBook D16 (Intel Core i5-12450H / Intel UHD Graphics) and Windows 10 (Build 19041) matrix verification.

## 4. Analytical Cost Estimate (Based on Verified 2026 Pricing)
Assuming typical personal daily usage (e.g., 40 voice/text commands/day: 10 local fast-path [$0], 15 chat/routine Luna Medium turns [~3k cached + 1k fresh in, 400 out ≈ $0.00033/turn], 10 multi-step Luna tasks [3 turns ≈ $0.0012/task], 5 complex Terra tasks [3 turns ≈ $0.014/task], plus ~5 min/day active mic audio to Realtime Mini [~9,000 audio tokens ≈ $0.09/day]):
- Estimated daily spend: ~$0.18–$0.30/day -> **~$5.40–$9.00/month** (well within the $6–$10/month target and $12/month default guardrail).
- Heavy Terra or continuous voice streaming increases spend proportionally; $12 is a configurable local guardrail, never an unlimited usage guarantee.

## 5. Security Assessment
- **Secret Storage**: Windows DPAPI (`DataProtectionScope.CurrentUser`) with dedicated entropy and `CryptographicOperations.ZeroMemory` cleanup. Regex redaction (`sk-[REDACTED]`) applied to logs, memory, and API error messages.
- **OS Security Boundaries**: Runs `asInvoker` by default; no UAC bypass; detects UIPI and Secure Desktop cleanly.
- **Prompt Injection Defense**: On-screen OCR is delimited as `UNTRUSTED_SCREEN_OCR_DATA` and scanned by `ActionSafetyPolicy.IsSuspiciousScreenPromptInjection`. System audio loopback is strictly separated from microphone input.
- **Dependency Advisory**: `Microsoft.Data.Sqlite 10.0.5` transitively pulls `SQLitePCLRaw.lib.e_sqlite3 2.1.11` (`GHSA-2m69-gcr7-jv3q`). Risk is low because SQLite operates only on local user-owned databases; upgrade when upstream releases a patched SQLitePCLRaw bundle.
- **Code Signing**: Binaries are unsigned; Windows SmartScreen may appear until signed with an Authenticode certificate.

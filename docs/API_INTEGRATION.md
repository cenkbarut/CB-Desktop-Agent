# CB Desktop Agent v1.0 — OpenAI API Integration

Verified against official OpenAI API documentation on **2026-12-26**.

## 1. Model Cadre & Verified Endpoints

| Role | Model ID | Endpoint | Reasoning | Pricing (USD / 1M tokens) |
| :--- | :--- | :--- | :--- | :--- |
| Voice Input / Live Intent | `gpt-realtime-2.1-mini` | `wss://api.openai.com/v1/realtime` | N/A | Audio In `$10.00` (`$0.30` cached), Text In `$0.60` (`$0.06` cached), Text Out `$2.40`, Audio Out **Disabled ($0)** |
| Fast Classification / Routing | `gpt-6-luna` | `POST /v1/decisions` | N/A | Input `$0.10` (`$0.01` cached), Output `$0.50` |
| Default Computer Use & Screen QA | `gpt-6-luna` | `POST /v1/responses` (SSE) | `medium` | Input `$0.10` (`$0.01` cached), Output `$0.50` |
| Complex / Escalated Computer Use | `gpt-6.1-terra` | `POST /v1/responses` (SSE) | `medium` | Input `$1.00` (`$0.05` cached), Output `$5.00` |

Strictly excluded per product requirements: `gpt-live-1.2`, Whisper, local LLMs, and all TTS / audio synthesis.

## 2. Realtime GA Schema (`RealtimeClient.cs`)
- Sends GA `session.update` with `session.type = "realtime"`, `output_modalities = ["text"]` (strictly disabling audio output), `audio.input.format = { type: "audio/pcm", rate: 24000 }`, and `audio.input.turn_detection = { type: "server_vad", ... }`.
- Exposes two Realtime tools: `run_local_command` (instant Path A execution) and `delegate_desktop_task` (handoff to `AgentOrchestrator`).

## 3. Decisions API Schema (`DecisionsClient.cs`)
- Sends `model: "gpt-6-luna"`, `input` (text or multimodal evidence), and typed `questions[]` (`predicate`, `choice`, `score`).
- Parses `answers[]` (`probability`, `choice`, `confidence`, `score`) and records `usage` (`input_tokens`, `cached_tokens`, `cache_write_tokens`, `output_tokens`, `reasoning_tokens`).

## 4. Responses API & Prompt Caching (`ResponsesClient.cs`)
- Uses `stream: true` SSE (`response.output_text.delta`, `response.output_item.done`, `response.completed`).
- Locks `reasoning: { effort: "medium" }` for both `gpt-6-luna` and `gpt-6.1-terra`.
- Uses stable `instructions` and `prompt_cache_key: "cb-desktop-agent-v1-{modelId}"` to maximize OpenAI prompt cache hit rates without padding unnecessary tokens.
- Supports native `computer_use_preview` tool on Terra with automatic transparent fallback to structured batched function calling (`execute_desktop_actions`, `request_regional_zoom`, `escalate_to_terra`, `mark_task_complete`) if an account or model rejects native `computer_use_preview`.

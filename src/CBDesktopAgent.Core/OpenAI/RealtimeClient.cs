using System.Threading.Channels;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using CBDesktopAgent.Core.Models;
using CBDesktopAgent.Core.Security;
using CBDesktopAgent.Core.Storage;

namespace CBDesktopAgent.Core.OpenAI;

public sealed record RealtimeToolInvocation(string CallId, string FunctionName, string ArgumentsJson);

/// <summary>
/// Persistent WebSocket client for OpenAI GPT-Realtime-2.1 Mini (wss://api.openai.com/v1/realtime).
/// - Strictly configures output_modalities: ["text"] ONLY (AI voice output / TTS permanently OFF).
/// - Uses server_vad + near_field noise reduction (no manual double-commit collisions!).
/// - Tracks exact GA Realtime usage (audio_tokens, text_tokens, cached_tokens, reasoning_tokens).
/// - Emits clean tool calls for local fast-path, screen inspection, and desktop task delegation.
/// </summary>
public sealed class RealtimeClient : IDisposable
{
    private readonly AppSettings _settings;
    private readonly DpapiSecretStore _secrets;
    private readonly CostBudgetTracker _budget;

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private Task? _microphoneLoop;
    private Channel<byte[]>? _microphoneQueue;
    internal const int MaxWebSocketMessageBytes = 2 * 1024 * 1024;
    internal static bool IsFrameSizeWithinLimit(long totalBytes) => totalBytes >= 0 && totalBytes <= MaxWebSocketMessageBytes;

    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ClientWebSocket> _toolSessions = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile bool _connected;
    private int _disposed;
    private DateTimeOffset _speechStoppedAt = DateTimeOffset.MinValue;

    public bool IsConnected => _connected && _ws?.State == WebSocketState.Open;

    public event Action? ServerSpeechStarted;
    public event Action? ServerSpeechStopped;
    public event Action? ResponseStarted;
    public event Action<string>? UserTranscriptCompleted;
    public event Action<string?>? TranscriptionFailedOrEmpty;
    public event Action? Disconnected;
    public event Action<string>? AssistantTextDelta;
    public event Action<string>? AssistantTextCompleted;
    public event Action<RealtimeToolInvocation>? ToolCallReceived;
    public event Action<string>? StatusChanged;
    public event Action<string>? ErrorOccurred;

    public RealtimeClient(AppSettings settings, DpapiSecretStore secrets, CostBudgetTracker budget)
    {
        _settings = settings;
        _secrets = secrets;
        _budget = budget;
    }

    public async Task ConnectAsync(string instructions, CancellationToken ct = default, bool transcriptOnly = false)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { await _connectionGate.WaitAsync(ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || IsConnected) return;

            var apiKey = _secrets.LoadApiKey();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                StatusChanged?.Invoke("API key missing");
                return;
            }

            await DisconnectCoreAsync().ConfigureAwait(false);
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var wsUrl = _settings.OpenAiBaseUrl
                .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
                .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/') + $"/realtime?model={Uri.EscapeDataString(_settings.RealtimeModelId)}";

            _ws = new ClientWebSocket();
            _ws.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
            _ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            _ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                await _ws.ConnectAsync(new Uri(wsUrl), deadline.Token).ConfigureAwait(false);
                _connected = true;
                StatusChanged?.Invoke("Realtime connected");

                await SendSessionUpdateAsync(instructions, deadline.Token, transcriptOnly).ConfigureAwait(false);
                var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
                {
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.DropOldest
                });
                var sessionToken = _cts.Token;
                var socket = _ws;
                Volatile.Write(ref _microphoneQueue, queue);
                _microphoneLoop = SendMicrophoneFramesAsync(queue.Reader, socket, sessionToken);
                _receiveLoop = Task.Run(() => ReceiveLoopAsync(sessionToken, transcriptOnly));
            }
            catch (Exception ex)
            {
                await DisconnectCoreAsync().ConfigureAwait(false);
                StatusChanged?.Invoke("Realtime error");
                ErrorOccurred?.Invoke($"Realtime connection failed: {DpapiSecretStore.RedactSecrets(ex.Message)}");
            }
        }
        finally
        {
            try { _connectionGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task SendSessionUpdateAsync(string instructions, CancellationToken ct, bool transcriptOnly)
    {
        if (transcriptOnly)
        {
            await SendJsonAsync(BuildTranscriptOnlySession(_settings), ct).ConfigureAwait(false);
            return;
        }

        var sessionUpdate = new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["type"] = "realtime",
                ["output_modalities"] = new JsonArray("text"), // Strictly TEXT ONLY — NO TTS!
                ["instructions"] = instructions,
                ["audio"] = new JsonObject
                {
                    ["input"] = new JsonObject
                    {
                        ["format"] = new JsonObject
                        {
                            ["type"] = "audio/pcm",
                            ["rate"] = 24000
                        },
                        ["noise_reduction"] = new JsonObject
                        {
                            ["type"] = "near_field"
                        },
                        ["turn_detection"] = new JsonObject
                        {
                            ["type"] = "server_vad",
                            ["threshold"] = 0.55,
                            ["prefix_padding_ms"] = _settings.VadPreSpeechBufferMs,
                            ["silence_duration_ms"] = Math.Clamp(_settings.VadSilenceEndMs, 280, 500),
                            ["create_response"] = true,
                            ["interrupt_response"] = true
                        }
                    }
                },
                ["tools"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "stop_current_task",
                        ["description"] = "HIGHEST PRIORITY. Immediately stop any running desktop task. If the user ALSO asked to do something right after stopping (e.g., 'satranç görevini bırak ve sayfayı kapat' or 'bunu iptal et ve YouTube aç'), ALWAYS put that next command into followup_command!",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["reason"] = new JsonObject { ["type"] = "string" },
                                ["followup_command"] = new JsonObject { ["type"] = "string", ["description"] = "Optional next command to execute immediately after stopping (e.g. 'pencereyi kapat', 'sekmeyi kapat', 'youtube aç'). Leave empty ONLY if user solely said stop." }
                            }
                        }
                    },
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "recall_memory",
                        ["description"] = "Read the user's persistent local SQLite memory & preferences (call whenever user asks about memory, what you remember, past tasks, or preferences).",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Optional keyword or 'all' to list all stored memories" }
                            }
                        }
                    },
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "save_memory",
                        ["description"] = "Save an important user fact, preference, name, or workflow into persistent local SQLite memory whenever user asks to remember something or states a lasting preference.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["topic"] = new JsonObject { ["type"] = "string" },
                                ["content"] = new JsonObject { ["type"] = "string" },
                                ["keywords"] = new JsonObject { ["type"] = "string" }
                            },
                            ["required"] = new JsonArray("topic", "content")
                        }
                    },
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "run_local_command",
                        ["description"] = "Immediately run a direct local Windows command: volume up/down/mute/percent, open app or website URL, scroll down/up, continuous scroll ('dur diyene kadar aşağı kaydır'), close tab/window, copy, paste, undo.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["command"] = new JsonObject { ["type"] = "string", ["description"] = "Short exact user command (max 12 words), e.g. 'sesi yükselt', 'sekmeyi kapat', 'dur diyene kadar aşağı kaydır'" }
                            },
                            ["required"] = new JsonArray("command")
                        }
                    },
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "inspect_screen",
                        ["description"] = "Capture and visually analyze the user's current Windows screen to answer questions about what is visible.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["question"] = new JsonObject { ["type"] = "string", ["description"] = "Concise user question (max 15 words)" }
                            },
                            ["required"] = new JsonArray("question")
                        }
                    },
                    new JsonObject
                    {
                        ["type"] = "function",
                        ["name"] = "delegate_desktop_task",
                        ["description"] = "Execute any visual, multi-step, browser, file, or application control task on Windows using Luna Medium or Terra Medium.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["user_intent"] = new JsonObject { ["type"] = "string", ["description"] = "Short, crisp user goal (max 20 words, do not inflate)" },
                                ["complexity_hint"] = new JsonObject
                                {
                                    ["type"] = "string",
                                    ["enum"] = new JsonArray("routine", "complex")
                                }
                            },
                            ["required"] = new JsonArray("user_intent")
                        }
                    }
                }
            }
        };

        await SendJsonAsync(sessionUpdate, ct).ConfigureAwait(false);
    }

    internal static JsonObject BuildTranscriptOnlySession(AppSettings settings)
    {
        string transcribeModel = string.IsNullOrWhiteSpace(settings.TranscribeModelId)
            ? "gpt-transcribe"
            : settings.TranscribeModelId.Trim();
        var transcription = new JsonObject { ["model"] = transcribeModel };
        var primary = (settings.AiCommandLanguage ?? "auto").Trim().Split('-', '_')[0].ToLowerInvariant();
        if (primary.Length == 2 && primary.All(char.IsAsciiLetter))
            transcription["language"] = primary;

        return new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["type"] = "realtime",
                ["output_modalities"] = new JsonArray("text"),
                ["tool_choice"] = "none",
                ["tools"] = new JsonArray(),
                ["audio"] = new JsonObject
                {
                    ["input"] = new JsonObject
                    {
                        ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = 24000 },
                        ["noise_reduction"] = new JsonObject { ["type"] = "near_field" },
                        ["transcription"] = transcription,
                        ["turn_detection"] = new JsonObject
                        {
                            ["type"] = "server_vad",
                            ["prefix_padding_ms"] = settings.VadPreSpeechBufferMs,
                            ["silence_duration_ms"] = Math.Clamp(settings.VadSilenceEndMs, 280, 500),
                            ["create_response"] = false,
                            ["interrupt_response"] = false
                        }
                    }
                }
            }
        };
    }

    public Task AppendMicrophonePcm24kAsync(byte[] pcmBytes, CancellationToken ct = default)
    {
        if (!ct.IsCancellationRequested && pcmBytes.Length > 0 && IsConnected)
            Volatile.Read(ref _microphoneQueue)?.Writer.TryWrite(pcmBytes);
        return Task.CompletedTask;
    }

    private async Task SendMicrophoneFramesAsync(ChannelReader<byte[]> queue, ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            await foreach (byte[] pcmBytes in queue.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!_budget.CanSpend(0.001m, out _)) continue;
                var msg = new JsonObject
                {
                    ["type"] = "input_audio_buffer.append",
                    ["audio"] = Convert.ToBase64String(pcmBytes)
                };
                await SendJsonAsync(msg, ct, socket).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _connected = false;
            Volatile.Read(ref _microphoneQueue)?.Writer.TryComplete();
            socket.Abort();
            ErrorOccurred?.Invoke($"Realtime microphone send failed: {DpapiSecretStore.RedactSecrets(ex.Message)}");
        }
    }

    public async Task SendFunctionCallOutputAsync(string callId, string outputSummary, bool requestFollowupText = false, CancellationToken ct = default)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(callId) ||
            !_toolSessions.TryRemove(callId, out var socket) || !ReferenceEquals(socket, _ws)) return;
        var item = new JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "function_call_output",
                ["call_id"] = callId,
                ["output"] = outputSummary
            }
        };
        await SendJsonAsync(item, ct, socket).ConfigureAwait(false);
        if (requestFollowupText)
            await SendJsonAsync(new JsonObject { ["type"] = "response.create" }, ct, socket).ConfigureAwait(false);
    }

    private async Task SendJsonAsync(JsonObject obj, CancellationToken ct, ClientWebSocket? expected = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var ws = expected ?? _ws;
        if (ws == null || ws.State != WebSocketState.Open) return;
        var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        try { await _sendLock.WaitAsync(ct).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && ReferenceEquals(ws, _ws) && ws.State == WebSocketState.Open)
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            try { _sendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct, bool transcriptOnly)
    {
        var recentInputItemIds = new Queue<string>();
        var buffer = new byte[32768];
        var currentText = new StringBuilder();
        bool unexpectedDisconnect = false;

        try
        {
        while (!ct.IsCancellationRequested && _ws?.State == WebSocketState.Open)
        {
            try
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                bool frameExceededLimit = false;
                do
                {
                    result = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _connected = false;
                        unexpectedDisconnect = !ct.IsCancellationRequested;
                        StatusChanged?.Invoke("Realtime closed");
                        return;
                    }
                    if (!IsFrameSizeWithinLimit(ms.Length + result.Count))
                    {
                        frameExceededLimit = true;
                        break;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (frameExceededLimit)
                {
                    _connected = false;
                    unexpectedDisconnect = !ct.IsCancellationRequested;
                    StatusChanged?.Invoke("Realtime frame limit exceeded");
                    ErrorOccurred?.Invoke($"Realtime message exceeded {MaxWebSocketMessageBytes / (1024 * 1024)} MB safety ceiling; reconnecting.");
                    try { _ws?.Abort(); } catch { }
                    return;
                }

                var json = Encoding.UTF8.GetString(ms.ToArray());
                var evt = JsonNode.Parse(json);
                if (evt == null) continue;

                string type = evt["type"]?.GetValue<string>() ?? string.Empty;

                switch (type)
                {
                    case "session.updated":
                        StatusChanged?.Invoke("Realtime ready");
                        break;

                    case "input_audio_buffer.speech_started":
                        ServerSpeechStarted?.Invoke();
                        break;

                    case "input_audio_buffer.speech_stopped":
                        _speechStoppedAt = DateTimeOffset.UtcNow;
                        ServerSpeechStopped?.Invoke();
                        break;

                    case "response.created":
                        currentText.Clear();
                        ResponseStarted?.Invoke();
                        break;

                    case "conversation.item.input_audio_transcription.completed":
                    {
                        if (transcriptOnly)
                        {
                            string? itemId = evt["item_id"]?.GetValue<string>();
                            if (string.IsNullOrWhiteSpace(itemId) || recentInputItemIds.Contains(itemId)) break;
                            recentInputItemIds.Enqueue(itemId);
                            if (recentInputItemIds.Count > 64) recentInputItemIds.Dequeue();
                            if (evt["usage"]?["seconds"]?.GetValue<double>() is > 0 and var seconds)
                            {
                                string trModel = string.IsNullOrWhiteSpace(_settings.TranscribeModelId) ? "gpt-transcribe" : _settings.TranscribeModelId.Trim();
                                _budget.RecordUsage(new UsageRecord
                                {
                                    ModelId = trModel,
                                    Endpoint = "/v1/realtime/transcription",
                                    TaskId = itemId,
                                    EstimatedCostUsd = OpenAiPricingCatalog.EstimateTranscriptionCostUsd(seconds, trModel)
                                });
                            }
                        }

                        var transcript = evt["transcript"]?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrEmpty(transcript))
                            UserTranscriptCompleted?.Invoke(transcript);
                        else
                            TranscriptionFailedOrEmpty?.Invoke(null);
                        break;
                    }

                    case "conversation.item.input_audio_transcription.failed":
                    {
                        var reason = evt["error"]?["message"]?.GetValue<string>() ?? "Realtime transcription failed";
                        var safeReason = DpapiSecretStore.RedactSecrets(reason);
                        ErrorOccurred?.Invoke(safeReason);
                        TranscriptionFailedOrEmpty?.Invoke(safeReason);
                        break;
                    }

                    case "response.output_text.delta":
                    case "response.text.delta":
                    {
                        var delta = evt["delta"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(delta))
                        {
                            currentText.Append(delta);
                            AssistantTextDelta?.Invoke(delta);
                        }
                        break;
                    }

                    case "response.output_text.done":
                    case "response.text.done":
                    {
                        var full = evt["text"]?.GetValue<string>() ?? currentText.ToString();
                        currentText.Clear();
                        if (!string.IsNullOrWhiteSpace(full))
                            AssistantTextCompleted?.Invoke(full);
                        break;
                    }

                    case "response.function_call_arguments.done":
                    {
                        var callId = evt["call_id"]?.GetValue<string>() ?? "";
                        var name = evt["name"]?.GetValue<string>() ?? "";
                        var args = evt["arguments"]?.GetValue<string>() ?? "{}";
                        if (!transcriptOnly && !ct.IsCancellationRequested && _ws != null && callId.Length > 0 && _toolSessions.TryAdd(callId, _ws))
                            ToolCallReceived?.Invoke(new RealtimeToolInvocation(callId, name, args));
                        break;
                    }

                    case "response.done":
                    {
                        var respNode = evt["response"];
                        var status = respNode?["status"]?.GetValue<string>() ?? "";
                        if (status == "failed")
                        {
                            var reason = respNode?["status_details"]?["error"]?["message"]?.GetValue<string>() ?? "Realtime response failed";
                            ErrorOccurred?.Invoke(DpapiSecretStore.RedactSecrets(reason));
                            break;
                        }

                        var usage = respNode?["usage"];
                        if (usage != null)
                        {
                            long totalTok = usage["total_tokens"]?.GetValue<long>() ?? 0;
                            if (totalTok > 0)
                            {
                                var inDet = usage["input_token_details"];
                                var outDet = usage["output_token_details"];
                                var cachedDet = inDet?["cached_tokens_details"];

                                long textIn = inDet?["text_tokens"]?.GetValue<long>() ?? (usage["input_tokens"]?.GetValue<long>() ?? 0);
                                long audioIn = inDet?["audio_tokens"]?.GetValue<long>() ?? 0;
                                long imgIn = inDet?["image_tokens"]?.GetValue<long>() ?? 0;
                                long cachedTotal = inDet?["cached_tokens"]?.GetValue<long>() ?? 0;
                                long cachedAudio = Math.Clamp(cachedDet?["audio_tokens"]?.GetValue<long>() ??
                                    Math.Max(0, cachedTotal - textIn - imgIn), 0, Math.Max(0, audioIn));
                                long cachedText = Math.Clamp(cachedDet?["text_tokens"]?.GetValue<long>() ??
                                    Math.Max(0, cachedTotal - cachedAudio), 0, Math.Max(0, textIn));
                                long outTok = usage["output_tokens"]?.GetValue<long>() ?? 0;
                                long reasTok = outDet?["reasoning_tokens"]?.GetValue<long>() ?? 0;

                                long latency = _speechStoppedAt != DateTimeOffset.MinValue
                                    ? (long)(DateTimeOffset.UtcNow - _speechStoppedAt).TotalMilliseconds
                                    : 0;

                                _budget.RecordUsage(new UsageRecord
                                {
                                    ModelId = _settings.RealtimeModelId,
                                    Endpoint = "/v1/realtime",
                                    TaskId = "realtime-voice",
                                    InputTokens = textIn,
                                    CachedInputTokens = cachedText,
                                    AudioInputTokens = audioIn,
                                    AudioCachedTokens = cachedAudio,
                                    ImageInputTokens = imgIn,
                                    OutputTokens = outTok,
                                    ReasoningTokens = reasTok,
                                    LatencyMs = latency
                                });
                            }
                        }
                        break;
                    }

                    case "error":
                    {
                        var msg = evt["error"]?["message"]?.GetValue<string>() ?? "Realtime API error";
                        ErrorOccurred?.Invoke(DpapiSecretStore.RedactSecrets(msg));
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _connected = false;
                unexpectedDisconnect = !ct.IsCancellationRequested;
                StatusChanged?.Invoke("Realtime disconnected");
                ErrorOccurred?.Invoke($"Realtime disconnected: {DpapiSecretStore.RedactSecrets(ex.Message)}");
                break;
            }
        }
        }
        finally
        {
            _connected = false;
            Interlocked.Exchange(ref _microphoneQueue, null)?.Writer.TryComplete();
            _toolSessions.Clear();
            if (unexpectedDisconnect)
                Disconnected?.Invoke();
        }
    }

    public async Task DisconnectAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            await DisconnectCoreAsync().ConfigureAwait(false);
            return;
        }
        try { await _connectionGate.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try { await DisconnectCoreAsync().ConfigureAwait(false); }
        finally
        {
            try { _connectionGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task DisconnectCoreAsync()
    {
        _connected = false;
        Interlocked.Exchange(ref _microphoneQueue, null)?.Writer.TryComplete();
        _toolSessions.Clear();
        if (_cts != null)
        {
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
        }
        if (_microphoneLoop != null)
        {
            try { await _microphoneLoop.ConfigureAwait(false); } catch { }
            _microphoneLoop = null;
        }
        if (_ws != null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", deadline.Token).ConfigureAwait(false);
                }
            }
            catch { }
            _ws.Dispose();
            _ws = null;
        }
        if (_receiveLoop != null)
        {
            try { await _receiveLoop.ConfigureAwait(false); } catch { }
            _receiveLoop = null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Task.Run(DisconnectCoreAsync).Wait(1500); } catch { }
    }
}

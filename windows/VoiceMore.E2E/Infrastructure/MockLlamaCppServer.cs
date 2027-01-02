using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace VoiceMore.E2E.Infrastructure;

public enum MockHealthMode
{
    Ready200,
    Loading503,
    OfflineError,
}

public sealed record CapturedAsrRequest(
    string Model,
    string? Language,
    string? Prompt,
    string? ResponseFormat,
    string? Temperature,
    int WavByteLength,
    bool IsValidWavHeader,
    int SampleRate,
    int Channels,
    int BitsPerSample,
    int DataByteLength,
    short PeakAbsPcm);

public sealed record CapturedLlmRequest(
    string Model,
    string SystemPrompt,
    string UserPrompt,
    double Temperature,
    int MaxTokens,
    bool? EnableThinking);

public sealed record ScriptedLlmReply(
    string Text,
    int DelayMs = 0);

/// <summary>
/// Real local TCP HTTP + SSE mock <c>llama.cpp</c> server running on an ephemeral localhost port.
/// Supports toggleable /health (200/503/offline + post-2026-12-21 build date headers), /props,
/// /models, POST /models (real SSE progress + pause via /models/unload + resume -> download_finished),
/// /models/load, /models/sse, multipart WAV validation on /v1/audio/transcriptions, and
/// OpenAI-compatible /v1/chat/completions with configurable per-request latency and FIFO scripting.
/// </summary>
public sealed class MockLlamaCppServer : IDisposable
{
    private const long DefaultModelTotalBytes = 100_000_000L; // 100 MB virtual scale for crisp % tracking

    private readonly object _stateLock = new();
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoopTask;

    private readonly Dictionary<string, SimulatedModelState> _models = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SseClient> _sseClients = [];
    private readonly ConcurrentQueue<CapturedAsrRequest> _asrRequests = new();
    private readonly ConcurrentQueue<CapturedLlmRequest> _llmRequests = new();
    private readonly ConcurrentQueue<string> _unloadRequests = new();
    private readonly ConcurrentQueue<string> _loadRequests = new();
    private readonly Queue<ScriptedLlmReply> _scriptedLlmReplies = new();

    private MockHealthMode _healthMode = MockHealthMode.Ready200;
    private string _serverVersion = "b9999 (2027-01-01)";
    private string _serverBuildDate = "2027-01-01";
    private string _defaultAsrText = "嗯测试一下语音转文字效果";
    private string _defaultDictationPolishText = "测试一下语音转文字效果。";
    private string _defaultTranslationText = "This is a translated sentence.";
    private string _defaultSelectionRewriteText = "Rewritten concise sentence.";
    private bool _holdFirstDownloadAtMidpoint;
    private int _downloadTickMs = 80;
    private bool _disposed;

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public MockHealthMode HealthMode
    {
        get { lock (_stateLock) return _healthMode; }
        set { lock (_stateLock) _healthMode = value; }
    }

    public bool HoldFirstDownloadAtMidpoint
    {
        get { lock (_stateLock) return _holdFirstDownloadAtMidpoint; }
        set { lock (_stateLock) _holdFirstDownloadAtMidpoint = value; }
    }

    public int DownloadTickMs
    {
        get { lock (_stateLock) return _downloadTickMs; }
        set { lock (_stateLock) _downloadTickMs = Math.Clamp(value, 20, 500); }
    }

    public string DefaultAsrText
    {
        get { lock (_stateLock) return _defaultAsrText; }
        set { lock (_stateLock) _defaultAsrText = value; }
    }

    public string DefaultDictationPolishText
    {
        get { lock (_stateLock) return _defaultDictationPolishText; }
        set { lock (_stateLock) _defaultDictationPolishText = value; }
    }

    public string DefaultTranslationText
    {
        get { lock (_stateLock) return _defaultTranslationText; }
        set { lock (_stateLock) _defaultTranslationText = value; }
    }

    public string DefaultSelectionRewriteText
    {
        get { lock (_stateLock) return _defaultSelectionRewriteText; }
        set { lock (_stateLock) _defaultSelectionRewriteText = value; }
    }

    public IReadOnlyList<CapturedAsrRequest> GetAsrRequests() => _asrRequests.ToArray();
    public IReadOnlyList<CapturedLlmRequest> GetLlmRequests() => _llmRequests.ToArray();
    public IReadOnlyList<string> GetUnloadRequests() => _unloadRequests.ToArray();
    public IReadOnlyList<string> GetLoadRequests() => _loadRequests.ToArray();

    public MockLlamaCppServer(bool seedDefaultLoadedModels = false)
    {
        Port = ReserveEphemeralPort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");

        if (seedDefaultLoadedModels)
        {
            SeedLoadedDefaultPack();
        }

        _listener.Start();
        _acceptLoopTask = Task.Run(() => RunAcceptLoopAsync(_cts.Token));
    }

    public void SeedLoadedDefaultPack()
    {
        lock (_stateLock)
        {
            SetLoadedModelLocked("ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0");
            SetLoadedModelLocked("unsloth/Qwen3.5-4B-GGUF:Q4_K_M");
        }
    }

    public void ClearModels()
    {
        lock (_stateLock)
        {
            foreach (SimulatedModelState m in _models.Values)
            {
                m.CancelDownload();
            }

            _models.Clear();
        }
    }

    public void ClearCapturedRequests()
    {
        while (_asrRequests.TryDequeue(out _)) { }
        while (_llmRequests.TryDequeue(out _)) { }
        while (_unloadRequests.TryDequeue(out _)) { }
        while (_loadRequests.TryDequeue(out _)) { }
        lock (_stateLock)
        {
            _scriptedLlmReplies.Clear();
        }
    }

    public void EnqueueScriptedLlmReply(string text, int delayMs = 0)
    {
        lock (_stateLock)
        {
            _scriptedLlmReplies.Enqueue(new ScriptedLlmReply(text, delayMs));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        lock (_stateLock)
        {
            foreach (SimulatedModelState m in _models.Values)
            {
                m.CancelDownload();
            }

            foreach (SseClient c in _sseClients)
            {
                c.CloseSafe();
            }

            _sseClients.Clear();
        }

        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        try { _acceptLoopTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }

    private void SetLoadedModelLocked(string fullId)
    {
        _models[fullId] = new SimulatedModelState(fullId, DefaultModelTotalBytes)
        {
            Status = "loaded",
            DownloadedBytes = DefaultModelTotalBytes,
        };
    }

    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx, ct), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        HttpListenerRequest req = ctx.Request;
        HttpListenerResponse resp = ctx.Response;
        string path = req.Url?.AbsolutePath ?? "/";
        string method = req.HttpMethod.ToUpperInvariant();

        try
        {
            if (method == "GET" && path == "/health")
            {
                await HandleHealthAsync(resp).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/props")
            {
                await WriteJsonAsync(resp, 200, new { build_info = _serverVersion, build_date = _serverBuildDate }).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && (path == "/models" || path == "/v1/models"))
            {
                await HandleListModelsAsync(resp).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/models")
            {
                await HandleStartModelDownloadAsync(req, resp).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/models/load")
            {
                await HandleLoadModelAsync(req, resp).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/models/unload")
            {
                await HandleUnloadModelAsync(req, resp).ConfigureAwait(false);
                return;
            }

            if (method == "GET" && path == "/models/sse")
            {
                await HandleSseStreamAsync(resp, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/v1/audio/transcriptions")
            {
                await HandleAudioTranscriptionAsync(req, resp, ct).ConfigureAwait(false);
                return;
            }

            if (method == "POST" && path == "/v1/chat/completions")
            {
                await HandleChatCompletionsAsync(req, resp, ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(resp, 404, new { error = $"Unknown mock endpoint: {method} {path}" }).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                resp.Abort();
            }
            catch
            {
                // Ignore response abort errors on client disconnect.
            }
        }
    }

    private async Task HandleHealthAsync(HttpListenerResponse resp)
    {
        MockHealthMode mode;
        string ver;
        string date;
        lock (_stateLock)
        {
            mode = _healthMode;
            ver = _serverVersion;
            date = _serverBuildDate;
        }

        if (mode == MockHealthMode.OfflineError)
        {
            resp.Abort();
            return;
        }

        resp.Headers["X-Llama-Version"] = ver;
        resp.Headers["X-Llama-Build-Date"] = date;

        if (mode == MockHealthMode.Loading503)
        {
            await WriteJsonAsync(resp, 503, new { status = "loading model", build_date = date, version = ver }).ConfigureAwait(false);
            return;
        }

        await WriteJsonAsync(resp, 200, new { status = "ok", build_date = date, version = ver }).ConfigureAwait(false);
    }

    private async Task HandleListModelsAsync(HttpListenerResponse resp)
    {
        object[] items;
        lock (_stateLock)
        {
            items = _models.Values.Select(static m => (object)new
            {
                id = m.ModelId,
                status = new
                {
                    value = m.Status,
                    downloaded_bytes = m.DownloadedBytes,
                    total_bytes = m.TotalBytes,
                },
                downloaded_bytes = m.DownloadedBytes,
                total_bytes = m.TotalBytes,
            }).ToArray();
        }

        await WriteJsonAsync(resp, 200, new { data = items }).ConfigureAwait(false);
    }

    private async Task HandleStartModelDownloadAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        string body = await ReadBodyStringAsync(req).ConfigureAwait(false);
        string modelId = ExtractJsonStringField(body, "model") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(modelId))
        {
            await WriteJsonAsync(resp, 400, new { error = "missing model" }).ConfigureAwait(false);
            return;
        }

        SimulatedModelState state;
        bool shouldHoldMidpoint;
        int tickMs;

        lock (_stateLock)
        {
            if (!_models.TryGetValue(modelId, out state!))
            {
                state = new SimulatedModelState(modelId, DefaultModelTotalBytes);
                _models[modelId] = state;
            }

            state.CancelDownload();
            if (state.DownloadedBytes >= state.TotalBytes && state.Status is "loaded" or "unloaded")
            {
                // Already downloaded.
                shouldHoldMidpoint = false;
                tickMs = _downloadTickMs;
            }
            else
            {
                bool isResume = state.HasPausedOnce;
                shouldHoldMidpoint = _holdFirstDownloadAtMidpoint && !isResume;
                tickMs = _downloadTickMs;
                state.Status = "downloading";
                CancellationTokenSource dlCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                state.DownloadCts = dlCts;
                _ = Task.Run(() => RunSimulatedDownloadAsync(state, shouldHoldMidpoint, tickMs, dlCts.Token), CancellationToken.None);
            }
        }

        await WriteJsonAsync(resp, 200, new { status = "downloading", model = modelId }).ConfigureAwait(false);
    }

    private async Task RunSimulatedDownloadAsync(
        SimulatedModelState state,
        bool holdAtMidpoint,
        int tickMs,
        CancellationToken ct)
    {
        try
        {
            // Give SSE listener a tiny head start to attach before first tick.
            await Task.Delay(Math.Max(60, tickMs), ct).ConfigureAwait(false);

            long step = state.TotalBytes / 8; // 12.5% per tick
            long holdCap = (state.TotalBytes * 45) / 100;

            while (!ct.IsCancellationRequested)
            {
                long downloaded;
                long total;
                bool finished = false;

                lock (_stateLock)
                {
                    if (ct.IsCancellationRequested || state.Status != "downloading")
                    {
                        return;
                    }

                    total = state.TotalBytes;
                    if (holdAtMidpoint && state.DownloadedBytes >= holdCap)
                    {
                        downloaded = state.DownloadedBytes;
                    }
                    else
                    {
                        long next = state.DownloadedBytes + step;
                        if (holdAtMidpoint && next > holdCap)
                        {
                            next = holdCap;
                        }
                        else if (next >= total)
                        {
                            next = total;
                            finished = true;
                        }

                        state.DownloadedBytes = next;
                        downloaded = next;
                        if (finished)
                        {
                            state.Status = "loaded";
                        }
                    }
                }

                if (finished)
                {
                    await BroadcastSseAsync("download_finished", new
                    {
                        model = state.ModelId,
                        status = "loaded",
                        downloaded_bytes = total,
                        total_bytes = total,
                    }).ConfigureAwait(false);

                    await BroadcastSseAsync("model_status", new
                    {
                        model = state.ModelId,
                        status = "loaded",
                        downloaded_bytes = total,
                        total_bytes = total,
                    }).ConfigureAwait(false);
                    return;
                }

                await BroadcastSseAsync("download_progress", new
                {
                    model = state.ModelId,
                    status = "downloading",
                    downloaded_bytes = downloaded,
                    total_bytes = total,
                }).ConfigureAwait(false);

                await Task.Delay(tickMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Paused or server disposed.
        }
    }

    private async Task HandleLoadModelAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        string body = await ReadBodyStringAsync(req).ConfigureAwait(false);
        string modelId = ExtractJsonStringField(body, "model") ?? string.Empty;
        _loadRequests.Enqueue(modelId);

        lock (_stateLock)
        {
            if (!_models.TryGetValue(modelId, out SimulatedModelState? state))
            {
                state = new SimulatedModelState(modelId, DefaultModelTotalBytes);
                _models[modelId] = state;
            }

            state.Status = "loaded";
            state.DownloadedBytes = state.TotalBytes;
        }

        await BroadcastSseAsync("model_status", new
        {
            model = modelId,
            status = "loaded",
            downloaded_bytes = DefaultModelTotalBytes,
            total_bytes = DefaultModelTotalBytes,
        }).ConfigureAwait(false);

        await WriteJsonAsync(resp, 200, new { status = "loaded", model = modelId }).ConfigureAwait(false);
    }

    private async Task HandleUnloadModelAsync(HttpListenerRequest req, HttpListenerResponse resp)
    {
        string body = await ReadBodyStringAsync(req).ConfigureAwait(false);
        string modelId = ExtractJsonStringField(body, "model") ?? string.Empty;
        _unloadRequests.Enqueue(modelId);

        lock (_stateLock)
        {
            if (_models.TryGetValue(modelId, out SimulatedModelState? state))
            {
                if (state.Status == "downloading")
                {
                    state.CancelDownload();
                    state.HasPausedOnce = true;
                    state.Status = "incomplete";
                }
                else if (state.Status == "loaded")
                {
                    state.Status = "unloaded";
                }
            }
        }

        await WriteJsonAsync(resp, 200, new { status = "unloaded", model = modelId }).ConfigureAwait(false);
    }

    private async Task HandleSseStreamAsync(HttpListenerResponse resp, CancellationToken ct)
    {
        resp.StatusCode = 200;
        resp.ContentType = "text/event-stream; charset=utf-8";
        resp.Headers["Cache-Control"] = "no-cache";
        resp.Headers["Connection"] = "keep-alive";
        resp.SendChunked = true;

        SseClient client = new(resp);
        List<(string ModelId, string Status, long Got, long Total)> initialSnapshots;

        lock (_stateLock)
        {
            _sseClients.Add(client);
            initialSnapshots = _models.Values
                .Where(static m => m.Status == "downloading")
                .Select(static m => (m.ModelId, m.Status, m.DownloadedBytes, m.TotalBytes))
                .ToList();
        }

        try
        {
            await client.WriteRawAsync(": connected\n\n").ConfigureAwait(false);

            foreach (var snap in initialSnapshots)
            {
                string payload = JsonSerializer.Serialize(new
                {
                    model = snap.ModelId,
                    status = snap.Status,
                    downloaded_bytes = snap.Got,
                    total_bytes = snap.Total,
                });
                await client.WriteRawAsync($"event: download_progress\ndata: {payload}\n\n").ConfigureAwait(false);
            }

            while (!ct.IsCancellationRequested && !client.IsClosed)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                await client.WriteRawAsync(": keepalive\n\n").ConfigureAwait(false);
            }
        }
        catch
        {
            // Client closed SSE stream.
        }
        finally
        {
            lock (_stateLock)
            {
                _sseClients.Remove(client);
            }

            client.CloseSafe();
        }
    }

    private async Task BroadcastSseAsync(string eventName, object payloadObj)
    {
        string json = JsonSerializer.Serialize(payloadObj);
        string frame = $"event: {eventName}\ndata: {json}\n\n";

        SseClient[] snapshot;
        lock (_stateLock)
        {
            snapshot = _sseClients.ToArray();
        }

        foreach (SseClient client in snapshot)
        {
            try
            {
                await client.WriteRawAsync(frame).ConfigureAwait(false);
            }
            catch
            {
                lock (_stateLock)
                {
                    _sseClients.Remove(client);
                }

                client.CloseSafe();
            }
        }
    }

    private async Task HandleAudioTranscriptionAsync(HttpListenerRequest req, HttpListenerResponse resp, CancellationToken ct)
    {
        byte[] bodyBytes = await ReadBodyBytesAsync(req, ct).ConfigureAwait(false);
        string contentType = req.ContentType ?? string.Empty;
        string? boundary = ExtractMultipartBoundary(contentType);

        Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);
        byte[] wavBytes = [];

        if (!string.IsNullOrEmpty(boundary))
        {
            ParseMultipartFormData(bodyBytes, boundary, fields, out wavBytes);
        }

        (bool validHeader, int sampleRate, int channels, int bitsPerSample, int dataLen, short peakAbs) =
            ValidatePcm16Wav(wavBytes);

        fields.TryGetValue("model", out string? model);
        fields.TryGetValue("language", out string? language);
        fields.TryGetValue("prompt", out string? prompt);
        fields.TryGetValue("response_format", out string? responseFormat);
        fields.TryGetValue("temperature", out string? temperature);

        _asrRequests.Enqueue(new CapturedAsrRequest(
            Model: model ?? string.Empty,
            Language: language,
            Prompt: prompt,
            ResponseFormat: responseFormat,
            Temperature: temperature,
            WavByteLength: wavBytes.Length,
            IsValidWavHeader: validHeader,
            SampleRate: sampleRate,
            Channels: channels,
            BitsPerSample: bitsPerSample,
            DataByteLength: dataLen,
            PeakAbsPcm: peakAbs));

        string transcript = DefaultAsrText;
        await WriteJsonAsync(resp, 200, new { text = transcript, language = language ?? "zh" }).ConfigureAwait(false);
    }

    private async Task HandleChatCompletionsAsync(HttpListenerRequest req, HttpListenerResponse resp, CancellationToken ct)
    {
        string body = await ReadBodyStringAsync(req).ConfigureAwait(false);
        using JsonDocument doc = JsonDocument.Parse(body);
        JsonElement root = doc.RootElement;

        string model = root.TryGetProperty("model", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString() ?? string.Empty
            : string.Empty;
        double temperature = root.TryGetProperty("temperature", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Number
            ? tEl.GetDouble()
            : -1.0;
        int maxTokens = root.TryGetProperty("max_tokens", out JsonElement mtEl) && mtEl.ValueKind == JsonValueKind.Number
            ? mtEl.GetInt32()
            : 0;

        bool? enableThinking = null;
        if (root.TryGetProperty("chat_template_kwargs", out JsonElement kwargs)
            && kwargs.ValueKind == JsonValueKind.Object
            && kwargs.TryGetProperty("enable_thinking", out JsonElement etEl)
            && etEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            enableThinking = etEl.GetBoolean();
        }

        string systemPrompt = string.Empty;
        string userPrompt = string.Empty;
        if (root.TryGetProperty("messages", out JsonElement messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement msg in messages.EnumerateArray())
            {
                string? role = msg.TryGetProperty("role", out JsonElement rEl) ? rEl.GetString() : null;
                string? content = msg.TryGetProperty("content", out JsonElement cEl) ? cEl.GetString() : null;
                if (string.Equals(role, "system", StringComparison.OrdinalIgnoreCase))
                {
                    systemPrompt = content ?? string.Empty;
                }
                else if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
                {
                    userPrompt = content ?? string.Empty;
                }
            }
        }

        _llmRequests.Enqueue(new CapturedLlmRequest(
            Model: model,
            SystemPrompt: systemPrompt,
            UserPrompt: userPrompt,
            Temperature: temperature,
            MaxTokens: maxTokens,
            EnableThinking: enableThinking));

        ScriptedLlmReply? scripted = null;
        lock (_stateLock)
        {
            if (_scriptedLlmReplies.Count > 0)
            {
                scripted = _scriptedLlmReplies.Dequeue();
            }
        }

        string replyText;
        int delayMs = 0;

        if (scripted is not null)
        {
            replyText = scripted.Text;
            delayMs = scripted.DelayMs;
        }
        else if (systemPrompt.Contains("JSON", StringComparison.OrdinalIgnoreCase)
            && (systemPrompt.Contains("style", StringComparison.OrdinalIgnoreCase)
                || userPrompt.Contains("samples", StringComparison.OrdinalIgnoreCase)))
        {
            // StyleLearner personal habit distillation response
            replyText = """
                {
                  "styleSummary": "Concise, structured Mandarin with exact English technical terms preserved.",
                  "localizedSummary": "表达简洁清晰，保留英文技术术语原拼写，标点规范。",
                  "formalityScore": 0.68,
                  "concisenessScore": 0.82,
                  "traits": ["Concise & direct", "Natural ZH/EN technical mix"]
                }
                """;
        }
        else if (userPrompt.Contains("<selected_text>", StringComparison.Ordinal)
            || userPrompt.Contains("<original_selected_text>", StringComparison.Ordinal))
        {
            replyText = DefaultSelectionRewriteText;
        }
        else if (systemPrompt.Contains("Target language:", StringComparison.OrdinalIgnoreCase))
        {
            replyText = DefaultTranslationText;
        }
        else
        {
            replyText = DefaultDictationPolishText;
        }

        if (delayMs > 0)
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }

        await WriteJsonAsync(resp, 200, new
        {
            id = $"chatcmpl-{Guid.NewGuid():N}",
            @object = "chat.completion",
            choices = new[]
            {
                new
                {
                    index = 0,
                    message = new { role = "assistant", content = replyText },
                    finish_reason = "stop",
                },
            },
            usage = new
            {
                prompt_tokens = 128,
                completion_tokens = 24,
                prompt_tokens_details = new { cached_tokens = 96 },
            },
        }).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, object obj)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj));
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.OutputStream.Close();
    }

    private static async Task<string> ReadBodyStringAsync(HttpListenerRequest req)
    {
        using StreamReader reader = new(req.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBodyBytesAsync(HttpListenerRequest req, CancellationToken ct)
    {
        using MemoryStream ms = new();
        await req.InputStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static string? ExtractJsonStringField(string json, string field)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(field, out JsonElement el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }
        catch
        {
            // Ignore malformed JSON.
        }

        return null;
    }

    private static string? ExtractMultipartBoundary(string contentType)
    {
        int idx = contentType.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        string rest = contentType[(idx + "boundary=".Length)..].Trim();
        int semi = rest.IndexOf(';');
        if (semi >= 0)
        {
            rest = rest[..semi].Trim();
        }

        return rest.Trim('"');
    }

    private static void ParseMultipartFormData(
        byte[] body,
        string boundary,
        Dictionary<string, string> fields,
        out byte[] fileBytes)
    {
        fileBytes = [];
        byte[] delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        byte[] headerEnd = [13, 10, 13, 10]; // \r\n\r\n

        int pos = IndexOfBytes(body, delimiter, 0);
        while (pos >= 0)
        {
            int partStart = pos + delimiter.Length;
            if (partStart + 2 <= body.Length && body[partStart] == (byte)'-' && body[partStart + 1] == (byte)'-')
            {
                break; // Final boundary
            }

            if (partStart + 2 <= body.Length && body[partStart] == 13 && body[partStart + 1] == 10)
            {
                partStart += 2;
            }

            int nextBoundary = IndexOfBytes(body, delimiter, partStart);
            if (nextBoundary < 0)
            {
                break;
            }

            int partEnd = nextBoundary;
            if (partEnd >= 2 && body[partEnd - 2] == 13 && body[partEnd - 1] == 10)
            {
                partEnd -= 2;
            }

            int hdrEnd = IndexOfBytes(body, headerEnd, partStart, partEnd - partStart);
            if (hdrEnd >= 0)
            {
                string headers = Encoding.UTF8.GetString(body, partStart, hdrEnd - partStart);
                int dataStart = hdrEnd + 4;
                int dataLen = Math.Max(0, partEnd - dataStart);

                string? name = ExtractDispositionParam(headers, "name");
                string? fileName = ExtractDispositionParam(headers, "filename");

                if (!string.IsNullOrEmpty(name))
                {
                    if (!string.IsNullOrEmpty(fileName) || string.Equals(name, "file", StringComparison.OrdinalIgnoreCase))
                    {
                        fileBytes = new byte[dataLen];
                        Buffer.BlockCopy(body, dataStart, fileBytes, 0, dataLen);
                    }
                    else
                    {
                        fields[name] = Encoding.UTF8.GetString(body, dataStart, dataLen);
                    }
                }
            }

            pos = nextBoundary;
        }
    }

    private static string? ExtractDispositionParam(string headers, string paramName)
    {
        string token = $"{paramName}=\"";
        int idx = headers.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + token.Length;
        int end = headers.IndexOf('"', start);
        return end > start ? headers[start..end] : null;
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle, int start, int? maxLength = null)
    {
        int end = maxLength.HasValue ? Math.Min(haystack.Length, start + maxLength.Value) : haystack.Length;
        int limit = end - needle.Length;
        for (int i = start; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return i;
            }
        }

        return -1;
    }

    private static (bool Valid, int SampleRate, int Channels, int BitsPerSample, int DataLen, short PeakAbs)
        ValidatePcm16Wav(byte[] wav)
    {
        if (wav.Length < 44)
        {
            return (false, 0, 0, 0, 0, 0);
        }

        ReadOnlySpan<byte> s = wav;
        bool magicOk = s[0] == 'R' && s[1] == 'I' && s[2] == 'F' && s[3] == 'F'
            && s[8] == 'W' && s[9] == 'A' && s[10] == 'V' && s[11] == 'E'
            && s[12] == 'f' && s[13] == 'm' && s[14] == 't' && s[15] == ' '
            && s[36] == 'd' && s[37] == 'a' && s[38] == 't' && s[39] == 'a';
        if (!magicOk)
        {
            return (false, 0, 0, 0, 0, 0);
        }

        ushort audioFmt = BinaryPrimitives.ReadUInt16LittleEndian(s[20..22]);
        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(s[22..24]);
        int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(s[24..28]);
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(s[34..36]);
        int dataSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(s[40..44]);

        int availData = Math.Min(dataSize, wav.Length - 44);
        short peak = 0;
        for (int i = 44; i + 1 < 44 + availData; i += 2)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(s.Slice(i, 2));
            short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        bool valid = audioFmt == 1 && channels == 1 && sampleRate == 16_000 && bitsPerSample == 16 && availData > 0;
        return (valid, sampleRate, channels, bitsPerSample, availData, peak);
    }

    private static int ReserveEphemeralPort()
    {
        using TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private sealed class SimulatedModelState(string modelId, long totalBytes)
    {
        public string ModelId { get; } = modelId;
        public long TotalBytes { get; } = totalBytes;
        public long DownloadedBytes { get; set; }
        public string Status { get; set; } = "unloaded";
        public bool HasPausedOnce { get; set; }
        public CancellationTokenSource? DownloadCts { get; set; }

        public void CancelDownload()
        {
            CancellationTokenSource? cts = DownloadCts;
            DownloadCts = null;
            if (cts is not null)
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }
    }

    private sealed class SseClient(HttpListenerResponse response)
    {
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private volatile bool _closed;

        public bool IsClosed => _closed;

        public async Task WriteRawAsync(string text)
        {
            if (_closed)
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(text);
            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_closed)
                {
                    return;
                }

                await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                await response.OutputStream.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public void CloseSafe()
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            try { response.OutputStream.Close(); } catch { }
            try { response.Close(); } catch { }
        }
    }
}

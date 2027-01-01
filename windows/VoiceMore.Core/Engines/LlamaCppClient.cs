using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Engines;

public enum LlamaCppErrorKind
{
    InvalidBaseUrl,
    ServerUnreachable,
    ModelNotFound,
    HttpError,
    InvalidResponse,
}

public sealed class LlamaCppException : Exception
{
    public LlamaCppErrorKind Kind { get; }
    public int? StatusCode { get; }
    public string? BaseUrl { get; }
    public string? ModelId { get; }

    public LlamaCppException(
        LlamaCppErrorKind kind,
        string message,
        int? statusCode = null,
        string? baseUrl = null,
        string? modelId = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        BaseUrl = baseUrl;
        ModelId = modelId;
    }
}

public sealed record AsrChunkResult(
    string Text,
    string? Language,
    int ElapsedMs);

public sealed record LlmResult(
    string Text,
    int ElapsedMs,
    int PromptTokens = 0,
    int CachedPromptTokens = 0,
    int GenerationTokens = 0,
    int PromptMs = 0,
    int GenerateMs = 0,
    bool WasTruncated = false);

/// <summary>
/// HTTP + SSE client for <c>llama.cpp</c> server health, version checks, model lifecycle,
/// multipart WAV ASR transcriptions, and OpenAI-compatible chat completions.
/// </summary>
public sealed class LlamaCppClient : ILlamaCppClient
{
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ListModelsTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ModelControlTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan InferenceTimeout = TimeSpan.FromSeconds(60);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly Lazy<Regex> CustomModelIdRegex = new(
        () => new Regex(
            SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets.CustomModelIdRegex,
            RegexOptions.CultureInvariant | RegexOptions.Compiled),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<DateOnly> MinRequiredServerDate = new(
        () => DateOnly.ParseExact(
            SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets.MinRequiredServerDate,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Regex IsoDateRegex = new(
        @"\b(?<y>20\d{2})-(?<m>0[1-9]|1[0-2])-(?<d>0[1-9]|[12]\d|3[01])\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CompactDateRegex = new(
        @"(?<!\d)(?<y>20\d{2})(?<m>0[1-9]|1[0-2])(?<d>0[1-9]|[12]\d|3[01])(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CCompilerDateRegex = new(
        @"\b(?<mon>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\s+(?<d>[1-9]|[12]\d|3[01])\s+(?<y>20\d{2})\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        UseProxy = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly HttpClient _httpClient;

    public static string DefaultBaseUrl =>
        SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets.DefaultBaseURL;

    public LlamaCppClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
    }

    // MARK: - URL, Model ID, Build Date & WAV Helpers

    /// <summary>
    /// Normalizes a user-supplied base URL (e.g. <c>http://127.0.0.1:9931/v1/</c>)
    /// to its root URI without trailing <c>/v1</c> or <c>/</c>.
    /// </summary>
    public static Uri? NormalizedRootUri(string? raw)
    {
        string? normalized = NormalizedRootUrl(raw);
        return normalized is not null ? new Uri(normalized, UriKind.Absolute) : null;
    }

    /// <summary>
    /// Normalizes a user-supplied base URL to its root string without trailing <c>/v1</c> or <c>/</c>,
    /// requiring an <c>http</c> or <c>https</c> scheme and non-empty host.
    /// </summary>
    public static string? NormalizedRootUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3].TrimEnd('/');
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        string authority = uri.GetLeftPart(UriPartial.Authority);
        string path = uri.AbsolutePath.TrimEnd('/');
        return string.IsNullOrEmpty(path) ? authority : authority + path;
    }

    /// <summary>
    /// Returns true when the URL targets the local machine (<c>127.0.0.1</c>, <c>localhost</c>, or <c>[::1]</c>).
    /// </summary>
    public static bool IsLocalhostUrl(string? raw)
    {
        Uri? uri = NormalizedRootUri(raw);
        if (uri is null)
        {
            return false;
        }

        string host = uri.Host.ToLowerInvariant();
        return host is "127.0.0.1" or "localhost" or "::1" or "[::1]";
    }

    /// <summary>
    /// Validates a custom <c>llama.cpp</c> model identifier against <c>^[\w.-]+/[\w.-]+(:[\w.-]+)?$</c>.
    /// </summary>
    public static bool ValidateCustomModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        return CustomModelIdRegex.Value.IsMatch(modelId.Trim());
    }

    /// <summary>
    /// Resolves a preset UI short name (e.g. <c>Qwen3-ASR-1.7B-Q8_0</c>) to its full <c>author/repo:quant</c>
    /// identifier from <c>shared/specs/catalogs.json</c>. Returns the trimmed input unchanged if already full or custom.
    /// </summary>
    public static string ResolveFullModelId(string shortOrFullId, bool? isAsr = null)
    {
        ArgumentNullException.ThrowIfNull(shortOrFullId);
        string trimmed = shortOrFullId.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        WindowsLlamaPresetsSpec presets = SharedSpecLoader.Instance.CatalogsValue.WindowsLlamaPresets;
        if (isAsr != false)
        {
            foreach (LlamaModelPresetSpec preset in presets.AsrModels)
            {
                if (string.Equals(preset.ShortName, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(preset.FullModelId, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return preset.FullModelId;
                }
            }
        }

        if (isAsr != true)
        {
            foreach (LlamaModelPresetSpec preset in presets.LlmModels)
            {
                if (string.Equals(preset.ShortName, trimmed, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(preset.FullModelId, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return preset.FullModelId;
                }
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Encodes 16 kHz mono Float32 samples (<c>[-1, 1]</c>) into a standard 44-byte RIFF/WAVE Int16 buffer.
    /// </summary>
    public static byte[] EncodeWavPcm16(ReadOnlySpan<float> samples, int sampleRate = 16_000)
    {
        const ushort numChannels = 1;
        const ushort bitsPerSample = 16;
        uint byteRate = (uint)sampleRate * numChannels * (bitsPerSample / 8u);
        ushort blockAlign = (ushort)(numChannels * (bitsPerSample / 8));
        uint dataSize = (uint)(samples.Length * 2);
        uint chunkSize = 36u + dataSize;

        byte[] buffer = new byte[44 + samples.Length * 2];
        Span<byte> span = buffer;

        // "RIFF"
        span[0] = (byte)'R';
        span[1] = (byte)'I';
        span[2] = (byte)'F';
        span[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..8], chunkSize);

        // "WAVE"
        span[8] = (byte)'W';
        span[9] = (byte)'A';
        span[10] = (byte)'V';
        span[11] = (byte)'E';

        // "fmt "
        span[12] = (byte)'f';
        span[13] = (byte)'m';
        span[14] = (byte)'t';
        span[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(span[22..24], numChannels);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span[28..32], byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..34], blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..36], bitsPerSample);

        // "data"
        span[36] = (byte)'d';
        span[37] = (byte)'a';
        span[38] = (byte)'t';
        span[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(span[40..44], dataSize);

        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            float clamped = float.IsNaN(s) ? 0f : Math.Clamp(s, -1.0f, 1.0f);
            short pcm = (short)MathF.Round(clamped * 32767.0f, MidpointRounding.ToEven);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), pcm);
        }

        return buffer;
    }

    /// <summary>
    /// Attempts to extract a build date from <c>llama.cpp</c> headers or <c>/props</c> metadata
    /// (supports ISO <c>YYYY-MM-DD</c>, compact <c>YYYYMMDD</c>, and C <c>__DATE__</c> <c>MMM d yyyy</c>).
    /// </summary>
    public static DateOnly? TryParseBuildDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        Match iso = IsoDateRegex.Match(text);
        if (iso.Success && DateOnly.TryParseExact(iso.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedIso))
        {
            return parsedIso;
        }

        Match cDate = CCompilerDateRegex.Match(text);
        if (cDate.Success)
        {
            string normalized = $"{cDate.Groups["mon"].Value} {cDate.Groups["d"].Value} {cDate.Groups["y"].Value}";
            if (DateOnly.TryParseExact(normalized, "MMM d yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedCDate))
            {
                return parsedCDate;
            }
        }

        Match compact = CompactDateRegex.Match(text);
        if (compact.Success && DateOnly.TryParseExact(compact.Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedCompact))
        {
            return parsedCompact;
        }

        return null;
    }

    // MARK: - Health & Version Check

    public async Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        string? root = NormalizedRootUrl(baseUrl);
        if (root is null)
        {
            return new LlamaHealthResult(LlamaHealthState.Offline, ErrorMessage: $"Invalid llama.cpp URL: {baseUrl}");
        }

        using CancellationTokenSource cts = CreateLinkedTimeout(HealthTimeout, cancellationToken);
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, $"{root}/health");
            using HttpResponseMessage resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);

            LlamaHealthState state = resp.StatusCode switch
            {
                HttpStatusCode.OK => LlamaHealthState.Ready,
                HttpStatusCode.ServiceUnavailable => LlamaHealthState.Loading,
                _ => LlamaHealthState.Offline,
            };

            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (state == LlamaHealthState.Offline)
            {
                return new LlamaHealthResult(
                    LlamaHealthState.Offline,
                    ErrorMessage: $"HTTP {(int)resp.StatusCode}: {TruncateSnippet(body)}");
            }

            string? serverVersion = ExtractServerVersion(resp.Headers, body);
            DateOnly? buildDate = ExtractBuildDate(resp.Headers, body);

            // Best-effort /props probe when /health did not carry a build date so we can warn on pre-2026-12-21 builds.
            if (buildDate is null && state == LlamaHealthState.Ready)
            {
                (string? propsVersion, DateOnly? propsDate) = await ProbeServerPropsAsync(root, cts.Token).ConfigureAwait(false);
                serverVersion ??= propsVersion;
                buildDate ??= propsDate;
            }

            bool isOutdated = buildDate.HasValue && buildDate.Value < MinRequiredServerDate.Value;
            return new LlamaHealthResult(
                State: state,
                ServerVersion: serverVersion,
                ServerBuildDate: buildDate,
                IsOutdatedServer: isOutdated);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            return new LlamaHealthResult(LlamaHealthState.Offline, ErrorMessage: ex.Message);
        }
    }

    private async Task<(string? Version, DateOnly? BuildDate)> ProbeServerPropsAsync(string root, CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, $"{root}/props");
            using HttpResponseMessage resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return (null, null);
            }

            string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? version = ExtractServerVersion(resp.Headers, body);
            DateOnly? date = ExtractBuildDate(resp.Headers, body);
            return (version, date);
        }
        catch (OperationCanceledException)
        {
            return (null, null);
        }
        catch (HttpRequestException)
        {
            return (null, null);
        }
    }

    // MARK: - Models Listing & Lifecycle

    public async Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken cancellationToken = default)
    {
        string root = RequireRootUrl(baseUrl);
        using CancellationTokenSource cts = CreateLinkedTimeout(ListModelsTimeout, cancellationToken);

        // Prefer llama.cpp router endpoint GET /models; fall back to OpenAI-compatible GET /v1/models on 404/405.
        bool usedV1Fallback = false;
        string body;
        HttpStatusCode statusCode;

        (statusCode, body) = await SendGetAsync($"{root}/models", root, cts.Token, cancellationToken).ConfigureAwait(false);
        if (statusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            usedV1Fallback = true;
            (statusCode, body) = await SendGetAsync($"{root}/v1/models", root, cts.Token, cancellationToken).ConfigureAwait(false);
        }

        if ((int)statusCode is < 200 or > 299)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.HttpError,
                $"llama.cpp returned HTTP {(int)statusCode}: {TruncateSnippet(body)}",
                statusCode: (int)statusCode,
                baseUrl: root);
        }

        return ParseModelsJson(body, defaultStatusWhenAbsent: usedV1Fallback ? LlamaModelStatus.Loaded : LlamaModelStatus.Unloaded);
    }

    public Task StartModelDownloadAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default)
    {
        string resolved = ResolveFullModelId(fullModelId);
        return PostModelCommandAsync(baseUrl, "models", resolved, cancellationToken);
    }

    /// <summary>Alias for <see cref="StartModelDownloadAsync"/>.</summary>
    public Task StartDownloadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) =>
        StartModelDownloadAsync(baseUrl, fullModelId, cancellationToken);

    public Task LoadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default)
    {
        string resolved = ResolveFullModelId(fullModelId);
        return PostModelCommandAsync(baseUrl, "models/load", resolved, cancellationToken);
    }

    public Task UnloadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default)
    {
        string resolved = ResolveFullModelId(fullModelId);
        return PostModelCommandAsync(baseUrl, "models/unload", resolved, cancellationToken);
    }

    private async Task PostModelCommandAsync(
        string baseUrl,
        string relativePath,
        string modelId,
        CancellationToken cancellationToken)
    {
        string root = RequireRootUrl(baseUrl);
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new LlamaCppException(LlamaCppErrorKind.ModelNotFound, "Model ID must not be empty.", baseUrl: root, modelId: modelId);
        }

        using CancellationTokenSource cts = CreateLinkedTimeout(ModelControlTimeout, cancellationToken);
        string jsonPayload = JsonSerializer.Serialize(new { model = modelId });

        using HttpRequestMessage req = new(HttpMethod.Post, $"{root}/{relativePath}")
        {
            Content = new StringContent(jsonPayload, Utf8NoBom, "application/json"),
        };

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.ServerUnreachable,
                $"Cannot reach llama.cpp server at {root}.",
                baseUrl: root,
                modelId: modelId,
                innerException: ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                throw new LlamaCppException(
                    LlamaCppErrorKind.HttpError,
                    $"llama.cpp returned HTTP {(int)resp.StatusCode} for POST /{relativePath}: {TruncateSnippet(errBody)}",
                    statusCode: (int)resp.StatusCode,
                    baseUrl: root,
                    modelId: modelId);
            }
        }
    }

    // MARK: - SSE Model Events Stream

    public async IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(
        string baseUrl,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string root = RequireRootUrl(baseUrl);
        using HttpRequestMessage req = new(HttpMethod.Get, $"{root}/models/sse");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.ServerUnreachable,
                $"Cannot open SSE stream at {root}/models/sse.",
                baseUrl: root,
                innerException: ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new LlamaCppException(
                    LlamaCppErrorKind.HttpError,
                    $"llama.cpp SSE endpoint returned HTTP {(int)resp.StatusCode}: {TruncateSnippet(errBody)}",
                    statusCode: (int)resp.StatusCode,
                    baseUrl: root);
            }

            await using Stream stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

            string? currentEventType = null;
            StringBuilder dataBuffer = new();

            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    if (dataBuffer.Length > 0)
                    {
                        LlamaSseEvent? trailing = ParseSseEvent(currentEventType, dataBuffer.ToString());
                        if (trailing is not null)
                        {
                            yield return trailing;
                        }
                    }

                    yield break;
                }

                if (line.Length == 0)
                {
                    if (dataBuffer.Length > 0)
                    {
                        LlamaSseEvent? parsed = ParseSseEvent(currentEventType, dataBuffer.ToString());
                        dataBuffer.Clear();
                        currentEventType = null;
                        if (parsed is not null)
                        {
                            yield return parsed;
                        }
                    }
                    else
                    {
                        currentEventType = null;
                    }

                    continue;
                }

                if (line[0] == ':')
                {
                    // SSE keep-alive comment line.
                    continue;
                }

                int colonIndex = line.IndexOf(':');
                string field;
                string value;
                if (colonIndex < 0)
                {
                    field = line;
                    value = string.Empty;
                }
                else
                {
                    field = line[..colonIndex];
                    value = colonIndex + 1 < line.Length && line[colonIndex + 1] == ' '
                        ? line[(colonIndex + 2)..]
                        : line[(colonIndex + 1)..];
                }

                if (string.Equals(field, "event", StringComparison.Ordinal))
                {
                    currentEventType = value;
                }
                else if (string.Equals(field, "data", StringComparison.Ordinal))
                {
                    if (dataBuffer.Length > 0)
                    {
                        dataBuffer.Append('\n');
                    }

                    dataBuffer.Append(value);
                }
            }
        }
    }

    /// <summary>
    /// Parses a single Server-Sent Event frame (<c>event:</c> + <c>data:</c> JSON) into a typed <see cref="LlamaSseEvent"/>.
    /// </summary>
    public static LlamaSseEvent? ParseSseEvent(string? eventType, string data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return null;
        }

        string trimmed = data.Trim();
        if (string.Equals(trimmed, "[DONE]", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement root = doc.RootElement;
            LlamaSseEventKind kind = !string.IsNullOrWhiteSpace(eventType)
                ? ParseSseKind(eventType.Trim())
                : LlamaSseEventKind.Unknown;
            if (kind == LlamaSseEventKind.Unknown)
            {
                string? payloadType = TryGetString(root, "event") ?? TryGetString(root, "type");
                kind = ParseSseKind(payloadType);
            }
            string modelId = TryGetString(root, "model")
                ?? TryGetString(root, "id")
                ?? TryGetString(root, "model_id")
                ?? string.Empty;

            LlamaModelStatus? status = TryParseModelStatus(root, defaultWhenAbsent: null);
            long downloaded = TryGetInt64Nested(root, "downloaded_bytes", "downloadedBytes", "bytes_downloaded", "downloaded", "progress_bytes") ?? 0;
            long total = TryGetInt64Nested(root, "total_bytes", "totalBytes", "bytes_total", "total", "size") ?? 0;
            string? errorMessage = TryGetString(root, "error")
                ?? TryGetString(root, "message")
                ?? TryGetString(root, "detail");

            if (kind == LlamaSseEventKind.Unknown && status.HasValue)
            {
                kind = LlamaSseEventKind.ModelStatus;
            }

            return new LlamaSseEvent(
                Kind: kind,
                ModelId: modelId,
                Status: status,
                DownloadedBytes: downloaded,
                TotalBytes: total,
                ErrorMessage: errorMessage);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // MARK: - ASR Transcription

    public async Task<LlamaTranscriptionResult> TranscribeAsync(
        string baseUrl,
        string modelId,
        ReadOnlyMemory<float> samples16kMono,
        string? prompt = null,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        AsrChunkResult detailed = await TranscribeDetailedAsync(
            baseUrl, modelId, samples16kMono, prompt, language, cancellationToken).ConfigureAwait(false);
        return new LlamaTranscriptionResult(detailed.Text, detailed.ElapsedMs);
    }

    public async Task<AsrChunkResult> TranscribeDetailedAsync(
        string baseUrl,
        string modelId,
        ReadOnlyMemory<float> samples16kMono,
        string? prompt = null,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        if (samples16kMono.IsEmpty)
        {
            return new AsrChunkResult(string.Empty, null, 0);
        }

        string root = RequireRootUrl(baseUrl);
        string resolvedModel = ResolveFullModelId(modelId, isAsr: true);
        LlmRequestDefaultsSpec defaults = SharedSpecLoader.Instance.PromptsValue.LlmRequestDefaults;

        long startTimestamp = Stopwatch.GetTimestamp();
        byte[] wavBytes = EncodeWavPcm16(samples16kMono.Span, sampleRate: 16_000);

        using MultipartFormDataContent form = new($"----VoiceMoreLlama{Guid.NewGuid():N}");
        AddFormField(form, "model", resolvedModel);
        AddFormField(form, "response_format", defaults.AsrResponseFormat);
        AddFormField(form, "temperature", defaults.AsrTemperature.ToString("0.0", CultureInfo.InvariantCulture));

        // Omit language when empty or "auto" (llama.cpp PR #34309).
        string trimmedLang = (language ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(trimmedLang) && !string.Equals(trimmedLang, "auto", StringComparison.OrdinalIgnoreCase))
        {
            AddFormField(form, "language", trimmedLang);
        }

        string trimmedPrompt = (prompt ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(trimmedPrompt))
        {
            AddFormField(form, "prompt", trimmedPrompt);
        }

        ByteArrayContent wavContent = new(wavBytes);
        wavContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        wavContent.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"file\"",
            FileName = "\"audio.wav\"",
        };
        form.Add(wavContent);

        using CancellationTokenSource cts = CreateLinkedTimeout(InferenceTimeout, cancellationToken);
        using HttpRequestMessage req = new(HttpMethod.Post, $"{root}/v1/audio/transcriptions")
        {
            Content = form,
        };

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.ServerUnreachable,
                $"Cannot reach llama.cpp ASR server at {root}.",
                baseUrl: root,
                modelId: resolvedModel,
                innerException: ex);
        }

        using (resp)
        {
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new LlamaCppException(
                    LlamaCppErrorKind.HttpError,
                    $"llama.cpp ASR returned HTTP {(int)resp.StatusCode}: {TruncateSnippet(body)}",
                    statusCode: (int)resp.StatusCode,
                    baseUrl: root,
                    modelId: resolvedModel);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new LlamaCppException(
                        LlamaCppErrorKind.InvalidResponse,
                        "Expected JSON object in transcription response.",
                        baseUrl: root,
                        modelId: resolvedModel);
                }

                string text = (TryGetString(doc.RootElement, "text") ?? string.Empty).Trim();
                string? detectedLang = TryGetString(doc.RootElement, "language");
                int elapsedMs = ElapsedMsSince(startTimestamp);
                return new AsrChunkResult(text, detectedLang, elapsedMs);
            }
            catch (JsonException ex)
            {
                throw new LlamaCppException(
                    LlamaCppErrorKind.InvalidResponse,
                    $"Invalid JSON in transcription response: {ex.Message}",
                    baseUrl: root,
                    modelId: resolvedModel,
                    innerException: ex);
            }
        }
    }

    // MARK: - LLM Chat Completions

    public async Task<LlamaChatCompletionResult> CompleteChatAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature = 0.0,
        bool enableThinking = false,
        CancellationToken cancellationToken = default)
    {
        LlmResult detailed = await ChatCompleteAsync(
            baseUrl, modelId, systemPrompt, userPrompt, maxTokens, temperature, enableThinking, cancellationToken).ConfigureAwait(false);
        return new LlamaChatCompletionResult(detailed.Text, detailed.ElapsedMs);
    }

    public async Task<LlmResult> ChatCompleteAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double? temperature = null,
        bool? enableThinking = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(userPrompt);

        string root = RequireRootUrl(baseUrl);
        string resolvedModel = ResolveFullModelId(modelId, isAsr: false);
        LlmRequestDefaultsSpec defaults = SharedSpecLoader.Instance.PromptsValue.LlmRequestDefaults;

        double temp = temperature ?? defaults.Temperature;
        bool thinking = enableThinking ?? defaults.EnableThinking;

        long startTimestamp = Stopwatch.GetTimestamp();

        string requestJson = BuildChatCompletionRequestJson(resolvedModel, systemPrompt, userPrompt, maxTokens, temp, thinking);

        using CancellationTokenSource cts = CreateLinkedTimeout(InferenceTimeout, cancellationToken);
        using HttpRequestMessage req = new(HttpMethod.Post, $"{root}/v1/chat/completions")
        {
            Content = new StringContent(requestJson, Utf8NoBom, "application/json"),
        };

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.ServerUnreachable,
                $"Cannot reach llama.cpp LLM server at {root}.",
                baseUrl: root,
                modelId: resolvedModel,
                innerException: ex);
        }

        using (resp)
        {
            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new LlamaCppException(
                    LlamaCppErrorKind.HttpError,
                    $"llama.cpp chat completion returned HTTP {(int)resp.StatusCode}: {TruncateSnippet(body)}",
                    statusCode: (int)resp.StatusCode,
                    baseUrl: root,
                    modelId: resolvedModel);
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement rootEl = doc.RootElement;
                if (rootEl.ValueKind != JsonValueKind.Object
                    || !rootEl.TryGetProperty("choices", out JsonElement choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    throw new LlamaCppException(
                        LlamaCppErrorKind.InvalidResponse,
                        "Empty choices in chat completion response.",
                        baseUrl: root,
                        modelId: resolvedModel);
                }

                JsonElement firstChoice = choices[0];
                string? rawContent = null;
                if (firstChoice.TryGetProperty("message", out JsonElement msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    rawContent = TryGetString(msg, "content");
                }

                if (rawContent is null)
                {
                    throw new LlamaCppException(
                        LlamaCppErrorKind.InvalidResponse,
                        "Missing message.content in chat completion response.",
                        baseUrl: root,
                        modelId: resolvedModel);
                }

                string? finishReason = TryGetString(firstChoice, "finish_reason");
                bool wasTruncated = string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase);

                int totalPromptTokens = 0;
                int cachedTokens = 0;
                int completionTokens = 0;
                if (rootEl.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    totalPromptTokens = TryGetInt32(usage, "prompt_tokens") ?? 0;
                    completionTokens = TryGetInt32(usage, "completion_tokens") ?? 0;
                    if (usage.TryGetProperty("prompt_tokens_details", out JsonElement details) && details.ValueKind == JsonValueKind.Object)
                    {
                        cachedTokens = TryGetInt32(details, "cached_tokens") ?? 0;
                    }
                }

                // llama.cpp also reports cache reuse in timings.cache_n on some builds.
                if (cachedTokens == 0
                    && rootEl.TryGetProperty("timings", out JsonElement timings)
                    && timings.ValueKind == JsonValueKind.Object)
                {
                    cachedTokens = TryGetInt32(timings, "cache_n") ?? 0;
                }

                int uncachedPromptTokens = Math.Max(0, totalPromptTokens - cachedTokens);
                string cleaned = PromptBuilder.SanitizeModelOutput(rawContent);
                int elapsedMs = ElapsedMsSince(startTimestamp);

                return new LlmResult(
                    Text: cleaned,
                    ElapsedMs: elapsedMs,
                    PromptTokens: uncachedPromptTokens,
                    CachedPromptTokens: cachedTokens,
                    GenerationTokens: completionTokens,
                    PromptMs: 0,
                    GenerateMs: elapsedMs,
                    WasTruncated: wasTruncated);
            }
            catch (JsonException ex)
            {
                throw new LlamaCppException(
                    LlamaCppErrorKind.InvalidResponse,
                    $"Invalid JSON in chat completion response: {ex.Message}",
                    baseUrl: root,
                    modelId: resolvedModel,
                    innerException: ex);
            }
        }
    }

    // MARK: - Warmup Helpers

    public async Task WarmUpAsrAsync(string baseUrl, string modelId, CancellationToken cancellationToken = default)
    {
        float[] silentPulse = new float[5_600]; // 0.35 s silence at 16 kHz
        try
        {
            await TranscribeDetailedAsync(baseUrl, modelId, silentPulse, prompt: null, language: null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlamaCppException)
        {
            // Warmup is strictly best-effort.
        }
    }

    public async Task WarmUpPrefixAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        CancellationToken cancellationToken = default)
    {
        try
        {
            LlmResult first = await ChatCompleteAsync(
                baseUrl,
                modelId,
                systemPrompt,
                userPrompt: "<raw_transcript>\n测试\n</raw_transcript>",
                maxTokens: 1,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (first.CachedPromptTokens == 0 && !cancellationToken.IsCancellationRequested)
            {
                await ChatCompleteAsync(
                    baseUrl,
                    modelId,
                    systemPrompt,
                    userPrompt: "<raw_transcript>\n你好\n</raw_transcript>",
                    maxTokens: 1,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (LlamaCppException)
        {
            // Prefix warmup is strictly best-effort.
        }
    }

    // MARK: - Internal Parsing & Transport Helpers

    private async Task<(HttpStatusCode StatusCode, string Body)> SendGetAsync(
        string url,
        string root,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, url);
            using HttpResponseMessage resp = await _httpClient.SendAsync(req, requestToken).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(requestToken).ConfigureAwait(false);
            return (resp.StatusCode, body);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or TaskCanceledException)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.ServerUnreachable,
                $"Cannot reach llama.cpp server at {root}.",
                baseUrl: root,
                innerException: ex);
        }
    }

    private static IReadOnlyList<LlamaModelInfo> ParseModelsJson(string json, LlamaModelStatus defaultStatusWhenAbsent)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arrayEl;

            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                arrayEl = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = dataEl;
                }
                else if (doc.RootElement.TryGetProperty("models", out JsonElement modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = modelsEl;
                }
                else
                {
                    return [];
                }
            }
            else
            {
                return [];
            }

            List<LlamaModelInfo> results = [];
            foreach (JsonElement item in arrayEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string? id = TryGetString(item, "id") ?? TryGetString(item, "model") ?? TryGetString(item, "name");
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                string modelType = TryGetString(item, "model_type") ?? TryGetString(item, "type") ?? string.Empty;
                LlamaModelStatus status = TryParseModelStatus(item, defaultStatusWhenAbsent) ?? defaultStatusWhenAbsent;
                long downloaded = TryGetInt64Nested(item, "downloaded_bytes", "downloadedBytes", "bytes_downloaded", "downloaded", "progress_bytes") ?? 0;
                long total = TryGetInt64Nested(item, "total_bytes", "totalBytes", "bytes_total", "total", "size") ?? 0;

                results.Add(new LlamaModelInfo(id, status, modelType, downloaded, total));
            }

            return results;
        }
        catch (JsonException ex)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.InvalidResponse,
                $"Failed to parse llama.cpp models response: {ex.Message}",
                innerException: ex);
        }
    }

    private static LlamaModelStatus? TryParseModelStatus(JsonElement obj, LlamaModelStatus? defaultWhenAbsent)
    {
        if (!obj.TryGetProperty("status", out JsonElement statusEl))
        {
            return defaultWhenAbsent;
        }

        string? statusStr = statusEl.ValueKind switch
        {
            JsonValueKind.String => statusEl.GetString(),
            JsonValueKind.Object => TryGetString(statusEl, "value") ?? TryGetString(statusEl, "state"),
            _ => null,
        };

        if (string.IsNullOrWhiteSpace(statusStr))
        {
            return defaultWhenAbsent;
        }

        return statusStr.Trim().ToLowerInvariant() switch
        {
            "unloaded" => LlamaModelStatus.Unloaded,
            "loading" => LlamaModelStatus.Loading,
            "loaded" => LlamaModelStatus.Loaded,
            "sleeping" => LlamaModelStatus.Sleeping,
            "downloading" => LlamaModelStatus.Downloading,
            "incomplete" => LlamaModelStatus.Incomplete,
            _ => LlamaModelStatus.Unknown,
        };
    }

    private static LlamaSseEventKind ParseSseKind(string? raw) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "download_progress" => LlamaSseEventKind.DownloadProgress,
            "download_finished" => LlamaSseEventKind.DownloadFinished,
            "download_failed" => LlamaSseEventKind.DownloadFailed,
            "model_status" => LlamaSseEventKind.ModelStatus,
            _ => LlamaSseEventKind.Unknown,
        };

    private static string? ExtractServerVersion(HttpResponseHeaders headers, string body)
    {
        foreach (string headerName in new[] { "X-Llama-Version", "Server" })
        {
            if (headers.TryGetValues(headerName, out IEnumerable<string>? values))
            {
                string combined = string.Join(" ", values).Trim();
                if (!string.IsNullOrEmpty(combined))
                {
                    return combined;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return TryGetString(doc.RootElement, "build_info")
                        ?? TryGetString(doc.RootElement, "version")
                        ?? TryGetString(doc.RootElement, "server_version");
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON body.
            }
        }

        return null;
    }

    private static DateOnly? ExtractBuildDate(HttpResponseHeaders headers, string body)
    {
        foreach (string headerName in new[] { "X-Llama-Build-Date", "X-Build-Date", "X-Llama-Version", "Server" })
        {
            if (headers.TryGetValues(headerName, out IEnumerable<string>? values))
            {
                foreach (string val in values)
                {
                    DateOnly? parsed = TryParseBuildDate(val);
                    if (parsed.HasValue)
                    {
                        return parsed;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (string field in new[] { "build_date", "build_info", "version", "server_version" })
                    {
                        string? val = TryGetString(doc.RootElement, field);
                        DateOnly? parsed = TryParseBuildDate(val);
                        if (parsed.HasValue)
                        {
                            return parsed;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON body.
            }
        }

        return null;
    }

    private static string BuildChatCompletionRequestJson(
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature,
        bool enableThinking)
    {
        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("model", modelId);
            writer.WriteStartArray("messages");

            writer.WriteStartObject();
            writer.WriteString("role", "system");
            writer.WriteString("content", systemPrompt);
            writer.WriteEndObject();

            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", userPrompt);
            writer.WriteEndObject();

            writer.WriteEndArray();
            writer.WriteNumber("temperature", temperature);
            writer.WriteNumber("max_tokens", maxTokens);

            writer.WriteStartObject("chat_template_kwargs");
            writer.WriteBoolean("enable_thinking", enableThinking);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void AddFormField(MultipartFormDataContent form, string name, string value)
    {
        ByteArrayContent content = new(Utf8NoBom.GetBytes(value));
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = $"\"{name}\"",
        };
        form.Add(content);
    }

    private static string RequireRootUrl(string baseUrl)
    {
        string? root = NormalizedRootUrl(baseUrl);
        if (root is null)
        {
            throw new LlamaCppException(
                LlamaCppErrorKind.InvalidBaseUrl,
                $"Invalid llama.cpp server URL: {baseUrl}",
                baseUrl: baseUrl);
        }

        return root;
    }

    private static CancellationTokenSource CreateLinkedTimeout(TimeSpan timeout, CancellationToken callerToken)
    {
        CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    private static int ElapsedMsSince(long startTimestamp) =>
        Math.Max(0, (int)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);

    private static string TruncateSnippet(string? raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "Unknown error";
        }

        return trimmed.Length <= 200 ? trimmed : trimmed[..200];
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? TryGetInt32(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int val)
            ? val
            : null;

    private static long? TryGetInt64(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long val)
            ? val
            : null;

    private static long? TryGetInt64Nested(JsonElement obj, params string[] propertyNames)
    {
        foreach (string name in propertyNames)
        {
            long? direct = TryGetInt64(obj, name);
            if (direct.HasValue)
            {
                return direct;
            }
        }

        foreach (string container in new[] { "status", "download", "progress" })
        {
            if (obj.TryGetProperty(container, out JsonElement nested) && nested.ValueKind == JsonValueKind.Object)
            {
                foreach (string name in propertyNames)
                {
                    long? found = TryGetInt64(nested, name);
                    if (found.HasValue)
                    {
                        return found;
                    }
                }
            }
        }

        return null;
    }
}

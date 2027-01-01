using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Models;
using Xunit;

namespace VoiceMore.Tests;

/// <summary>
/// Exercises <see cref="LlamaCppClient"/> and <see cref="ModelDownloadManager"/> against a real local
/// <see cref="HttpListener"/> mock llama.cpp server covering health/version, model listing &amp; lifecycle,
/// SSE streaming, multipart WAV ASR, chat completions, URL normalization, and custom model regex validation.
/// </summary>
public sealed class LlamaCppClientTests
{
    [Fact]
    public async Task HealthEndpoint_Handles200_503_500_OfflineAndOutdatedVersionDetection()
    {
        LlamaCppClient client = new();

        // 1. 200 OK with modern build date (>= 2026-12-21) -> Ready, IsOutdatedServer = false
        await using (MockLlamaServer server = new(async ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/health")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.Headers["X-Llama-Version"] = "llama-server b5000 (2026-12-21)";
                await WriteJsonAsync(ctx.Response, """{"status":"ok"}""");
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            LlamaHealthResult result = await client.CheckHealthAsync(server.BaseUrl);
            Assert.Equal(LlamaHealthState.Ready, result.State);
            Assert.Equal(new DateOnly(2026, 12, 21), result.ServerBuildDate);
            Assert.False(result.IsOutdatedServer);
            Assert.Contains("b5000", result.ServerVersion, StringComparison.Ordinal);
        }

        // 2. 200 OK with outdated build date discovered via /props fallback (< 2026-12-21) -> IsOutdatedServer = true
        bool probedProps = false;
        await using (MockLlamaServer server = new(async ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/health")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"status":"ok"}""");
                return;
            }

            if (ctx.Request.Url!.AbsolutePath == "/props")
            {
                probedProps = true;
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"build_info":"b4200-abc (Nov 15 2026)"}""");
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            LlamaHealthResult result = await client.CheckHealthAsync(server.BaseUrl);
            Assert.True(probedProps);
            Assert.Equal(LlamaHealthState.Ready, result.State);
            Assert.Equal(new DateOnly(2026, 11, 15), result.ServerBuildDate);
            Assert.True(result.IsOutdatedServer);
        }

        // 3. 503 Service Unavailable -> Loading
        await using (MockLlamaServer server = new(async ctx =>
        {
            ctx.Response.StatusCode = 503;
            ctx.Response.Headers["X-Llama-Build-Date"] = "2026-12-20";
            await WriteJsonAsync(ctx.Response, """{"status":"loading model"}""");
        }))
        {
            LlamaHealthResult result = await client.CheckHealthAsync(server.BaseUrl);
            Assert.Equal(LlamaHealthState.Loading, result.State);
            Assert.Equal(new DateOnly(2026, 12, 20), result.ServerBuildDate);
            Assert.True(result.IsOutdatedServer);
        }

        // 4. 500 Internal Server Error -> Offline with error message
        await using (MockLlamaServer server = new(async ctx =>
        {
            ctx.Response.StatusCode = 500;
            await WriteJsonAsync(ctx.Response, """{"error":"boom"}""");
        }))
        {
            LlamaHealthResult result = await client.CheckHealthAsync(server.BaseUrl);
            Assert.Equal(LlamaHealthState.Offline, result.State);
            Assert.Contains("500", result.ErrorMessage, StringComparison.Ordinal);
        }

        // 5. Offline unreachable port & invalid URL
        int closedPort = GetFreeLoopbackPort();
        LlamaHealthResult offline = await client.CheckHealthAsync($"http://127.0.0.1:{closedPort}");
        Assert.Equal(LlamaHealthState.Offline, offline.State);

        LlamaHealthResult invalid = await client.CheckHealthAsync("ftp://127.0.0.1:9931");
        Assert.Equal(LlamaHealthState.Offline, invalid.State);
        Assert.Contains("Invalid", invalid.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 6. Build date parser supports ISO, compact YYYYMMDD, and C __DATE__
        Assert.Equal(new DateOnly(2026, 12, 21), LlamaCppClient.TryParseBuildDate("build-2026-12-21"));
        Assert.Equal(new DateOnly(2026, 12, 5), LlamaCppClient.TryParseBuildDate("release-20261205-win"));
        Assert.Equal(new DateOnly(2026, 12, 21), LlamaCppClient.TryParseBuildDate("Dec 21 2026"));
        Assert.Null(LlamaCppClient.TryParseBuildDate("no date here"));
    }

    [Fact]
    public async Task ModelsEndpoints_ParseAllSixStatuses_FallbackToV1_AndPostDownloadLoadUnload()
    {
        LlamaCppClient client = new();
        List<(string Method, string Path, string Body)> recordedRequests = [];

        await using (MockLlamaServer server = new(async ctx =>
        {
            string body = await ReadBodyStringAsync(ctx.Request);
            recordedRequests.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, body));

            if (ctx.Request.HttpMethod == "GET" && ctx.Request.Url.AbsolutePath == "/models")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """
                    {
                      "data": [
                        { "id": "ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0", "status": "loaded", "model_type": "audio_stt" },
                        { "id": "unsloth/Qwen3.5-4B-GGUF:Q4_K_M", "status": { "value": "loading" }, "model_type": "chat" },
                        { "id": "ggml-org/Qwen3-ASR-0.6B-GGUF:Q8_0", "status": "unloaded", "model_type": "asr" },
                        { "id": "unsloth/Qwen3.5-2B-GGUF:Q4_K_M", "status": "sleeping" },
                        { "id": "unsloth/Qwen3-8B-GGUF:Q4_K_M", "status": { "value": "downloading", "downloaded_bytes": 500, "total_bytes": 1000 } },
                        { "id": "ggml-org/gemma-3-12b-it-GGUF:Q4_K_M", "status": "incomplete", "downloaded_bytes": 250, "total_bytes": 1000 },
                        { "id": "silero-vad-16k", "status": "weird_state" }
                      ]
                    }
                    """);
                return;
            }

            if (ctx.Request.HttpMethod == "POST"
                && ctx.Request.Url.AbsolutePath is "/models" or "/models/load" or "/models/unload")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"ok":true}""");
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            IReadOnlyList<LlamaModelInfo> models = await client.ListModelsAsync(server.BaseUrl + "/v1/");
            Assert.Equal(7, models.Count);
            Assert.Equal(LlamaModelStatus.Loaded, models[0].Status);
            Assert.True(models[0].IsAsr);
            Assert.False(models[0].IsChatLlm);

            Assert.Equal(LlamaModelStatus.Loading, models[1].Status);
            Assert.True(models[1].IsChatLlm);

            Assert.Equal(LlamaModelStatus.Unloaded, models[2].Status);
            Assert.True(models[2].IsAsr);

            Assert.Equal(LlamaModelStatus.Sleeping, models[3].Status);
            Assert.True(models[3].IsChatLlm);

            Assert.Equal(LlamaModelStatus.Downloading, models[4].Status);
            Assert.Equal(500, models[4].DownloadedBytes);
            Assert.Equal(1000, models[4].TotalBytes);
            Assert.Equal(0.5, models[4].DownloadProgress, precision: 4);

            Assert.Equal(LlamaModelStatus.Incomplete, models[5].Status);
            Assert.Equal(0.25, models[5].DownloadProgress, precision: 4);

            Assert.Equal(LlamaModelStatus.Unknown, models[6].Status);
            Assert.True(models[6].IsVad);
            Assert.False(models[6].IsAsr);
            Assert.False(models[6].IsChatLlm);

            // POST /models (download), /models/load, /models/unload resolve short names to full model IDs.
            await client.StartModelDownloadAsync(server.BaseUrl, "Qwen3-ASR-1.7B-Q8_0");
            await client.LoadModelAsync(server.BaseUrl, "Qwen3.5-4B-Q4_K_M");
            await client.UnloadModelAsync(server.BaseUrl, "Qwen3-ASR-1.7B-Q8_0");

            Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/models"
                && r.Body.Contains("ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0", StringComparison.Ordinal));
            Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/models/load"
                && r.Body.Contains("unsloth/Qwen3.5-4B-GGUF:Q4_K_M", StringComparison.Ordinal));
            Assert.Contains(recordedRequests, r => r.Method == "POST" && r.Path == "/models/unload"
                && r.Body.Contains("ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0", StringComparison.Ordinal));
        }

        // Verify GET /models 404 -> fallback to GET /v1/models with Loaded default status.
        await using (MockLlamaServer fallbackServer = new(async ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/models")
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                return;
            }

            if (ctx.Request.Url.AbsolutePath == "/v1/models")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"data":[{"id":"Qwen3.5-4B-Q4_K_M"}]}""");
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            IReadOnlyList<LlamaModelInfo> models = await client.ListModelsAsync(fallbackServer.BaseUrl);
            Assert.Single(models);
            Assert.Equal(LlamaModelStatus.Loaded, models[0].Status);
        }
    }

    [Fact]
    public async Task SseStream_ParsesProgressStatusFinishedFailedAndDrivesModelDownloadManager()
    {
        LlamaCppClient client = new();

        // 1. Direct SSE streaming verification
        await using (MockLlamaServer server = new(async ctx =>
        {
            if (ctx.Request.Url!.AbsolutePath == "/models/sse")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                string ssePayload =
                    ": keep-alive comment\n\n" +
                    "event: download_progress\n" +
                    "data: {\"model\":\"ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0\",\"downloaded_bytes\":1250000000,\"total_bytes\":2500000000}\n\n" +
                    "event: model_status\n" +
                    "data: {\"model\":\"unsloth/Qwen3.5-4B-GGUF:Q4_K_M\",\"status\":\"loading\"}\n\n" +
                    "event: download_finished\n" +
                    "data: {\"model\":\"ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0\",\"total_bytes\":2500000000}\n\n" +
                    "event: download_failed\n" +
                    "data: {\"model\":\"custom/broken:Q4\",\"error\":\"network reset\"}\n\n" +
                    "data: [DONE]\n\n";
                byte[] bytes = Encoding.UTF8.GetBytes(ssePayload);
                await ctx.Response.OutputStream.WriteAsync(bytes);
                await ctx.Response.OutputStream.FlushAsync();
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            List<LlamaSseEvent> events = [];
            await foreach (LlamaSseEvent ev in client.StreamModelEventsAsync(server.BaseUrl))
            {
                events.Add(ev);
            }

            Assert.Equal(4, events.Count);
            Assert.Equal(LlamaSseEventKind.DownloadProgress, events[0].Kind);
            Assert.Equal(1_250_000_000L, events[0].DownloadedBytes);
            Assert.Equal(2_500_000_000L, events[0].TotalBytes);

            Assert.Equal(LlamaSseEventKind.ModelStatus, events[1].Kind);
            Assert.Equal(LlamaModelStatus.Loading, events[1].Status);

            Assert.Equal(LlamaSseEventKind.DownloadFinished, events[2].Kind);
            Assert.Equal(LlamaSseEventKind.DownloadFailed, events[3].Kind);
            Assert.Equal("network reset", events[3].ErrorMessage);
        }

        // 2. ModelDownloadManager end-to-end against real HttpListener SSE server
        List<string> postModels = [];
        List<string> unloadModels = [];
        TaskCompletionSource<bool> bothPostsReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (MockLlamaServer packServer = new(async ctx =>
        {
            string path = ctx.Request.Url!.AbsolutePath;
            if (ctx.Request.HttpMethod == "GET" && path == "/models")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"data":[]}""");
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/models")
            {
                string body = await ReadBodyStringAsync(ctx.Request);
                lock (postModels)
                {
                    postModels.Add(body);
                    if (postModels.Count >= 2)
                    {
                        bothPostsReceived.TrySetResult(true);
                    }
                }

                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"ok":true}""");
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/models/unload")
            {
                string body = await ReadBodyStringAsync(ctx.Request);
                lock (unloadModels)
                {
                    unloadModels.Add(body);
                }

                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"ok":true}""");
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path == "/models/sse")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                await bothPostsReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                string streamData =
                    "event: download_progress\ndata: {\"model\":\"ggml-org/Qwen3-ASR-0.6B-GGUF:Q8_0\",\"downloaded_bytes\":450,\"total_bytes\":900}\n\n" +
                    "event: download_finished\ndata: {\"model\":\"ggml-org/Qwen3-ASR-0.6B-GGUF:Q8_0\",\"total_bytes\":900}\n\n" +
                    "event: download_finished\ndata: {\"model\":\"unsloth/Qwen3.5-2B-GGUF:Q4_K_M\",\"total_bytes\":1300}\n\n";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(streamData));
                await ctx.Response.OutputStream.FlushAsync();
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        }))
        {
            using ModelDownloadManager mgr = new(client, isAnyAppWindowForeground: () => false);
            TaskCompletionSource<ModelDownloadCompletedEventArgs> completedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            mgr.DownloadCompleted += args => completedTcs.TrySetResult(args);

            await mgr.StartPackDownloadAsync(packServer.BaseUrl, ModelPackKind.Lite);
            ModelDownloadCompletedEventArgs completed = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await mgr.WaitForMonitorCompletionAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(completed.IsPackDownload);
            Assert.Equal(ModelPackKind.Lite, completed.PackKind);
            Assert.True(completed.ShouldShowBackgroundNotification);
            Assert.False(completed.ShouldShowForegroundToast);
            Assert.Equal("模型准备好了", completed.ForegroundToastText);
            Assert.Equal(ModelCollectionState.Ready, mgr.CurrentSnapshot.State);
            Assert.Equal(100, mgr.CurrentSnapshot.Percentage);
            Assert.Equal(2.2, mgr.CurrentSnapshot.TotalGB, precision: 1);

            // Verify ETA & ready notification helper formulas
            Assert.Equal(8, ModelDownloadManager.ComputeEtaMinutes(5.3, 0.0));
            Assert.Equal(1, ModelDownloadManager.ComputeEtaMinutes(5.3, 5.2));
            (string title, string body) = ModelDownloadManager.BuildReadyNotificationContent(new AppSettings());
            Assert.Equal("模型准备好了", title);
            Assert.Equal("按住右 Fn 就能说话", body);
            (_, string tapBody) = ModelDownloadManager.BuildReadyNotificationContent(new AppSettings
            {
                HotkeyActivationMode = HotkeyActivationMode.SingleTapToggle,
                DictationShortcuts = [ShortcutBinding.RightAlt],
            });
            Assert.Equal("按一下右 Alt 就能说话", tapBody);
        }
    }

    [Fact]
    public async Task AudioTranscriptions_SendsValidMultipartWavPromptAndOptionalLanguage()
    {
        LlamaCppClient client = new();
        List<Dictionary<string, (string? FileName, byte[] Data)>> receivedForms = [];

        await using MockLlamaServer server = new(async ctx =>
        {
            Assert.Equal("POST", ctx.Request.HttpMethod);
            Assert.Equal("/v1/audio/transcriptions", ctx.Request.Url!.AbsolutePath);

            byte[] rawBody = await ReadBodyBytesAsync(ctx.Request);
            Dictionary<string, (string? FileName, byte[] Data)> fields = ParseMultipartForm(ctx.Request.ContentType!, rawBody);
            receivedForms.Add(fields);

            ctx.Response.StatusCode = 200;
            await WriteJsonAsync(ctx.Response, """{"text":"  明天开会  ","language":"zh"}""");
        });

        // Empty buffer short-circuits without network request.
        AsrChunkResult empty = await client.TranscribeDetailedAsync(server.BaseUrl, "Qwen3-ASR-1.7B-Q8_0", ReadOnlyMemory<float>.Empty);
        Assert.Equal(string.Empty, empty.Text);
        Assert.Empty(receivedForms);

        // 1. With prompt and explicit language="zh"
        float[] samples = [0.0f, 0.5f, -0.5f, 1.5f, -1.5f];
        AsrChunkResult res1 = await client.TranscribeDetailedAsync(
            server.BaseUrl,
            "Qwen3-ASR-1.7B-Q8_0",
            samples,
            prompt: "VoiceMore, Python",
            language: "zh");

        Assert.Equal("明天开会", res1.Text);
        Assert.Equal("zh", res1.Language);
        Assert.Single(receivedForms);

        Dictionary<string, (string? FileName, byte[] Data)> form1 = receivedForms[0];
        Assert.Equal("ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0", Encoding.UTF8.GetString(form1["model"].Data));
        Assert.Equal("json", Encoding.UTF8.GetString(form1["response_format"].Data));
        Assert.Equal("0.0", Encoding.UTF8.GetString(form1["temperature"].Data));
        Assert.Equal("VoiceMore, Python", Encoding.UTF8.GetString(form1["prompt"].Data));
        Assert.Equal("zh", Encoding.UTF8.GetString(form1["language"].Data));
        Assert.Equal("audio.wav", form1["file"].FileName);

        byte[] wav = form1["file"].Data;
        Assert.Equal(44 + samples.Length * 2, wav.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(wav, 12, 4));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(16_000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44, 2)));
        Assert.Equal(16384, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(46, 2)));
        Assert.Equal(-16384, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(48, 2)));
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(50, 2)));
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(52, 2)));

        // 2. With language="auto" and empty prompt -> both language and prompt fields MUST be omitted.
        LlamaTranscriptionResult res2 = await client.TranscribeAsync(
            server.BaseUrl,
            "Qwen3-ASR-1.7B-Q8_0",
            samples,
            prompt: "   ",
            language: "auto");

        Assert.Equal("明天开会", res2.Text);
        Assert.Equal(2, receivedForms.Count);
        Assert.False(receivedForms[1].ContainsKey("language"));
        Assert.False(receivedForms[1].ContainsKey("prompt"));
    }

    [Fact]
    public async Task ChatCompletions_SendsTemperature0EnableThinkingFalse_AndParsesTruncatedAndCachedTokens()
    {
        LlamaCppClient client = new();
        List<string> requestBodies = [];
        int callIndex = 0;

        await using MockLlamaServer server = new(async ctx =>
        {
            Assert.Equal("POST", ctx.Request.HttpMethod);
            Assert.Equal("/v1/chat/completions", ctx.Request.Url!.AbsolutePath);

            string reqBody = await ReadBodyStringAsync(ctx.Request);
            requestBodies.Add(reqBody);
            int current = Interlocked.Increment(ref callIndex);

            ctx.Response.StatusCode = 200;
            if (current == 1)
            {
                await WriteJsonAsync(ctx.Response, """
                    {
                      "choices": [
                        {
                          "message": { "content": "<think>internal reasoning</think>\n明天周四开会。" },
                          "finish_reason": "stop"
                        }
                      ],
                      "usage": {
                        "prompt_tokens": 500,
                        "completion_tokens": 12,
                        "prompt_tokens_details": { "cached_tokens": 420 }
                      }
                    }
                    """);
            }
            else
            {
                await WriteJsonAsync(ctx.Response, """
                    {
                      "choices": [
                        {
                          "message": { "content": "截断后的内容<think>unclosed" },
                          "finish_reason": "length"
                        }
                      ],
                      "usage": { "prompt_tokens": 300, "completion_tokens": 128 },
                      "timings": { "cache_n": 250 }
                    }
                    """);
            }
        });

        LlmResult r1 = await client.ChatCompleteAsync(
            server.BaseUrl,
            "Qwen3.5-4B-Q4_K_M",
            systemPrompt: "System prompt",
            userPrompt: "<raw_transcript>\n嗯明天周四开会\n</raw_transcript>",
            maxTokens: 256);

        Assert.Equal("明天周四开会。", r1.Text);
        Assert.False(r1.WasTruncated);
        Assert.Equal(420, r1.CachedPromptTokens);
        Assert.Equal(80, r1.PromptTokens);
        Assert.Equal(12, r1.GenerationTokens);

        using (JsonDocument reqDoc = JsonDocument.Parse(requestBodies[0]))
        {
            JsonElement reqRoot = reqDoc.RootElement;
            Assert.Equal("unsloth/Qwen3.5-4B-GGUF:Q4_K_M", reqRoot.GetProperty("model").GetString());
            Assert.Equal(0.0, reqRoot.GetProperty("temperature").GetDouble());
            Assert.Equal(256, reqRoot.GetProperty("max_tokens").GetInt32());
            Assert.False(reqRoot.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            Assert.Equal("system", reqRoot.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("user", reqRoot.GetProperty("messages")[1].GetProperty("role").GetString());
        }

        // Second call verifies finish_reason="length" -> WasTruncated=true and timings.cache_n fallback
        LlmResult r2 = await client.ChatCompleteAsync(
            server.BaseUrl,
            "unsloth/Qwen3.5-4B-GGUF:Q4_K_M",
            systemPrompt: "System prompt",
            userPrompt: "long text",
            maxTokens: 128);

        Assert.Equal("截断后的内容", r2.Text);
        Assert.True(r2.WasTruncated);
        Assert.Equal(250, r2.CachedPromptTokens);
        Assert.Equal(50, r2.PromptTokens);
    }

    [Fact]
    public void UrlNormalization_LocalhostCheck_CustomModelRegex_AndLargeWavEncoding()
    {
        Assert.Equal("http://127.0.0.1:9931", LlamaCppClient.NormalizedRootUrl("  http://127.0.0.1:9931/v1/  "));
        Assert.Equal("https://gpu.example.com/llama", LlamaCppClient.NormalizedRootUrl("https://gpu.example.com/llama/V1/"));
        Assert.Null(LlamaCppClient.NormalizedRootUrl("ftp://127.0.0.1:9931"));
        Assert.Null(LlamaCppClient.NormalizedRootUrl("not-a-url"));
        Assert.Null(LlamaCppClient.NormalizedRootUri(null));

        Assert.True(LlamaCppClient.IsLocalhostUrl("http://127.0.0.1:9931"));
        Assert.True(LlamaCppClient.IsLocalhostUrl("http://localhost:9931/v1"));
        Assert.True(LlamaCppClient.IsLocalhostUrl("http://[::1]:9931"));
        Assert.False(LlamaCppClient.IsLocalhostUrl("http://192.168.1.50:9931"));
        Assert.False(LlamaCppClient.IsLocalhostUrl("https://api.example.com"));

        // Custom model ID regex ^[\w.-]+/[\w.-]+(:[\w.-]+)?$
        Assert.True(LlamaCppClient.ValidateCustomModelId("ggml-org/Qwen3-ASR-1.7B-GGUF:Q8_0"));
        Assert.True(LlamaCppClient.ValidateCustomModelId("unsloth/Qwen3.5-4B-GGUF"));
        Assert.True(LlamaCppClient.ValidateCustomModelId("my_org.1/model-v2.5:Q4_K_M"));
        Assert.False(LlamaCppClient.ValidateCustomModelId(""));
        Assert.False(LlamaCppClient.ValidateCustomModelId("no-slash-model"));
        Assert.False(LlamaCppClient.ValidateCustomModelId("a/b/c"));
        Assert.False(LlamaCppClient.ValidateCustomModelId("org/repo:Q4:extra"));
        Assert.False(LlamaCppClient.ValidateCustomModelId("org/repo with space"));
        Assert.False(LlamaCppClient.ValidateCustomModelId("org/repo;rm -rf"));

        // Large 5-second (80,000 samples) WAV encoding matches macOS vectorized WAV test verbatim
        float[] large = new float[80_000];
        for (int i = 0; i < large.Length; i++)
        {
            large[i] = (i % 5) switch
            {
                0 => 0.0f,
                1 => 0.5f,
                2 => -0.5f,
                3 => 1.5f,
                _ => -1.5f,
            };
        }

        byte[] wav = LlamaCppClient.EncodeWavPcm16(large, 16_000);
        Assert.Equal(44 + 80_000 * 2, wav.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 0 * 2, 2)));
        Assert.Equal(16384, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 1 * 2, 2)));
        Assert.Equal(-16384, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 2 * 2, 2)));
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 3 * 2, 2)));
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 4 * 2, 2)));
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 79_998 * 2, 2)));
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44 + 79_999 * 2, 2)));
    }

    [Fact]
    public async Task ModelDownloadManager_DistinguishesUserPauseStopFromNetworkCutAndResumes()
    {
        LlamaCppClient client = new();
        List<string> unloaded = [];
        int sseConnections = 0;

        await using MockLlamaServer server = new(async ctx =>
        {
            string path = ctx.Request.Url!.AbsolutePath;
            if (ctx.Request.HttpMethod == "GET" && path == "/models")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"data":[{"id":"ggml-org/Qwen3-ASR-0.6B-GGUF:Q8_0","status":"incomplete","downloaded_bytes":300,"total_bytes":900}]}""");
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/models")
            {
                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"ok":true}""");
                return;
            }

            if (ctx.Request.HttpMethod == "POST" && path == "/models/unload")
            {
                string body = await ReadBodyStringAsync(ctx.Request);
                lock (unloaded)
                {
                    unloaded.Add(body);
                }

                ctx.Response.StatusCode = 200;
                await WriteJsonAsync(ctx.Response, """{"ok":true}""");
                return;
            }

            if (ctx.Request.HttpMethod == "GET" && path == "/models/sse")
            {
                int connNum = Interlocked.Increment(ref sseConnections);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                if (connNum == 1)
                {
                    // Keep stream open until client pauses via PauseAsync.
                    byte[] keepAlive = Encoding.UTF8.GetBytes(": open\n\n");
                    await ctx.Response.OutputStream.WriteAsync(keepAlive);
                    await ctx.Response.OutputStream.FlushAsync();
                    await Task.Delay(500);
                    ctx.Response.Close();
                }
                else
                {
                    // Unexpected abrupt disconnect -> triggers Cut state!
                    ctx.Response.Close();
                }

                return;
            }

            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
        });

        using ModelDownloadManager mgr = new(client);
        await mgr.StartSingleModelDownloadAsync(server.BaseUrl, "Qwen3-ASR-0.6B-Q8_0", isAsr: true);
        Assert.Equal(ModelCollectionState.Run, mgr.CurrentSnapshot.State);

        // User-initiated pause -> POST /models/unload + State == Stop (WasUserPaused = true)
        await mgr.PauseAsync();
        Assert.Equal(ModelCollectionState.Stop, mgr.CurrentSnapshot.State);
        Assert.True(mgr.CurrentSnapshot.WasUserPaused);
        Assert.Contains(unloaded, static u => u.Contains("ggml-org/Qwen3-ASR-0.6B-GGUF:Q8_0", StringComparison.Ordinal));

        // Resume -> server abruptly closes SSE -> State == Cut (WasUserPaused = false)
        await mgr.ResumeAsync();
        await mgr.WaitForMonitorCompletionAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ModelCollectionState.Cut, mgr.CurrentSnapshot.State);
        Assert.False(mgr.CurrentSnapshot.WasUserPaused);
    }

    // -------------------------------------------------------------------------
    // Local HttpListener Test Harness
    // -------------------------------------------------------------------------

    private static int GetFreeLoopbackPort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<byte[]> ReadBodyBytesAsync(HttpListenerRequest request)
    {
        using MemoryStream ms = new();
        await request.InputStream.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task<string> ReadBodyStringAsync(HttpListenerRequest request) =>
        Encoding.UTF8.GetString(await ReadBodyBytesAsync(request));

    private static async Task WriteJsonAsync(HttpListenerResponse response, string json)
    {
        response.ContentType = "application/json; charset=utf-8";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        await response.OutputStream.FlushAsync();
        response.Close();
    }

    private static Dictionary<string, (string? FileName, byte[] Data)> ParseMultipartForm(string contentType, byte[] body)
    {
        const string marker = "boundary=";
        int bIdx = contentType.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        Assert.True(bIdx >= 0, $"Missing multipart boundary in '{contentType}'");
        string boundary = contentType[(bIdx + marker.Length)..].Trim().Trim('"');
        byte[] delim = Encoding.ASCII.GetBytes("--" + boundary);
        byte[] headerSep = "\r\n\r\n"u8.ToArray();

        Dictionary<string, (string? FileName, byte[] Data)> result = new(StringComparer.Ordinal);
        int pos = IndexOfBytes(body, delim, 0);
        while (pos >= 0)
        {
            int partStart = pos + delim.Length;
            if (partStart + 2 <= body.Length && body[partStart] == '-' && body[partStart + 1] == '-')
            {
                break;
            }

            if (partStart + 2 <= body.Length && body[partStart] == '\r' && body[partStart + 1] == '\n')
            {
                partStart += 2;
            }

            int nextDelim = IndexOfBytes(body, delim, partStart);
            if (nextDelim < 0)
            {
                break;
            }

            int partEnd = nextDelim;
            if (partEnd >= 2 && body[partEnd - 2] == '\r' && body[partEnd - 1] == '\n')
            {
                partEnd -= 2;
            }

            int hdrEnd = IndexOfBytes(body, headerSep, partStart);
            if (hdrEnd >= 0 && hdrEnd < partEnd)
            {
                string headersText = Encoding.UTF8.GetString(body, partStart, hdrEnd - partStart);
                byte[] content = body[(hdrEnd + 4)..partEnd];
                string? name = ExtractHeaderParam(headersText, "name");
                string? fileName = ExtractHeaderParam(headersText, "filename");
                if (name is not null)
                {
                    result[name] = (fileName, content);
                }
            }

            pos = nextDelim;
        }

        return result;
    }

    private static string? ExtractHeaderParam(string headers, string paramName)
    {
        string needle = $"{paramName}=\"";
        int idx = headers.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            return null;
        }

        int start = idx + needle.Length;
        int end = headers.IndexOf('"', start);
        return end > start ? headers[start..end] : null;
    }

    private static int IndexOfBytes(byte[] haystack, byte[] needle, int startIndex)
    {
        for (int i = startIndex; i <= haystack.Length - needle.Length; i++)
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

    private sealed class MockLlamaServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public string BaseUrl { get; }

        public MockLlamaServer(Func<HttpListenerContext, Task> handler)
        {
            int port = GetFreeLoopbackPort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loopTask = Task.Run(() => ServeLoopAsync(handler));
        }

        private async Task ServeLoopAsync(Func<HttpListenerContext, Task> handler)
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await handler(ctx).ConfigureAwait(false);
                    }
                    catch
                    {
                        try
                        {
                            ctx.Response.StatusCode = 500;
                            ctx.Response.Close();
                        }
                        catch
                        {
                            // Ignore response already closed.
                        }
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch
            {
                // Ignore listener shutdown race.
            }

            try
            {
                await _loopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignore timeout on shutdown.
            }

            _cts.Dispose();
        }
    }
}

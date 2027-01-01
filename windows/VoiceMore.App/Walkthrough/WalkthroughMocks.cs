using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VoiceMore.App.Services;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.Platform;

namespace VoiceMore.App.Walkthrough;

/// <summary>
/// Isolated temporary storage root for <c>--ui-walkthrough</c> runs so production
/// <c>%LOCALAPPDATA%\VoiceMore</c> settings, SQLite history, and audio archives are never touched.
/// Automatically cleaned up on disposal after all stores close.
/// </summary>
public sealed class WalkthroughEnvironment : IDisposable
{
    private bool _disposed;

    public string RootDirectory { get; }
    public string SettingsPath { get; }
    public string DatabasePath { get; }
    public string StyleProfilePath { get; }
    public string AudioArchiveDirectory { get; }

    public WalkthroughEnvironment()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"VoiceMore_Walkthrough_{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootDirectory);

        SettingsPath = Path.Combine(RootDirectory, "settings.json");
        DatabasePath = Path.Combine(RootDirectory, "voicemore.sqlite");
        StyleProfilePath = Path.Combine(RootDirectory, "style_profile.json");
        AudioArchiveDirectory = Path.Combine(RootDirectory, "audio_archive");
        Directory.CreateDirectory(AudioArchiveDirectory);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        TryDeleteDirectory(RootDirectory);
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }
    }
}

/// <summary>
/// Deterministic sample data catalog loaded strictly during <c>--ui-walkthrough</c> runs
/// (never hardcoded into production startup). Seeds realistic 30-day analytics, multi-mode history,
/// dictionary hotwords/replacements, 5-scene app rules, and a 72% personal style profile.
/// </summary>
public static class FixtureCatalog
{
    public const string PrimaryDictationAudioFile = "walkthrough_dict_today_1.m4a";
    public const string FailedRecordingAudioFile = "walkthrough_failed_1.m4a";

    public static AppSettings CreateDefaultSettings() => new()
    {
        Appearance = AppAppearance.Light,
        HasCompletedOnboarding = true,
        HasReceivedRightFn = true,
        KeepRunningOnClose = true,
        IncognitoMode = false,
        HistoryRetention = HistoryRetentionPolicy.Forever,
        AudioArchiveMaxMB = 500,
        EnableAutoDictionaryLearning = true,
        EnablePersonalStyleLearning = true,
        EnableWhisperMode = false,
        BackgroundAudioMode = BackgroundAudioProcessingMode.HybridAEC,
        EnableInteractionSounds = true,
        HotkeyActivationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
        DictationShortcuts = [ShortcutBinding.RightFn],
        TranslationShortcuts = [ShortcutBinding.RightFnShift],
        TranslationTargetLanguages = ["en", "zh-Hans", "ja"],
        ActiveTranslationLanguageCode = "en",
        EnableLiveCursorDraft = true,
        EnableStreamingVAD = true,
        EnableSelectionEdit = true,
        EnableLLMRewrite = true,
        EnableAutoPreload = true,
        HideIMENotice = false,
        HideGlobeKeyNotice = false,
    };

    public static PersonalStyleProfile CreateDefaultStyleProfile() => new()
    {
        AnalyzedRecordCount = 148,
        LastDistilledRecordCount = 148,
        LastDistilledHistoryId = 148,
        LastUpdatedAt = DateTimeOffset.Now.AddHours(-2),
        FormalityScore = 0.64,
        ConcisenessScore = 0.78,
        MatchProgress = 0.72,
        StyleSummary = "Direct, structured Mandarin with concise phrasing, English product/technical terms preserved verbatim, and minimal filler.",
        LocalizedSummary = "整体偏简洁直接，习惯先说结论再补充要点；中文句子中保留英文产品与技术术语原拼写，不加多余客套。",
        Traits =
        [
            "Concise & direct",
            "Polite & professional",
            "Natural ZH/EN technical mix",
        ],
        SceneCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["chat"] = 58,
            ["email"] = 36,
            ["code"] = 28,
            ["document"] = 18,
            ["general"] = 8,
        },
    };

    public static void SeedAll(
        DatabaseStore database,
        SettingsStore settingsStore,
        PersonalStyleProfileStore styleProfileStore,
        MockAudioArchiveStore audioArchive,
        DateTimeOffset? referenceNow = null)
    {
        DateTimeOffset now = referenceNow ?? DateTimeOffset.Now;
        settingsStore.Save(CreateDefaultSettings());
        styleProfileStore.Save(CreateDefaultStyleProfile());

        SeedHistory(database, audioArchive, now);
        SeedDictionary(database, now);
        SeedAppStyleRules(database);
    }

    public static void SeedHistory(
        DatabaseStore database,
        MockAudioArchiveStore audioArchive,
        DateTimeOffset? referenceNow = null)
    {
        DateTimeOffset now = referenceNow ?? DateTimeOffset.Now;
        database.ClearHistory();
        audioArchive.DeleteAll();

        // Today — primary showcase records across all modes & edge cases
        audioArchive.SeedVirtualFile(PrimaryDictationAudioFile, 14.2, 228_400);
        audioArchive.SeedVirtualFile("walkthrough_trans_en_1.m4a", 7.8, 124_800);
        audioArchive.SeedVirtualFile("walkthrough_edit_1.m4a", 5.6, 89_600);
        audioArchive.SeedVirtualFile(FailedRecordingAudioFile, 6.4, 102_400);
        audioArchive.SeedVirtualFile("walkthrough_trans_ja_1.m4a", 6.1, 97_600);
        audioArchive.SeedVirtualFile("walkthrough_dict_yest_1.m4a", 9.5, 152_000);

        // 1. Primary Dictation with clear raw -> final diff & audio file (Outlook — matches global search "Outlook")
        database.AppendHistory(
            appName: "Outlook",
            bundleId: "OUTLOOK.EXE",
            mode: DictationMode.Dictation,
            rawTranscript: "嗯明天周三哦不对周四下午三点我们在会议室同步一下 Outlook 邮件模板和 Voice More 的发布节奏哈然后把验收清单发给研发",
            finalText: "周四下午三点，我们在会议室同步一下 Outlook 邮件模板与 Voice More 的发布节奏，随后把验收清单发给研发团队。",
            selectedText: string.Empty,
            asrMs: 310,
            llmMs: 265,
            audioDurationSeconds: 14.2,
            audioFile: PrimaryDictationAudioFile,
            targetLanguage: string.Empty,
            createdAt: now.AddMinutes(-18));

        // 2. Translation (EN) in VS Code
        database.AppendHistory(
            appName: "VS Code",
            bundleId: "Code.exe",
            mode: DictationMode.Translation,
            rawTranscript: "请把离线音频降噪模块的参数改成可配置，并且补上边界条件的单元测试。",
            finalText: "Please make the offline audio denoising parameters configurable and add unit tests covering edge cases.",
            selectedText: string.Empty,
            asrMs: 240,
            llmMs: 310,
            audioDurationSeconds: 7.8,
            audioFile: "walkthrough_trans_en_1.m4a",
            targetLanguage: "en",
            createdAt: now.AddMinutes(-42));

        // 3. SelectionEdit (3-section layout) in Word
        database.AppendHistory(
            appName: "Word",
            bundleId: "WINWORD.EXE",
            mode: DictationMode.SelectionEdit,
            rawTranscript: "改简短一点 → 语气更正式一些",
            finalText: "本地推理架构现已支持离线语音识别与实时润色，平均响应耗时控制在 400 毫秒以内。",
            selectedText: "我们现在这套跑在自己电脑上的本地模型方案已经完全可以不联网就识别说话内容，而且还能顺手把口语整理得通顺一点，整体速度也很快差不多四百毫秒就能出结果。",
            asrMs: 205,
            llmMs: 290,
            audioDurationSeconds: 5.6,
            audioFile: "walkthrough_edit_1.m4a",
            targetLanguage: string.Empty,
            createdAt: now.AddHours(-1).AddMinutes(-15));

        // 4. Failed / Unrecognized audio recording (WeChat)
        database.AppendHistory(
            appName: "微信",
            bundleId: "Weixin.exe",
            mode: DictationMode.Dictation,
            rawTranscript: string.Empty,
            finalText: string.Empty,
            selectedText: string.Empty,
            asrMs: 0,
            llmMs: 0,
            audioDurationSeconds: 6.4,
            audioFile: FailedRecordingAudioFile,
            targetLanguage: string.Empty,
            createdAt: now.AddHours(-2));

        // 5. Dictation with EMPTY audioFile (Notion — verifies audio playback row is hidden)
        database.AppendHistory(
            appName: "Notion",
            bundleId: "Notion.exe",
            mode: DictationMode.Dictation,
            rawTranscript: "产品需求评审结论 第一优先级先把 WinUI 桌面端无干扰验证跑通 第二优先级补充自定义模型下载提示",
            finalText: "产品需求评审结论：\n1. 第一优先级：完成 WinUI 桌面端离屏自动化验证。\n2. 第二优先级：补充自定义模型下载状态提示。",
            selectedText: string.Empty,
            asrMs: 275,
            llmMs: 240,
            audioDurationSeconds: 10.4,
            audioFile: string.Empty,
            targetLanguage: string.Empty,
            createdAt: now.AddHours(-3));

        // 6. Yesterday: Translation (JA) in Feishu
        database.AppendHistory(
            appName: "飞书",
            bundleId: "Feishu.exe",
            mode: DictationMode.Translation,
            rawTranscript: "明天的客户演示资料已经更新到共享文档里，方便的时候请确认一下。",
            finalText: "明日のクライアント向けデモ資料を共有ドキュメントに更新しました。お時間のある際にご確認ください。",
            selectedText: string.Empty,
            asrMs: 230,
            llmMs: 340,
            audioDurationSeconds: 6.1,
            audioFile: "walkthrough_trans_ja_1.m4a",
            targetLanguage: "ja",
            createdAt: now.AddDays(-1).AddHours(-2));

        // 7. Yesterday: Dictation in WeChat
        database.AppendHistory(
            appName: "微信",
            bundleId: "Weixin.exe",
            mode: DictationMode.Dictation,
            rawTranscript: "好的收到我待会儿把最新的安装包发群里大家顺手测一下",
            finalText: "好的收到，我待会儿把最新安装包发群里，大家顺手测一下",
            selectedText: string.Empty,
            asrMs: 195,
            llmMs: 185,
            audioDurationSeconds: 9.5,
            audioFile: "walkthrough_dict_yest_1.m4a",
            targetLanguage: string.Empty,
            createdAt: now.AddDays(-1).AddHours(-5));

        // Deterministic 30-day analytics records (12-day consecutive streak + natural skyline)
        (string AppName, string BundleId)[] topApps =
        [
            ("微信", "Weixin.exe"),
            ("VS Code", "Code.exe"),
            ("Outlook", "OUTLOOK.EXE"),
            ("Notion", "Notion.exe"),
            ("Word", "WINWORD.EXE"),
        ];

        string[] sampleSentences =
        [
            "本地语音识别与流式端点检测已经全部切换到原生模块，整体延迟明显下降，体验非常顺畅。",
            "请确认一下这周的版本发布窗口，我们需要在周五下午前完成最终构建和回归测试，确保没有遗留问题。",
            "关于快捷键冲突的问题，已经在设置里加入实时校验和一键切换右 Alt 的建议方案，用户上手成本低很多。",
            "这份设计方案整体结构很清晰，建议把音频回声消除和轻声模式的参数说明再补充两行，方便后续排查。",
            "今天的联调进度符合预期，明天上午重点验证多显示器 DPI 缩放和高对比度模式下的悬浮语音条表现。",
        ];

        // Daily word multiplier profile over daysAgo = 2..29 (zero on days 13, 19, 24 for realistic breaks)
        int[] dailyRepeats =
        [
            3, 4, 2, 5, 3, 4, 2, 5, 4, 3, // daysAgo 2..11 (consecutive streak = 12 days including today & yesterday!)
            0, 2, 4, 3, 5, 2, 0, 3, 4, 2, // daysAgo 12..21
            4, 0, 3, 5, 2, 3, 4, 2,       // daysAgo 22..29
        ];

        for (int i = 0; i < dailyRepeats.Length; i++)
        {
            int daysAgo = i + 2;
            int repeats = dailyRepeats[i];
            if (repeats <= 0)
            {
                continue;
            }

            for (int j = 0; j < repeats; j++)
            {
                (string appName, string bundleId) = topApps[(i * 3 + j) % topApps.Length];
                string baseSentence = sampleSentences[(i + j) % sampleSentences.Length];
                string finalText = string.Concat(Enumerable.Repeat(baseSentence, 1 + ((i + j) % 3)));
                double durationSec = Math.Round(finalText.Length / 2.9, 1);

                database.AppendHistory(
                    appName: appName,
                    bundleId: bundleId,
                    mode: DictationMode.Dictation,
                    rawTranscript: finalText,
                    finalText: finalText,
                    selectedText: string.Empty,
                    asrMs: 220 + ((i * 17 + j * 13) % 120),
                    llmMs: 210 + ((i * 23 + j * 11) % 140),
                    audioDurationSeconds: durationSec,
                    audioFile: string.Empty,
                    targetLanguage: string.Empty,
                    createdAt: now.AddDays(-daysAgo).AddHours(-(j + 1)));
            }
        }
    }

    public static void SeedDictionary(DatabaseStore database, DateTimeOffset? referenceNow = null)
    {
        DateTimeOffset now = referenceNow ?? DateTimeOffset.Now;
        foreach (DictionaryEntry existing in database.ListDictionaryEntries())
        {
            database.DeleteDictionaryEntry(existing.Id);
        }

        // Oldest first so newest appears at top (ORDER BY created_at DESC, id DESC)
        database.AddDictionaryEntry("阿姆斯特", "TypeScript", "", DictionaryEntrySource.AutoLearned, "", now.AddDays(-4));
        database.AddDictionaryEntry("库伯尼提", "Kubernetes", "", DictionaryEntrySource.AutoLearned, "", now.AddDays(-3));
        database.AddDictionaryEntry("欧特卢克", "Outlook", "微软邮箱客户端", DictionaryEntrySource.Manual, "应用", now.AddDays(-2));
        database.AddDictionaryEntry("拉玛", "llama.cpp", "本地模型推理服务", DictionaryEntrySource.Manual, "技术", now.AddDays(-1));
        database.AddDictionaryEntry(string.Empty, "Silero VAD", "语音端点检测热词", DictionaryEntrySource.Manual, "技术", now.AddHours(-3));
        database.AddDictionaryEntry("voice more", "Voice More", "品牌名保留空格与大小写", DictionaryEntrySource.Manual, "产品", now.AddHours(-1));
    }

    public static void SeedAppStyleRules(DatabaseStore database)
    {
        foreach (AppStyleRule existing in database.ListAppStyleRules())
        {
            database.DeleteAppStyleRule(existing.BundleId);
        }

        AppStyleRule[] rules =
        [
            new("msedge.exe", "Microsoft Edge", WritingScene.General, string.Empty),
            new("Weixin.exe", "微信", WritingScene.Chat, "句末不加句号，保持自然口语"),
            new("Feishu.exe", "飞书", WritingScene.Chat, string.Empty),
            new("OUTLOOK.EXE", "Outlook", WritingScene.Email, "礼貌简洁，段落清楚"),
            new("Code.exe", "VS Code", WritingScene.Code, "保留英文技术术语与驼峰命名"),
            new("devenv.exe", "Visual Studio", WritingScene.Code, string.Empty),
            new("Notion.exe", "Notion", WritingScene.Document, "先给结论再分点展开"),
            new("WINWORD.EXE", "Word", WritingScene.Document, string.Empty),
        ];

        foreach (AppStyleRule rule in rules)
        {
            database.UpsertAppStyleRule(rule);
        }
    }

    public static IReadOnlyList<LlamaModelInfo> CreateDefaultServerModels() =>
    [
        new("Qwen3-ASR-1.7B-Q8_0", LlamaModelStatus.Loaded, "audio_stt", 2_684_354_560, 2_684_354_560),
        new("Qwen3.5-4B-Q4_K_M", LlamaModelStatus.Loaded, "chat", 3_006_477_107, 3_006_477_107),
        new("Qwen3-ASR-0.6B-Q8_0", LlamaModelStatus.Unloaded, "audio_stt", 966_367_641, 966_367_641),
        new("Qwen3.5-2B-Q4_K_M", LlamaModelStatus.Unloaded, "chat", 1_395_864_371, 1_395_864_371),
    ];

    public static ModelDownloadSnapshot CreateRunningDownloadSnapshot(
        ModelPackKind pack = ModelPackKind.Full,
        double downloadedGB = 2.3,
        int percent = 43,
        int etaMinutes = 4)
    {
        double asrSize = pack == ModelPackKind.Lite ? 0.9 : 2.5;
        double llmSize = pack == ModelPackKind.Lite ? 1.3 : 2.8;
        double totalGB = Math.Round(asrSize + llmSize, 2);
        double asrGot = Math.Min(asrSize, Math.Round(downloadedGB * 0.65, 2));
        double llmGot = Math.Min(llmSize, Math.Round(Math.Max(0.0, downloadedGB - asrGot), 2));

        ModelPresetInfo asrPreset = ModelPresetInfo.AsrPresets.First(p => p.Pack == pack);
        ModelPresetInfo llmPreset = ModelPresetInfo.LlmPresets.First(p => p.Pack == pack);

        return new ModelDownloadSnapshot(
            State: ModelCollectionState.Run,
            ActivePack: pack,
            IsPackDownload: true,
            TotalGB: totalGB,
            DownloadedGB: Math.Min(totalGB, downloadedGB),
            Percentage: Math.Clamp(percent, 0, 100),
            EstimatedMinutesRemaining: etaMinutes,
            WasUserPaused: false,
            Items:
            [
                new(
                    asrPreset.ShortName,
                    asrPreset.FullModelId,
                    IsAsr: true,
                    Status: asrGot >= asrSize - 0.01 ? LlamaModelStatus.Unloaded : LlamaModelStatus.Downloading,
                    TotalGB: asrSize,
                    DownloadedGB: asrGot,
                    DownloadedBytes: (long)(asrGot * 1024 * 1024 * 1024),
                    TotalBytes: (long)(asrSize * 1024 * 1024 * 1024),
                    IsCompleted: asrGot >= asrSize - 0.01),
                new(
                    llmPreset.ShortName,
                    llmPreset.FullModelId,
                    IsAsr: false,
                    Status: llmGot >= llmSize - 0.01 ? LlamaModelStatus.Unloaded : LlamaModelStatus.Downloading,
                    TotalGB: llmSize,
                    DownloadedGB: llmGot,
                    DownloadedBytes: (long)(llmGot * 1024 * 1024 * 1024),
                    TotalBytes: (long)(llmSize * 1024 * 1024 * 1024),
                    IsCompleted: llmGot >= llmSize - 0.01),
            ]);
    }
}

/// <summary>
/// Registers all isolated walkthrough mocks and temp-directory stores into DI before the
/// application service provider is built during <c>--ui-walkthrough</c>.
/// </summary>
public static class WalkthroughServices
{
    public static void Configure(IServiceCollection services)
    {
        WalkthroughEnvironment env = new();
        services.AddSingleton(env);

        services.Replace(ServiceDescriptor.Singleton(_ => new SettingsStore(env.SettingsPath)));
        services.Replace(ServiceDescriptor.Singleton(_ => new DatabaseStore(env.DatabasePath)));
        services.Replace(ServiceDescriptor.Singleton(_ => new PersonalStyleProfileStore(env.StyleProfilePath)));
        services.Replace(ServiceDescriptor.Singleton<IDspEngine>(_ => new FallbackDspEngine()));

        MockAudioDeviceManager audioDevices = new();
        MockAudioRecorder audioRecorder = new();
        MockSoundFeedback soundFeedback = new();
        MockAudioArchiveStore audioArchive = new(env.AudioArchiveDirectory);
        MockAudioPlaybackController audioPlayback = new();
        MockTextInjector textInjector = new();
        MockContextCapture contextCapture = new();
        MockPostDictationEditObserver editObserver = new();
        MockTsfBridge tsfBridge = new();
        MockMouseClickMonitor mouseClickMonitor = new();
        MockHotkeyMonitor hotkeyMonitor = new();
        MockSystemServices systemServices = new();
        MockLlamaCppClient llamaClient = new();

        services.AddSingleton(audioDevices);
        services.AddSingleton(audioRecorder);
        services.AddSingleton(soundFeedback);
        services.AddSingleton(audioArchive);
        services.AddSingleton(audioPlayback);
        services.AddSingleton(textInjector);
        services.AddSingleton(contextCapture);
        services.AddSingleton(editObserver);
        services.AddSingleton(tsfBridge);
        services.AddSingleton(mouseClickMonitor);
        services.AddSingleton(hotkeyMonitor);
        services.AddSingleton(systemServices);
        services.AddSingleton(llamaClient);

        services.Replace(ServiceDescriptor.Singleton<IAudioDeviceManager>(audioDevices));
        services.Replace(ServiceDescriptor.Singleton<IAudioRecorder>(audioRecorder));
        services.Replace(ServiceDescriptor.Singleton<ISoundFeedback>(soundFeedback));
        services.Replace(ServiceDescriptor.Singleton<IAudioArchiveStore>(audioArchive));
        services.Replace(ServiceDescriptor.Singleton<IAudioPlaybackController>(audioPlayback));
        services.Replace(ServiceDescriptor.Singleton<ITextInjector>(textInjector));
        services.Replace(ServiceDescriptor.Singleton<IContextCapture>(contextCapture));
        services.Replace(ServiceDescriptor.Singleton<IPostDictationEditObserver>(editObserver));
        services.Replace(ServiceDescriptor.Singleton<ITsfBridge>(tsfBridge));
        services.Replace(ServiceDescriptor.Singleton<IMouseClickMonitor>(mouseClickMonitor));
        services.Replace(ServiceDescriptor.Singleton<IHotkeyMonitor>(hotkeyMonitor));
        services.Replace(ServiceDescriptor.Singleton<INotificationService>(NullNotificationService.Instance));
        services.Replace(ServiceDescriptor.Singleton<ISystemServices>(systemServices));
        services.Replace(ServiceDescriptor.Singleton<ILlamaCppClient>(llamaClient));
    }
}

public sealed class MockLlamaCppClient : ILlamaCppClient
{
    public LlamaHealthState HealthState { get; set; } = LlamaHealthState.Ready;
    public string? ServerVersion { get; set; } = "b5120 (2026-12-28)";
    public bool IsOutdatedServer { get; set; }
    public List<LlamaModelInfo> Models { get; set; } = FixtureCatalog.CreateDefaultServerModels().ToList();
    public string NextTranscriptionText { get; set; } = "刚才会议室网络断了一下，录音已成功重新识别并整理完毕。";
    public string NextPolishText { get; set; } = "刚才会议室网络短暂中断，这段录音已经重新识别并润色完成。";

    public Task<LlamaHealthResult> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken = default) =>
        Task.FromResult(new LlamaHealthResult(
            State: HealthState,
            ServerVersion: ServerVersion,
            ServerBuildDate: IsOutdatedServer ? new DateOnly(2025, 11, 1) : new DateOnly(2026, 12, 28),
            IsOutdatedServer: IsOutdatedServer));

    public Task<IReadOnlyList<LlamaModelInfo>> ListModelsAsync(string baseUrl, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LlamaModelInfo>>(Models.ToArray());

    public Task StartModelDownloadAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task LoadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default)
    {
        for (int i = 0; i < Models.Count; i++)
        {
            if (string.Equals(Models[i].Id, fullModelId, StringComparison.OrdinalIgnoreCase))
            {
                Models[i] = Models[i] with { Status = LlamaModelStatus.Loaded };
            }
        }

        return Task.CompletedTask;
    }

    public Task UnloadModelAsync(string baseUrl, string fullModelId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async IAsyncEnumerable<LlamaSseEvent> StreamModelEventsAsync(
        string baseUrl,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Keep the SSE stream open passively until cancelled (e.g. PauseAsync) so ModelDownloadManager
        // remains cleanly in ModelCollectionState.Run during interactive Pause/Resume assertions.
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            yield break;
        }

        yield break;
    }

    public Task<LlamaTranscriptionResult> TranscribeAsync(
        string baseUrl,
        string modelId,
        ReadOnlyMemory<float> samples16kMono,
        string? prompt = null,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new LlamaTranscriptionResult(NextTranscriptionText, ElapsedMs: 280));

    public Task<LlamaChatCompletionResult> CompleteChatAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature = 0.0,
        bool enableThinking = false,
        CancellationToken cancellationToken = default)
    {
        if (userPrompt.Contains("<recent_samples>", StringComparison.Ordinal))
        {
            string distilledJson = JsonSerializer.Serialize(new
            {
                formality = 0.64,
                conciseness = 0.78,
                summary = "Direct, structured Mandarin with concise phrasing and verbatim English technical terms.",
                summary_ui = "整体偏简洁直接，习惯先说结论再补充要点；中文句子中保留英文产品与技术术语原拼写。",
                traits = new[] { "Concise & direct", "Polite & professional", "Natural ZH/EN technical mix" },
            });
            return Task.FromResult(new LlamaChatCompletionResult(distilledJson, ElapsedMs: 190));
        }

        return Task.FromResult(new LlamaChatCompletionResult(NextPolishText, ElapsedMs: 215));
    }
}

public sealed class MockAudioRecorder : IAudioRecorder
{
    public bool IsRecording { get; private set; }
    public bool IsMonitoringLevel { get; private set; }

    public event Action<float>? LevelUpdated;
    public event Action<ReadOnlyMemory<float>>? AudioChunkCaptured;

    public Task StartRecordingAsync(AudioCaptureConfig config, CancellationToken cancellationToken = default)
    {
        IsRecording = true;
        LevelUpdated?.Invoke(0.62f);
        return Task.CompletedTask;
    }

    public Task<float[]> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        IsRecording = false;
        float[] samples = new float[16_000];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 16_000.0f);
        }

        AudioChunkCaptured?.Invoke(samples);
        return Task.FromResult(samples);
    }

    public void CancelRecording()
    {
        IsRecording = false;
    }

    public Task StartLevelMonitorAsync(string deviceUid = "", CancellationToken cancellationToken = default)
    {
        IsMonitoringLevel = true;
        LevelUpdated?.Invoke(0.58f);
        return Task.CompletedTask;
    }

    public void StopLevelMonitor()
    {
        IsMonitoringLevel = false;
        LevelUpdated?.Invoke(0f);
    }

    public void EmitSyntheticLevel(float level) => LevelUpdated?.Invoke(level);

    public void Dispose()
    {
        IsRecording = false;
        IsMonitoringLevel = false;
    }
}

public sealed class MockAudioDeviceManager : IAudioDeviceManager
{
    private readonly List<AudioInputDevice> _devices =
    [
        new("mock-mic-realtek", "麦克风阵列 (Realtek Audio)", IsDefault: true),
        new("mock-mic-shure", "Shure MV7 USB 麦克风", IsDefault: false),
    ];

    public event Action? DevicesChanged;

    public IReadOnlyList<AudioInputDevice> GetInputDevices() => _devices;
    public AudioInputDevice? GetDefaultInputDevice() => _devices[0];
    public bool IsDefaultOutputSpeaker() => true;
    public bool IsSystemAudioPlaying() => false;
    public void StartObserving() { }
    public void StopObserving() { }
    public void RaiseDevicesChanged() => DevicesChanged?.Invoke();
    public void Dispose() { }
}

public sealed class MockAudioArchiveStore : IAudioArchiveStore
{
    private readonly Dictionary<string, (double DurationSec, long Bytes)> _virtualFiles = new(StringComparer.OrdinalIgnoreCase);

    public string ArchiveDirectory { get; }

    public MockAudioArchiveStore(string archiveDirectory)
    {
        ArchiveDirectory = archiveDirectory;
        Directory.CreateDirectory(archiveDirectory);
    }

    public void SeedVirtualFile(string filename, double durationSeconds, long sizeBytes)
    {
        _virtualFiles[filename] = (durationSeconds, sizeBytes);
        string path = Path.Combine(ArchiveDirectory, filename);
        if (!File.Exists(path))
        {
            File.WriteAllBytes(path, [0x00, 0x00, 0x00, 0x18]);
        }
    }

    public string? ResolveFilePath(string filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return null;
        }

        string path = Path.Combine(ArchiveDirectory, filename);
        return File.Exists(path) ? path : null;
    }

    public Task<AudioArchiveSaveResult> SaveAndEnforceBudgetAsync(
        ReadOnlyMemory<float> samples,
        int sampleRate = 16_000,
        long maxDiskBytes = 500L * 1024L * 1024L,
        CancellationToken cancellationToken = default)
    {
        string name = $"rec_{Guid.NewGuid():N}.m4a";
        SeedVirtualFile(name, samples.Length / (double)Math.Max(1, sampleRate), Math.Max(4096L, samples.Length * 2L));
        return Task.FromResult(new AudioArchiveSaveResult(name, []));
    }

    public Task<float[]> LoadSamples16kMonoAsync(string filename, CancellationToken cancellationToken = default)
    {
        // Return a clean 1.0 s 16 kHz voiced sine wave so RetranscribeHistoryRecordAsync succeeds deterministically.
        float[] samples = new float[16_000];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.30f * MathF.Sin(2.0f * MathF.PI * 320.0f * i / 16_000.0f);
        }

        return Task.FromResult(samples);
    }

    public Task<IReadOnlyList<float>> ComputeWaveformBarsAsync(
        string filename,
        int barCount = 56,
        CancellationToken cancellationToken = default)
    {
        int count = Math.Max(1, barCount);
        float[] bars = new float[count];
        int seed = StringComparer.OrdinalIgnoreCase.GetHashCode(filename ?? string.Empty);
        for (int i = 0; i < count; i++)
        {
            double env = Math.Sin((double)i / Math.Max(1, count - 1) * Math.PI);
            double wave = 0.35 + 0.65 * Math.Abs(Math.Sin(i * 0.47 + (seed & 0xFF) * 0.05));
            bars[i] = (float)Math.Clamp(0.14 + 0.82 * env * wave, 0.08, 1.0);
        }

        return Task.FromResult<IReadOnlyList<float>>(bars);
    }

    public void Delete(string filename)
    {
        _virtualFiles.Remove(filename);
        string path = Path.Combine(ArchiveDirectory, filename);
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    public void Delete(IEnumerable<string> filenames)
    {
        foreach (string name in filenames)
        {
            Delete(name);
        }
    }

    public void DeleteAll()
    {
        foreach (string name in _virtualFiles.Keys.ToArray())
        {
            Delete(name);
        }

        _virtualFiles.Clear();
    }

    public long GetTotalDiskBytes()
    {
        long virtualSum = _virtualFiles.Values.Sum(static v => v.Bytes);
        return virtualSum > 0 ? 24L * 1024L * 1024L + virtualSum : 0L;
    }

    public IReadOnlyList<string> EnforceDiskBudget(long maxBytes, IReadOnlySet<string>? protectedFilenames = null) => [];
}

public sealed class MockAudioPlaybackController : IAudioPlaybackController
{
    public long? PlayingRecordId { get; private set; }
    public double Progress { get; private set; }

    public event Action? StateChanged;

    public Task TogglePlayAsync(long recordId, string filePath, CancellationToken cancellationToken = default)
    {
        if (PlayingRecordId == recordId)
        {
            Stop();
        }
        else
        {
            PlayingRecordId = recordId;
            Progress = 0.35;
            StateChanged?.Invoke();
        }

        return Task.CompletedTask;
    }

    public void Stop()
    {
        if (PlayingRecordId.HasValue || Progress > 0.0)
        {
            PlayingRecordId = null;
            Progress = 0.0;
            StateChanged?.Invoke();
        }
    }

    public void Dispose() => Stop();
}

public sealed class MockSoundFeedback : ISoundFeedback
{
    public int PlayCount { get; private set; }
    public SoundFeedbackEvent? LastEvent { get; private set; }

    public void Play(SoundFeedbackEvent soundEvent, bool enabled)
    {
        // Strictly silent during --ui-walkthrough; never plays audio chimes.
        if (enabled)
        {
            PlayCount++;
            LastEvent = soundEvent;
        }
    }

    public void Dispose() { }
}

public sealed class MockContextCapture : IContextCapture
{
    private readonly List<RunningAppInfo> _runningApps =
    [
        new("Weixin.exe", "微信"),
        new("Feishu.exe", "飞书"),
        new("OUTLOOK.EXE", "Outlook"),
        new("Code.exe", "VS Code"),
        new("Notion.exe", "Notion"),
        new("WINWORD.EXE", "Word"),
        new("Slack.exe", "Slack"),
        new("Obsidian.exe", "Obsidian"),
        new("Cursor.exe", "Cursor"),
    ];

    public Task<CapturedContext> CaptureActiveContextAsync(
        DictationMode? requestedMode = null,
        TranslationLanguage? targetLanguage = null,
        IReadOnlyList<AppStyleRule>? styleOverrides = null,
        bool captureSelection = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CapturedContext
        {
            BundleId = "OUTLOOK.EXE",
            AppName = "Outlook",
            Scene = WritingScene.Email,
            RequestedMode = requestedMode,
            TranslationTargetLanguage = targetLanguage,
        });

    public bool IsTargetForeground(int targetProcessId, nint targetWindowHandle = 0) => false;

    public IReadOnlyList<RunningAppInfo> GetRunningApps() => _runningApps;
}

/// <summary>
/// Strictly in-memory clipboard &amp; paste mock so <c>--ui-walkthrough</c> NEVER reads or modifies
/// the user's real Windows clipboard or calls <c>SendInput</c>.
/// </summary>
public sealed class MockTextInjector : ITextInjector
{
    public string? LastCopiedText { get; private set; }
    public string? LastInjectedText { get; private set; }
    public int CopyCallCount { get; private set; }
    public int PasteCallCount { get; private set; }

    public Task<bool> InjectViaPasteAsync(string text, CancellationToken cancellationToken = default)
    {
        LastInjectedText = text;
        PasteCallCount++;
        return Task.FromResult(true);
    }

    public void CopyToClipboard(string text)
    {
        LastCopiedText = text;
        CopyCallCount++;
    }

    public Task<string?> ReadClipboardTextAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(LastCopiedText);
}

public sealed class MockTsfBridge : ITsfBridge
{
    public ImeRegistrationState RegistrationState { get; set; } = ImeRegistrationState.Enabled;

    public event Action<string>? UserInterrupted
    {
        add { }
        remove { }
    }

    public event Action<bool, string>? ClientReadyChanged
    {
        add { }
        remove { }
    }

    public ImeRegistrationState GetRegistrationState() => RegistrationState;

    public Task<bool> InstallAndRegisterAsync(CancellationToken cancellationToken = default)
    {
        RegistrationState = ImeRegistrationState.Installed;
        return Task.FromResult(true);
    }

    public Task<bool> UninstallAsync(CancellationToken cancellationToken = default)
    {
        RegistrationState = ImeRegistrationState.None;
        return Task.FromResult(true);
    }

    public Task<bool> StartServerAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task StopServerAsync() => Task.CompletedTask;
    public Task<bool> PingAsync(string sessionId, int hostPid, int timeoutMs, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> UpdateMarkedAsync(string sessionId, long seq, string text, string targetApp, int hostPid, bool polishStyle = false, TextSpanRange? preexistingMarkedRange = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> CommitAsync(string sessionId, string text, string targetApp, TextSpanRange? preexistingMarkedRange = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> CommitCurrentAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> CancelAsync(string sessionId, string targetApp, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> TrackCommitAsync(string sessionId, string trackId, string rawText, string targetApp, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public Task<bool> ReplaceTrackedAsync(string sessionId, string trackId, string polishedText, string targetApp, CancellationToken cancellationToken = default) => Task.FromResult(true);
    public void Dispose() { }
}

public sealed class MockHotkeyMonitor : IHotkeyMonitor
{
    public bool IsRunning { get; private set; }
    public bool IsSuspended { get; set; }
    public bool ShouldInterceptEscape { get; set; }
    public bool ShouldInterceptEnter { get; set; }
    public bool ShouldInterceptStandaloneShift { get; set; }

    public event Action<HotkeyEvent>? HotkeyTriggered;
    public event Action? EscapePressed;
    public event Action? EnterPressed;
    public event Action? StandaloneShiftPressed;
    public event Action<ushort, bool>? RightFnReceived;
    public event Action<RawKeyInputEvent>? RawKeyCaptured;
    public event Action<ulong, int, nint>? MarkedDraftKeyBuffered;

    public bool IsMarkedDraftKeyGateArmed { get; private set; }

    public void UpdateConfiguration(
        HotkeyActivationMode activationMode,
        IReadOnlyList<ShortcutBinding> dictationShortcuts,
        IReadOnlyList<ShortcutBinding> translationShortcuts)
    {
    }

    public void SetMarkedDraftKeyGateArmed(bool enabled, int targetProcessId = 0, nint targetWindowHandle = 0) =>
        IsMarkedDraftKeyGateArmed = enabled;

    public void FlushBufferedKeyEvents(bool replay, ulong? expectedGeneration = null, bool verifyTargetFocus = false) { }

    public void SimulateMarkedDraftKeyBuffered(ulong generation, int targetProcessId, nint targetWindowHandle) =>
        MarkedDraftKeyBuffered?.Invoke(generation, targetProcessId, targetWindowHandle);

    public void ForceIdle() { }
    public void ForceLocked(HotkeyMode mode) { }
    public void Start() => IsRunning = true;
    public void Stop() => IsRunning = false;

    public void SimulateRightFnReceived(ushort scanCode = 0x63, bool isExtended = false) =>
        RightFnReceived?.Invoke(scanCode, isExtended);

    public void SimulateRawKey(RawKeyInputEvent raw) =>
        RawKeyCaptured?.Invoke(raw);

    public void SimulateHotkeyEvent(HotkeyEvent ev) => HotkeyTriggered?.Invoke(ev);
    public void SimulateEscape() => EscapePressed?.Invoke();
    public void SimulateEnter() => EnterPressed?.Invoke();
    public void SimulateStandaloneShift() => StandaloneShiftPressed?.Invoke();

    public void Dispose() => Stop();
}

public sealed class MockMouseClickMonitor : IMouseClickMonitor
{
    public event Action? MouseClicked
    {
        add { }
        remove { }
    }

    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}

public sealed class MockPostDictationEditObserver : IPostDictationEditObserver
{
    public void ScheduleObservation(
        int targetProcessId,
        string bundleId,
        string insertedText,
        Action<IReadOnlyList<LearnedCorrection>> onLearned,
        IReadOnlyList<double>? checkpointsSeconds = null)
    {
    }

    public void Cancel() { }
    public void Dispose() { }
}

public sealed class MockSystemServices : ISystemServices
{
    public bool MicPermissionGranted { get; set; } = true;
    public bool ProcessElevated { get; set; }
    public bool AltGrLayout { get; set; }
    public bool LaunchAtLoginEnabled { get; set; } = true;

    public int OpenMicPrivacyCount { get; private set; }
    public int OpenLanguageSettingsCount { get; private set; }
    public int RestartAsAdminCount { get; private set; }
    public string? LastOpenedUrl { get; private set; }
    public (string Title, string Body)? LastNotification { get; private set; }

    public event Action? SystemSuspendingOrLocking
    {
        add { }
        remove { }
    }

    public event Action? SystemResumedOrUnlocked
    {
        add { }
        remove { }
    }

    public bool HasMicrophonePermission() => MicPermissionGranted;
    public bool IsProcessElevated() => ProcessElevated;
    public bool IsAltGrKeyboardLayout() => AltGrLayout;
    public bool GetLaunchAtLoginEnabled() => LaunchAtLoginEnabled;

    public bool SetLaunchAtLoginEnabled(bool enabled)
    {
        LaunchAtLoginEnabled = enabled;
        return true;
    }

    public void RestartAsAdministrator() => RestartAsAdminCount++;
    public void OpenMicrophonePrivacySettings() => OpenMicPrivacyCount++;
    public void OpenLanguageSettings() => OpenLanguageSettingsCount++;
    public void OpenUrl(string url) => LastOpenedUrl = url;
    public void ShowModelReadyNotification(string title, string body) => LastNotification = (title, body);
}

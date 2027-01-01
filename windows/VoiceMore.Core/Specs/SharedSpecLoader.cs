using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VoiceMore.Core.Specs;

/// <summary>
/// Loads and caches the canonical cross-platform JSON specifications and SQLite DDL
/// embedded from <c>shared/specs/*.json</c> and <c>shared/sql/schema.sql</c>.
/// </summary>
public sealed class SharedSpecLoader
{
    public const string SchemaSqlResourceName = "VoiceMore.Core.Shared.schema.sql";
    public const string CatalogsResourceName = "VoiceMore.Core.Shared.catalogs.json";
    public const string PromptsResourceName = "VoiceMore.Core.Shared.prompts.json";
    public const string VadAsrPolicyResourceName = "VoiceMore.Core.Shared.vad_asr_policy.json";
    public const string SoundFeedbackResourceName = "VoiceMore.Core.Shared.sound_feedback.json";
    public const string ImeProtocolResourceName = "VoiceMore.Core.Shared.ime_protocol.json";

    private static readonly JsonSerializerOptions SpecJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly Lazy<SharedSpecLoader> Singleton = new(
        () => new SharedSpecLoader(),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly Lazy<string> _schemaSql;
    private readonly Lazy<CatalogsSpec> _catalogs;
    private readonly Lazy<PromptsSpec> _prompts;
    private readonly Lazy<VadAsrPolicySpec> _vadAsrPolicy;
    private readonly Lazy<SoundFeedbackSpec> _soundFeedback;
    private readonly Lazy<ImeProtocolSpec> _imeProtocol;

    private SharedSpecLoader()
    {
        _schemaSql = new Lazy<string>(() => ReadEmbeddedText(SchemaSqlResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
        _catalogs = new Lazy<CatalogsSpec>(() => DeserializeSpec<CatalogsSpec>(CatalogsResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
        _prompts = new Lazy<PromptsSpec>(() => DeserializeSpec<PromptsSpec>(PromptsResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
        _vadAsrPolicy = new Lazy<VadAsrPolicySpec>(() => DeserializeSpec<VadAsrPolicySpec>(VadAsrPolicyResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
        _soundFeedback = new Lazy<SoundFeedbackSpec>(() => DeserializeSpec<SoundFeedbackSpec>(SoundFeedbackResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
        _imeProtocol = new Lazy<ImeProtocolSpec>(() => DeserializeSpec<ImeProtocolSpec>(ImeProtocolResourceName), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the process-wide cached spec loader singleton.</summary>
    public static SharedSpecLoader Instance => Singleton.Value;

    public string SchemaSqlValue => _schemaSql.Value;
    public CatalogsSpec CatalogsValue => _catalogs.Value;
    public PromptsSpec PromptsValue => _prompts.Value;
    public VadAsrPolicySpec VadAsrPolicyValue => _vadAsrPolicy.Value;
    public SoundFeedbackSpec SoundFeedbackValue => _soundFeedback.Value;
    public ImeProtocolSpec ImeProtocolValue => _imeProtocol.Value;

    /// <summary>Static shortcut for the embedded SQLite schema DDL.</summary>
    public static string SchemaSql => Instance.SchemaSqlValue;

    /// <summary>Static shortcut for <c>catalogs.json</c>.</summary>
    public static CatalogsSpec Catalogs => Instance.CatalogsValue;

    /// <summary>Static shortcut for <c>prompts.json</c>.</summary>
    public static PromptsSpec Prompts => Instance.PromptsValue;

    /// <summary>Static shortcut for <c>vad_asr_policy.json</c>.</summary>
    public static VadAsrPolicySpec VadAsrPolicy => Instance.VadAsrPolicyValue;

    /// <summary>Static shortcut for <c>sound_feedback.json</c>.</summary>
    public static SoundFeedbackSpec SoundFeedback => Instance.SoundFeedbackValue;

    /// <summary>Static shortcut for <c>ime_protocol.json</c>.</summary>
    public static ImeProtocolSpec ImeProtocol => Instance.ImeProtocolValue;

    private static string ReadEmbeddedText(string resourceName)
    {
        Assembly assembly = typeof(SharedSpecLoader).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(resourceName);
        if (stream is null)
        {
            throw new InvalidOperationException($"Missing embedded shared resource '{resourceName}'.");
        }

        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static T DeserializeSpec<T>(string resourceName)
        where T : class
    {
        string json = ReadEmbeddedText(resourceName);
        return JsonSerializer.Deserialize<T>(json, SpecJsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize embedded spec '{resourceName}' into '{typeof(T).Name}'.");
    }
}

#region catalogs.json

public sealed record CatalogsSpec
{
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("writingScenes")]
    public required IReadOnlyList<WritingSceneSpec> WritingScenes { get; init; }

    [JsonPropertyName("translationLanguages")]
    public required TranslationLanguagesSpec TranslationLanguages { get; init; }

    [JsonPropertyName("historyRetentionPolicies")]
    public required IReadOnlyList<HistoryRetentionPolicySpec> HistoryRetentionPolicies { get; init; }

    [JsonPropertyName("windowTitleSceneHeuristics")]
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> WindowTitleSceneHeuristics { get; init; }

    [JsonPropertyName("macOSSceneApps")]
    public required MacOSSceneAppsSpec MacOSSceneApps { get; init; }

    [JsonPropertyName("windowsSceneApps")]
    public required WindowsSceneAppsSpec WindowsSceneApps { get; init; }

    [JsonPropertyName("windowsTerminals")]
    public required IReadOnlyList<string> WindowsTerminals { get; init; }

    [JsonPropertyName("windowsLaunchers")]
    public required IReadOnlyList<string> WindowsLaunchers { get; init; }

    [JsonPropertyName("windowsPasswordManagers")]
    public required IReadOnlyList<string> WindowsPasswordManagers { get; init; }

    [JsonPropertyName("windowsDefaultImeExcluded")]
    public required IReadOnlyList<string> WindowsDefaultImeExcluded { get; init; }

    [JsonPropertyName("windowsLlamaPresets")]
    public required WindowsLlamaPresetsSpec WindowsLlamaPresets { get; init; }
}

public sealed record WritingSceneSpec
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("promptName")]
    public required string PromptName { get; init; }

    [JsonPropertyName("defaultStyleInstruction")]
    public required string DefaultStyleInstruction { get; init; }

    [JsonPropertyName("zhDisplayName")]
    public required string ZhDisplayName { get; init; }

    [JsonPropertyName("zhExampleSpoken")]
    public required string ZhExampleSpoken { get; init; }

    [JsonPropertyName("zhExampleWritten")]
    public required string ZhExampleWritten { get; init; }
}

public sealed record TranslationLanguagesSpec
{
    [JsonPropertyName("defaultCodes")]
    public required IReadOnlyList<string> DefaultCodes { get; init; }

    [JsonPropertyName("defaultActiveCode")]
    public required string DefaultActiveCode { get; init; }

    [JsonPropertyName("all")]
    public required IReadOnlyList<TranslationLanguageSpec> All { get; init; }
}

public sealed record TranslationLanguageSpec
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("promptName")]
    public required string PromptName { get; init; }

    [JsonPropertyName("nativeName")]
    public required string NativeName { get; init; }

    [JsonPropertyName("shortBadge")]
    public required string ShortBadge { get; init; }

    [JsonPropertyName("zhDisplayName")]
    public required string ZhDisplayName { get; init; }
}

public sealed record HistoryRetentionPolicySpec
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("days")]
    public int? Days { get; init; }

    [JsonPropertyName("zhDisplayName")]
    public required string ZhDisplayName { get; init; }
}

public sealed record MacOSSceneAppsSpec
{
    [JsonPropertyName("chat")]
    public required IReadOnlyList<string> Chat { get; init; }

    [JsonPropertyName("email")]
    public required IReadOnlyList<string> Email { get; init; }

    [JsonPropertyName("code")]
    public required IReadOnlyList<string> Code { get; init; }

    [JsonPropertyName("codePrefixes")]
    public required IReadOnlyList<string> CodePrefixes { get; init; }

    [JsonPropertyName("document")]
    public required IReadOnlyList<string> Document { get; init; }
}

public sealed record WindowsSceneAppsSpec
{
    [JsonPropertyName("chat")]
    public required IReadOnlyList<string> Chat { get; init; }

    [JsonPropertyName("email")]
    public required IReadOnlyList<string> Email { get; init; }

    [JsonPropertyName("code")]
    public required IReadOnlyList<string> Code { get; init; }

    [JsonPropertyName("document")]
    public required IReadOnlyList<string> Document { get; init; }
}

public sealed record WindowsLlamaPresetsSpec
{
    [JsonPropertyName("defaultBaseURL")]
    public required string DefaultBaseURL { get; init; }

    [JsonPropertyName("defaultASRModelID")]
    public required string DefaultASRModelID { get; init; }

    [JsonPropertyName("defaultLLMModelID")]
    public required string DefaultLLMModelID { get; init; }

    [JsonPropertyName("minRequiredServerDate")]
    public required string MinRequiredServerDate { get; init; }

    [JsonPropertyName("customModelIdRegex")]
    public required string CustomModelIdRegex { get; init; }

    [JsonPropertyName("packs")]
    public required IReadOnlyDictionary<string, LlamaModelPackSpec> Packs { get; init; }

    [JsonPropertyName("asrModels")]
    public required IReadOnlyList<LlamaModelPresetSpec> AsrModels { get; init; }

    [JsonPropertyName("llmModels")]
    public required IReadOnlyList<LlamaModelPresetSpec> LlmModels { get; init; }
}

public sealed record LlamaModelPackSpec
{
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("zhLabel")]
    public required string ZhLabel { get; init; }

    [JsonPropertyName("zhNote")]
    public required string ZhNote { get; init; }

    [JsonPropertyName("asrShortName")]
    public required string AsrShortName { get; init; }

    [JsonPropertyName("llmShortName")]
    public required string LlmShortName { get; init; }

    [JsonPropertyName("totalSizeGB")]
    public required double TotalSizeGB { get; init; }
}

public sealed record LlamaModelPresetSpec
{
    [JsonPropertyName("shortName")]
    public required string ShortName { get; init; }

    [JsonPropertyName("fullModelId")]
    public required string FullModelId { get; init; }

    [JsonPropertyName("sizeGB")]
    public required double SizeGB { get; init; }

    [JsonPropertyName("pack")]
    public string? Pack { get; init; }
}

#endregion

#region prompts.json

public sealed record PromptsSpec
{
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("maxASRHotwords")]
    public required int MaxASRHotwords { get; init; }

    [JsonPropertyName("maxDictionaryEntries")]
    public required int MaxDictionaryEntries { get; init; }

    [JsonPropertyName("sanitizeLimits")]
    public required PromptSanitizeLimitsSpec SanitizeLimits { get; init; }

    [JsonPropertyName("dictationSystemPrompt")]
    public required string DictationSystemPrompt { get; init; }

    [JsonPropertyName("translationSystemPromptTemplate")]
    public required string TranslationSystemPromptTemplate { get; init; }

    [JsonPropertyName("selectionEditSystemPrompt")]
    public required string SelectionEditSystemPrompt { get; init; }

    [JsonPropertyName("staticTrailingSeparator")]
    public required StaticTrailingSeparatorSpec StaticTrailingSeparator { get; init; }

    [JsonPropertyName("dictionaryBlockHeader")]
    public required string DictionaryBlockHeader { get; init; }

    [JsonPropertyName("personalStylePrefix")]
    public required string PersonalStylePrefix { get; init; }

    [JsonPropertyName("personalStyleGuardSuffix")]
    public required string PersonalStyleGuardSuffix { get; init; }

    [JsonPropertyName("globalPreferencePrefix")]
    public required string GlobalPreferencePrefix { get; init; }

    [JsonPropertyName("appContextLabels")]
    public required AppContextLabelsSpec AppContextLabels { get; init; }

    [JsonPropertyName("sanitizeStripTags")]
    public required IReadOnlyList<string> SanitizeStripTags { get; init; }

    [JsonPropertyName("styleDistillationSystemPromptTemplate")]
    public required string StyleDistillationSystemPromptTemplate { get; init; }

    [JsonPropertyName("styleMaxSamples")]
    public required int StyleMaxSamples { get; init; }

    [JsonPropertyName("styleMaxSampleChars")]
    public required int StyleMaxSampleChars { get; init; }

    [JsonPropertyName("autoDistillMinRecords")]
    public required int AutoDistillMinRecords { get; init; }

    [JsonPropertyName("autoDistillInterval")]
    public required int AutoDistillInterval { get; init; }

    [JsonPropertyName("styleSummaryMaxChars")]
    public required int StyleSummaryMaxChars { get; init; }

    [JsonPropertyName("styleMaxTraits")]
    public required int StyleMaxTraits { get; init; }

    [JsonPropertyName("recommendedMaxTokens")]
    public required RecommendedMaxTokensSpec RecommendedMaxTokens { get; init; }

    [JsonPropertyName("llmRequestDefaults")]
    public required LlmRequestDefaultsSpec LlmRequestDefaults { get; init; }
}

public sealed record PromptSanitizeLimitsSpec
{
    [JsonPropertyName("asrWritten")]
    public required int AsrWritten { get; init; }

    [JsonPropertyName("dictSpoken")]
    public required int DictSpoken { get; init; }

    [JsonPropertyName("dictWritten")]
    public required int DictWritten { get; init; }

    [JsonPropertyName("dictNotes")]
    public required int DictNotes { get; init; }

    [JsonPropertyName("windowTitle")]
    public required int WindowTitle { get; init; }
}

public sealed record StaticTrailingSeparatorSpec
{
    [JsonPropertyName("dictation")]
    public required string Dictation { get; init; }

    [JsonPropertyName("translation")]
    public required string Translation { get; init; }

    [JsonPropertyName("selectionEdit")]
    public required string SelectionEdit { get; init; }
}

public sealed record AppContextLabelsSpec
{
    [JsonPropertyName("activeAppTemplate")]
    public required string ActiveAppTemplate { get; init; }

    [JsonPropertyName("styleGuidelinePrefix")]
    public required string StyleGuidelinePrefix { get; init; }

    [JsonPropertyName("appSpecificPreferencePrefix")]
    public required string AppSpecificPreferencePrefix { get; init; }

    [JsonPropertyName("windowTitlePrefix")]
    public required string WindowTitlePrefix { get; init; }

    [JsonPropertyName("roundInstructionTemplate")]
    public required string RoundInstructionTemplate { get; init; }
}

public sealed record RecommendedMaxTokensSpec
{
    [JsonPropertyName("contextCloseTag")]
    public required string ContextCloseTag { get; init; }

    [JsonPropertyName("selectionTags")]
    public required IReadOnlyList<string> SelectionTags { get; init; }

    [JsonPropertyName("selectionEdit")]
    public required SelectionEditTokenBudgetSpec SelectionEdit { get; init; }

    [JsonPropertyName("dictationOrTranslation")]
    public required DictationTokenBudgetSpec DictationOrTranslation { get; init; }
}

public sealed record SelectionEditTokenBudgetSpec
{
    [JsonPropertyName("min")]
    public required int Min { get; init; }

    [JsonPropertyName("max")]
    public required int Max { get; init; }

    [JsonPropertyName("payloadCharMultiplier")]
    public required int PayloadCharMultiplier { get; init; }

    [JsonPropertyName("baseOffset")]
    public required int BaseOffset { get; init; }
}

public sealed record DictationTokenBudgetSpec
{
    [JsonPropertyName("min")]
    public required int Min { get; init; }

    [JsonPropertyName("max")]
    public required int Max { get; init; }

    [JsonPropertyName("tagOverheadChars")]
    public required int TagOverheadChars { get; init; }

    [JsonPropertyName("minContentChars")]
    public required int MinContentChars { get; init; }

    [JsonPropertyName("contentCharMultiplier")]
    public required int ContentCharMultiplier { get; init; }

    [JsonPropertyName("baseOffset")]
    public required int BaseOffset { get; init; }
}

public sealed record LlmRequestDefaultsSpec
{
    [JsonPropertyName("temperature")]
    public required double Temperature { get; init; }

    [JsonPropertyName("enableThinking")]
    public required bool EnableThinking { get; init; }

    [JsonPropertyName("asrTemperature")]
    public required double AsrTemperature { get; init; }

    [JsonPropertyName("asrResponseFormat")]
    public required string AsrResponseFormat { get; init; }

    [JsonPropertyName("maxSelectionChars")]
    public required int MaxSelectionChars { get; init; }
}

#endregion

#region vad_asr_policy.json

public sealed record VadAsrPolicySpec
{
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("streamingVAD")]
    public required StreamingVadSpec StreamingVAD { get; init; }

    [JsonPropertyName("asrPolicy")]
    public required AsrPolicySpec AsrPolicy { get; init; }

    [JsonPropertyName("audioProcessing")]
    public required AudioProcessingSpec AudioProcessing { get; init; }

    [JsonPropertyName("hybridAEC")]
    public required HybridAecSpec HybridAEC { get; init; }
}

public sealed record StreamingVadSpec
{
    [JsonPropertyName("standard")]
    public required VadConfigSpec Standard { get; init; }

    [JsonPropertyName("whisper")]
    public required VadConfigSpec Whisper { get; init; }

    [JsonPropertyName("speakingMaxConsecutiveSilenceFramesExclusive")]
    public required int SpeakingMaxConsecutiveSilenceFramesExclusive { get; init; }

    [JsonPropertyName("unstableInterimTrailingPunctuation")]
    public required IReadOnlyList<string> UnstableInterimTrailingPunctuation { get; init; }

    [JsonPropertyName("cjkScalarRanges")]
    public required IReadOnlyList<IReadOnlyList<int>> CjkScalarRanges { get; init; }
}

public sealed record VadConfigSpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("frameSize")]
    public required int FrameSize { get; init; }

    [JsonPropertyName("speechThreshold")]
    public required float SpeechThreshold { get; init; }

    [JsonPropertyName("preRollFrames")]
    public required int PreRollFrames { get; init; }

    [JsonPropertyName("trailingPadFrames")]
    public required int TrailingPadFrames { get; init; }

    [JsonPropertyName("minSpeechFrames")]
    public required int MinSpeechFrames { get; init; }

    [JsonPropertyName("minCommitSpeechFrames")]
    public required int MinCommitSpeechFrames { get; init; }

    [JsonPropertyName("commitSilenceFrames")]
    public required int CommitSilenceFrames { get; init; }

    [JsonPropertyName("shortSpeechCommitSilenceFrames")]
    public required int ShortSpeechCommitSilenceFrames { get; init; }

    [JsonPropertyName("maxSegmentFrames")]
    public required int MaxSegmentFrames { get; init; }
}

public sealed record AsrPolicySpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("interimFirstPassSamples")]
    public required int InterimFirstPassSamples { get; init; }

    [JsonPropertyName("interimFastNewSamples")]
    public required int InterimFastNewSamples { get; init; }

    [JsonPropertyName("interimMediumNewSamples")]
    public required int InterimMediumNewSamples { get; init; }

    [JsonPropertyName("interimLongNewSamples")]
    public required int InterimLongNewSamples { get; init; }

    [JsonPropertyName("interimFastUpperBoundSamples")]
    public required int InterimFastUpperBoundSamples { get; init; }

    [JsonPropertyName("interimMediumUpperBoundSamples")]
    public required int InterimMediumUpperBoundSamples { get; init; }

    [JsonPropertyName("finalTailSilencePadSamples")]
    public required int FinalTailSilencePadSamples { get; init; }

    [JsonPropertyName("maxFullRecordingFinalPassSamples")]
    public required int MaxFullRecordingFinalPassSamples { get; init; }

    [JsonPropertyName("maxFullRecordingExtraSilenceSamples")]
    public required int MaxFullRecordingExtraSilenceSamples { get; init; }

    [JsonPropertyName("tailReuseMinTrailingSilenceFrames")]
    public required int TailReuseMinTrailingSilenceFrames { get; init; }

    [JsonPropertyName("tailReuseMinInterimSilenceFrames")]
    public required int TailReuseMinInterimSilenceFrames { get; init; }

    [JsonPropertyName("reconcileOuterTrimThresholdStandard")]
    public required float ReconcileOuterTrimThresholdStandard { get; init; }

    [JsonPropertyName("reconcileOuterTrimThresholdWhisper")]
    public required float ReconcileOuterTrimThresholdWhisper { get; init; }

    [JsonPropertyName("reconcileOuterTrimPadMs")]
    public required int ReconcileOuterTrimPadMs { get; init; }

    [JsonPropertyName("contextualPromptPriorTailChars")]
    public required int ContextualPromptPriorTailChars { get; init; }

    [JsonPropertyName("minValidAudioDurationSeconds")]
    public required double MinValidAudioDurationSeconds { get; init; }
}

public sealed record AudioProcessingSpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("trimSilence")]
    public required TrimSilenceSpec TrimSilence { get; init; }

    [JsonPropertyName("whisperGain")]
    public required WhisperGainSpec WhisperGain { get; init; }

    [JsonPropertyName("normalizeForASR")]
    public required NormalizeForAsrSpec NormalizeForASR { get; init; }

    [JsonPropertyName("computeNormalizedLevel")]
    public required ComputeNormalizedLevelSpec ComputeNormalizedLevel { get; init; }

    [JsonPropertyName("tailDrain")]
    public required TailDrainSpec TailDrain { get; init; }
}

public sealed record TrimSilenceSpec
{
    [JsonPropertyName("defaultThreshold")]
    public required float DefaultThreshold { get; init; }

    [JsonPropertyName("whisperThreshold")]
    public required float WhisperThreshold { get; init; }

    [JsonPropertyName("defaultWindowMs")]
    public required int DefaultWindowMs { get; init; }

    [JsonPropertyName("defaultPadMs")]
    public required int DefaultPadMs { get; init; }
}

public sealed record WhisperGainSpec
{
    [JsonPropertyName("defaultGain")]
    public required float DefaultGain { get; init; }

    [JsonPropertyName("curve")]
    public required string Curve { get; init; }
}

public sealed record NormalizeForAsrSpec
{
    [JsonPropertyName("minPeak")]
    public required float MinPeak { get; init; }

    [JsonPropertyName("targetPeak")]
    public required float TargetPeak { get; init; }

    [JsonPropertyName("maxGain")]
    public required float MaxGain { get; init; }

    [JsonPropertyName("minAppliedGainExclusive")]
    public required float MinAppliedGainExclusive { get; init; }
}

public sealed record ComputeNormalizedLevelSpec
{
    [JsonPropertyName("rmsFloor")]
    public required float RmsFloor { get; init; }

    [JsonPropertyName("minDb")]
    public required float MinDb { get; init; }

    [JsonPropertyName("maxDb")]
    public required float MaxDb { get; init; }

    [JsonPropertyName("dbSpan")]
    public required float DbSpan { get; init; }
}

public sealed record TailDrainSpec
{
    [JsonPropertyName("minPostReleaseSeconds")]
    public required double MinPostReleaseSeconds { get; init; }

    [JsonPropertyName("maxWaitSeconds")]
    public required double MaxWaitSeconds { get; init; }

    [JsonPropertyName("pollIntervalMs")]
    public required int PollIntervalMs { get; init; }
}

public sealed record HybridAecSpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("aec3FrameSize")]
    public required int Aec3FrameSize { get; init; }

    [JsonPropertyName("dtlnBlockLen")]
    public required int DtlnBlockLen { get; init; }

    [JsonPropertyName("dtlnHopSize")]
    public required int DtlnHopSize { get; init; }

    [JsonPropertyName("dtlnLookaheadSamples")]
    public required int DtlnLookaheadSamples { get; init; }

    [JsonPropertyName("dtlnFlushExtraHops")]
    public required int DtlnFlushExtraHops { get; init; }

    [JsonPropertyName("silenceRMSThreshold")]
    public required float SilenceRMSThreshold { get; init; }

    [JsonPropertyName("silenceThresholdDbfs")]
    public required float SilenceThresholdDbfs { get; init; }

    [JsonPropertyName("activeHangoverFrames")]
    public required int ActiveHangoverFrames { get; init; }

    [JsonPropertyName("baselineRenderDelayMs")]
    public required int BaselineRenderDelayMs { get; init; }

    [JsonPropertyName("stage2ExtraDelayThresholdMs")]
    public required int Stage2ExtraDelayThresholdMs { get; init; }

    [JsonPropertyName("maxExtraDelaySamples")]
    public required int MaxExtraDelaySamples { get; init; }

    [JsonPropertyName("missingRefPassthroughMicSamples")]
    public required int MissingRefPassthroughMicSamples { get; init; }

    [JsonPropertyName("waitRefMaxMicSamples")]
    public required int WaitRefMaxMicSamples { get; init; }

    [JsonPropertyName("sileroVAD")]
    public required SileroVadModelSpec SileroVAD { get; init; }

    [JsonPropertyName("dtln128")]
    public required Dtln128ModelSpec Dtln128 { get; init; }
}

public sealed record SileroVadModelSpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("frameSize")]
    public required int FrameSize { get; init; }

    [JsonPropertyName("contextSize")]
    public required int ContextSize { get; init; }

    [JsonPropertyName("reflectPad")]
    public required int ReflectPad { get; init; }

    [JsonPropertyName("hiddenSize")]
    public required int HiddenSize { get; init; }

    [JsonPropertyName("stftWindowLength")]
    public required int StftWindowLength { get; init; }

    [JsonPropertyName("stftHopLength")]
    public required int StftHopLength { get; init; }

    [JsonPropertyName("stftBins")]
    public required int StftBins { get; init; }

    [JsonPropertyName("tensorCount")]
    public required int TensorCount { get; init; }
}

public sealed record Dtln128ModelSpec
{
    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("blockLen")]
    public required int BlockLen { get; init; }

    [JsonPropertyName("blockShift")]
    public required int BlockShift { get; init; }

    [JsonPropertyName("fftBins")]
    public required int FftBins { get; init; }

    [JsonPropertyName("hiddenSize")]
    public required int HiddenSize { get; init; }

    [JsonPropertyName("normEps")]
    public required double NormEps { get; init; }

    [JsonPropertyName("tensorCount")]
    public required int TensorCount { get; init; }
}

#endregion

#region sound_feedback.json

public sealed record SoundFeedbackSpec
{
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("sampleRate")]
    public required int SampleRate { get; init; }

    [JsonPropertyName("channels")]
    public required int Channels { get; init; }

    [JsonPropertyName("bitsPerSample")]
    public required int BitsPerSample { get; init; }

    [JsonPropertyName("format")]
    public required string Format { get; init; }

    [JsonPropertyName("wavHeaderBytes")]
    public required int WavHeaderBytes { get; init; }

    [JsonPropertyName("harmonicWeights")]
    public required HarmonicWeightsSpec HarmonicWeights { get; init; }

    [JsonPropertyName("envelope")]
    public required string Envelope { get; init; }

    [JsonPropertyName("int16Scale")]
    public required int Int16Scale { get; init; }

    [JsonPropertyName("events")]
    public required IReadOnlyDictionary<string, IReadOnlyList<ToneSegmentSpec>> Events { get; init; }
}

public sealed record HarmonicWeightsSpec
{
    [JsonPropertyName("fundamental")]
    public required double Fundamental { get; init; }

    [JsonPropertyName("secondHarmonic")]
    public required double SecondHarmonic { get; init; }
}

public sealed record ToneSegmentSpec
{
    [JsonPropertyName("startFrequencyHz")]
    public required double StartFrequencyHz { get; init; }

    [JsonPropertyName("endFrequencyHz")]
    public required double EndFrequencyHz { get; init; }

    [JsonPropertyName("durationSeconds")]
    public required double DurationSeconds { get; init; }

    [JsonPropertyName("amplitude")]
    public required double Amplitude { get; init; }

    [JsonPropertyName("silenceAfterSeconds")]
    public required double SilenceAfterSeconds { get; init; }
}

#endregion

#region ime_protocol.json

public sealed record ImeProtocolSpec
{
    [JsonPropertyName("schemaVersion")]
    public required int SchemaVersion { get; init; }

    [JsonPropertyName("identifiers")]
    public required ImeIdentifiersSpec Identifiers { get; init; }

    [JsonPropertyName("messages")]
    public required IReadOnlyList<ImeMessageSpec> Messages { get; init; }

    [JsonPropertyName("payloadKeys")]
    public required IReadOnlyList<string> PayloadKeys { get; init; }

    [JsonPropertyName("timeoutsMs")]
    public required ImeTimeoutsSpec TimeoutsMs { get; init; }

    [JsonPropertyName("endedSessionTracker")]
    public required EndedSessionTrackerSpec EndedSessionTracker { get; init; }

    [JsonPropertyName("markedSubstringGuard")]
    public required MarkedSubstringGuardSpec MarkedSubstringGuard { get; init; }

    [JsonPropertyName("textInjection")]
    public required TextInjectionSpec TextInjection { get; init; }

    [JsonPropertyName("resolveCommitOutcome")]
    public required ResolveCommitOutcomeSpec ResolveCommitOutcome { get; init; }
}

public sealed record ImeIdentifiersSpec
{
    [JsonPropertyName("macOS")]
    public required MacOSImeIdentifiersSpec MacOS { get; init; }

    [JsonPropertyName("windows")]
    public required WindowsImeIdentifiersSpec Windows { get; init; }
}

public sealed record MacOSImeIdentifiersSpec
{
    [JsonPropertyName("hostBundleID")]
    public required string HostBundleID { get; init; }

    [JsonPropertyName("imeBundleID")]
    public required string ImeBundleID { get; init; }

    [JsonPropertyName("imeInputSourceID")]
    public required string ImeInputSourceID { get; init; }

    [JsonPropertyName("connectionName")]
    public required string ConnectionName { get; init; }

    [JsonPropertyName("imeAppName")]
    public required string ImeAppName { get; init; }
}

public sealed record WindowsImeIdentifiersSpec
{
    [JsonPropertyName("namedPipeFormat")]
    public required string NamedPipeFormat { get; init; }

    [JsonPropertyName("tsfCategory")]
    public required string TsfCategory { get; init; }

    [JsonPropertyName("displayAttributeLineStyle")]
    public required string DisplayAttributeLineStyle { get; init; }
}

public sealed record ImeMessageSpec
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    [JsonPropertyName("notificationName")]
    public required string NotificationName { get; init; }

    [JsonPropertyName("direction")]
    public required string Direction { get; init; }

    [JsonPropertyName("keys")]
    public required IReadOnlyList<string> Keys { get; init; }
}

public sealed record ImeTimeoutsSpec
{
    [JsonPropertyName("activationDelayMs")]
    public required int ActivationDelayMs { get; init; }

    [JsonPropertyName("imeProcessLaunchSettleMs")]
    public required int ImeProcessLaunchSettleMs { get; init; }

    [JsonPropertyName("clientReadyTimeoutMs")]
    public required int ClientReadyTimeoutMs { get; init; }

    [JsonPropertyName("clientReadyPingRetryDelaysMs")]
    public required IReadOnlyList<int> ClientReadyPingRetryDelaysMs { get; init; }

    [JsonPropertyName("updateMarkedAckTimeoutMs")]
    public required int UpdateMarkedAckTimeoutMs { get; init; }

    [JsonPropertyName("commitAckTimeoutMs")]
    public required int CommitAckTimeoutMs { get; init; }

    [JsonPropertyName("commitPreDeselectSettleMs")]
    public required int CommitPreDeselectSettleMs { get; init; }

    [JsonPropertyName("commitPostDeselectSettleMs")]
    public required int CommitPostDeselectSettleMs { get; init; }

    [JsonPropertyName("commitCurrentAckTimeoutMs")]
    public required int CommitCurrentAckTimeoutMs { get; init; }

    [JsonPropertyName("commitCurrentPreDeselectSettleMs")]
    public required int CommitCurrentPreDeselectSettleMs { get; init; }

    [JsonPropertyName("commitCurrentPostDeselectSettleMs")]
    public required int CommitCurrentPostDeselectSettleMs { get; init; }

    [JsonPropertyName("cancelAckTimeoutMs")]
    public required int CancelAckTimeoutMs { get; init; }

    [JsonPropertyName("cancelPostAckSettleMs")]
    public required int CancelPostAckSettleMs { get; init; }

    [JsonPropertyName("keyGateDrainWatchdogMs")]
    public required int KeyGateDrainWatchdogMs { get; init; }
}

public sealed record EndedSessionTrackerSpec
{
    [JsonPropertyName("capacity")]
    public required int Capacity { get; init; }

    [JsonPropertyName("evictionPolicy")]
    public required string EvictionPolicy { get; init; }
}

public sealed record MarkedSubstringGuardSpec
{
    [JsonPropertyName("invalidIndexSentinel32Bit")]
    public required int InvalidIndexSentinel32Bit { get; init; }

    [JsonPropertyName("minPrefixMatchChars")]
    public required int MinPrefixMatchChars { get; init; }

    [JsonPropertyName("minSuffixMatchChars")]
    public required int MinSuffixMatchChars { get; init; }

    [JsonPropertyName("tailProbeUtf16Threshold")]
    public required int TailProbeUtf16Threshold { get; init; }
}

public sealed record TextInjectionSpec
{
    [JsonPropertyName("syntheticEventMarker")]
    public required long SyntheticEventMarker { get; init; }

    [JsonPropertyName("syntheticEventMarkerHex")]
    public required string SyntheticEventMarkerHex { get; init; }

    [JsonPropertyName("syntheticEventMarkerAscii")]
    public required string SyntheticEventMarkerAscii { get; init; }

    [JsonPropertyName("maxClipboardSnapshotBytes")]
    public required int MaxClipboardSnapshotBytes { get; init; }

    [JsonPropertyName("clipboardRestoreDelayMs")]
    public required int ClipboardRestoreDelayMs { get; init; }

    [JsonPropertyName("windowsTransientClipboardFormats")]
    public required WindowsTransientClipboardFormatsSpec WindowsTransientClipboardFormats { get; init; }

    [JsonPropertyName("macOSTransientPasteboardTypes")]
    public required IReadOnlyList<string> MacOSTransientPasteboardTypes { get; init; }

    [JsonPropertyName("macOSSkippedSnapshotTypes")]
    public required IReadOnlyList<string> MacOSSkippedSnapshotTypes { get; init; }

    [JsonPropertyName("macOSPreferredLightweightTypeOrder")]
    public required IReadOnlyList<string> MacOSPreferredLightweightTypeOrder { get; init; }
}

public sealed record WindowsTransientClipboardFormatsSpec
{
    [JsonPropertyName("excludeFromMonitorProcessing")]
    public required string ExcludeFromMonitorProcessing { get; init; }

    [JsonPropertyName("canIncludeInClipboardHistory")]
    public required string CanIncludeInClipboardHistory { get; init; }

    [JsonPropertyName("canUploadClipboardDataToCloud")]
    public required string CanUploadClipboardDataToCloud { get; init; }
}

public sealed record ResolveCommitOutcomeSpec
{
    [JsonPropertyName("precedenceRules")]
    public required IReadOnlyList<CommitOutcomeRuleSpec> PrecedenceRules { get; init; }

    [JsonPropertyName("truthTable")]
    public required IReadOnlyList<CommitOutcomeTruthRowSpec> TruthTable { get; init; }
}

public sealed record CommitOutcomeRuleSpec
{
    [JsonPropertyName("priority")]
    public required int Priority { get; init; }

    [JsonPropertyName("condition")]
    public required string Condition { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }
}

public sealed record CommitOutcomeTruthRowSpec
{
    [JsonPropertyName("committedInPlace")]
    public required bool CommittedInPlace { get; init; }

    [JsonPropertyName("hasUserIntervened")]
    public required bool HasUserIntervened { get; init; }

    [JsonPropertyName("hadInsertedDraft")]
    public required bool HadInsertedDraft { get; init; }

    [JsonPropertyName("isTargetFrontmost")]
    public required bool IsTargetFrontmost { get; init; }

    [JsonPropertyName("outcome")]
    public required string Outcome { get; init; }
}

#endregion

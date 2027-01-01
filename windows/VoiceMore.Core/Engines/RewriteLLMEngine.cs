using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Engines;

/// <summary>
/// Orchestrates local LLM polishing, translation, inline selection editing, and static KV-cache prefix warmup
/// using <see cref="PromptBuilder"/> and <see cref="ILlamaCppClient"/>.
/// </summary>
public sealed class RewriteLLMEngine
{
    private readonly ILlamaCppClient _client;
    private readonly object _stateLock = new();
    private string? _loadedBaseUrl;
    private string? _loadedModelId;

    public RewriteLLMEngine(ILlamaCppClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    public string? CurrentModelId
    {
        get
        {
            lock (_stateLock)
            {
                return _loadedModelId;
            }
        }
    }

    public bool IsLoaded
    {
        get
        {
            lock (_stateLock)
            {
                return _loadedModelId is not null;
            }
        }
    }

    public static int RecommendedMaxTokens(string userPrompt) =>
        PromptBuilder.RecommendedMaxTokens(userPrompt);

    public async Task LoadAsync(string baseUrl, string modelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        string normalizedUrl = LlamaCppClient.NormalizedRootUrl(baseUrl) ?? baseUrl.Trim();
        string resolvedModel = LlamaCppClient.ResolveFullModelId(modelId, isAsr: false);

        lock (_stateLock)
        {
            if (string.Equals(_loadedModelId, resolvedModel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_loadedBaseUrl, normalizedUrl, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await _client.LoadModelAsync(normalizedUrl, resolvedModel, cancellationToken).ConfigureAwait(false);

        lock (_stateLock)
        {
            _loadedBaseUrl = normalizedUrl;
            _loadedModelId = resolvedModel;
        }
    }

    public void Unload()
    {
        lock (_stateLock)
        {
            _loadedBaseUrl = null;
            _loadedModelId = null;
        }
    }

    public async Task<LlmResult> RewriteAsync(
        RewritePrompts prompts,
        string baseUrl,
        string modelId,
        int? maxTokens = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        int tokenBudget = maxTokens ?? PromptBuilder.RecommendedMaxTokens(prompts.User);
        string normalizedUrl = LlamaCppClient.NormalizedRootUrl(baseUrl) ?? baseUrl.Trim();
        string resolvedModel = LlamaCppClient.ResolveFullModelId(modelId, isAsr: false);
        LlmRequestDefaultsSpec defaults = SharedSpecLoader.Instance.PromptsValue.LlmRequestDefaults;

        lock (_stateLock)
        {
            _loadedBaseUrl = normalizedUrl;
            _loadedModelId = resolvedModel;
        }

        if (_client is LlamaCppClient concrete)
        {
            return await concrete.ChatCompleteAsync(
                baseUrl: normalizedUrl,
                modelId: resolvedModel,
                systemPrompt: prompts.System,
                userPrompt: prompts.User,
                maxTokens: tokenBudget,
                temperature: defaults.Temperature,
                enableThinking: defaults.EnableThinking,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        LlamaChatCompletionResult basic = await _client.CompleteChatAsync(
            baseUrl: normalizedUrl,
            modelId: resolvedModel,
            systemPrompt: prompts.System,
            userPrompt: prompts.User,
            maxTokens: tokenBudget,
            temperature: defaults.Temperature,
            enableThinking: defaults.EnableThinking,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string sanitized = PromptBuilder.SanitizeModelOutput(basic.Text);
        return new LlmResult(
            Text: sanitized,
            ElapsedMs: basic.ElapsedMs,
            GenerateMs: basic.ElapsedMs);
    }

    public Task<LlmResult> RewriteAsync(
        DictationMode mode,
        string rawTranscript,
        CapturedContext context,
        IReadOnlyList<DictionaryEntry>? dictionary,
        string baseUrl,
        string modelId,
        string personalStyleSummary = "",
        string globalInstruction = "",
        IReadOnlyList<SelectionEditTurn>? selectionPriorTurns = null,
        int? maxTokens = null,
        CancellationToken cancellationToken = default)
    {
        RewritePrompts prompts = PromptBuilder.BuildRewritePrompts(
            mode: mode,
            rawTranscript: rawTranscript,
            context: context,
            dictionary: dictionary,
            personalStyleSummary: personalStyleSummary,
            globalInstruction: globalInstruction,
            selectionPriorTurns: selectionPriorTurns);

        return RewriteAsync(prompts, baseUrl, modelId, maxTokens, cancellationToken);
    }

    public async Task WarmUpPrefixAsync(
        string baseUrl,
        string modelId,
        string systemPrompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(systemPrompt);

        string normalizedUrl = LlamaCppClient.NormalizedRootUrl(baseUrl) ?? baseUrl.Trim();
        string resolvedModel = LlamaCppClient.ResolveFullModelId(modelId, isAsr: false);

        if (_client is LlamaCppClient concrete)
        {
            await concrete.WarmUpPrefixAsync(normalizedUrl, resolvedModel, systemPrompt, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            LlmRequestDefaultsSpec defaults = SharedSpecLoader.Instance.PromptsValue.LlmRequestDefaults;
            await _client.CompleteChatAsync(
                baseUrl: normalizedUrl,
                modelId: resolvedModel,
                systemPrompt: systemPrompt,
                userPrompt: "<raw_transcript>\n测试\n</raw_transcript>",
                maxTokens: 1,
                temperature: defaults.Temperature,
                enableThinking: defaults.EnableThinking,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Prefix warmup is best-effort.
        }
    }

    /// <summary>
    /// Warms up the invariant static <c>system</c> KV-cache prefixes for all three modes
    /// (Dictation, SelectionEdit, and Translation) so the first spoken utterance hits cache immediately.
    /// </summary>
    public async Task WarmUpPrefixesAsync(
        string baseUrl,
        string modelId,
        IReadOnlyList<DictionaryEntry>? dictionary,
        string personalStyleSummary = "",
        string globalInstruction = "",
        TranslationLanguage? activeTranslationLanguage = null,
        CancellationToken cancellationToken = default)
    {
        TranslationLanguage targetLang = activeTranslationLanguage
            ?? TranslationCatalog.LanguageForCode(TranslationCatalog.DefaultActiveCode);

        CapturedContext dummyContext = new()
        {
            BundleId = string.Empty,
            AppName = "VoiceMore",
            Scene = WritingScene.General,
            TranslationTargetLanguage = targetLang,
        };

        DictationMode[] modes =
        [
            DictationMode.Dictation,
            DictationMode.SelectionEdit,
            DictationMode.Translation,
        ];

        foreach (DictationMode mode in modes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RewritePrompts prompts = PromptBuilder.BuildRewritePrompts(
                mode: mode,
                rawTranscript: string.Empty,
                context: dummyContext,
                dictionary: dictionary,
                personalStyleSummary: personalStyleSummary,
                globalInstruction: globalInstruction);

            await WarmUpPrefixAsync(baseUrl, modelId, prompts.System, cancellationToken).ConfigureAwait(false);
        }
    }
}

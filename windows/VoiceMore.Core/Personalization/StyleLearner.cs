using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Personalization;

public sealed record StyleDistillationPrompts(string System, string User);

/// <summary>
/// Computes abstract writing-style metrics locally and periodically distills a concise
/// non-personal style directive using the local LLM.
/// </summary>
public static partial class StyleLearner
{
    private static readonly string[] PoliteCjkMarkers = ["请", "谢谢", "感谢", "麻烦", "您好"];
    private static readonly HashSet<string> PoliteAsciiWords = new(StringComparer.Ordinal)
    {
        "please",
        "thank",
        "thanks",
        "regards",
        "sincerely",
    };

    private static readonly string[] PoliteAsciiPhrases = ["would you"];

    private static readonly string[] CasualCjkMarkers = ["哈哈", "嗯", "好的", "行吧", "行啊", "行呀", "没问题"];
    private static readonly HashSet<string> CasualAsciiWords = new(StringComparer.Ordinal)
    {
        "ok",
        "okay",
        "yeah",
        "hey",
        "cool",
        "yep",
        "nope",
    };

    private static readonly Lazy<SceneLookupTables> SceneTables = new(
        BuildSceneLookupTables,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly JsonSerializerOptions DistilledJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static int AutoDistillMinRecords => SharedSpecLoader.Instance.PromptsValue.AutoDistillMinRecords;

    public static int AutoDistillInterval => SharedSpecLoader.Instance.PromptsValue.AutoDistillInterval;

    /// <summary>
    /// Fast, zero-cost statistical analysis from local history records (works even before LLM distillation).
    /// </summary>
    public static PersonalStyleProfile AnalyzeBaseline(
        IEnumerable<DictationRecord> records,
        PersonalStyleProfile? existingProfile = null,
        IReadOnlyList<AppStyleRule>? overrides = null,
        Func<string, string, IReadOnlyList<AppStyleRule>, WritingScene>? sceneClassifier = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        PersonalStyleProfile existing = existingProfile ?? new PersonalStyleProfile();
        IReadOnlyList<AppStyleRule> effectiveOverrides = overrides ?? [];

        List<DictationRecord> dictationRecords = [];
        foreach (DictationRecord rec in records)
        {
            if (rec.Mode == DictationMode.Dictation && !string.IsNullOrEmpty(rec.FinalText))
            {
                dictationRecords.Add(rec);
            }
        }

        Dictionary<string, int> sceneCounts = new(StringComparer.Ordinal);
        int totalChars = 0;
        int politeHits = 0;
        int casualHits = 0;
        int mixedZhEnCount = 0;

        foreach (DictationRecord rec in dictationRecords)
        {
            WritingScene scene = sceneClassifier is not null
                ? sceneClassifier(rec.BundleId, string.Empty, effectiveOverrides)
                : ClassifySceneFromCatalogs(rec.BundleId, effectiveOverrides);

            string sceneKey = scene.ToWireValue();
            sceneCounts[sceneKey] = sceneCounts.TryGetValue(sceneKey, out int prevCount) ? prevCount + 1 : 1;

            string text = rec.FinalText;
            totalChars += CountRunes(text);
            string lower = text.ToLowerInvariant();
            HashSet<string> asciiWords = ExtractAsciiWords(lower);

            bool isPolite = ContainsAny(text, PoliteCjkMarkers)
                || asciiWords.Overlaps(PoliteAsciiWords)
                || ContainsAny(lower, PoliteAsciiPhrases);
            if (isPolite)
            {
                politeHits++;
            }

            string trimmed = text.Trim();
            bool isStandaloneXing = trimmed is "行" or "行。" or "行！";
            bool isCasual = ContainsAny(text, CasualCjkMarkers)
                || isStandaloneXing
                || asciiWords.Overlaps(CasualAsciiWords);
            if (isCasual)
            {
                casualHits++;
            }

            if (HasCjk(text) && HasAsciiWord(text))
            {
                mixedZhEnCount++;
            }
        }

        int count = Math.Max(dictationRecords.Count, 1);
        double avgChars = (double)totalChars / count;

        // Conciseness: short messages (~25 chars) -> ~0.85, longer paragraphs (~140+ chars) -> ~0.25.
        double baselineConcise = Math.Clamp(1.0 - (avgChars - 20.0) / 140.0, 0.15, 0.92);

        // Formality: blend email/doc share + polite vs casual markers.
        int formalScenes = (sceneCounts.TryGetValue(WritingScene.Email.ToWireValue(), out int emailCount) ? emailCount : 0)
            + (sceneCounts.TryGetValue(WritingScene.Document.ToWireValue(), out int docCount) ? docCount : 0);
        double sceneRatio = (double)formalScenes / count;
        double markerBias = (double)(politeHits - casualHits) / count * 0.25;
        double baselineFormal = Math.Clamp(0.35 + sceneRatio * 0.45 + markerBias, 0.15, 0.90);

        double formalityScore = existing.FormalityScore;
        double concisenessScore = existing.ConcisenessScore;
        IReadOnlyList<string> traits = existing.Traits;

        if (string.IsNullOrEmpty(existing.StyleSummary))
        {
            concisenessScore = baselineConcise;
            formalityScore = baselineFormal;

            List<string> inferredTraits = new(3);
            if (baselineConcise >= 0.62)
            {
                inferredTraits.Add("Concise & direct");
            }
            else if (baselineConcise <= 0.38)
            {
                inferredTraits.Add("Detailed & structured");
            }
            else
            {
                inferredTraits.Add("Balanced detail");
            }

            if (baselineFormal >= 0.60)
            {
                inferredTraits.Add("Polite & professional");
            }
            else if (baselineFormal <= 0.40)
            {
                inferredTraits.Add("Conversational & casual");
            }

            if ((double)mixedZhEnCount / count >= 0.20)
            {
                inferredTraits.Add("Natural ZH/EN technical mix");
            }

            traits = inferredTraits;
        }

        // Progress climbs steadily to 85% from volume (60 records) + 15% when LLM summary is distilled.
        double volumePart = Math.Min(dictationRecords.Count / 60.0, 1.0) * 0.85;
        double llmPart = string.IsNullOrEmpty(existing.StyleSummary) ? 0.0 : 0.15;
        double matchProgress = dictationRecords.Count == 0 ? 0.0 : Math.Min(volumePart + llmPart, 1.0);

        return existing with
        {
            AnalyzedRecordCount = dictationRecords.Count,
            SceneCounts = sceneCounts,
            FormalityScore = formalityScore,
            ConcisenessScore = concisenessScore,
            Traits = traits,
            MatchProgress = matchProgress,
        };
    }

    /// <summary>
    /// Maps built-in English style trait labels to Simplified Chinese display text.
    /// Unknown / LLM-distilled labels are returned unchanged.
    /// </summary>
    public static string LocalizedTrait(string trait) => trait switch
    {
        "Concise & direct" => "简洁直接",
        "Detailed & structured" => "详尽有条理",
        "Balanced detail" => "详略适中",
        "Polite & professional" => "礼貌专业",
        "Conversational & casual" => "自然口语化",
        "Natural ZH/EN technical mix" or "Natural ZH/EN tech mix" => "中英技术术语混排",
        _ => trait,
    };

    /// <summary>
    /// Returns the Simplified Chinese formality summary label for Writing Style › My Habits.
    /// </summary>
    public static string FormatFormalityLabelZh(double score)
    {
        if (score <= 0.30) return "很随性";
        if (score <= 0.45) return "偏随性";
        if (score < 0.60) return "适中";
        if (score < 0.78) return "偏正式";
        return "很正式";
    }

    /// <summary>
    /// Returns the Simplified Chinese conciseness summary label for Writing Style › My Habits.
    /// </summary>
    public static string FormatConcisenessLabelZh(double score)
    {
        if (score <= 0.30) return "很详尽";
        if (score <= 0.45) return "偏详尽";
        if (score < 0.60) return "适中";
        if (score < 0.75) return "偏简洁";
        return "很简洁";
    }

    /// <summary>
    /// Returns <see langword="true"/> when automatic LLM style distillation should trigger:
    /// at least 5 valid dictations for the first distillation, then every +20 new valid dictations.
    /// </summary>
    public static bool ShouldAutoDistill(int totalValidDictations, int newValidDictationsSinceLastDistill)
    {
        if (totalValidDictations < AutoDistillMinRecords)
        {
            return false;
        }

        if (newValidDictationsSinceLastDistill >= AutoDistillInterval)
        {
            return true;
        }

        // First-time distillation when all available valid dictations are new since the initial state.
        return newValidDictationsSinceLastDistill == totalValidDictations;
    }

    /// <summary>
    /// Explicit delta-based auto-distillation check matching <c>style_learner.json</c> <c>deltaSignature</c>.
    /// </summary>
    public static bool ShouldAutoDistill(
        int totalValidDictations,
        int newValidDictationsSinceLastDistill,
        bool hasDistilledBefore)
    {
        if (totalValidDictations < AutoDistillMinRecords)
        {
            return false;
        }

        if (!hasDistilledBefore)
        {
            return true;
        }

        return newValidDictationsSinceLastDistill >= AutoDistillInterval;
    }

    /// <summary>
    /// Legacy count-based trigger matching Swift <c>StyleLearner.shouldTriggerAutoDistillation(totalDictations:lastAnalyzedCount:)</c>.
    /// </summary>
    public static bool ShouldTriggerAutoDistillation(int totalDictations, int lastAnalyzedCount)
    {
        if (totalDictations < AutoDistillMinRecords)
        {
            return false;
        }

        if (lastAnalyzedCount == 0 && totalDictations >= AutoDistillMinRecords)
        {
            return true;
        }

        return (totalDictations - lastAnalyzedCount) >= AutoDistillInterval;
    }

    /// <summary>
    /// Delta-based trigger matching Swift <c>StyleLearner.shouldTriggerAutoDistillation(newDictationsSinceLastDistill:totalAvailableDictations:hasDistilledBefore:)</c>.
    /// </summary>
    public static bool ShouldTriggerAutoDistillation(
        int newDictationsSinceLastDistill,
        int totalAvailableDictations,
        bool hasDistilledBefore) =>
        ShouldAutoDistill(totalAvailableDictations, newDictationsSinceLastDistill, hasDistilledBefore);

    /// <summary>
    /// Builds the system/user distillation prompts from recent dictation records using <see cref="SharedSpecLoader.Prompts"/>.
    /// </summary>
    public static StyleDistillationPrompts BuildDistillationPrompts(
        IEnumerable<DictationRecord> records,
        string uiLanguageName = "Simplified Chinese")
    {
        ArgumentNullException.ThrowIfNull(records);

        IEnumerable<string> samples = records
            .Where(static r => r.Mode == DictationMode.Dictation && !string.IsNullOrWhiteSpace(r.FinalText))
            .Select(static r => r.FinalText);

        return BuildDistillationPrompts(samples, uiLanguageName);
    }

    /// <summary>
    /// Builds the system/user distillation prompts from raw sample strings using <see cref="SharedSpecLoader.Prompts"/>.
    /// </summary>
    public static StyleDistillationPrompts BuildDistillationPrompts(
        IEnumerable<string> samples,
        string uiLanguageName = "Simplified Chinese")
    {
        ArgumentNullException.ThrowIfNull(samples);

        PromptsSpec spec = SharedSpecLoader.Instance.PromptsValue;
        string effectiveLanguage = string.IsNullOrWhiteSpace(uiLanguageName)
            ? "Simplified Chinese"
            : uiLanguageName.Trim();

        StringBuilder clipped = new();
        int idx = 0;
        foreach (string sample in samples)
        {
            if (idx >= spec.StyleMaxSamples)
            {
                break;
            }

            if (idx > 0)
            {
                clipped.Append('\n');
            }

            idx++;
            clipped.Append(idx);
            clipped.Append(". ");
            clipped.Append(TruncateRunes(sample ?? string.Empty, spec.StyleMaxSampleChars));
        }

        string system = spec.StyleDistillationSystemPromptTemplate
            .Replace("{uiLanguageName}", effectiveLanguage, StringComparison.Ordinal);

        string user = $"<recent_samples>\n{clipped}\n</recent_samples>";
        return new StyleDistillationPrompts(system, user);
    }

    public static PersonalStyleProfile? ParseDistilledJson(string rawOutput) =>
        ParseDistilledJson(rawOutput, new PersonalStyleProfile(), sanitizeOutput: null, now: null);

    public static PersonalStyleProfile? ParseDistilledJson(
        string rawOutput,
        Func<string, string>? sanitizeOutput) =>
        ParseDistilledJson(rawOutput, new PersonalStyleProfile(), sanitizeOutput, now: null);

    /// <summary>
    /// Parses LLM-distilled style JSON into <paramref name="existing"/>, stripping reasoning blocks,
    /// guarding against inverted braces (<c>start &lt; end</c>), clamping scores to [0, 1],
    /// truncating summaries to 220 Unicode scalars, and capping traits at 5.
    /// </summary>
    public static PersonalStyleProfile? ParseDistilledJson(
        string rawOutput,
        PersonalStyleProfile existing,
        Func<string, string>? sanitizeOutput = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (string.IsNullOrEmpty(rawOutput))
        {
            return null;
        }

        string cleaned = sanitizeOutput is not null
            ? sanitizeOutput(rawOutput)
            : DefaultSanitizeModelOutput(rawOutput);

        int start = cleaned.IndexOf('{');
        int end = cleaned.LastIndexOf('}');
        if (start < 0 || end < 0 || start >= end)
        {
            return null;
        }

        string jsonSlice = cleaned.Substring(start, end - start + 1);
        DistilledStylePayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<DistilledStylePayload>(jsonSlice, DistilledJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }

        if (payload is null)
        {
            return null;
        }

        PromptsSpec spec = SharedSpecLoader.Instance.PromptsValue;
        double formality = existing.FormalityScore;
        if (payload.Formality is double f && double.IsFinite(f))
        {
            formality = Math.Clamp(f, 0.0, 1.0);
        }

        double conciseness = existing.ConcisenessScore;
        if (payload.Conciseness is double c && double.IsFinite(c))
        {
            conciseness = Math.Clamp(c, 0.0, 1.0);
        }

        string styleSummary = existing.StyleSummary;
        if (!string.IsNullOrWhiteSpace(payload.Summary))
        {
            styleSummary = TruncateRunes(payload.Summary.Trim(), spec.StyleSummaryMaxChars);
        }

        string localizedSummary = existing.LocalizedSummary;
        if (!string.IsNullOrWhiteSpace(payload.SummaryUi))
        {
            localizedSummary = TruncateRunes(payload.SummaryUi.Trim(), spec.StyleSummaryMaxChars);
        }

        IReadOnlyList<string> traits = existing.Traits;
        if (payload.Traits is not null)
        {
            List<string> cleanedTraits = [];
            foreach (string? rawTrait in payload.Traits)
            {
                if (cleanedTraits.Count >= spec.StyleMaxTraits)
                {
                    break;
                }

                string trimmed = rawTrait?.Trim() ?? string.Empty;
                if (trimmed.Length > 0)
                {
                    cleanedTraits.Add(trimmed);
                }
            }

            if (cleanedTraits.Count > 0)
            {
                traits = cleanedTraits;
            }
        }

        double volumePart = Math.Min(existing.AnalyzedRecordCount / 60.0, 1.0) * 0.85;
        double matchProgress = Math.Min(volumePart + (string.IsNullOrEmpty(styleSummary) ? 0.0 : 0.15), 1.0);

        return existing with
        {
            FormalityScore = formality,
            ConcisenessScore = conciseness,
            StyleSummary = styleSummary,
            LocalizedSummary = localizedSummary,
            Traits = traits,
            LastUpdatedAt = now ?? DateTimeOffset.UtcNow,
            MatchProgress = matchProgress,
        };
    }

    private static string DefaultSanitizeModelOutput(string raw)
    {
        string text = ThinkBlockRegex().Replace(raw, string.Empty);

        int unclosedIdx = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedIdx >= 0)
        {
            text = text[..unclosedIdx];
        }

        text = text.Replace("</think>", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        foreach (string tag in SharedSpecLoader.Instance.PromptsValue.SanitizeStripTags)
        {
            string open = $"<{tag}>";
            string close = $"</{tag}>";
            if (text.StartsWith(open, StringComparison.Ordinal)
                && text.EndsWith(close, StringComparison.Ordinal)
                && text.Length >= open.Length + close.Length)
            {
                text = text[open.Length..^close.Length].Trim();
            }
        }

        return text;
    }

    private static WritingScene ClassifySceneFromCatalogs(
        string bundleId,
        IReadOnlyList<AppStyleRule> overrides)
    {
        if (!string.IsNullOrEmpty(bundleId))
        {
            foreach (AppStyleRule rule in overrides)
            {
                if (string.Equals(rule.BundleId, bundleId, StringComparison.OrdinalIgnoreCase))
                {
                    return rule.Scene;
                }
            }

            SceneLookupTables tables = SceneTables.Value;
            if (tables.Chat.Contains(bundleId)) return WritingScene.Chat;
            if (tables.Email.Contains(bundleId)) return WritingScene.Email;
            if (tables.Code.Contains(bundleId)) return WritingScene.Code;
            foreach (string prefix in tables.CodePrefixes)
            {
                if (bundleId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return WritingScene.Code;
                }
            }

            if (tables.Document.Contains(bundleId)) return WritingScene.Document;
        }

        return WritingScene.General;
    }

    private static SceneLookupTables BuildSceneLookupTables()
    {
        CatalogsSpec catalogs = SharedSpecLoader.Instance.CatalogsValue;
        HashSet<string> chat = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> email = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> code = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> document = new(StringComparer.OrdinalIgnoreCase);

        foreach (string id in catalogs.MacOSSceneApps.Chat) chat.Add(id);
        foreach (string id in catalogs.WindowsSceneApps.Chat) chat.Add(id);

        foreach (string id in catalogs.MacOSSceneApps.Email) email.Add(id);
        foreach (string id in catalogs.WindowsSceneApps.Email) email.Add(id);

        foreach (string id in catalogs.MacOSSceneApps.Code) code.Add(id);
        foreach (string id in catalogs.WindowsSceneApps.Code) code.Add(id);

        foreach (string id in catalogs.MacOSSceneApps.Document) document.Add(id);
        foreach (string id in catalogs.WindowsSceneApps.Document) document.Add(id);

        return new SceneLookupTables(chat, email, code, catalogs.MacOSSceneApps.CodePrefixes, document);
    }

    private static bool ContainsAny(string text, string[] markers)
    {
        foreach (string marker in markers)
        {
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasCjk(string text)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            if (r.Value is >= 0x4E00 and <= 0x9FFF)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAsciiWord(string text)
    {
        foreach (Rune r in text.EnumerateRunes())
        {
            if (r.Value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Splits ASCII words along non-letter boundaries so <c>"hey"</c> never matches <c>"they"</c>
    /// and <c>"ok"</c> never matches <c>"look"</c>.
    /// </summary>
    private static HashSet<string> ExtractAsciiWords(string lowercased)
    {
        HashSet<string> words = new(StringComparer.Ordinal);
        StringBuilder current = new();
        foreach (Rune r in lowercased.EnumerateRunes())
        {
            if (r.Value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
            {
                current.Append((char)r.Value);
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    private static int CountRunes(string text)
    {
        int count = 0;
        foreach (Rune _ in text.EnumerateRunes())
        {
            count++;
        }

        return count;
    }

    private static string TruncateRunes(string text, int maxRunes)
    {
        if (string.IsNullOrEmpty(text) || maxRunes <= 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(Math.Min(text.Length, maxRunes));
        int count = 0;
        bool truncated = false;
        foreach (Rune r in text.EnumerateRunes())
        {
            if (count >= maxRunes)
            {
                truncated = true;
                break;
            }

            sb.Append(r);
            count++;
        }

        return truncated ? sb.ToString() : text;
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();

    private sealed record SceneLookupTables(
        HashSet<string> Chat,
        HashSet<string> Email,
        HashSet<string> Code,
        IReadOnlyList<string> CodePrefixes,
        HashSet<string> Document);

    private sealed record DistilledStylePayload
    {
        [JsonPropertyName("formality")]
        public double? Formality { get; init; }

        [JsonPropertyName("conciseness")]
        public double? Conciseness { get; init; }

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("summary_ui")]
        public string? SummaryUi { get; init; }

        [JsonPropertyName("traits")]
        public List<string?>? Traits { get; init; }
    }
}

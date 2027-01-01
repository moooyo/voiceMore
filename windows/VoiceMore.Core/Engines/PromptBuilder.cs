using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Engines;

public sealed record RewritePrompts(string System, string User);

/// <summary>
/// Builds invariant ASR hotword prompts, KV-cache-friendly LLM rewrite prompts,
/// token budgets, and sanitized LLM outputs strictly from embedded <c>shared/specs/prompts.json</c>.
/// </summary>
public static class PromptBuilder
{
    private static readonly Regex ThinkBlockRegex = new(
        @"<think>[\s\S]*?</think>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Focused ASR hotword budget (24 terms) loaded from <c>prompts.json</c>.
    /// </summary>
    public static int MaxAsrHotwords => SharedSpecLoader.Instance.PromptsValue.MaxASRHotwords;

    /// <summary>
    /// Full LLM system dictionary cap (80 entries) loaded from <c>prompts.json</c>.
    /// </summary>
    public static int MaxDictionaryEntries => SharedSpecLoader.Instance.PromptsValue.MaxDictionaryEntries;

    /// <summary>
    /// Builds a compact hotword list passed directly to ASR's <c>prompt</c> context hook.
    /// Prioritizes manual entries over auto-learned ones, sanitizes to max 60 chars,
    /// deduplicates case-insensitively, caps at 24 terms, and joins with <c>", "</c>.
    /// Returns an empty string when the personal dictionary is empty.
    /// </summary>
    public static string BuildAsrContext(IEnumerable<DictionaryEntry>? entries)
    {
        if (entries is null)
        {
            return string.Empty;
        }

        IReadOnlyList<DictionaryEntry> list = entries as IReadOnlyList<DictionaryEntry> ?? entries.ToList();
        if (list.Count == 0)
        {
            return string.Empty;
        }

        PromptsSpec spec = SharedSpecLoader.Instance.PromptsValue;
        int maxTerms = spec.MaxASRHotwords;
        int maxWrittenLen = spec.SanitizeLimits.AsrWritten;

        List<string> terms = new(Math.Min(list.Count, maxTerms));
        HashSet<string> seen = new(StringComparer.Ordinal);

        // Prioritize manual entries before auto-learned entries, preserving original ordering within each group.
        IEnumerable<DictionaryEntry> prioritized = list
            .Where(static e => e.Source == DictionaryEntrySource.Manual)
            .Concat(list.Where(static e => e.Source != DictionaryEntrySource.Manual));

        foreach (DictionaryEntry entry in prioritized)
        {
            string written = SanitizePromptTerm(entry.WrittenForm, maxWrittenLen);
            if (!string.IsNullOrEmpty(written) && seen.Add(written.ToLowerInvariant()))
            {
                terms.Add(written);
                if (terms.Count >= maxTerms)
                {
                    break;
                }
            }
        }

        return terms.Count == 0 ? string.Empty : string.Join(", ", terms);
    }

    /// <summary>
    /// Builds the system and user rewrite prompts with 100% byte-for-byte static <c>system</c> prefix invariance
    /// across app, scene, and window title switches so local KV-cache prefix reuse hits on every dictation.
    /// </summary>
    public static RewritePrompts BuildRewritePrompts(
        DictationMode mode,
        string rawTranscript,
        CapturedContext context,
        IReadOnlyList<DictionaryEntry>? dictionary,
        string personalStyleSummary = "",
        string globalInstruction = "",
        IReadOnlyList<SelectionEditTurn>? selectionPriorTurns = null)
    {
        ArgumentNullException.ThrowIfNull(rawTranscript);
        ArgumentNullException.ThrowIfNull(context);

        PromptsSpec spec = SharedSpecLoader.Instance.PromptsValue;

        string dictBlock = BuildDictionaryBlock(dictionary, spec);
        string globalBlock = BuildGlobalPreferencesBlock(globalInstruction, personalStyleSummary, spec);
        string staticTrailing = JoinNonEmpty("\n", dictBlock, globalBlock);

        string appContextBlock = BuildAppContextBlock(context, spec);
        string contextPrefix = $"<context>\n{appContextBlock}\n</context>";

        switch (mode)
        {
            case DictationMode.Dictation:
            {
                string baseSystem = spec.DictationSystemPrompt;
                string system = string.IsNullOrEmpty(staticTrailing)
                    ? baseSystem
                    : $"{baseSystem}{spec.StaticTrailingSeparator.Dictation}{staticTrailing}";

                string user = $"{contextPrefix}\n\n<raw_transcript>\n{rawTranscript}\n</raw_transcript>";
                return new RewritePrompts(system, user);
            }

            case DictationMode.Translation:
            {
                string targetLang = context.TranslationTargetLanguage?.PromptName ?? "English";
                string baseSystem = spec.TranslationSystemPromptTemplate.Replace("{targetLang}", targetLang, StringComparison.Ordinal);
                string system = string.IsNullOrEmpty(staticTrailing)
                    ? baseSystem
                    : $"{baseSystem}{spec.StaticTrailingSeparator.Translation}{staticTrailing}";

                string user = $"{contextPrefix}\n\n<raw_transcript>\n{rawTranscript}\n</raw_transcript>";
                return new RewritePrompts(system, user);
            }

            case DictationMode.SelectionEdit:
            {
                string baseSystem = spec.SelectionEditSystemPrompt;
                string system = string.IsNullOrEmpty(staticTrailing)
                    ? baseSystem
                    : $"{baseSystem}{spec.StaticTrailingSeparator.SelectionEdit}{staticTrailing}";

                if (selectionPriorTurns is { Count: > 0 })
                {
                    SelectionEditTurn latestTurn = selectionPriorTurns[^1];
                    string historySummary = string.Join(
                        "\n",
                        selectionPriorTurns.Select((turn, idx) => spec.AppContextLabels.RoundInstructionTemplate
                            .Replace("{roundNumber}", (idx + 1).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                            .Replace("{instruction}", turn.Instruction, StringComparison.Ordinal)));

                    string user =
                        $"{contextPrefix}\n\n" +
                        $"<original_selected_text>\n{context.SelectedText}\n</original_selected_text>\n\n" +
                        $"<prior_instructions>\n{historySummary}\n</prior_instructions>\n\n" +
                        $"<current_draft>\n{latestTurn.Result}\n</current_draft>\n\n" +
                        $"<voice_instruction>\n{rawTranscript}\n</voice_instruction>";
                    return new RewritePrompts(system, user);
                }

                string firstTurnUser =
                    $"{contextPrefix}\n\n" +
                    $"<selected_text>\n{context.SelectedText}\n</selected_text>\n\n" +
                    $"<voice_instruction>\n{rawTranscript}\n</voice_instruction>";
                return new RewritePrompts(system, firstTurnUser);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported dictation mode.");
        }
    }

    /// <summary>
    /// Convenience overload inferring <see cref="DictationMode"/> from <see cref="CapturedContext.EffectiveMode"/>.
    /// </summary>
    public static RewritePrompts BuildRewritePrompts(
        string rawTranscript,
        CapturedContext context,
        IReadOnlyList<DictionaryEntry>? dictionary,
        string globalInstruction = "",
        IReadOnlyList<SelectionEditTurn>? selectionPriorTurns = null,
        string personalStyleSummary = "")
    {
        ArgumentNullException.ThrowIfNull(context);
        return BuildRewritePrompts(
            context.EffectiveMode,
            rawTranscript,
            context,
            dictionary,
            personalStyleSummary,
            globalInstruction,
            selectionPriorTurns);
    }

    /// <summary>
    /// Collapses newlines, control characters, and raw double-quotes inside dictionary fields so imported
    /// or auto-learned entries cannot inject multi-line directives into the system prompt.
    /// </summary>
    public static string SanitizePromptTerm(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new(text.Length);
        bool previousWasSpace = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsNewlineOrControl(rune) || Rune.IsWhiteSpace(rune))
            {
                if (sb.Length > 0 && !previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
            }
            else if (rune.Value == '"')
            {
                sb.Append('\'');
                previousWasSpace = false;
            }
            else
            {
                sb.Append(rune);
                previousWasSpace = false;
            }
        }

        if (previousWasSpace && sb.Length > 0)
        {
            sb.Length--;
        }

        string collapsed = sb.ToString();
        return TakePrefixGraphemes(collapsed, maxLength);
    }

    /// <summary>
    /// Cleans thinking blocks (closed or truncated/unclosed), stray <c>&lt;/think&gt;</c> tags,
    /// and accidental outer XML echo tags (<c>&lt;polished_text&gt;</c>, <c>&lt;output&gt;</c>, <c>&lt;result&gt;</c>).
    /// </summary>
    public static string SanitizeModelOutput(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // 1. Strip complete <think>...</think> blocks (case-insensitive, multiline).
        string text = ThinkBlockRegex.Replace(raw, string.Empty);

        // 2. Discard any unclosed trailing <think> block (e.g. model hit max_tokens while reasoning).
        int unclosedIndex = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        if (unclosedIndex >= 0)
        {
            text = text[..unclosedIndex];
        }

        // 3. Remove any stray closing </think> tags and trim surrounding whitespace/newlines.
        text = text.Replace("</think>", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

        // 4. Unwrap accidental outer XML echo tags specified in prompts.json.
        foreach (string tag in SharedSpecLoader.Instance.PromptsValue.SanitizeStripTags)
        {
            string open = $"<{tag}>";
            string close = $"</{tag}>";
            if (text.Length >= open.Length + close.Length
                && text.StartsWith(open, StringComparison.Ordinal)
                && text.EndsWith(close, StringComparison.Ordinal))
            {
                text = text[open.Length..^close.Length].Trim();
            }
        }

        return text;
    }

    /// <summary>
    /// Dynamically scales <c>max_tokens</c> from the payload after <c>&lt;/context&gt;</c>
    /// matching <c>LocalLLMEngine.recommendedMaxTokens(forUserPrompt:)</c> verbatim.
    /// </summary>
    public static int RecommendedMaxTokens(string userPrompt)
    {
        ArgumentNullException.ThrowIfNull(userPrompt);

        RecommendedMaxTokensSpec spec = SharedSpecLoader.Instance.PromptsValue.RecommendedMaxTokens;

        string payload;
        int closeIndex = userPrompt.IndexOf(spec.ContextCloseTag, StringComparison.Ordinal);
        if (closeIndex >= 0)
        {
            payload = userPrompt[(closeIndex + spec.ContextCloseTag.Length)..];
        }
        else
        {
            payload = userPrompt;
        }

        int payloadCount = CountGraphemes(payload);

        foreach (string selectionTag in spec.SelectionTags)
        {
            if (payload.Contains(selectionTag, StringComparison.Ordinal))
            {
                SelectionEditTokenBudgetSpec se = spec.SelectionEdit;
                return Math.Clamp(payloadCount * se.PayloadCharMultiplier + se.BaseOffset, se.Min, se.Max);
            }
        }

        DictationTokenBudgetSpec dt = spec.DictationOrTranslation;
        int contentChars = Math.Max(payloadCount - dt.TagOverheadChars, dt.MinContentChars);
        return Math.Clamp(contentChars * dt.ContentCharMultiplier + dt.BaseOffset, dt.Min, dt.Max);
    }

    private static string BuildDictionaryBlock(IReadOnlyList<DictionaryEntry>? dictionary, PromptsSpec spec)
    {
        if (dictionary is null || dictionary.Count == 0)
        {
            return string.Empty;
        }

        List<string> lines = [spec.DictionaryBlockHeader];
        int limit = Math.Min(dictionary.Count, spec.MaxDictionaryEntries);

        for (int i = 0; i < limit; i++)
        {
            DictionaryEntry entry = dictionary[i];
            string written = SanitizePromptTerm(entry.WrittenForm, spec.SanitizeLimits.DictWritten);
            if (string.IsNullOrEmpty(written))
            {
                continue;
            }

            string spoken = SanitizePromptTerm(entry.SpokenForm, spec.SanitizeLimits.DictSpoken);
            string notes = SanitizePromptTerm(entry.Notes, spec.SanitizeLimits.DictNotes);

            string line = !string.IsNullOrEmpty(spoken)
                ? $"- \"{spoken}\" -> \"{written}\""
                : $"- {written}";

            if (!string.IsNullOrEmpty(notes))
            {
                line += $" ({notes})";
            }

            lines.Add(line);
        }

        return lines.Count > 1 ? string.Join("\n", lines) : string.Empty;
    }

    private static string BuildGlobalPreferencesBlock(string? globalInstruction, string? personalStyleSummary, PromptsSpec spec)
    {
        List<string> lines = new(2);

        string personal = (personalStyleSummary ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(personal))
        {
            lines.Add($"{spec.PersonalStylePrefix}{personal}{spec.PersonalStyleGuardSuffix}");
        }

        string global = (globalInstruction ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(global))
        {
            lines.Add($"{spec.GlobalPreferencePrefix}{global}");
        }

        return lines.Count == 0 ? string.Empty : string.Join("\n", lines);
    }

    private static string BuildAppContextBlock(CapturedContext context, PromptsSpec spec)
    {
        AppContextLabelsSpec labels = spec.AppContextLabels;
        List<string> lines =
        [
            labels.ActiveAppTemplate
                .Replace("{appName}", context.AppName, StringComparison.Ordinal)
                .Replace("{scenePromptName}", context.Scene.GetPromptName(), StringComparison.Ordinal),
            $"{labels.StyleGuidelinePrefix}{context.Scene.GetDefaultStyleInstruction()}",
        ];

        string custom = (context.CustomInstruction ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(custom))
        {
            lines.Add($"{labels.AppSpecificPreferencePrefix}{custom}");
        }

        // Keep volatile window title last so switching tabs/documents maximizes KV-cache prefix hits.
        string title = (context.WindowTitle ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(title))
        {
            string truncated = TakePrefixGraphemes(title, spec.SanitizeLimits.WindowTitle);
            lines.Add($"{labels.WindowTitlePrefix}{truncated}");
        }

        return string.Join("\n", lines);
    }

    private static string JoinNonEmpty(string separator, string first, string second)
    {
        if (string.IsNullOrEmpty(first))
        {
            return second;
        }

        if (string.IsNullOrEmpty(second))
        {
            return first;
        }

        return $"{first}{separator}{second}";
    }

    private static bool IsNewlineOrControl(Rune rune) =>
        rune.Value is '\r' or '\n' or '\u000B' or '\u000C' or '\u0085' or '\u2028' or '\u2029'
        || Rune.IsControl(rune);

    private static int CountGraphemes(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return new StringInfo(text).LengthInTextElements;
    }

    private static string TakePrefixGraphemes(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        int count = 0;
        int endIndex = 0;
        while (enumerator.MoveNext())
        {
            if (count >= maxLength)
            {
                break;
            }

            endIndex = enumerator.ElementIndex + enumerator.GetTextElement().Length;
            count++;
        }

        return count < maxLength ? text : text[..endIndex];
    }
}

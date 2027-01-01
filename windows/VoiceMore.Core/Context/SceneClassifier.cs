using VoiceMore.Core.Models;
using VoiceMore.Core.Specs;

namespace VoiceMore.Core.Context;

public readonly record struct SceneClassificationResult(WritingScene Scene, string CustomInstruction);

/// <summary>
/// Classifies foreground applications into a <see cref="WritingScene"/> using the embedded
/// <c>shared/specs/catalogs.json</c> specification.
/// Priority: user <see cref="AppStyleRule"/> override (case-insensitive on Windows exe)
/// -&gt; built-in Windows &amp; macOS app maps -&gt; window-title heuristics -&gt; <see cref="WritingScene.General"/>.
/// </summary>
public static class SceneClassifier
{
    private sealed class CatalogIndex
    {
        public required HashSet<string> WindowsChat { get; init; }
        public required HashSet<string> WindowsEmail { get; init; }
        public required HashSet<string> WindowsCode { get; init; }
        public required HashSet<string> WindowsDocument { get; init; }

        public required HashSet<string> MacChat { get; init; }
        public required HashSet<string> MacEmail { get; init; }
        public required HashSet<string> MacCode { get; init; }
        public required IReadOnlyList<string> MacCodePrefixes { get; init; }
        public required HashSet<string> MacDocument { get; init; }

        public required IReadOnlyList<(WritingScene Scene, IReadOnlyList<string> Keywords)> TitleHeuristics { get; init; }
    }

    private static readonly Lazy<CatalogIndex> Index = new(BuildIndex, LazyThreadSafetyMode.ExecutionAndPublication);

    public static SceneClassificationResult Classify(
        string? bundleIdOrExe,
        string? windowTitle = null,
        IReadOnlyList<AppStyleRule>? overrides = null)
    {
        string rawTarget = (bundleIdOrExe ?? string.Empty).Trim();
        string exeName = ExtractFileName(rawTarget);

        // 1. User AppStyleRule overrides (exact match first, then case-insensitive for Windows exe names).
        if (overrides is { Count: > 0 } && !string.IsNullOrEmpty(rawTarget))
        {
            foreach (AppStyleRule rule in overrides)
            {
                if (string.Equals(rule.BundleId, rawTarget, StringComparison.Ordinal))
                {
                    return new SceneClassificationResult(rule.Scene, rule.CustomInstruction);
                }
            }

            foreach (AppStyleRule rule in overrides)
            {
                string ruleTarget = rule.BundleId.Trim();
                if (string.Equals(ruleTarget, rawTarget, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(exeName)
                        && string.Equals(ExtractFileName(ruleTarget), exeName, StringComparison.OrdinalIgnoreCase)))
                {
                    return new SceneClassificationResult(rule.Scene, rule.CustomInstruction);
                }
            }
        }

        CatalogIndex catalog = Index.Value;

        // 2. Built-in Windows (case-insensitive exe) and macOS (bundle ID + prefix) app maps.
        if (!string.IsNullOrEmpty(rawTarget))
        {
            if (catalog.WindowsChat.Contains(rawTarget) || catalog.WindowsChat.Contains(exeName) || catalog.MacChat.Contains(rawTarget))
            {
                return new SceneClassificationResult(WritingScene.Chat, string.Empty);
            }

            if (catalog.WindowsEmail.Contains(rawTarget) || catalog.WindowsEmail.Contains(exeName) || catalog.MacEmail.Contains(rawTarget))
            {
                return new SceneClassificationResult(WritingScene.Email, string.Empty);
            }

            if (catalog.WindowsCode.Contains(rawTarget)
                || catalog.WindowsCode.Contains(exeName)
                || catalog.MacCode.Contains(rawTarget)
                || MatchesAnyPrefix(rawTarget, catalog.MacCodePrefixes))
            {
                return new SceneClassificationResult(WritingScene.Code, string.Empty);
            }

            if (catalog.WindowsDocument.Contains(rawTarget) || catalog.WindowsDocument.Contains(exeName) || catalog.MacDocument.Contains(rawTarget))
            {
                return new SceneClassificationResult(WritingScene.Document, string.Empty);
            }
        }

        // 3. Window-title heuristics (browser tabs / web apps), evaluated in canonical spec order.
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            string lowerTitle = windowTitle.ToLowerInvariant();
            foreach ((WritingScene scene, IReadOnlyList<string> keywords) in catalog.TitleHeuristics)
            {
                foreach (string keyword in keywords)
                {
                    if (!string.IsNullOrEmpty(keyword) && lowerTitle.Contains(keyword, StringComparison.Ordinal))
                    {
                        return new SceneClassificationResult(scene, string.Empty);
                    }
                }
            }
        }

        // 4. Fallback to General.
        return new SceneClassificationResult(WritingScene.General, string.Empty);
    }

    public static IReadOnlyList<string> GetBuiltInWindowsExeNames(WritingScene scene)
    {
        WindowsSceneAppsSpec win = SharedSpecLoader.Catalogs.WindowsSceneApps;
        return scene switch
        {
            WritingScene.Chat => win.Chat,
            WritingScene.Email => win.Email,
            WritingScene.Code => win.Code,
            WritingScene.Document => win.Document,
            _ => [],
        };
    }

    public static IReadOnlyList<string> GetBuiltInMacOSBundleIds(WritingScene scene)
    {
        MacOSSceneAppsSpec mac = SharedSpecLoader.Catalogs.MacOSSceneApps;
        return scene switch
        {
            WritingScene.Chat => mac.Chat,
            WritingScene.Email => mac.Email,
            WritingScene.Code => mac.Code,
            WritingScene.Document => mac.Document,
            _ => [],
        };
    }

    internal static string ExtractFileName(string pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName))
        {
            return string.Empty;
        }

        int lastSep = pathOrName.LastIndexOfAny(['\\', '/']);
        return lastSep >= 0 ? pathOrName[(lastSep + 1)..] : pathOrName;
    }

    private static bool MatchesAnyPrefix(string value, IReadOnlyList<string> prefixes)
    {
        foreach (string prefix in prefixes)
        {
            if (!string.IsNullOrEmpty(prefix) && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static CatalogIndex BuildIndex()
    {
        CatalogsSpec spec = SharedSpecLoader.Catalogs;

        // Preserve exact heuristic precedence from ContextCapture.swift: email -> chat -> code -> document.
        string[] orderedSceneIds = ["email", "chat", "code", "document"];
        List<(WritingScene, IReadOnlyList<string>)> heuristics = [];
        foreach (string sceneId in orderedSceneIds)
        {
            if (spec.WindowTitleSceneHeuristics.TryGetValue(sceneId, out IReadOnlyList<string>? keywords)
                && WritingSceneExtensions.TryParseWire(sceneId, out WritingScene parsedScene))
            {
                heuristics.Add((parsedScene, keywords.Select(static k => k.ToLowerInvariant()).ToArray()));
            }
        }

        return new CatalogIndex
        {
            WindowsChat = new HashSet<string>(spec.WindowsSceneApps.Chat, StringComparer.OrdinalIgnoreCase),
            WindowsEmail = new HashSet<string>(spec.WindowsSceneApps.Email, StringComparer.OrdinalIgnoreCase),
            WindowsCode = new HashSet<string>(spec.WindowsSceneApps.Code, StringComparer.OrdinalIgnoreCase),
            WindowsDocument = new HashSet<string>(spec.WindowsSceneApps.Document, StringComparer.OrdinalIgnoreCase),
            MacChat = new HashSet<string>(spec.MacOSSceneApps.Chat, StringComparer.Ordinal),
            MacEmail = new HashSet<string>(spec.MacOSSceneApps.Email, StringComparer.Ordinal),
            MacCode = new HashSet<string>(spec.MacOSSceneApps.Code, StringComparer.Ordinal),
            MacCodePrefixes = spec.MacOSSceneApps.CodePrefixes,
            MacDocument = new HashSet<string>(spec.MacOSSceneApps.Document, StringComparer.Ordinal),
            TitleHeuristics = heuristics,
        };
    }
}

/// <summary>
/// Matches user-configured IME exclusion rules (settings-onboarding-tray.md Section 3.4.2):
/// <list type="bullet">
/// <item>Rules without <c>\</c> match the process executable name (or bundle ID) case-insensitively,
/// with optional trailing <c>*</c> prefix wildcard support for macOS bundle rules (e.g. <c>com.jetbrains.*</c>).</item>
/// <item>Rules ending with <c>\*</c> match a directory segment (or contiguous directory segments)
/// in the target's full executable path (e.g. <c>JetBrains\*</c>).</item>
/// </list>
/// </summary>
public static class ExeExcludedMatcher
{
    public static bool IsExcluded(
        string? processExeOrBundleId,
        string? fullExecutablePath,
        IEnumerable<string>? excludedRules)
    {
        if (excludedRules is null)
        {
            return false;
        }

        foreach (string rawRule in excludedRules)
        {
            if (MatchesRule(rawRule, processExeOrBundleId, fullExecutablePath))
            {
                return true;
            }
        }

        return false;
    }

    public static bool MatchesRule(
        string? rawRule,
        string? processExeOrBundleId,
        string? fullExecutablePath = null)
    {
        string rule = (rawRule ?? string.Empty).Trim();
        if (rule.Length == 0)
        {
            return false;
        }

        string normalizedRule = rule.Replace('/', '\\');
        string targetId = (processExeOrBundleId ?? string.Empty).Trim();
        string fullPath = (fullExecutablePath ?? string.Empty).Trim().Replace('/', '\\');

        // Directory-series rule ending with "\*" (e.g., "JetBrains\*" or "Programs\JetBrains\*").
        if (normalizedRule.EndsWith("\\*", StringComparison.Ordinal))
        {
            string prefix = normalizedRule[..^2].Trim('\\');
            if (prefix.Length == 0)
            {
                return false;
            }

            string effectivePath = fullPath.Length > 0
                ? fullPath
                : (targetId.Contains('\\', StringComparison.Ordinal) || targetId.Contains('/', StringComparison.Ordinal)
                    ? targetId.Replace('/', '\\')
                    : string.Empty);

            if (effectivePath.Length == 0)
            {
                return false;
            }

            return MatchesDirectorySegments(effectivePath, prefix);
        }

        // Explicit path rule containing "\" (not ending with "\*").
        if (normalizedRule.Contains('\\', StringComparison.Ordinal))
        {
            string effectivePath = fullPath.Length > 0 ? fullPath : targetId.Replace('/', '\\');
            if (effectivePath.Length == 0)
            {
                return false;
            }

            if (string.Equals(effectivePath, normalizedRule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string trimmedRule = normalizedRule.TrimStart('\\');
            return effectivePath.EndsWith("\\" + trimmedRule, StringComparison.OrdinalIgnoreCase);
        }

        // Rule without "\": optional trailing "*" prefix wildcard (macOS bundle ID parity, e.g., "com.jetbrains.*").
        if (normalizedRule.EndsWith('*'))
        {
            string prefix = normalizedRule[..^1];
            if (prefix.Length == 0)
            {
                return false;
            }

            string exeName = ResolveExeName(targetId, fullPath);
            return targetId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(exeName) && exeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        // Standard Windows rule without "\": match process executable filename (or exact bundle ID) case-insensitively.
        string candidateExe = ResolveExeName(targetId, fullPath);
        return (!string.IsNullOrEmpty(targetId) && string.Equals(targetId, normalizedRule, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(candidateExe) && string.Equals(candidateExe, normalizedRule, StringComparison.OrdinalIgnoreCase));
    }

    private static string ResolveExeName(string targetId, string normalizedFullPath)
    {
        if (normalizedFullPath.Length > 0)
        {
            string fromPath = SceneClassifier.ExtractFileName(normalizedFullPath);
            if (fromPath.Length > 0)
            {
                return fromPath;
            }
        }

        return SceneClassifier.ExtractFileName(targetId);
    }

    private static bool MatchesDirectorySegments(string normalizedFullPath, string normalizedRulePrefix)
    {
        int lastSlash = normalizedFullPath.LastIndexOf('\\');
        if (lastSlash <= 0)
        {
            return false;
        }

        // Examine only directory segments strictly before the executable filename.
        string directoryPortion = normalizedFullPath[..lastSlash];
        string[] dirSegments = directoryPortion.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string[] ruleSegments = normalizedRulePrefix.Split('\\', StringSplitOptions.RemoveEmptyEntries);

        if (ruleSegments.Length == 0 || dirSegments.Length < ruleSegments.Length)
        {
            return false;
        }

        for (int start = 0; start <= dirSegments.Length - ruleSegments.Length; start++)
        {
            bool allMatch = true;
            for (int offset = 0; offset < ruleSegments.Length; offset++)
            {
                if (!string.Equals(dirSegments[start + offset], ruleSegments[offset], StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }
}

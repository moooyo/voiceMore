using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using VoiceMore.Platform.SystemServices;
using Windows.Storage.Streams;
using Windows.UI;

namespace VoiceMore.App.Helpers;

/// <summary>
/// Resolves real Windows <c>.exe</c> icons via <see cref="AppIconExtractor"/> with an in-memory cache
/// and computes deterministic Fluent fallback tile colors and first-character glyphs when an icon is unavailable.
/// </summary>
public static class AppTileHelper
{
    private static readonly Color[] TilePalette =
    [
        Color.FromArgb(255, 0x00, 0x78, 0xD4), // Fluent Blue
        Color.FromArgb(255, 0x0F, 0x7B, 0x0F), // Emerald Green
        Color.FromArgb(255, 0x03, 0x83, 0x87), // Teal
        Color.FromArgb(255, 0x5C, 0x2D, 0x91), // Royal Purple
        Color.FromArgb(255, 0xC4, 0x3E, 0x1C), // Terracotta
        Color.FromArgb(255, 0xB4, 0x00, 0x9E), // Magenta
        Color.FromArgb(255, 0x00, 0x5A, 0x9E), // Deep Navy
        Color.FromArgb(255, 0x49, 0x82, 0x05), // Moss Green
        Color.FromArgb(255, 0xCA, 0x50, 0x10), // Warm Orange
        Color.FromArgb(255, 0x4F, 0x6B, 0xED), // Indigo
    ];

    private static readonly Dictionary<string, Color> KnownAppColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["微信"] = Color.FromArgb(255, 0x07, 0xC1, 0x60),
        ["WeChat"] = Color.FromArgb(255, 0x07, 0xC1, 0x60),
        ["WeChat.exe"] = Color.FromArgb(255, 0x07, 0xC1, 0x60),
        ["VS Code"] = Color.FromArgb(255, 0x00, 0x7A, 0xCC),
        ["Code.exe"] = Color.FromArgb(255, 0x00, 0x7A, 0xCC),
        ["Edge"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["Microsoft Edge"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["msedge.exe"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["Outlook"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["olk.exe"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["OUTLOOK.EXE"] = Color.FromArgb(255, 0x00, 0x78, 0xD4),
        ["Word"] = Color.FromArgb(255, 0x2B, 0x57, 0x9A),
        ["WINWORD.EXE"] = Color.FromArgb(255, 0x2B, 0x57, 0x9A),
        ["飞书"] = Color.FromArgb(255, 0x33, 0x70, 0xFF),
        ["Feishu.exe"] = Color.FromArgb(255, 0x33, 0x70, 0xFF),
        ["Notion"] = Color.FromArgb(255, 0x2F, 0x34, 0x37),
        ["Notion.exe"] = Color.FromArgb(255, 0x2F, 0x34, 0x37),
        ["记事本"] = Color.FromArgb(255, 0x00, 0x67, 0xC0),
        ["Notepad.exe"] = Color.FromArgb(255, 0x00, 0x67, 0xC0),
        ["Slack"] = Color.FromArgb(255, 0x4A, 0x15, 0x4B),
        ["slack.exe"] = Color.FromArgb(255, 0x4A, 0x15, 0x4B),
        ["Teams"] = Color.FromArgb(255, 0x50, 0x5A, 0xC9),
        ["ms-teams.exe"] = Color.FromArgb(255, 0x50, 0x5A, 0xC9),
    };

    private static readonly ConcurrentDictionary<string, string> KnownExecutablePaths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte[]?> PngBytesCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly AppIconExtractor DefaultExtractor = new();

    /// <summary>
    /// Registers a discovered executable path for a bundle/process identifier so future History or
    /// Overview tiles can extract the real <c>.exe</c> icon even when only <c>BundleId</c> is persisted.
    /// </summary>
    public static void RegisterExecutablePath(string? bundleId, string? appName, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(bundleId))
        {
            KnownExecutablePaths[bundleId.Trim()] = executablePath;
        }

        if (!string.IsNullOrWhiteSpace(appName))
        {
            KnownExecutablePaths[appName.Trim()] = executablePath;
        }
    }

    public static string? ResolveExecutablePath(string? executablePath, string? bundleId, string? appName)
    {
        if (!string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath))
        {
            return executablePath;
        }

        if (!string.IsNullOrWhiteSpace(bundleId))
        {
            if (KnownExecutablePaths.TryGetValue(bundleId.Trim(), out string? byBundle) && File.Exists(byBundle))
            {
                return byBundle;
            }

            if (bundleId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string sysCandidate = Path.Combine(Environment.SystemDirectory, bundleId.Trim());
                if (File.Exists(sysCandidate))
                {
                    return sysCandidate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(appName)
            && KnownExecutablePaths.TryGetValue(appName.Trim(), out string? byName)
            && File.Exists(byName))
        {
            return byName;
        }

        return null;
    }

    public static async Task<BitmapImage?> TryLoadAppIconAsync(
        string? executablePath,
        string? bundleId,
        string? appName,
        int sizePx = 32,
        AppIconExtractor? extractor = null)
    {
        string? resolvedPath = ResolveExecutablePath(executablePath, bundleId, appName);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return null;
        }

        string cacheKey = $"{sizePx}|{resolvedPath}";
        byte[]? pngBytes = await Task.Run(() =>
        {
            if (PngBytesCache.TryGetValue(cacheKey, out byte[]? cached))
            {
                return cached;
            }

            byte[]? extracted = (extractor ?? DefaultExtractor).ExtractPngBytes(resolvedPath, sizePx);
            PngBytesCache[cacheKey] = extracted;
            return extracted;
        }).ConfigureAwait(true);

        if (pngBytes is null || pngBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using InMemoryRandomAccessStream stream = new();
            await stream.WriteAsync(pngBytes.AsBuffer());
            stream.Seek(0);

            BitmapImage bitmap = new();
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    public static SolidColorBrush GetFallbackTileBrush(string? appName, string? bundleId)
    {
        Color color = GetFallbackTileColor(appName, bundleId);
        return new SolidColorBrush(color);
    }

    public static Color GetFallbackTileColor(string? appName, string? bundleId)
    {
        if (!string.IsNullOrWhiteSpace(appName) && KnownAppColors.TryGetValue(appName.Trim(), out Color knownByName))
        {
            return knownByName;
        }

        if (!string.IsNullOrWhiteSpace(bundleId) && KnownAppColors.TryGetValue(bundleId.Trim(), out Color knownByBundle))
        {
            return knownByBundle;
        }

        string seed = !string.IsNullOrWhiteSpace(appName) ? appName.Trim() : (bundleId?.Trim() ?? "Voice More");
        uint hash = 2166136261u;
        foreach (char ch in seed)
        {
            hash ^= char.ToUpperInvariant(ch);
            hash *= 16777619u;
        }

        return TilePalette[hash % (uint)TilePalette.Length];
    }

    public static string GetFallbackInitial(string? appName, string? bundleId)
    {
        string source = !string.IsNullOrWhiteSpace(appName)
            ? appName.Trim()
            : (!string.IsNullOrWhiteSpace(bundleId) ? Path.GetFileNameWithoutExtension(bundleId.Trim()) : "V");

        if (string.IsNullOrEmpty(source))
        {
            return "V";
        }

        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(source);
        if (enumerator.MoveNext())
        {
            string first = enumerator.GetTextElement();
            return first.ToUpperInvariant();
        }

        return char.ToUpperInvariant(source[0]).ToString();
    }
}

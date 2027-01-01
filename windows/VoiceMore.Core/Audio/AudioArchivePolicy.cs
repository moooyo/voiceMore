using System.Globalization;

namespace VoiceMore.Core.Audio;

/// <summary>
/// Metadata for a single archived recording used by pure LRU budget eviction.
/// </summary>
public sealed record ArchivedAudioFileInfo(
    string Filename,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

/// <summary>
/// Pure filename formatting, path-traversal validation, and oldest-first LRU disk budget
/// eviction rules for archived recordings (<c>rec-&lt;unix&gt;-&lt;uuid8&gt;.m4a</c>).
/// </summary>
public static class AudioArchivePolicy
{
    public const long DefaultMaxDiskBytes = 500L * 1024L * 1024L;
    public const string DefaultExtension = ".m4a";

    /// <summary>
    /// Generates a canonical archived audio filename: <c>rec-&lt;unix_seconds&gt;-&lt;uuid8&gt;.m4a</c>.
    /// </summary>
    public static string GenerateFilename(
        DateTimeOffset? timestamp = null,
        Guid? uniqueId = null,
        string extension = DefaultExtension)
    {
        long unixSeconds = (timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        string uuid8 = (uniqueId ?? Guid.NewGuid()).ToString("D").ToUpperInvariant()[..8];
        string normalizedExt = NormalizeExtension(extension);
        return string.Create(CultureInfo.InvariantCulture, $"rec-{unixSeconds}-{uuid8}{normalizedExt}");
    }

    /// <summary>
    /// Generates a hidden temporary filename for atomic write-and-rename archiving.
    /// </summary>
    public static string GetTempFilename(string filename)
    {
        string? safe = ValidateFilename(filename)
            ?? throw new ArgumentException("Invalid archive filename.", nameof(filename));
        string ext = Path.GetExtension(safe);
        if (string.IsNullOrEmpty(ext))
        {
            ext = DefaultExtension;
        }

        return $".{safe}.tmp{ext}";
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="filename"/> is a safe single-segment archive filename
    /// (rejects empty/whitespace, <c>'/'</c>, <c>'\'</c>, <c>".."</c>, drive/stream <c>':'</c>, and NUL).
    /// </summary>
    public static bool IsSafeFilename(string? filename) => ValidateFilename(filename) is not null;

    /// <summary>
    /// Trims and validates an archive filename, returning <see langword="null"/> if it fails path-traversal guards.
    /// </summary>
    public static string? ValidateFilename(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return null;
        }

        string trimmed = filename.Trim();
        if (trimmed.Length == 0
            || trimmed is "." or ".."
            || trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains(':', StringComparison.Ordinal)
            || trimmed.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        if (!string.Equals(Path.GetFileName(trimmed), trimmed, StringComparison.Ordinal))
        {
            return null;
        }

        return trimmed;
    }

    /// <summary>
    /// Resolves <paramref name="filename"/> strictly inside <paramref name="archiveDirectory"/>,
    /// returning <see langword="null"/> if validation or directory containment fails.
    /// </summary>
    public static string? ResolveSafePath(string archiveDirectory, string? filename)
    {
        if (string.IsNullOrWhiteSpace(archiveDirectory))
        {
            return null;
        }

        string? safeName = ValidateFilename(filename);
        if (safeName is null)
        {
            return null;
        }

        string fullDir = Path.GetFullPath(archiveDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string candidate = Path.GetFullPath(Path.Combine(fullDir, safeName));
        string expectedPrefix = fullDir + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return candidate;
    }

    /// <summary>
    /// Selects filenames to evict in oldest-first order until total size is at or below
    /// <paramref name="maxBytes"/>, skipping any filename present in <paramref name="protectedNames"/>.
    /// Returns an empty list when <paramref name="maxBytes"/> is non-positive.
    /// </summary>
    public static IReadOnlyList<string> EvictToBudget(
        IEnumerable<ArchivedAudioFileInfo> files,
        long maxBytes,
        IReadOnlySet<string>? protectedNames = null)
    {
        ArgumentNullException.ThrowIfNull(files);

        if (maxBytes <= 0)
        {
            return [];
        }

        List<ArchivedAudioFileInfo> sorted = files
            .Where(static f => f is not null && !string.IsNullOrEmpty(f.Filename))
            .OrderBy(static f => f.LastModifiedUtc)
            .ThenBy(static f => f.Filename, StringComparer.Ordinal)
            .ToList();

        long total = 0;
        foreach (ArchivedAudioFileInfo entry in sorted)
        {
            total += Math.Max(0L, entry.SizeBytes);
        }

        if (total <= maxBytes)
        {
            return [];
        }

        List<string> evicted = [];
        foreach (ArchivedAudioFileInfo entry in sorted)
        {
            if (total <= maxBytes)
            {
                break;
            }

            if (protectedNames is not null && protectedNames.Contains(entry.Filename))
            {
                continue;
            }

            total -= Math.Max(0L, entry.SizeBytes);
            evicted.Add(entry.Filename);
        }

        return evicted;
    }

    private static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return DefaultExtension;
        }

        string trimmed = extension.Trim();
        if (trimmed.Contains('/', StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains("..", StringComparison.Ordinal))
        {
            return DefaultExtension;
        }

        return trimmed[0] == '.' ? trimmed : "." + trimmed;
    }
}

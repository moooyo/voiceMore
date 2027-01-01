using System.Text;
using System.Text.Json;
using VoiceMore.Core.Models;

namespace VoiceMore.Core.Storage;

/// <summary>
/// Persists <see cref="AppSettings"/> as JSON at <c>%LOCALAPPDATA%\VoiceMore\settings.json</c>
/// (or a custom path in tests) with fault-tolerant per-field recovery and atomic temp-file writes.
/// </summary>
public sealed class SettingsStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonDocumentOptions ResilientParseOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private AppSettings? _cached;

    public string FilePath { get; }

    /// <summary>Fired after settings are saved to disk.</summary>
    public event Action<AppSettings>? SettingsChanged;

    public static string GetDefaultSettingsPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VoiceMore", "settings.json");
    }

    public SettingsStore()
        : this(GetDefaultSettingsPath())
    {
    }

    public SettingsStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
    }

    /// <summary>Returns the cached settings instance, loading from disk on first access.</summary>
    public AppSettings Current
    {
        get
        {
            _gate.Wait();
            try
            {
                if (_cached is not null)
                {
                    return _cached;
                }

                (AppSettings loaded, bool loadedCleanly) = TryLoadFromDiskLocked();
                if (loadedCleanly)
                {
                    _cached = loaded;
                }

                return loaded;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public AppSettings Load()
    {
        _gate.Wait();
        try
        {
            (AppSettings loaded, bool loadedCleanly) = TryLoadFromDiskLocked();
            if (loadedCleanly)
            {
                _cached = loaded;
            }

            return loaded;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            (AppSettings loaded, bool loadedCleanly) = await TryLoadFromDiskLockedAsync(cancellationToken)
                .ConfigureAwait(false);
            if (loadedCleanly)
            {
                _cached = loaded;
            }

            return loaded;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _gate.Wait();
        try
        {
            WriteAtomicallyLocked(settings);
            _cached = settings;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(settings);
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicallyLockedAsync(settings, cancellationToken).ConfigureAwait(false);
            _cached = settings;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(settings);
    }

    /// <summary>
    /// Atomically reads, transforms, and persists settings in a single serialized operation.
    /// </summary>
    public AppSettings Update(Func<AppSettings, AppSettings> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);

        AppSettings updated;
        _gate.Wait();
        try
        {
            AppSettings current = _cached ?? LoadStrictForUpdateLocked();
            updated = transform(current) ?? throw new InvalidOperationException("Settings transform returned null.");
            WriteAtomicallyLocked(updated);
            _cached = updated;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// Asynchronously reads, transforms, and persists settings in a single serialized operation.
    /// </summary>
    public async Task<AppSettings> UpdateAsync(
        Func<AppSettings, AppSettings> transform,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transform);

        AppSettings updated;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AppSettings current = _cached ?? await LoadStrictForUpdateLockedAsync(cancellationToken).ConfigureAwait(false);
            updated = transform(current) ?? throw new InvalidOperationException("Settings transform returned null.");
            await WriteAtomicallyLockedAsync(updated, cancellationToken).ConfigureAwait(false);
            _cached = updated;
        }
        finally
        {
            _gate.Release();
        }

        SettingsChanged?.Invoke(updated);
        return updated;
    }

    /// <summary>
    /// Parses settings JSON with fault-tolerant per-field fallback: missing or malformed
    /// individual properties fall back to defaults without discarding valid properties.
    /// Also tolerates UTF-8 BOM, JSON comments, and trailing commas.
    /// </summary>
    public static AppSettings ParseResilient(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppSettings();
        }

        string cleaned = json.TrimStart('\uFEFF');
        try
        {
            using JsonDocument doc = JsonDocument.Parse(cleaned, ResilientParseOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AppSettings();
            }

            // Re-emit strict RFC 8259 JSON via Utf8JsonWriter so comments and trailing commas are stripped
            // before AppSettings.DeserializeResilient applies canonical per-field recovery across all keys.
            using MemoryStream ms = new();
            using (Utf8JsonWriter writer = new(ms))
            {
                doc.RootElement.WriteTo(writer);
            }

            string canonicalJson = Encoding.UTF8.GetString(ms.ToArray());
            return AppSettings.DeserializeResilient(canonicalJson);
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }

    private const int MaxReadAttempts = 3;
    private const int ReadRetryDelayMs = 15;

    private AppSettings LoadStrictForUpdateLocked()
    {
        if (!File.Exists(FilePath))
        {
            return new AppSettings();
        }

        string json = ReadSharedTextWithRetry();
        return ParseResilient(json);
    }

    private async Task<AppSettings> LoadStrictForUpdateLockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return new AppSettings();
        }

        string json = await ReadSharedTextWithRetryAsync(cancellationToken).ConfigureAwait(false);
        return ParseResilient(json);
    }

    private (AppSettings Settings, bool LoadedCleanly) TryLoadFromDiskLocked()
    {
        if (!File.Exists(FilePath))
        {
            return (new AppSettings(), true);
        }

        try
        {
            string json = ReadSharedTextWithRetry();
            return (ParseResilient(json), true);
        }
        catch (IOException)
        {
            // Do NOT cache defaults on transient file lock; next access will retry reading disk.
            return (new AppSettings(), false);
        }
        catch (UnauthorizedAccessException)
        {
            return (new AppSettings(), false);
        }
    }

    private async Task<(AppSettings Settings, bool LoadedCleanly)> TryLoadFromDiskLockedAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath))
        {
            return (new AppSettings(), true);
        }

        try
        {
            string json = await ReadSharedTextWithRetryAsync(cancellationToken).ConfigureAwait(false);
            return (ParseResilient(json), true);
        }
        catch (IOException)
        {
            return (new AppSettings(), false);
        }
        catch (UnauthorizedAccessException)
        {
            return (new AppSettings(), false);
        }
    }

    private string ReadSharedTextWithRetry()
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using FileStream stream = new(
                    FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (attempt < MaxReadAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(ReadRetryDelayMs * attempt);
            }
        }
    }

    private async Task<string> ReadSharedTextWithRetryAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using FileStream stream = new(
                    FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096,
                    FileOptions.Asynchronous);
                using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxReadAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(ReadRetryDelayMs * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void WriteAtomicallyLocked(AppSettings settings)
    {
        string directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException($"Cannot determine directory for settings path '{FilePath}'.");
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory, $"{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        string json = settings.ToJson();

        try
        {
            using (FileStream stream = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
            using (StreamWriter writer = new(stream, Utf8NoBom))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    private async Task WriteAtomicallyLockedAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        string directory = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException($"Cannot determine directory for settings path '{FilePath}'.");
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory, $"{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
        byte[] bytes = Utf8NoBom.GetBytes(settings.ToJson());

        try
        {
            await using (FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch
        {
            TryDeleteTempFile(tempPath);
            throw;
        }
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (IOException)
        {
            // Ignore cleanup failure for transient temp file.
        }
        catch (UnauthorizedAccessException)
        {
            // Ignore cleanup failure for transient temp file.
        }
    }
}

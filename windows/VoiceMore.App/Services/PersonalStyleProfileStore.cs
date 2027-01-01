using System.Text;
using System.Text.Json;
using VoiceMore.Core.Models;

namespace VoiceMore.App.Services;

/// <summary>
/// Persists <see cref="PersonalStyleProfile"/> atomically under
/// <c>%LOCALAPPDATA%\VoiceMore\style_profile.json</c>.
/// </summary>
public sealed class PersonalStyleProfileStore
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _lock = new();

    public string FilePath { get; }

    public static string GetDefaultPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "VoiceMore", "style_profile.json");
    }

    public PersonalStyleProfileStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultPath()
            : Path.GetFullPath(filePath);
    }

    public PersonalStyleProfile Load()
    {
        lock (_lock)
        {
            if (!File.Exists(FilePath))
            {
                return new PersonalStyleProfile();
            }

            try
            {
                string json = File.ReadAllText(FilePath, Encoding.UTF8);
                return JsonSerializer.Deserialize<PersonalStyleProfile>(json, JsonOptions)
                    ?? new PersonalStyleProfile();
            }
            catch
            {
                return new PersonalStyleProfile();
            }
        }
    }

    public void Save(PersonalStyleProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        lock (_lock)
        {
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string tempPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";
                string json = JsonSerializer.Serialize(profile, JsonOptions);
                File.WriteAllText(tempPath, json, Utf8NoBom);
                File.Move(tempPath, FilePath, overwrite: true);
            }
            catch
            {
                // Best-effort persistence for derived style profile.
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                }
            }
            catch
            {
                // Ignore delete errors on reset.
            }
        }
    }
}

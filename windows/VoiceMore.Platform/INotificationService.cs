namespace VoiceMore.Platform;

/// <summary>
/// Abstraction for desktop toast/app notifications so <c>VoiceMore.Platform</c> remains free of
/// Windows App SDK runtime bootstrap dependencies in headless tests while <c>VoiceMore.App</c>
/// supplies a WinAppSDK <c>AppNotificationManager</c>-backed implementation.
/// </summary>
public interface INotificationService
{
    /// <summary>Displays a system notification with the given title, body, and optional deduplication tag.</summary>
    void ShowNotification(string title, string body, string? tag = null);

    /// <summary>Displays the background model-ready notification.</summary>
    void ShowModelReadyNotification(string title, string body) =>
        ShowNotification(title, body, "model-ready");
}

/// <summary>
/// No-op <see cref="INotificationService"/> fallback used in headless tests or when no UI host is attached.
/// </summary>
public sealed class NullNotificationService : INotificationService
{
    public static NullNotificationService Instance { get; } = new();

    private NullNotificationService()
    {
    }

    public void ShowNotification(string title, string body, string? tag = null)
    {
    }
}

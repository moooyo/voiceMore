using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using VoiceMore.Platform;

namespace VoiceMore.App.Services;

/// <summary>
/// Windows App SDK <see cref="AppNotificationManager"/>-backed implementation of
/// <see cref="INotificationService"/> used for the background model-download completion notification
/// (main-window.md Section 5). Safely degrades to a no-op if unpackaged registration is unavailable.
/// </summary>
public sealed class WinAppNotificationService : INotificationService, IDisposable
{
    public const string ModelReadyTag = "model-ready";
    public const string NotificationGroup = "voicemore";

    private readonly object _lock = new();
    private bool _registered;
    private bool _disposed;

    public event Action? NotificationActivated;

    public void Initialize()
    {
        lock (_lock)
        {
            if (_registered || _disposed)
            {
                return;
            }

            try
            {
                AppNotificationManager manager = AppNotificationManager.Default;
                manager.NotificationInvoked += HandleNotificationInvoked;
                manager.Register();
                _registered = true;
            }
            catch
            {
                // Unpackaged environments without notification registration permission degrade silently.
                _registered = false;
            }
        }
    }

    public void ShowNotification(string title, string body, string? tag = null)
    {
        if (_disposed)
        {
            return;
        }

        if (!_registered)
        {
            Initialize();
        }

        if (!_registered)
        {
            return;
        }

        try
        {
            AppNotificationBuilder builder = new AppNotificationBuilder()
                .AddText(title)
                .AddText(body)
                .SetTag(string.IsNullOrWhiteSpace(tag) ? ModelReadyTag : tag)
                .SetGroup(NotificationGroup);

            AppNotification notification = builder.BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch
        {
            // Never crash dictation or downloads if Windows notifications fail.
        }
    }

    /// <summary>
    /// Dismisses the model-ready system notification immediately when the user presses the dictation key.
    /// </summary>
    public void DismissModelReadyNotification()
    {
        if (!_registered || _disposed)
        {
            return;
        }

        try
        {
            _ = AppNotificationManager.Default.RemoveByTagAndGroupAsync(ModelReadyTag, NotificationGroup);
        }
        catch
        {
            // Best-effort dismissal.
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_registered)
            {
                try
                {
                    AppNotificationManager manager = AppNotificationManager.Default;
                    manager.NotificationInvoked -= HandleNotificationInvoked;
                    manager.Unregister();
                }
                catch
                {
                    // Ignore shutdown unregister failures.
                }

                _registered = false;
            }
        }
    }

    private void HandleNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            NotificationActivated?.Invoke();
        }
        catch
        {
            // Keep notification callback resilient.
        }
    }
}

using Microsoft.UI.Xaml;
using VoiceMore.Core.Models;
using VoiceMore.Platform.Interop;

namespace VoiceMore.App.Services;

/// <summary>
/// Host contract for the standalone 680x560 first-run Onboarding window
/// (implemented by <see cref="VoiceMore.App.Views.OnboardingWindowHost"/>).
/// </summary>
public interface IOnboardingWindowHost : IDisposable
{
    bool IsOpen { get; }
    bool IsForeground { get; }
    event Action? Closed;

    void ShowOrFocus(bool skipCompletedModelStep = false);
    void Close();
    void CloseForShutdown();
    void ApplyTheme(ElementTheme theme);
}

/// <summary>
/// Host contract for the 360px Acrylic system tray popover panel
/// (implemented by <see cref="VoiceMore.App.Views.TrayPanelWindow"/>).
/// </summary>
public interface ITrayPanelHost : IDisposable
{
    bool IsOpen { get; }

    void Toggle(Win32Native.RECT? anchorRect = null);
    void Hide();
    void ApplyTheme(ElementTheme theme);
}

/// <summary>
/// Host contract for the Acrylic tray right-click context menu
/// (implemented by <see cref="VoiceMore.App.Views.TrayContextMenuWindow"/>).
/// </summary>
public interface ITrayContextMenuHost : IDisposable
{
    void Show(Win32Native.RECT? anchorRect = null);
    void Hide();
    void ApplyTheme(ElementTheme theme);
}

/// <summary>
/// Host contract for the non-activating top-most Direct2D VoiceBar overlay window
/// (implemented by <see cref="VoiceMore.App.VoiceBar.VoiceBarWindow"/>).
/// </summary>
public interface IVoiceBarHost : IDisposable
{
    bool IsVisible { get; }

    void UpdateState(VoiceBarState state);
    void Hide();
    void ApplyTheme(ElementTheme theme);
}

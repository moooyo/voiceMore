using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using VoiceMore.App.Helpers;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;
using Windows.UI.ViewManagement;
using WinRT.Interop;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace VoiceMore.App.Views;

public enum OnboardingStep
{
    Perm,
    Model,
    Mic,
    Keys,
    Play,
}

public enum OnboardingKeyTestState
{
    Wait,
    Ok,
    Alt,
    Own,
}

public enum OnboardingPracticePhase
{
    Idle,
    Rec,
    Asr,
    Polish,
    Done,
}

/// <summary>
/// Host wrapper implementing <see cref="IOnboardingWindowHost"/> so <see cref="OnboardingWindow"/>
/// can be closed and cleanly re-opened on demand from Settings or the system tray menu.
/// </summary>
public sealed class OnboardingWindowHost : IOnboardingWindowHost
{
    private readonly AppViewModel _viewModel;
    private OnboardingWindow? _window;
    private ElementTheme _theme = ElementTheme.Default;
    private bool _disposed;

    public bool IsOpen => _window is not null;
    public bool IsForeground => _window is { IsForeground: true };
    public OnboardingWindow? CurrentWindow => _window;

    public event Action? Closed;

    public OnboardingWindowHost(AppViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;
    }

    public void ShowOrFocus(bool skipCompletedModelStep = false)
    {
        if (_disposed || App.Current.LaunchOptions.IsUiWalkthrough)
        {
            return;
        }

        if (_window is not null)
        {
            _window.AppWindow.Show();
            _window.Activate();
            return;
        }

        _window = new OnboardingWindow(_viewModel, skipCompletedModelStep);
        _window.ApplyTheme(_theme);
        _window.Closed += HandleWindowClosed;
        _window.Activate();
    }

    public void Close()
    {
        OnboardingWindow? win = _window;
        if (win is not null)
        {
            win.Close();
        }
    }

    public void CloseForShutdown()
    {
        OnboardingWindow? win = _window;
        if (win is not null)
        {
            win.CloseForShutdown();
        }
    }

    public void ApplyTheme(ElementTheme theme)
    {
        _theme = theme;
        _window?.ApplyTheme(theme);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Close();
    }

    private void HandleWindowClosed(object sender, WindowEventArgs args)
    {
        if (_window is not null)
        {
            _window.Closed -= HandleWindowClosed;
            _window = null;
        }

        Closed?.Invoke();
    }
}

/// <summary>
/// Standalone fixed 680x560 Mica first-run Onboarding wizard covering:
/// Step 1 (Welcome &amp; Preparation), Step 2 (Download Models — skipped when already ready),
/// Step 3 (Microphone Check), Step 4 (Remember Hotkey + pure hardware Right Fn verification),
/// and Step 5 (Practice Sandbox — never saved to history).
/// </summary>
public sealed partial class OnboardingWindow : Window
{
    public const int WindowWidthDip = 680;
    public const int WindowHeightDip = 560;
    private const int MicWaveformBarCount = 31;
    private const string InstallCommandsText = "winget install llama.cpp\nllama service start";

    private static readonly (string FullAsr, double FullAsrGB, string FullLlm, double FullLlmGB,
        string LiteAsr, double LiteAsrGB, string LiteLlm, double LiteLlmGB) PackSpecs = (
        "Qwen3-ASR-1.7B-Q8_0", 2.5,
        "Qwen3.5-4B-Q4_K_M", 2.8,
        "Qwen3-ASR-0.6B-Q8_0", 0.9,
        "Qwen3.5-2B-Q4_K_M", 1.3);

    private readonly AppViewModel _viewModel;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiDispatcher;
    private readonly nint _hwnd;
    private readonly List<Border> _micBars = [];
    private readonly DispatcherQueueTimer _micWaveTimer;
    private readonly DispatcherQueueTimer _copyResetTimer;
    private readonly DispatcherQueueTimer _caretTimer;
    private readonly DispatcherQueueTimer _flashTimer;

    private bool _includeModelStep;
    private OnboardingStep _currentStep = OnboardingStep.Perm;
    private bool _isForeground = true;
    private bool _serverConnectFailed;
    private bool _commandsCopied;
    private bool _syncingControls;
    private bool _ownsStep3MicMonitor;
    private readonly AccessibilitySettings _accessibilitySettings = new();
    private bool _isClosed;
    private bool _closingForAppExit;
    private bool _isWalkthroughStepActive;
    private bool _suspendedHotkeyMonitor;
    private bool _previousHotkeySuspended;
    private double _micWavePhase;
    private bool _caretVisible = true;
    private double _flashOpacity;

    // Step 4 state
    private OnboardingKeyTestState? _keyTestOverride;
    private OnboardingKeyTestState _keyTestState = OnboardingKeyTestState.Wait;

    // Step 5 practice sandbox state (strictly isolated from SQLite history & clipboard!)
    private OnboardingPracticePhase _practicePhase = OnboardingPracticePhase.Idle;
    private bool _practiceButtonHeld;
    private string _practiceRawText = string.Empty;
    private string _practiceFinalText = string.Empty;
    private OnboardingStep? _blockedJumpTarget;
    private CancellationTokenSource? _practiceCts;

    public bool IsForeground => _isForeground;
    public OnboardingStep CurrentStep => _currentStep;
    public nint WindowHandle => _hwnd;
    public FrameworkElement VisualRoot => RootGrid;
    public int ActiveStepCount => GetStepSequence().Count;
    public bool IncludesModelStep => _includeModelStep;
    public bool IsNextButtonEnabled => NextButton.IsEnabled;
    public string NextButtonLabel => NextButton.Content?.ToString() ?? string.Empty;
    public bool IsPermOfflineBannerVisible => PermOfflineInfoBar.Visibility == Visibility.Visible;
    public string ModelStartDownloadLabel => ModelStartDownloadText.Text;
    public bool IsModelProgressVisible => ModelProgressRow.Visibility == Visibility.Visible;
    public double ModelDownloadProgressValue => ModelDownloadProgressBar.Value;
    public bool IsModelWarningVisible => ModelWarningInfoBar.Visibility == Visibility.Visible;
    public string ModelWarningActionLabel => ModelWarningActionButton.Content?.ToString() ?? string.Empty;
    public int MicBarCount => _micBars.Count;
    public string KeysTestTitle => KeysTestTitleText.Text;
    public string PlayTipLabel => PlayTipText.Text;
    public bool IsPlayHotkeyButtonEnabled => PlayHotkeyButton.IsEnabled;

    public void SetModelPackForWalkthrough(ModelPackKind pack)
    {
        ModelPackSegmented.SelectedIndex = pack == ModelPackKind.Lite ? 1 : 0;
    }

    public void TriggerKeysTestActionForWalkthrough()
    {
        OnKeysTestActionClick(KeysTestActionButton, new RoutedEventArgs());
    }

    public OnboardingWindow(AppViewModel viewModel, bool skipCompletedModelStep = false)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        _viewModel = viewModel;

        _syncingControls = true;
        try
        {
            InitializeComponent();
        }
        finally
        {
            _syncingControls = false;
        }

        SystemBackdrop = new MicaBackdrop();
        _uiDispatcher = DispatcherQueue;
        _hwnd = WindowNative.GetWindowHandle(this);

        _includeModelStep = !skipCompletedModelStep && _viewModel.ModelDownloadState != ModelCollectionState.Ready;
        _keyTestState = ResolveNaturalKeyTestState();

        ConfigureWindowChrome();
        LoadStaticAssets();
        BuildMicWaveformBars();

        _micWaveTimer = DispatcherQueue.CreateTimer();
        _micWaveTimer.Interval = TimeSpan.FromMilliseconds(33);
        _micWaveTimer.Tick += OnMicWaveTimerTick;

        _copyResetTimer = DispatcherQueue.CreateTimer();
        _copyResetTimer.Interval = TimeSpan.FromMilliseconds(1400);
        _copyResetTimer.IsRepeating = false;
        _copyResetTimer.Tick += (_, _) =>
        {
            _commandsCopied = false;
            PermCopyCommandsButton.Content = "复制命令";
        };

        _caretTimer = DispatcherQueue.CreateTimer();
        _caretTimer.Interval = TimeSpan.FromMilliseconds(530);
        _caretTimer.Tick += (_, _) =>
        {
            _caretVisible = !_caretVisible;
            PlayBlinkingCaret.Opacity = _caretVisible ? 1.0 : 0.0;
        };

        _flashTimer = DispatcherQueue.CreateTimer();
        _flashTimer.Interval = TimeSpan.FromMilliseconds(30);
        _flashTimer.Tick += OnFlashTimerTick;

        PermServerUrlBox.Text = _viewModel.Settings.LlamaBaseURL;

        _viewModel.PropertyChanged += HandleViewModelPropertyChanged;
        _viewModel.HotkeyMonitor.RightFnReceived += HandleMonitorRightFnReceived;
        _viewModel.HotkeyMonitor.RawKeyCaptured += HandleMonitorRawKeyCaptured;

        // ButtonBase marks left-button PointerPressed/Released as Handled before regular XAML
        // handlers execute, so register with handledEventsToo: true for hold-to-talk practice.
        PlayHotkeyButton.AddHandler(
            UIElement.PointerPressedEvent,
            new PointerEventHandler(OnPlayButtonPointerPressed),
            handledEventsToo: true);
        PlayHotkeyButton.AddHandler(
            UIElement.PointerReleasedEvent,
            new PointerEventHandler(OnPlayButtonPointerReleased),
            handledEventsToo: true);
        PlayHotkeyButton.AddHandler(
            UIElement.PointerCanceledEvent,
            new PointerEventHandler(OnPlayButtonPointerReleased),
            handledEventsToo: true);

        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
        RootGrid.ActualThemeChanged += (_, _) =>
        {
            UpdateTitleBarCaptionColors(RootGrid.RequestedTheme);
            RenderCurrentStep();
        };

        RenderCurrentStep();
    }

    public void CloseForShutdown()
    {
        _closingForAppExit = true;
        Close();
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        UpdateTitleBarCaptionColors(theme);
        RenderCurrentStep();
    }

    /// <summary>
    /// Deterministic walkthrough helper allowing automated off-screen screenshot verification
    /// to jump directly to any Onboarding step and sub-state cleanly.
    /// </summary>
    public void SetWalkthroughStep(
        OnboardingStep step,
        bool? includeModelStep = null,
        OnboardingKeyTestState? keyTestStateOverride = null,
        OnboardingPracticePhase? practicePhaseOverride = null,
        string? practiceRawText = null,
        string? practiceFinalText = null,
        bool? serverConnectFailed = null)
    {
        _isWalkthroughStepActive = true;
        if (includeModelStep.HasValue)
        {
            _includeModelStep = includeModelStep.Value;
        }
        else if (step == OnboardingStep.Model)
        {
            _includeModelStep = true;
        }

        if (serverConnectFailed.HasValue)
        {
            _serverConnectFailed = serverConnectFailed.Value;
        }

        _keyTestOverride = keyTestStateOverride;
        if (keyTestStateOverride.HasValue)
        {
            _keyTestState = keyTestStateOverride.Value;
        }
        else
        {
            _keyTestState = ResolveNaturalKeyTestState();
        }

        if (practicePhaseOverride.HasValue)
        {
            _practicePhase = practicePhaseOverride.Value;
            _practiceRawText = practiceRawText ?? "嗯，明天周三，哦不对，周四下午三点我们同步一下新功能";
            _practiceFinalText = practiceFinalText ?? "周四下午三点，我们同步一下新功能。";
        }

        NavigateToStep(step, isWalkthrough: true);
    }

    public void SetWalkthroughStep(
        string stepId,
        bool? includeModelStep = null,
        OnboardingKeyTestState? keyTestStateOverride = null,
        OnboardingPracticePhase? practicePhaseOverride = null,
        string? practiceRawText = null,
        string? practiceFinalText = null,
        bool? serverConnectFailed = null)
    {
        OnboardingStep parsed = stepId?.Trim().ToLowerInvariant() switch
        {
            "model" => OnboardingStep.Model,
            "mic" => OnboardingStep.Mic,
            "keys" => OnboardingStep.Keys,
            "play" => OnboardingStep.Play,
            _ => OnboardingStep.Perm,
        };

        SetWalkthroughStep(
            parsed,
            includeModelStep,
            keyTestStateOverride,
            practicePhaseOverride,
            practiceRawText,
            practiceFinalText,
            serverConnectFailed);
    }

    #region Window Chrome & Sizing

    private void ConfigureWindowChrome()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);

        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        titleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
            presenter.IsResizable = false;
        }

        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            AppWindow.SetIcon(icoPath);
        }

        if (!App.Current.LaunchOptions.IsUiWalkthrough)
        {
            uint dpi = GetDpiForWindow(_hwnd);
            double scale = dpi > 0 ? dpi / 96.0 : 1.0;
            int widthPx = (int)Math.Round(WindowWidthDip * scale);
            int heightPx = (int)Math.Round(WindowHeightDip * scale);
            AppWindow.Resize(new SizeInt32(widthPx, heightPx));

            DisplayArea displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            RectInt32 workArea = displayArea.WorkArea;
            int x = workArea.X + Math.Max(0, (workArea.Width - widthPx) / 2);
            int y = workArea.Y + Math.Max(0, (workArea.Height - heightPx) / 2);
            AppWindow.Move(new PointInt32(x, y));
        }
    }

    private void LoadStaticAssets()
    {
        string smallIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon-small.png");
        if (File.Exists(smallIconPath))
        {
            TitleAppIcon.Source = new BitmapImage(new Uri(smallIconPath));
        }

        string largeIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon-large.png");
        if (File.Exists(largeIconPath))
        {
            WelcomeLargeIcon.Source = new BitmapImage(new Uri(largeIconPath));
        }
    }

    private void UpdateTitleBarCaptionColors(ElementTheme theme)
    {
        AppWindowTitleBar titleBar = AppWindow.TitleBar;
        if (_accessibilitySettings.HighContrast)
        {
            titleBar.ButtonForegroundColor = null;
            titleBar.ButtonInactiveForegroundColor = null;
            titleBar.ButtonHoverForegroundColor = null;
            titleBar.ButtonHoverBackgroundColor = null;
            titleBar.ButtonPressedForegroundColor = null;
            titleBar.ButtonPressedBackgroundColor = null;
            return;
        }

        bool isDark = theme switch
        {
            ElementTheme.Dark => true,
            ElementTheme.Light => false,
            _ => RootGrid.ActualTheme == ElementTheme.Dark,
        };

        titleBar.ButtonForegroundColor = isDark
            ? Color.FromArgb(255, 255, 255, 255)
            : Color.FromArgb(230, 0, 0, 0);
        titleBar.ButtonInactiveForegroundColor = isDark
            ? Color.FromArgb(140, 255, 255, 255)
            : Color.FromArgb(140, 0, 0, 0);
        titleBar.ButtonHoverForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonHoverBackgroundColor = isDark
            ? Color.FromArgb(18, 255, 255, 255)
            : Color.FromArgb(12, 0, 0, 0);
        titleBar.ButtonPressedForegroundColor = titleBar.ButtonForegroundColor;
        titleBar.ButtonPressedBackgroundColor = isDark
            ? Color.FromArgb(10, 255, 255, 255)
            : Color.FromArgb(8, 0, 0, 0);
    }

    #endregion

    #region Step Navigation & Lifecycle

    private IReadOnlyList<OnboardingStep> GetStepSequence() => _includeModelStep
        ? [OnboardingStep.Perm, OnboardingStep.Model, OnboardingStep.Mic, OnboardingStep.Keys, OnboardingStep.Play]
        : [OnboardingStep.Perm, OnboardingStep.Mic, OnboardingStep.Keys, OnboardingStep.Play];

    private void NavigateToStep(OnboardingStep targetStep, bool isWalkthrough = false)
    {
        _isWalkthroughStepActive = isWalkthrough;
        if (_currentStep == OnboardingStep.Mic && targetStep != OnboardingStep.Mic)
        {
            StopStep3MicCapture();
        }

        if (_currentStep == OnboardingStep.Play && targetStep != OnboardingStep.Play)
        {
            CancelPracticeRecording();
        }

        _currentStep = targetStep;

        // Suspend global dictation hotkey triggers while on Step 4 (key verification) or Step 5 (sandbox)
        // so physical hotkey presses never trigger normal background dictation.
        bool shouldSuspendGlobalHotkeys = !isWalkthrough
            && _isForeground
            && targetStep is OnboardingStep.Keys or OnboardingStep.Play;
        SetGlobalHotkeySuspension(shouldSuspendGlobalHotkeys);

        if (targetStep == OnboardingStep.Mic)
        {
            if (isWalkthrough)
            {
                _micWaveTimer.Stop();
                UpdateMicWaveformVisuals(deterministicWalkthrough: true);
            }
            else
            {
                _ = StartStep3MicCaptureIfAllowedAsync();
            }
        }
        else
        {
            _micWaveTimer.Stop();
        }

        if (targetStep == OnboardingStep.Keys && !_keyTestOverride.HasValue)
        {
            _keyTestState = ResolveNaturalKeyTestState();
        }

        RenderCurrentStep();
    }

    private void SetGlobalHotkeySuspension(bool suspend)
    {
        if (suspend && !_suspendedHotkeyMonitor)
        {
            _previousHotkeySuspended = _viewModel.HotkeyMonitor.IsSuspended;
            _viewModel.HotkeyMonitor.IsSuspended = true;
            _suspendedHotkeyMonitor = true;
        }
        else if (!suspend && _suspendedHotkeyMonitor)
        {
            _viewModel.HotkeyMonitor.IsSuspended = _previousHotkeySuspended;
            _suspendedHotkeyMonitor = false;
        }
    }

    private void CompleteOnboardingAndClose()
    {
        PersistSelectedPackModelsIfNeeded();
        if (!_viewModel.Settings.HasCompletedOnboarding)
        {
            _viewModel.UpdateSettings(static s => s with { HasCompletedOnboarding = true });
        }

        Close();
    }

    private void PersistSelectedPackModelsIfNeeded()
    {
        if (!_includeModelStep)
        {
            return;
        }

        ModelPackKind pack = _viewModel.SelectedModelPack;
        string targetAsr = pack == ModelPackKind.Lite ? PackSpecs.LiteAsr : PackSpecs.FullAsr;
        string targetLlm = pack == ModelPackKind.Lite ? PackSpecs.LiteLlm : PackSpecs.FullLlm;

        bool isDefaultPair = string.Equals(_viewModel.Settings.AsrModelID, PackSpecs.FullAsr, StringComparison.OrdinalIgnoreCase)
            || string.Equals(_viewModel.Settings.AsrModelID, PackSpecs.LiteAsr, StringComparison.OrdinalIgnoreCase);

        if (isDefaultPair
            && (!string.Equals(_viewModel.Settings.AsrModelID, targetAsr, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_viewModel.Settings.LlmModelID, targetLlm, StringComparison.OrdinalIgnoreCase)))
        {
            _viewModel.UpdateSettings(s => s with
            {
                AsrModelID = targetAsr,
                LlmModelID = targetLlm,
            });
        }
    }

    #endregion

    #region Render All 5 Steps & Footer

    private void RenderCurrentStep()
    {
        StepPermPanel.Visibility = _currentStep == OnboardingStep.Perm ? Visibility.Visible : Visibility.Collapsed;
        StepModelPanel.Visibility = _currentStep == OnboardingStep.Model ? Visibility.Visible : Visibility.Collapsed;
        StepMicPanel.Visibility = _currentStep == OnboardingStep.Mic ? Visibility.Visible : Visibility.Collapsed;
        StepKeysPanel.Visibility = _currentStep == OnboardingStep.Keys ? Visibility.Visible : Visibility.Collapsed;
        StepPlayPanel.Visibility = _currentStep == OnboardingStep.Play ? Visibility.Visible : Visibility.Collapsed;

        switch (_currentStep)
        {
            case OnboardingStep.Perm:
                RenderStep1Perm();
                break;
            case OnboardingStep.Model:
                RenderStep2Model();
                break;
            case OnboardingStep.Mic:
                RenderStep3Mic();
                break;
            case OnboardingStep.Keys:
                RenderStep4Keys();
                break;
            case OnboardingStep.Play:
                RenderStep5Play();
                break;
        }

        RenderFooter();
    }

    private void RenderFooter()
    {
        IReadOnlyList<OnboardingStep> steps = GetStepSequence();
        int idx = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] == _currentStep)
            {
                idx = i;
                break;
            }
        }

        // Progress dots
        StepDotsPanel.Children.Clear();
        Style? activeDotStyle = GetAppStyle("OnboardingStepDotActiveStyle");
        Style? inactiveDotStyle = GetAppStyle("OnboardingStepDotInactiveStyle");
        Brush activeBrush = GetThemeBrush("TextFillColorPrimaryBrush");
        Brush inactiveBrush = GetThemeBrush("ControlStrongFillColorDefaultBrush");

        for (int i = 0; i < steps.Count; i++)
        {
            bool isCurrent = i == idx;
            Style? dotStyle = isCurrent ? activeDotStyle : inactiveDotStyle;
            if (dotStyle is not null)
            {
                StepDotsPanel.Children.Add(new Border { Style = dotStyle });
            }
            else
            {
                double diameter = isCurrent ? 7.0 : 5.0;
                StepDotsPanel.Children.Add(new Border
                {
                    Width = diameter,
                    Height = diameter,
                    CornerRadius = new CornerRadius(diameter / 2.0),
                    Background = isCurrent ? activeBrush : inactiveBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
        }

        AutomationProperties.SetName(StepDotsPanel, $"第 {idx + 1} 步，共 {steps.Count} 步");

        bool isFirst = idx == 0;
        bool isLast = _currentStep == OnboardingStep.Play;

        SkipButton.Visibility = isFirst ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = isFirst ? Visibility.Collapsed : Visibility.Visible;
        NextButton.Content = isLast ? "开始使用" : "下一步";
        NextButton.IsEnabled = true; // Spec §5.1: "下一步" is NEVER disabled.

        // Exact emphasis rule: standard style when (perm && !micOk) || (model && dl != Run && dl != Ready)
        ModelCollectionState dl = _viewModel.ModelDownloadState;
        bool useStandardNext = (_currentStep == OnboardingStep.Perm && !_viewModel.MicGranted)
            || (_currentStep == OnboardingStep.Model && dl != ModelCollectionState.Run && dl != ModelCollectionState.Ready);

        Style? accentStyle = GetAppStyle("AccentButtonStyle");
        Style? defaultStyle = GetAppStyle("DefaultButtonStyle");
        NextButton.Style = useStandardNext ? defaultStyle : accentStyle;
    }

    private void RenderStep1Perm()
    {
        bool serverOn = _viewModel.ServerState == ServerConnectionState.On;
        bool serverBusy = _viewModel.ServerState == ServerConnectionState.Wait;

        PermSubtitleText.Text = serverOn
            ? "说话就能打字，全程在这台电脑上完成"
            : "说话就能打字";

        // Mic row
        bool micOk = _viewModel.MicGranted;
        PermMicGrantedBadge.Visibility = micOk ? Visibility.Visible : Visibility.Collapsed;
        PermMicAllowButton.Visibility = micOk ? Visibility.Collapsed : Visibility.Visible;

        // IME row
        ImeRegistrationState ime = _viewModel.ImeState;
        PermImeCaptionText.Text = ime == ImeRegistrationState.Installed
            ? "已安装，还需要在 Windows 语言设置里添加"
            : "让草稿边说边出现在光标处";

        if (ime == ImeRegistrationState.Enabled)
        {
            PermImeEnabledBadge.Visibility = Visibility.Visible;
            PermImeActionButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PermImeEnabledBadge.Visibility = Visibility.Collapsed;
            PermImeActionButton.Visibility = Visibility.Visible;
            PermImeShieldIcon.Visibility = ime == ImeRegistrationState.None ? Visibility.Visible : Visibility.Collapsed;
            PermImeActionText.Text = ime == ImeRegistrationState.Installed ? "语言设置" : "安装";
        }

        // llama.cpp row
        PermServerCaptionText.Text = serverOn
            ? "识别和润色由它完成"
            : (_serverConnectFailed ? "没有回应，请确认它已启动" : "启动后点“连接”");

        PermServerConnectedBadge.Visibility = serverOn ? Visibility.Visible : Visibility.Collapsed;
        PermServerOfflineControls.Visibility = serverOn ? Visibility.Collapsed : Visibility.Visible;
        PermOfflineInfoBar.Visibility = serverOn ? Visibility.Collapsed : Visibility.Visible;

        PermServerConnectButton.IsEnabled = !serverBusy;
        PermServerConnectButton.Content = serverBusy ? "正在连接…" : "连接";
        PermCopyCommandsButton.Content = _commandsCopied ? "已复制" : "复制命令";
    }

    private void RenderStep2Model()
    {
        ModelCollectionState dl = _viewModel.ModelDownloadState;
        bool serverOn = _viewModel.ServerState == ServerConnectionState.On;
        ModelDownloadSnapshot snap = _viewModel.DownloadSnapshot;
        ModelPackKind pack = dl != ModelCollectionState.None && snap.ActivePack.HasValue
            ? snap.ActivePack.Value
            : _viewModel.SelectedModelPack;

        ModelTitleText.Text = dl switch
        {
            ModelCollectionState.Run => "正在下载模型",
            ModelCollectionState.Stop => "下载已暂停",
            ModelCollectionState.Cut => "下载中断了",
            ModelCollectionState.Ready => "模型准备好了",
            _ => "下载两个模型",
        };

        ModelSubtitleText.Text = dl switch
        {
            ModelCollectionState.Run => "可以先往下走，后台会继续下载",
            ModelCollectionState.Stop => "已下载的部分会保留",
            ModelCollectionState.Cut => "已下载的部分会保留",
            ModelCollectionState.Ready => "之后不联网也能用",
            _ => "保存在这台电脑上，之后不联网也能用",
        };

        // Pack selector visible ONLY in idle state
        ModelPackSelectorRow.Visibility = dl == ModelCollectionState.None ? Visibility.Visible : Visibility.Collapsed;
        _syncingControls = true;
        try
        {
            ModelPackSegmented.SelectedIndex = pack == ModelPackKind.Lite ? 1 : 0;
        }
        finally
        {
            _syncingControls = false;
        }

        ModelPackNoteText.Text = pack == ModelPackKind.Lite
            ? "占用更少，没有独立显卡时选它"
            : "识别和润色更准";

        // Resolve per-row IDs & progress
        string asrId = pack == ModelPackKind.Lite ? PackSpecs.LiteAsr : PackSpecs.FullAsr;
        double asrSize = pack == ModelPackKind.Lite ? PackSpecs.LiteAsrGB : PackSpecs.FullAsrGB;
        string llmId = pack == ModelPackKind.Lite ? PackSpecs.LiteLlm : PackSpecs.FullLlm;
        double llmSize = pack == ModelPackKind.Lite ? PackSpecs.LiteLlmGB : PackSpecs.FullLlmGB;
        double totalGB = asrSize + llmSize;

        ModelDownloadItemProgress? asrItem = snap.Items.FirstOrDefault(static i => i.IsAsr);
        ModelDownloadItemProgress? llmItem = snap.Items.FirstOrDefault(static i => !i.IsAsr);

        double asrGot = asrItem?.DownloadedGB ?? (snap.DownloadedGB > 0 ? Math.Min(asrSize, snap.DownloadedGB * (asrSize / totalGB)) : 0.0);
        double llmGot = llmItem?.DownloadedGB ?? (snap.DownloadedGB > 0 ? Math.Min(llmSize, snap.DownloadedGB * (llmSize / totalGB)) : 0.0);
        bool asrDone = dl == ModelCollectionState.Ready || (dl != ModelCollectionState.None && (asrItem?.IsCompleted == true || asrGot >= asrSize - 0.01));
        bool llmDone = dl == ModelCollectionState.Ready || (dl != ModelCollectionState.None && (llmItem?.IsCompleted == true || llmGot >= llmSize - 0.01));

        ModelAsrIdText.Text = asrId;
        ModelLlmIdText.Text = llmId;

        ModelAsrDoneBadge.Visibility = asrDone ? Visibility.Visible : Visibility.Collapsed;
        ModelAsrSizeText.Visibility = asrDone ? Visibility.Collapsed : Visibility.Visible;
        ModelAsrSizeText.Text = dl == ModelCollectionState.None
            ? string.Create(CultureInfo.InvariantCulture, $"{asrSize:0.0} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{asrGot:0.0} / {asrSize:0.0} GB");

        ModelLlmDoneBadge.Visibility = llmDone ? Visibility.Visible : Visibility.Collapsed;
        ModelLlmSizeText.Visibility = llmDone ? Visibility.Collapsed : Visibility.Visible;
        ModelLlmSizeText.Text = dl == ModelCollectionState.None
            ? string.Create(CultureInfo.InvariantCulture, $"{llmSize:0.0} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{llmGot:0.0} / {llmSize:0.0} GB");

        double sumGot = dl == ModelCollectionState.Ready
            ? totalGB
            : (snap.DownloadedGB > 0 ? Math.Min(totalGB, snap.DownloadedGB) : Math.Min(totalGB, asrGot + llmGot));
        int pct = dl == ModelCollectionState.Ready
            ? 100
            : (snap.Percentage > 0 ? snap.Percentage : (int)Math.Round(sumGot / totalGB * 100.0, MidpointRounding.AwayFromZero));
        int eta = snap.EstimatedMinutesRemaining > 0
            ? snap.EstimatedMinutesRemaining
            : ModelDownloadManager.ComputeEtaMinutes(totalGB, sumGot);
        string gbSummary = string.Create(CultureInfo.InvariantCulture, $"{sumGot:0.0} / {totalGB:0.0} GB");

        // Progress bar row (Run or Stop)
        bool showBar = dl is ModelCollectionState.Run or ModelCollectionState.Stop;
        ModelProgressRow.Visibility = showBar ? Visibility.Visible : Visibility.Collapsed;
        if (showBar)
        {
            ModelDownloadProgressBar.Value = Math.Clamp(pct, 0, 100);
            ModelProgressCaptionText.Text = dl == ModelCollectionState.Run
                ? $"{gbSummary}，还要约 {eta} 分钟"
                : gbSummary;
            ModelPauseResumeButton.Content = dl == ModelCollectionState.Run ? "暂停" : "继续";
        }

        // Warning InfoBar (Cut OR idle with server offline)
        bool showCut = dl == ModelCollectionState.Cut;
        bool showOfflineIdle = dl == ModelCollectionState.None && !serverOn;
        ModelWarningInfoBar.Visibility = (showCut || showOfflineIdle) ? Visibility.Visible : Visibility.Collapsed;
        if (showCut)
        {
            ModelWarningText.Text = $"网络断开了，已下载 {gbSummary}";
            ModelWarningActionButton.Content = "继续下载";
        }
        else if (showOfflineIdle)
        {
            ModelWarningText.Text = "还没连上 llama.cpp，连上后才能下载。";
            ModelWarningActionButton.Content = "去连接";
        }

        // Primary start download button (idle & online)
        ModelStartDownloadButton.Visibility = (dl == ModelCollectionState.None && serverOn)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ModelStartDownloadText.Text = string.Create(CultureInfo.InvariantCulture, $"下载 {totalGB:0.0} GB");
    }

    private void RenderStep3Mic()
    {
        bool micOk = _viewModel.MicGranted;
        MicTitleText.Text = micOk ? "说句话试试" : "先允许使用麦克风";
        MicSubtitleText.Text = micOk ? "看到声波跳动，就说明麦克风没问题" : "允许之后，这里会跟着声音跳动";
        MicDeniedInfoBar.Visibility = micOk ? Visibility.Collapsed : Visibility.Visible;

        // Populate microphone dropdown
        _syncingControls = true;
        try
        {
            MicDeviceComboBox.Items.Clear();
            MicDeviceComboBox.Items.Add(new ComboBoxItem { Content = "跟随系统", Tag = string.Empty });

            int selectedIndex = 0;
            string currentUid = _viewModel.Settings.SelectedMicrophoneUID;
            int idx = 1;
            foreach (AudioInputDevice dev in _viewModel.AudioInputDevices)
            {
                MicDeviceComboBox.Items.Add(new ComboBoxItem { Content = dev.Name, Tag = dev.Uid });
                if (!string.IsNullOrEmpty(currentUid)
                    && string.Equals(dev.Uid, currentUid, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIndex = idx;
                }

                idx++;
            }

            MicDeviceComboBox.SelectedIndex = selectedIndex;

            bool whisper = _viewModel.Settings.EnableWhisperMode;
            MicWhisperToggle.IsOn = whisper;
            MicWhisperStateText.Text = whisper ? "开" : "关";
        }
        finally
        {
            _syncingControls = false;
        }

        if (micOk
            && !_micWaveTimer.IsRunning
            && !_isWalkthroughStepActive
            && !App.Current.LaunchOptions.IsUiWalkthrough
            && !_isClosed)
        {
            _ = StartStep3MicCaptureIfAllowedAsync();
        }

        UpdateMicWaveformVisuals(deterministicWalkthrough: !_micWaveTimer.IsRunning);
    }

    private void BuildMicWaveformBars()
    {
        MicWaveformPanel.Children.Clear();
        _micBars.Clear();

        Brush defaultBrush = GetThemeBrush("ControlStrongFillColorDefaultBrush");
        for (int i = 0; i < MicWaveformBarCount; i++)
        {
            Border bar = new()
            {
                Width = 6,
                Height = 6,
                MinHeight = 6,
                CornerRadius = new CornerRadius(3),
                VerticalAlignment = VerticalAlignment.Center,
                Background = defaultBrush,
            };
            _micBars.Add(bar);
            MicWaveformPanel.Children.Add(bar);
        }
    }

    private void UpdateMicWaveformVisuals(bool deterministicWalkthrough)
    {
        bool micOk = _viewModel.MicGranted;
        bool whisper = _viewModel.Settings.EnableWhisperMode;
        Brush barBrush = GetThemeBrush(micOk ? "AppAccentVisualBrush" : "ControlStrongFillColorDefaultBrush");

        if (!micOk)
        {
            foreach (Border bar in _micBars)
            {
                bar.Height = 6.0;
                bar.Background = barBrush;
            }

            return;
        }

        float liveLevel = _viewModel.CurrentMicLevel;
        double levelBoost = deterministicWalkthrough
            ? 0.85
            : Math.Clamp(0.28 + liveLevel * 1.15, 0.25, 1.15);

        for (int i = 0; i < _micBars.Count; i++)
        {
            double envelope = 1.0 - Math.Abs(i - 15.0) / 17.0;
            double seedHeight = (10.0 + ((i * 41) % 29) * 2.4) * (0.35 + envelope * 0.75) * (whisper ? 1.0 : 0.85);

            double h;
            if (deterministicWalkthrough)
            {
                h = Math.Clamp(Math.Round(seedHeight), 6.0, 92.0);
            }
            else
            {
                double speed = 1.0 / (0.36 + ((i * 37) % 13) / 22.0);
                double phase = ((i * 53) % 19) / 20.0 * Math.PI * 2.0;
                double osc = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(_micWavePhase * speed * 2.6 + phase));
                h = Math.Clamp(Math.Round(seedHeight * osc * levelBoost), 6.0, 92.0);
            }

            _micBars[i].Height = h;
            _micBars[i].Background = barBrush;
        }
    }

    private void RenderStep4Keys()
    {
        AppSettings settings = _viewModel.Settings;
        bool isTap = settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle;
        FnFallbackRecommendation rec = FnFallbackPolicy.GetRecommendation(_viewModel.IsAltGrLayout);

        string hotDisplay = _keyTestOverride switch
        {
            OnboardingKeyTestState.Alt => rec.KeyDisplayName,
            OnboardingKeyTestState.Wait or OnboardingKeyTestState.Ok => "右 Fn",
            _ => settings.PrimaryDictationShortcutDisplay,
        };

        IReadOnlyList<string> dictParts = hotDisplay.Split(" + ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (dictParts.Count == 0) dictParts = ["右 Fn"];

        IReadOnlyList<string> transParts;
        if (_keyTestOverride == OnboardingKeyTestState.Alt)
        {
            transParts = [rec.KeyDisplayName, "Shift"];
        }
        else if (_keyTestOverride is OnboardingKeyTestState.Wait or OnboardingKeyTestState.Ok)
        {
            transParts = ["右 Fn", "Shift"];
        }
        else if (settings.TranslationShortcuts.Count > 0)
        {
            transParts = settings.TranslationShortcuts[0].KeycapParts;
        }
        else
        {
            transParts = [];
        }

        bool tight = dictParts.Count > 1 || transParts.Count > 2;

        List<(IReadOnlyList<string> Keys, string Name, string Caption)> moves =
        [
            (dictParts, "听写", isTap ? "按一下开始，再按结束" : "按住说话，松开上屏"),
        ];

        if (!isTap)
        {
            IReadOnlyList<string> lockKeys = tight
                ? [.. dictParts, "×2"]
                : [hotDisplay, hotDisplay];
            moves.Add((lockKeys, "连续听写", "双击锁定，再按结束"));
        }

        if (transParts.Count > 0)
        {
            moves.Add((transParts, "翻译", "说中文，写出外语"));
        }

        // Rebuild gesture card grid
        KeysGestureGrid.Children.Clear();
        KeysGestureGrid.ColumnDefinitions.Clear();
        Style? cardStyle = GetAppStyle("SurfaceCardStyle");
        Style? captionStyle = GetAppStyle("CaptionTextStyle");

        double keyH = tight ? 32.0 : 40.0;
        double keyMinW = tight ? 30.0 : 56.0;
        double keyFont = tight ? 12.0 : 14.0;
        double keyGap = tight ? 4.0 : 6.0;
        Thickness keyPad = tight ? new Thickness(6, 0, 6, 0) : new Thickness(8, 0, 8, 0);

        for (int col = 0; col < moves.Count; col++)
        {
            KeysGestureGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            (IReadOnlyList<string> keys, string name, string caption) = moves[col];

            StackPanel keycapRow = new()
            {
                Orientation = Orientation.Horizontal,
                Spacing = keyGap,
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            foreach (string part in keys)
            {
                bool isMultiplier = part.StartsWith('×');
                if (isMultiplier)
                {
                    keycapRow.Children.Add(new TextBlock
                    {
                        Text = part,
                        FontSize = keyFont,
                        VerticalAlignment = VerticalAlignment.Center,
                        Padding = new Thickness(2, 0, 2, 0),
                        Foreground = GetThemeBrush("TextFillColorPrimaryBrush"),
                    });
                }
                else
                {
                    Border keycap = new()
                    {
                        Height = keyH,
                        MinWidth = keyMinW,
                        Padding = keyPad,
                        CornerRadius = new CornerRadius(4),
                        Background = GetThemeBrush("ControlFillColorDefaultBrush"),
                        BorderBrush = GetThemeBrush("ControlStrokeColorDefaultBrush"),
                        BorderThickness = new Thickness(1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = part,
                            FontSize = keyFont,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            Foreground = GetThemeBrush("TextFillColorPrimaryBrush"),
                        },
                    };
                    keycapRow.Children.Add(keycap);
                }
            }

            StackPanel labels = new()
            {
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            labels.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 14,
                LineHeight = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = GetThemeBrush("TextFillColorPrimaryBrush"),
            });
            TextBlock capTb = new()
            {
                Text = caption,
                Margin = new Thickness(0, 2, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
            };
            if (captionStyle is not null) capTb.Style = captionStyle;
            labels.Children.Add(capTb);

            StackPanel cardStack = new()
            {
                Spacing = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            cardStack.Children.Add(keycapRow);
            cardStack.Children.Add(labels);

            Border card = new()
            {
                Padding = new Thickness(12, 24, 12, 20),
                Child = cardStack,
            };
            if (cardStyle is not null) card.Style = cardStyle;

            Grid.SetColumn(card, col);
            KeysGestureGrid.Children.Add(card);
        }

        // Render Hotkey Test InfoBar (4 states)
        OnboardingKeyTestState fnState = _keyTestOverride ?? _keyTestState;
        switch (fnState)
        {
            case OnboardingKeyTestState.Ok:
                KeysTestInfoBar.Background = GetThemeBrush("SystemFillColorSuccessBackgroundBrush");
                SetKeysTestIcon(FluentIcons.CheckmarkCircle20Filled, "SystemFillColorSuccessBrush");
                KeysTestTitleText.Text = "收到了";
                KeysTestBodyText.Text = "这把键盘可以用右 Fn。";
                KeysTestActionButton.Visibility = Visibility.Collapsed;
                break;

            case OnboardingKeyTestState.Alt:
                KeysTestInfoBar.Background = GetThemeBrush("SystemFillColorSuccessBackgroundBrush");
                SetKeysTestIcon(FluentIcons.CheckmarkCircle20Filled, "SystemFillColorSuccessBrush");
                KeysTestTitleText.Text = rec.OnboardingSwitchedTitle;
                KeysTestBodyText.Text = "换一把键盘后可以再试右 Fn。";
                KeysTestActionButton.Content = "再试右 Fn";
                KeysTestActionButton.Visibility = Visibility.Visible;
                break;

            case OnboardingKeyTestState.Own:
                KeysTestInfoBar.Background = GetThemeBrush("SystemFillColorAttentionBackgroundBrush");
                SetKeysTestIcon(FluentIcons.Info20Filled, "AccentFillColorDefaultBrush");
                KeysTestTitleText.Text = $"现在用的是 {hotDisplay}";
                KeysTestBodyText.Text = "想换的话，到设置的“快捷键与翻译”里改。";
                KeysTestActionButton.Visibility = Visibility.Collapsed;
                break;

            default: // Wait
                KeysTestInfoBar.Background = GetThemeBrush("SystemFillColorAttentionBackgroundBrush");
                SetKeysTestIcon(FluentIcons.Info20Filled, "AccentFillColorDefaultBrush");
                KeysTestTitleText.Text = "按一下右 Fn 试试";
                KeysTestBodyText.Text = "有些键盘不会把 Fn 告诉 Windows。";
                KeysTestActionButton.Content = rec.OnboardingSwitchButtonLabel;
                KeysTestActionButton.Visibility = Visibility.Visible;
                break;
        }
    }

    private void SetKeysTestIcon(string pathData, string brushKey)
    {
        Microsoft.UI.Xaml.Shapes.Path shape = new()
        {
            Width = 20,
            Height = 20,
            Fill = GetThemeBrush(brushKey),
            Data = FluentIcons.ToGeometry(pathData),
        };
        Canvas canvas = new() { Width = 20, Height = 20 };
        canvas.Children.Add(shape);
        KeysTestIconHost.Child = canvas;
    }

    private OnboardingKeyTestState ResolveNaturalKeyTestState()
    {
        string primary = _viewModel.Settings.PrimaryDictationShortcutDisplay;
        FnFallbackRecommendation rec = FnFallbackPolicy.GetRecommendation(_viewModel.IsAltGrLayout);

        if (string.Equals(primary, "右 Fn", StringComparison.Ordinal))
        {
            return _viewModel.HasReceivedRightFn ? OnboardingKeyTestState.Ok : OnboardingKeyTestState.Wait;
        }

        if (string.Equals(primary, rec.KeyDisplayName, StringComparison.Ordinal))
        {
            return OnboardingKeyTestState.Alt;
        }

        return OnboardingKeyTestState.Own;
    }

    private void RenderStep5Play()
    {
        AppSettings settings = _viewModel.Settings;
        bool isTap = settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle;
        string primaryKey = settings.PrimaryDictationShortcutDisplay;

        PlayHotkeyButton.Content = primaryKey;
        AutomationProperties.SetName(PlayHotkeyButton, isTap ? "开始或结束说话" : "按住说话");

        // Evaluate 4-priority blocked states (spec §5.6)
        string? blockedText = null;
        string? blockedBtn = null;
        _blockedJumpTarget = null;

        if (!_viewModel.MicGranted)
        {
            blockedText = "还没有允许麦克风，按下不会有反应";
            blockedBtn = "去允许";
            _blockedJumpTarget = OnboardingStep.Perm;
        }
        else if (_viewModel.ServerState != ServerConnectionState.On)
        {
            blockedText = "还没连上 llama.cpp";
            blockedBtn = "去连接";
            _blockedJumpTarget = OnboardingStep.Perm;
        }
        else if (_viewModel.ModelDownloadState == ModelCollectionState.Run)
        {
            blockedText = $"模型还在下载，{_viewModel.DownloadPercent}%，下好就能试";
        }
        else if (_viewModel.ModelDownloadState != ModelCollectionState.Ready)
        {
            blockedText = "还没有模型，下载后才能试";
            blockedBtn = "去下载";
            _blockedJumpTarget = OnboardingStep.Model;
        }

        bool isBlocked = blockedText is not null;
        PlayHotkeyButton.IsEnabled = !isBlocked;
        PlayHotkeyButton.Style = _practiceButtonHeld && !isBlocked
            ? GetAppStyle("AccentButtonStyle")
            : GetAppStyle("DefaultButtonStyle");

        if (isBlocked)
        {
            PlayTipText.Text = blockedText!;
            if (!string.IsNullOrEmpty(blockedBtn))
            {
                PlayBlockedJumpButton.Content = blockedBtn;
                PlayBlockedJumpButton.Visibility = Visibility.Visible;
            }
            else
            {
                PlayBlockedJumpButton.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            PlayBlockedJumpButton.Visibility = Visibility.Collapsed;
            PlayTipText.Text = _practicePhase switch
            {
                OnboardingPracticePhase.Rec => isTap ? "说完再按一下" : "说完就松开",
                OnboardingPracticePhase.Asr => "识别中",
                OnboardingPracticePhase.Polish => "润色中",
                OnboardingPracticePhase.Done => "就是这样，在任何应用里都能用",
                _ => isTap ? "按一下开始" : "按住说话",
            };
        }

        // Sandbox text rendering across Idle / Rec / Asr / Polish / Done
        PlayDraftTextBlock.Inlines.Clear();
        if (_practicePhase == OnboardingPracticePhase.Idle)
        {
            PlayPlaceholderText.Visibility = Visibility.Visible;
            PlayLiveDraftHost.Visibility = Visibility.Collapsed;
            PlayBlinkingCaret.Visibility = Visibility.Collapsed;
            _caretTimer.Stop();
            return;
        }

        PlayPlaceholderText.Visibility = Visibility.Collapsed;
        PlayLiveDraftHost.Visibility = Visibility.Visible;

        switch (_practicePhase)
        {
            case OnboardingPracticePhase.Rec:
                PlayDraftTextBlock.Opacity = 1.0;
                PlayDraftTextBlock.Inlines.Add(new Run
                {
                    Text = _practiceRawText,
                    TextDecorations = TextDecorations.Underline,
                });
                PlayBlinkingCaret.Visibility = Visibility.Visible;
                _caretVisible = true;
                PlayBlinkingCaret.Opacity = 1.0;
                if (!_caretTimer.IsRunning) _caretTimer.Start();
                break;

            case OnboardingPracticePhase.Asr:
                PlayDraftTextBlock.Opacity = 0.62;
                PlayDraftTextBlock.Inlines.Add(new Run
                {
                    Text = _practiceRawText,
                    TextDecorations = TextDecorations.Underline,
                });
                PlayBlinkingCaret.Visibility = Visibility.Collapsed;
                _caretTimer.Stop();
                break;

            case OnboardingPracticePhase.Polish:
            {
                PlayDraftTextBlock.Opacity = 1.0;
                PlayBlinkingCaret.Visibility = Visibility.Collapsed;
                _caretTimer.Stop();

                IReadOnlyList<DiffPiece> pieces = TranscriptDiff.Compare(_practiceRawText, _practiceFinalText);
                Brush secondaryBrush = GetThemeBrush("TextFillColorSecondaryBrush");
                Brush accentTextBrush = GetThemeBrush("AccentTextFillColorPrimaryBrush");

                foreach (DiffPiece piece in pieces)
                {
                    Run run = new() { Text = piece.Text };
                    if (piece.Kind == DiffPieceKind.Removed)
                    {
                        run.Foreground = secondaryBrush;
                        run.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else if (piece.Kind == DiffPieceKind.Added)
                    {
                        run.Foreground = accentTextBrush;
                    }
                    else
                    {
                        run.TextDecorations = TextDecorations.Underline;
                    }

                    PlayDraftTextBlock.Inlines.Add(run);
                }

                break;
            }

            case OnboardingPracticePhase.Done:
                PlayDraftTextBlock.Opacity = 1.0;
                PlayDraftTextBlock.Inlines.Add(new Run { Text = _practiceFinalText });
                PlayBlinkingCaret.Visibility = Visibility.Collapsed;
                _caretTimer.Stop();
                break;
        }
    }

    #endregion

    #region Event Handlers — Step 1, 2, 3, 4, 5 & Footer

    private void OnAllowMicClick(object sender, RoutedEventArgs e)
    {
        _viewModel.OpenMicrophonePrivacySettings();
        _viewModel.RefreshSystemStatus();
        RenderCurrentStep();
    }

    private async void OnImeActionClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ImeState == ImeRegistrationState.Installed)
        {
            _viewModel.OpenLanguageSettings();
            return;
        }

        PermImeActionButton.IsEnabled = false;
        try
        {
            await _viewModel.InstallImeAsync();
        }
        finally
        {
            PermImeActionButton.IsEnabled = true;
            RenderCurrentStep();
        }
    }

    private void OnServerUrlKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = ConnectServerFromStep1Async();
        }
    }

    private void OnConnectServerClick(object sender, RoutedEventArgs e)
    {
        _ = ConnectServerFromStep1Async();
    }

    private async Task ConnectServerFromStep1Async()
    {
        string rawUrl = PermServerUrlBox.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(rawUrl))
        {
            string normalized = LlamaCppClient.NormalizedRootUrl(rawUrl) ?? rawUrl;
            _viewModel.UpdateSettings(s => s with { LlamaBaseURL = normalized });
            PermServerUrlBox.Text = normalized;
        }

        _serverConnectFailed = false;
        RenderStep1Perm();
        bool connected = await _viewModel.CheckServerConnectionAsync(showConnectedToastOnOverview: false);
        _serverConnectFailed = !connected;
        RenderStep1Perm();
    }

    private void OnCopyCommandsClick(object sender, RoutedEventArgs e)
    {
        CopyTextToClipboard(InstallCommandsText);
        _commandsCopied = true;
        PermCopyCommandsButton.Content = "已复制";
        _copyResetTimer.Stop();
        _copyResetTimer.Start();
    }

    private void OnModelPackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        ModelPackKind selected = ModelPackSegmented.SelectedIndex == 1 ? ModelPackKind.Lite : ModelPackKind.Full;
        _viewModel.SelectedModelPack = selected;
        RenderStep2Model();
    }

    private async void OnStartDownloadClick(object sender, RoutedEventArgs e)
    {
        PersistSelectedPackModelsIfNeeded();
        await _viewModel.StartPackDownloadAsync(_viewModel.SelectedModelPack);
        RenderCurrentStep();
    }

    private async void OnModelPauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ModelDownloadState == ModelCollectionState.Run)
        {
            await _viewModel.PauseModelDownloadAsync();
        }
        else
        {
            await _viewModel.ResumeModelDownloadAsync();
        }

        RenderCurrentStep();
    }

    private async void OnModelWarningActionClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ModelDownloadState == ModelCollectionState.Cut)
        {
            await _viewModel.ResumeModelDownloadAsync();
            RenderCurrentStep();
        }
        else
        {
            NavigateToStep(OnboardingStep.Perm);
        }
    }

    private async void OnMicDeviceSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        if (MicDeviceComboBox.SelectedItem is ComboBoxItem { Tag: string uid })
        {
            _viewModel.UpdateSettings(s => s with { SelectedMicrophoneUID = uid });
            if (_currentStep == OnboardingStep.Mic && _viewModel.MicGranted)
            {
                StopStep3MicCapture();
                await StartStep3MicCaptureIfAllowedAsync();
            }
        }
    }

    private void OnWhisperToggled(object sender, RoutedEventArgs e)
    {
        if (_syncingControls)
        {
            return;
        }

        bool isOn = MicWhisperToggle.IsOn;
        MicWhisperStateText.Text = isOn ? "开" : "关";
        _viewModel.UpdateSettings(s => s with { EnableWhisperMode = isOn });
    }

    private void OnKeysTestActionClick(object sender, RoutedEventArgs e)
    {
        _keyTestOverride = null;
        if (_keyTestState == OnboardingKeyTestState.Alt)
        {
            AppSettings restored = FnFallbackPolicy.RestoreRightFnDefaults(_viewModel.Settings);
            _viewModel.UpdateSettings(_ => restored);
            _keyTestState = _viewModel.HasReceivedRightFn ? OnboardingKeyTestState.Ok : OnboardingKeyTestState.Wait;
        }
        else
        {
            FnFallbackRecommendation rec = FnFallbackPolicy.GetRecommendation(_viewModel.IsAltGrLayout);
            _viewModel.UpdateSettings(s => s with
            {
                DictationShortcuts = [rec.DictationShortcut],
                TranslationShortcuts = [rec.TranslationShortcut],
            });
            _keyTestState = OnboardingKeyTestState.Alt;
        }

        RenderStep4Keys();
    }

    private void OnPlayBlockedJumpClick(object sender, RoutedEventArgs e)
    {
        if (_blockedJumpTarget.HasValue)
        {
            NavigateToStep(_blockedJumpTarget.Value);
        }
    }

    private void OnPlayButtonPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!PlayHotkeyButton.IsEnabled)
        {
            return;
        }

        PlayHotkeyButton.CapturePointer(e.Pointer);
        HandlePracticeTriggerDown();
        e.Handled = true;
    }

    private void OnPlayButtonPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        PlayHotkeyButton.ReleasePointerCaptures();
        HandlePracticeTriggerUp();
        e.Handled = true;
    }

    private void OnPlayButtonKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!PlayHotkeyButton.IsEnabled || e.KeyStatus.WasKeyDown)
        {
            return;
        }

        if (e.Key is VirtualKey.Space or VirtualKey.Enter)
        {
            HandlePracticeTriggerDown();
            e.Handled = true;
        }
    }

    private void OnPlayButtonKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Space or VirtualKey.Enter)
        {
            HandlePracticeTriggerUp();
            e.Handled = true;
        }
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        CompleteOnboardingAndClose();
    }

    private void OnBackClick(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<OnboardingStep> steps = GetStepSequence();
        int idx = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] == _currentStep)
            {
                idx = i;
                break;
            }
        }

        if (idx > 0)
        {
            NavigateToStep(steps[idx - 1]);
        }
    }

    private void OnNextClick(object sender, RoutedEventArgs e)
    {
        IReadOnlyList<OnboardingStep> steps = GetStepSequence();
        int idx = 0;
        for (int i = 0; i < steps.Count; i++)
        {
            if (steps[i] == _currentStep)
            {
                idx = i;
                break;
            }
        }

        if (idx + 1 < steps.Count)
        {
            NavigateToStep(steps[idx + 1]);
        }
        else
        {
            CompleteOnboardingAndClose();
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && _currentStep == OnboardingStep.Play && _practicePhase != OnboardingPracticePhase.Idle)
        {
            CancelPracticeRecording();
            _practicePhase = OnboardingPracticePhase.Idle;
            RenderStep5Play();
            e.Handled = true;
            return;
        }

        if (_currentStep == OnboardingStep.Play && PlayHotkeyButton.IsEnabled)
        {
            ShortcutBinding primary = _viewModel.Settings.DictationShortcuts.Count > 0
                ? _viewModel.Settings.DictationShortcuts[0]
                : ShortcutBinding.RightFn;

            int vk = NormalizeWinUiVirtualKey(e.Key, e.KeyStatus);
            ModifierFlags activeModifiers = ProbeWinUiActiveModifiers();
            ModifierFlags modFlag = ShortcutBinding.ModifierFlagForVirtualKey(vk);
            if (modFlag != ModifierFlags.None)
            {
                activeModifiers |= modFlag;
            }

            RawKeyInputEvent raw = new(
                VirtualKey: vk,
                ScanCode: (ushort)(e.KeyStatus.ScanCode & 0xFFFFu),
                IsExtended: e.KeyStatus.IsExtendedKey,
                IsKeyDown: true,
                ActiveModifiers: activeModifiers,
                IsUnknownFnScanCode: false);

            if (MatchesBindingDown(primary, raw))
            {
                e.Handled = true;
                if (!e.KeyStatus.WasKeyDown)
                {
                    HandlePracticeTriggerDown();
                }
            }
        }
    }

    private void OnRootPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_currentStep != OnboardingStep.Play || !_practiceButtonHeld)
        {
            return;
        }

        ShortcutBinding primary = _viewModel.Settings.DictationShortcuts.Count > 0
            ? _viewModel.Settings.DictationShortcuts[0]
            : ShortcutBinding.RightFn;

        int vk = NormalizeWinUiVirtualKey(e.Key, e.KeyStatus);
        ModifierFlags modFlag = ShortcutBinding.ModifierFlagForVirtualKey(vk);
        ModifierFlags activeModifiers = ProbeWinUiActiveModifiers() & ~modFlag;

        RawKeyInputEvent raw = new(
            VirtualKey: vk,
            ScanCode: (ushort)(e.KeyStatus.ScanCode & 0xFFFFu),
            IsExtended: e.KeyStatus.IsExtendedKey,
            IsKeyDown: false,
            ActiveModifiers: activeModifiers,
            IsUnknownFnScanCode: false);

        if (MatchesBindingUp(primary, raw))
        {
            e.Handled = true;
            HandlePracticeTriggerUp();
        }
    }

    private static int NormalizeWinUiVirtualKey(VirtualKey key, Windows.UI.Core.CorePhysicalKeyStatus status) => key switch
    {
        VirtualKey.Control => status.IsExtendedKey ? ShortcutBinding.VkRControl : ShortcutBinding.VkLControl,
        VirtualKey.Menu => status.IsExtendedKey ? ShortcutBinding.VkRMenu : ShortcutBinding.VkLMenu,
        VirtualKey.Shift => status.ScanCode == 0x36u ? ShortcutBinding.VkRShift : ShortcutBinding.VkLShift,
        _ => (int)key,
    };

    private static ModifierFlags ProbeWinUiActiveModifiers()
    {
        ModifierFlags flags = ModifierFlags.None;
        if (IsWinUiKeyDown(VirtualKey.LeftControl)) flags |= ModifierFlags.LeftCtrl;
        if (IsWinUiKeyDown(VirtualKey.RightControl)) flags |= ModifierFlags.RightCtrl;
        if (IsWinUiKeyDown(VirtualKey.LeftMenu)) flags |= ModifierFlags.LeftAlt;
        if (IsWinUiKeyDown(VirtualKey.RightMenu)) flags |= ModifierFlags.RightAlt;
        if (IsWinUiKeyDown(VirtualKey.LeftShift)) flags |= ModifierFlags.LeftShift;
        if (IsWinUiKeyDown(VirtualKey.RightShift)) flags |= ModifierFlags.RightShift;
        if (IsWinUiKeyDown(VirtualKey.LeftWindows)) flags |= ModifierFlags.LeftWin;
        if (IsWinUiKeyDown(VirtualKey.RightWindows)) flags |= ModifierFlags.RightWin;
        if ((flags & ModifierFlags.AnyCtrl) == 0 && IsWinUiKeyDown(VirtualKey.Control)) flags |= ModifierFlags.LeftCtrl;
        if ((flags & ModifierFlags.AnyAlt) == 0 && IsWinUiKeyDown(VirtualKey.Menu)) flags |= ModifierFlags.LeftAlt;
        if ((flags & ModifierFlags.AnyShift) == 0 && IsWinUiKeyDown(VirtualKey.Shift)) flags |= ModifierFlags.LeftShift;
        return flags;
    }

    private static bool IsWinUiKeyDown(VirtualKey vk) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(vk) & Windows.UI.Core.CoreVirtualKeyStates.Down)
        == Windows.UI.Core.CoreVirtualKeyStates.Down;

    #endregion

    #region Step 3 Mic Monitor & Step 4 Pure Key Verification

    private async Task StartStep3MicCaptureIfAllowedAsync()
    {
        if (!_viewModel.MicGranted)
        {
            _micWaveTimer.Stop();
            UpdateMicWaveformVisuals(deterministicWalkthrough: false);
            return;
        }

        if (!_micWaveTimer.IsRunning)
        {
            _micWaveTimer.Start();
        }

        if (!_viewModel.IsMicLevelTesting)
        {
            _ownsStep3MicMonitor = true;
            await _viewModel.ToggleMicLevelTestAsync();
        }
    }

    private void StopStep3MicCapture()
    {
        _micWaveTimer.Stop();
        if (_ownsStep3MicMonitor)
        {
            _ownsStep3MicMonitor = false;
            _viewModel.StopMicLevelTest();
        }
    }

    private void OnMicWaveTimerTick(DispatcherQueueTimer sender, object args)
    {
        _micWavePhase += 0.033;
        UpdateMicWaveformVisuals(deterministicWalkthrough: false);
    }

    private void HandleMonitorRightFnReceived(ushort scanCode, bool isExtended)
    {
        if (_isClosed)
        {
            return;
        }

        _uiDispatcher.TryEnqueue(() =>
        {
            if (_isClosed)
            {
                return;
            }

            if (_currentStep == OnboardingStep.Keys && _keyTestState == OnboardingKeyTestState.Wait)
            {
                _keyTestOverride = null;
                _keyTestState = OnboardingKeyTestState.Ok;
                _viewModel.RecordRightFnReceived(scanCode, isExtended);
                RenderStep4Keys();
            }
        });
    }

    private void HandleMonitorRawKeyCaptured(RawKeyInputEvent raw)
    {
        if (_isClosed)
        {
            return;
        }

        _uiDispatcher.TryEnqueue(() =>
        {
            if (_isClosed || !_isForeground)
            {
                return;
            }

            if (_currentStep == OnboardingStep.Keys && _keyTestState == OnboardingKeyTestState.Wait)
            {
                bool isFn = raw.IsKeyDown && (raw.IsUnknownFnScanCode || (raw.ActiveModifiers & ModifierFlags.RightFn) != 0);
                if (isFn)
                {
                    _keyTestOverride = null;
                    _keyTestState = OnboardingKeyTestState.Ok;
                    _viewModel.RecordRightFnReceived(raw.ScanCode, raw.IsExtended);
                    RenderStep4Keys();
                }

                return;
            }

            if (_currentStep == OnboardingStep.Play && PlayHotkeyButton.IsEnabled)
            {
                ShortcutBinding primary = _viewModel.Settings.DictationShortcuts.Count > 0
                    ? _viewModel.Settings.DictationShortcuts[0]
                    : ShortcutBinding.RightFn;

                bool matchedDown = raw.IsKeyDown && MatchesBindingDown(primary, raw);
                bool matchedUp = !raw.IsKeyDown && MatchesBindingUp(primary, raw);

                if (matchedDown)
                {
                    HandlePracticeTriggerDown();
                }
                else if (matchedUp)
                {
                    HandlePracticeTriggerUp();
                }
            }
        });
    }

    private static bool MatchesBindingDown(ShortcutBinding binding, RawKeyInputEvent raw)
    {
        if (binding.UsesRightFn && (raw.IsUnknownFnScanCode || (raw.ActiveModifiers & ModifierFlags.RightFn) != 0))
        {
            return true;
        }

        if (binding.IsModifierOnly)
        {
            return binding.MatchesActiveModifiers(raw.ActiveModifiers);
        }

        return binding.MatchesKeyDown(raw.VirtualKey, raw.ActiveModifiers);
    }

    private static bool MatchesBindingUp(ShortcutBinding binding, RawKeyInputEvent raw)
    {
        if (binding.UsesRightFn && raw.IsUnknownFnScanCode)
        {
            return true;
        }

        if (binding.IsModifierOnly)
        {
            return !binding.IsHeld(raw.ActiveModifiers);
        }

        return raw.VirtualKey == binding.VirtualKey;
    }

    #endregion

    #region Step 5 Practice Sandbox (Strictly Never Saved to History)

    private void HandlePracticeTriggerDown()
    {
        bool isTap = _viewModel.Settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle;
        if (isTap && _practicePhase == OnboardingPracticePhase.Rec)
        {
            _ = FinishPracticeRecordingAsync();
            return;
        }

        if (_practicePhase == OnboardingPracticePhase.Rec)
        {
            return;
        }

        _ = StartPracticeRecordingAsync();
    }

    private void HandlePracticeTriggerUp()
    {
        bool isTap = _viewModel.Settings.HotkeyActivationMode == HotkeyActivationMode.SingleTapToggle;
        if (!isTap && _practiceButtonHeld && _practicePhase == OnboardingPracticePhase.Rec)
        {
            _ = FinishPracticeRecordingAsync();
        }
    }

    private async Task StartPracticeRecordingAsync()
    {
        CancelPracticeRecording();

        _practiceCts = new CancellationTokenSource();
        _practiceButtonHeld = true;
        _practicePhase = OnboardingPracticePhase.Rec;
        _practiceRawText = string.Empty;
        _practiceFinalText = string.Empty;
        RenderStep5Play();

        try
        {
            AudioCaptureConfig cfg = new(
                DeviceUid: _viewModel.Settings.SelectedMicrophoneUID,
                BackgroundAudioMode: _viewModel.Settings.BackgroundAudioMode,
                WhisperMode: _viewModel.Settings.EnableWhisperMode);
            await _viewModel.AudioRecorder.StartRecordingAsync(cfg, _practiceCts.Token);
        }
        catch
        {
            _practiceButtonHeld = false;
            _practicePhase = OnboardingPracticePhase.Idle;
            RenderStep5Play();
        }
    }

    private async Task FinishPracticeRecordingAsync()
    {
        if (_practicePhase != OnboardingPracticePhase.Rec)
        {
            return;
        }

        _practiceButtonHeld = false;
        _practicePhase = OnboardingPracticePhase.Asr;
        RenderStep5Play();

        CancellationToken ct = _practiceCts?.Token ?? CancellationToken.None;
        float[] samples;
        try
        {
            samples = await _viewModel.AudioRecorder.StopRecordingAsync(ct);
        }
        catch
        {
            samples = [];
        }

        if (ct.IsCancellationRequested || samples.Length < StreamingASREngine.SampleRate / 5)
        {
            _practicePhase = OnboardingPracticePhase.Idle;
            RenderStep5Play();
            return;
        }

        try
        {
            StreamingASREngine asrEngine = App.Current.Services.GetRequiredService<StreamingASREngine>();
            RewriteLLMEngine llmEngine = App.Current.Services.GetRequiredService<RewriteLLMEngine>();

            AppSettings settings = _viewModel.Settings;
            string asrContext = PromptBuilder.BuildAsrContext(_viewModel.AllDictionaryEntries);
            string? forcedLang = string.IsNullOrWhiteSpace(settings.ForcedLanguage) ? null : settings.ForcedLanguage;

            AsrResult asr = await asrEngine.TranscribeOfflineAsync(
                samples: samples,
                baseUrl: settings.LlamaBaseURL,
                modelId: settings.AsrModelID,
                context: asrContext,
                forcedLanguage: forcedLang,
                normalizeAudio: !settings.EnableWhisperMode,
                whisperMode: settings.EnableWhisperMode,
                trimSilence: true,
                cancellationToken: ct);

            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(asr.Text))
            {
                _practicePhase = OnboardingPracticePhase.Idle;
                RenderStep5Play();
                return;
            }

            _practiceRawText = asr.Text;
            _practiceFinalText = asr.Text;

            if (settings.EnableLLMRewrite)
            {
                CapturedContext practiceCtx = new()
                {
                    BundleId = "VoiceMore.Practice",
                    AppName = "Voice More",
                    Scene = WritingScene.General,
                    RequestedMode = DictationMode.Dictation,
                };

                LlmResult llm = await llmEngine.RewriteAsync(
                    mode: DictationMode.Dictation,
                    rawTranscript: asr.Text,
                    context: practiceCtx,
                    dictionary: _viewModel.AllDictionaryEntries,
                    baseUrl: settings.LlamaBaseURL,
                    modelId: settings.LlmModelID,
                    personalStyleSummary: string.Empty,
                    globalInstruction: settings.CustomGlobalInstruction,
                    cancellationToken: ct);

                if (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(llm.Text))
                {
                    _practiceFinalText = llm.Text;
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Show inline diff polish phase briefly, then settle into Done with accent flash.
            _practicePhase = OnboardingPracticePhase.Polish;
            RenderStep5Play();

            await Task.Delay(850, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            _practicePhase = OnboardingPracticePhase.Done;
            RenderStep5Play();
            StartDoneFlashAnimation();
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly.
        }
        catch
        {
            _practicePhase = string.IsNullOrWhiteSpace(_practiceRawText)
                ? OnboardingPracticePhase.Idle
                : OnboardingPracticePhase.Done;
            RenderStep5Play();
        }
    }

    private void CancelPracticeRecording()
    {
        _practiceButtonHeld = false;
        if (_practiceCts is not null)
        {
            try { _practiceCts.Cancel(); } catch { }
            _practiceCts.Dispose();
            _practiceCts = null;
        }

        if (_viewModel.AudioRecorder.IsRecording)
        {
            _viewModel.AudioRecorder.CancelRecording();
        }
    }

    private void StartDoneFlashAnimation()
    {
        _flashOpacity = 1.0;
        PlaySandboxFlashOverlay.Opacity = 1.0;
        _flashTimer.Start();
    }

    private void OnFlashTimerTick(DispatcherQueueTimer sender, object args)
    {
        _flashOpacity = Math.Max(0.0, _flashOpacity - 0.045);
        PlaySandboxFlashOverlay.Opacity = _flashOpacity;
        if (_flashOpacity <= 0.001)
        {
            _flashTimer.Stop();
        }
    }

    #endregion

    #region ViewModel & Window Lifecycle Hooks

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isClosed)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AppViewModel.Settings):
            case nameof(AppViewModel.ServerState):
            case nameof(AppViewModel.ModelDownloadState):
            case nameof(AppViewModel.DownloadSnapshot):
            case nameof(AppViewModel.SelectedModelPack):
            case nameof(AppViewModel.ImeState):
            case nameof(AppViewModel.MicGranted):
            case nameof(AppViewModel.AudioInputDevices):
            case nameof(AppViewModel.IsAltGrLayout):
            case nameof(AppViewModel.HasReceivedRightFn):
                _uiDispatcher.TryEnqueue(() =>
                {
                    if (!_isClosed)
                    {
                        RenderCurrentStep();
                    }
                });
                break;
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        _isForeground = args.WindowActivationState != WindowActivationState.Deactivated;
        TitleBrandPanel.Opacity = _isForeground ? 1.0 : 0.55;

        if (_isForeground)
        {
            _viewModel.RefreshSystemStatus();
            if (_currentStep is OnboardingStep.Keys or OnboardingStep.Play)
            {
                SetGlobalHotkeySuspension(true);
            }
        }
        else
        {
            SetGlobalHotkeySuspension(false);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _isForeground = false;

        _micWaveTimer.Stop();
        _copyResetTimer.Stop();
        _caretTimer.Stop();
        _flashTimer.Stop();

        StopStep3MicCapture();
        CancelPracticeRecording();
        SetGlobalHotkeySuspension(false);

        _viewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        _viewModel.HotkeyMonitor.RightFnReceived -= HandleMonitorRightFnReceived;
        _viewModel.HotkeyMonitor.RawKeyCaptured -= HandleMonitorRawKeyCaptured;

        // Spec §5.1: Closing via title bar × is equivalent to Skip — mark onboarding completed,
        // UNLESS the window is closing because the user exited the whole application.
        if (!_closingForAppExit && !_viewModel.Settings.HasCompletedOnboarding)
        {
            _viewModel.UpdateSettings(static s => s with { HasCompletedOnboarding = true });
        }
    }

    #endregion

    #region Helpers & P/Invoke

    private Brush GetThemeBrush(string key) =>
        ThemeResources.GetBrush(RootGrid, key, new SolidColorBrush(Colors.Gray));

    private static Style? GetAppStyle(string key)
    {
        return Application.Current?.Resources.TryGetValue(key, out object? val) == true ? val as Style : null;
    }

    private static void CopyTextToClipboard(string text)
    {
        try
        {
            ITextInjector? textInjector = App.Current.Services.GetService<ITextInjector>();
            if (textInjector is not null)
            {
                textInjector.CopyToClipboard(text);
                return;
            }

            if (App.Current.LaunchOptions.IsUiWalkthrough)
            {
                return;
            }

            DataPackage pkg = new();
            pkg.SetText(text);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
        }
        catch
        {
            // Best-effort clipboard copy.
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hWnd);

    #endregion
}

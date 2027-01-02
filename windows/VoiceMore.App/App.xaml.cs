using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.App.Views;
using VoiceMore.App.VoiceBar;
using VoiceMore.App.Walkthrough;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.Core.Workflow;
using VoiceMore.Platform;
using VoiceMore.Platform.Audio;
using VoiceMore.Platform.Context;
using VoiceMore.Platform.Injection;
using VoiceMore.Platform.Input;
using VoiceMore.Platform.NativeDsp;
using VoiceMore.Platform.SystemServices;

namespace VoiceMore.App;

/// <summary>
/// Application root managing dependency injection, theme synchronization, window hosts
/// (MainWindow, OnboardingWindow, TrayPanelWindow, TrayContextMenuWindow, VoiceBarWindow),
/// system tray icon, WinAppSDK notifications, sleep/lock safety, and deterministic clean shutdown.
/// </summary>
public partial class App : Application
{
    private readonly AppLaunchOptions _launchOptions;
    private readonly SingleInstanceGuard? _singleInstanceGuard;
    private readonly ServiceProvider _serviceProvider;
    private readonly AppViewModel _viewModel;
    private readonly DispatcherQueue _uiDispatcher;

    private TrayIconHost? _trayIconHost;
    private IOnboardingWindowHost? _onboardingHost;
    private ITrayPanelHost? _trayPanelHost;
    private ITrayContextMenuHost? _trayMenuHost;
    private IVoiceBarHost? _voiceBarHost;
    private WinAppNotificationService? _winAppNotifications;
    private WalkthroughEnvironment? _walkthroughEnvironment;
    private bool _isExiting;

    public event Action<int>? WalkthroughCompleted;

    public static new App Current => (App)Application.Current;

    public AppLaunchOptions LaunchOptions => _launchOptions;
    public IServiceProvider Services => _serviceProvider;
    public AppViewModel ViewModel => _viewModel;
    public MainWindow? MainWindow { get; private set; }
    public IOnboardingWindowHost? OnboardingHost => _onboardingHost;
    public ITrayPanelHost? TrayPanelHost => _trayPanelHost;
    public ITrayContextMenuHost? TrayContextMenuHost => _trayMenuHost;
    public IVoiceBarHost? VoiceBarHost => _voiceBarHost;

    public App(AppLaunchOptions launchOptions, SingleInstanceGuard? singleInstanceGuard)
    {
        _launchOptions = launchOptions ?? new AppLaunchOptions();
        _singleInstanceGuard = singleInstanceGuard;
        _uiDispatcher = DispatcherQueue.GetForCurrentThread();

        InitializeComponent();

        _serviceProvider = BuildServices(_launchOptions);
        _viewModel = _serviceProvider.GetRequiredService<AppViewModel>();
        _viewModel.AttachDispatcher(_uiDispatcher);
    }

    public bool IsAnyAppWindowForeground()
    {
        if (MainWindow is { IsVisibleSafe: true } && _viewModel.IsWindowActive)
        {
            return true;
        }

        return _onboardingHost is { IsForeground: true };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _onboardingHost = _serviceProvider.GetRequiredService<IOnboardingWindowHost>();
        _trayPanelHost = _serviceProvider.GetRequiredService<ITrayPanelHost>();
        _trayMenuHost = _serviceProvider.GetRequiredService<ITrayContextMenuHost>();
        _voiceBarHost = _serviceProvider.GetRequiredService<IVoiceBarHost>();
        _winAppNotifications = _serviceProvider.GetService<WinAppNotificationService>();

        if (!_launchOptions.IsUiWalkthrough)
        {
            _winAppNotifications?.Initialize();
            if (_winAppNotifications is not null)
            {
                _winAppNotifications.NotificationActivated += () => _uiDispatcher.TryEnqueue(ShowMainWindow);
            }
        }

        _viewModel.Initialize(probeServerInBackground: !_launchOptions.IsUiWalkthrough);

        MainWindow = new MainWindow(_viewModel);
        ApplyThemeToAllWindows(_viewModel.Settings.Appearance);

        WireAppLevelEvents();

        if (_singleInstanceGuard is not null)
        {
            _singleInstanceGuard.ActivationRequested += () => _uiDispatcher.TryEnqueue(ShowMainWindow);
        }

        if (!_launchOptions.IsUiWalkthrough)
        {
            StartBackgroundPlatformServices();

            if (!_launchOptions.StartInBackground)
            {
                if (!_viewModel.Settings.HasCompletedOnboarding)
                {
                    _onboardingHost.ShowOrFocus(skipCompletedModelStep: _viewModel.ModelDownloadState == ModelCollectionState.Ready);
                }
                else
                {
                    ShowMainWindow();
                }
            }
        }
        else
        {
            _walkthroughEnvironment = _serviceProvider.GetService<WalkthroughEnvironment>();
            _uiDispatcher.TryEnqueue(() => _ = RunUiWalkthroughAndExitAsync());
        }
    }

    private async Task RunUiWalkthroughAndExitAsync()
    {
        int exitCode = 1;
        try
        {
            string outDir = string.IsNullOrWhiteSpace(_launchOptions.WalkthroughOutputDirectory)
                ? Path.Combine(Path.GetTempPath(), "VoiceMore-Walkthrough-Out")
                : _launchOptions.WalkthroughOutputDirectory;

            UiWalkthroughRunner runner = new(
                app: this,
                outputDirectory: outDir,
                scenarioFilter: _launchOptions.WalkthroughScenario);

            exitCode = await runner.RunAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            exitCode = 1;
            try
            {
                string outDir = string.IsNullOrWhiteSpace(_launchOptions.WalkthroughOutputDirectory)
                    ? Path.Combine(Path.GetTempPath(), "VoiceMore-Walkthrough-Out")
                    : _launchOptions.WalkthroughOutputDirectory;
                Directory.CreateDirectory(outDir);
                File.WriteAllText(Path.Combine(outDir, "walkthrough-fatal-error.txt"), ex.ToString());
            }
            catch
            {
                // Ignore fatal error log failures.
            }
        }
        finally
        {
            WalkthroughCompleted?.Invoke(exitCode);
            await ExitApplicationAsync().ConfigureAwait(true);
        }
    }

    public void ShowMainWindow()
    {
        if (_launchOptions.IsUiWalkthrough)
        {
            return;
        }

        if (MainWindow is null)
        {
            MainWindow = new MainWindow(_viewModel);
            ApplyThemeToAllWindows(_viewModel.Settings.Appearance);
        }

        MainWindow.ShowAndFocus();
    }

    public void ShowOnboarding(bool skipCompletedModelStep = false)
    {
        if (_launchOptions.IsUiWalkthrough)
        {
            return;
        }

        _onboardingHost?.ShowOrFocus(skipCompletedModelStep);
    }

    public void ApplyThemeToAllWindows(AppAppearance appearance)
    {
        ElementTheme theme = appearance switch
        {
            AppAppearance.Light => ElementTheme.Light,
            AppAppearance.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        MainWindow?.ApplyTheme(theme);
        _onboardingHost?.ApplyTheme(theme);
        _trayPanelHost?.ApplyTheme(theme);
        _trayMenuHost?.ApplyTheme(theme);
        _voiceBarHost?.ApplyTheme(theme);
    }

    public async Task ExitApplicationAsync()
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;

        try
        {
            MainWindow?.CleanupActivePage();
            _viewModel.CommitPendingDeletions();
            _viewModel.StopAudioPlayback();
            _viewModel.StopMicLevelTest();

            ModelDownloadManager downloadManager = _serviceProvider.GetRequiredService<ModelDownloadManager>();
            await downloadManager.PauseForShutdownAsync(_viewModel.Settings.LlamaBaseURL).ConfigureAwait(true);

            DictationPipelineCoordinator coordinator = _serviceProvider.GetRequiredService<DictationPipelineCoordinator>();
            await coordinator.PrepareForTerminationAsync().ConfigureAwait(true);

            ITsfBridge tsfBridge = _serviceProvider.GetRequiredService<ITsfBridge>();
            await tsfBridge.StopServerAsync().ConfigureAwait(true);
        }
        catch
        {
            // Never stall app exit on shutdown cleanup exceptions.
        }
        finally
        {
            _onboardingHost?.CloseForShutdown();
            _trayPanelHost?.Hide();
            _trayMenuHost?.Hide();
            _voiceBarHost?.Hide();

            _trayIconHost?.Dispose();
            _trayIconHost = null;

            _singleInstanceGuard?.Dispose();
            _winAppNotifications?.Dispose();

            MainWindow?.AllowCloseAndClose();
            _serviceProvider.Dispose();
            _walkthroughEnvironment?.Dispose();
            _walkthroughEnvironment = null;
            Exit();
        }
    }

    private ServiceProvider BuildServices(AppLaunchOptions launchOptions)
    {
        ServiceCollection services = new();

        services.AddSingleton(launchOptions);
        string? isolatedDataDir = string.IsNullOrWhiteSpace(launchOptions.DataDirectory)
            ? null
            : Path.GetFullPath(launchOptions.DataDirectory);

        if (isolatedDataDir is not null)
        {
            Directory.CreateDirectory(isolatedDataDir);
            services.AddSingleton(_ => new SettingsStore(Path.Combine(isolatedDataDir, "settings.json")));
            services.AddSingleton(_ => new DatabaseStore(Path.Combine(isolatedDataDir, "voicemore.sqlite")));
            services.AddSingleton(_ => new PersonalStyleProfileStore(Path.Combine(isolatedDataDir, "style_profile.json")));
        }
        else
        {
            services.AddSingleton<SettingsStore>();
            services.AddSingleton<DatabaseStore>();
            services.AddSingleton<PersonalStyleProfileStore>();
        }

        services.AddSingleton<IDspEngine>(_ =>
        {
            try
            {
                return new NativeDspEngine(autoLoadModels: true);
            }
            catch
            {
                return new FallbackDspEngine();
            }
        });

        services.AddSingleton<IAudioDeviceManager, WasapiDeviceManager>();
        if (launchOptions.UseSyntheticAudio)
        {
            services.AddSingleton<IAudioRecorder>(sp => new SyntheticSpeechAudioRecorder(
                sp.GetRequiredService<IDspEngine>()));
        }
        else
        {
            services.AddSingleton<IAudioRecorder>(sp => new WasapiAudioRecorder(
                sp.GetRequiredService<IDspEngine>(),
                sp.GetRequiredService<IAudioDeviceManager>()));
        }

        services.AddSingleton<ISoundFeedback>(sp => new Win32SoundFeedback(
            sp.GetRequiredService<IDspEngine>(),
            suppressPlayback: launchOptions.IsUiWalkthrough));
        services.AddSingleton<IAudioArchiveStore>(sp => new MediaFoundationAudioArchiveStore(
            sp.GetRequiredService<IDspEngine>(),
            archiveDirectory: isolatedDataDir is not null ? Path.Combine(isolatedDataDir, "recordings") : null));
        services.AddSingleton<IAudioPlaybackController>(sp => new AudioPlaybackController(
            sp.GetRequiredService<IAudioArchiveStore>(),
            sp.GetRequiredService<IDspEngine>()));

        services.AddSingleton<ITextInjector>(_ => new Win32TextInjector());
        services.AddSingleton<IContextCapture>(sp => new UiaContextCapture(
            sp.GetRequiredService<ITextInjector>()));
        services.AddSingleton<IPostDictationEditObserver>(_ => new UiaPostDictationEditObserver());

        services.AddSingleton<TsfRegistrationManager>();
        services.AddSingleton<ITsfBridge>(sp => new NamedPipeTsfBridge(
            registrationManager: sp.GetRequiredService<TsfRegistrationManager>()));
        services.AddSingleton<IMouseClickMonitor>(_ => new Win32MouseClickMonitor());
        services.AddSingleton<IHotkeyMonitor>(sp =>
        {
            IContextCapture contextCapture = sp.GetRequiredService<IContextCapture>();
            AppSettings initial = sp.GetRequiredService<SettingsStore>().Current;
            return new Win32HotkeyMonitor(
                activationMode: initial.HotkeyActivationMode,
                dictationShortcuts: initial.DictationShortcuts,
                translationShortcuts: initial.TranslationShortcuts,
                isTargetFrontmost: (pid, hwnd) => contextCapture.IsTargetForeground(pid, hwnd));
        });

        if (launchOptions.IsUiWalkthrough)
        {
            services.AddSingleton<INotificationService>(NullNotificationService.Instance);
        }
        else
        {
            services.AddSingleton<WinAppNotificationService>();
            services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<WinAppNotificationService>());
        }

        services.AddSingleton<ISystemServices>(sp => new WindowsSystemServices(
            notificationService: sp.GetRequiredService<INotificationService>(),
            startPowerMonitor: !launchOptions.IsUiWalkthrough,
            onRestartAsAdminLaunched: () => _uiDispatcher.TryEnqueue(() => _ = ExitApplicationAsync())));

        services.AddSingleton<ILlamaCppClient>(_ => new LlamaCppClient());
        services.AddSingleton<ModelDownloadManager>(sp => new ModelDownloadManager(
            sp.GetRequiredService<ILlamaCppClient>(),
            isAnyAppWindowForeground: IsAnyAppWindowForeground));
        services.AddSingleton<StreamingASREngine>(sp => new StreamingASREngine(
            sp.GetRequiredService<ILlamaCppClient>(),
            sp.GetRequiredService<IDspEngine>()));
        services.AddSingleton<RewriteLLMEngine>(sp => new RewriteLLMEngine(
            sp.GetRequiredService<ILlamaCppClient>()));

        services.AddSingleton<DictationPipelineCoordinator>(sp => new DictationPipelineCoordinator(
            audioRecorder: sp.GetRequiredService<IAudioRecorder>(),
            contextCapture: sp.GetRequiredService<IContextCapture>(),
            textInjector: sp.GetRequiredService<ITextInjector>(),
            systemServices: sp.GetRequiredService<ISystemServices>(),
            llamaClient: sp.GetRequiredService<ILlamaCppClient>(),
            tsfBridge: sp.GetRequiredService<ITsfBridge>(),
            hotkeyMonitor: sp.GetRequiredService<IHotkeyMonitor>(),
            mouseClickMonitor: sp.GetRequiredService<IMouseClickMonitor>(),
            soundFeedback: sp.GetRequiredService<ISoundFeedback>(),
            audioArchive: sp.GetRequiredService<IAudioArchiveStore>(),
            editObserver: sp.GetRequiredService<IPostDictationEditObserver>(),
            dspEngine: sp.GetRequiredService<IDspEngine>(),
            database: sp.GetRequiredService<DatabaseStore>(),
            settingsStore: sp.GetRequiredService<SettingsStore>(),
            asrEngine: sp.GetRequiredService<StreamingASREngine>(),
            llmEngine: sp.GetRequiredService<RewriteLLMEngine>()));

        services.AddSingleton<AppViewModel>();

        // Concrete secondary window hosts (Onboarding, Tray popover & context menu, Direct2D VoiceBar)
        services.AddSingleton<OnboardingWindowHost>();
        services.AddSingleton<IOnboardingWindowHost>(sp => sp.GetRequiredService<OnboardingWindowHost>());

        services.AddSingleton<TrayPanelWindow>();
        services.AddSingleton<ITrayPanelHost>(sp => sp.GetRequiredService<TrayPanelWindow>());

        services.AddSingleton<TrayContextMenuWindow>(sp => new TrayContextMenuWindow(
            viewModel: sp.GetRequiredService<AppViewModel>(),
            onBeforeShow: () => sp.GetRequiredService<ITrayPanelHost>().Hide()));
        services.AddSingleton<ITrayContextMenuHost>(sp => sp.GetRequiredService<TrayContextMenuWindow>());

        services.AddSingleton<VoiceBarWindow>(sp => new VoiceBarWindow(
            coordinator: sp.GetRequiredService<DictationPipelineCoordinator>(),
            isOnboardingOpen: () => sp.GetRequiredService<IOnboardingWindowHost>().IsOpen));
        services.AddSingleton<IVoiceBarHost>(sp => sp.GetRequiredService<VoiceBarWindow>());

        if (launchOptions.IsUiWalkthrough)
        {
            WalkthroughServices.Configure(services);
        }

        launchOptions.ConfigureServiceOverrides?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private void WireAppLevelEvents()
    {
        _viewModel.ThemeChanged += appearance => _uiDispatcher.TryEnqueue(() => ApplyThemeToAllWindows(appearance));
        _viewModel.OpenOnboardingRequested += () => _uiDispatcher.TryEnqueue(() =>
            ShowOnboarding(skipCompletedModelStep: _viewModel.ModelDownloadState == ModelCollectionState.Ready));
        _viewModel.ShowMainWindowRequested += () => _uiDispatcher.TryEnqueue(ShowMainWindow);
        _viewModel.ExitRequested += () => _uiDispatcher.TryEnqueue(() =>
        {
            if (!_launchOptions.IsUiWalkthrough)
            {
                _ = ExitApplicationAsync();
            }
        });
        _viewModel.VoiceBarStateRequested += state => _uiDispatcher.TryEnqueue(() =>
        {
            if (!_launchOptions.IsUiWalkthrough)
            {
                _voiceBarHost?.UpdateState(state);
            }
        });
        _viewModel.PropertyChanged += HandleAppViewModelPropertyChanged;

        if (_onboardingHost is not null)
        {
            _onboardingHost.Closed += () => _uiDispatcher.TryEnqueue(() =>
            {
                if (_isExiting || _launchOptions.IsUiWalkthrough)
                {
                    return;
                }

                if (MainWindow is null || !MainWindow.AppWindow.IsVisible)
                {
                    ShowMainWindow();
                }
            });
        }

        ModelDownloadManager downloadManager = _serviceProvider.GetRequiredService<ModelDownloadManager>();
        downloadManager.DownloadCompleted += HandleModelDownloadCompleted;
    }

    private void StartBackgroundPlatformServices()
    {
        bool enableTrayAutomationMessages = !string.IsNullOrWhiteSpace(_launchOptions.DataDirectory)
            || _launchOptions.UseSyntheticAudio;
        _trayIconHost = new TrayIconHost(
            initialTooltip: _viewModel.AppStatus.TrayTooltip,
            registerWithShell: true,
            enableAutomationMessages: enableTrayAutomationMessages);
        _trayIconHost.LeftClick += () => _uiDispatcher.TryEnqueue(() =>
        {
            _trayMenuHost?.Hide();
            _trayPanelHost?.Toggle(_trayIconHost?.GetIconAnchorRect());
        });
        _trayIconHost.DoubleClick += () => _uiDispatcher.TryEnqueue(() =>
        {
            _trayMenuHost?.Hide();
            _trayPanelHost?.Hide();
            ShowMainWindow();
        });
        _trayIconHost.RightClick += () => _uiDispatcher.TryEnqueue(() =>
        {
            _trayPanelHost?.Hide();
            _trayMenuHost?.Show(_trayIconHost?.GetIconAnchorRect());
        });

        IAudioDeviceManager deviceManager = _serviceProvider.GetRequiredService<IAudioDeviceManager>();
        deviceManager.StartObserving();

        ITsfBridge tsfBridge = _serviceProvider.GetRequiredService<ITsfBridge>();
        _ = tsfBridge.StartServerAsync();

        IHotkeyMonitor hotkeyMonitor = _serviceProvider.GetRequiredService<IHotkeyMonitor>();
        DictationPipelineCoordinator coordinator = _serviceProvider.GetRequiredService<DictationPipelineCoordinator>();

        hotkeyMonitor.HotkeyTriggered += ev =>
        {
            _winAppNotifications?.DismissModelReadyNotification();
            _ = coordinator.HandleHotkeyEventAsync(ev);
        };
        hotkeyMonitor.EscapePressed += () => _ = coordinator.HandleEscapeAsync();
        hotkeyMonitor.EnterPressed += () => _ = coordinator.HandleEnterAsync();
        hotkeyMonitor.StandaloneShiftPressed += () => _uiDispatcher.TryEnqueue(() => _ = _viewModel.CycleTranslationLanguage());
        hotkeyMonitor.RightFnReceived += (scanCode, isExt) => _viewModel.RecordRightFnReceived(scanCode, isExt);
        hotkeyMonitor.Start();
    }

    private void HandleAppViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppViewModel.AppStatus))
        {
            _trayIconHost?.SetTooltip(_viewModel.AppStatus.TrayTooltip);
        }
    }

    private void HandleModelDownloadCompleted(ModelDownloadCompletedEventArgs args)
    {
        _uiDispatcher.TryEnqueue(() =>
        {
            if (args.ShouldShowForegroundToast)
            {
                _viewModel.ShowToast(args.ForegroundToastText);
            }
            else if (args.ShouldShowBackgroundNotification)
            {
                (string title, string body) = ModelDownloadManager.BuildReadyNotificationContent(_viewModel.Settings);
                _serviceProvider.GetRequiredService<ISystemServices>().ShowModelReadyNotification(title, body);
            }
        });
    }
}

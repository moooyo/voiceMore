using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using VoiceMore.App.Services;
using VoiceMore.App.ViewModels;
using VoiceMore.App.Views;
using VoiceMore.App.Views.Settings;
using VoiceMore.App.VoiceBar;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Storage;
using VoiceMore.Platform.Interop;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using static VoiceMore.App.VoiceBar.VoiceBarD2DInterop;

namespace VoiceMore.App.Walkthrough;

public sealed record WalkthroughAssertionRecord(
    string Description,
    bool Passed,
    string? Detail = null);

public sealed record WalkthroughScenarioReport(
    string Name,
    bool Passed,
    IReadOnlyList<WalkthroughAssertionRecord> Assertions,
    IReadOnlyList<string> LayoutIssues,
    IReadOnlyList<string> A11yIssues,
    bool ForegroundHijacked,
    string? ScreenshotPath);

public sealed record WalkthroughRunReport(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    long DurationMs,
    string InitialForegroundHwnd,
    int TotalScenarios,
    int PassedScenarios,
    int FailedScenarios,
    bool AnyForegroundHijacked,
    bool AllPassed,
    IReadOnlyList<WalkthroughScenarioReport> Scenarios);

/// <summary>
/// 100% off-screen, zero-focus-stealing interactive UI Walkthrough &amp; Verification Runner.
/// Exercises every screen, theme, responsive breakpoint, interactive mutation, visual tree audit,
/// and Direct2D VoiceBar state without ever stealing foreground focus, touching the real clipboard,
/// playing audio, or showing tray icons/notifications.
/// </summary>
public sealed class UiWalkthroughRunner
{
    private const uint WS_EX_APPWINDOW = 0x00040000u;
    private const uint SWP_FRAMECHANGED = 0x0020u;
    private const int OffscreenX = -12000;
    private const int OffscreenY = -12000;

    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private delegate void AssertFn(string description, bool condition, string? detail = null);

    private enum SurfaceTintKind
    {
        MicaLight,
        MicaDark,
        AcrylicLight,
        AcrylicDark,
    }

    private readonly App _app;
    private readonly AppViewModel _vm;
    private readonly string _outputDirectory;
    private readonly HashSet<string>? _scenarioFilter;
    private readonly HashSet<nint> _trackedHwnds = [];
    private readonly List<WalkthroughScenarioReport> _reports = [];

    private readonly DatabaseStore _db;
    private readonly SettingsStore _settingsStore;
    private readonly PersonalStyleProfileStore _styleProfileStore;
    private readonly MockLlamaCppClient _mockLlama;
    private readonly MockAudioRecorder _mockRecorder;
    private readonly MockAudioArchiveStore _mockArchive;
    private readonly MockTextInjector _mockTextInjector;
    private readonly MockTsfBridge _mockTsf;
    private readonly MockHotkeyMonitor _mockHotkey;
    private readonly MockSystemServices _mockSystem;

    private nint _initialForegroundHwnd;
    private MainWindow _mainWindow = null!;

    public UiWalkthroughRunner(App app, string outputDirectory, string? scenarioFilter = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
        _vm = app.ViewModel;
        _outputDirectory = Path.GetFullPath(outputDirectory);

        if (!string.IsNullOrWhiteSpace(scenarioFilter))
        {
            _scenarioFilter = new HashSet<string>(
                scenarioFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
        }

        _db = app.Services.GetRequiredService<DatabaseStore>();
        _settingsStore = app.Services.GetRequiredService<SettingsStore>();
        _styleProfileStore = app.Services.GetRequiredService<PersonalStyleProfileStore>();
        _mockLlama = app.Services.GetRequiredService<MockLlamaCppClient>();
        _mockRecorder = app.Services.GetRequiredService<MockAudioRecorder>();
        _mockArchive = app.Services.GetRequiredService<MockAudioArchiveStore>();
        _mockTextInjector = app.Services.GetRequiredService<MockTextInjector>();
        _mockTsf = app.Services.GetRequiredService<MockTsfBridge>();
        _mockHotkey = app.Services.GetRequiredService<MockHotkeyMonitor>();
        _mockSystem = app.Services.GetRequiredService<MockSystemServices>();
    }

    public async Task<int> RunAsync()
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch sw = Stopwatch.StartNew();

        Directory.CreateDirectory(_outputDirectory);
        _initialForegroundHwnd = Win32Native.GetForegroundWindow();

        _mainWindow = _app.MainWindow ?? throw new InvalidOperationException("MainWindow was not initialized.");
        _trackedHwnds.Add(_mainWindow.WindowHandle);

        // Seed deterministic isolated fixtures BEFORE preparing MainWindow off-screen.
        ReseedHealthyState();

        PrepareOffscreenWindow(_mainWindow.WindowHandle, MainWindow.DefaultWidthDip, MainWindow.DefaultHeightDip);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);

        await RunOverviewScenariosAsync();
        await RunHistoryScenariosAsync();
        await RunDictionaryScenariosAsync();
        await RunWritingStyleScenariosAsync();
        await RunSettingsScenariosAsync();
        await RunOnboardingScenariosAsync();
        await RunTrayScenariosAsync();
        await RunVoiceBarScenariosAsync();

        HideOffscreenWindow(_mainWindow.WindowHandle);

        sw.Stop();
        DateTimeOffset completedAt = DateTimeOffset.UtcNow;

        int passedCount = _reports.Count(static r => r.Passed);
        int failedCount = _reports.Count - passedCount;
        bool anyHijacked = _reports.Any(static r => r.ForegroundHijacked);
        bool allPassed = failedCount == 0 && !anyHijacked && _reports.Count > 0;

        WalkthroughRunReport finalReport = new(
            StartedAtUtc: startedAt,
            CompletedAtUtc: completedAt,
            DurationMs: sw.ElapsedMilliseconds,
            InitialForegroundHwnd: $"0x{_initialForegroundHwnd:X}",
            TotalScenarios: _reports.Count,
            PassedScenarios: passedCount,
            FailedScenarios: failedCount,
            AnyForegroundHijacked: anyHijacked,
            AllPassed: allPassed,
            Scenarios: _reports);

        string reportPath = Path.Combine(_outputDirectory, "walkthrough-report.json");
        string json = JsonSerializer.Serialize(finalReport, ReportJsonOptions);
        await File.WriteAllTextAsync(reportPath, json);

        return allPassed ? 0 : 1;
    }

    private bool ShouldRun(string scenarioName) =>
        _scenarioFilter is null || _scenarioFilter.Contains(scenarioName);

    private void ReseedHealthyState()
    {
        _mockSystem.MicPermissionGranted = true;
        _mockSystem.ProcessElevated = false;
        _mockSystem.AltGrLayout = false;
        _mockSystem.LaunchAtLoginEnabled = true;
        _mockTsf.RegistrationState = ImeRegistrationState.Enabled;
        _mockLlama.HealthState = LlamaHealthState.Ready;
        _mockLlama.IsOutdatedServer = false;
        _mockLlama.ServerVersion = "b5120 (2026-12-28)";
        _mockLlama.Models = FixtureCatalog.CreateDefaultServerModels().ToList();

        FixtureCatalog.SeedAll(_db, _settingsStore, _styleProfileStore, _mockArchive);
        AppSettings seededSettings = _settingsStore.Load();
        _vm.UpdateSettings(_ => seededSettings);
        _vm.ReloadAllData();
        _vm.ServerModels = _mockLlama.Models;
        _vm.IsOutdatedLlamaServer = false;
        _vm.LlamaServerVersion = _mockLlama.ServerVersion;
        _vm.ApplyWalkthroughState(
            serverState: ServerConnectionState.On,
            modelState: ModelCollectionState.Ready,
            imeState: ImeRegistrationState.Enabled,
            micGranted: true,
            isElevated: false,
            isAltGrLayout: false,
            styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
        _vm.DismissToast(commitPendingDelete: true);
        _vm.ClearSearch();
    }

    #region 1. Overview Scenarios

    private async Task RunOverviewScenariosAsync()
    {
        await NavigateMainToAsync(AppTab.Overview);
        ResizeOffscreenWindow(_mainWindow.WindowHandle, 1000, 680);
        SetTheme(AppAppearance.Light);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

        double defaultChartHeight = 124.0;

        if (ShouldRun("HomeLight"))
        {
            await ExecuteWindowScenarioAsync("HomeLight", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                defaultChartHeight = page.ChartPlotHeight;
                assert("Overview range label is 近 30 天听写", page.HeroRangeLabelText == "近 30 天听写", page.HeroRangeLabelText);
                assert("Overview has positive seeded total words", _vm.OverviewStats.TotalWords > 0, $"words={_vm.OverviewStats.TotalWords}");
                assert("Overview renders 4 recent dictations", _vm.RecentRecords.Count == 4, $"count={_vm.RecentRecords.Count}");
                assert("Overview renders 4 top apps", _vm.TopApps.Count == 4, $"count={_vm.TopApps.Count}");
                assert("No Need* banner visible when healthy", !page.IsBannerVisible);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("HomeDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("HomeDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("MainWindow ActualTheme is Dark", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("HomeNarrow"))
        {
            ResizeOffscreenWindow(_mainWindow.WindowHandle, 720, 680);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);
            await ExecuteWindowScenarioAsync("HomeNarrow", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("NavView collapses out of Expanded mode below 860px", _mainWindow.NavigationViewControl.DisplayMode != NavigationViewDisplayMode.Expanded, _mainWindow.NavigationViewControl.DisplayMode.ToString());
                assert("NavView overlay pane starts closed", !_mainWindow.NavigationViewControl.IsPaneOpen);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("StateNavOverlay"))
        {
            ResizeOffscreenWindow(_mainWindow.WindowHandle, 720, 680);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            _mainWindow.SetNavigationPaneOpen(true);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);

            await ExecuteWindowScenarioAsync("StateNavOverlay", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("NavView overlay pane expanded at 720px", _mainWindow.NavigationViewControl.IsPaneOpen);
                await Task.CompletedTask;
            });

            // Verify Esc collapses overlay pane cleanly
            bool escHandled = _mainWindow.HandleWalkthroughEscape();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            AppendPostAssertions("StateNavOverlay", [
                new("Esc handled while overlay nav open", escHandled),
                new("Esc collapsed overlay nav pane", !_mainWindow.NavigationViewControl.IsPaneOpen),
            ]);
        }

        if (ShouldRun("HomeMax"))
        {
            await ResizeMainWindowOffscreenAsync(1440, 852, expandNavPane: true);
            await ExecuteWindowScenarioAsync("HomeMax", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("Chart grows taller at 1440x852 vs 1000x680", page.ChartPlotHeight > defaultChartHeight + 40.0, $"max={page.ChartPlotHeight:0.#}, default={defaultChartHeight:0.#}");
                assert("NavView returns to Expanded mode at 1440px", _mainWindow.NavigationViewControl.DisplayMode == NavigationViewDisplayMode.Expanded);
                await Task.CompletedTask;
            });
        }

        await ResizeMainWindowOffscreenAsync(1000, 680, expandNavPane: true);

        if (ShouldRun("StateRange7"))
        {
            OverviewPage page = RequireActivePage<OverviewPage>();
            page.SetRangeDays(OverviewRangeDays.Seven);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateRange7", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Range switched to 7 days", _vm.OverviewRange == OverviewRangeDays.Seven);
                assert("Hero label reads 近 7 天听写", page.HeroRangeLabelText == "近 7 天听写", page.HeroRangeLabelText);
                assert("Chart displays exactly 7 bars", page.ChartVisibleBarCount == 7, $"bars={page.ChartVisibleBarCount}");
                await Task.CompletedTask;
            });

            page.SetRangeDays(OverviewRangeDays.Thirty);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("NeedMic"))
        {
            _vm.ApplyWalkthroughState(micGranted: false);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("NeedMic", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedMic banner active", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedMic && page.IsBannerVisible);
                await Task.CompletedTask;
            });
            _vm.ApplyWalkthroughState(micGranted: true);
        }

        if (ShouldRun("NeedServer"))
        {
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.Off);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("NeedServer", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedServer banner active", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedServer && page.IsBannerVisible);
                assert("NeedServer shows secondary 打开设置 button", page.IsBannerSecondaryVisible);
                await Task.CompletedTask;
            });
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On);
        }

        if (ShouldRun("NeedModel"))
        {
            _vm.ApplyWalkthroughState(modelState: ModelCollectionState.None);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("NeedModel", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedModel banner active", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedModel && page.IsBannerVisible);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("NeedModelRun"))
        {
            _vm.ApplyWalkthroughState(
                modelState: ModelCollectionState.Run,
                downloadSnapshot: FixtureCatalog.CreateRunningDownloadSnapshot(ModelPackKind.Full, 2.3, 43, 4));
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("NeedModelRun", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedModelRun banner active", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedModelRun && page.IsBannerVisible);
                assert("Progress bar visible at ~43%", page.IsBannerProgressVisible && page.BannerProgressValue >= 40.0 && page.BannerProgressValue <= 46.0, $"val={page.BannerProgressValue:0.#}");
                await Task.CompletedTask;
            });
            _vm.ApplyWalkthroughState(modelState: ModelCollectionState.Ready);
        }

        if (ShouldRun("NeedKey"))
        {
            _vm.UpdateSettings(static s => s with
            {
                HasReceivedRightFn = false,
                HideGlobeKeyNotice = false,
                DictationShortcuts = [ShortcutBinding.RightFn],
                TranslationShortcuts = [ShortcutBinding.RightFnShift],
            });
            _vm.ApplyWalkthroughState(isAltGrLayout: false);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("NeedKey", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedKey banner active", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedKey && page.IsBannerVisible);
                assert("Primary action says 改用右 Alt", page.BannerPrimaryLabel == "改用右 Alt", page.BannerPrimaryLabel);
                await Task.CompletedTask;
            });

            // Interactive click: switch to 右 Alt -> verify shortcuts + toast!
            await _vm.ExecuteOverviewBannerPrimaryActionAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            AppendPostAssertions("NeedKey", [
                new("Dictation shortcut switched to 右 Alt", _vm.Settings.PrimaryDictationShortcutDisplay == "右 Alt", _vm.Settings.PrimaryDictationShortcutDisplay),
                new("Translation shortcut switched to 右 Alt + Shift", _vm.Settings.PrimaryTranslationShortcutDisplay == "右 Alt + Shift", _vm.Settings.PrimaryTranslationShortcutDisplay),
                new("Toast shown after switching shortcut", _vm.IsToastVisible && _vm.ToastText.Contains("右 Alt", StringComparison.Ordinal), _vm.ToastText),
            ]);

            _vm.DismissToast(commitPendingDelete: true);
            _vm.UpdateSettings(static s => s with
            {
                HasReceivedRightFn = true,
                DictationShortcuts = [ShortcutBinding.RightFn],
                TranslationShortcuts = [ShortcutBinding.RightFnShift],
            });
        }

        if (ShouldRun("NeedIme"))
        {
            _vm.UpdateSettings(static s => s with { EnableLiveCursorDraft = true, HideIMENotice = false });
            _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.None);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("NeedIme", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("NeedIme banner active and dismissible", _vm.OverviewBanner?.Kind == OverviewBannerKind.NeedIme && page.IsBannerVisible && page.IsBannerDismissVisible);
                await Task.CompletedTask;
            });

            // Interactive click dismiss -> verify hidden
            _vm.DismissOverviewBanner();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            OverviewPage afterDismiss = RequireActivePage<OverviewPage>();
            AppendPostAssertions("NeedIme", [
                new("HideIMENotice persisted true after dismiss", _vm.Settings.HideIMENotice),
                new("NeedIme banner hidden after dismiss", !afterDismiss.IsBannerVisible && _vm.OverviewBanner is null),
            ]);

            _vm.UpdateSettings(static s => s with { HideIMENotice = false });
            _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.Enabled);
        }

        if (ShouldRun("StateSearch"))
        {
            _vm.SearchQuery = "Outlook";
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateSearch", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Search suggestions overlay opened for 'Outlook'", _vm.IsSearchSuggestionsOpen && _vm.SearchSuggestionGroups.Count > 0);
                assert("Suggestions include Outlook history match", _vm.FlatSearchSuggestions.Any(static s => s.Kind == SearchSuggestionKind.History && s.Subtitle == "Outlook"));
                await Task.CompletedTask;
            });

            // Test clicking a Settings suggestion navigates to target Settings subpage
            _vm.SearchQuery = "提示音";
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            SearchSuggestionItem? settingHit = _vm.FlatSearchSuggestions.FirstOrDefault(static s => s.Kind == SearchSuggestionKind.Settings);
            bool navigatedToAudio = false;
            if (settingHit is not null)
            {
                _vm.ActivateSearchSuggestion(settingHit);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
                navigatedToAudio = _vm.ActiveTab == AppTab.Settings && _vm.ActiveSettingsPane == SettingsPane.Audio;
            }

            AppendPostAssertions("StateSearch", [
                new("Global search found Settings suggestion for 提示音", settingHit is not null),
                new("Clicking Settings suggestion navigated to Settings › Audio", navigatedToAudio, $"{_vm.ActiveTab}/{_vm.ActiveSettingsPane}"),
            ]);

            await NavigateMainToAsync(AppTab.Overview);
        }

        if (ShouldRun("EmptyHome"))
        {
            await _vm.ClearAllHistoryAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("EmptyHome", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                OverviewPage page = RequireActivePage<OverviewPage>();
                assert("TotalWords is 0 on EmptyHome", _vm.OverviewStats.TotalWords == 0);
                assert("Recent & TopApps empty cards visible", page.IsRecentEmptyVisible && page.IsTopAppsEmptyVisible);
                await Task.CompletedTask;
            });

            ReseedHealthyState();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }
    }

    #endregion

    #region 2. History Scenarios

    private async Task RunHistoryScenariosAsync()
    {
        await NavigateMainToAsync(AppTab.History);
        ResizeOffscreenWindow(_mainWindow.WindowHandle, 1000, 680);
        SetTheme(AppAppearance.Light);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

        if (ShouldRun("HistoryLight"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            // Verify audio row hidden when AudioFile is empty
            DictationRecord? noAudioRec = _vm.AllHistoryRecords.FirstOrDefault(static r => !r.IsFailed && string.IsNullOrEmpty(r.AudioFile));
            bool audioHiddenOnEmpty = false;
            if (noAudioRec is not null)
            {
                page.SelectRecord(noAudioRec.Id);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
                audioHiddenOnEmpty = !page.IsAudioPlaybackRowVisible;
            }

            // Select primary dictation record with audio & test Diff view
            DictationRecord primaryRec = _vm.AllHistoryRecords.First(static r => r.AudioFile == FixtureCatalog.PrimaryDictationAudioFile);
            page.SelectRecord(primaryRec.Id);
            page.SetDetailViewMode(HistoryViewMode.Diff);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            bool diffComputed = _vm.SelectedHistoryDiffPieces.Count > 0;
            page.SetDetailViewMode(HistoryViewMode.Final);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("HistoryLight", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Audio playback row hidden when AudioFile is empty", audioHiddenOnEmpty);
                assert("Audio playback row visible when AudioFile is present", page.IsAudioPlaybackRowVisible);
                assert("Dictation Diff mode computes non-empty diff pieces", diffComputed);
                assert("Dictation view segmented has 3 options (成稿/对照/原话)", page.DetailViewSegmentedCount == 3, $"count={page.DetailViewSegmentedCount}");
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("HistoryDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("HistoryDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("History Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("HistoryNarrow"))
        {
            ResizeOffscreenWindow(_mainWindow.WindowHandle, 720, 680);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);
            await ExecuteWindowScenarioAsync("HistoryNarrow", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("History narrow breakpoint renders without compact failure", _mainWindow.NavigationViewControl.DisplayMode != NavigationViewDisplayMode.Expanded);
                await Task.CompletedTask;
            });
            await ResizeMainWindowOffscreenAsync(1000, 680, expandNavPane: true);
        }

        if (ShouldRun("HistoryLost"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            DictationRecord failedRec = _vm.AllHistoryRecords.First(static r => r.IsFailed);
            page.SelectRecord(failedRec.Id);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("HistoryLost", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Failed banner visible on unrecognized audio record", page.IsFailedBannerVisible);
                assert("Copy disabled and Retry enabled on failed record", !page.IsDetailCopyEnabled && page.IsFailedRetryEnabled);
                await Task.CompletedTask;
            });

            // Click 重新识别 -> verify transitions to recognized!
            bool ok = await _vm.RetranscribeHistoryRecordAsync(failedRec.Id);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            DictationRecord? after = _vm.SelectedHistoryRecord;
            AppendPostAssertions("HistoryLost", [
                new("RetranscribeHistoryRecordAsync succeeded", ok),
                new("Record transitioned from failed to recognized with final text", after is { IsFailed: false } && !string.IsNullOrWhiteSpace(after.FinalText)),
                new("Failed banner collapsed after recovery", !page.IsFailedBannerVisible),
            ]);
            _vm.DismissToast(commitPendingDelete: true);
        }

        if (ShouldRun("StateHistoryTrans"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            page.SetModeFilter(HistoryModeFilter.Translation);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateHistoryTrans", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                IReadOnlyList<string> labels = page.GetDetailViewSegmentedLabels();
                assert("Filtered records are exclusively Translation", _vm.FilteredHistoryRecords.Count >= 2 && _vm.FilteredHistoryRecords.All(static r => r.Mode == DictationMode.Translation));
                assert("Translation detail segmented contains only 成稿 and 原话", labels.Count == 2 && labels[0] == "成稿" && labels[1] == "原话", string.Join(",", labels));
                page.SetDetailViewMode(HistoryViewMode.Diff);
                assert("Selecting Diff on Translation auto-falls back to Final", _vm.SelectedHistoryViewMode == HistoryViewMode.Final);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("StateHistoryEdit"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            page.SetModeFilter(HistoryModeFilter.SelectionEdit);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateHistoryEdit", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Filtered records are exclusively SelectionEdit", _vm.FilteredHistoryRecords.Count >= 1 && _vm.FilteredHistoryRecords.All(static r => r.Mode == DictationMode.SelectionEdit));
                assert("3-section SelectionEdit header visible and segmented hidden", page.IsSelectionEditHeaderVisible && !page.IsDetailViewSegmentedVisible);
                assert("All 3 SelectionEdit text sections populated", !string.IsNullOrWhiteSpace(page.EditSelectedText) && !string.IsNullOrWhiteSpace(page.EditInstructionText) && !string.IsNullOrWhiteSpace(page.DetailBodyPlainText));
                await Task.CompletedTask;
            });

            page.SetModeFilter(HistoryModeFilter.All);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("StateHistoryIncognito"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            _vm.ToggleIncognitoMode();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateHistoryIncognito", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("AppSettings.IncognitoMode persisted true", _vm.Settings.IncognitoMode && _settingsStore.Load().IncognitoMode);
                assert("Incognito banner and toggle state visible", page.IsIncognitoBannerVisible && page.IsIncognitoToggleChecked);
                await Task.CompletedTask;
            });

            _vm.ToggleIncognitoMode();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("StateHistoryUndo"))
        {
            int countBefore = _vm.FilteredHistoryRecords.Count;
            long victimId = _vm.SelectedHistoryRecord!.Id;
            _vm.DeleteHistoryRecord(victimId);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateHistoryUndo", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Record soft-deleted from filtered list", _vm.FilteredHistoryRecords.Count == countBefore - 1);
                assert("5s Undo toast visible and positioned over detail pane", _vm.IsToastVisible && _vm.ToastHasUndo && _vm.IsToastHistoryDetailPositioned);
                await Task.CompletedTask;
            });

            _vm.TriggerUndo();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            AppendPostAssertions("StateHistoryUndo", [
                new("Undo restored deleted history record", _vm.FilteredHistoryRecords.Count == countBefore && _vm.FilteredHistoryRecords.Any(r => r.Id == victimId)),
            ]);
        }

        if (ShouldRun("StateHistoryClear"))
        {
            HistoryPage page = RequireActivePage<HistoryPage>();
            Task dialogTask = page.ShowClearAllDialogAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);

            await ExecuteWindowScenarioAsync("StateHistoryClear", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                ContentDialog? dlg = page.ActiveClearAllDialog;
                assert("Clear All ContentDialog is open", dlg is not null);
                assert("Clear All dialog default focus is Close (取消)", dlg is { DefaultButton: ContentDialogButton.Close, CloseButtonText: "取消", PrimaryButtonText: "清空" });
                await Task.CompletedTask;
            });

            await page.ConfirmClearAllForWalkthroughAsync();
            await dialogTask;
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            AppendPostAssertions("StateHistoryClear", [
                new("Confirming Clear All emptied all history records", _vm.AllHistoryRecords.Count == 0),
                new("Clear All also reset PersonalStyleProfile", _vm.StyleProfile.IsEmpty),
            ]);
        }

        if (ShouldRun("EmptyHistory"))
        {
            if (_vm.AllHistoryRecords.Count > 0)
            {
                await _vm.ClearAllHistoryAsync();
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            }

            await ExecuteWindowScenarioAsync("EmptyHistory", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                HistoryPage page = RequireActivePage<HistoryPage>();
                assert("Full empty state panel visible when history is empty", page.IsFullEmptyStateVisible);
                await Task.CompletedTask;
            });
        }

        ReseedHealthyState();
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
    }

    #endregion

    #region 3. Dictionary Scenarios

    private async Task RunDictionaryScenariosAsync()
    {
        await NavigateMainToAsync(AppTab.Dictionary);
        ResizeOffscreenWindow(_mainWindow.WindowHandle, 1000, 680);
        SetTheme(AppAppearance.Light);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

        if (ShouldRun("DictLight"))
        {
            DictionaryPage page = RequireActivePage<DictionaryPage>();

            await ExecuteWindowScenarioAsync("DictLight", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Dictionary loaded seeded entries", _vm.AllDictionaryEntries.Count >= 6);
                assert("Hotword with empty SpokenForm displays '—'", page.VisibleRows.Any(static r => string.IsNullOrEmpty(r.Entry.SpokenForm) && r.SpokenDisplay == "—"));
                assert("Export button enabled when entries exist", page.IsExportEnabled);

                // Source filter verification (全部 / 手动 / 自动学习)
                _vm.SetDictionaryFilterSource(DictionarySourceFilter.Manual);
                assert("Manual source filter returns only manual entries", _vm.FilteredDictionaryEntries.Count > 0 && _vm.FilteredDictionaryEntries.All(static e => e.Source == DictionaryEntrySource.Manual));
                _vm.SetDictionaryFilterSource(DictionarySourceFilter.AutoLearned);
                assert("AutoLearned source filter returns only auto-learned entries", _vm.FilteredDictionaryEntries.Count > 0 && _vm.FilteredDictionaryEntries.All(static e => e.Source == DictionaryEntrySource.AutoLearned));
                _vm.SetDictionaryFilterSource(DictionarySourceFilter.All);

                // Add entry validation (empty 写成 blocked -> valid saved at top!)
                int countBeforeAdd = _vm.AllDictionaryEntries.Count;
                (bool emptyBlocked, bool validEnabled, DictionaryEntry? added) = await page.RunWalkthroughEntryDialogFlowAsync(
                    existingEntry: null,
                    spoken: "普罗米修斯",
                    written: "Prometheus",
                    category: "监控",
                    notes: "时序指标");
                assert("Empty 写成 blocked from saving", emptyBlocked);
                assert("Valid entry enabled save and inserted at top", validEnabled && added is not null && _vm.AllDictionaryEntries.Count == countBeforeAdd + 1 && _vm.AllDictionaryEntries[0].WrittenForm == "Prometheus");

                // Edit entry flow
                if (added is not null)
                {
                    (_, _, DictionaryEntry? edited) = await page.RunWalkthroughEntryDialogFlowAsync(
                        existingEntry: added,
                        spoken: added.SpokenForm,
                        written: added.WrittenForm,
                        category: "可观测性",
                        notes: "已更新备注");
                    assert("Edit entry persisted updated category/notes", edited is not null && _vm.AllDictionaryEntries.Any(e => e.Id == added.Id && e.Category == "可观测性"));

                    // Delete + 5s Undo restore
                    _vm.DeleteDictionaryEntry(added.Id);
                    assert("Delete removed entry and opened Undo toast", _vm.AllDictionaryEntries.Count == countBeforeAdd && _vm.IsToastVisible && _vm.ToastHasUndo);
                    _vm.TriggerUndo();
                    assert("Undo restored deleted dictionary entry", _vm.AllDictionaryEntries.Count == countBeforeAdd + 1 && _vm.AllDictionaryEntries.Any(e => e.Id == added.Id));

                    // Clean up test entry before CSV round-trip
                    _vm.DeleteDictionaryEntry(added.Id);
                    _vm.DismissToast(commitPendingDelete: true);
                }

                // CSV Export/Import round-trip
                string exportedCsv = _vm.ExportDictionaryCsv();
                assert("CSV export produced non-empty RFC-4180 output", exportedCsv.Contains("Voice More", StringComparison.Ordinal) && exportedCsv.Contains("Silero VAD", StringComparison.Ordinal));
                int importedCount = _vm.ImportDictionaryCsv(exportedCsv + "\n\"格拉法纳\",\"Grafana\",\"监控\",\"看板\"");
                assert("CSV import deduplicated existing and added 1 new row", importedCount == 1, $"imported={importedCount}");
                int dupImportCount = _vm.ImportDictionaryCsv("\"格拉法纳\",\"Grafana\",\"监控\",\"看板\"");
                assert("Re-importing duplicate CSV row imports 0", dupImportCount == 0, $"dup={dupImportCount}");

                // Clean up imported test row & toast so screenshot matches clean fixture
                DictionaryEntry? grafana = _vm.AllDictionaryEntries.FirstOrDefault(static e => e.WrittenForm == "Grafana");
                if (grafana is not null)
                {
                    _vm.DeleteDictionaryEntry(grafana.Id);
                    _vm.DismissToast(commitPendingDelete: true);
                }
                else
                {
                    _vm.DismissToast(commitPendingDelete: true);
                }

                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            });
        }

        if (ShouldRun("DictDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("DictDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Dictionary Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("EmptyDict"))
        {
            foreach (DictionaryEntry e in _db.ListDictionaryEntries())
            {
                _db.DeleteDictionaryEntry(e.Id);
            }

            _vm.ReloadAllData();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("EmptyDict", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                DictionaryPage page = RequireActivePage<DictionaryPage>();
                assert("Empty dictionary state visible", page.IsTotalEmptyStateVisible);
                assert("Export button disabled when dictionary is empty", !page.IsExportEnabled);
                await Task.CompletedTask;
            });

            FixtureCatalog.SeedDictionary(_db);
            _vm.ReloadAllData();
            _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
        }
    }

    #endregion

    #region 4. Writing Style Scenarios

    private async Task RunWritingStyleScenariosAsync()
    {
        await NavigateMainToAsync(AppTab.WritingStyle);
        ResizeOffscreenWindow(_mainWindow.WindowHandle, 1000, 680);
        SetTheme(AppAppearance.Light);
        _vm.SetWritingStyleSubTab(WritingStyleSubTab.Scene);
        _vm.SetActiveWritingScene(WritingScene.Chat);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

        if (ShouldRun("StyleLight"))
        {
            WritingStylePage page = RequireActivePage<WritingStylePage>();

            await ExecuteWindowScenarioAsync("StyleLight", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                // Click all 5 scene cards & verify Chinese written examples + General fallback row
                WritingScene[] allScenes = [WritingScene.General, WritingScene.Chat, WritingScene.Email, WritingScene.Code, WritingScene.Document];
                foreach (WritingScene scene in allScenes)
                {
                    page.SelectSceneCardForWalkthrough(scene);
                    await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                    assert($"Scene {scene} displays exact Chinese written example", page.ExampleWrittenDisplay == scene.GetZhExampleWritten(), page.ExampleWrittenDisplay);
                    bool expectedFallback = scene == WritingScene.General;
                    assert($"Scene {scene} General fallback row visibility={expectedFallback}", page.IsGeneralFallbackVisible == expectedFallback);
                }

                // Edit 补充要求 on Weixin.exe & verify SQLite persistence
                page.SelectSceneCardForWalkthrough(WritingScene.Chat);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                string newInstruction = "尽量简短，不要感叹号";
                bool editedOk = page.EditRuleInstructionForWalkthrough("Weixin.exe", newInstruction);
                string persistedInstr = _db.ListAppStyleRules().First(static r => string.Equals(r.BundleId, "Weixin.exe", StringComparison.OrdinalIgnoreCase)).CustomInstruction;
                assert("Editing 补充要求 persisted to SQLite", editedOk && persistedInstr == newInstruction, persistedInstr);

                // Switch Feishu.exe scene from Chat -> Document and verify it relocates!
                bool movedOk = page.ChangeRuleSceneForWalkthrough("Feishu.exe", WritingScene.Document);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                bool leftChat = !_vm.ActiveSceneAppRules.Any(static r => string.Equals(r.BundleId, "Feishu.exe", StringComparison.OrdinalIgnoreCase));
                page.SelectSceneCardForWalkthrough(WritingScene.Document);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                bool enteredDoc = _vm.ActiveSceneAppRules.Any(static r => string.Equals(r.BundleId, "Feishu.exe", StringComparison.OrdinalIgnoreCase));
                assert("Switching app scene moved row from Chat to Document", movedOk && leftChat && enteredDoc);

                // Restore fixture rules & return to Chat for crisp screenshot
                FixtureCatalog.SeedAppStyleRules(_db);
                _vm.ReloadAllData();
                _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
                page.SelectSceneCardForWalkthrough(WritingScene.Chat);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            });
        }

        if (ShouldRun("StyleDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("StyleDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("WritingStyle Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("StateStyleEmail"))
        {
            WritingStylePage page = RequireActivePage<WritingStylePage>();
            page.SelectSceneCardForWalkthrough(WritingScene.Email);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("StateStyleEmail", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Email scene active with Outlook rule", _vm.ActiveWritingScene == WritingScene.Email && _vm.ActiveSceneAppRules.Any(static r => string.Equals(r.BundleId, "OUTLOOK.EXE", StringComparison.OrdinalIgnoreCase)));
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("HabitLight"))
        {
            _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
            _vm.SetWritingStyleSubTab(WritingStyleSubTab.Habit);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            WritingStylePage page = RequireActivePage<WritingStylePage>();
            await ExecuteWindowScenarioAsync("HabitLight", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("ProgressRing displays 72%", Math.Abs(page.StyleMatchRingValue - 72.0) < 0.1, $"val={page.StyleMatchRingValue}");
                assert("Title reads 72% 匹配您的写法", page.StyleMatchTitle == "72% 匹配您的写法", page.StyleMatchTitle);
                assert("Caption reads 已分析 148 条听写", page.StyleMatchCaption == "已分析 148 条听写", page.StyleMatchCaption);
                assert("3 localized style traits rendered", page.RenderedTraitCount == 3, $"traits={page.RenderedTraitCount}");
                await Task.CompletedTask;
            });

            // Interactive checks: toggle AutoLearn OFF -> "已暂停学习", Re-analyze -> toast "已更新"
            page.SetAutoLearnForWalkthrough(false);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool pausedOk = !_vm.Settings.EnablePersonalStyleLearning && page.StyleMatchCaption == "已暂停学习";
            page.SetAutoLearnForWalkthrough(true);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);

            await _vm.ReanalyzePersonalStyleAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool reanalyzedToastOk = _vm.IsToastVisible && _vm.ToastText == "已更新";
            _vm.DismissToast(commitPendingDelete: true);
            _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());

            AppendPostAssertions("HabitLight", [
                new("Toggling AutoLearn OFF shows 已暂停学习", pausedOk),
                new("Re-analyze personal style shows 已更新 toast", reanalyzedToastOk),
            ]);
        }

        if (ShouldRun("HabitDark"))
        {
            _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
            _vm.SetWritingStyleSubTab(WritingStyleSubTab.Habit);
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("HabitDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("My Habits Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("EmptyHabit"))
        {
            _vm.SetWritingStyleSubTab(WritingStyleSubTab.Habit);
            _vm.ResetPersonalStyle(showToast: true);
            bool resetToastOk = _vm.IsToastVisible && _vm.ToastText == "已重置";
            _vm.DismissToast(commitPendingDelete: true);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("EmptyHabit", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                WritingStylePage page = RequireActivePage<WritingStylePage>();
                assert("ResetPersonalStyle showed 已重置 toast", resetToastOk);
                assert("StyleProfile is empty & details panel collapsed", _vm.StyleProfile.IsEmpty && !page.IsHabitDetailsVisible && page.StyleMatchRingValue == 0.0);
                await Task.CompletedTask;
            });

            _vm.ApplyWalkthroughState(styleProfile: FixtureCatalog.CreateDefaultStyleProfile());
        }
    }

    #endregion

    #region 5. Settings Home & All 5 Subpages

    private async Task RunSettingsScenariosAsync()
    {
        await NavigateMainToSettingsAsync(SettingsPane.Home);
        ResizeOffscreenWindow(_mainWindow.WindowHandle, 1000, 680);
        SetTheme(AppAppearance.Light);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

        if (ShouldRun("SetHome"))
        {
            await ExecuteWindowScenarioAsync("SetHome", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                SettingsHomePage home = RequireActiveSettingsSubpage<SettingsHomePage>();
                assert("All 4 live issue cues hidden when system healthy", !home.IsGeneralCueVisible && !home.IsKeysCueVisible && !home.IsInputCueVisible && !home.IsModelsCueVisible);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("SetHomeDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetHomeDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Settings Home Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("SetHomeIssue"))
        {
            _vm.UpdateSettings(static s => s with { HasReceivedRightFn = false, EnableLiveCursorDraft = true });
            _vm.ApplyWalkthroughState(micGranted: false, imeState: ImeRegistrationState.None, serverState: ServerConnectionState.Off);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("SetHomeIssue", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                SettingsHomePage home = RequireActiveSettingsSubpage<SettingsHomePage>();
                assert("All 4 live issue cues visible on Settings Home", home.IsGeneralCueVisible && home.IsKeysCueVisible && home.IsInputCueVisible && home.IsModelsCueVisible);
                await Task.CompletedTask;
            });

            _vm.UpdateSettings(static s => s with { HasReceivedRightFn = true });
            _vm.ApplyWalkthroughState(micGranted: true, imeState: ImeRegistrationState.Enabled, serverState: ServerConnectionState.On, modelState: ModelCollectionState.Ready);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("SetNarrow"))
        {
            ResizeOffscreenWindow(_mainWindow.WindowHandle, 720, 680);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 3);
            await ExecuteWindowScenarioAsync("SetNarrow", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Settings Home renders cleanly at 720px narrow breakpoint", _mainWindow.NavigationViewControl.DisplayMode != NavigationViewDisplayMode.Expanded);
                await Task.CompletedTask;
            });
            await ResizeMainWindowOffscreenAsync(1000, 680, expandNavPane: true);
        }

        // --- Subpage 1: General ---
        await NavigateMainToSettingsAsync(SettingsPane.General);
        if (ShouldRun("SetGeneral"))
        {
            await ExecuteWindowScenarioAsync("SetGeneral", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                AssertBreadcrumb(assert, "常规");
                SettingsGeneralPage gen = RequireActiveSettingsSubpage<SettingsGeneralPage>();
                gen.SetKeepRunningForWalkthrough(false);
                gen.SetLearnDictForWalkthrough(false);
                gen.SelectAudioArchiveMaxForWalkthrough(250);
                AppSettings persisted = _settingsStore.Load();
                assert("General toggles & combos persisted immediately to settings.json",
                    !persisted.KeepRunningOnClose && !persisted.EnableAutoDictionaryLearning && persisted.AudioArchiveMaxMB == 250);

                // Restore defaults
                gen.SetKeepRunningForWalkthrough(true);
                gen.SetLearnDictForWalkthrough(true);
                gen.SelectAudioArchiveMaxForWalkthrough(500);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            });
        }

        if (ShouldRun("SetGeneralDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetGeneralDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Settings General Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        AssertAltLeftReturnsHome();

        // --- Subpage 2: Audio ---
        await NavigateMainToSettingsAsync(SettingsPane.Audio);
        if (ShouldRun("SetAudio"))
        {
            await ExecuteWindowScenarioAsync("SetAudio", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                AssertBreadcrumb(assert, "音频");
                SettingsAudioPage audio = RequireActiveSettingsSubpage<SettingsAudioPage>();
                assert("Audio level meter has exactly 44 vertical bars", audio.MeterBarElementCount == 44, $"bars={audio.MeterBarElementCount}");

                await _vm.ToggleMicLevelTestAsync();
                _mockRecorder.EmitSyntheticLevel(0.75f);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 2);
                assert("Mic level test started (button says 停止)", _vm.IsMicLevelTesting && audio.MicTestButtonLabel == "停止", audio.MicTestButtonLabel);

                await _vm.ToggleMicLevelTestAsync();
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                assert("Mic level test stopped (button says 测试)", !_vm.IsMicLevelTesting && audio.MicTestButtonLabel == "测试", audio.MicTestButtonLabel);

                audio.SelectBackgroundAudioForWalkthrough(BackgroundAudioProcessingMode.Raw);
                assert("BackgroundAudio Raw switches caption", audio.BackgroundAudioDescription == BackgroundAudioProcessingMode.Raw.GetZhCaption(), audio.BackgroundAudioDescription);
                audio.SelectBackgroundAudioForWalkthrough(BackgroundAudioProcessingMode.HybridAEC);
                assert("BackgroundAudio HybridAEC restores caption", audio.BackgroundAudioDescription == BackgroundAudioProcessingMode.HybridAEC.GetZhCaption(), audio.BackgroundAudioDescription);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            });
        }

        AssertAltLeftReturnsHome();

        // --- Subpage 3: Keys ---
        await NavigateMainToSettingsAsync(SettingsPane.Keys);
        if (ShouldRun("SetKeys"))
        {
            await ExecuteWindowScenarioAsync("SetKeys", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                AssertBreadcrumb(assert, "快捷键与翻译");
                SettingsKeysPage keys = RequireActiveSettingsSubpage<SettingsKeysPage>();
                assert("Right Fn warning hidden when Right Fn verified", !keys.IsRightFnWarningVisible);
                assert("Reset defaults disabled when at default bindings", !keys.IsResetKeysEnabled);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("SetKeysDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetKeysDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Settings Keys Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("SetKeyClash"))
        {
            _vm.UpdateSettings(static s => s with { HasReceivedRightFn = false });
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetKeyClash", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                SettingsKeysPage keys = RequireActiveSettingsSubpage<SettingsKeysPage>();
                assert("Right Fn warning InfoBar visible when unverified", keys.IsRightFnWarningVisible);
                await Task.CompletedTask;
            });
            _vm.UpdateSettings(static s => s with { HasReceivedRightFn = true });
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("StateKeyBad"))
        {
            SettingsKeysPage keys = RequireActiveSettingsSubpage<SettingsKeysPage>();
            keys.BeginWalkthroughRecorder(HotkeyMode.Dictation);
            HotkeyValidationResult ctrlC = keys.FeedWalkthroughRecorderKey(new RawKeyInputEvent(
                VirtualKey: 'C',
                ScanCode: 0x2E,
                IsExtended: false,
                IsKeyDown: true,
                ActiveModifiers: ModifierFlags.LeftCtrl));
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateKeyBad", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Ctrl+C rejected by HotkeyRecorderValidator", ctrlC.Status == HotkeyValidationStatus.Rejected, ctrlC.ErrorMessage);
                assert("Recorder stays in listening mode with inline error", keys.IsListening && !string.IsNullOrEmpty(keys.DictationNoteText), keys.DictationNoteText);
                await Task.CompletedTask;
            });

            // Reject standalone Left Ctrl (down -> up), stay listening
            _ = keys.FeedWalkthroughRecorderKey(new RawKeyInputEvent(ShortcutBinding.VkLControl, 0x1D, false, true, ModifierFlags.LeftCtrl));
            HotkeyValidationResult leftCtrlUp = keys.FeedWalkthroughRecorderKey(new RawKeyInputEvent(ShortcutBinding.VkLControl, 0x1D, false, false, ModifierFlags.None));
            bool leftCtrlRejectedAndListening = leftCtrlUp.Status == HotkeyValidationStatus.Rejected && keys.IsListening;

            // Accept F8 -> adds chip & exits listening
            HotkeyValidationResult f8Res = keys.FeedWalkthroughRecorderKey(new RawKeyInputEvent(ShortcutBinding.VkF1 + 7, 0x42, false, true, ModifierFlags.None));
            bool f8Accepted = f8Res.Status == HotkeyValidationStatus.Accepted && !keys.IsListening && _vm.Settings.DictationShortcuts.Count == 2;

            // Enforce >= 1 dictation chip
            ShortcutBinding f8Binding = _vm.Settings.DictationShortcuts[^1];
            keys.RemoveShortcutForWalkthrough(f8Binding, isTranslation: false);
            keys.RemoveShortcutForWalkthrough(_vm.Settings.DictationShortcuts[0], isTranslation: false);
            bool keptAtLeastOneChip = _vm.Settings.DictationShortcuts.Count == 1;

            // Add F8 again and verify 恢复默认 resets cleanly
            _vm.UpdateSettings(s => s with { DictationShortcuts = [.. s.DictationShortcuts, f8Binding] });
            keys.ResetKeysForWalkthrough();
            bool resetWorked = _vm.Settings.DictationShortcuts.Count == 1
                && _vm.Settings.DictationShortcuts[0].IsEquivalentTo(ShortcutBinding.RightFn)
                && !keys.IsResetKeysEnabled;

            // Target languages: add, move up, move down, remove
            keys.AddTargetLanguageForWalkthrough("fr");
            bool addedFr = _vm.Settings.TranslationTargetLanguages.Contains("fr");
            int frIdx = _vm.Settings.TranslationTargetLanguages.ToList().IndexOf("fr");
            keys.MoveTargetLanguageForWalkthrough(frIdx, -1);
            bool movedUp = _vm.Settings.TranslationTargetLanguages[frIdx - 1] == "fr";
            keys.MoveTargetLanguageForWalkthrough(frIdx - 1, 1);
            bool movedDown = _vm.Settings.TranslationTargetLanguages[frIdx] == "fr";
            keys.RemoveTargetLanguageForWalkthrough("fr");
            bool removedFr = !_vm.Settings.TranslationTargetLanguages.Contains("fr");

            AppendPostAssertions("StateKeyBad", [
                new("Left Ctrl rejected while staying in listening mode", leftCtrlRejectedAndListening),
                new("F8 accepted and appended dictation chip", f8Accepted),
                new("Dictation shortcuts enforces >= 1 chip", keptAtLeastOneChip),
                new("恢复默认 restores default Right Fn / Right Fn + Shift", resetWorked),
                new("Target language add / move up / move down / remove verified", addedFr && movedUp && movedDown && removedFr),
            ]);
        }

        AssertAltLeftReturnsHome();

        // --- Subpage 4: Input ---
        await NavigateMainToSettingsAsync(SettingsPane.Input);
        if (ShouldRun("SetInput"))
        {
            await ExecuteWindowScenarioAsync("SetInput", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                AssertBreadcrumb(assert, "输入");
                SettingsInputPage input = RequireActiveSettingsSubpage<SettingsInputPage>();

                // Verify all 3 live-cursor-draft captions & 3 IME states
                assert("Live caption state 1 (ON + IME Enabled)", input.LiveCursorDraftDescription == "草稿出现在光标处，松开后原地润色" && input.IsImeEnabledBadgeVisible);

                _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.Installed);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                assert("IME Installed shows 语言设置 without shield", input.ImeActionLabel == "语言设置" && !input.IsImeShieldVisible);

                _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.None);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                assert("Live caption state 2 (ON + IME None) & shield 安装…", input.LiveCursorDraftDescription == "启用输入法之前，草稿先显示在语音条里" && input.ImeActionLabel == "安装…" && input.IsImeShieldVisible);

                _vm.UpdateSettings(static s => s with { EnableLiveCursorDraft = false });
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
                assert("Live caption state 3 (OFF)", input.LiveCursorDraftDescription == "草稿显示在语音条里");

                // Restore healthy state for screenshot
                _vm.UpdateSettings(static s => s with { EnableLiveCursorDraft = true });
                _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.Enabled);
                await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            });
        }

        if (ShouldRun("SetInputDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetInputDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Settings Input Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("SetIme"))
        {
            _vm.UpdateSettings(static s => s with { EnableLiveCursorDraft = true });
            _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.None);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetIme", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                SettingsInputPage input = RequireActiveSettingsSubpage<SettingsInputPage>();
                assert("SetIme displays 安装… button with UAC shield", input.ImeActionLabel == "安装…" && input.IsImeShieldVisible);
                await Task.CompletedTask;
            });
            _vm.ApplyWalkthroughState(imeState: ImeRegistrationState.Enabled);
        }

        if (ShouldRun("StateSkipById"))
        {
            SettingsInputPage input = RequireActiveSettingsSubpage<SettingsInputPage>();
            int initialExcl = _vm.Settings.ImeExcludedBundleIDs.Count;
            input.OpenInlineExeEditorForWalkthrough("cursor.exe");
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("StateSkipById", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Inline exe editor visible", input.IsInlineExeEditorVisible);
                await Task.CompletedTask;
            });

            input.ConfirmInlineExeForWalkthrough();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool addedExe = _vm.Settings.ImeExcludedBundleIDs.Count == initialExcl + 1
                && _vm.Settings.ImeExcludedBundleIDs.Contains("cursor.exe", StringComparer.OrdinalIgnoreCase);

            input.RemoveExcludedRuleForWalkthrough("cursor.exe");
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool removedExe = _vm.Settings.ImeExcludedBundleIDs.Count == initialExcl;

            AppendPostAssertions("StateSkipById", [
                new("Inline exe confirm added cursor.exe", addedExe),
                new("Removing excluded exe restored original list", removedExe),
            ]);
        }

        AssertAltLeftReturnsHome();

        // --- Subpage 5: Models ---
        await NavigateMainToSettingsAsync(SettingsPane.Models);
        if (ShouldRun("SetModels"))
        {
            await ExecuteWindowScenarioAsync("SetModels", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                AssertBreadcrumb(assert, "AI 模型");
                SettingsModelsPage models = RequireActiveSettingsSubpage<SettingsModelsPage>();
                assert("No warning banners shown when local llama.cpp & models ready",
                    !models.IsOfflineBannerVisible && !models.IsModelDownloadBannerVisible && !models.IsRemoteBannerVisible && !models.IsOutdatedBannerVisible);
                await Task.CompletedTask;
            });
        }

        if (ShouldRun("SetModelsDark"))
        {
            SetTheme(AppAppearance.Dark);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            await ExecuteWindowScenarioAsync("SetModelsDark", _mainWindow.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
            {
                assert("Settings Models Dark theme active", _mainWindow.VisualRoot.ActualTheme == ElementTheme.Dark);
                await Task.CompletedTask;
            });
            SetTheme(AppAppearance.Light);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
        }

        if (ShouldRun("SetOffline"))
        {
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.Off);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            SettingsModelsPage models = RequireActiveSettingsSubpage<SettingsModelsPage>();
            await ExecuteWindowScenarioAsync("SetOffline", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Offline InfoBar visible", models.IsOfflineBannerVisible);
                await Task.CompletedTask;
            });

            models.TriggerCopyInstallCommandsForWalkthrough();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            AppendPostAssertions("SetOffline", [
                new("Copy command wrote to in-memory MockTextInjector", _mockTextInjector.LastCopiedText == "winget install llama.cpp\nllama service start", _mockTextInjector.LastCopiedText),
                new("Copy command showed 已复制命令 toast", _vm.IsToastVisible && _vm.ToastText == "已复制命令", _vm.ToastText),
            ]);
            _vm.DismissToast(commitPendingDelete: true);
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.Ready);
        }

        if (ShouldRun("SetNoModel"))
        {
            _mockLlama.Models = [];
            _vm.ServerModels = [];
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.None);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            SettingsModelsPage models = RequireActiveSettingsSubpage<SettingsModelsPage>();
            await ExecuteWindowScenarioAsync("SetNoModel", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Missing model InfoBar visible with 下载 button", models.IsModelDownloadBannerVisible && models.ModelDownloadActionLabel == "下载", models.ModelDownloadActionLabel);
                await Task.CompletedTask;
            });

            // Test download start -> pause -> resume
            await _vm.StartPackDownloadAsync(ModelPackKind.Full);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool startedRun = _vm.ModelDownloadState == ModelCollectionState.Run && models.ModelDownloadActionLabel == "暂停";

            await _vm.PauseModelDownloadAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool pausedStop = _vm.ModelDownloadState == ModelCollectionState.Stop && models.ModelDownloadActionLabel == "继续";

            await _vm.ResumeModelDownloadAsync();
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool resumedRun = _vm.ModelDownloadState == ModelCollectionState.Run;

            await _vm.PauseModelDownloadAsync();
            _mockLlama.Models = FixtureCatalog.CreateDefaultServerModels().ToList();
            _vm.ServerModels = _mockLlama.Models;
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.Ready);

            AppendPostAssertions("SetNoModel", [
                new("Start pack download transitioned to Run / 暂停", startedRun),
                new("Pause transitioned to Stop / 继续", pausedStop),
                new("Resume transitioned back to Run", resumedRun),
            ]);
        }

        if (ShouldRun("SetRemote"))
        {
            string prevUrl = _vm.Settings.LlamaBaseURL;
            _vm.UpdateSettings(static s => s with { LlamaBaseURL = "http://192.168.1.50:9931" });
            _vm.LlamaServerVersion = "b4200 (2025-11-01)";
            _vm.IsOutdatedLlamaServer = true;
            _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.Ready);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);

            await ExecuteWindowScenarioAsync("SetRemote", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                SettingsModelsPage models = RequireActiveSettingsSubpage<SettingsModelsPage>();
                assert("Remote address warning InfoBar visible", models.IsRemoteBannerVisible);
                assert("Outdated llama.cpp warning InfoBar visible", models.IsOutdatedBannerVisible);
                await Task.CompletedTask;
            });

            _vm.UpdateSettings(s => s with { LlamaBaseURL = prevUrl });
            _vm.IsOutdatedLlamaServer = false;
            _vm.LlamaServerVersion = _mockLlama.ServerVersion;
        }

        if (ShouldRun("StateModelCustom"))
        {
            SettingsModelsPage models = RequireActiveSettingsSubpage<SettingsModelsPage>();
            string prevLlm = _vm.Settings.LlmModelID;
            models.EnterCustomModelModeForWalkthrough(isAsr: false);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);

            // State 1: Empty
            models.SetCustomModelDraftForWalkthrough(isAsr: false, string.Empty);
            bool state1Empty = models.LlmModelStatusLabel == "继续使用原来的模型" && !models.IsLlmDownloadCustomVisible;

            // State 2: Bad format
            models.SetCustomModelDraftForWalkthrough(isAsr: false, "invalid-model-id");
            bool state2Format = models.LlmModelStatusLabel == "格式：作者/仓库名:量化" && !models.IsLlmDownloadCustomVisible;

            // State 3: Valid format, missing on server -> capture screenshot here!
            const string customId = "ggml-org/Qwen3-8B-GGUF:Q4_K_M";
            models.SetCustomModelDraftForWalkthrough(isAsr: false, customId);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot);
            bool state3Missing = models.LlmModelStatusLabel == "llama.cpp 上没有这个模型" && models.IsLlmDownloadCustomVisible;

            await ExecuteWindowScenarioAsync("StateModelCustom", _mainWindow.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
            {
                assert("Custom state 1 (empty) retains previous model caption", state1Empty);
                assert("Custom state 2 (bad format) shows format hint", state2Format);
                assert("Custom state 3 (missing) shows warning & 下载 button", state3Missing);
                await Task.CompletedTask;
            });

            // State 4: Downloading custom model (42%)
            _vm.ApplyWalkthroughState(downloadSnapshot: new ModelDownloadSnapshot(
                State: ModelCollectionState.Run,
                ActivePack: null,
                IsPackDownload: false,
                TotalGB: 5.0,
                DownloadedGB: 2.1,
                Percentage: 42,
                EstimatedMinutesRemaining: 4,
                WasUserPaused: false,
                Items:
                [
                    new(customId, customId, IsAsr: false, LlamaModelStatus.Downloading, 5.0, 2.1, 2_254_857_830, 5_368_709_120, IsCompleted: false),
                ]));
            models.SetCustomModelDraftForWalkthrough(isAsr: false, customId);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool state4Downloading = models.LlmModelStatusLabel == "正在下载 42%" && !models.IsLlmDownloadCustomVisible;

            // State 5: Present & loaded on server
            _vm.ApplyWalkthroughState(modelState: ModelCollectionState.Ready, downloadSnapshot: ModelDownloadSnapshot.Empty);
            List<LlamaModelInfo> withCustom = [.. _mockLlama.Models, new LlamaModelInfo(customId, LlamaModelStatus.Loaded, "chat", 5_368_709_120, 5_368_709_120)];
            _vm.ServerModels = withCustom;
            models.SetCustomModelDraftForWalkthrough(isAsr: false, customId);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
            bool state5Loaded = models.LlmModelStatusLabel == "已载入" && !models.IsLlmDownloadCustomVisible && _vm.Settings.LlmModelID == customId;

            AppendPostAssertions("StateModelCustom", [
                new("Custom state 4 (downloading) shows 正在下载 42%", state4Downloading),
                new("Custom state 5 (loaded) shows 已载入 & commits LlmModelID", state5Loaded),
            ]);

            // Restore preset mode & default LLM
            _vm.ServerModels = _mockLlama.Models;
            ModelPresetInfo defaultLlm = ModelPresetInfo.FindByShortOrFullId(prevLlm, isAsr: false) ?? ModelPresetInfo.LlmPresets[0];
            await models.SelectPresetModelForWalkthroughAsync(defaultLlm, isAsr: false);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 1);
        }

        AssertAltLeftReturnsHome();
    }

    private void AssertBreadcrumb(AssertFn assert, string expectedTitle)
    {
        SettingsShellPage shell = RequireActivePage<SettingsShellPage>();
        IReadOnlyList<string> titles = shell.BreadcrumbTitles;
        assert($"BreadcrumbBar shows 设置 › {expectedTitle}",
            shell.IsBreadcrumbVisible && titles.Count == 2 && titles[0] == "设置" && titles[1] == expectedTitle,
            string.Join(" › ", titles));
    }

    private void AssertAltLeftReturnsHome()
    {
        bool backed = _vm.NavigateBackFromSettingsSubpage();
        if (!backed || _vm.ActiveSettingsPane != SettingsPane.Home)
        {
            throw new InvalidOperationException($"Alt+Left navigation failed to return to Settings Home (backed={backed}, pane={_vm.ActiveSettingsPane}).");
        }
    }

    #endregion

    #region 6. OnboardingWindow Scenarios

    private async Task RunOnboardingScenariosAsync()
    {
        // Hide MainWindow while inspecting standalone OnboardingWindow
        HideOffscreenWindow(_mainWindow.WindowHandle);
        ReseedHealthyState();

        // First verify 4-step mode skips Step 2 when models are already Ready!
        OnboardingWindow fourStepCheck = new(_vm, skipCompletedModelStep: true);
        _trackedHwnds.Add(fourStepCheck.WindowHandle);
        bool fourStepSkippedModels = fourStepCheck.ActiveStepCount == 4 && !fourStepCheck.IncludesModelStep;
        fourStepCheck.Close();

        // Create 5-step onboarding window off-screen (WITHOUT Activate!)
        _vm.ApplyWalkthroughState(modelState: ModelCollectionState.None);
        OnboardingWindow guide = new(_vm, skipCompletedModelStep: false);
        _trackedHwnds.Add(guide.WindowHandle);
        guide.ApplyTheme(ElementTheme.Light);
        PrepareOffscreenWindow(guide.WindowHandle, OnboardingWindow.WindowWidthDip, OnboardingWindow.WindowHeightDip);
        await WaitForRenderTicksAsync(guide.VisualRoot, 3);

        try
        {
            if (ShouldRun("Guide1"))
            {
                _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, micGranted: true, imeState: ImeRegistrationState.Enabled, modelState: ModelCollectionState.None);
                guide.SetWalkthroughStep(OnboardingStep.Perm, includeModelStep: true, serverConnectFailed: false);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide1", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("4-step mode skips Step 2 when models are ready", fourStepSkippedModels);
                    assert("5-step mode includes Step 2 when models missing", guide.ActiveStepCount == 5 && guide.IncludesModelStep);
                    assert("下一步 button is enabled on Step 1", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("Guide1Dark"))
            {
                guide.ApplyTheme(ElementTheme.Dark);
                await WaitForRenderTicksAsync(guide.VisualRoot);
                await ExecuteWindowScenarioAsync("Guide1Dark", guide.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
                {
                    assert("Onboarding Dark theme active", guide.VisualRoot.ActualTheme == ElementTheme.Dark);
                    assert("下一步 button is enabled in Dark mode", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });
                guide.ApplyTheme(ElementTheme.Light);
                await WaitForRenderTicksAsync(guide.VisualRoot);
            }

            if (ShouldRun("Guide1Offline"))
            {
                _vm.ApplyWalkthroughState(serverState: ServerConnectionState.Off, micGranted: false, imeState: ImeRegistrationState.None);
                guide.SetWalkthroughStep(OnboardingStep.Perm, includeModelStep: true, serverConnectFailed: true);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide1Offline", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Offline install command InfoBar visible", guide.IsPermOfflineBannerVisible);
                    assert("下一步 is NEVER disabled even when offline & mic denied", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });

                _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, micGranted: true, imeState: ImeRegistrationState.Enabled);
            }

            if (ShouldRun("GuideModel"))
            {
                _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.None);
                _vm.SelectedModelPack = ModelPackKind.Full;
                guide.SetWalkthroughStep(OnboardingStep.Model, includeModelStep: true);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("GuideModel", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    string fullLabel = guide.ModelStartDownloadLabel;
                    guide.SetModelPackForWalkthrough(ModelPackKind.Lite);
                    await WaitForRenderTicksAsync(guide.VisualRoot, 1);
                    string liteLabel = guide.ModelStartDownloadLabel;
                    guide.SetModelPackForWalkthrough(ModelPackKind.Full);
                    await WaitForRenderTicksAsync(guide.VisualRoot, 1);

                    assert("Full <-> Lite pack toggle updates download size (5.3 GB <-> 2.2 GB)", fullLabel == "下载 5.3 GB" && liteLabel == "下载 2.2 GB", $"{fullLabel} / {liteLabel}");
                    assert("下一步 is NEVER disabled on Step 2 idle", guide.IsNextButtonEnabled);
                });
            }

            if (ShouldRun("GuideModelRun"))
            {
                _vm.ApplyWalkthroughState(
                    modelState: ModelCollectionState.Run,
                    downloadSnapshot: FixtureCatalog.CreateRunningDownloadSnapshot(ModelPackKind.Full, 2.3, 43, 4));
                guide.SetWalkthroughStep(OnboardingStep.Model, includeModelStep: true);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("GuideModelRun", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Download progress bar visible at 43%", guide.IsModelProgressVisible && Math.Abs(guide.ModelDownloadProgressValue - 43.0) < 0.5);
                    assert("下一步 is NEVER disabled during download", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("GuideModelCut"))
            {
                ModelDownloadSnapshot cutSnap = FixtureCatalog.CreateRunningDownloadSnapshot(ModelPackKind.Full, 2.3, 43, 4) with
                {
                    State = ModelCollectionState.Cut,
                };
                _vm.ApplyWalkthroughState(modelState: ModelCollectionState.Cut, downloadSnapshot: cutSnap);
                guide.SetWalkthroughStep(OnboardingStep.Model, includeModelStep: true);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("GuideModelCut", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Interrupted warning InfoBar visible with 继续下载", guide.IsModelWarningVisible && guide.ModelWarningActionLabel == "继续下载", guide.ModelWarningActionLabel);
                    assert("下一步 is NEVER disabled when download cut", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });

                _vm.ApplyWalkthroughState(modelState: ModelCollectionState.Ready);
            }

            if (ShouldRun("Guide2"))
            {
                guide.SetWalkthroughStep(OnboardingStep.Mic, includeModelStep: true);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide2", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Step 3 renders 31 microphone waveform bars", guide.MicBarCount == 31, $"bars={guide.MicBarCount}");
                    assert("下一步 is NEVER disabled on Step 3", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("Guide3"))
            {
                _vm.UpdateSettings(static s => s with
                {
                    HasReceivedRightFn = false,
                    DictationShortcuts = [ShortcutBinding.RightFn],
                    TranslationShortcuts = [ShortcutBinding.RightFnShift],
                });
                guide.SetWalkthroughStep(OnboardingStep.Keys, includeModelStep: true, keyTestStateOverride: OnboardingKeyTestState.Wait);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide3", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Step 4 waiting prompt reads 按一下右 Fn 试试", guide.KeysTestTitle == "按一下右 Fn 试试", guide.KeysTestTitle);
                    assert("下一步 is NEVER disabled on Step 4", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("Guide3Alt"))
            {
                guide.SetWalkthroughStep(OnboardingStep.Keys, includeModelStep: true, keyTestStateOverride: null);
                guide.TriggerKeysTestActionForWalkthrough();
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide3Alt", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Switching to 右 Alt updated primary dictation shortcut", _vm.Settings.PrimaryDictationShortcutDisplay == "右 Alt", _vm.Settings.PrimaryDictationShortcutDisplay);
                    assert("下一步 is NEVER disabled in Guide3Alt", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });

                // Restore 右 Fn via action button ("再试右 Fn")
                guide.TriggerKeysTestActionForWalkthrough();
                await WaitForRenderTicksAsync(guide.VisualRoot, 1);
                AppendPostAssertions("Guide3Alt", [
                    new("Restoring 右 Fn reverted primary dictation shortcut", _vm.Settings.PrimaryDictationShortcutDisplay == "右 Fn", _vm.Settings.PrimaryDictationShortcutDisplay),
                ]);
            }

            if (ShouldRun("StateGuideKeyOk"))
            {
                _vm.UpdateSettings(static s => s with { HasReceivedRightFn = false });
                guide.SetWalkthroughStep(OnboardingStep.Keys, includeModelStep: true, keyTestStateOverride: null);
                await WaitForRenderTicksAsync(guide.VisualRoot, 1);

                // Simulate physical Right Fn detection without recording!
                _mockHotkey.SimulateRightFnReceived(0x63, false);
                await WaitForRenderTicksAsync(guide.VisualRoot, 2);

                await ExecuteWindowScenarioAsync("StateGuideKeyOk", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Right Fn key detected and marked verified", _vm.HasReceivedRightFn);
                    assert("InfoBar shows 收到了 confirmation", guide.KeysTestTitle == "收到了", guide.KeysTestTitle);
                    assert("Key test did NOT start audio recording", !_mockRecorder.IsRecording);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("Guide4"))
            {
                _vm.ApplyWalkthroughState(serverState: ServerConnectionState.On, modelState: ModelCollectionState.Ready, micGranted: true);
                guide.SetWalkthroughStep(OnboardingStep.Play, includeModelStep: true, practicePhaseOverride: OnboardingPracticePhase.Done);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide4", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Final step button reads 开始使用 and is enabled", guide.NextButtonLabel == "开始使用" && guide.IsNextButtonEnabled);
                    assert("Practice hotkey button enabled when ready", guide.IsPlayHotkeyButtonEnabled);
                    await Task.CompletedTask;
                });
            }

            if (ShouldRun("Guide4Wait"))
            {
                _vm.ApplyWalkthroughState(
                    modelState: ModelCollectionState.Run,
                    downloadSnapshot: FixtureCatalog.CreateRunningDownloadSnapshot(ModelPackKind.Full, 2.3, 43, 4));
                guide.SetWalkthroughStep(OnboardingStep.Play, includeModelStep: true, practicePhaseOverride: OnboardingPracticePhase.Idle);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide4Wait", guide.VisualRoot, SurfaceTintKind.MicaLight, async assert =>
                {
                    assert("Step 5 blocked while models downloading", !guide.IsPlayHotkeyButtonEnabled && guide.PlayTipLabel.Contains("43%", StringComparison.Ordinal), guide.PlayTipLabel);
                    assert("开始使用 button is NEVER disabled even while blocked", guide.IsNextButtonEnabled);
                    await Task.CompletedTask;
                });

                _vm.ApplyWalkthroughState(modelState: ModelCollectionState.Ready);
            }

            if (ShouldRun("Guide4Dark"))
            {
                guide.ApplyTheme(ElementTheme.Dark);
                guide.SetWalkthroughStep(OnboardingStep.Play, includeModelStep: true, practicePhaseOverride: OnboardingPracticePhase.Done);
                await WaitForRenderTicksAsync(guide.VisualRoot);

                await ExecuteWindowScenarioAsync("Guide4Dark", guide.VisualRoot, SurfaceTintKind.MicaDark, async assert =>
                {
                    assert("Step 5 Dark theme active", guide.VisualRoot.ActualTheme == ElementTheme.Dark);
                    await Task.CompletedTask;
                });
            }
        }
        finally
        {
            HideOffscreenWindow(guide.WindowHandle);
            guide.Close();
        }
    }

    #endregion

    #region 7. TrayPanelWindow & TrayContextMenuWindow Scenarios

    private async Task RunTrayScenariosAsync()
    {
        ReseedHealthyState();

        TrayPanelWindow trayPanel = _app.Services.GetRequiredService<TrayPanelWindow>();
        TrayContextMenuWindow trayMenu = _app.Services.GetRequiredService<TrayContextMenuWindow>();
        _trackedHwnds.Add(trayPanel.WindowHandle);
        _trackedHwnds.Add(trayMenu.WindowHandle);

        trayPanel.SetSuppressDeactivateHide(true);
        trayPanel.ApplyTheme(ElementTheme.Light);
        int panelH = trayPanel.MeasurePreferredHeightDip();
        PrepareOffscreenWindow(trayPanel.WindowHandle, TrayPanelWindow.PanelWidthDip, panelH);
        await WaitForRenderTicksAsync(trayPanel.VisualRoot, 3);

        try
        {
            if (ShouldRun("TrayLight"))
            {
                await ExecuteWindowScenarioAsync("TrayLight", trayPanel.VisualRoot, SurfaceTintKind.AcrylicLight, async assert =>
                {
                    // Toggle all 6 quick-toggle tiles and verify 2-way sync with AppSettings!
                    bool orig0 = _vm.Settings.EnableLLMRewrite;
                    bool orig1 = _vm.Settings.EnableLiveCursorDraft;
                    bool orig2 = _vm.Settings.EnableSelectionEdit;
                    bool orig3 = _vm.Settings.EnableWhisperMode;
                    bool orig4 = _vm.Settings.IncognitoMode;
                    bool orig5 = _vm.Settings.EnableInteractionSounds;

                    for (int i = 0; i < 6; i++)
                    {
                        trayPanel.TriggerTileToggleForWalkthrough(i);
                    }

                    bool allToggled = _vm.Settings.EnableLLMRewrite == !orig0
                        && _vm.Settings.EnableLiveCursorDraft == !orig1
                        && _vm.Settings.EnableSelectionEdit == !orig2
                        && _vm.Settings.EnableWhisperMode == !orig3
                        && _vm.Settings.IncognitoMode == !orig4
                        && _vm.Settings.EnableInteractionSounds == !orig5;

                    for (int i = 0; i < 6; i++)
                    {
                        trayPanel.TriggerTileToggleForWalkthrough(i);
                    }

                    bool allRestored = _vm.Settings.EnableLLMRewrite == orig0
                        && _vm.Settings.EnableLiveCursorDraft == orig1
                        && _vm.Settings.EnableSelectionEdit == orig2
                        && _vm.Settings.EnableWhisperMode == orig3
                        && _vm.Settings.IncognitoMode == orig4
                        && _vm.Settings.EnableInteractionSounds == orig5;
                    assert("All 6 quick-toggle tiles sync 2-way with AppSettings", allToggled && allRestored);

                    // Switch translation language in tray
                    bool selectedJa = trayPanel.SelectLanguageMenuItemForWalkthrough("ja");
                    await WaitForRenderTicksAsync(trayPanel.VisualRoot, 1);
                    bool jaSynced = selectedJa && _vm.Settings.ActiveTranslationLanguageCode == "ja" && trayPanel.LanguageTriggerText == "翻译为 日语";
                    _ = trayPanel.SelectLanguageMenuItemForWalkthrough("en");
                    await WaitForRenderTicksAsync(trayPanel.VisualRoot, 1);
                    assert("Tray language switcher updates active translation language", jaSynced && _vm.Settings.ActiveTranslationLanguageCode == "en");

                    // Verify 上次结果 copy uses MockTextInjector (never real clipboard)
                    trayPanel.TriggerCopyLastResultForWalkthrough();
                    DictationRecord latestRec = _vm.AllHistoryRecords.First(static r => !r.IsFailed);
                    assert("上次结果 copy wrote latest record to MockTextInjector",
                        _mockTextInjector.LastCopiedText == latestRec.FinalText && trayPanel.IsCopyLastResultVisible);

                    // Verify empty hiding when history cleared
                    await _vm.ClearAllHistoryAsync();
                    trayPanel.RefreshBindingsForWalkthrough();
                    await WaitForRenderTicksAsync(trayPanel.VisualRoot, 1);
                    bool emptyHidden = trayPanel.LastResultDisplay == "还没有记录" && !trayPanel.IsCopyLastResultVisible;
                    assert("Empty history hides copy button & shows 还没有记录", emptyHidden);

                    // Restore fixture data & resting copy icon for clean screenshot
                    ReseedHealthyState();
                    trayPanel.ResetCopyFeedbackForWalkthrough();
                    trayPanel.RefreshBindingsForWalkthrough();
                    int refreshedH = trayPanel.MeasurePreferredHeightDip();
                    ResizeOffscreenWindow(trayPanel.WindowHandle, TrayPanelWindow.PanelWidthDip, refreshedH);
                    await WaitForRenderTicksAsync(trayPanel.VisualRoot, 2);
                });
            }

            if (ShouldRun("TrayDark"))
            {
                trayPanel.ApplyTheme(ElementTheme.Dark);
                await WaitForRenderTicksAsync(trayPanel.VisualRoot, 2);
                await ExecuteWindowScenarioAsync("TrayDark", trayPanel.VisualRoot, SurfaceTintKind.AcrylicDark, async assert =>
                {
                    assert("TrayPanel Dark theme active", trayPanel.VisualRoot.ActualTheme == ElementTheme.Dark);
                    await Task.CompletedTask;
                });
                trayPanel.ApplyTheme(ElementTheme.Light);
            }
        }
        finally
        {
            HideOffscreenWindow(trayPanel.WindowHandle);
        }

        if (ShouldRun("TrayMenu"))
        {
            trayMenu.SetSuppressDeactivateHide(true);
            trayMenu.ApplyTheme(ElementTheme.Light);
            int menuH = trayMenu.MeasurePreferredHeightDip();
            PrepareOffscreenWindow(trayMenu.WindowHandle, TrayContextMenuWindow.MenuWidthDip, menuH);
            await WaitForRenderTicksAsync(trayMenu.VisualRoot, 3);

            try
            {
                await ExecuteWindowScenarioAsync("TrayMenu", trayMenu.VisualRoot, SurfaceTintKind.AcrylicLight, async assert =>
                {
                    assert("TrayContextMenu exposes all 4 menu items", trayMenu.MenuItemCount == 4);
                    await Task.CompletedTask;
                });
            }
            finally
            {
                HideOffscreenWindow(trayMenu.WindowHandle);
            }
        }
    }

    #endregion

    #region 8. Direct2D Offscreen VoiceBar Scenarios (17 States + Selection-Edit Cards + Contact Sheets)

    private async Task RunVoiceBarScenariosAsync()
    {
        using VoiceBarRenderer renderer = new();
        IReadOnlyList<(string Key, string Label, VoiceBarState State)> entries = BuildAllVoiceBarStates();

        (string ScenarioName, VoiceBarThemeMode Mode, string FileName, uint CanvasArgb)[] modes =
        [
            ("BarLight", VoiceBarThemeMode.Light, "BarLight_actual.png", 0xFFEDF3F8u),
            ("BarDark", VoiceBarThemeMode.Dark, "BarDark_actual.png", 0xFF1A2027u),
            ("BarHighContrast", VoiceBarThemeMode.HighContrast, "BarHighContrast_actual.png", 0xFF0A0C10u),
        ];

        foreach ((string scenarioName, VoiceBarThemeMode mode, string sheetFileName, uint canvasArgb) in modes)
        {
            if (!ShouldRun(scenarioName))
            {
                continue;
            }

            List<WalkthroughAssertionRecord> assertions = [];
            List<string> layoutIssues = [];
            void Assert(string desc, bool cond, string? detail = null) =>
                assertions.Add(new WalkthroughAssertionRecord(desc, cond, cond ? null : detail));

            string subDir = Path.Combine(_outputDirectory, "voicebar", mode.ToString().ToLowerInvariant());
            Directory.CreateDirectory(subDir);

            List<(string Label, VoiceBarRenderResult Render)> rendered = [];
            VoiceBarThemeColors themeColors = VoiceBarThemeColors.ForMode(mode);

            foreach ((string key, string label, VoiceBarState state) in entries)
            {
                string individualPath = Path.Combine(subDir, $"{key}.png");
                VoiceBarRenderResult res = renderer.ExportPng(
                    filePath: individualPath,
                    state: state,
                    themeMode: mode,
                    dpiScale: 2.0f,
                    animationTimeSeconds: 0.45);
                rendered.Add((label, res));

                if (res.WidthPx <= 0 || res.HeightPx <= 0 || !File.Exists(individualPath))
                {
                    layoutIssues.Add($"VoiceBar state '{key}' failed to export valid PNG.");
                }
            }

            // Assertions on hit-testing, widths, and High Contrast zero-shadow
            VoiceBarRenderResult recordingRes = rendered[0].Render;
            Assert("Recording capsule is click-through (0 hit regions)", recordingRes.HitRegions.Count == 0);

            VoiceBarRenderResult keptRawRes = rendered.First(static r => r.Label.StartsWith("13.", StringComparison.Ordinal)).Render;
            AssertHitTarget(Assert, "KeptRaw ActionButton hit-test", keptRawRes, VoiceBarHitTarget.ActionButton);

            VoiceBarRenderResult errMicRes = rendered.First(static r => r.Label.StartsWith("14.", StringComparison.Ordinal)).Render;
            AssertHitTarget(Assert, "ErrorNoMicPermission ActionButton hit-test", errMicRes, VoiceBarHitTarget.ActionButton);

            VoiceBarRenderResult card400 = rendered[^2].Render;
            Assert("SelectionEditPreview (short hotkey) width is 400 DIP", MathF.Abs(card400.CapsuleWidthDip - 400.0f) < 0.5f, $"w={card400.CapsuleWidthDip}");
            AssertHitTarget(Assert, "Card400 Cancel hit-test", card400, VoiceBarHitTarget.Cancel);
            AssertHitTarget(Assert, "Card400 Continue hit-test", card400, VoiceBarHitTarget.Continue);
            AssertHitTarget(Assert, "Card400 Copy hit-test", card400, VoiceBarHitTarget.Copy);
            AssertHitTarget(Assert, "Card400 Replace hit-test", card400, VoiceBarHitTarget.Replace);
            Assert("Card400 has no Undo region when CanUndo=false", card400.HitRegions.All(static h => h.Target != VoiceBarHitTarget.Undo));

            VoiceBarRenderResult card460 = rendered[^1].Render;
            Assert("SelectionEditPreview (long hotkey) width is 460 DIP", MathF.Abs(card460.CapsuleWidthDip - 460.0f) < 0.5f, $"w={card460.CapsuleWidthDip}");
            AssertHitTarget(Assert, "Card460 Undo hit-test", card460, VoiceBarHitTarget.Undo);
            Assert("Card460 outside point hits None", card460.HitTest(1.0f, 1.0f) == VoiceBarHitTarget.None);

            // Done state must NEVER show "完成"
            VoiceBarRenderResult doneRes = renderer.Render(new VoiceBarState { Kind = VoiceBarStateKind.Done }, themeColors, dpiScale: 2.0f);
            Assert("Done state renders compact fade-out capsule without '完成' text", doneRes.CapsuleWidthDip < 90.0f, $"w={doneRes.CapsuleWidthDip}");

            if (mode == VoiceBarThemeMode.HighContrast)
            {
                Assert("HighContrast VoiceBar disables drop shadow", themeColors.ShadowOpacity == 0.0f);
            }

            string sheetPath = Path.Combine(_outputDirectory, sheetFileName);
            StitchVoiceBarContactSheet(sheetPath, $"VoiceBar · {mode}", rendered, canvasArgb, mode != VoiceBarThemeMode.Light);
            Assert("Contact sheet PNG generated", File.Exists(sheetPath) && new FileInfo(sheetPath).Length > 0);

            bool hijacked = VisualTreeAuditor.CheckForegroundHijacked(_trackedHwnds, out _);
            bool passed = assertions.All(static a => a.Passed) && layoutIssues.Count == 0 && !hijacked;
            _reports.Add(new WalkthroughScenarioReport(
                Name: scenarioName,
                Passed: passed,
                Assertions: assertions,
                LayoutIssues: layoutIssues,
                A11yIssues: [],
                ForegroundHijacked: hijacked,
                ScreenshotPath: sheetPath));
        }

        await Task.CompletedTask;
    }

    private static void AssertHitTarget(
        AssertFn assert,
        string description,
        VoiceBarRenderResult render,
        VoiceBarHitTarget expectedTarget)
    {
        VoiceBarHitRegion? region = render.HitRegions.Cast<VoiceBarHitRegion?>().FirstOrDefault(r => r!.Value.Target == expectedTarget);
        if (!region.HasValue)
        {
            assert(description, false, $"Missing hit region for {expectedTarget}");
            return;
        }

        float cx = (region.Value.Left + region.Value.Right) * 0.5f;
        float cy = (region.Value.Top + region.Value.Bottom) * 0.5f;
        VoiceBarHitTarget hit = render.HitTest(cx, cy);
        assert(description, hit == expectedTarget, $"got={hit}");
    }

    private static IReadOnlyList<(string Key, string Label, VoiceBarState State)> BuildAllVoiceBarStates() =>
    [
        ("01_recording", "01. Recording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.Recording,
            WaveformLevels = [0.28f, 0.52f, 0.84f, 0.60f, 0.96f, 0.72f, 0.86f, 0.45f, 0.25f],
        }),
        ("02_locked", "02. LockedRecording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.LockedRecording,
            IsLocked = true,
            ShowLockHint = true,
            HotkeyDisplay = "右 Fn",
            WaveformLevels = [0.35f, 0.62f, 0.78f, 0.48f, 0.88f, 0.66f, 0.74f, 0.40f, 0.30f],
        }),
        ("03_whisper", "03. WhisperRecording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.WhisperRecording,
            IsWhisper = true,
            WaveformLevels = [0.30f, 0.55f, 0.75f, 0.60f, 0.90f, 0.65f, 0.70f, 0.45f, 0.28f],
        }),
        ("04_translation", "04. TranslationRecording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.TranslationRecording,
            Mode = DictationMode.Translation,
            TargetLanguageBadge = "EN",
            ShowShiftLanguageTip = true,
            WaveformLevels = [0.25f, 0.50f, 0.80f, 0.62f, 0.92f, 0.68f, 0.75f, 0.42f, 0.24f],
        }),
        ("05_fallback_draft", "05. FallbackDraftRecording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.FallbackDraftRecording,
            DraftText = "明天周三哦不对周四下午三点在会议室同步一下新功能发布清单",
            WaveformLevels = [0.32f, 0.58f, 0.82f, 0.56f, 0.95f, 0.74f, 0.80f, 0.46f, 0.28f],
        }),
        ("06_selection_edit_rec", "06. SelectionEditRecording", new VoiceBarState
        {
            Kind = VoiceBarStateKind.SelectionEditRecording,
            Mode = DictationMode.SelectionEdit,
            DraftText = "改简短一点，语气正式一些",
            WaveformLevels = [0.26f, 0.48f, 0.76f, 0.54f, 0.88f, 0.62f, 0.72f, 0.38f, 0.22f],
        }),
        ("07_processing_fast", "07. Processing (Fast)", new VoiceBarState
        {
            Kind = VoiceBarStateKind.Processing,
            ShowSlowProcessingLabel = false,
        }),
        ("08_processing_slow", "08. Processing (Slow)", new VoiceBarState
        {
            Kind = VoiceBarStateKind.Processing,
            IsPolishingStage = true,
            ShowSlowProcessingLabel = true,
        }),
        ("09_preparing_models", "09. PreparingModels", new VoiceBarState
        {
            Kind = VoiceBarStateKind.PreparingModels,
        }),
        ("10_models_downloading", "10. ModelsDownloading", new VoiceBarState
        {
            Kind = VoiceBarStateKind.ModelsDownloading,
            DownloadPercent = 43,
        }),
        ("11_copied", "11. Copied", new VoiceBarState
        {
            Kind = VoiceBarStateKind.Copied,
        }),
        ("12_admin_copied", "12. AdminWindowCopied", new VoiceBarState
        {
            Kind = VoiceBarStateKind.AdminWindowCopied,
        }),
        ("13_kept_raw", "13. KeptRaw", new VoiceBarState
        {
            Kind = VoiceBarStateKind.KeptRaw,
            ActionButtonText = "复制成稿",
        }),
        ("14_err_no_mic", "14. ErrorNoMicPermission", new VoiceBarState
        {
            Kind = VoiceBarStateKind.ErrorNoMicPermission,
            ActionButtonText = "打开设置",
        }),
        ("15_err_no_models", "15. ErrorNoModels", new VoiceBarState
        {
            Kind = VoiceBarStateKind.ErrorNoModels,
            ActionButtonText = "打开设置",
        }),
        ("16_err_dl_incomplete", "16. ErrorDownloadIncomplete", new VoiceBarState
        {
            Kind = VoiceBarStateKind.ErrorDownloadIncomplete,
            ActionButtonText = "打开设置",
        }),
        ("17_err_server_offline", "17. ErrorServerUnreachable", new VoiceBarState
        {
            Kind = VoiceBarStateKind.ErrorServerUnreachable,
            ActionButtonText = "打开设置",
            ActionTargetSettingsPane = "models",
        }),
        ("18_selection_edit_400", "18. SelectionEdit Card (400px)", new VoiceBarState
        {
            Kind = VoiceBarStateKind.SelectionEditPreview,
            Mode = DictationMode.SelectionEdit,
            HotkeyDisplay = "右 Fn",
            ActivationMode = HotkeyActivationMode.HoldAndDoubleTapLock,
            SelectionEditInstructions = "改简短一点",
            SelectionEditResult = "本地推理架构现已支持离线语音识别与实时润色，平均响应耗时控制在 400 毫秒以内。",
            CanUndoSelectionEdit = false,
        }),
        ("19_selection_edit_460", "19. SelectionEdit Card (460px + Undo)", new VoiceBarState
        {
            Kind = VoiceBarStateKind.SelectionEditPreview,
            Mode = DictationMode.SelectionEdit,
            HotkeyDisplay = "Ctrl + Alt + F8",
            ActivationMode = HotkeyActivationMode.SingleTapToggle,
            SelectionEditInstructions = "改简短一点，语气更正式一些，保留关键性能指标",
            SelectionEditResult = "本地推理方案已全面支持离线语音识别与实时润色，平均延迟低于 400 毫秒，全程在本机完成，不依赖云端传输。",
            CanUndoSelectionEdit = true,
        }),
    ];

    private static unsafe void StitchVoiceBarContactSheet(
        string outputPath,
        string sheetTitle,
        IReadOnlyList<(string Label, VoiceBarRenderResult Render)> items,
        uint canvasArgb,
        bool isDarkCanvas)
    {
        const float dpiScale = 2.0f;
        const float dpi = 96.0f * dpiScale;
        const int cols = 4;
        const float pad = 28.0f;
        const float headerH = 44.0f;
        const float cellW = 460.0f;
        const float cellH = 108.0f;
        const float cellGap = 16.0f;
        const float bottomRowH = 260.0f;

        float totalW = pad * 2.0f + cols * cellW + (cols - 1) * cellGap;
        float totalH = pad * 2.0f + headerH + 4 * cellH + 3 * cellGap + 24.0f + bottomRowH;

        int widthPx = (int)Math.Ceiling(totalW * dpiScale);
        int heightPx = (int)Math.Ceiling(totalH * dpiScale);

        nint d2d = 0, dwrite = 0, wic = 0, wicBmp = 0, rt = 0, brush = 0, titleFmt = 0, labelFmt = 0;
        try
        {
            ThrowIfFailed(D2D1CreateFactory(0, IID_ID2D1Factory, 0, out d2d), "D2D1CreateFactory");
            ThrowIfFailed(DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED, IID_IDWriteFactory, out dwrite), "DWriteCreateFactory");
            wic = CreateWicFactory();
            wicBmp = Wic_CreateBitmap(wic, (uint)widthPx, (uint)heightPx);
            rt = D2DFactory_CreateWicBitmapRenderTarget(d2d, wicBmp, dpi);
            RT_SetAntialiasMode(rt, D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
            RT_SetTextAntialiasMode(rt, D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);

            D2D1ColorF textPrimary = isDarkCanvas ? D2D1ColorF.FromArgb(0xFFFFFFFFu) : D2D1ColorF.FromArgb(0xFF1A1A1Au);
            D2D1ColorF textSecondary = isDarkCanvas ? D2D1ColorF.FromArgb(0xB8FFFFFFu) : D2D1ColorF.FromArgb(0x99000000u);
            D2D1ColorF cellBorder = isDarkCanvas ? D2D1ColorF.FromArgb(0x24FFFFFFu) : D2D1ColorF.FromArgb(0x18000000u);
            D2D1ColorF cellFill = isDarkCanvas ? D2D1ColorF.FromArgb(0x14FFFFFFu) : D2D1ColorF.FromArgb(0x66FFFFFFu);

            brush = RT_CreateSolidColorBrush(rt, textPrimary);
            titleFmt = DWrite_CreateTextFormat(dwrite, "Segoe UI Variable Display", DWRITE_FONT_WEIGHT_SEMIBOLD, 20.0f);
            labelFmt = DWrite_CreateTextFormat(dwrite, "Segoe UI Variable Text", DWRITE_FONT_WEIGHT_REGULAR, 12.0f);

            RT_BeginDraw(rt);
            RT_Clear(rt, D2D1ColorF.FromArgb(canvasArgb));

            // Sheet header title
            DrawTextHelper(dwrite, rt, brush, sheetTitle, titleFmt, pad, pad, totalW - pad * 2, 32f, textPrimary);

            // 4x4 grid for capsule states 0..15
            float gridTop = pad + headerH;
            for (int i = 0; i < Math.Min(16, items.Count); i++)
            {
                int col = i % cols;
                int row = i / cols;
                float cx = pad + col * (cellW + cellGap);
                float cy = gridTop + row * (cellH + cellGap);
                DrawSheetCell(dwrite, rt, brush, labelFmt, cx, cy, cellW, cellH, items[i].Label, items[i].Render, cellFill, cellBorder, textSecondary, dpi);
            }

            // Bottom row: State 17 + 400px Card + 460px Card
            float row5Top = gridTop + 4 * cellH + 3 * cellGap + 24.0f;
            float[] bottomWidths = [440.0f, 680.0f, 740.0f];
            float curX = pad;
            for (int b = 0; b < 3 && 16 + b < items.Count; b++)
            {
                float bw = bottomWidths[b];
                DrawSheetCell(dwrite, rt, brush, labelFmt, curX, row5Top, bw, bottomRowH, items[16 + b].Label, items[16 + b].Render, cellFill, cellBorder, textSecondary, dpi);
                curX += bw + cellGap;
            }

            RT_EndDraw(rt);
            Wic_SaveBitmapAsPng(wic, wicBmp, (uint)widthPx, (uint)heightPx, outputPath);
        }
        finally
        {
            SafeRelease(ref labelFmt);
            SafeRelease(ref titleFmt);
            SafeRelease(ref brush);
            SafeRelease(ref rt);
            SafeRelease(ref wicBmp);
            SafeRelease(ref wic);
            SafeRelease(ref dwrite);
            SafeRelease(ref d2d);
        }
    }

    private static unsafe void DrawSheetCell(
        nint dwrite,
        nint rt,
        nint brush,
        nint labelFmt,
        float x,
        float y,
        float w,
        float h,
        string label,
        VoiceBarRenderResult render,
        D2D1ColorF cellFill,
        D2D1ColorF cellBorder,
        D2D1ColorF labelColor,
        float dpi)
    {
        D2D1_RECT_F rect = new(x, y, x + w, y + h);
        Brush_SetColor(brush, cellFill);
        RT_FillRoundedRectangle(rt, new D2D1_ROUNDED_RECT(rect, 8f, 8f), brush);
        Brush_SetColor(brush, cellBorder);
        RT_DrawRoundedRectangle(rt, new D2D1_ROUNDED_RECT(rect, 8f, 8f), brush, 1f);

        DrawTextHelper(dwrite, rt, brush, label, labelFmt, x + 12f, y + 8f, w - 24f, 18f, labelColor);

        nint bmp = RT_CreateBitmap(rt, (uint)render.WidthPx, (uint)render.HeightPx, render.BgraPixels, (uint)render.Stride, dpi);
        try
        {
            float availW = w - 16f;
            float availH = h - 30f;
            float scale = Math.Min(1.0f, Math.Min(availW / Math.Max(1f, render.WidthDip), availH / Math.Max(1f, render.HeightDip)));
            float drawW = render.WidthDip * scale;
            float drawH = render.HeightDip * scale;
            float dx = x + (w - drawW) * 0.5f;
            float dy = y + 26f + (availH - drawH) * 0.5f;
            RT_DrawBitmap(rt, bmp, new D2D1_RECT_F(dx, dy, dx + drawW, dy + drawH));
        }
        finally
        {
            Release(bmp);
        }
    }

    private static void DrawTextHelper(
        nint dwrite,
        nint rt,
        nint brush,
        string text,
        nint fmt,
        float x,
        float y,
        float w,
        float h,
        D2D1ColorF color)
    {
        nint layout = DWrite_CreateTextLayout(dwrite, text, fmt, w, h);
        try
        {
            Brush_SetColor(brush, color);
            RT_DrawTextLayout(rt, x, y, layout, brush, D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        finally
        {
            Release(layout);
        }
    }

    #endregion

    #region Scenario Execution, Off-Screen Win32 Harness & RenderTargetBitmap Capture

    private async Task ExecuteWindowScenarioAsync(
        string scenarioName,
        FrameworkElement visualRoot,
        SurfaceTintKind tint,
        Func<AssertFn, Task> runAssertions)
    {
        List<WalkthroughAssertionRecord> assertions = [];
        void Assert(string desc, bool cond, string? detail = null) =>
            assertions.Add(new WalkthroughAssertionRecord(desc, cond, cond ? null : detail));

        try
        {
            await runAssertions(Assert);
        }
        catch (Exception ex)
        {
            Assert($"Scenario body threw exception: {ex.GetType().Name}", false, ex.Message);
        }

        // Allow WinUI 3 implicit control animations (BrushTransition 167ms, ToggleSwitch, ProgressBar,
        // Expander expand, NavigationView selection indicator) to settle completely before capture.
        await Task.Delay(280);
        await WaitForRenderTicksAsync(visualRoot, 2);

        VisualAuditResult audit = VisualTreeAuditor.Audit(visualRoot, _trackedHwnds, includeOpenPopups: true);

        string screenshotPath = Path.Combine(_outputDirectory, $"{scenarioName}.png");
        try
        {
            await CaptureElementToPngAsync(visualRoot, tint, screenshotPath);
            Assert("Screenshot PNG captured", File.Exists(screenshotPath) && new FileInfo(screenshotPath).Length > 0);
        }
        catch (Exception ex)
        {
            Assert("Screenshot PNG captured", false, ex.Message);
        }

        bool passed = assertions.All(static a => a.Passed) && audit.Passed;
        _reports.Add(new WalkthroughScenarioReport(
            Name: scenarioName,
            Passed: passed,
            Assertions: assertions,
            LayoutIssues: audit.LayoutIssues,
            A11yIssues: audit.A11yIssues,
            ForegroundHijacked: audit.ForegroundHijacked,
            ScreenshotPath: File.Exists(screenshotPath) ? screenshotPath : null));
    }

    private void AppendPostAssertions(string scenarioName, IReadOnlyList<WalkthroughAssertionRecord> extra)
    {
        int idx = _reports.FindIndex(r => string.Equals(r.Name, scenarioName, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        WalkthroughScenarioReport existing = _reports[idx];
        List<WalkthroughAssertionRecord> combined = [.. existing.Assertions, .. extra];
        bool hijacked = existing.ForegroundHijacked || VisualTreeAuditor.CheckForegroundHijacked(_trackedHwnds, out _);
        bool passed = combined.All(static a => a.Passed)
            && existing.LayoutIssues.Count == 0
            && existing.A11yIssues.Count == 0
            && !hijacked;

        _reports[idx] = existing with
        {
            Assertions = combined,
            ForegroundHijacked = hijacked,
            Passed = passed,
        };
    }

    private async Task NavigateMainToAsync(AppTab tab)
    {
        _vm.NavigateToTab(tab);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 2);
    }

    private async Task NavigateMainToSettingsAsync(SettingsPane pane)
    {
        _vm.NavigateToSettings(pane);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 2);
    }

    private void SetTheme(AppAppearance appearance)
    {
        _vm.SetAppearance(appearance);
        _app.ApplyThemeToAllWindows(appearance);
    }

    private TPage RequireActivePage<TPage>() where TPage : Page =>
        _mainWindow.ActiveContentPage as TPage
        ?? throw new InvalidOperationException($"Expected active page {typeof(TPage).Name}, got {_mainWindow.ActiveContentPage?.GetType().Name ?? "null"}.");

    private TSubpage RequireActiveSettingsSubpage<TSubpage>() where TSubpage : Page
    {
        SettingsShellPage shell = RequireActivePage<SettingsShellPage>();
        return shell.ActiveSubpage as TSubpage
            ?? throw new InvalidOperationException($"Expected active settings subpage {typeof(TSubpage).Name}, got {shell.ActiveSubpage?.GetType().Name ?? "null"}.");
    }

    private static void PrepareOffscreenWindow(nint hwnd, int widthDip, int heightDip)
    {
        if (hwnd == 0)
        {
            return;
        }

        ApplyNoActivateToolWindowStyles(hwnd);

        uint dpi = Win32Native.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int widthPx = (int)Math.Round(widthDip * scale);
        int heightPx = (int)Math.Round(heightDip * scale);

        Win32Native.SetWindowPos(
            hwnd,
            0,
            OffscreenX,
            OffscreenY,
            widthPx,
            heightPx,
            Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOZORDER | SWP_FRAMECHANGED);

        Win32Native.ShowWindow(hwnd, Win32Native.SW_SHOWNOACTIVATE);
    }

    private async Task ResizeMainWindowOffscreenAsync(int widthDip, int heightDip, bool expandNavPane)
    {
        ResizeOffscreenWindow(_mainWindow.WindowHandle, widthDip, heightDip);
        await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 2);
        if (expandNavPane)
        {
            _mainWindow.SetNavigationPaneOpen(true);
            await WaitForRenderTicksAsync(_mainWindow.VisualRoot, 2);
        }
    }

    private static void ResizeOffscreenWindow(nint hwnd, int widthDip, int heightDip)
    {
        if (hwnd == 0)
        {
            return;
        }

        ApplyNoActivateToolWindowStyles(hwnd);

        uint dpi = Win32Native.GetDpiForWindow(hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int widthPx = (int)Math.Round(widthDip * scale);
        int heightPx = (int)Math.Round(heightDip * scale);

        Win32Native.SetWindowPos(
            hwnd,
            0,
            OffscreenX,
            OffscreenY,
            widthPx,
            heightPx,
            Win32Native.SWP_NOACTIVATE | Win32Native.SWP_NOZORDER | SWP_FRAMECHANGED);
    }

    private static void HideOffscreenWindow(nint hwnd)
    {
        if (hwnd != 0)
        {
            Win32Native.ShowWindow(hwnd, Win32Native.SW_HIDE);
        }
    }

    private static void ApplyNoActivateToolWindowStyles(nint hwnd)
    {
        nint exStyle = Win32Native.GetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE);
        nuint updated = (((nuint)(long)exStyle) | Win32Native.WS_EX_NOACTIVATE | Win32Native.WS_EX_TOOLWINDOW) & ~(nuint)WS_EX_APPWINDOW;
        Win32Native.SetWindowLongPtr(hwnd, Win32Native.GWL_EXSTYLE, (nint)(long)updated);
    }

    private static async Task WaitForRenderTicksAsync(FrameworkElement root, int ticks = 2)
    {
        root.UpdateLayout();

        for (int i = 0; i < ticks; i++)
        {
            TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRendering(object? sender, object args) => tcs.TrySetResult(true);

            CompositionTarget.Rendering += OnRendering;
            try
            {
                using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(180));
                using CancellationTokenRegistration reg = timeout.Token.Register(() => tcs.TrySetResult(false));
                await tcs.Task;
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }
        }

        await YieldDispatcherAsync();
        root.UpdateLayout();
    }

    private static Task YieldDispatcherAsync()
    {
        DispatcherQueue? dq = DispatcherQueue.GetForCurrentThread();
        if (dq is null)
        {
            return Task.CompletedTask;
        }

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        dq.TryEnqueue(DispatcherQueuePriority.Low, () => tcs.TrySetResult(true));
        return tcs.Task;
    }

    private static async Task CaptureElementToPngAsync(
        FrameworkElement rootElement,
        SurfaceTintKind tint,
        string outputPath)
    {
        RenderTargetBitmap rtb = new();
        await rtb.RenderAsync(rootElement);
        IBuffer pixelBuffer = await rtb.GetPixelsAsync();
        byte[] fgPixels = pixelBuffer.ToArray();
        int widthPx = rtb.PixelWidth;
        int heightPx = rtb.PixelHeight;

        if (widthPx <= 0 || heightPx <= 0 || fgPixels.Length < widthPx * heightPx * 4)
        {
            throw new InvalidOperationException($"RenderTargetBitmap returned empty image ({widthPx}x{heightPx}).");
        }

        double scale = rootElement.XamlRoot?.RasterizationScale ?? 1.0;
        double dpi = 96.0 * scale;

        (byte bgB, byte bgG, byte bgR, bool roundCorners) = tint switch
        {
            SurfaceTintKind.MicaDark => ((byte)0x27, (byte)0x20, (byte)0x1A, false),
            SurfaceTintKind.AcrylicLight => ((byte)0xFA, (byte)0xF6, (byte)0xF2, true),
            SurfaceTintKind.AcrylicDark => ((byte)0x32, (byte)0x2A, (byte)0x24, true),
            _ => ((byte)0xF8, (byte)0xF3, (byte)0xED, false), // MicaLight #EDF3F8
        };

        byte[] composited = new byte[widthPx * heightPx * 4];
        CompositeOverBackdrop(fgPixels, composited, widthPx, heightPx, bgB, bgG, bgR, roundCorners ? (float)(8.0 * scale) : 0f);

        // Composite any open XAML popups (such as ContentDialog) onto the captured frame.
        if (rootElement.XamlRoot is { } xamlRoot)
        {
            IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot);
            for (int p = popups.Count - 1; p >= 0; p--)
            {
                Popup popup = popups[p];
                if (!popup.IsOpen || popup.Child is not FrameworkElement popupFe || popupFe.ActualWidth <= 0 || popupFe.ActualHeight <= 0)
                {
                    continue;
                }

                try
                {
                    RenderTargetBitmap popupRtb = new();
                    await popupRtb.RenderAsync(popupFe);
                    IBuffer popupBuf = await popupRtb.GetPixelsAsync();
                    byte[] popupPixels = popupBuf.ToArray();

                    int offsetX = 0;
                    int offsetY = 0;
                    try
                    {
                        GeneralTransform tr = popupFe.TransformToVisual(rootElement);
                        Windows.Foundation.Point origin = tr.TransformPoint(new Windows.Foundation.Point(0, 0));
                        offsetX = (int)Math.Round(origin.X * scale);
                        offsetY = (int)Math.Round(origin.Y * scale);
                    }
                    catch
                    {
                        offsetX = (int)Math.Round(popup.HorizontalOffset * scale);
                        offsetY = (int)Math.Round(popup.VerticalOffset * scale);
                    }

                    AlphaBlendOverlay(
                        composited,
                        widthPx,
                        heightPx,
                        popupPixels,
                        popupRtb.PixelWidth,
                        popupRtb.PixelHeight,
                        offsetX,
                        offsetY);
                }
                catch
                {
                    // Skip non-renderable transient popups.
                }
            }
        }

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using FileStream fs = File.Create(outputPath);
        using IRandomAccessStream ras = fs.AsRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, ras);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)widthPx,
            (uint)heightPx,
            dpi,
            dpi,
            composited);
        await encoder.FlushAsync();
    }

    private static void CompositeOverBackdrop(
        byte[] fg,
        byte[] dst,
        int width,
        int height,
        byte bgB,
        byte bgG,
        byte bgR,
        float cornerRadiusPx)
    {
        bool clipRounded = cornerRadiusPx > 0.5f;
        float halfW = width * 0.5f;
        float halfH = height * 0.5f;
        float r = Math.Min(cornerRadiusPx, Math.Min(halfW, halfH));
        float innerHalfW = Math.Max(0f, halfW - r);
        float innerHalfH = Math.Max(0f, halfH - r);

        for (int y = 0; y < height; y++)
        {
            float qy = clipRounded ? Math.Max(MathF.Abs((y + 0.5f) - halfH) - innerHalfH, 0f) : 0f;
            float dy = clipRounded ? MathF.Abs((y + 0.5f) - halfH) - innerHalfH : 0f;
            int rowStart = y * width * 4;

            for (int x = 0; x < width; x++)
            {
                int i = rowStart + x * 4;
                int fB = fg[i];
                int fG = fg[i + 1];
                int fR = fg[i + 2];
                int fA = fg[i + 3];

                int invA = 255 - fA;
                int outB = Math.Clamp(fB + ((bgB * invA + 127) / 255), 0, 255);
                int outG = Math.Clamp(fG + ((bgG * invA + 127) / 255), 0, 255);
                int outR = Math.Clamp(fR + ((bgR * invA + 127) / 255), 0, 255);

                if (clipRounded)
                {
                    float dx = MathF.Abs((x + 0.5f) - halfW) - innerHalfW;
                    float qx = Math.Max(dx, 0f);
                    float sdf = MathF.Sqrt(qx * qx + qy * qy) + Math.Min(Math.Max(dx, dy), 0f) - r;
                    float cov = Math.Clamp(0.5f - sdf, 0f, 1f);
                    if (cov < 0.999f)
                    {
                        dst[i] = (byte)MathF.Round(outB * cov);
                        dst[i + 1] = (byte)MathF.Round(outG * cov);
                        dst[i + 2] = (byte)MathF.Round(outR * cov);
                        dst[i + 3] = (byte)MathF.Round(255f * cov);
                        continue;
                    }
                }

                dst[i] = (byte)outB;
                dst[i + 1] = (byte)outG;
                dst[i + 2] = (byte)outR;
                dst[i + 3] = 255;
            }
        }
    }

    private static void AlphaBlendOverlay(
        byte[] dst,
        int dstW,
        int dstH,
        byte[] src,
        int srcW,
        int srcH,
        int offsetX,
        int offsetY)
    {
        for (int sy = 0; sy < srcH; sy++)
        {
            int dy = sy + offsetY;
            if (dy < 0 || dy >= dstH)
            {
                continue;
            }

            int srcRow = sy * srcW * 4;
            int dstRow = dy * dstW * 4;
            for (int sx = 0; sx < srcW; sx++)
            {
                int dx = sx + offsetX;
                if (dx < 0 || dx >= dstW)
                {
                    continue;
                }

                int si = srcRow + sx * 4;
                int sA = src[si + 3];
                if (sA == 0)
                {
                    continue;
                }

                int di = dstRow + dx * 4;
                int invA = 255 - sA;
                dst[di] = (byte)Math.Clamp(src[si] + ((dst[di] * invA + 127) / 255), 0, 255);
                dst[di + 1] = (byte)Math.Clamp(src[si + 1] + ((dst[di + 1] * invA + 127) / 255), 0, 255);
                dst[di + 2] = (byte)Math.Clamp(src[si + 2] + ((dst[di + 2] * invA + 127) / 255), 0, 255);
                dst[di + 3] = (byte)Math.Clamp(sA + ((dst[di + 3] * invA + 127) / 255), 0, 255);
            }
        }
    }

    #endregion
}

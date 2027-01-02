using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using VoiceMore.App.Helpers;
using VoiceMore.App.Services;
using VoiceMore.Core.Context;
using VoiceMore.Core.Engines;
using VoiceMore.Core.Input;
using VoiceMore.Core.Models;
using VoiceMore.Core.Personalization;
using VoiceMore.Core.Storage;
using VoiceMore.Core.Workflow;

namespace VoiceMore.App.ViewModels;

/// <summary>
/// Central UI state and command coordinator for Voice More Windows.
/// Shared across <see cref="MainWindow"/>, all pages, Settings, Onboarding, and Tray windows.
/// </summary>
public sealed class AppViewModel : ObservableObject, IDisposable
{
    public const string AppVersionString = "0.2.0";
    public const string GitHubRepositoryUrl = "https://github.com/moooyo/voiceMore";

    private readonly SettingsStore _settingsStore;
    private readonly DatabaseStore _database;
    private readonly ISystemServices _systemServices;
    private readonly IAudioDeviceManager _audioDeviceManager;
    private readonly IAudioRecorder _audioRecorder;
    private readonly IAudioArchiveStore _audioArchiveStore;
    private readonly IAudioPlaybackController _audioPlaybackController;
    private readonly IContextCapture _contextCapture;
    private readonly ITextInjector _textInjector;
    private readonly ITsfBridge _tsfBridge;
    private readonly IHotkeyMonitor _hotkeyMonitor;
    private readonly ILlamaCppClient _llamaClient;
    private readonly ModelDownloadManager _modelDownloadManager;
    private readonly StreamingASREngine _asrEngine;
    private readonly RewriteLLMEngine _llmEngine;
    private readonly DictationPipelineCoordinator _coordinator;
    private readonly PersonalStyleProfileStore _styleProfileStore;

    private DispatcherQueue? _dispatcherQueue;
    private bool _isInitialized;
    private bool _disposed;

    // Raw cached records from SQLite (before soft-delete & query filtering)
    private List<DictationRecord> _rawHistoryRecords = [];
    private List<DictionaryEntry> _rawDictionaryEntries = [];
    private List<AppStyleRule> _rawAppStyleRules = [];

    // Navigation & shell state
    private AppTab _activeTab = AppTab.Overview;
    private SettingsPane _activeSettingsPane = SettingsPane.Home;
    private SettingsPane? _previousSettingsPane;
    private bool _isWindowActive = true;
    private bool _isRecordingHotkey;
    private bool _isNavigationPaneOpen = true;
    private string _searchQuery = string.Empty;
    private bool _isSearchSuggestionsOpen;
    private IReadOnlyList<SearchSuggestionGroup> _searchSuggestionGroups = [];
    private IReadOnlyList<SearchSuggestionItem> _flatSearchSuggestions = [];

    // Settings & live system status
    private AppSettings _settings;
    private bool _launchAtLogin;
    private ServerConnectionState _serverState = ServerConnectionState.Wait;
    private bool _isOutdatedLlamaServer;
    private string? _llamaServerVersion;
    private IReadOnlyList<LlamaModelInfo> _serverModels = [];
    private ModelCollectionState _modelDownloadState = ModelCollectionState.None;
    private ModelPackKind _selectedModelPack = ModelPackKind.Full;
    private ModelDownloadSnapshot _downloadSnapshot = ModelDownloadSnapshot.Empty;
    private ImeRegistrationState _imeState = ImeRegistrationState.None;
    private bool _micGranted = true;
    private bool _isElevated;
    private bool _isAltGrLayout;
    private long _audioArchiveUsedBytes;
    private IReadOnlyList<AudioInputDevice> _audioInputDevices = [];
    private bool _isMicLevelTesting;
    private float _currentMicLevel;

    // Computed status & banners
    private AppStatusInfo _appStatus;
    private OverviewBannerInfo? _overviewBanner;
    private SettingsCueInfo? _settingsModelsCue;

    // Overview analytics
    private OverviewRangeDays _overviewRange = OverviewRangeDays.Thirty;
    private UsageStatistics _overviewStats = UsageStatistics.Empty;
    private IReadOnlyList<DailyWordCount> _overviewChartSeries = [];
    private IReadOnlyList<DictationRecord> _recentRecords = [];
    private IReadOnlyList<OverviewTopAppItem> _topApps = [];

    // History state
    private IReadOnlyList<DictationRecord> _allHistoryRecords = [];
    private IReadOnlyList<DictationRecord> _filteredHistoryRecords = [];
    private IReadOnlyList<HistoryDayGroup> _groupedHistory = [];
    private HistoryModeFilter _historyFilterMode = HistoryModeFilter.All;
    private DictationRecord? _selectedHistoryRecord;
    private HistoryViewMode _selectedHistoryViewMode = HistoryViewMode.Final;
    private IReadOnlyList<DiffPiece> _selectedHistoryDiffPieces = [];
    private long? _reprocessingHistoryId;
    private string _reprocessingStatusText = string.Empty;
    private long? _playingAudioRecordId;
    private double _audioPlaybackProgress;

    // Dictionary state
    private IReadOnlyList<DictionaryEntry> _allDictionaryEntries = [];
    private IReadOnlyList<DictionaryEntry> _filteredDictionaryEntries = [];
    private DictionarySourceFilter _dictionaryFilterSource = DictionarySourceFilter.All;
    private DictionaryEntry? _selectedDictionaryEntry;

    // Writing Style state
    private WritingStyleSubTab _activeWritingStyleSubTab = WritingStyleSubTab.Scene;
    private WritingScene _activeWritingScene = WritingScene.Chat;
    private IReadOnlyList<AppStyleRule> _allAppStyleRules = [];
    private IReadOnlyList<AppStyleRule> _activeSceneAppRules = [];
    private IReadOnlyList<RunningAppInfo> _runningApps = [];
    private IReadOnlyList<RunningAppInfo> _addableRunningApps = [];
    private PersonalStyleProfile _styleProfile = new();
    private bool _isAnalyzingStyle;

    // In-app Toast state
    private bool _isToastVisible;
    private string _toastText = string.Empty;
    private bool _toastHasUndo;

    // Pipeline live state
    private PipelinePhase _pipelinePhase = PipelinePhase.Idle;
    private VoiceBarState _voiceBarState = VoiceBarState.Hidden;

    // Events for shell / App lifecycle coordination
    public event Action? OpenOnboardingRequested;
    public event Action<AppTab, SettingsPane?>? PageNavigationRequested;
    public event Action? RefreshImeStatusRequested;
    public event Action<VoiceBarState>? VoiceBarStateRequested;
    public event Action<AppAppearance>? ThemeChanged;
    public event Action? ExitRequested;
    public event Action<bool>? HistoryCopyFeedbackRequested;
    public event Action? ShowMainWindowRequested;

    public AppViewModel(
        SettingsStore settingsStore,
        DatabaseStore database,
        ISystemServices systemServices,
        IAudioDeviceManager audioDeviceManager,
        IAudioRecorder audioRecorder,
        IAudioArchiveStore audioArchiveStore,
        IAudioPlaybackController audioPlaybackController,
        IContextCapture contextCapture,
        ITextInjector textInjector,
        ITsfBridge tsfBridge,
        IHotkeyMonitor hotkeyMonitor,
        ILlamaCppClient llamaClient,
        ModelDownloadManager modelDownloadManager,
        StreamingASREngine asrEngine,
        RewriteLLMEngine llmEngine,
        DictationPipelineCoordinator coordinator,
        PersonalStyleProfileStore styleProfileStore)
    {
        _settingsStore = settingsStore;
        _database = database;
        _systemServices = systemServices;
        _audioDeviceManager = audioDeviceManager;
        _audioRecorder = audioRecorder;
        _audioArchiveStore = audioArchiveStore;
        _audioPlaybackController = audioPlaybackController;
        _contextCapture = contextCapture;
        _textInjector = textInjector;
        _tsfBridge = tsfBridge;
        _hotkeyMonitor = hotkeyMonitor;
        _llamaClient = llamaClient;
        _modelDownloadManager = modelDownloadManager;
        _asrEngine = asrEngine;
        _llmEngine = llmEngine;
        _coordinator = coordinator;
        _styleProfileStore = styleProfileStore;

        _settings = _settingsStore.Current;
        _appStatus = AppStatusEvaluator.Evaluate(_micGranted, _serverState, _modelDownloadState, _settings.LlamaBaseURL, 0);

        WireSubscriptions();
    }

    #region Exposed Services for Subpages (Settings / Onboarding / Tray)

    public DictationPipelineCoordinator Coordinator => _coordinator;
    public IHotkeyMonitor HotkeyMonitor => _hotkeyMonitor;
    public IAudioRecorder AudioRecorder => _audioRecorder;
    public IAudioDeviceManager AudioDeviceManager => _audioDeviceManager;
    public ISystemServices SystemServices => _systemServices;
    public ModelDownloadManager ModelDownloadManager => _modelDownloadManager;
    public ITsfBridge TsfBridge => _tsfBridge;

    #endregion

    #region Navigation & Search Properties

    public AppTab ActiveTab
    {
        get => _activeTab;
        private set
        {
            if (SetProperty(ref _activeTab, value))
            {
                OnPropertyChanged(nameof(SearchPlaceholder));
                OnPropertyChanged(nameof(IsLocalFilterSearchMode));
                OnPropertyChanged(nameof(IsToastHistoryDetailPositioned));
            }
        }
    }

    public SettingsPane ActiveSettingsPane
    {
        get => _activeSettingsPane;
        private set
        {
            if (SetProperty(ref _activeSettingsPane, value))
            {
                OnPropertyChanged(nameof(ActiveSettingsPaneTitle));
                OnPropertyChanged(nameof(IsSettingsSubpageActive));
            }
        }
    }

    public string ActiveSettingsPaneTitle => _activeSettingsPane.GetDisplayTitle();
    public bool IsSettingsSubpageActive => _activeSettingsPane != SettingsPane.Home;

    public SettingsPane? PreviousSettingsPane
    {
        get => _previousSettingsPane;
        private set => SetProperty(ref _previousSettingsPane, value);
    }

    public bool IsWindowActive
    {
        get => _isWindowActive;
        set => SetProperty(ref _isWindowActive, value);
    }

    public bool IsRecordingHotkey
    {
        get => _isRecordingHotkey;
        set => SetProperty(ref _isRecordingHotkey, value);
    }

    public bool IsNavigationPaneOpen
    {
        get => _isNavigationPaneOpen;
        set => SetProperty(ref _isNavigationPaneOpen, value);
    }

    public string SearchPlaceholder => _activeTab switch
    {
        AppTab.History => UiStrings.Get("Search_PlaceholderHistory"),
        AppTab.Dictionary => UiStrings.Get("Search_PlaceholderDictionary"),
        _ => UiStrings.Get("Search_PlaceholderGlobal"),
    };

    public bool IsLocalFilterSearchMode => _activeTab is AppTab.History or AppTab.Dictionary;

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            string normalized = value ?? string.Empty;
            if (!SetProperty(ref _searchQuery, normalized))
            {
                return;
            }

            if (_activeTab == AppTab.History)
            {
                IsSearchSuggestionsOpen = false;
                RebuildHistoryView(resetSelectionToFirst: true);
            }
            else if (_activeTab == AppTab.Dictionary)
            {
                IsSearchSuggestionsOpen = false;
                RebuildDictionaryView();
            }
            else
            {
                RebuildGlobalSearchSuggestions();
            }
        }
    }

    public bool IsSearchSuggestionsOpen
    {
        get => _isSearchSuggestionsOpen;
        set => SetProperty(ref _isSearchSuggestionsOpen, value);
    }

    public IReadOnlyList<SearchSuggestionGroup> SearchSuggestionGroups
    {
        get => _searchSuggestionGroups;
        private set => SetProperty(ref _searchSuggestionGroups, value);
    }

    public IReadOnlyList<SearchSuggestionItem> FlatSearchSuggestions
    {
        get => _flatSearchSuggestions;
        private set => SetProperty(ref _flatSearchSuggestions, value);
    }

    #endregion

    #region Settings & Live System Status Properties

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            AppAppearance previousAppearance = _settings.Appearance;
            if (SetProperty(ref _settings, value))
            {
                OnPropertyChanged(nameof(HasReceivedRightFn));
                OnPropertyChanged(nameof(IsRightFnUnverified));
                OnPropertyChanged(nameof(EmptyHistoryHintText));
                OnPropertyChanged(nameof(SettingsKeysCue));
                OnPropertyChanged(nameof(SettingsInputCue));

                if (previousAppearance != value.Appearance)
                {
                    ThemeChanged?.Invoke(value.Appearance);
                }

                RecomputeStatusAndBanners();
            }
        }
    }

    public bool LaunchAtLogin
    {
        get => _launchAtLogin;
        set
        {
            if (_systemServices.SetLaunchAtLoginEnabled(value))
            {
                SetProperty(ref _launchAtLogin, value);
            }
        }
    }

    public ServerConnectionState ServerState
    {
        get => _serverState;
        set
        {
            if (SetProperty(ref _serverState, value))
            {
                _coordinator.ServerState = value;
                RecomputeStatusAndBanners();
            }
        }
    }

    public bool IsOutdatedLlamaServer
    {
        get => _isOutdatedLlamaServer;
        set => SetProperty(ref _isOutdatedLlamaServer, value);
    }

    public string? LlamaServerVersion
    {
        get => _llamaServerVersion;
        set => SetProperty(ref _llamaServerVersion, value);
    }

    public IReadOnlyList<LlamaModelInfo> ServerModels
    {
        get => _serverModels;
        set => SetProperty(ref _serverModels, value);
    }

    public ModelCollectionState ModelDownloadState
    {
        get => _modelDownloadState;
        set
        {
            if (SetProperty(ref _modelDownloadState, value))
            {
                _coordinator.ModelState = value;
                RecomputeStatusAndBanners();
            }
        }
    }

    public ModelPackKind SelectedModelPack
    {
        get => _selectedModelPack;
        set
        {
            if (SetProperty(ref _selectedModelPack, value))
            {
                RecomputeStatusAndBanners();
            }
        }
    }

    public ModelDownloadSnapshot DownloadSnapshot
    {
        get => _downloadSnapshot;
        private set
        {
            if (SetProperty(ref _downloadSnapshot, value))
            {
                _coordinator.DownloadPercent = value.Percentage;
                OnPropertyChanged(nameof(DownloadGotGB));
                OnPropertyChanged(nameof(DownloadTotalGB));
                OnPropertyChanged(nameof(DownloadPercent));
                OnPropertyChanged(nameof(DownloadEtaMinutes));
                RecomputeStatusAndBanners();
            }
        }
    }

    public double DownloadGotGB => _downloadSnapshot.DownloadedGB;
    public double DownloadTotalGB => _downloadSnapshot.TotalGB > 0
        ? _downloadSnapshot.TotalGB
        : ModelPresetInfo.GetPackTotalSizeGB(_selectedModelPack);
    public int DownloadPercent => _downloadSnapshot.Percentage;
    public int DownloadEtaMinutes => _downloadSnapshot.EstimatedMinutesRemaining;

    public ImeRegistrationState ImeState
    {
        get => _imeState;
        set
        {
            if (SetProperty(ref _imeState, value))
            {
                OnPropertyChanged(nameof(SettingsInputCue));
                RecomputeStatusAndBanners();
            }
        }
    }

    public bool MicGranted
    {
        get => _micGranted;
        set
        {
            if (SetProperty(ref _micGranted, value))
            {
                OnPropertyChanged(nameof(SettingsGeneralCue));
                RecomputeStatusAndBanners();
            }
        }
    }

    public bool IsElevated
    {
        get => _isElevated;
        set => SetProperty(ref _isElevated, value);
    }

    public bool IsAltGrLayout
    {
        get => _isAltGrLayout;
        set
        {
            if (SetProperty(ref _isAltGrLayout, value))
            {
                RecomputeStatusAndBanners();
            }
        }
    }

    public bool HasReceivedRightFn => _settings.HasReceivedRightFn;
    public bool IsRightFnUnverified => FnFallbackPolicy.IsRightFnUnverified(_settings);

    public long AudioArchiveUsedBytes
    {
        get => _audioArchiveUsedBytes;
        private set
        {
            if (SetProperty(ref _audioArchiveUsedBytes, value))
            {
                OnPropertyChanged(nameof(AudioArchiveUsedMB));
            }
        }
    }

    public int AudioArchiveUsedMB => (int)Math.Round(_audioArchiveUsedBytes / (1024.0 * 1024.0), MidpointRounding.AwayFromZero);

    public IReadOnlyList<AudioInputDevice> AudioInputDevices
    {
        get => _audioInputDevices;
        private set => SetProperty(ref _audioInputDevices, value);
    }

    public bool IsMicLevelTesting
    {
        get => _isMicLevelTesting;
        private set => SetProperty(ref _isMicLevelTesting, value);
    }

    public float CurrentMicLevel
    {
        get => _currentMicLevel;
        private set => SetProperty(ref _currentMicLevel, value);
    }

    public AppStatusInfo AppStatus
    {
        get => _appStatus;
        private set => SetProperty(ref _appStatus, value);
    }

    public OverviewBannerInfo? OverviewBanner
    {
        get => _overviewBanner;
        private set => SetProperty(ref _overviewBanner, value);
    }

    public SettingsCueInfo? SettingsModelsCue
    {
        get => _settingsModelsCue;
        private set => SetProperty(ref _settingsModelsCue, value);
    }

    public string? SettingsGeneralCue => !_micGranted ? UiStrings.Get("Cue_NeedMic") : null;
    public string? SettingsKeysCue => IsRightFnUnverified ? UiStrings.Get("Cue_NoRightFn") : null;
    public string? SettingsInputCue => _settings.EnableLiveCursorDraft && _imeState != ImeRegistrationState.Enabled
        ? UiStrings.Get("Cue_ImeNotEnabled")
        : null;

    #endregion

    #region Overview Analytics Properties

    public OverviewRangeDays OverviewRange
    {
        get => _overviewRange;
        private set
        {
            if (SetProperty(ref _overviewRange, value))
            {
                RecomputeOverviewAnalytics();
            }
        }
    }

    public UsageStatistics OverviewStats
    {
        get => _overviewStats;
        private set
        {
            if (SetProperty(ref _overviewStats, value))
            {
                OnPropertyChanged(nameof(FormattedTotalWords));
                OnPropertyChanged(nameof(FormattedAverageWpm));
                OnPropertyChanged(nameof(FormattedTimeSaved));
                OnPropertyChanged(nameof(FormattedStreak));
                OnPropertyChanged(nameof(HasOverviewData));
            }
        }
    }

    public IReadOnlyList<DailyWordCount> OverviewChartSeries
    {
        get => _overviewChartSeries;
        private set => SetProperty(ref _overviewChartSeries, value);
    }

    public IReadOnlyList<DictationRecord> RecentRecords
    {
        get => _recentRecords;
        private set => SetProperty(ref _recentRecords, value);
    }

    public IReadOnlyList<OverviewTopAppItem> TopApps
    {
        get => _topApps;
        private set => SetProperty(ref _topApps, value);
    }

    public bool HasOverviewData => _overviewStats.TotalWords > 0;
    public string FormattedTotalWords => MainWindowFormatters.FormatNumberWithCommas(_overviewStats.TotalWords);
    public string FormattedAverageWpm => _overviewStats.AverageWpm > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{_overviewStats.AverageWpm} 字/分")
        : "—";
    public string FormattedTimeSaved => UsageAnalytics.FormatTimeSavedZh(_overviewStats.EstimatedTimeSavedSeconds, _overviewStats.TotalWords);
    public string FormattedStreak => _overviewStats.CurrentStreakDays > 0
        ? string.Create(CultureInfo.InvariantCulture, $"{_overviewStats.CurrentStreakDays} 天")
        : "—";

    public string EmptyHistoryHintText => MainWindowFormatters.FormatEmptyHistoryHint(_settings);

    #endregion

    #region History Properties

    public IReadOnlyList<DictationRecord> AllHistoryRecords
    {
        get => _allHistoryRecords;
        private set => SetProperty(ref _allHistoryRecords, value);
    }

    public IReadOnlyList<DictationRecord> FilteredHistoryRecords
    {
        get => _filteredHistoryRecords;
        private set => SetProperty(ref _filteredHistoryRecords, value);
    }

    public IReadOnlyList<HistoryDayGroup> GroupedHistory
    {
        get => _groupedHistory;
        private set => SetProperty(ref _groupedHistory, value);
    }

    public HistoryModeFilter HistoryFilterMode
    {
        get => _historyFilterMode;
        private set => SetProperty(ref _historyFilterMode, value);
    }

    public DictationRecord? SelectedHistoryRecord
    {
        get => _selectedHistoryRecord;
        private set
        {
            if (SetProperty(ref _selectedHistoryRecord, value))
            {
                // Auto-fallback from Diff to Final for Translation records (main-window.md Section 7.3).
                if (value is { Mode: DictationMode.Translation } && _selectedHistoryViewMode == HistoryViewMode.Diff)
                {
                    SetProperty(ref _selectedHistoryViewMode, HistoryViewMode.Final, nameof(SelectedHistoryViewMode));
                }

                RecomputeSelectedHistoryDiff();
                OnPropertyChanged(nameof(IsPlayingSelectedHistoryAudio));
            }
        }
    }

    public HistoryViewMode SelectedHistoryViewMode
    {
        get => _selectedHistoryViewMode;
        private set
        {
            if (SetProperty(ref _selectedHistoryViewMode, value))
            {
                RecomputeSelectedHistoryDiff();
            }
        }
    }

    public IReadOnlyList<DiffPiece> SelectedHistoryDiffPieces
    {
        get => _selectedHistoryDiffPieces;
        private set => SetProperty(ref _selectedHistoryDiffPieces, value);
    }

    public long? ReprocessingHistoryId
    {
        get => _reprocessingHistoryId;
        private set => SetProperty(ref _reprocessingHistoryId, value);
    }

    public string ReprocessingStatusText
    {
        get => _reprocessingStatusText;
        private set => SetProperty(ref _reprocessingStatusText, value);
    }

    public long? PlayingAudioRecordId
    {
        get => _playingAudioRecordId;
        private set
        {
            if (SetProperty(ref _playingAudioRecordId, value))
            {
                OnPropertyChanged(nameof(IsPlayingSelectedHistoryAudio));
            }
        }
    }

    public double AudioPlaybackProgress
    {
        get => _audioPlaybackProgress;
        private set => SetProperty(ref _audioPlaybackProgress, value);
    }

    public bool IsPlayingSelectedHistoryAudio =>
        _selectedHistoryRecord is not null
        && _playingAudioRecordId.HasValue
        && _playingAudioRecordId.Value == _selectedHistoryRecord.Id;

    #endregion

    #region Dictionary Properties

    public IReadOnlyList<DictionaryEntry> AllDictionaryEntries
    {
        get => _allDictionaryEntries;
        private set => SetProperty(ref _allDictionaryEntries, value);
    }

    public IReadOnlyList<DictionaryEntry> FilteredDictionaryEntries
    {
        get => _filteredDictionaryEntries;
        private set => SetProperty(ref _filteredDictionaryEntries, value);
    }

    public DictionarySourceFilter DictionaryFilterSource
    {
        get => _dictionaryFilterSource;
        private set => SetProperty(ref _dictionaryFilterSource, value);
    }

    public DictionaryEntry? SelectedDictionaryEntry
    {
        get => _selectedDictionaryEntry;
        private set => SetProperty(ref _selectedDictionaryEntry, value);
    }

    #endregion

    #region Writing Style Properties

    public WritingStyleSubTab ActiveWritingStyleSubTab
    {
        get => _activeWritingStyleSubTab;
        private set => SetProperty(ref _activeWritingStyleSubTab, value);
    }

    public WritingScene ActiveWritingScene
    {
        get => _activeWritingScene;
        private set
        {
            if (SetProperty(ref _activeWritingScene, value))
            {
                RebuildActiveSceneRules();
            }
        }
    }

    public IReadOnlyList<AppStyleRule> AllAppStyleRules
    {
        get => _allAppStyleRules;
        private set => SetProperty(ref _allAppStyleRules, value);
    }

    public IReadOnlyList<AppStyleRule> ActiveSceneAppRules
    {
        get => _activeSceneAppRules;
        private set => SetProperty(ref _activeSceneAppRules, value);
    }

    public IReadOnlyList<RunningAppInfo> RunningApps
    {
        get => _runningApps;
        private set => SetProperty(ref _runningApps, value);
    }

    public IReadOnlyList<RunningAppInfo> AddableRunningApps
    {
        get => _addableRunningApps;
        private set => SetProperty(ref _addableRunningApps, value);
    }

    public PersonalStyleProfile StyleProfile
    {
        get => _styleProfile;
        private set
        {
            if (SetProperty(ref _styleProfile, value))
            {
                _coordinator.StyleProfile = value;
            }
        }
    }

    public bool IsAnalyzingStyle
    {
        get => _isAnalyzingStyle;
        private set => SetProperty(ref _isAnalyzingStyle, value);
    }

    #endregion

    #region Toast & Pipeline Properties

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    public string ToastText
    {
        get => _toastText;
        private set => SetProperty(ref _toastText, value);
    }

    public bool ToastHasUndo
    {
        get => _toastHasUndo;
        private set => SetProperty(ref _toastHasUndo, value);
    }

    public bool IsToastHistoryDetailPositioned => _activeTab == AppTab.History;

    public PipelinePhase PipelinePhase
    {
        get => _pipelinePhase;
        private set => SetProperty(ref _pipelinePhase, value);
    }

    public VoiceBarState CurrentVoiceBarState
    {
        get => _voiceBarState;
        private set => SetProperty(ref _voiceBarState, value);
    }

    #endregion

    #region Initialization & Lifecycle

    public void AttachDispatcher(DispatcherQueue? dispatcherQueue)
    {
        _dispatcherQueue = dispatcherQueue ?? DispatcherQueue.GetForCurrentThread();
    }

    public void Initialize(bool probeServerInBackground = true)
    {
        if (_isInitialized)
        {
            return;
        }

        _isInitialized = true;
        _dispatcherQueue ??= DispatcherQueue.GetForCurrentThread();

        Settings = _settingsStore.Load();
        _coordinator.Settings = _settings;

        RefreshSystemStatus();
        ReloadAllData();
        SyncHotkeyMonitorConfiguration();

        if (probeServerInBackground)
        {
            _ = CheckServerConnectionAsync(showConnectedToastOnOverview: false);
        }
    }

    public void ReloadAllData()
    {
        _rawHistoryRecords = _database.ListHistory(limit: 500).ToList();
        _rawDictionaryEntries = _database.ListDictionaryEntries().ToList();
        _rawAppStyleRules = _database.ListAppStyleRules().ToList();

        _coordinator.DictionaryEntries = _rawDictionaryEntries;
        _coordinator.AppStyleRules = _rawAppStyleRules;

        PersonalStyleProfile loadedProfile = _styleProfileStore.Load();
        if (_rawHistoryRecords.Count > 0)
        {
            loadedProfile = StyleLearner.AnalyzeBaseline(_rawHistoryRecords, loadedProfile, _rawAppStyleRules);
        }

        StyleProfile = loadedProfile;

        RebuildHistoryView(resetSelectionToFirst: false);
        RebuildDictionaryView();
        RebuildAppStyleRulesView();
        RecomputeOverviewAnalytics();
        RefreshAudioArchiveUsage();
    }

    public void RefreshSystemStatus()
    {
        MicGranted = _systemServices.HasMicrophonePermission();
        IsElevated = _systemServices.IsProcessElevated();
        IsAltGrLayout = _systemServices.IsAltGrKeyboardLayout();
        ImeState = _tsfBridge.GetRegistrationState();
        SetProperty(ref _launchAtLogin, _systemServices.GetLaunchAtLoginEnabled(), nameof(LaunchAtLogin));

        RefreshAudioDevices();
        RefreshRunningApps();
        RefreshAudioArchiveUsage();
        RecomputeStatusAndBanners();
        RefreshImeStatusRequested?.Invoke();
    }

    public void RefreshAudioDevices()
    {
        try
        {
            AudioInputDevices = _audioDeviceManager.GetInputDevices();
        }
        catch
        {
            AudioInputDevices = [];
        }
    }

    public void RefreshAudioArchiveUsage()
    {
        try
        {
            AudioArchiveUsedBytes = _audioArchiveStore.GetTotalDiskBytes();
        }
        catch
        {
            AudioArchiveUsedBytes = 0;
        }
    }

    public void RefreshRunningApps()
    {
        try
        {
            IReadOnlyList<RunningAppInfo> running = _contextCapture.GetRunningApps();
            foreach (RunningAppInfo app in running)
            {
                AppTileHelper.RegisterExecutablePath(app.BundleId, app.AppName, app.ExecutablePath);
            }

            RunningApps = running;
            RebuildAddableRunningApps();
        }
        catch
        {
            RunningApps = [];
            AddableRunningApps = [];
        }
    }

    #endregion

    #region Navigation & Search Methods

    public void NavigateToTab(AppTab tab)
    {
        NavigateInternal(tab, tab == AppTab.Settings ? SettingsPane.Home : null, clearSearch: true);
    }

    public void NavigateToSettings(SettingsPane pane = SettingsPane.Home)
    {
        NavigateInternal(AppTab.Settings, pane, clearSearch: true);
    }

    public bool NavigateBackFromSettingsSubpage()
    {
        if (_activeTab != AppTab.Settings || _activeSettingsPane == SettingsPane.Home)
        {
            return false;
        }

        PreviousSettingsPane = _activeSettingsPane;
        StopMicLevelTest();
        ActiveSettingsPane = SettingsPane.Home;
        PageNavigationRequested?.Invoke(AppTab.Settings, SettingsPane.Home);
        return true;
    }

    public void ClearSearch()
    {
        SearchQuery = string.Empty;
        IsSearchSuggestionsOpen = false;
    }

    public void SubmitSearch()
    {
        string trimmed = _searchQuery.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            IsSearchSuggestionsOpen = false;
            return;
        }

        if (IsLocalFilterSearchMode)
        {
            return;
        }

        // Spec §4.3: In global suggestion mode, if any non-failed history record matches,
        // navigate to History keeping the search query (mode: All, first match selected).
        bool hasHistoryMatch = _allHistoryRecords.Any(r => !r.IsFailed && MatchesHistoryQuery(r, trimmed));
        if (hasHistoryMatch)
        {
            string preservedQuery = _searchQuery;
            IsSearchSuggestionsOpen = false;
            StopAudioPlayback();
            StopMicLevelTest();
            _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);

            HistoryFilterMode = HistoryModeFilter.All;
            ActiveTab = AppTab.History;
            _searchQuery = preservedQuery;
            OnPropertyChanged(nameof(SearchQuery));
            RebuildHistoryView(resetSelectionToFirst: true);
            PageNavigationRequested?.Invoke(AppTab.History, null);
            return;
        }

        SearchSuggestionItem? first = _flatSearchSuggestions.FirstOrDefault();
        if (first is not null)
        {
            ActivateSearchSuggestion(first);
        }
        else
        {
            ClearSearch();
        }
    }

    public void ActivateSearchSuggestion(SearchSuggestionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        IsSearchSuggestionsOpen = false;

        switch (item.Kind)
        {
            case SearchSuggestionKind.History when item.HistoryRecordId.HasValue:
                OpenHistoryForRecord(item.HistoryRecordId.Value);
                break;

            case SearchSuggestionKind.Dictionary when item.DictionaryEntryId.HasValue:
                StopAudioPlayback();
                StopMicLevelTest();
                _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);
                DictionaryFilterSource = DictionarySourceFilter.All;
                _searchQuery = string.Empty;
                OnPropertyChanged(nameof(SearchQuery));
                ActiveTab = AppTab.Dictionary;
                RebuildDictionaryView();
                SelectDictionaryEntry(item.DictionaryEntryId.Value);
                PageNavigationRequested?.Invoke(AppTab.Dictionary, null);
                break;

            case SearchSuggestionKind.Settings when item.TargetSettingsPane.HasValue:
                NavigateToSettings(item.TargetSettingsPane.Value);
                break;

            default:
                ClearSearch();
                break;
        }
    }

    public void OpenHistoryForRecord(long recordId)
    {
        StopAudioPlayback();
        StopMicLevelTest();
        _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);

        HistoryFilterMode = HistoryModeFilter.All;
        _searchQuery = string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        IsSearchSuggestionsOpen = false;
        ActiveTab = AppTab.History;
        RebuildHistoryView(resetSelectionToFirst: false);
        SelectHistoryRecord(recordId);
        PageNavigationRequested?.Invoke(AppTab.History, null);
    }

    public void OpenHistoryForApp(string appName)
    {
        StopAudioPlayback();
        StopMicLevelTest();
        _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);

        HistoryFilterMode = HistoryModeFilter.All;
        IsSearchSuggestionsOpen = false;
        ActiveTab = AppTab.History;
        _searchQuery = appName ?? string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        RebuildHistoryView(resetSelectionToFirst: true);
        PageNavigationRequested?.Invoke(AppTab.History, null);
    }

    private void NavigateInternal(AppTab tab, SettingsPane? settingsPane, bool clearSearch)
    {
        StopAudioPlayback();
        StopMicLevelTest();
        _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);

        if (clearSearch && !string.IsNullOrEmpty(_searchQuery))
        {
            _searchQuery = string.Empty;
            OnPropertyChanged(nameof(SearchQuery));
        }

        IsSearchSuggestionsOpen = false;

        if (tab == AppTab.Settings)
        {
            SettingsPane targetPane = settingsPane ?? SettingsPane.Home;
            if (_activeTab == AppTab.Settings && _activeSettingsPane != SettingsPane.Home && targetPane == SettingsPane.Home)
            {
                PreviousSettingsPane = _activeSettingsPane;
            }

            ActiveSettingsPane = targetPane;
        }

        ActiveTab = tab;

        if (tab == AppTab.History)
        {
            RebuildHistoryView(resetSelectionToFirst: false);
        }
        else if (tab == AppTab.Dictionary)
        {
            RebuildDictionaryView();
        }
        else if (tab == AppTab.WritingStyle)
        {
            RefreshRunningApps();
            RebuildAppStyleRulesView();
        }
        else if (tab == AppTab.Overview)
        {
            RecomputeOverviewAnalytics();
        }

        PageNavigationRequested?.Invoke(tab, tab == AppTab.Settings ? _activeSettingsPane : null);
    }

    #endregion

    #region Settings Mutation & System Actions

    public AppSettings UpdateSettings(Func<AppSettings, AppSettings> transform)
    {
        ArgumentNullException.ThrowIfNull(transform);
        AppSettings updated = _settingsStore.Update(transform);
        Settings = updated;
        _coordinator.Settings = updated;
        SyncHotkeyMonitorConfiguration();
        return updated;
    }

    public void SetAppearance(AppAppearance appearance) =>
        UpdateSettings(s => s with { Appearance = appearance });

    public void ToggleIncognitoMode()
    {
        UpdateSettings(s => s with { IncognitoMode = !s.IncognitoMode });
    }

    public void ToggleWhisperMode()
    {
        UpdateSettings(s => s with { EnableWhisperMode = !s.EnableWhisperMode });
    }

    public void SetActiveTranslationLanguage(string languageCode)
    {
        TranslationLanguage? match = TranslationCatalog.FindByCode(languageCode);
        if (match is null)
        {
            return;
        }

        UpdateSettings(s => s with { ActiveTranslationLanguageCode = match.Code });
    }

    public TranslationLanguage? CycleTranslationLanguage()
    {
        TranslationLanguage? next = _coordinator.CycleTranslationLanguage();
        if (next is not null)
        {
            Settings = _settingsStore.Current;
        }

        return next;
    }

    public void ApplyRightFnFallback()
    {
        (AppSettings updated, FnFallbackRecommendation rec) = FnFallbackPolicy.ApplyFallback(_settings, _isAltGrLayout);
        _settingsStore.Save(updated);
        Settings = updated;
        _coordinator.Settings = updated;
        SyncHotkeyMonitorConfiguration();
        ShowToast(rec.SwitchedToastMessage);
    }

    public void RecordRightFnReceived(ushort? scanCode = null, bool isExtended = false)
    {
        RunOnUiThread(() =>
        {
            AppSettings updated = FnFallbackPolicy.MarkRightFnReceived(_settings, scanCode, isExtended);
            if (!Equals(updated, _settings))
            {
                _settingsStore.Save(updated);
                Settings = updated;
                _coordinator.Settings = updated;
                SyncHotkeyMonitorConfiguration();
            }
        });
    }

    public void DismissOverviewBanner()
    {
        if (_overviewBanner is null || !_overviewBanner.IsDismissible)
        {
            return;
        }

        if (_overviewBanner.Kind == OverviewBannerKind.NeedKey)
        {
            UpdateSettings(s => s with { HideGlobeKeyNotice = true });
        }
        else if (_overviewBanner.Kind == OverviewBannerKind.NeedIme)
        {
            UpdateSettings(s => s with { HideIMENotice = true });
        }
    }

    public async Task ExecuteOverviewBannerPrimaryActionAsync()
    {
        OverviewBannerInfo? banner = _overviewBanner;
        if (banner is null)
        {
            return;
        }

        switch (banner.Kind)
        {
            case OverviewBannerKind.NeedMic:
                OpenMicrophonePrivacySettings();
                break;

            case OverviewBannerKind.NeedServer:
                await CheckServerConnectionAsync(showConnectedToastOnOverview: true);
                break;

            case OverviewBannerKind.NeedModel:
                await StartPackDownloadAsync(_selectedModelPack);
                break;

            case OverviewBannerKind.NeedModelRun:
                await PauseModelDownloadAsync();
                break;

            case OverviewBannerKind.NeedModelPaused:
            case OverviewBannerKind.NeedModelCut:
                await ResumeModelDownloadAsync();
                break;

            case OverviewBannerKind.NeedKey:
                ApplyRightFnFallback();
                break;

            case OverviewBannerKind.NeedIme:
                NavigateToSettings(SettingsPane.Input);
                break;
        }
    }

    public void ExecuteOverviewBannerSecondaryAction()
    {
        if (_overviewBanner?.Kind == OverviewBannerKind.NeedServer)
        {
            NavigateToSettings(SettingsPane.Models);
        }
    }

    public void SetOverviewRange(OverviewRangeDays range) => OverviewRange = range;

    public async Task<bool> CheckServerConnectionAsync(
        bool showConnectedToastOnOverview = false,
        CancellationToken cancellationToken = default)
    {
        ServerState = ServerConnectionState.Wait;
        try
        {
            LlamaHealthResult health = await _llamaClient.CheckHealthAsync(_settings.LlamaBaseURL, cancellationToken);
            if (health.State is LlamaHealthState.Ready or LlamaHealthState.Loading)
            {
                LlamaServerVersion = health.ServerVersion;
                IsOutdatedLlamaServer = health.IsOutdatedServer;
                ServerState = ServerConnectionState.On;

                try
                {
                    ServerModels = await _llamaClient.ListModelsAsync(_settings.LlamaBaseURL, cancellationToken);
                    ModelDownloadSnapshot snapshot = await _modelDownloadManager.RefreshFromServerAsync(
                        _settings.LlamaBaseURL,
                        _settings.AsrModelID,
                        _settings.LlmModelID,
                        cancellationToken);
                    ApplyDownloadSnapshot(snapshot);
                }
                catch
                {
                    // Keep server marked On even if /models transiently fails.
                }

                if (showConnectedToastOnOverview && _activeTab == AppTab.Overview)
                {
                    ShowToast(UiStrings.Get("Toast_Connected"));
                }

                return true;
            }

            ServerState = ServerConnectionState.Off;
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            ServerState = ServerConnectionState.Off;
            return false;
        }
    }

    public async Task StartPackDownloadAsync(ModelPackKind? pack = null, CancellationToken cancellationToken = default)
    {
        ModelPackKind targetPack = pack ?? _selectedModelPack;
        SelectedModelPack = targetPack;
        await _modelDownloadManager.StartPackDownloadAsync(_settings.LlamaBaseURL, targetPack, cancellationToken);
    }

    public async Task StartSingleModelDownloadAsync(string modelId, bool isAsr, CancellationToken cancellationToken = default)
    {
        await _modelDownloadManager.StartSingleModelDownloadAsync(_settings.LlamaBaseURL, modelId, isAsr, cancellationToken);
    }

    public Task PauseModelDownloadAsync(CancellationToken cancellationToken = default) =>
        _modelDownloadManager.PauseAsync(_settings.LlamaBaseURL, cancellationToken);

    public Task ResumeModelDownloadAsync(CancellationToken cancellationToken = default) =>
        _modelDownloadManager.ResumeAsync(_settings.LlamaBaseURL, cancellationToken);

    public async Task<bool> InstallImeAsync(CancellationToken cancellationToken = default)
    {
        bool ok = await _tsfBridge.InstallAndRegisterAsync(cancellationToken);
        ImeState = _tsfBridge.GetRegistrationState();
        return ok;
    }

    public async Task<bool> UninstallImeAsync(CancellationToken cancellationToken = default)
    {
        bool ok = await _tsfBridge.UninstallAsync(cancellationToken);
        ImeState = _tsfBridge.GetRegistrationState();
        return ok;
    }

    public async Task ToggleMicLevelTestAsync()
    {
        if (_isMicLevelTesting)
        {
            StopMicLevelTest();
            return;
        }

        try
        {
            IsMicLevelTesting = true;
            CurrentMicLevel = 0f;
            await _audioRecorder.StartLevelMonitorAsync(_settings.SelectedMicrophoneUID);
        }
        catch
        {
            IsMicLevelTesting = false;
            CurrentMicLevel = 0f;
        }
    }

    public void StopMicLevelTest()
    {
        if (!_isMicLevelTesting)
        {
            return;
        }

        try
        {
            _audioRecorder.StopLevelMonitor();
        }
        catch
        {
            // Ignore stop failures.
        }

        IsMicLevelTesting = false;
        CurrentMicLevel = 0f;
    }

    public void OpenMicrophonePrivacySettings() => _systemServices.OpenMicrophonePrivacySettings();
    public void OpenLanguageSettings() => _systemServices.OpenLanguageSettings();
    public void RestartAsAdministrator() => _systemServices.RestartAsAdministrator();
    public void OpenGitHub() => _systemServices.OpenUrl(GitHubRepositoryUrl);
    public void RequestOpenOnboarding() => OpenOnboardingRequested?.Invoke();
    public void RequestShowMainWindow() => ShowMainWindowRequested?.Invoke();
    public void RequestExitApplication() => ExitRequested?.Invoke();

    public void ApplyHistoryRetentionPruning()
    {
        DateTimeOffset? cutoff = _settings.HistoryRetention.GetCutoffDate();
        if (!cutoff.HasValue)
        {
            return;
        }

        IReadOnlyList<string> prunedAudio = _database.PruneHistory(cutoff.Value);
        if (prunedAudio.Count > 0)
        {
            _audioArchiveStore.Delete(prunedAudio);
        }

        ReloadAllData();
    }

    public void EnforceAudioArchiveBudget()
    {
        long maxBytes = Math.Max(AppSettings.MinAudioArchiveMaxMB, _settings.AudioArchiveMaxMB) * 1024L * 1024L;
        IReadOnlyList<string> evicted = _audioArchiveStore.EnforceDiskBudget(maxBytes);
        if (evicted.Count > 0)
        {
            _database.ClearAudioFileReferences(evicted);
            ReloadAllData();
        }
        else
        {
            RefreshAudioArchiveUsage();
        }
    }

    #endregion

    #region History Operations

    public void SetHistoryFilterMode(HistoryModeFilter mode)
    {
        if (HistoryFilterMode == mode)
        {
            return;
        }

        StopAudioPlayback();
        HistoryFilterMode = mode;
        RebuildHistoryView(resetSelectionToFirst: true);
    }

    public void SelectHistoryRecord(long? recordId)
    {
        if (!recordId.HasValue)
        {
            StopAudioPlayback();
            SelectedHistoryRecord = null;
            return;
        }

        DictationRecord? match = _filteredHistoryRecords.FirstOrDefault(r => r.Id == recordId.Value);
        if (match is not null && match.Id != _selectedHistoryRecord?.Id)
        {
            StopAudioPlayback();
        }

        SelectedHistoryRecord = match;
    }

    public void SetHistoryViewMode(HistoryViewMode viewMode)
    {
        if (_selectedHistoryRecord is { Mode: DictationMode.Translation } && viewMode == HistoryViewMode.Diff)
        {
            SelectedHistoryViewMode = HistoryViewMode.Final;
            return;
        }

        SelectedHistoryViewMode = viewMode;
    }

    public bool CopyHistoryRecordText(DictationRecord? record = null)
    {
        DictationRecord? target = record ?? _selectedHistoryRecord;
        if (target is null || target.IsFailed)
        {
            return false;
        }

        string text = !string.IsNullOrEmpty(target.FinalText) ? target.FinalText : target.RawTranscript;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        _textInjector.CopyToClipboard(text);
        if (target.Id == _selectedHistoryRecord?.Id)
        {
            HistoryCopyFeedbackRequested?.Invoke(true);
        }

        return true;
    }

    public void DeleteHistoryRecord(long id)
    {
        int currentIndex = -1;
        for (int i = 0; i < _filteredHistoryRecords.Count; i++)
        {
            if (_filteredHistoryRecords[i].Id == id)
            {
                currentIndex = i;
                break;
            }
        }

        if (_playingAudioRecordId == id)
        {
            StopAudioPlayback();
        }

        DictationRecord? recordSnapshot = _rawHistoryRecords.FirstOrDefault(r => r.Id == id);
        long? nextSelectionId = null;
        if (currentIndex >= 0)
        {
            if (currentIndex + 1 < _filteredHistoryRecords.Count)
            {
                nextSelectionId = _filteredHistoryRecords[currentIndex + 1].Id;
            }
            else if (currentIndex - 1 >= 0)
            {
                nextSelectionId = _filteredHistoryRecords[currentIndex - 1].Id;
            }
        }

        _coordinator.SoftDelete.SoftDeleteHistory(id, deletedId =>
        {
            try
            {
                _database.DeleteHistory(deletedId);
                if (recordSnapshot is not null && !string.IsNullOrEmpty(recordSnapshot.AudioFile))
                {
                    _audioArchiveStore.Delete(recordSnapshot.AudioFile);
                }
            }
            catch
            {
                // Best-effort physical deletion.
            }

            RunOnUiThread(() =>
            {
                _rawHistoryRecords.RemoveAll(r => r.Id == deletedId);
                RefreshAudioArchiveUsage();
                RecomputeOverviewAnalytics();
            });
        });

        RebuildHistoryView(resetSelectionToFirst: false, preferredSelectionId: nextSelectionId);
        RecomputeOverviewAnalytics();
    }

    public async Task ClearAllHistoryAsync()
    {
        _coordinator.SoftDelete.DismissToast(commitPendingDelete: true);
        StopAudioPlayback();

        await _database.ClearHistoryAsync();
        _audioArchiveStore.DeleteAll();
        _rawHistoryRecords.Clear();

        ResetPersonalStyle(showToast: false);
        RebuildHistoryView(resetSelectionToFirst: true);
        RecomputeOverviewAnalytics();
        RefreshAudioArchiveUsage();
    }

    public async Task<bool> RepolishHistoryRecordAsync(long id, CancellationToken cancellationToken = default)
    {
        DictationRecord? record = _rawHistoryRecords.FirstOrDefault(r => r.Id == id);
        if (record is null || record.IsFailed || _serverState != ServerConnectionState.On)
        {
            return false;
        }

        ReprocessingHistoryId = id;
        ReprocessingStatusText = UiStrings.Get("History_Repolishing");
        try
        {
            SceneClassificationResult classified = SceneClassifier.Classify(record.BundleId, string.Empty, _rawAppStyleRules);
            CapturedContext ctx = new()
            {
                BundleId = record.BundleId,
                AppName = record.AppName,
                Scene = classified.Scene,
                CustomInstruction = classified.CustomInstruction,
                SelectedText = record.SelectedText,
                RequestedMode = record.Mode,
                TranslationTargetLanguage = record.Mode == DictationMode.Translation
                    ? TranslationCatalog.LanguageForCode(record.TargetLanguage)
                    : null,
            };

            string personalStyle = _settings.EnablePersonalStyleLearning ? _styleProfile.StyleSummary : string.Empty;
            LlmResult result = await _llmEngine.RewriteAsync(
                mode: record.Mode,
                rawTranscript: record.RawTranscript,
                context: ctx,
                dictionary: _rawDictionaryEntries,
                baseUrl: _settings.LlamaBaseURL,
                modelId: _settings.LlmModelID,
                personalStyleSummary: personalStyle,
                globalInstruction: _settings.CustomGlobalInstruction,
                cancellationToken: cancellationToken);

            string newFinal = string.IsNullOrWhiteSpace(result.Text) ? record.RawTranscript : result.Text;
            await _database.UpdateHistoryResultAsync(record.Id, record.RawTranscript, newFinal, record.AsrMs, result.ElapsedMs, cancellationToken);

            ReloadAllData();
            SelectHistoryRecord(record.Id);
            ShowToast(UiStrings.Get("Toast_Repolished"));
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReprocessingHistoryId = null;
            ReprocessingStatusText = string.Empty;
        }
    }

    public async Task<bool> RetranscribeHistoryRecordAsync(long id, CancellationToken cancellationToken = default)
    {
        DictationRecord? record = _rawHistoryRecords.FirstOrDefault(r => r.Id == id);
        if (record is null || string.IsNullOrEmpty(record.AudioFile) || _serverState != ServerConnectionState.On)
        {
            return false;
        }

        ReprocessingHistoryId = id;
        ReprocessingStatusText = UiStrings.Get("History_Retranscribing");
        try
        {
            float[] samples = await _audioArchiveStore.LoadSamples16kMonoAsync(record.AudioFile, cancellationToken);
            if (samples.Length == 0)
            {
                return false;
            }

            string asrContext = PromptBuilder.BuildAsrContext(_rawDictionaryEntries);
            string? forcedLang = string.IsNullOrWhiteSpace(_settings.ForcedLanguage) ? null : _settings.ForcedLanguage;

            AsrResult asr = await _asrEngine.TranscribeOfflineAsync(
                samples: samples,
                baseUrl: _settings.LlamaBaseURL,
                modelId: _settings.AsrModelID,
                context: asrContext,
                forcedLanguage: forcedLang,
                normalizeAudio: !_settings.EnableWhisperMode,
                whisperMode: _settings.EnableWhisperMode,
                trimSilence: true,
                cancellationToken: cancellationToken);

            string newRaw = asr.Text;
            string newFinal = newRaw;
            int llmMs = 0;

            bool shouldRunLlm = !string.IsNullOrWhiteSpace(newRaw)
                && (_settings.EnableLLMRewrite || record.Mode is DictationMode.Translation or DictationMode.SelectionEdit);
            if (shouldRunLlm)
            {
                SceneClassificationResult classified = SceneClassifier.Classify(record.BundleId, string.Empty, _rawAppStyleRules);
                CapturedContext ctx = new()
                {
                    BundleId = record.BundleId,
                    AppName = record.AppName,
                    Scene = classified.Scene,
                    CustomInstruction = classified.CustomInstruction,
                    SelectedText = record.SelectedText,
                    RequestedMode = record.Mode,
                    TranslationTargetLanguage = record.Mode == DictationMode.Translation
                        ? TranslationCatalog.LanguageForCode(record.TargetLanguage)
                        : null,
                };

                string personalStyle = _settings.EnablePersonalStyleLearning ? _styleProfile.StyleSummary : string.Empty;
                LlmResult llm = await _llmEngine.RewriteAsync(
                    mode: record.Mode,
                    rawTranscript: newRaw,
                    context: ctx,
                    dictionary: _rawDictionaryEntries,
                    baseUrl: _settings.LlamaBaseURL,
                    modelId: _settings.LlmModelID,
                    personalStyleSummary: personalStyle,
                    globalInstruction: _settings.CustomGlobalInstruction,
                    cancellationToken: cancellationToken);

                llmMs = llm.ElapsedMs;
                if (!string.IsNullOrWhiteSpace(llm.Text))
                {
                    newFinal = llm.Text;
                }
            }

            await _database.UpdateHistoryResultAsync(record.Id, newRaw, newFinal, asr.ElapsedMs, llmMs, cancellationToken);
            ReloadAllData();
            SelectHistoryRecord(record.Id);
            ShowToast(UiStrings.Get("Toast_Retranscribed"));
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReprocessingHistoryId = null;
            ReprocessingStatusText = string.Empty;
        }
    }

    public async Task<bool> ExportHistoryAudioAsync(long id, string destinationPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return false;
        }

        DictationRecord? record = _rawHistoryRecords.FirstOrDefault(r => r.Id == id);
        if (record is null || string.IsNullOrEmpty(record.AudioFile))
        {
            return false;
        }

        string? sourcePath = _audioArchiveStore.ResolveFilePath(record.AudioFile);
        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            return false;
        }

        await Task.Run(() => File.Copy(sourcePath, destinationPath, overwrite: true), cancellationToken);
        ShowToast(UiStrings.Get("Toast_AudioExported"));
        return true;
    }

    public string? GetResolvedAudioFilePath(string? audioFile) =>
        string.IsNullOrEmpty(audioFile) ? null : _audioArchiveStore.ResolveFilePath(audioFile);

    public async Task TogglePlayHistoryAudioAsync(long id)
    {
        DictationRecord? record = _rawHistoryRecords.FirstOrDefault(r => r.Id == id);
        if (record is null || string.IsNullOrEmpty(record.AudioFile))
        {
            return;
        }

        string? filePath = _audioArchiveStore.ResolveFilePath(record.AudioFile);
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            return;
        }

        await _audioPlaybackController.TogglePlayAsync(id, filePath);
    }

    public void StopAudioPlayback()
    {
        try
        {
            _audioPlaybackController.Stop();
        }
        catch
        {
            // Ignore playback stop errors.
        }
    }

    public Task<IReadOnlyList<float>> ComputeWaveformBarsAsync(
        string audioFile,
        int barCount = 56,
        CancellationToken cancellationToken = default) =>
        _audioArchiveStore.ComputeWaveformBarsAsync(audioFile, barCount, cancellationToken);

    #endregion

    #region Dictionary Operations

    public void SetDictionaryFilterSource(DictionarySourceFilter filter)
    {
        if (DictionaryFilterSource == filter)
        {
            return;
        }

        DictionaryFilterSource = filter;
        RebuildDictionaryView();
    }

    public void SelectDictionaryEntry(long? id)
    {
        SelectedDictionaryEntry = id.HasValue
            ? _filteredDictionaryEntries.FirstOrDefault(e => e.Id == id.Value)
            : null;
    }

    public DictionaryEntry AddDictionaryEntry(
        string spokenForm,
        string writtenForm,
        string category = "",
        string notes = "")
    {
        DictionaryEntry created = _database.AddDictionaryEntry(
            spokenForm: spokenForm ?? string.Empty,
            writtenForm: writtenForm ?? string.Empty,
            notes: notes ?? string.Empty,
            source: DictionaryEntrySource.Manual,
            category: category ?? string.Empty);

        _rawDictionaryEntries.Insert(0, created);
        _coordinator.DictionaryEntries = _rawDictionaryEntries.ToArray();
        RebuildDictionaryView();
        SelectDictionaryEntry(created.Id);
        return created;
    }

    public void UpdateDictionaryEntry(DictionaryEntry updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        _database.UpdateDictionaryEntry(updated);

        int idx = _rawDictionaryEntries.FindIndex(e => e.Id == updated.Id);
        if (idx >= 0)
        {
            _rawDictionaryEntries[idx] = updated;
        }

        _coordinator.DictionaryEntries = _rawDictionaryEntries.ToArray();
        RebuildDictionaryView();
        SelectDictionaryEntry(updated.Id);
    }

    public void DeleteDictionaryEntry(long id)
    {
        int currentIndex = -1;
        for (int i = 0; i < _filteredDictionaryEntries.Count; i++)
        {
            if (_filteredDictionaryEntries[i].Id == id)
            {
                currentIndex = i;
                break;
            }
        }

        long? nextSelectionId = null;
        if (currentIndex >= 0)
        {
            if (currentIndex + 1 < _filteredDictionaryEntries.Count)
            {
                nextSelectionId = _filteredDictionaryEntries[currentIndex + 1].Id;
            }
            else if (currentIndex - 1 >= 0)
            {
                nextSelectionId = _filteredDictionaryEntries[currentIndex - 1].Id;
            }
        }

        _coordinator.SoftDelete.SoftDeleteDictionaryEntry(id, deletedId =>
        {
            try
            {
                _database.DeleteDictionaryEntry(deletedId);
            }
            catch
            {
                // Best-effort physical deletion.
            }

            RunOnUiThread(() =>
            {
                _rawDictionaryEntries.RemoveAll(e => e.Id == deletedId);
                _coordinator.DictionaryEntries = _rawDictionaryEntries.ToArray();
            });
        });

        RebuildDictionaryView(preferredSelectionId: nextSelectionId);
    }

    public int ImportDictionaryCsv(string csvContent)
    {
        IReadOnlyList<DictionaryImportItem> parsed = DictionaryCSV.Parse(csvContent);
        if (parsed.Count == 0)
        {
            ShowToast(UiStrings.Get("Toast_ImportEmpty"));
            return 0;
        }

        HashSet<(string Spoken, string Written)> existing = new(
            _rawDictionaryEntries.Select(static e => (e.SpokenForm.Trim().ToLowerInvariant(), e.WrittenForm.Trim().ToLowerInvariant())));

        List<DictionaryImportItem> novel = [];
        foreach (DictionaryImportItem item in parsed)
        {
            (string Spoken, string Written) key = (item.SpokenForm.Trim().ToLowerInvariant(), item.WrittenForm.Trim().ToLowerInvariant());
            if (!string.IsNullOrWhiteSpace(item.WrittenForm) && existing.Add(key))
            {
                novel.Add(item);
            }
        }

        if (novel.Count == 0)
        {
            ShowToast(UiStrings.Get("Toast_ImportEmpty"));
            return 0;
        }

        IReadOnlyList<DictionaryEntry> created = _database.AddDictionaryEntriesBatch(novel, DictionaryEntrySource.Manual);
        _rawDictionaryEntries.InsertRange(0, created.Reverse());
        _coordinator.DictionaryEntries = _rawDictionaryEntries.ToArray();

        _searchQuery = string.Empty;
        OnPropertyChanged(nameof(SearchQuery));
        DictionaryFilterSource = DictionarySourceFilter.All;
        RebuildDictionaryView();

        ShowToast($"已导入 {created.Count} 条");
        return created.Count;
    }

    public string ExportDictionaryCsv()
    {
        string csv = DictionaryCSV.Export(_allDictionaryEntries);
        ShowToast($"已导出 {_allDictionaryEntries.Count} 条");
        return csv;
    }

    #endregion

    #region Writing Style Operations

    public void SetWritingStyleSubTab(WritingStyleSubTab subTab)
    {
        ActiveWritingStyleSubTab = subTab;
    }

    public void SetActiveWritingScene(WritingScene scene)
    {
        ActiveWritingScene = scene;
    }

    public void AddAppStyleRule(string bundleId, string appName, WritingScene? scene = null)
    {
        if (string.IsNullOrWhiteSpace(bundleId))
        {
            return;
        }

        WritingScene targetScene = scene ?? _activeWritingScene;
        AppStyleRule rule = new(bundleId.Trim(), string.IsNullOrWhiteSpace(appName) ? bundleId.Trim() : appName.Trim(), targetScene, string.Empty);
        _database.UpsertAppStyleRule(rule);

        int existingIdx = _rawAppStyleRules.FindIndex(r => string.Equals(r.BundleId, rule.BundleId, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            _rawAppStyleRules[existingIdx] = rule;
        }
        else
        {
            _rawAppStyleRules.Add(rule);
        }

        _coordinator.AppStyleRules = _rawAppStyleRules.ToArray();
        RebuildAppStyleRulesView();
    }

    public void UpdateAppStyleRuleScene(string bundleId, WritingScene newScene)
    {
        int idx = _rawAppStyleRules.FindIndex(r => string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return;
        }

        AppStyleRule updated = _rawAppStyleRules[idx] with { Scene = newScene };
        _database.UpsertAppStyleRule(updated);
        _rawAppStyleRules[idx] = updated;
        _coordinator.AppStyleRules = _rawAppStyleRules.ToArray();
        RebuildAppStyleRulesView();
    }

    public void UpdateAppStyleRuleInstruction(string bundleId, string customInstruction)
    {
        int idx = _rawAppStyleRules.FindIndex(r => string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
        {
            return;
        }

        string normalized = customInstruction?.Trim() ?? string.Empty;
        if (string.Equals(_rawAppStyleRules[idx].CustomInstruction, normalized, StringComparison.Ordinal))
        {
            return;
        }

        AppStyleRule updated = _rawAppStyleRules[idx] with { CustomInstruction = normalized };
        _database.UpsertAppStyleRule(updated);
        _rawAppStyleRules[idx] = updated;
        _coordinator.AppStyleRules = _rawAppStyleRules.ToArray();
        RebuildAppStyleRulesView();
    }

    public void RemoveAppStyleRule(string bundleId)
    {
        _database.DeleteAppStyleRule(bundleId);
        _rawAppStyleRules.RemoveAll(r => string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        _coordinator.AppStyleRules = _rawAppStyleRules.ToArray();
        RebuildAppStyleRulesView();
    }

    public async Task ReanalyzePersonalStyleAsync(CancellationToken cancellationToken = default)
    {
        if (_isAnalyzingStyle)
        {
            return;
        }

        IsAnalyzingStyle = true;
        try
        {
            IReadOnlyList<DictationRecord> records = _allHistoryRecords;
            PersonalStyleProfile baseline = StyleLearner.AnalyzeBaseline(records, _styleProfile, _rawAppStyleRules);
            PersonalStyleProfile finalProfile = baseline;

            bool hasDictations = records.Any(static r => r.Mode == DictationMode.Dictation && !string.IsNullOrWhiteSpace(r.FinalText));
            if (hasDictations && _serverState == ServerConnectionState.On)
            {
                try
                {
                    StyleDistillationPrompts prompts = StyleLearner.BuildDistillationPrompts(records);
                    LlamaChatCompletionResult completion = await _llamaClient.CompleteChatAsync(
                        baseUrl: _settings.LlamaBaseURL,
                        modelId: _settings.LlmModelID,
                        systemPrompt: prompts.System,
                        userPrompt: prompts.User,
                        maxTokens: 512,
                        temperature: 0.0,
                        enableThinking: false,
                        cancellationToken: cancellationToken);

                    PersonalStyleProfile? distilled = StyleLearner.ParseDistilledJson(completion.Text, baseline);
                    if (distilled is not null)
                    {
                        long maxId = records.Count > 0 ? records.Max(static r => r.Id) : 0;
                        finalProfile = distilled with
                        {
                            LastDistilledRecordCount = baseline.AnalyzedRecordCount,
                            LastDistilledHistoryId = maxId,
                        };
                    }
                }
                catch
                {
                    // Keep statistical baseline profile when LLM distillation fails.
                }
            }

            StyleProfile = finalProfile;
            _styleProfileStore.Save(finalProfile);
            ShowToast(UiStrings.Get("Toast_StyleUpdated"));
        }
        finally
        {
            IsAnalyzingStyle = false;
        }
    }

    public void ResetPersonalStyle(bool showToast = true)
    {
        _styleProfileStore.Clear();
        StyleProfile = new PersonalStyleProfile();
        if (showToast)
        {
            ShowToast(UiStrings.Get("Toast_StyleReset"));
        }
    }

    #endregion

    #region Toast & Undo Operations

    public void ShowToast(string text)
    {
        _coordinator.SoftDelete.ShowToast(text);
    }

    public void TriggerUndo()
    {
        RestoredSoftDeleteInfo? restored = _coordinator.SoftDelete.UndoPendingDeletion();
        if (restored is null)
        {
            return;
        }

        if (restored.Kind == SoftDeleteTargetKind.History)
        {
            RebuildHistoryView(resetSelectionToFirst: false, preferredSelectionId: restored.Id);
            RecomputeOverviewAnalytics();
        }
        else
        {
            RebuildDictionaryView(preferredSelectionId: restored.Id);
        }
    }

    public void DismissToast(bool commitPendingDelete = false)
    {
        _coordinator.SoftDelete.DismissToast(commitPendingDelete);
    }

    public void CommitPendingDeletions()
    {
        _coordinator.SoftDelete.CommitPendingDeletion();
    }

    #endregion

    #region Walkthrough / Deterministic State Override Helpers

    /// <summary>
    /// Allows <c>--ui-walkthrough</c> scenarios to inject deterministic state snapshots cleanly
    /// without mutating OS settings or performing network I/O.
    /// </summary>
    public void ApplyWalkthroughState(
        ServerConnectionState? serverState = null,
        ModelCollectionState? modelState = null,
        ModelDownloadSnapshot? downloadSnapshot = null,
        ImeRegistrationState? imeState = null,
        bool? micGranted = null,
        bool? isElevated = null,
        bool? isAltGrLayout = null,
        PersonalStyleProfile? styleProfile = null)
    {
        if (micGranted.HasValue) MicGranted = micGranted.Value;
        if (isElevated.HasValue) IsElevated = isElevated.Value;
        if (isAltGrLayout.HasValue) IsAltGrLayout = isAltGrLayout.Value;
        if (imeState.HasValue) ImeState = imeState.Value;
        if (serverState.HasValue) ServerState = serverState.Value;
        if (downloadSnapshot is not null)
        {
            ApplyDownloadSnapshot(downloadSnapshot);
        }
        else if (modelState is ModelCollectionState.Ready or ModelCollectionState.None)
        {
            ApplyDownloadSnapshot(ModelDownloadSnapshot.Empty);
        }

        if (modelState.HasValue) ModelDownloadState = modelState.Value;
        if (styleProfile is not null) StyleProfile = styleProfile;

        RecomputeStatusAndBanners();
    }

    #endregion

    #region Internal View Builders & Subscriptions

    private void WireSubscriptions()
    {
        _coordinator.SoftDelete.ToastChanged += HandleToastChanged;
        _coordinator.SoftDelete.PendingDeletionsChanged += HandlePendingDeletionsChanged;
        _coordinator.PhaseChanged += HandlePipelinePhaseChanged;
        _coordinator.VoiceBarStateChanged += HandleVoiceBarStateChanged;
        _coordinator.HistoryRecordSaved += HandleHistoryRecordSaved;
        _coordinator.AutoCorrectionsLearned += HandleAutoCorrectionsLearned;
        _coordinator.OpenSettingsRequested += HandleOpenSettingsRequested;

        _modelDownloadManager.ProgressChanged += HandleDownloadProgressChanged;
        _audioPlaybackController.StateChanged += HandleAudioPlaybackStateChanged;
        _audioRecorder.LevelUpdated += HandleAudioRecorderLevelUpdated;
        _audioDeviceManager.DevicesChanged += HandleAudioDevicesChanged;
    }

    private void HandleToastChanged(InAppToastInfo? toast)
    {
        RunOnUiThread(() =>
        {
            if (toast is null)
            {
                IsToastVisible = false;
                ToastText = string.Empty;
                ToastHasUndo = false;
            }
            else
            {
                ToastText = toast.Text;
                ToastHasUndo = toast.CanUndo;
                IsToastVisible = true;
            }
        });
    }

    private void HandlePendingDeletionsChanged()
    {
        RunOnUiThread(() =>
        {
            RebuildHistoryView(resetSelectionToFirst: false);
            RebuildDictionaryView();
            RecomputeOverviewAnalytics();
        });
    }

    private void HandlePipelinePhaseChanged(PipelinePhase phase)
    {
        RunOnUiThread(() => PipelinePhase = phase);
    }

    private void HandleVoiceBarStateChanged(VoiceBarState state)
    {
        RunOnUiThread(() =>
        {
            CurrentVoiceBarState = state;
            VoiceBarStateRequested?.Invoke(state);
        });
    }

    private void HandleHistoryRecordSaved(DictationRecord record)
    {
        RunOnUiThread(() =>
        {
            _rawHistoryRecords.Insert(0, record);
            RebuildHistoryView(resetSelectionToFirst: false);
            RecomputeOverviewAnalytics();
            RefreshAudioArchiveUsage();

            if (_settings.EnablePersonalStyleLearning)
            {
                PersonalStyleProfile updatedBaseline = StyleLearner.AnalyzeBaseline(_allHistoryRecords, _styleProfile, _rawAppStyleRules);
                StyleProfile = updatedBaseline;
                _styleProfileStore.Save(updatedBaseline);
            }
        });
    }

    private void HandleAutoCorrectionsLearned(IReadOnlyList<LearnedCorrection> corrections)
    {
        RunOnUiThread(() =>
        {
            _rawDictionaryEntries = _database.ListDictionaryEntries().ToList();
            _coordinator.DictionaryEntries = _rawDictionaryEntries;
            RebuildDictionaryView();
        });
    }

    private void HandleOpenSettingsRequested(SettingsNavigationTarget target)
    {
        RunOnUiThread(() =>
        {
            if (target.Kind == SettingsNavigationDestinationKind.FocusOnboardingWindow)
            {
                OpenOnboardingRequested?.Invoke();
                return;
            }

            ShowMainWindowRequested?.Invoke();
            NavigateToSettings(SettingsPaneExtensions.FromWireId(target.SettingsPane));
        });
    }

    private void HandleDownloadProgressChanged(ModelDownloadSnapshot snapshot)
    {
        RunOnUiThread(() => ApplyDownloadSnapshot(snapshot));
    }

    private void ApplyDownloadSnapshot(ModelDownloadSnapshot snapshot)
    {
        _downloadSnapshot = snapshot;
        _modelDownloadState = snapshot.State;
        if (snapshot.ActivePack.HasValue)
        {
            _selectedModelPack = snapshot.ActivePack.Value;
        }

        _coordinator.ModelState = snapshot.State;
        _coordinator.DownloadPercent = snapshot.Percentage;

        OnPropertyChanged(nameof(DownloadSnapshot));
        OnPropertyChanged(nameof(ModelDownloadState));
        OnPropertyChanged(nameof(SelectedModelPack));
        OnPropertyChanged(nameof(DownloadGotGB));
        OnPropertyChanged(nameof(DownloadTotalGB));
        OnPropertyChanged(nameof(DownloadPercent));
        OnPropertyChanged(nameof(DownloadEtaMinutes));
        RecomputeStatusAndBanners();
    }

    private void HandleAudioPlaybackStateChanged()
    {
        RunOnUiThread(() =>
        {
            PlayingAudioRecordId = _audioPlaybackController.PlayingRecordId;
            AudioPlaybackProgress = _audioPlaybackController.Progress;
        });
    }

    private void HandleAudioRecorderLevelUpdated(float level)
    {
        if (!_isMicLevelTesting)
        {
            return;
        }

        RunOnUiThread(() => CurrentMicLevel = level);
    }

    private void HandleAudioDevicesChanged()
    {
        RunOnUiThread(RefreshAudioDevices);
    }

    private void SyncHotkeyMonitorConfiguration()
    {
        try
        {
            _hotkeyMonitor.UpdateConfiguration(
                _settings.HotkeyActivationMode,
                _settings.DictationShortcuts,
                _settings.TranslationShortcuts);
        }
        catch
        {
            // Ignore in walkthrough or stopped states.
        }
    }

    private void RecomputeStatusAndBanners()
    {
        AppStatus = AppStatusEvaluator.Evaluate(
            hasMicrophonePermission: _micGranted,
            serverState: _serverState,
            modelState: _modelDownloadState,
            llamaBaseUrl: _settings.LlamaBaseURL,
            downloadPercent: _downloadSnapshot.Percentage);

        OverviewBanner = OverviewBannerEvaluator.Evaluate(
            settings: _settings,
            hasMicrophonePermission: _micGranted,
            serverState: _serverState,
            modelState: _modelDownloadState,
            imeState: _imeState,
            isAltGrKeyboardLayout: _isAltGrLayout,
            selectedPack: _selectedModelPack,
            downloadedGB: _downloadSnapshot.DownloadedGB,
            totalGBOverride: _downloadSnapshot.TotalGB > 0 ? _downloadSnapshot.TotalGB : null,
            estimatedMinutesRemaining: _downloadSnapshot.State == ModelCollectionState.Run
                ? _downloadSnapshot.EstimatedMinutesRemaining
                : null);

        SettingsModelsCue = AppStatusEvaluator.EvaluateSettingsModelsCue(
            _serverState,
            _modelDownloadState,
            _downloadSnapshot.Percentage);
    }

    private void RecomputeOverviewAnalytics()
    {
        List<DictationRecord> activeHistory = _rawHistoryRecords
            .Where(r => !_coordinator.SoftDelete.IsHistoryPendingDelete(r.Id))
            .ToList();

        int rangeDays = (int)_overviewRange;
        UsageStatistics stats = UsageAnalytics.Compute(activeHistory, rangeDays: rangeDays);
        OverviewStats = stats;
        OverviewChartSeries = stats.DailyWords30;
        RecentRecords = activeHistory.Take(4).ToArray();

        int topCount = stats.TopApps.Count > 0 ? Math.Max(1, stats.TopApps[0].Count) : 1;
        TopApps = stats.TopApps
            .Take(4)
            .Select(a => new OverviewTopAppItem(
                AppName: a.AppName,
                BundleId: a.BundleId,
                ExecutablePath: AppTileHelper.ResolveExecutablePath(null, a.BundleId, a.AppName) ?? string.Empty,
                Count: a.Count,
                PercentOfTop: Math.Round((double)a.Count / topCount * 100.0, 1)))
            .ToArray();
    }

    private void RebuildHistoryView(bool resetSelectionToFirst, long? preferredSelectionId = null)
    {
        List<DictationRecord> nonDeleted = _rawHistoryRecords
            .Where(r => !_coordinator.SoftDelete.IsHistoryPendingDelete(r.Id))
            .ToList();
        AllHistoryRecords = nonDeleted;

        string query = _activeTab == AppTab.History ? _searchQuery.Trim() : string.Empty;
        List<DictationRecord> filtered = nonDeleted
            .Where(r => MatchesHistoryMode(r, _historyFilterMode) && (string.IsNullOrEmpty(query) || MatchesHistoryQuery(r, query)))
            .ToList();
        FilteredHistoryRecords = filtered;

        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        GroupedHistory = filtered
            .GroupBy(static r => DateOnly.FromDateTime(r.CreatedAt.ToLocalTime().DateTime))
            .Select(g => new HistoryDayGroup(
                DayLabel: MainWindowFormatters.FormatDayLabel(g.First().CreatedAt, today),
                Date: g.Key,
                Records: g.ToArray()))
            .ToArray();

        if (filtered.Count == 0)
        {
            SelectedHistoryRecord = null;
            return;
        }

        if (preferredSelectionId.HasValue)
        {
            DictationRecord? preferred = filtered.FirstOrDefault(r => r.Id == preferredSelectionId.Value);
            if (preferred is not null)
            {
                SelectedHistoryRecord = preferred;
                return;
            }
        }

        if (!resetSelectionToFirst && _selectedHistoryRecord is not null)
        {
            DictationRecord? existing = filtered.FirstOrDefault(r => r.Id == _selectedHistoryRecord.Id);
            if (existing is not null)
            {
                SelectedHistoryRecord = existing;
                return;
            }
        }

        SelectedHistoryRecord = filtered[0];
    }

    private void RecomputeSelectedHistoryDiff()
    {
        if (_selectedHistoryRecord is null
            || _selectedHistoryRecord.IsFailed
            || _selectedHistoryViewMode != HistoryViewMode.Diff)
        {
            SelectedHistoryDiffPieces = [];
            return;
        }

        SelectedHistoryDiffPieces = TranscriptDiff.Compare(
            _selectedHistoryRecord.RawTranscript,
            _selectedHistoryRecord.FinalText);
    }

    private void RebuildDictionaryView(long? preferredSelectionId = null)
    {
        List<DictionaryEntry> nonDeleted = _rawDictionaryEntries
            .Where(e => !_coordinator.SoftDelete.IsDictionaryEntryPendingDelete(e.Id))
            .ToList();
        AllDictionaryEntries = nonDeleted;

        string query = _activeTab == AppTab.Dictionary ? _searchQuery.Trim() : string.Empty;
        List<DictionaryEntry> filtered = nonDeleted
            .Where(e => MatchesDictionarySource(e, _dictionaryFilterSource)
                && (string.IsNullOrEmpty(query) || MatchesDictionaryQuery(e, query)))
            .ToList();
        FilteredDictionaryEntries = filtered;

        if (preferredSelectionId.HasValue)
        {
            SelectedDictionaryEntry = filtered.FirstOrDefault(e => e.Id == preferredSelectionId.Value);
        }
        else if (_selectedDictionaryEntry is not null)
        {
            SelectedDictionaryEntry = filtered.FirstOrDefault(e => e.Id == _selectedDictionaryEntry.Id);
        }
    }

    private void RebuildAppStyleRulesView()
    {
        AllAppStyleRules = _rawAppStyleRules.OrderBy(static r => r.AppName, StringComparer.OrdinalIgnoreCase).ToArray();
        RebuildActiveSceneRules();
        RebuildAddableRunningApps();
    }

    private void RebuildActiveSceneRules()
    {
        ActiveSceneAppRules = _rawAppStyleRules
            .Where(r => r.Scene == _activeWritingScene)
            .OrderBy(static r => r.AppName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void RebuildAddableRunningApps()
    {
        HashSet<string> configured = new(
            _rawAppStyleRules.Select(static r => r.BundleId),
            StringComparer.OrdinalIgnoreCase);

        AddableRunningApps = _runningApps
            .Where(a => !string.IsNullOrWhiteSpace(a.BundleId) && !configured.Contains(a.BundleId))
            .ToArray();
    }

    private void RebuildGlobalSearchSuggestions()
    {
        string q = _searchQuery.Trim();
        if (string.IsNullOrEmpty(q))
        {
            SearchSuggestionGroups = [];
            FlatSearchSuggestions = [];
            IsSearchSuggestionsOpen = false;
            return;
        }

        List<SearchSuggestionGroup> groups = [];
        List<SearchSuggestionItem> flat = [];

        // Group 1: History (max 3 non-failed records)
        List<SearchSuggestionItem> historyHits = _allHistoryRecords
            .Where(r => !r.IsFailed && MatchesHistoryQuery(r, q))
            .Take(3)
            .Select(r => new SearchSuggestionItem(
                Kind: SearchSuggestionKind.History,
                Title: MainWindowFormatters.FormatRecordSingleLinePreview(r),
                Subtitle: r.AppName,
                IconKey: "Icon_history_20_regular",
                HistoryRecordId: r.Id))
            .ToList();
        if (historyHits.Count > 0)
        {
            groups.Add(new SearchSuggestionGroup(UiStrings.Get("Nav_History"), historyHits));
            flat.AddRange(historyHits);
        }

        // Group 2: Personal Dictionary (max 2 entries)
        List<SearchSuggestionItem> dictHits = _allDictionaryEntries
            .Where(e => MatchesDictionaryQuery(e, q))
            .Take(2)
            .Select(e => new SearchSuggestionItem(
                Kind: SearchSuggestionKind.Dictionary,
                Title: e.WrittenForm,
                Subtitle: e.Category,
                IconKey: "Icon_book_open_20_regular",
                DictionaryEntryId: e.Id))
            .ToList();
        if (dictHits.Count > 0)
        {
            groups.Add(new SearchSuggestionGroup(UiStrings.Get("Nav_Dictionary"), dictHits));
            flat.AddRange(dictHits);
        }

        // Group 3: Settings (max 4 entries from the exact 32 FIND items)
        List<SearchSuggestionItem> settingsHits = MainWindowFormatters.SearchableSettings
            .Where(s => s.Label.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Take(4)
            .Select(s => new SearchSuggestionItem(
                Kind: SearchSuggestionKind.Settings,
                Title: s.Label,
                Subtitle: s.PaneDisplayName,
                IconKey: "Icon_settings_20_regular",
                TargetSettingsPane: s.Pane))
            .ToList();
        if (settingsHits.Count > 0)
        {
            groups.Add(new SearchSuggestionGroup(UiStrings.Get("Nav_Settings"), settingsHits));
            flat.AddRange(settingsHits);
        }

        // Empty fallback
        if (groups.Count == 0)
        {
            SearchSuggestionItem emptyItem = new(
                Kind: SearchSuggestionKind.Empty,
                Title: UiStrings.Get("Search_NoMatch"),
                Subtitle: string.Empty,
                IconKey: "Icon_search_20_regular");
            groups.Add(new SearchSuggestionGroup(string.Empty, [emptyItem]));
            flat.Add(emptyItem);
        }

        SearchSuggestionGroups = groups;
        FlatSearchSuggestions = flat;
        IsSearchSuggestionsOpen = true;
    }

    private static bool MatchesHistoryMode(DictationRecord record, HistoryModeFilter filter) => filter switch
    {
        HistoryModeFilter.Dictation => record.Mode == DictationMode.Dictation,
        HistoryModeFilter.Translation => record.Mode == DictationMode.Translation,
        HistoryModeFilter.SelectionEdit => record.Mode == DictationMode.SelectionEdit,
        _ => true,
    };

    private static bool MatchesHistoryQuery(DictationRecord record, string query) =>
        record.FinalText.Contains(query, StringComparison.OrdinalIgnoreCase)
        || record.RawTranscript.Contains(query, StringComparison.OrdinalIgnoreCase)
        || record.AppName.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesDictionarySource(DictionaryEntry entry, DictionarySourceFilter filter) => filter switch
    {
        DictionarySourceFilter.Manual => entry.Source == DictionaryEntrySource.Manual,
        DictionarySourceFilter.AutoLearned => entry.Source == DictionaryEntrySource.AutoLearned,
        _ => true,
    };

    private static bool MatchesDictionaryQuery(DictionaryEntry entry, string query) =>
        entry.SpokenForm.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.WrittenForm.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.Category.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.Notes.Contains(query, StringComparison.OrdinalIgnoreCase);

    private void RunOnUiThread(Action action)
    {
        if (_disposed)
        {
            return;
        }

        DispatcherQueue? dq = _dispatcherQueue;
        if (dq is null || dq.HasThreadAccess)
        {
            action();
        }
        else
        {
            dq.TryEnqueue(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _coordinator.SoftDelete.ToastChanged -= HandleToastChanged;
        _coordinator.SoftDelete.PendingDeletionsChanged -= HandlePendingDeletionsChanged;
        _coordinator.PhaseChanged -= HandlePipelinePhaseChanged;
        _coordinator.VoiceBarStateChanged -= HandleVoiceBarStateChanged;
        _coordinator.HistoryRecordSaved -= HandleHistoryRecordSaved;
        _coordinator.AutoCorrectionsLearned -= HandleAutoCorrectionsLearned;
        _coordinator.OpenSettingsRequested -= HandleOpenSettingsRequested;

        _modelDownloadManager.ProgressChanged -= HandleDownloadProgressChanged;
        _audioPlaybackController.StateChanged -= HandleAudioPlaybackStateChanged;
        _audioRecorder.LevelUpdated -= HandleAudioRecorderLevelUpdated;
        _audioDeviceManager.DevicesChanged -= HandleAudioDevicesChanged;
    }

    #endregion
}

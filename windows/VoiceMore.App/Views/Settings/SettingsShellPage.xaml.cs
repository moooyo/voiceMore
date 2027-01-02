using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using VoiceMore.App.Helpers;
using VoiceMore.App.ViewModels;
using Windows.UI.ViewManagement;

namespace VoiceMore.App.Views.Settings;

/// <summary>
/// Settings shell hosting the centered 1000px header (28px "设置" title on Home; 28px BreadcrumbBar
/// "设置 › &lt;子页&gt;" with Alt+← shortcut on subpages), SlideNavigationTransitionInfo (disabled under
/// reduced motion), accessibility focus management, and strict subpage exit cleanup.
/// </summary>
public sealed partial class SettingsShellPage : Page
{
    private readonly UISettings _uiSettings = new();
    private SettingsPane? _renderedPane;
    private SettingsPane? _pendingReturnFocusPane;
    private bool _pendingFocusBreadcrumbRoot;

    public AppViewModel? ViewModel { get; private set; }
    public Page? ActiveSubpage => SettingsSubpageFrame.Content as Page;
    public bool IsBreadcrumbVisible => SettingsBreadcrumbBar.Visibility == Visibility.Visible;
    public IReadOnlyList<string> BreadcrumbTitles =>
        SettingsBreadcrumbBar.ItemsSource is IEnumerable<SettingsBreadcrumbItem> items
            ? items.Select(static i => i.Title).ToArray()
            : [];

    public SettingsShellPage()
    {
        InitializeComponent();
    }

    public void CleanupActiveSubpage()
    {
        PerformCurrentSubpageCleanup(detachSubpage: false);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        DetachViewModel();
        ViewModel = e.Parameter as AppViewModel ?? App.Current.ViewModel;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        ViewModel.PageNavigationRequested += HandlePageNavigationRequested;

        _renderedPane = null;
        _pendingReturnFocusPane = null;
        _pendingFocusBreadcrumbRoot = false;

        NavigateToPane(ViewModel.ActiveSettingsPane, suppressTransition: true, applyFocusManagement: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);

        PerformCurrentSubpageCleanup(detachSubpage: true);
        DetachViewModel();
        _renderedPane = null;
    }

    private void DetachViewModel()
    {
        if (ViewModel is null)
        {
            return;
        }

        ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        ViewModel.PageNavigationRequested -= HandlePageNavigationRequested;
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (e.PropertyName == nameof(AppViewModel.ActiveSettingsPane))
        {
            NavigateToPane(ViewModel.ActiveSettingsPane, suppressTransition: false, applyFocusManagement: true);
        }
        else if (e.PropertyName == nameof(AppViewModel.IsRecordingHotkey))
        {
            NavigateBackAltLeftAccelerator.IsEnabled = !ViewModel.IsRecordingHotkey;
        }
    }

    private void HandlePageNavigationRequested(AppTab tab, SettingsPane? pane)
    {
        if (tab != AppTab.Settings || ViewModel is null)
        {
            return;
        }

        SettingsPane target = pane ?? ViewModel.ActiveSettingsPane;
        if (_renderedPane == target)
        {
            // Re-entering the same pane (e.g., clicking "设置" while already on Home) resets scroll to top.
            (SettingsSubpageFrame.Content as ISettingsSubpage)?.ResetScrollToTop();
            return;
        }

        NavigateToPane(target, suppressTransition: false, applyFocusManagement: true);
    }

    private void NavigateToPane(SettingsPane targetPane, bool suppressTransition, bool applyFocusManagement)
    {
        if (ViewModel is null)
        {
            return;
        }

        SettingsPane? previousPane = _renderedPane;
        if (previousPane == targetPane && SettingsSubpageFrame.Content is not null)
        {
            UpdateHeader(targetPane);
            return;
        }

        // Spec §1.2: Leaving any subpage stops mic level test, cancels hotkey recorder,
        // closes inline exe editor, and closes open flyouts/dropdowns.
        PerformCurrentSubpageCleanup(detachSubpage: false);

        _renderedPane = targetPane;
        UpdateHeader(targetPane);

        // Determine accessibility focus target (visual-dictation.md Section 8, settings-onboarding-tray.md Section 1.2).
        _pendingReturnFocusPane = null;
        _pendingFocusBreadcrumbRoot = false;
        if (applyFocusManagement)
        {
            if (targetPane == SettingsPane.Home && previousPane.HasValue && previousPane.Value != SettingsPane.Home)
            {
                _pendingReturnFocusPane = previousPane.Value;
            }
            else if (targetPane != SettingsPane.Home)
            {
                _pendingFocusBreadcrumbRoot = true;
            }
        }
        else if (targetPane != SettingsPane.Home)
        {
            // Deep-linking directly into a subpage moves focus to "设置" breadcrumb root.
            _pendingFocusBreadcrumbRoot = true;
        }

        NavigationTransitionInfo transition = ResolveTransition(previousPane, targetPane, suppressTransition);
        Type targetPageType = ResolvePageType(targetPane);

        SettingsSubpageFrame.Navigate(targetPageType, ViewModel, transition);

        // Keep frame back stack clean; SettingsShellPage manages Home <-> Subpage navigation via AppViewModel.
        SettingsSubpageFrame.BackStack.Clear();
    }

    private NavigationTransitionInfo ResolveTransition(
        SettingsPane? previousPane,
        SettingsPane targetPane,
        bool suppressTransition)
    {
        if (suppressTransition || !previousPane.HasValue || !_uiSettings.AnimationsEnabled || App.Current.LaunchOptions.IsUiWalkthrough)
        {
            return new SuppressNavigationTransitionInfo();
        }

        SlideNavigationTransitionEffect effect = targetPane == SettingsPane.Home
            ? SlideNavigationTransitionEffect.FromLeft
            : SlideNavigationTransitionEffect.FromRight;

        return new SlideNavigationTransitionInfo { Effect = effect };
    }

    private static Type ResolvePageType(SettingsPane pane) => pane switch
    {
        SettingsPane.General => typeof(SettingsGeneralPage),
        SettingsPane.Audio => typeof(SettingsAudioPage),
        SettingsPane.Keys => typeof(SettingsKeysPage),
        SettingsPane.Input => typeof(SettingsInputPage),
        SettingsPane.Models => typeof(SettingsModelsPage),
        _ => typeof(SettingsHomePage),
    };

    private void UpdateHeader(SettingsPane pane)
    {
        if (pane == SettingsPane.Home)
        {
            HomeTitleText.Text = UiStrings.Get("Settings_Home");
            HomeTitleText.Visibility = Visibility.Visible;
            SettingsBreadcrumbBar.Visibility = Visibility.Collapsed;
            SettingsBreadcrumbBar.ItemsSource = null;
        }
        else
        {
            HomeTitleText.Visibility = Visibility.Collapsed;
            SettingsBreadcrumbBar.Visibility = Visibility.Visible;
            SettingsBreadcrumbBar.ItemsSource = new SettingsBreadcrumbItem[]
            {
                new(UiStrings.Get("Settings_Home"), IsRoot: true),
                new(pane.GetDisplayTitle(), IsRoot: false),
            };
        }
    }

    private void OnSubpageFrameNavigated(object sender, NavigationEventArgs e)
    {
        if (e.Content is ISettingsSubpage subpage)
        {
            subpage.ResetScrollToTop();
        }

        if (_pendingFocusBreadcrumbRoot)
        {
            _pendingFocusBreadcrumbRoot = false;
            DispatcherQueue.TryEnqueue(FocusBreadcrumbRootItem);
        }
        else if (_pendingReturnFocusPane.HasValue && e.Content is SettingsHomePage homePage)
        {
            SettingsPane paneToFocus = _pendingReturnFocusPane.Value;
            _pendingReturnFocusPane = null;
            DispatcherQueue.TryEnqueue(() => homePage.FocusCategoryCard(paneToFocus));
        }
    }

    private void FocusBreadcrumbRootItem()
    {
        if (SettingsBreadcrumbBar.Visibility != Visibility.Visible)
        {
            return;
        }

        SettingsBreadcrumbBar.UpdateLayout();

        // Focus the first realized BreadcrumbBarItem ("设置") or its inner Button.
        BreadcrumbBarItem? firstItem = SettingsVisualHelpers.FindFirstDescendant<BreadcrumbBarItem>(SettingsBreadcrumbBar);
        if (firstItem is not null)
        {
            Button? innerButton = SettingsVisualHelpers.FindFirstDescendant<Button>(firstItem);
            if (innerButton is not null && innerButton.Focus(FocusState.Programmatic))
            {
                return;
            }

            firstItem.Focus(FocusState.Programmatic);
        }
    }

    private void PerformCurrentSubpageCleanup(bool detachSubpage)
    {
        if (SettingsSubpageFrame.Content is ISettingsSubpage currentSubpage)
        {
            currentSubpage.CleanupOnLeave();
            if (detachSubpage)
            {
                currentSubpage.DetachFromViewModel();
            }
        }

        ViewModel?.StopMicLevelTest();
    }

    private void OnBreadcrumbItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs args)
    {
        if (args.Index == 0 && ViewModel is { ActiveSettingsPane: not SettingsPane.Home })
        {
            ViewModel.NavigateBackFromSettingsSubpage();
        }
    }

    private void OnNavigateBackAcceleratorInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel?.IsRecordingHotkey == true)
        {
            return;
        }

        if (ViewModel?.NavigateBackFromSettingsSubpage() == true)
        {
            args.Handled = true;
        }
    }
}

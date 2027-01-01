using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using VoiceMore.App.Helpers;

namespace VoiceMore.App.Controls;

/// <summary>
/// Renders a 28x28 (or 36x36) rounded application icon by loading the real Windows <c>.exe</c> icon
/// via <see cref="AppTileHelper"/> and falling back cleanly to a deterministic colored first-character tile.
/// </summary>
public sealed partial class AppTileControl : UserControl
{
    public static readonly DependencyProperty AppNameProperty = DependencyProperty.Register(
        nameof(AppName),
        typeof(string),
        typeof(AppTileControl),
        new PropertyMetadata(string.Empty, OnSourcePropertyChanged));

    public static readonly DependencyProperty BundleIdProperty = DependencyProperty.Register(
        nameof(BundleId),
        typeof(string),
        typeof(AppTileControl),
        new PropertyMetadata(string.Empty, OnSourcePropertyChanged));

    public static readonly DependencyProperty ExecutablePathProperty = DependencyProperty.Register(
        nameof(ExecutablePath),
        typeof(string),
        typeof(AppTileControl),
        new PropertyMetadata(string.Empty, OnSourcePropertyChanged));

    public static readonly DependencyProperty TileSizeProperty = DependencyProperty.Register(
        nameof(TileSize),
        typeof(double),
        typeof(AppTileControl),
        new PropertyMetadata(28.0, OnGeometryPropertyChanged));

    public static readonly DependencyProperty TileCornerRadiusProperty = DependencyProperty.Register(
        nameof(TileCornerRadius),
        typeof(CornerRadius),
        typeof(AppTileControl),
        new PropertyMetadata(new CornerRadius(5), OnGeometryPropertyChanged));

    private int _loadGeneration;

    public AppTileControl()
    {
        InitializeComponent();
        ApplyGeometry();
        UpdateFallback();
    }

    public string AppName
    {
        get => (string)GetValue(AppNameProperty);
        set => SetValue(AppNameProperty, value);
    }

    public string BundleId
    {
        get => (string)GetValue(BundleIdProperty);
        set => SetValue(BundleIdProperty, value);
    }

    public string ExecutablePath
    {
        get => (string)GetValue(ExecutablePathProperty);
        set => SetValue(ExecutablePathProperty, value);
    }

    public double TileSize
    {
        get => (double)GetValue(TileSizeProperty);
        set => SetValue(TileSizeProperty, value);
    }

    public CornerRadius TileCornerRadius
    {
        get => (CornerRadius)GetValue(TileCornerRadiusProperty);
        set => SetValue(TileCornerRadiusProperty, value);
    }

    private static void OnGeometryPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppTileControl control)
        {
            control.ApplyGeometry();
        }
    }

    private static void OnSourcePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppTileControl control)
        {
            control.UpdateFallback();
            _ = control.LoadRealIconAsync();
        }
    }

    private void ApplyGeometry()
    {
        double size = Math.Max(16.0, TileSize);
        RootGrid.Width = size;
        RootGrid.Height = size;
        FallbackTile.CornerRadius = TileCornerRadius;
        IconContainer.CornerRadius = TileCornerRadius;
        InitialText.FontSize = size >= 34.0 ? 16.0 : 13.0;
    }

    private void UpdateFallback()
    {
        FallbackTile.Background = AppTileHelper.GetFallbackTileBrush(AppName, BundleId);
        InitialText.Text = AppTileHelper.GetFallbackInitial(AppName, BundleId);
        FallbackTile.Visibility = Visibility.Visible;
        IconContainer.Visibility = Visibility.Collapsed;
        IconImage.Source = null;
    }

    private async Task LoadRealIconAsync()
    {
        int generation = ++_loadGeneration;
        string? exePath = ExecutablePath;
        string? bundleId = BundleId;
        string? appName = AppName;
        int requestPx = TileSize >= 34.0 ? 48 : 32;

        BitmapImage? icon = await AppTileHelper.TryLoadAppIconAsync(exePath, bundleId, appName, requestPx);
        if (generation != _loadGeneration)
        {
            return;
        }

        if (icon is not null)
        {
            IconImage.Source = icon;
            IconContainer.Visibility = Visibility.Visible;
            FallbackTile.Visibility = Visibility.Collapsed;
        }
    }
}

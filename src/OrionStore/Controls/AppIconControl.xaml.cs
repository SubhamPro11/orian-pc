using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OrionStore.Models;
using OrionStore.Services;

namespace OrionStore.Controls;

public sealed partial class AppIconControl : UserControl
{
    public static readonly DependencyProperty SourceItemProperty =
        DependencyProperty.Register(
            nameof(SourceItem),
            typeof(object),
            typeof(AppIconControl),
            new PropertyMetadata(null, OnSourceItemChanged));

    public static readonly DependencyProperty IconSizeProperty =
        DependencyProperty.Register(
            nameof(IconSize),
            typeof(double),
            typeof(AppIconControl),
            new PropertyMetadata(36d, OnIconSizeChanged));

    private CancellationTokenSource? _loadCts;
    private string? _activeKey;

    public object? SourceItem
    {
        get => GetValue(SourceItemProperty);
        set => SetValue(SourceItemProperty, value);
    }

    public double IconSize
    {
        get => (double)GetValue(IconSizeProperty);
        set => SetValue(IconSizeProperty, value);
    }

    public AppIconControl()
    {
        InitializeComponent();
        ApplySize(IconSize);
    }

    private static void OnSourceItemChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppIconControl ctrl)
            ctrl.LoadIconForItem(e.NewValue);
    }

    private static void OnIconSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AppIconControl ctrl && e.NewValue is double size)
            ctrl.ApplySize(size);
    }

    private void ApplySize(double size)
    {
        RootGrid.Width = size;
        RootGrid.Height = size;
        var radius = new CornerRadius(size >= 44 ? 8 : 6);
        MonogramBorder.CornerRadius = radius;
        ImageClipBorder.CornerRadius = radius;
        MonogramText.FontSize = Math.Max(11, Math.Round(size * 0.36));
    }

    private async void LoadIconForItem(object? item)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        IconImage.Source = null;
        ImageClipBorder.Visibility = Visibility.Collapsed;
        MonogramBorder.Visibility = Visibility.Visible;

        if (item == null || Application.Current is not App app)
        {
            MonogramText.Text = "?";
            _activeKey = null;
            return;
        }

        var iconService = app.Services.GetService<IIconService>();
        if (iconService == null)
        {
            MonogramText.Text = "?";
            _activeKey = null;
            return;
        }

        var (name, request) = BuildRequest(item);
        MonogramText.Text = iconService.GetMonogram(name);

        if (request == null)
        {
            _activeKey = null;
            return;
        }

        _activeKey = request.CacheKey;
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        try
        {
            var localPath = await iconService.ResolveIconPathAsync(request, cts.Token);
            if (cts.IsCancellationRequested || _activeKey != request.CacheKey || string.IsNullOrWhiteSpace(localPath))
                return;

            var bmp = new BitmapImage
            {
                DecodePixelWidth = Math.Max(32, (int)(IconSize * 2)),
                CreateOptions = BitmapCreateOptions.IgnoreImageCache
            };
            bmp.UriSource = new Uri(localPath);
            IconImage.Source = bmp;
        }
        catch (OperationCanceledException)
        {
            // Container recycled or unloaded
        }
        catch
        {
            ImageClipBorder.Visibility = Visibility.Collapsed;
            MonogramBorder.Visibility = Visibility.Visible;
        }
    }

    private static (string Name, IconRequest? Request) BuildRequest(object item)
    {
        return item switch
        {
            AppItem a => (a.Name, new IconRequest(
                CacheKey: $"app:{a.Id}",
                CatalogIconUrl: a.IconUrl,
                WinGetIconUrl: a.WinGetIconUrl,
                ExecutablePath: null,
                GitHubOwner: a.GitHubOwner)),

            InstalledAppInfo i => (i.DisplayName, new IconRequest(
                CacheKey: $"installed:{i.Id}:{i.DisplayName}",
                CatalogIconUrl: null,
                WinGetIconUrl: null,
                ExecutablePath: i.DisplayIconPath,
                GitHubOwner: null)),

            UpdateItem u => (u.CatalogApp.Name, new IconRequest(
                CacheKey: $"app:{u.CatalogApp.Id}",
                CatalogIconUrl: u.CatalogApp.IconUrl,
                WinGetIconUrl: u.CatalogApp.WinGetIconUrl,
                ExecutablePath: u.InstalledApp.DisplayIconPath,
                GitHubOwner: u.CatalogApp.GitHubOwner)),

            DownloadItem d => (d.AppName, new IconRequest(
                CacheKey: $"app:{d.AppId}",
                CatalogIconUrl: d.IconUrl,
                WinGetIconUrl: null,
                ExecutablePath: null,
                GitHubOwner: d.GitHubOwner)),

            _ => ("?", null)
        };
    }

    private void OnImageOpened(object sender, RoutedEventArgs e)
    {
        ImageClipBorder.Visibility = Visibility.Visible;
        MonogramBorder.Visibility = Visibility.Collapsed;
    }

    private void OnImageFailed(object sender, ExceptionRoutedEventArgs e)
    {
        ImageClipBorder.Visibility = Visibility.Collapsed;
        MonogramBorder.Visibility = Visibility.Visible;
    }
}

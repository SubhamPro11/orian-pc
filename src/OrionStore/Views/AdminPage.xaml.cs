using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace OrionStore.Views;

public sealed partial class AdminPage : Page
{
    private readonly IGitHubAuthService _auth;
    private readonly IAdminPublishService _publish;
    private readonly MainViewModel _mainVm;

    private GitHubDeviceCodeResponse? _pendingDevice;
    private CancellationTokenSource? _pollCts;
    private JsonArray _draftApps = [];
    private JsonObject _draftConfig = new();
    private bool _hasWriteAccess;

    public AdminPage()
    {
        var services = ((App)Application.Current).Services;
        _auth = services.GetRequiredService<IGitHubAuthService>();
        _publish = services.GetRequiredService<IAdminPublishService>();
        _mainVm = services.GetRequiredService<MainViewModel>();
        InitializeComponent();
        _ = VerifyAccessAsync();
    }

    private async void OnSignInClicked(object sender, RoutedEventArgs e)
    {
        var clientId = ClientIdInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(clientId))
        {
            ShowStatus(InfoBarSeverity.Warning, "Client ID required", "Enter your GitHub OAuth App Client ID to start Device Flow.");
            return;
        }

        _pollCts?.Cancel();
        _pollCts = new CancellationTokenSource();

        _pendingDevice = await _auth.StartDeviceFlowAsync(clientId, _pollCts.Token);
        if (_pendingDevice == null)
        {
            ShowStatus(InfoBarSeverity.Error, "Device Flow failed", "Could not request a device code from GitHub.");
            return;
        }

        DeviceUserCodeText.Text = _pendingDevice.UserCode;
        DeviceCodePanel.Visibility = Visibility.Visible;
        AuthStatusText.Text = "Waiting for GitHub authorization...";

        var token = await _auth.PollForAccessTokenAsync(clientId, _pendingDevice, _pollCts.Token);
        DeviceCodePanel.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(token))
        {
            ShowStatus(InfoBarSeverity.Error, "Sign-in cancelled or expired", "GitHub authorization did not complete.");
            return;
        }

        await VerifyAccessAsync();
    }

    private async void OnOpenDeviceVerificationClicked(object sender, RoutedEventArgs e)
    {
        if (_pendingDevice == null) return;
        var pkg = new DataPackage();
        pkg.SetText(_pendingDevice.UserCode);
        Clipboard.SetContent(pkg);
        await Launcher.LaunchUriAsync(new Uri(_pendingDevice.VerificationUri));
    }

    private async void OnVerifyAccessClicked(object sender, RoutedEventArgs e) => await VerifyAccessAsync();

    private void OnSignOutClicked(object sender, RoutedEventArgs e)
    {
        _pollCts?.Cancel();
        _auth.SignOut();
        _hasWriteAccess = false;
        AdminWorkspacePanel.Visibility = Visibility.Collapsed;
        AuthStatusText.Text = "Signed out";
        ShowStatus(InfoBarSeverity.Informational, "Signed out", "Cleared admin token from Windows Credential Manager.");
    }

    private async Task VerifyAccessAsync()
    {
        var repo = RepoInput.Text.Trim();
        var state = await _auth.CheckAdminAccessAsync(repo);
        _hasWriteAccess = state.IsSignedIn && state.HasWriteAccess;
        AdminWorkspacePanel.Visibility = _hasWriteAccess ? Visibility.Visible : Visibility.Collapsed;

        if (!state.IsSignedIn)
        {
            AuthStatusText.Text = "Not signed in";
            return;
        }

        if (!state.HasWriteAccess)
        {
            AuthStatusText.Text = $"Signed in as {state.Username} (read-only)";
            ShowStatus(InfoBarSeverity.Error, "Write permission required", state.ErrorMessage ?? $"Account '{state.Username}' cannot push to '{repo}'.");
            return;
        }

        AuthStatusText.Text = $"Admin verified: {state.Username}";
        ShowStatus(InfoBarSeverity.Success, "Admin verified", $"Write access confirmed on '{repo}' for '{state.Username}'.");
        await LoadRemoteDraftAsync();
        await RefreshHistoryAsync();
    }

    private async void OnLoadRemoteClicked(object sender, RoutedEventArgs e) => await LoadRemoteDraftAsync();

    private async Task LoadRemoteDraftAsync()
    {
        var (appsJson, cfgJson) = await _publish.LoadRemoteCatalogRawAsync(RepoInput.Text.Trim());
        try
        {
            _draftApps = JsonNode.Parse(appsJson)?.AsArray() ?? [];
        }
        catch
        {
            _draftApps = [];
        }

        try
        {
            _draftConfig = JsonNode.Parse(cfgJson)?.AsObject() ?? new JsonObject();
        }
        catch
        {
            _draftConfig = new JsonObject();
        }

        RefreshDraftInputs();
    }

    private void RefreshDraftInputs()
    {
        ExistingAppsCombo.Items.Clear();
        foreach (var node in _draftApps)
        {
            if (node is JsonObject obj && obj["id"]?.GetValue<string>() is string id)
                ExistingAppsCombo.Items.Add(id);
        }

        if (_draftConfig["notice"] is JsonObject n)
        {
            NoticeTitleBox.Text = n["title"]?.GetValue<string>() ?? string.Empty;
            NoticeMessageBox.Text = n["message"]?.GetValue<string>() ?? string.Empty;
            NoticeShowToggle.IsOn = n["show"]?.GetValue<bool>() ?? false;
        }
        MinStoreVersionBox.Text = _draftConfig["minStoreVersion"]?.GetValue<string>() ?? string.Empty;
        MaintenanceToggle.IsOn = _draftConfig["maintenanceMode"]?.GetValue<bool>() ?? false;

        UpdatePreviews();
    }

    private void OnNewAppClicked(object sender, RoutedEventArgs e)
    {
        ExistingAppsCombo.SelectedIndex = -1;
        AppIdBox.Text = string.Empty;
        AppNameBox.Text = string.Empty;
        AppAuthorBox.Text = string.Empty;
        AppPlatformCombo.SelectedIndex = 0;
        AppCategoryBox.Text = "Utility";
        AppGitHubBox.Text = string.Empty;
        AppWinGetBox.Text = string.Empty;
        AppIconBox.Text = string.Empty;
        AppDownloadBox.Text = string.Empty;
        AppDescBox.Text = string.Empty;
        AppHiddenToggle.IsOn = false;
    }

    private void OnExistingAppSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ExistingAppsCombo.SelectedItem is not string selectedId) return;
        var obj = _draftApps.OfType<JsonObject>()
            .FirstOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), selectedId, StringComparison.OrdinalIgnoreCase));
        if (obj == null) return;

        AppIdBox.Text = obj["id"]?.GetValue<string>() ?? string.Empty;
        AppNameBox.Text = obj["name"]?.GetValue<string>() ?? string.Empty;
        AppAuthorBox.Text = obj["author"]?.GetValue<string>() ?? string.Empty;
        AppCategoryBox.Text = obj["category"]?.GetValue<string>() ?? "Utility";
        AppGitHubBox.Text = obj["githubRepo"]?.GetValue<string>() ?? string.Empty;
        AppWinGetBox.Text = obj["wingetId"]?.GetValue<string>() ?? string.Empty;
        AppIconBox.Text = obj["icon"]?.GetValue<string>() ?? string.Empty;
        AppDownloadBox.Text = obj["downloadUrl"]?.GetValue<string>() ?? string.Empty;
        AppDescBox.Text = obj["description"]?.GetValue<string>() ?? string.Empty;
        AppHiddenToggle.IsOn = obj["hidden"]?.GetValue<bool>() ?? false;
        var plat = obj["platform"]?.GetValue<string>() ?? "PC";
        AppPlatformCombo.SelectedItem = plat;
    }

    private void OnApplyAppDraftClicked(object sender, RoutedEventArgs e)
    {
        var id = AppIdBox.Text.Trim();
        var name = AppNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            ShowStatus(InfoBarSeverity.Warning, "Missing fields", "App ID and Name are required.");
            return;
        }

        var existing = _draftApps.OfType<JsonObject>()
            .FirstOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));

        var target = existing ?? new JsonObject();
        target["id"] = id;
        target["name"] = name;
        target["author"] = string.IsNullOrWhiteSpace(AppAuthorBox.Text) ? "Unknown" : AppAuthorBox.Text.Trim();
        target["platform"] = AppPlatformCombo.SelectedItem as string ?? "PC";
        target["category"] = string.IsNullOrWhiteSpace(AppCategoryBox.Text) ? "Utility" : AppCategoryBox.Text.Trim();
        target["description"] = AppDescBox.Text.Trim();
        target["hidden"] = AppHiddenToggle.IsOn;

        SetOptional(target, "githubRepo", AppGitHubBox.Text);
        SetOptional(target, "wingetId", AppWinGetBox.Text);
        SetOptional(target, "icon", AppIconBox.Text);
        SetOptional(target, "downloadUrl", AppDownloadBox.Text);

        if (existing == null) _draftApps.Add(target);
        RefreshDraftInputs();
    }

    private void OnApplyConfigDraftClicked(object sender, RoutedEventArgs e)
    {
        _draftConfig["maintenanceMode"] = MaintenanceToggle.IsOn;
        SetOptional(_draftConfig, "minStoreVersion", MinStoreVersionBox.Text);
        _draftConfig["notice"] = new JsonObject
        {
            ["id"] = $"notice-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}",
            ["title"] = NoticeTitleBox.Text.Trim(),
            ["message"] = NoticeMessageBox.Text.Trim(),
            ["show"] = NoticeShowToggle.IsOn
        };
        UpdatePreviews();
    }

    private async void OnPublishClicked(object sender, RoutedEventArgs e)
    {
        if (!_hasWriteAccess) return;
        var (ok, sha, err) = await _publish.PublishCatalogAsync(
            RepoInput.Text.Trim(),
            AppsPreviewBox.Text,
            ConfigPreviewBox.Text,
            CommitMsgBox.Text);

        if (!ok)
        {
            ShowStatus(InfoBarSeverity.Error, "Publish failed", err ?? "Could not commit catalog changes.");
            return;
        }

        ShowStatus(InfoBarSeverity.Success, "Published", $"Committed {sha?[..7]} to {RepoInput.Text.Trim()}. Signing workflow will run shortly.");
        await RefreshHistoryAsync();
        await _mainVm.LoadCatalogCommand.ExecuteAsync(null);
    }

    private async void OnRefreshHistoryClicked(object sender, RoutedEventArgs e) => await RefreshHistoryAsync();

    private async Task RefreshHistoryAsync()
    {
        var commits = await _publish.GetHistoryAsync(RepoInput.Text.Trim());
        HistoryList.ItemsSource = commits;
    }

    private async void OnRollbackClicked(object sender, RoutedEventArgs e)
    {
        if (!_hasWriteAccess || HistoryList.SelectedItem is not CatalogCommitInfo commit) return;

        var (appsJson, cfgJson) = await _publish.LoadRemoteCatalogRawAsync(RepoInput.Text.Trim(), commit.Sha);
        var (ok, newSha, err) = await _publish.PublishCatalogAsync(
            RepoInput.Text.Trim(),
            appsJson,
            cfgJson,
            $"Rollback catalog to {commit.ShortSha}");

        if (!ok)
        {
            ShowStatus(InfoBarSeverity.Error, "Rollback failed", err ?? "Could not rollback catalog.");
            return;
        }

        ShowStatus(InfoBarSeverity.Success, "Rollback committed", $"Restored {commit.ShortSha} in new commit {newSha?[..7]}.");
        await LoadRemoteDraftAsync();
        await RefreshHistoryAsync();
    }

    private void UpdatePreviews()
    {
        var opts = new JsonSerializerOptions { WriteIndented = true };
        AppsPreviewBox.Text = _draftApps.ToJsonString(opts);
        ConfigPreviewBox.Text = _draftConfig.ToJsonString(opts);
    }

    private static void SetOptional(JsonObject obj, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) obj.Remove(key);
        else obj[key] = value.Trim();
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        StatusBanner.Severity = severity;
        StatusBanner.Title = title;
        StatusBanner.Message = message;
        StatusBanner.IsOpen = true;
    }
}

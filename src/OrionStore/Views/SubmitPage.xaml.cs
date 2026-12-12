using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OrionStore.Views;

public sealed partial class SubmitPage : Page
{
    private readonly HttpClient _http;

    public SubmitPage()
    {
        _http = ((App)Application.Current).Services.GetRequiredService<HttpClient>();
        InitializeComponent();
    }

    private async void OnInspectClicked(object sender, RoutedEventArgs e)
    {
        var raw = RepoUrlBox.Text?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ShowStatus(InfoBarSeverity.Error, "Invalid URL", "Enter a valid https:// repository URL on GitHub, GitLab, or Codeberg.");
            return;
        }

        var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            ShowStatus(InfoBarSeverity.Error, "Incomplete Repository Path", "Use the format https://host/owner/repo.");
            return;
        }

        string apiUrl;
        if (uri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase))
            apiUrl = $"https://api.github.com/repos/{parts[0]}/{parts[1]}";
        else if (uri.Host.Contains("codeberg.org", StringComparison.OrdinalIgnoreCase))
            apiUrl = $"https://codeberg.org/api/v1/repos/{parts[0]}/{parts[1]}";
        else if (uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase))
            apiUrl = $"https://{uri.Host}/api/v4/projects/{Uri.EscapeDataString(string.Join('/', parts))}";
        else
        {
            ShowStatus(InfoBarSeverity.Warning, "Unsupported Host", "Only GitHub, GitLab, and Codeberg repositories are supported.");
            return;
        }

        InspectBtn.IsEnabled = false;
        InspectRing.IsActive = true;
        InspectRing.Visibility = Visibility.Visible;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            req.Headers.UserAgent.ParseAdd("OrionStorePC/1.0");
            using var res = await _http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                ShowStatus(InfoBarSeverity.Error, "Repository Check Failed", $"Host returned HTTP {(int)res.StatusCode}.");
                return;
            }

            var json = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var desc = doc.RootElement.TryGetProperty("description", out var d) ? d.GetString() : "Repository verified.";
            ShowStatus(InfoBarSeverity.Success, $"Verified {uri.Host} Repository", desc ?? "Ready to submit to Orion-Data.");
        }
        catch
        {
            ShowStatus(InfoBarSeverity.Error, "Network Error", "Couldn't reach the repository host. Check your connection.");
        }
        finally
        {
            InspectBtn.IsEnabled = true;
            InspectRing.IsActive = false;
            InspectRing.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        SubmitStatusBar.Severity = severity;
        SubmitStatusBar.Title = title;
        SubmitStatusBar.Message = message;
        SubmitStatusBar.IsOpen = true;
        SubmitStatusBar.Visibility = Visibility.Visible;
    }
}

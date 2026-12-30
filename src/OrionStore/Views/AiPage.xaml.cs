using System.Collections.ObjectModel;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OrionStore.Models;
using OrionStore.Services;
using OrionStore.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace OrionStore.Views;

public sealed partial class AiPage : Page
{
    private readonly IOrionAiService _ai;
    private readonly ICredentialService _creds;
    private readonly MainViewModel _vm;
    private readonly ObservableCollection<AiChatMessage> _messages = [];
    private CancellationTokenSource? _streamCts;

    public AiPage()
    {
        var services = ((App)Application.Current).Services;
        _ai = services.GetRequiredService<IOrionAiService>();
        _creds = services.GetRequiredService<ICredentialService>();
        _vm = services.GetRequiredService<MainViewModel>();
        InitializeComponent();

        HistoryList.ItemsSource = _messages;
        ProviderBox.ItemsSource = Enum.GetValues<AiProvider>();
        AppContextBox.ItemsSource = _vm.AllApps.Take(60).Select(a => $"{a.Name} ({a.LatestVersion})").ToList();
        LoadUiFromService();
    }

    private void LoadUiFromService()
    {
        var s = _ai.Settings;
        var active = s.Enabled && s.ConsentAccepted && s.ConsentedProvider == s.SelectedProvider;
        ConsentPanel.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        WorkspacePanel.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        DeleteHistoryBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        DisableAiBtn.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        ConsentProviderText.Text = $"Selected provider: {s.SelectedProvider}";
        ConsentPrivacyText.Text = $"Provider privacy policy: {OrionAiService.GetPrivacyPolicyUrl(s.SelectedProvider)}";

        ProviderBox.SelectedItem = s.SelectedProvider;
        ModelBox.Text = string.IsNullOrWhiteSpace(s.Model) ? OrionAiService.GetDefaultModel(s.SelectedProvider) : s.Model;
        CustomUrlBox.Text = s.CustomEndpointUrl;
        UpdateEndpointPreview();

        _messages.Clear();
        foreach (var m in _ai.History) _messages.Add(m);
    }

    private void UpdateEndpointPreview()
    {
        if (ProviderBox.SelectedItem is not AiProvider p) return;
        CustomUrlRow.Visibility = p == AiProvider.Custom ? Visibility.Visible : Visibility.Collapsed;
        var url = OrionAiService.ResolveEndpointUrl(p, CustomUrlBox.Text, ModelBox.Text);
        EndpointPreviewText.Text = $"API key will be sent to: {url}";
    }

    private void OnAcceptConsentClicked(object sender, RoutedEventArgs e)
    {
        var s = _ai.Settings;
        s.ConsentAccepted = true;
        s.Enabled = true;
        s.ConsentedProvider = s.SelectedProvider;
        _ai.SaveSettings(s);
        LoadUiFromService();
    }

    private void OnDisableAiClicked(object sender, RoutedEventArgs e)
    {
        var s = _ai.Settings;
        s.Enabled = false;
        _ai.SaveSettings(s);
        LoadUiFromService();
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderBox.SelectedItem is AiProvider p)
        {
            if (e.RemovedItems.Count > 0)
            {
                ModelBox.Text = OrionAiService.GetDefaultModel(p);
                var s = _ai.Settings;
                if (s.SelectedProvider != p)
                {
                    s.SelectedProvider = p;
                    s.Model = ModelBox.Text;
                    _ai.SaveSettings(s);
                    LoadUiFromService();
                    return;
                }
            }
            UpdateEndpointPreview();
        }
    }

    private void OnAppContextChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AppContextBox.SelectedItem is string ctx && !string.IsNullOrWhiteSpace(ctx))
        {
            ContextPreviewText.Text = $"Attached context (marked untrusted metadata): {ctx}";
            ContextPreviewText.Visibility = Visibility.Visible;
        }
        else
        {
            ContextPreviewText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCustomUrlChanged(object sender, TextChangedEventArgs e) => UpdateEndpointPreview();

    private async void OnLoadModelsClicked(object sender, RoutedEventArgs e)
    {
        if (ProviderBox.SelectedItem is not AiProvider p) return;
        LoadModelsBtn.IsEnabled = false;
        AiStatusText.Text = $"Loading models for {p}...";
        try
        {
            var models = await _ai.FetchModelsAsync(p, CustomUrlBox.Text);
            if (models.Count > 0)
            {
                ModelBox.ItemsSource = models;
                ModelBox.SelectedItem = models[0];
                AiStatusText.Text = $"Loaded {models.Count} model(s) for {p}.";
            }
            else
            {
                AiStatusText.Text = $"No models returned by {p}; using fallback default (may be outdated).";
            }
        }
        catch (Exception ex)
        {
            AiStatusText.Text = ex.Message;
        }
        finally
        {
            LoadModelsBtn.IsEnabled = true;
        }
    }

    private void OnSaveAiSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (ProviderBox.SelectedItem is not AiProvider p) return;
        if (p == AiProvider.Custom)
        {
            var (valid, _, err) = OrionAiService.ValidateCustomEndpoint(CustomUrlBox.Text);
            if (!valid)
            {
                AiStatusText.Text = err ?? "Invalid custom endpoint.";
                return;
            }
        }

        var s = _ai.Settings;
        s.SelectedProvider = p;
        s.Model = ModelBox.Text.Trim();
        s.CustomEndpointUrl = CustomUrlBox.Text.Trim();
        _ai.SaveSettings(s);

        if (!string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            _creds.SaveAiApiKey(p, ApiKeyBox.Password.Trim());
            ApiKeyBox.Password = string.Empty;
        }

        UpdateEndpointPreview();
        AiStatusText.Text = $"Saved {p} settings.";
    }

    private void OnClearAiKeyClicked(object sender, RoutedEventArgs e)
    {
        if (ProviderBox.SelectedItem is AiProvider p)
        {
            _creds.ClearAiApiKey(p);
            AiStatusText.Text = $"Cleared {p} API key from Credential Manager.";
        }
    }

    private void OnQuickPromptClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string prefix)
        {
            PromptBox.Text = prefix;
            PromptBox.Focus(FocusState.Programmatic);
            PromptBox.SelectionStart = prefix.Length;
        }
    }

    private void OnPromptKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = SendPromptAsync();
        }
    }

    private void OnSendClicked(object sender, RoutedEventArgs e) => _ = SendPromptAsync();

    private void OnStopClicked(object sender, RoutedEventArgs e) => _streamCts?.Cancel();

    private async Task SendPromptAsync()
    {
        var prompt = PromptBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(prompt)) return;

        PromptBox.Text = string.Empty;
        SendBtn.IsEnabled = false;
        StopBtn.IsEnabled = true;
        AiStatusText.Text = "Streaming response...";

        var ctx = AppContextBox.SelectedItem as string;
        _messages.Add(new AiChatMessage { Role = "user", Content = string.IsNullOrWhiteSpace(ctx) ? prompt : $"{prompt} [{ctx}]" });
        var assistantMsg = new AiChatMessage { Role = "assistant", Content = string.Empty };
        _messages.Add(assistantMsg);

        _streamCts?.Dispose();
        _streamCts = new CancellationTokenSource();

        var sb = new StringBuilder();
        try
        {
            await foreach (var chunk in _ai.StreamChatAsync(prompt, ctx, _streamCts.Token))
            {
                sb.Append(chunk);
                assistantMsg.Content = sb.ToString();
                // Force refresh of the last item in ItemsControl
                var idx = _messages.Count - 1;
                _messages[idx] = new AiChatMessage { Role = "assistant", Content = assistantMsg.Content };
            }
            AiStatusText.Text = "Done.";
        }
        catch (OperationCanceledException)
        {
            AiStatusText.Text = "Stopped.";
        }
        catch (Exception ex)
        {
            AiStatusText.Text = ex.Message;
        }
        finally
        {
            SendBtn.IsEnabled = true;
            StopBtn.IsEnabled = false;
        }
    }

    private void OnCopyMessageClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string text)
        {
            var dp = new DataPackage();
            dp.SetText(text);
            Clipboard.SetContent(dp);
            AiStatusText.Text = "Copied to clipboard.";
        }
    }

    private void OnDeleteHistoryClicked(object sender, RoutedEventArgs e)
    {
        _ai.DeleteAllHistory();
        _messages.Clear();
        AiStatusText.Text = "Conversation history deleted.";
    }
}

using System.Net.Http.Headers;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IGitHubAuthService
{
    Task<GitHubDeviceCodeResponse?> StartDeviceFlowAsync(string clientId, CancellationToken ct = default);
    Task<string?> PollForAccessTokenAsync(string clientId, GitHubDeviceCodeResponse device, CancellationToken ct = default);
    Task<GitHubAuthState> CheckAdminAccessAsync(string ownerRepo, CancellationToken ct = default);
    void SignOut();
}

public sealed class GitHubAuthService : IGitHubAuthService
{
    private readonly HttpClient _http;
    private readonly ICredentialService _credentials;

    public GitHubAuthService(HttpClient http, ICredentialService credentials)
    {
        _http = http;
        _credentials = credentials;
    }

    public async Task<GitHubDeviceCodeResponse?> StartDeviceFlowAsync(string clientId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId.Trim(),
                ["scope"] = "public_repo"
            })
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("device_code", out var dc) || !root.TryGetProperty("user_code", out var uc))
            return null;

        return new GitHubDeviceCodeResponse
        {
            DeviceCode = dc.GetString() ?? string.Empty,
            UserCode = uc.GetString() ?? string.Empty,
            VerificationUri = root.TryGetProperty("verification_uri", out var vu) ? vu.GetString() ?? "https://github.com/login/device" : "https://github.com/login/device",
            ExpiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 900,
            Interval = root.TryGetProperty("interval", out var iv) ? iv.GetInt32() : 5
        };
    }

    public async Task<string?> PollForAccessTokenAsync(string clientId, GitHubDeviceCodeResponse device, CancellationToken ct = default)
    {
        var intervalSec = Math.Max(5, device.Interval);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, device.ExpiresIn));

        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(intervalSec), ct);

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId.Trim(),
                    ["device_code"] = device.DeviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
                })
            };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) continue;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var tokEl))
            {
                var token = tokEl.GetString();
                if (!string.IsNullOrWhiteSpace(token))
                {
                    _credentials.SaveAdminToken(token);
                    return token;
                }
            }

            if (root.TryGetProperty("error", out var errEl))
            {
                var err = errEl.GetString();
                if (err == "slow_down")
                {
                    intervalSec += 5;
                    continue;
                }
                if (err == "authorization_pending")
                    continue;
                return null;
            }
        }

        return null;
    }

    public async Task<GitHubAuthState> CheckAdminAccessAsync(string ownerRepo, CancellationToken ct = default)
    {
        var token = _credentials.GetAdminToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            return new GitHubAuthState { IsSignedIn = false, HasWriteAccess = false, ErrorMessage = "Not signed in." };
        }

        try
        {
            using var userReq = CreateGitHubRequest(HttpMethod.Get, "https://api.github.com/user", token);
            using var userResp = await _http.SendAsync(userReq, ct);
            if (!userResp.IsSuccessStatusCode)
            {
                return new GitHubAuthState
                {
                    IsSignedIn = false,
                    HasWriteAccess = false,
                    ErrorMessage = $"GitHub authentication failed ({(int)userResp.StatusCode})."
                };
            }

            var userJson = await userResp.Content.ReadAsStringAsync(ct);
            using var userDoc = JsonDocument.Parse(userJson);
            var login = userDoc.RootElement.TryGetProperty("login", out var l) ? l.GetString() : "unknown";

            using var repoReq = CreateGitHubRequest(HttpMethod.Get, $"https://api.github.com/repos/{ownerRepo}", token);
            using var repoResp = await _http.SendAsync(repoReq, ct);
            if (!repoResp.IsSuccessStatusCode)
            {
                return new GitHubAuthState
                {
                    IsSignedIn = true,
                    Username = login,
                    HasWriteAccess = false,
                    ErrorMessage = $"Cannot access repository '{ownerRepo}' ({(int)repoResp.StatusCode})."
                };
            }

            var repoJson = await repoResp.Content.ReadAsStringAsync(ct);
            using var repoDoc = JsonDocument.Parse(repoJson);
            bool canPush = false;
            if (repoDoc.RootElement.TryGetProperty("permissions", out var perms))
            {
                canPush = (perms.TryGetProperty("push", out var p) && p.ValueKind == JsonValueKind.True) ||
                          (perms.TryGetProperty("admin", out var a) && a.ValueKind == JsonValueKind.True);
            }

            return new GitHubAuthState
            {
                IsSignedIn = true,
                Username = login,
                HasWriteAccess = canPush,
                ErrorMessage = canPush ? null : $"User '{login}' does not have write permission on '{ownerRepo}'."
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new GitHubAuthState
            {
                IsSignedIn = false,
                HasWriteAccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    public void SignOut() => _credentials.ClearAdminToken();

    private static HttpRequestMessage CreateGitHubRequest(HttpMethod method, string url, string token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("OrionStore-PC/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return req;
    }
}

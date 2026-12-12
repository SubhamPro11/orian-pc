using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public interface IAdminPublishService
{
    Task<(string AppsJson, string ConfigJson)> LoadRemoteCatalogRawAsync(string ownerRepo, string? gitRef = null, CancellationToken ct = default);
    Task<List<CatalogCommitInfo>> GetHistoryAsync(string ownerRepo, CancellationToken ct = default);
    Task<(bool Success, string? CommitSha, string? ErrorMessage)> PublishCatalogAsync(
        string ownerRepo,
        string appsJson,
        string configJson,
        string commitMessage,
        CancellationToken ct = default);
}

public sealed class AdminPublishService : IAdminPublishService
{
    private readonly HttpClient _http;
    private readonly ICredentialService _credentials;
    private readonly IGitHubAuthService _auth;

    public AdminPublishService(HttpClient http, ICredentialService credentials, IGitHubAuthService auth)
    {
        _http = http;
        _credentials = credentials;
        _auth = auth;
    }

    public async Task<(string AppsJson, string ConfigJson)> LoadRemoteCatalogRawAsync(
        string ownerRepo,
        string? gitRef = null,
        CancellationToken ct = default)
    {
        var branchOrSha = string.IsNullOrWhiteSpace(gitRef) ? "main" : gitRef.Trim();
        var appsJson = await FetchFileOrDefaultAsync(ownerRepo, "catalog/apps.json", branchOrSha, "[]", ct);
        var configJson = await FetchFileOrDefaultAsync(ownerRepo, "catalog/config.json", branchOrSha, "{}", ct);
        return (appsJson, configJson);
    }

    public async Task<List<CatalogCommitInfo>> GetHistoryAsync(string ownerRepo, CancellationToken ct = default)
    {
        var token = _credentials.GetAdminToken();
        using var req = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{ownerRepo}/commits?path=catalog&per_page=15", token);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return [];

        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

        var list = new List<CatalogCommitInfo>();
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var sha = item.TryGetProperty("sha", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            if (!item.TryGetProperty("commit", out var c)) continue;
            var msg = c.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
            var author = c.TryGetProperty("author", out var a) && a.TryGetProperty("name", out var n)
                ? n.GetString() ?? "Unknown"
                : "Unknown";
            var date = c.TryGetProperty("author", out var a2) && a2.TryGetProperty("date", out var d) &&
                       DateTimeOffset.TryParse(d.GetString(), out var parsedDate)
                ? parsedDate
                : DateTimeOffset.MinValue;

            list.Add(new CatalogCommitInfo { Sha = sha, Message = msg, Author = author, Date = date });
        }
        return list;
    }

    public async Task<(bool Success, string? CommitSha, string? ErrorMessage)> PublishCatalogAsync(
        string ownerRepo,
        string appsJson,
        string configJson,
        string commitMessage,
        CancellationToken ct = default)
    {
        // Enforce real GitHub write permission check before publishing
        var authState = await _auth.CheckAdminAccessAsync(ownerRepo, ct);
        if (!authState.IsSignedIn || !authState.HasWriteAccess)
        {
            return (false, null, authState.ErrorMessage ?? "Write permission on the catalog repository is required.");
        }

        // Validate JSON before committing
        try
        {
            using var appsDoc = JsonDocument.Parse(appsJson);
            if (appsDoc.RootElement.ValueKind != JsonValueKind.Array)
                return (false, null, "catalog/apps.json must be a JSON array.");

            using var cfgDoc = JsonDocument.Parse(configJson);
            if (cfgDoc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, null, "catalog/config.json must be a JSON object.");
        }
        catch (JsonException ex)
        {
            return (false, null, $"Invalid JSON: {ex.Message}");
        }

        var token = _credentials.GetAdminToken();
        if (string.IsNullOrWhiteSpace(token))
            return (false, null, "Not signed in.");

        try
        {
            // 1. Get main branch HEAD commit SHA & tree SHA
            using var refReq = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{ownerRepo}/git/ref/heads/main", token);
            using var refResp = await _http.SendAsync(refReq, ct);
            if (!refResp.IsSuccessStatusCode)
                return (false, null, $"Failed to read main branch ({(int)refResp.StatusCode}).");

            using var refDoc = JsonDocument.Parse(await refResp.Content.ReadAsStringAsync(ct));
            var parentSha = refDoc.RootElement.GetProperty("object").GetProperty("sha").GetString()!;

            using var commitReq = CreateRequest(HttpMethod.Get, $"https://api.github.com/repos/{ownerRepo}/git/commits/{parentSha}", token);
            using var commitResp = await _http.SendAsync(commitReq, ct);
            if (!commitResp.IsSuccessStatusCode)
                return (false, null, $"Failed to read base commit ({(int)commitResp.StatusCode}).");

            using var commitDoc = JsonDocument.Parse(await commitResp.Content.ReadAsStringAsync(ct));
            var baseTreeSha = commitDoc.RootElement.GetProperty("tree").GetProperty("sha").GetString()!;

            // 2. Create blobs for apps.json & config.json
            var appsBlobSha = await CreateBlobAsync(ownerRepo, token, appsJson, ct);
            var cfgBlobSha = await CreateBlobAsync(ownerRepo, token, configJson, ct);

            // 3. Create new tree
            var treePayload = JsonSerializer.Serialize(new
            {
                base_tree = baseTreeSha,
                tree = new[]
                {
                    new { path = "catalog/apps.json", mode = "100644", type = "blob", sha = appsBlobSha },
                    new { path = "catalog/config.json", mode = "100644", type = "blob", sha = cfgBlobSha }
                }
            });
            using var treeReq = CreateJsonRequest(HttpMethod.Post, $"https://api.github.com/repos/{ownerRepo}/git/trees", token, treePayload);
            using var treeResp = await _http.SendAsync(treeReq, ct);
            if (!treeResp.IsSuccessStatusCode)
                return (false, null, $"Failed to create git tree ({(int)treeResp.StatusCode}).");

            using var treeDoc = JsonDocument.Parse(await treeResp.Content.ReadAsStringAsync(ct));
            var newTreeSha = treeDoc.RootElement.GetProperty("sha").GetString()!;

            // 4. Create commit
            var msg = string.IsNullOrWhiteSpace(commitMessage) ? "Update Orion Store PC catalog" : commitMessage.Trim();
            var newCommitPayload = JsonSerializer.Serialize(new
            {
                message = msg,
                tree = newTreeSha,
                parents = new[] { parentSha }
            });
            using var newCommitReq = CreateJsonRequest(HttpMethod.Post, $"https://api.github.com/repos/{ownerRepo}/git/commits", token, newCommitPayload);
            using var newCommitResp = await _http.SendAsync(newCommitReq, ct);
            if (!newCommitResp.IsSuccessStatusCode)
                return (false, null, $"Failed to create commit ({(int)newCommitResp.StatusCode}).");

            using var newCommitDoc = JsonDocument.Parse(await newCommitResp.Content.ReadAsStringAsync(ct));
            var newCommitSha = newCommitDoc.RootElement.GetProperty("sha").GetString()!;

            // 5. Update heads/main ref (non-force)
            var patchPayload = JsonSerializer.Serialize(new { sha = newCommitSha, force = false });
            using var patchReq = CreateJsonRequest(HttpMethod.Patch, $"https://api.github.com/repos/{ownerRepo}/git/refs/heads/main", token, patchPayload);
            using var patchResp = await _http.SendAsync(patchReq, ct);
            if (!patchResp.IsSuccessStatusCode)
                return (false, null, $"Failed to update main branch ({(int)patchResp.StatusCode}).");

            return (true, newCommitSha, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, null, ex.Message);
        }
    }

    private async Task<string> CreateBlobAsync(string ownerRepo, string token, string content, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { content, encoding = "utf-8" });
        using var req = CreateJsonRequest(HttpMethod.Post, $"https://api.github.com/repos/{ownerRepo}/git/blobs", token, payload);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("sha").GetString()!;
    }

    private async Task<string> FetchFileOrDefaultAsync(
        string ownerRepo,
        string path,
        string gitRef,
        string fallback,
        CancellationToken ct)
    {
        var token = _credentials.GetAdminToken();
        using var req = CreateRequest(
            HttpMethod.Get,
            $"https://api.github.com/repos/{ownerRepo}/contents/{path}?ref={Uri.EscapeDataString(gitRef)}",
            token);
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw+json"));

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return fallback;
        var text = await resp.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? token)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("OrionStore-PC/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    private static HttpRequestMessage CreateJsonRequest(HttpMethod method, string url, string token, string json)
    {
        var req = CreateRequest(method, url, token);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }
}

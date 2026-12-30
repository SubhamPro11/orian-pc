using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using OrionStore.Models;

namespace OrionStore.Services;

public sealed class ReleaseFetchResult
{
    public List<VersionOption> Versions { get; init; } = [];
    public bool IsRateLimited { get; init; }
    public string? ErrorMessage { get; init; }
    public string? RedirectedRepoUrl { get; init; }
}

public interface IReleaseService
{
    Task<ReleaseFetchResult> FetchReleasesAsync(AppItem app, CancellationToken ct = default);
    Task<RateLimitInfo?> GetGitHubRateLimitAsync(CancellationToken ct = default);
}

public sealed class ReleaseService : IReleaseService
{
    private readonly HttpClient _http;
    private readonly ICredentialService _credentials;
    private readonly SemaphoreSlim _concurrencyGate = new(3, 3);

    public ReleaseService(HttpClient http, ICredentialService credentials)
    {
        _http = http;
        _credentials = credentials;
    }

    public async Task<ReleaseFetchResult> FetchReleasesAsync(AppItem app, CancellationToken ct = default)
    {
        await _concurrencyGate.WaitAsync(ct);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            return app.SourceProvider switch
            {
                SourceProvider.GitHub => await FetchGitHubReleasesAsync(app, timeoutCts.Token),
                SourceProvider.GitLab => await FetchGitLabReleasesAsync(app, timeoutCts.Token),
                SourceProvider.Codeberg => await FetchCodebergReleasesAsync(app, timeoutCts.Token),
                _ => new ReleaseFetchResult()
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ReleaseFetchResult { ErrorMessage = "Release request timed out." };
        }
        finally
        {
            _concurrencyGate.Release();
        }
    }

    public async Task<RateLimitInfo?> GetGitHubRateLimitAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/rate_limit");
            ApplyGitHubHeaders(req);
            using var res = await _http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;

            var json = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("resources", out var resources) ||
                !resources.TryGetProperty("core", out var core))
            {
                return null;
            }

            var limit = core.TryGetProperty("limit", out var l) ? l.GetInt32() : 0;
            var remaining = core.TryGetProperty("remaining", out var r) ? r.GetInt32() : 0;
            DateTimeOffset? resetUtc = core.TryGetProperty("reset", out var rs)
                ? DateTimeOffset.FromUnixTimeSeconds(rs.GetInt64())
                : null;

            return new RateLimitInfo
            {
                Limit = limit,
                Remaining = remaining,
                ResetUtc = resetUtc
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<ReleaseFetchResult> FetchGitHubReleasesAsync(AppItem app, CancellationToken ct)
    {
        var repo = ExtractRepoPath(app.GitHubRepo, app.RepoUrl, "github.com");
        if (string.IsNullOrWhiteSpace(repo)) return new ReleaseFetchResult();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases?per_page=15");
        ApplyGitHubHeaders(req);

        using var res = await _http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Forbidden || res.StatusCode == (HttpStatusCode)429)
        {
            return new ReleaseFetchResult
            {
                IsRateLimited = true,
                ErrorMessage = "GitHub API rate limit reached. Add a Personal Access Token in Settings for 5,000 requests/hour."
            };
        }
        if (!res.IsSuccessStatusCode)
        {
            return new ReleaseFetchResult { ErrorMessage = $"GitHub API returned {(int)res.StatusCode}." };
        }

        var json = await res.Content.ReadAsStringAsync(ct);
        string? redirectedUrl = null;
        if (res.RequestMessage?.RequestUri is { } finalUri &&
            finalUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            // Check if GitHub API redirected from /repos/old/repo to /repos/new/repo
            var m = System.Text.RegularExpressions.Regex.Match(
                finalUri.AbsolutePath,
                @"^/repos/([^/]+/[^/]+)/releases",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && !m.Groups[1].Value.Equals(repo, StringComparison.OrdinalIgnoreCase))
            {
                redirectedUrl = $"https://github.com/{m.Groups[1].Value}";
            }
        }
        return new ReleaseFetchResult
        {
            Versions = ParseGitHubOrCodebergReleases(json, app.ReleaseKeyword),
            RedirectedRepoUrl = redirectedUrl
        };
    }

    private async Task<ReleaseFetchResult> FetchCodebergReleasesAsync(AppItem app, CancellationToken ct)
    {
        var repo = ExtractRepoPath(app.CodebergRepo, app.RepoUrl, "codeberg.org");
        if (string.IsNullOrWhiteSpace(repo)) return new ReleaseFetchResult();

        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://codeberg.org/api/v1/repos/{repo}/releases?limit=15");
        req.Headers.UserAgent.ParseAdd("OrionStorePC/1.0");

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            return new ReleaseFetchResult { ErrorMessage = $"Codeberg API returned {(int)res.StatusCode}." };
        }

        var json = await res.Content.ReadAsStringAsync(ct);
        string? redirectedUrl = null;
        if (res.RequestMessage?.RequestUri is { } finalUri &&
            finalUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            // Check if GitHub API redirected from /repos/old/repo to /repos/new/repo
            var m = System.Text.RegularExpressions.Regex.Match(
                finalUri.AbsolutePath,
                @"^/repos/([^/]+/[^/]+)/releases",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success && !m.Groups[1].Value.Equals(repo, StringComparison.OrdinalIgnoreCase))
            {
                redirectedUrl = $"https://github.com/{m.Groups[1].Value}";
            }
        }
        return new ReleaseFetchResult
        {
            Versions = ParseGitHubOrCodebergReleases(json, app.ReleaseKeyword),
            RedirectedRepoUrl = redirectedUrl
        };
    }

    private async Task<ReleaseFetchResult> FetchGitLabReleasesAsync(AppItem app, CancellationToken ct)
    {
        var domain = string.IsNullOrWhiteSpace(app.GitLabDomain) ? "gitlab.com" : app.GitLabDomain.Trim();
        var repo = ExtractRepoPath(app.GitLabRepo, app.RepoUrl, domain);
        if (string.IsNullOrWhiteSpace(repo)) return new ReleaseFetchResult();

        var encoded = Uri.EscapeDataString(repo);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://{domain}/api/v4/projects/{encoded}/releases?per_page=15");
        req.Headers.UserAgent.ParseAdd("OrionStorePC/1.0");

        using var res = await _http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            return new ReleaseFetchResult { ErrorMessage = $"GitLab API returned {(int)res.StatusCode}." };
        }

        var json = await res.Content.ReadAsStringAsync(ct);
        return new ReleaseFetchResult { Versions = ParseGitLabReleases(json, app.ReleaseKeyword) };
    }

    public static List<VersionOption> ParseGitHubOrCodebergReleases(string json, string? releaseKeyword = null)
    {
        var versions = new List<VersionOption>();
        if (string.IsNullOrWhiteSpace(json)) return versions;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return versions;

            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.ValueKind != JsonValueKind.Object) continue;
                var tag = rel.TryGetProperty("tag_name", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                var name = rel.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var body = rel.TryGetProperty("body", out var b) ? b.GetString() : null;
                var isPre = rel.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
                DateTimeOffset? published = rel.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(pa.GetString(), out var dt)
                    ? dt
                    : null;

                if (!rel.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                    continue;

                var variants = new List<AppVariant>();
                foreach (var a in assetsEl.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var aName = a.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                    var aUrl = CatalogParser.SanitizeUrl(a.TryGetProperty("browser_download_url", out var au) ? au.GetString() : null);
                    if (aUrl == "#") continue;

                    var pkgType = CatalogParser.DeterminePackageType(aName);
                    if (pkgType == PackageType.Unknown) continue;

                    if (!string.IsNullOrWhiteSpace(releaseKeyword) &&
                        !aName.Contains(releaseKeyword, StringComparison.OrdinalIgnoreCase) &&
                        !tag.Contains(releaseKeyword, StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains(releaseKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    long? size = a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : null;
                    string? sha256 = null;
                    if (a.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String)
                    {
                        var rawDigest = dg.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(rawDigest))
                        {
                            if (rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                                rawDigest = rawDigest[7..].Trim();
                            if (rawDigest.Length == 64 && rawDigest.All(Uri.IsHexDigit))
                                sha256 = rawDigest.ToLowerInvariant();
                        }
                    }

                    variants.Add(new AppVariant
                    {
                        Arch = CatalogParser.DetermineArch(aName),
                        Url = aUrl,
                        FileName = aName,
                        SizeBytes = size,
                        PackageType = pkgType,
                        Sha256 = sha256
                    });
                }

                if (variants.Count == 0) continue;

                long? relId = rel.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number ? rid.GetInt64() : null;
                var versionStr = VersionService.ExtractVersion(tag);
                if (string.IsNullOrWhiteSpace(versionStr)) versionStr = VersionService.ExtractVersion(name);
                if (string.IsNullOrWhiteSpace(versionStr)) versionStr = tag;

                versions.Add(new VersionOption
                {
                    Stream = VersionService.DetectStream(variants[0].FileName, tag, isPre),
                    ReleaseId = relId,
                    Version = versionStr,
                    ReleaseDate = published,
                    ReleaseNotes = body,
                    Variants = variants
                });
            }
        }
        catch (JsonException)
        {
            // Ignore malformed release payload
        }

        return versions;
    }

    public static List<VersionOption> ParseGitLabReleases(string json, string? releaseKeyword = null)
    {
        var versions = new List<VersionOption>();
        if (string.IsNullOrWhiteSpace(json)) return versions;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return versions;

            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.ValueKind != JsonValueKind.Object) continue;
                var tag = rel.TryGetProperty("tag_name", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                var name = rel.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var body = rel.TryGetProperty("description", out var b) ? b.GetString() : null;
                DateTimeOffset? released = rel.TryGetProperty("released_at", out var ra) && ra.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(ra.GetString(), out var dt)
                    ? dt
                    : null;

                if (!rel.TryGetProperty("assets", out var assetsObj) ||
                    !assetsObj.TryGetProperty("links", out var linksEl) ||
                    linksEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var variants = new List<AppVariant>();
                foreach (var link in linksEl.EnumerateArray())
                {
                    if (link.ValueKind != JsonValueKind.Object) continue;
                    var aName = link.TryGetProperty("name", out var ln) ? ln.GetString() ?? string.Empty : string.Empty;
                    var aUrl = CatalogParser.SanitizeUrl(
                        (link.TryGetProperty("direct_asset_url", out var dau) ? dau.GetString() : null) ??
                        (link.TryGetProperty("url", out var lu) ? lu.GetString() : null));
                    if (aUrl == "#") continue;

                    var pkgType = CatalogParser.DeterminePackageType(aName);
                    if (pkgType == PackageType.Unknown) pkgType = CatalogParser.DeterminePackageType(aUrl);
                    if (pkgType == PackageType.Unknown) continue;

                    if (!string.IsNullOrWhiteSpace(releaseKeyword) &&
                        !aName.Contains(releaseKeyword, StringComparison.OrdinalIgnoreCase) &&
                        !tag.Contains(releaseKeyword, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    variants.Add(new AppVariant
                    {
                        Arch = CatalogParser.DetermineArch(aName),
                        Url = aUrl,
                        FileName = string.IsNullOrWhiteSpace(aName) ? Path.GetFileName(aUrl.Split('?')[0]) : aName,
                        PackageType = pkgType
                    });
                }

                if (variants.Count == 0) continue;

                var versionStr = VersionService.ExtractVersion(tag);
                if (string.IsNullOrWhiteSpace(versionStr)) versionStr = tag;

                versions.Add(new VersionOption
                {
                    Stream = VersionService.DetectStream(variants[0].FileName, tag, false),
                    Version = versionStr,
                    ReleaseDate = released,
                    ReleaseNotes = body,
                    Variants = variants
                });
            }
        }
        catch (JsonException)
        {
            // Ignore malformed release payload
        }

        return versions;
    }

    private void ApplyGitHubHeaders(HttpRequestMessage req)
    {
        req.Headers.UserAgent.ParseAdd("OrionStorePC/1.0");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var token = _credentials.GetGitHubToken();
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    private static string? ExtractRepoPath(string? explicitRepo, string? repoUrl, string host)
    {
        if (!string.IsNullOrWhiteSpace(explicitRepo)) return explicitRepo.Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(repoUrl)) return null;
        if (Uri.TryCreate(repoUrl.Trim(), UriKind.Absolute, out var uri) &&
            uri.Host.Contains(host, StringComparison.OrdinalIgnoreCase))
        {
            var path = uri.AbsolutePath.Trim('/');
            if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                path = path[..^4];
            return path;
        }
        return null;
    }
}

using Windows.Security.Credentials;

namespace OrionStore.Services;

public interface ICredentialService
{
    string? GetGitHubToken();
    void SaveGitHubToken(string token);
    void ClearGitHubToken();
    string? GetAdminToken();
    void SaveAdminToken(string token);
    void ClearAdminToken();
    string? GetVirusTotalApiKey();
    void SaveVirusTotalApiKey(string apiKey);
    void ClearVirusTotalApiKey();
    string? GetAiApiKey(Models.AiProvider provider) => null;
    void SaveAiApiKey(Models.AiProvider provider, string apiKey) { }
    void ClearAiApiKey(Models.AiProvider provider) { }
}

public sealed class CredentialService : ICredentialService
{
    private const string ResourceName = "OrionStore.GitHubToken";
    private const string UserName = "github-pat";
    private const string AdminResourceName = "OrionStore.AdminGitHubToken";
    private const string AdminUserName = "github-oauth";
    private const string VtResourceName = "OrionStore.VirusTotalKey";
    private const string VtUserName = "vt-apikey";

    public string? GetGitHubToken() => Retrieve(ResourceName, UserName);
    public void SaveGitHubToken(string token) => Save(ResourceName, UserName, token);
    public void ClearGitHubToken() => Clear(ResourceName);

    public string? GetAdminToken() => Retrieve(AdminResourceName, AdminUserName);
    public void SaveAdminToken(string token) => Save(AdminResourceName, AdminUserName, token);
    public void ClearAdminToken() => Clear(AdminResourceName);

    public string? GetVirusTotalApiKey() => Retrieve(VtResourceName, VtUserName);
    public void SaveVirusTotalApiKey(string apiKey) => Save(VtResourceName, VtUserName, apiKey);
    public void ClearVirusTotalApiKey() => Clear(VtResourceName);

    public string? GetAiApiKey(Models.AiProvider provider) => Retrieve($"OrionStore.AiKey.{provider}", "ai-apikey");
    public void SaveAiApiKey(Models.AiProvider provider, string apiKey) => Save($"OrionStore.AiKey.{provider}", "ai-apikey", apiKey);
    public void ClearAiApiKey(Models.AiProvider provider) => Clear($"OrionStore.AiKey.{provider}");

    private static string? Retrieve(string resource, string user)
    {
        try
        {
            var vault = new PasswordVault();
            var cred = vault.Retrieve(resource, user);
            cred.RetrievePassword();
            return string.IsNullOrWhiteSpace(cred.Password) ? null : cred.Password;
        }
        catch
        {
            return null;
        }
    }

    private static void Save(string resource, string user, string token)
    {
        Clear(resource);
        if (string.IsNullOrWhiteSpace(token)) return;
        var vault = new PasswordVault();
        vault.Add(new PasswordCredential(resource, user, token.Trim()));
    }

    private static void Clear(string resource)
    {
        try
        {
            var vault = new PasswordVault();
            var creds = vault.FindAllByResource(resource);
            foreach (var c in creds)
            {
                vault.Remove(c);
            }
        }
        catch
        {
            // Entry does not exist
        }
    }
}

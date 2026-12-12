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
}

public sealed class CredentialService : ICredentialService
{
    private const string ResourceName = "OrionStore.GitHubToken";
    private const string UserName = "github-pat";
    private const string AdminResourceName = "OrionStore.AdminGitHubToken";
    private const string AdminUserName = "github-oauth";

    public string? GetGitHubToken() => Retrieve(ResourceName, UserName);
    public void SaveGitHubToken(string token) => Save(ResourceName, UserName, token);
    public void ClearGitHubToken() => Clear(ResourceName);

    public string? GetAdminToken() => Retrieve(AdminResourceName, AdminUserName);
    public void SaveAdminToken(string token) => Save(AdminResourceName, AdminUserName, token);
    public void ClearAdminToken() => Clear(AdminResourceName);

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

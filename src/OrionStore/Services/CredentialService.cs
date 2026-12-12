using Windows.Security.Credentials;

namespace OrionStore.Services;

public interface ICredentialService
{
    string? GetGitHubToken();
    void SaveGitHubToken(string token);
    void ClearGitHubToken();
}

public sealed class CredentialService : ICredentialService
{
    private const string ResourceName = "OrionStore.GitHubToken";
    private const string UserName = "github-pat";

    public string? GetGitHubToken()
    {
        try
        {
            var vault = new PasswordVault();
            var cred = vault.Retrieve(ResourceName, UserName);
            cred.RetrievePassword();
            return string.IsNullOrWhiteSpace(cred.Password) ? null : cred.Password;
        }
        catch
        {
            return null;
        }
    }

    public void SaveGitHubToken(string token)
    {
        ClearGitHubToken();
        if (string.IsNullOrWhiteSpace(token)) return;
        var vault = new PasswordVault();
        vault.Add(new PasswordCredential(ResourceName, UserName, token.Trim()));
    }

    public void ClearGitHubToken()
    {
        try
        {
            var vault = new PasswordVault();
            var creds = vault.FindAllByResource(ResourceName);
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

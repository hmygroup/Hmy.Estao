using Hmy.Estao.Core.Configuration;
using Hmy.Estao.Core.Models;
using Hmy.Estao.Core.Providers;
using Hmy.Estao.Core.Security;

namespace Hmy.Estao.Desktop;

internal sealed class ProviderAuthenticationService(ICookieSecretStore cookies, IOAuthTokenStore oauth, UsageProviderFactory factory,
    string? claudeCredentialPath = null, string? antigravityCredentialPath = null)
{
    internal static string ClaudeCredentialPath => ClaudeCliCredentials.PathName;

    internal static void ValidateSource(string id, string source)
    {
        var supported = id switch
        {
            "codex" => source is "auto" or "cli" or "oauth",
            "claude" => source is "auto" or "oauth" or "web",
            "copilot" => source is "oauth" or "api",
            "opencode" => source == "web",
            "zai" => source == "api",
            "antigravity" => source is "auto" or "cli" or "oauth",
            _ => false
        };
        if (!supported) throw new ArgumentException("Choose a supported sign-in method for this provider.").WithUserMessage("signin.method_invalid");
    }

    public async Task<CodexAccountStatus> CheckAsync(ProviderConfig config, CancellationToken ct)
    {
        if (config.Id == "codex")
        {
            if (!config.CliAutoSignInDisabled)
            {
                try
                {
                    var cli = await CodexLoginService.ReadAccountAsync(CodexLoginService.ActiveProfile(config, factory.Create("codex").GetAccounts(config)), ct);
                    if (cli.SignedIn == true) return cli;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { }
            }
            return await oauth.ReadAsync("codex", ct) is not null ? new(true, "Signed in", new("connection.signed_in"))
                : new(false, "Not signed in", new("connection.signed_out"));
        }
        if (config.Id == "claude" && config.Source != "web" && await oauth.ReadAsync("claude", ct) is not null)
            return new(true, "Signed in", new("connection.signed_in"));
        if (config.Id == "antigravity" && config.Source != "cli" && await oauth.ReadAsync("antigravity", ct) is not null)
            return new(true, "Signed in", new("connection.signed_in"));
        if (!await HasCredentialsAsync(config, ct)) return new(false, "Not signed in", new("connection.signed_out"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var provider = factory.Create(config.Id);
            var accounts = provider.GetAccounts(config);
            var index = config.ActiveAccountIndex ?? config.TokenAccounts?.ActiveIndex ?? 0;
            var account = index >= 0 && index < accounts.Count ? accounts[index] : accounts.FirstOrDefault();
            var source = Enum.TryParse<ProviderSource>(config.Source, true, out var parsed) ? parsed : ProviderSource.Auto;
            var snapshot = await provider.FetchAsync(new FetchRequest(config, account, source, timeout.Token));
            return FromSnapshot(snapshot);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(null, "Could not check sign-in. Try again when the provider is available.", new("connection.unavailable")); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) { return FromSnapshot(UsageSnapshot.Failure(config.Id, config.Source ?? "auto", exception.Message, UserMessage.FromException(exception))); }
    }

    internal static CodexAccountStatus FromSnapshot(UsageSnapshot snapshot)
    {
        if (snapshot.Error is null) return new(true, "Signed in", new("connection.signed_in"));
        if (snapshot.ErrorMessage?.Code == "error.auth" ||
            snapshot.ErrorMessage is { Code: "error.http", Arguments.Length: > 1 } http && http.Arguments[1] is int statusCode && statusCode is 401 or 403)
            return new(false, "Not signed in", new("connection.signed_out"));
        return new(null, "Could not verify sign-in. Check the provider connection or credentials.", new("connection.verify"));
    }

    private async Task<bool> HasCredentialsAsync(ProviderConfig config, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(config.ApiKey) || !string.IsNullOrWhiteSpace(config.CookieHeader)
            || config.TokenAccounts?.Accounts.Any(a => !string.IsNullOrWhiteSpace(a.Token)) == true) return true;
        if (config.Id == "copilot") return await oauth.ReadAsync("copilot", ct) is not null;
        if (config.Id == "claude" && config.Source != "web" && await oauth.ReadAsync("claude", ct) is not null) return true;
        if (config.Id == "claude" && config.Source == "oauth") return false;
        if (config.Id is "claude" or "opencode" && !string.IsNullOrWhiteSpace(await cookies.ReadCookieHeaderAsync(config.Id, ct))) return true;
        if (config.Id == "claude" && config.Source == "web") return false;
        if (config.Id == "claude" && !config.CliAutoSignInDisabled)
            return await ClaudeCliCredentials.ReadAsync(ct, claudeCredentialPath,
                claudeCredentialPath is null ? null : () => true) is not null;
        if (config.Id == "antigravity")
        {
            if (await oauth.ReadAsync("antigravity", ct) is not null) return true;
            if (config.Source == "oauth" || config.CliAutoSignInDisabled) return false;
            if (config.Source == "cli") return true;
            return await AntigravityCliCredentials.ReadAsync(ct, antigravityCredentialPath,
                antigravityCredentialPath is null ? null : () => true) is not null;
        }
        return false;
    }

    internal static void ClearConfiguredCredentials(ProviderConfig provider)
    {
        var codexIndex = provider.ActiveAccountIndex ?? provider.TokenAccounts?.ActiveIndex ?? 0;
        provider.ApiKey = null;
        provider.CookieHeader = null;
        provider.TokenAccounts = null;
        provider.ActiveAccountIndex = provider.Id == "codex" ? codexIndex : null;
    }
}

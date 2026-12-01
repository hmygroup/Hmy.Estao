using Hmy.Estao.Core.Models;
using Hmy.Estao.Core.Security;

namespace Hmy.Estao.Desktop;

internal static class AntigravityOAuthLoginService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };

    internal static Uri AuthorizationUri(string redirect, string challenge, string state, string clientId)
        => new(AntigravityOAuthClient.AuthorizationEndpoint + "?" + string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = AntigravityOAuthClient.Scopes,
            ["access_type"] = "offline",
            ["prompt"] = "select_account consent",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state
        }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")));

    internal static async Task<OAuthToken> SignInAsync(Action<Uri> openBrowser, CancellationToken ct, HttpClient? client = null,
        AntigravityOAuthClient.ClientCredentials? credentials = null)
    {
        ct.ThrowIfCancellationRequested();
        var oauthClient = credentials ?? AntigravityOAuthClient.ResolveClient()
            ?? throw new InvalidOperationException(
                "Sign in to Antigravity CLI (agy) first, or configure ANTIGRAVITY_OAUTH_CLIENT_ID and ANTIGRAVITY_OAUTH_CLIENT_SECRET.")
                .WithUserMessage("signin.antigravity_oauth_unconfigured");

        using var listener = new ClaudeOAuthLoginService.CallbackListener(0, "/callback", "signin.antigravity_oauth_denied");
        var proof = ClaudeOAuthLoginService.CreateProof();
        openBrowser(AuthorizationUri(listener.RedirectUri, proof.Challenge, proof.State, oauthClient.ClientId));
        var code = await listener.WaitForCodeAsync(proof.State, ct).ConfigureAwait(false);
        return await AntigravityOAuthClient.ExchangeAsync(client ?? Client, code, proof.Verifier, listener.RedirectUri, oauthClient, ct)
            .ConfigureAwait(false);
    }
}

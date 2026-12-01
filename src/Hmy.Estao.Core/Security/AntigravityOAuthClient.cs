using System.Net.Http.Headers;
using System.Text.Json;
using Hmy.Estao.Core.Models;

namespace Hmy.Estao.Core.Security;

public static class AntigravityOAuthClient
{
    public const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    public const string UserInfoEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";
    public const string Scopes = "https://www.googleapis.com/auth/cloud-platform https://www.googleapis.com/auth/userinfo.email";

    public sealed record ClientCredentials(string ClientId, string? ClientSecret = null);

    public static ClientCredentials? ResolveClient(Func<string, string?>? getEnvironment = null)
    {
        var read = getEnvironment ?? Environment.GetEnvironmentVariable;
        var clientId = read("ANTIGRAVITY_OAUTH_CLIENT_ID")?.Trim();
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var clientSecret = read("ANTIGRAVITY_OAUTH_CLIENT_SECRET")?.Trim();
        return new ClientCredentials(clientId, string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret);
    }

    public static async Task<OAuthToken> ExchangeAsync(HttpClient client, string code, string verifier, string redirectUri,
        ClientCredentials credentials, CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["client_id"] = credentials.ClientId
        };
        if (!string.IsNullOrWhiteSpace(credentials.ClientSecret)) fields["client_secret"] = credentials.ClientSecret;
        var token = await RequestAsync(client, fields, null, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(token.AccountLabel))
        {
            var email = await TryFetchUserEmailAsync(client, token.AccessToken, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(email)) token = token with { AccountLabel = email };
        }
        return token;
    }

    public static Task<OAuthToken> RefreshAsync(HttpClient client, OAuthToken previous, ClientCredentials credentials, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(previous.RefreshToken))
            throw new InvalidOperationException("Antigravity needs sign-in again.").WithUserMessage("signin.antigravity_oauth_expired");
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = previous.RefreshToken,
            ["client_id"] = credentials.ClientId
        };
        if (!string.IsNullOrWhiteSpace(credentials.ClientSecret)) fields["client_secret"] = credentials.ClientSecret;
        return RequestAsync(client, fields, previous, ct);
    }

    public static string? ExtractEmailFromJwt(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight((payload.Length + 3) / 4 * 4, '=');
            using var claims = JsonDocument.Parse(Convert.FromBase64String(payload));
            return claims.RootElement.ValueKind == JsonValueKind.Object
                && claims.RootElement.TryGetProperty("email", out var email)
                && email.ValueKind == JsonValueKind.String
                ? email.GetString()?.Trim()
                : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or IndexOutOfRangeException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<OAuthToken> RequestAsync(HttpClient client, Dictionary<string, string> fields, OAuthToken? previous, CancellationToken ct)
    {
        using var response = await client.PostAsync(TokenEndpoint, new FormUrlEncodedContent(fields), ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Antigravity OAuth failed (HTTP {(int)response.StatusCode}).")
                .WithUserMessage("signin.antigravity_oauth_failed", (int)response.StatusCode);

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("access_token", out var accessValue)
            || accessValue.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid Antigravity OAuth response.");

        var access = accessValue.GetString();
        if (string.IsNullOrWhiteSpace(access) || !root.TryGetProperty("expires_in", out var expiry)
            || expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt32(out var seconds)
            || seconds <= 0 || seconds > 365 * 24 * 60 * 60
            || root.TryGetProperty("token_type", out var type) && !string.Equals(type.GetString(), "Bearer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid Antigravity OAuth response.");

        var refresh = root.TryGetProperty("refresh_token", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString() ?? previous?.RefreshToken : previous?.RefreshToken;
        var idToken = root.TryGetProperty("id_token", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        var email = ExtractEmailFromJwt(idToken) ?? previous?.AccountLabel;
        var scope = root.TryGetProperty("scope", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : previous?.Scope ?? Scopes;

        return new OAuthToken(access, email, refresh, DateTimeOffset.UtcNow.AddSeconds(seconds), scope, previous?.AccountId);
    }

    private static async Task<string?> TryFetchUserEmailAsync(HttpClient client, string accessToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UserInfoEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("email", out var email)
                && email.ValueKind == JsonValueKind.String
                ? email.GetString()?.Trim()
                : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }
}

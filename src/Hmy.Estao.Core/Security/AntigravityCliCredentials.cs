using System.Text.Json;
using Hmy.Estao.Core.Platform;

namespace Hmy.Estao.Core.Security;

public static class AntigravityCliCredentials
{
    public static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini", "antigravity-cli", "antigravity-oauth-token");

    public static async Task<OAuthToken?> ReadAsync(CancellationToken ct, string? path = null, Func<bool>? installed = null)
    {
        if (!(installed?.Invoke() ?? CliExecutable.Find("agy") is not null)) return null;
        try
        {
            var file = path ?? PathName;
            if (!File.Exists(file)) return null;
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(file, ct).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var tokenElement = root.TryGetProperty("token", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested : root;
            var access = String(tokenElement, "access_token") ?? String(tokenElement, "accessToken");
            if (string.IsNullOrWhiteSpace(access)) return null;

            var expiryText = String(tokenElement, "expiry") ?? String(tokenElement, "expires_at") ?? String(tokenElement, "expiresAt");
            DateTimeOffset? expires = null;
            if (DateTimeOffset.TryParse(expiryText, out var parsedExpiry))
            {
                expires = parsedExpiry;
                if (expires <= DateTimeOffset.UtcNow) return null;
            }
            else if (tokenElement.TryGetProperty("expiry_date", out var expiryNum) && expiryNum.TryGetDouble(out var ms))
            {
                expires = DateTimeOffset.FromUnixTimeMilliseconds((long)ms);
                if (expires <= DateTimeOffset.UtcNow) return null;
            }

            var idToken = String(root, "id_token") ?? String(root, "idToken")
                ?? String(tokenElement, "id_token") ?? String(tokenElement, "idToken");
            var email = AntigravityOAuthClient.ExtractEmailFromJwt(idToken) ?? String(root, "email");

            // Read the CLI's current access token every time. Never copy or rotate
            // its refresh token, and never modify its credentials file.
            return new OAuthToken(access, email, ExpiresAt: expires);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? String(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}

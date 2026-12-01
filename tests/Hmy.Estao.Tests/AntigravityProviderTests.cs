using System.Net;
using System.Text;
using Hmy.Estao.Core.Configuration;
using Hmy.Estao.Core.Models;
using Hmy.Estao.Core.Providers;
using Hmy.Estao.Core.Security;

namespace Hmy.Estao.Tests;

public sealed class AntigravityProviderTests
{
    [Theory]
    [InlineData("antigravity", "antigravity")]
    [InlineData("AGY", "antigravity")]
    [InlineData("google-antigravity", "antigravity")]
    public void ProviderCatalogNormalizesAndNamesAntigravity(string input, string expected)
    {
        Assert.Equal(expected, ProviderCatalog.NormalizeId(input));
        Assert.True(ProviderCatalog.IsSupported(input));
        Assert.Equal("Antigravity", ProviderCatalog.DisplayName(input));
    }

    [Fact]
    public void ParseCliUsageReportMapsGroupsCadencesAndHorizons()
    {
        var reset5h = DateTimeOffset.UtcNow.AddHours(3).ToString("O");
        var resetWeekly = DateTimeOffset.UtcNow.AddDays(4).ToString("O");
        var json = $$"""
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "display_name": "Claude and GPT",
                  "buckets": [
                    { "bucket_id": "3p-weekly", "display_name": "Weekly", "remaining_fraction": 0.4, "reset_time": "{{resetWeekly}}", "window": "weekly" },
                    { "bucket_id": "3p-5h", "display_name": "5-hour", "remaining": { "remaining_fraction": 0.75 }, "reset_time": "{{reset5h}}", "window": "5h" }
                  ]
                },
                {
                  "display_name": "Gemini Models",
                  "buckets": [
                    { "bucket_id": "gemini-disabled", "display_name": "Disabled", "remaining_fraction": 0.1, "disabled": true },
                    { "bucket_id": "gemini-weekly", "display_name": "Weekly", "remaining_fraction": 0.8, "reset_time": "{{resetWeekly}}" },
                    { "bucket_id": "gemini-5h", "display_name": "5-hour", "remaining_fraction": 0.65, "reset_time": "{{reset5h}}" }
                  ]
                }
              ]
            }
          }
        }
        """;

        var snapshot = AntigravityProvider.ParseCliUsageReport(json, "user@example.com");

        Assert.Null(snapshot.Error);
        Assert.Equal("antigravity", snapshot.Provider);
        Assert.Equal("Antigravity", snapshot.DisplayName);
        Assert.Equal("cli", snapshot.Source);
        Assert.Equal("user@example.com", snapshot.Account);
        Assert.Equal(4, snapshot.Windows.Count);

        Assert.Equal("gemini-5h", snapshot.Windows[0].Id);
        Assert.Equal(0.35, snapshot.Windows[0].PercentUsed!.Value, 4);
        Assert.Equal(UsageWindowCatalog.FiveHours, UsageWindowCatalog.DisplayRange("antigravity", snapshot.Windows[0].Id, snapshot.Windows[0].Title));

        Assert.Equal("gemini-weekly", snapshot.Windows[1].Id);
        Assert.Equal(0.20, snapshot.Windows[1].PercentUsed!.Value, 4);
        Assert.Equal(UsageWindowCatalog.Weekly, UsageWindowCatalog.DisplayRange("antigravity", snapshot.Windows[1].Id, snapshot.Windows[1].Title));

        Assert.Equal("claude-gpt-5h", snapshot.Windows[2].Id);
        Assert.Equal(0.25, snapshot.Windows[2].PercentUsed!.Value, 4);

        Assert.Equal("claude-gpt-weekly", snapshot.Windows[3].Id);
        Assert.Equal(0.60, snapshot.Windows[3].PercentUsed!.Value, 4);
    }

    [Fact]
    public async Task OAuthFetchReadsLoadCodeAssistAndQuotaSummary()
    {
        var requests = new List<string>();
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("Bearer agy-access", request.Headers.Authorization?.ToString());
            requests.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.AbsoluteUri.Contains("loadCodeAssist", StringComparison.Ordinal))
            {
                return JsonResponse("""{"paidTier":{"id":"ultra","name":"Google AI Ultra"},"cloudaicompanionProject":"proj-123"}""");
            }
            if (request.RequestUri.AbsoluteUri.Contains("retrieveUserQuotaSummary", StringComparison.Ordinal))
            {
                return JsonResponse("""{"response":{"groups":[{"displayName":"Gemini","buckets":[{"bucketId":"gemini-5h","displayName":"5-hour","remainingFraction":0.7,"resetTime":"2026-12-01T20:00:00Z"}]}]}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var oauth = new MemoryOAuthStore { Token = new("agy-access", "dev@example.com") };
        var provider = new AntigravityProvider(client, oauth);
        var snapshot = await provider.FetchAsync(new(new ProviderConfig { Id = "antigravity", Source = "oauth" }, null, ProviderSource.OAuth, CancellationToken.None));

        Assert.Null(snapshot.Error);
        Assert.Equal("oauth", snapshot.Source);
        Assert.Equal("dev@example.com", snapshot.Account);
        Assert.Equal("Google AI Ultra", snapshot.Plan);
        var window = Assert.Single(snapshot.Windows);
        Assert.Equal("gemini-5h", window.Id);
        Assert.Equal(0.3, window.PercentUsed!.Value, 4);
        Assert.Equal(2, requests.Count);
    }

    [Fact]
    public async Task RemoteFetchFallsBackFromQuotaSummaryToAvailableModelsAndVerifiedBuckets()
    {
        using var client = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri.Contains("loadCodeAssist", StringComparison.Ordinal))
                return JsonResponse("""{"currentTier":{"id":"free-tier"},"cloudaicompanionProject":{"id":"proj-free"}}""");
            if (uri.Contains("retrieveUserQuotaSummary", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (uri.Contains("fetchAvailableModels", StringComparison.Ordinal))
                return JsonResponse("""{"models":{"gemini-2.5-pro":{"displayName":"Gemini 2.5 Pro","quotaInfo":{"remainingFraction":1.0}},"claude-sonnet":{"displayName":"Claude Sonnet","quotaInfo":{"remainingFraction":1.0}}}}""");
            if (uri.Contains("retrieveUserQuota", StringComparison.Ordinal))
                return JsonResponse("""{"buckets":[{"modelId":"gemini-2.5-pro","remainingFraction":0.55,"resetTime":"2026-12-01T20:00:00Z"},{"modelId":"claude-sonnet","remainingFraction":0.8,"resetTime":"2026-12-01T21:00:00Z"}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var oauth = new MemoryOAuthStore { Token = new("agy-access", "free@example.com") };
        var provider = new AntigravityProvider(client, oauth);
        var snapshot = await provider.FetchAsync(new(new ProviderConfig { Id = "antigravity", Source = "oauth" }, null, ProviderSource.OAuth, CancellationToken.None));

        Assert.Null(snapshot.Error);
        Assert.Equal("Free", snapshot.Plan);
        Assert.Equal(2, snapshot.Windows.Count);
        Assert.Equal("gemini-5h", snapshot.Windows[0].Id);
        Assert.Equal(0.45, snapshot.Windows[0].PercentUsed!.Value, 4);
        Assert.Equal("claude-gpt-5h", snapshot.Windows[1].Id);
        Assert.Equal(0.20, snapshot.Windows[1].PercentUsed!.Value, 4);
    }

    [Fact]
    public async Task ExpiredOAuthTokenRefreshesAutomaticallyBeforeFetching()
    {
        var refreshedCalled = false;
        using var client = new HttpClient(new StubHandler(request =>
        {
            var uri = request.RequestUri!.AbsoluteUri;
            if (uri == AntigravityOAuthClient.TokenEndpoint)
            {
                refreshedCalled = true;
                return JsonResponse("""{"access_token":"fresh-access","expires_in":3600,"token_type":"Bearer"}""");
            }
            Assert.Equal("Bearer fresh-access", request.Headers.Authorization?.ToString());
            if (uri.Contains("loadCodeAssist", StringComparison.Ordinal))
                return JsonResponse("""{"currentTier":{"id":"standard-tier"},"cloudaicompanionProject":"proj-1"}""");
            if (uri.Contains("retrieveUserQuotaSummary", StringComparison.Ordinal))
                return JsonResponse("""{"groups":[{"displayName":"Gemini","buckets":[{"bucketId":"gemini-5h","displayName":"5-hour","remainingFraction":0.9}]}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var oauth = new MemoryOAuthStore
        {
            Token = new("stale-access", "dev@example.com", "refresh-tok", DateTimeOffset.UtcNow.AddMinutes(-5))
        };
        var provider = new AntigravityProvider(client, oauth,
            resolveOAuthClient: () => new("client-id", "client-secret"));

        var snapshot = await provider.FetchAsync(new(new ProviderConfig { Id = "antigravity", Source = "oauth" }, null, ProviderSource.OAuth, CancellationToken.None));

        Assert.True(refreshedCalled);
        Assert.Null(snapshot.Error);
        Assert.Equal("fresh-access", oauth.Token?.AccessToken);
        Assert.Equal("Paid", snapshot.Plan);
    }

    [Fact]
    public async Task CliAuthenticationPromptAndVersionChecksReturnStructuredErrors()
    {
        Assert.True(AntigravityProvider.ContainsAuthPrompt("Authentication required. Please visit the URL to log in:"));
        Assert.True(AntigravityProvider.ContainsAuthPrompt("Select login method:"));
        Assert.True(AntigravityProvider.IsVersionAtLeast(AntigravityProvider.ParseVersion("1.5.21")!.Value, (1, 1, 11)));
        Assert.False(AntigravityProvider.IsVersionAtLeast(AntigravityProvider.ParseVersion("1.1.10")!.Value, (1, 1, 11)));

        using var client = new HttpClient(new StubHandler(_ => throw new Exception("No HTTP expected")));
        var provider = new AntigravityProvider(client, new MemoryOAuthStore(),
            readCliCredentials: _ => Task.FromResult<OAuthToken?>(null),
            runCliUsage: _ => Task.FromResult(new AntigravityCliUsageResult(AntigravityCliUsageKind.AuthenticationRequired)));

        var snapshot = await provider.FetchAsync(new(new ProviderConfig { Id = "antigravity", Source = "cli" }, null, ProviderSource.Cli, CancellationToken.None));
        Assert.NotNull(snapshot.Error);
        Assert.Equal("error.auth", snapshot.ErrorMessage?.Code);
    }

    [Fact]
    public async Task CliCredentialsReaderExtractsJwtEmailAndRejectsExpiredTokens()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), "estao-agy-cred-" + Guid.NewGuid().ToString("N") + ".json");
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"email":"cli@example.com"}"""))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var jwt = $"eyJhbGciOiJub25lIn0.{payload}.sig";
        try
        {
            await File.WriteAllTextAsync(tempFile, $$"""
            {
              "token": {
                "access_token": "cli-access-123",
                "token_type": "Bearer",
                "expiry": "{{DateTimeOffset.UtcNow.AddHours(1):O}}"
              },
              "id_token": "{{jwt}}"
            }
            """);
            var valid = await AntigravityCliCredentials.ReadAsync(CancellationToken.None, tempFile, () => true);
            Assert.NotNull(valid);
            Assert.Equal("cli-access-123", valid!.AccessToken);
            Assert.Equal("cli@example.com", valid.AccountLabel);

            await File.WriteAllTextAsync(tempFile, $$"""
            {
              "token": {
                "access_token": "expired-token",
                "expiry": "{{DateTimeOffset.UtcNow.AddMinutes(-5):O}}"
              }
            }
            """);
            Assert.Null(await AntigravityCliCredentials.ReadAsync(CancellationToken.None, tempFile, () => true));
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class MemoryOAuthStore : IOAuthTokenStore
    {
        public OAuthToken? Token { get; set; }
        public Task<OAuthToken?> ReadAsync(string providerId, CancellationToken cancellationToken = default) => Task.FromResult(Token);
        public Task SaveAsync(string providerId, OAuthToken token, CancellationToken cancellationToken = default) { Token = token; return Task.CompletedTask; }
    }
}

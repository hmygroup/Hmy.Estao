using System.Net;
using System.Text;
using Hmy.Estao.Core.Models;
using Hmy.Estao.Core.Security;

namespace Hmy.Estao.Desktop.Tests;

public sealed class AntigravityOAuthLoginTests
{
    [Fact]
    public async Task BrowserOAuthFlowExchangesCodeAndResolvesUserEmail()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var browser = new HttpClient();
        using var client = new HttpClient(new Handler(async request =>
        {
            if (request.RequestUri!.AbsoluteUri == AntigravityOAuthClient.TokenEndpoint)
            {
                var fields = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync());
                Assert.Equal("fixture-client-id", fields["client_id"]);
                Assert.Equal("fixture-client-secret", fields["client_secret"]);
                Assert.Equal("fixture-code", fields["code"]);
                Assert.False(string.IsNullOrWhiteSpace(fields["code_verifier"]));
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"agy-access","refresh_token":"agy-refresh","expires_in":3600,"token_type":"Bearer"}""", Encoding.UTF8, "application/json")
                };
            }

            Assert.Equal(AntigravityOAuthClient.UserInfoEndpoint, request.RequestUri.AbsoluteUri);
            Assert.Equal("Bearer agy-access", request.Headers.Authorization?.ToString());
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"email":"agy@example.com"}""", Encoding.UTF8, "application/json")
            };
        }));

        Task<HttpResponseMessage>? callback = null;
        var token = await AntigravityOAuthLoginService.SignInAsync(uri =>
        {
            var values = System.Web.HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("accounts.google.com", uri.Host);
            Assert.Equal("fixture-client-id", values["client_id"]);
            Assert.Equal("S256", values["code_challenge_method"]);
            callback = browser.GetAsync(values["redirect_uri"] + "?code=fixture-code&state=" + Uri.EscapeDataString(values["state"]!), cancellation.Token);
        }, cancellation.Token, client, new AntigravityOAuthClient.ClientCredentials("fixture-client-id", "fixture-client-secret"));

        using var response = await callback!;
        Assert.Equal("agy-access", token.AccessToken);
        Assert.Equal("agy-refresh", token.RefreshToken);
        Assert.Equal("agy@example.com", token.AccountLabel);
    }

    [Fact]
    public async Task MissingOAuthClientThrowsStructuredUnconfiguredError()
    {
        var previous = Environment.GetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_ID");
        Environment.SetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_ID", null);
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AntigravityOAuthLoginService.SignInAsync(_ => throw new Exception("Browser must not open"), CancellationToken.None));
            Assert.Equal("signin.antigravity_oauth_unconfigured", UserMessage.FromException(error).Code);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTIGRAVITY_OAUTH_CLIENT_ID", previous);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }
}

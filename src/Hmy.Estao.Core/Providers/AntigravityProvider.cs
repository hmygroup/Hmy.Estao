using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Hmy.Estao.Core.Configuration;
using Hmy.Estao.Core.Models;
using Hmy.Estao.Core.Platform;
using Hmy.Estao.Core.Security;

namespace Hmy.Estao.Core.Providers;

internal sealed class AntigravityProvider(
    HttpClient httpClient,
    IOAuthTokenStore? oauthStore = null,
    Func<CancellationToken, Task<OAuthToken?>>? readCliCredentials = null,
    Func<CancellationToken, Task<AntigravityCliUsageResult>>? runCliUsage = null,
    Func<AntigravityOAuthClient.ClientCredentials?>? resolveOAuthClient = null) : IUsageProvider
{
    private const string BaseUrl = "https://cloudcode-pa.googleapis.com";
    private const string DailyBaseUrl = "https://daily-cloudcode-pa.googleapis.com";
    private const string LoadCodeAssistEndpoint = $"{BaseUrl}/v1internal:loadCodeAssist";
    private const string QuotaSummaryEndpoint = $"{DailyBaseUrl}/v1internal:retrieveUserQuotaSummary";
    private const string FetchAvailableModelsEndpoint = $"{BaseUrl}/v1internal:fetchAvailableModels";
    private const string RetrieveUserQuotaEndpoint = $"{BaseUrl}/v1internal:retrieveUserQuota";
    private const string CloudCodeUserAgent = "antigravity/hub/2.9.1 windows/amd64";

    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly HashSet<string> SessionCadenceAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "session", "5h", "5-hour", "five hour", "five-hour"
    };

    private static readonly object VersionCacheLock = new();
    private static (string Path, DateTime LastWriteUtc, long Length, (int Major, int Minor, int Patch) Version)? _cachedAgyVersion;

    private readonly IOAuthTokenStore _oauth = oauthStore ?? new SecureOAuthTokenStore();

    public string Id => "antigravity";

    public IReadOnlyList<ProviderAccount> GetAccounts(ProviderConfig config)
    {
        var accounts = ProviderHelpers.TokenAccounts(config).ToList();
        if (!string.IsNullOrWhiteSpace(config.ApiKey))
        {
            accounts.Insert(0, new ProviderAccount("api-key", "Configured token", config.ApiKey));
        }

        return accounts;
    }

    public async Task<UsageSnapshot> FetchAsync(FetchRequest request)
    {
        var account = request.Account ?? GetAccounts(request.Config).FirstOrDefault();
        var source = request.Source;

        if (source == ProviderSource.Cli)
        {
            if (request.Config.CliAutoSignInDisabled)
            {
                if (await TryFetchOwnedOAuthAsync(request.CancellationToken).ConfigureAwait(false) is { } ownedFallback)
                    return ownedFallback;
                return SignedOut("cli");
            }

            var cliSnapshot = await FetchCliAsync(request.CancellationToken).ConfigureAwait(false);
            if (cliSnapshot.Error is null) return cliSnapshot;
            if (await TryFetchOwnedOAuthAsync(request.CancellationToken).ConfigureAwait(false) is { } saved)
                return saved;
            return cliSnapshot;
        }

        if (source is ProviderSource.Auto or ProviderSource.OAuth)
        {
            if (await TryFetchOwnedOAuthAsync(request.CancellationToken).ConfigureAwait(false) is { } owned)
                return owned;

            var directToken = account?.Secret ?? request.Config.ApiKey;
            if (!string.IsNullOrWhiteSpace(directToken))
            {
                return await FetchRemoteAsync(directToken.Trim(), account?.Label, null, "oauth", request.CancellationToken).ConfigureAwait(false);
            }

            if (source == ProviderSource.OAuth)
                return SignedOut("oauth");
        }

        if (source == ProviderSource.Auto)
        {
            if (request.Config.CliAutoSignInDisabled) return SignedOut("auto");

            if (await (readCliCredentials ?? (ct => AntigravityCliCredentials.ReadAsync(ct)))(request.CancellationToken).ConfigureAwait(false) is { } cliToken)
            {
                var remote = await FetchRemoteAsync(cliToken.AccessToken, cliToken.AccountLabel, cliToken.AccountId, "cli", request.CancellationToken).ConfigureAwait(false);
                if (remote.Error is null) return remote;
            }

            return await FetchCliAsync(request.CancellationToken).ConfigureAwait(false);
        }

        return UsageSnapshot.Failure(Id, source.ToString().ToLowerInvariant(),
            "Antigravity supports CLI and Google OAuth sources only.", new("error.unsupported_source", "Antigravity"));
    }

    private async Task<UsageSnapshot?> TryFetchOwnedOAuthAsync(CancellationToken ct)
    {
        var token = await _oauth.ReadAsync(Id, ct).ConfigureAwait(false);
        if (token is null) return null;

        try
        {
            token = await EnsureFreshTokenAsync(token, false, ct).ConfigureAwait(false);
            var snapshot = await FetchRemoteAsync(token.AccessToken, token.AccountLabel, token.AccountId, "oauth", ct).ConfigureAwait(false);
            if (snapshot.ErrorMessage is { Code: "error.http", Arguments.Length: > 1 } failure
                && failure.Arguments[1] is 401
                && !string.IsNullOrWhiteSpace(token.RefreshToken)
                && ResolveClient() is not null)
            {
                token = await EnsureFreshTokenAsync(token, true, ct).ConfigureAwait(false);
                snapshot = await FetchRemoteAsync(token.AccessToken, token.AccountLabel, token.AccountId, "oauth", ct).ConfigureAwait(false);
            }

            return snapshot;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) { return UsageSnapshot.Failure(Id, "oauth", exception.Message, UserMessage.FromException(exception)); }
    }

    private async Task<OAuthToken> EnsureFreshTokenAsync(OAuthToken observed, bool force, CancellationToken ct)
    {
        await RefreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var current = await _oauth.ReadAsync(Id, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Antigravity was signed out.").WithUserMessage("signin.antigravity_oauth_expired");
            if (current.AccessToken != observed.AccessToken) return current;
            if (!force && (current.ExpiresAt is null || current.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))) return current;
            if (string.IsNullOrWhiteSpace(current.RefreshToken)) return current;
            var client = ResolveClient();
            if (client is null) return current;
            var refreshed = await AntigravityOAuthClient.RefreshAsync(httpClient, current, client, ct).ConfigureAwait(false);
            if (!await _oauth.TryReplaceAsync(Id, current, refreshed, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Antigravity authorization changed during refresh.").WithUserMessage("signin.antigravity_oauth_expired");
            return refreshed;
        }
        finally { RefreshGate.Release(); }
    }

    private AntigravityOAuthClient.ClientCredentials? ResolveClient()
        => (resolveOAuthClient ?? (() => AntigravityOAuthClient.ResolveClient()))();

    private async Task<UsageSnapshot> FetchRemoteAsync(string accessToken, string? accountLabel, string? storedProjectId, string source, CancellationToken ct)
    {
        var codeAssistBody = "{\"metadata\":{\"ideType\":\"ANTIGRAVITY\",\"platform\":\"PLATFORM_UNSPECIFIED\",\"pluginType\":\"GEMINI\"}}";
        var (codeAssistStatus, codeAssistJson) = await SendCloudCodePostAsync(LoadCodeAssistEndpoint, accessToken, codeAssistBody, ct).ConfigureAwait(false);
        if (codeAssistStatus == HttpStatusCode.Unauthorized)
            return UsageSnapshot.Failure(Id, source, "Antigravity OAuth token was rejected (HTTP 401).", new("error.http", "Antigravity", 401));
        if (codeAssistStatus == HttpStatusCode.Forbidden)
            return UsageSnapshot.Failure(Id, source, "Antigravity API permission denied (HTTP 403).", new("error.http", "Antigravity", 403));
        if ((int)codeAssistStatus < 200 || (int)codeAssistStatus >= 300)
            return UsageSnapshot.Failure(Id, source, $"Antigravity API returned HTTP {(int)codeAssistStatus}.", new("error.http", "Antigravity", (int)codeAssistStatus));

        string? projectId = storedProjectId;
        string? plan = null;
        if (!string.IsNullOrWhiteSpace(codeAssistJson))
        {
            using var doc = JsonDocument.Parse(codeAssistJson);
            var root = doc.RootElement;
            projectId ??= ExtractProjectId(root);
            if (string.IsNullOrWhiteSpace(projectId) && RejectsClientForConsumerTier(root))
                return UsageSnapshot.Failure(Id, source, "This Antigravity account must sign in again to read quota.", new("error.auth", "Antigravity"));
            plan = ResolvePlan(root);
        }

        var quotaBody = string.IsNullOrWhiteSpace(projectId)
            ? "{}"
            : JsonSerializer.Serialize(new { project = projectId });

        // Prefer the structured quota summary endpoint (returns 5-hour + weekly buckets per model group).
        try
        {
            using var summaryTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            summaryTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            var (summaryStatus, summaryJson) = await SendCloudCodePostAsync(QuotaSummaryEndpoint, accessToken, quotaBody, summaryTimeout.Token).ConfigureAwait(false);
            if (summaryStatus == HttpStatusCode.Unauthorized)
                return UsageSnapshot.Failure(Id, source, "Antigravity OAuth token was rejected (HTTP 401).", new("error.http", "Antigravity", 401));
            if (summaryStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(summaryJson))
            {
                var summarySnapshot = TryParseQuotaSummaryResponse(summaryJson, source, accountLabel, plan);
                if (summarySnapshot is not null && summarySnapshot.Windows.Count > 0)
                    return summarySnapshot;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { /* Fall through to fetchAvailableModels / retrieveUserQuota. */ }

        var (modelsStatus, modelsJson) = await SendCloudCodePostAsync(FetchAvailableModelsEndpoint, accessToken, quotaBody, ct).ConfigureAwait(false);
        if (modelsStatus == HttpStatusCode.Unauthorized)
            return UsageSnapshot.Failure(Id, source, "Antigravity OAuth token was rejected (HTTP 401).", new("error.http", "Antigravity", 401));

        List<ModelQuota>? models = null;
        if (modelsStatus == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(modelsJson))
        {
            models = ParseAvailableModels(modelsJson);
            if (models.Count > 0 && models.All(m => (m.RemainingFraction ?? 0) >= 0.999))
            {
                var verified = await TryFetchQuotaBucketsAsync(accessToken, quotaBody, ct).ConfigureAwait(false);
                if (verified is { Count: > 0 })
                    models = MergeVerifiedQuotas(models, verified);
            }
        }
        else if (modelsStatus == HttpStatusCode.Forbidden)
        {
            models = await TryFetchQuotaBucketsAsync(accessToken, quotaBody, ct).ConfigureAwait(false);
        }
        else if ((int)modelsStatus < 200 || (int)modelsStatus >= 300)
        {
            return UsageSnapshot.Failure(Id, source, $"Antigravity API returned HTTP {(int)modelsStatus}.", new("error.http", "Antigravity", (int)modelsStatus));
        }

        if (models is null || models.Count == 0)
            return UsageSnapshot.Failure(Id, source, "Antigravity quota information was not found.", new("error.usage_missing", "Antigravity"));

        var windows = BuildModelPoolWindows(models);
        if (windows.Count == 0)
            return UsageSnapshot.Failure(Id, source, "Antigravity quota information was not found.", new("error.usage_missing", "Antigravity"));

        return new UsageSnapshot(Id, ProviderCatalog.DisplayName(Id), source, DateTimeOffset.UtcNow, windows, accountLabel, plan);
    }

    private async Task<List<ModelQuota>?> TryFetchQuotaBucketsAsync(string accessToken, string quotaBody, CancellationToken ct)
    {
        var (status, json) = await SendCloudCodePostAsync(RetrieveUserQuotaEndpoint, accessToken, quotaBody, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK || string.IsNullOrWhiteSpace(json)) return null;
        return ParseUserQuotaBuckets(json);
    }

    private async Task<(HttpStatusCode StatusCode, string Body)> SendCloudCodePostAsync(string endpoint, string accessToken, string jsonBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.TryAddWithoutValidation("User-Agent", CloudCodeUserAgent);

        using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return (response.StatusCode, body);
    }

    private async Task<UsageSnapshot> FetchCliAsync(CancellationToken ct)
    {
        var runner = runCliUsage ?? (token => RunCliUsageAsync(token));
        var result = await runner(ct).ConfigureAwait(false);
        return result.Kind switch
        {
            AntigravityCliUsageKind.Success => ParseCliUsageReport(result.Output ?? string.Empty),
            AntigravityCliUsageKind.NotInstalled => UsageSnapshot.Failure(Id, "cli",
                "Antigravity CLI (agy) was not found.", new("error.antigravity_missing")),
            AntigravityCliUsageKind.UnsupportedVersion => UsageSnapshot.Failure(Id, "cli",
                "Antigravity CLI usage reports require agy 1.1.11 or later.", new("error.antigravity_cli_version")),
            AntigravityCliUsageKind.AuthenticationRequired => SignedOut("cli"),
            AntigravityCliUsageKind.TimedOut => UsageSnapshot.Failure(Id, "cli",
                "Antigravity usage check timed out.", new("error.antigravity_timeout")),
            _ => UsageSnapshot.Failure(Id, "cli",
                result.Error ?? "Could not read Antigravity usage from agy CLI.", new("error.antigravity_usage"))
        };
    }

    internal static async Task<AntigravityCliUsageResult> RunCliUsageAsync(CancellationToken ct, string? executable = null)
    {
        var binary = executable ?? CliExecutable.Find("agy");
        if (string.IsNullOrWhiteSpace(binary)) return new(AntigravityCliUsageKind.NotInstalled);

        var version = await ResolveAgyVersionAsync(binary, ct).ConfigureAwait(false);
        if (version is null || !IsVersionAtLeast(version.Value, (1, 1, 11)))
            return new(AntigravityCliUsageKind.UnsupportedVersion);

        var tempDirectory = Path.Combine(Path.GetTempPath(), "estao-agy-usage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var info = CodexProcess.CreateStartInfo(binary, tempDirectory,
                ["-p", "/usage", "--output-format", "json", "--print-timeout", "30s"], setCodexHome: false);
            info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            info.RedirectStandardInput = true;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;

            using var process = Process.Start(info);
            if (process is null) return new(AntigravityCliUsageKind.Failed, Error: "Could not start agy.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(35));

            try
            {
                // Close stdin immediately so signed-out `agy` never hangs waiting for a pasted OAuth code.
                process.StandardInput.Close();

                var authDetected = false;
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                async Task ReadStreamAsync(StreamReader reader, StringBuilder target)
                {
                    while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
                    {
                        if (ContainsAuthPrompt(line))
                        {
                            authDetected = true;
                            TryKillTree(process);
                            return;
                        }

                        if (target.Length + line.Length <= 1024 * 1024)
                        {
                            if (target.Length > 0) target.Append('\n');
                            target.Append(line);
                        }
                    }
                }

                var outTask = ReadStreamAsync(process.StandardOutput, stdout);
                var errTask = ReadStreamAsync(process.StandardError, stderr);
                await Task.WhenAll(outTask, errTask).ConfigureAwait(false);

                if (authDetected) return new(AntigravityCliUsageKind.AuthenticationRequired);

                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                if (ContainsAuthPrompt(stdout.ToString()) || ContainsAuthPrompt(stderr.ToString()))
                    return new(AntigravityCliUsageKind.AuthenticationRequired);

                var output = stdout.ToString().Trim();
                if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                    return new(AntigravityCliUsageKind.Failed, Error: $"agy exited with code {process.ExitCode}.");

                return new(AntigravityCliUsageKind.Success, Output: output);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKillTree(process);
                return new(AntigravityCliUsageKind.TimedOut);
            }
            catch (OperationCanceledException)
            {
                TryKillTree(process);
                throw;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDirectory)) Directory.Delete(tempDirectory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static bool ContainsAuthPrompt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return text.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Select login method", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not logged into antigravity", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Please visit the URL to log in", StringComparison.OrdinalIgnoreCase);
    }

    internal static (int Major, int Minor, int Patch)? ParseVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var trimmed = output.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 3) return null;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return null;
        return (major, minor, patch);
    }

    internal static bool IsVersionAtLeast((int Major, int Minor, int Patch) actual, (int Major, int Minor, int Patch) minimum)
    {
        if (actual.Major != minimum.Major) return actual.Major > minimum.Major;
        if (actual.Minor != minimum.Minor) return actual.Minor > minimum.Minor;
        return actual.Patch >= minimum.Patch;
    }

    private static async Task<(int Major, int Minor, int Patch)?> ResolveAgyVersionAsync(string binary, CancellationToken ct)
    {
        try
        {
            var fileInfo = new FileInfo(binary);
            var fullPath = fileInfo.FullName;
            var writeTime = fileInfo.Exists ? fileInfo.LastWriteTimeUtc : DateTime.MinValue;
            var length = fileInfo.Exists ? fileInfo.Length : -1L;

            lock (VersionCacheLock)
            {
                if (_cachedAgyVersion is { } cached && cached.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase)
                    && cached.LastWriteUtc == writeTime && cached.Length == length)
                {
                    return cached.Version;
                }
            }

            var output = await CliExecutable.ReadAsync(binary, ["--version"], ct).ConfigureAwait(false);
            var parsed = ParseVersion(output);
            if (parsed is { } version && fileInfo.Exists)
            {
                lock (VersionCacheLock)
                {
                    _cachedAgyVersion = (fullPath, writeTime, length, version);
                }
            }

            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal static UsageSnapshot ParseCliUsageReport(string jsonText, string? accountLabel = null)
    {
        try
        {
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return UsageSnapshot.Failure("antigravity", "cli", "Invalid Antigravity CLI usage payload.", new("error.invalid_data"));

            var status = StringProp(root, "status");
            if (!string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
                return UsageSnapshot.Failure("antigravity", "cli", "Antigravity CLI usage report was not successful.", new("error.antigravity_usage"));

            if (!root.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.Object
                || !string.Equals(StringProp(command, "name"), "usage", StringComparison.OrdinalIgnoreCase)
                || !command.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return UsageSnapshot.Failure("antigravity", "cli", "Antigravity CLI usage report is missing data.", new("error.usage_missing", "Antigravity"));

            var windows = ParseQuotaSummaryGroups(data);
            if (windows.Count == 0)
                return UsageSnapshot.Failure("antigravity", "cli", "Antigravity CLI usage report has no known quota.", new("error.usage_missing", "Antigravity"));

            var email = StringProp(data, "email", "account_email", "accountEmail") ?? accountLabel;
            var plan = StringProp(data, "plan", "account_plan", "accountPlan");
            return new UsageSnapshot("antigravity", ProviderCatalog.DisplayName("antigravity"), "cli", DateTimeOffset.UtcNow, windows, email, plan);
        }
        catch (JsonException)
        {
            return UsageSnapshot.Failure("antigravity", "cli", "Could not parse Antigravity CLI usage output.", new("error.invalid_data"));
        }
    }

    internal static UsageSnapshot? TryParseQuotaSummaryResponse(string jsonText, string source, string? accountLabel, string? plan)
    {
        try
        {
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            JsonElement payload = root;
            if (root.TryGetProperty("response", out var responseObj) && responseObj.ValueKind == JsonValueKind.Object)
                payload = responseObj;
            else if (root.TryGetProperty("summary", out var summaryObj) && summaryObj.ValueKind == JsonValueKind.Object)
                payload = summaryObj;

            var windows = ParseQuotaSummaryGroups(payload);
            if (windows.Count == 0) return null;

            return new UsageSnapshot("antigravity", ProviderCatalog.DisplayName("antigravity"), source, DateTimeOffset.UtcNow, windows, accountLabel, plan);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<RateWindow> ParseQuotaSummaryGroups(JsonElement payload)
    {
        if (!payload.TryGetProperty("groups", out var groupsElement) || groupsElement.ValueKind != JsonValueKind.Array)
            return [];

        var parsedGroups = new List<(string DisplayName, int Rank, List<QuotaBucket> Buckets)>();
        foreach (var group in groupsElement.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            if (!group.TryGetProperty("buckets", out var bucketsElement) || bucketsElement.ValueKind != JsonValueKind.Array) continue;

            var rawGroupName = StringProp(group, "displayName", "display_name", "name") ?? "Quota";
            var groupTitle = NormalizeQuotaGroupTitle(rawGroupName);
            var buckets = new List<QuotaBucket>();

            foreach (var bucket in bucketsElement.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object) continue;
                var disabled = bucket.TryGetProperty("disabled", out var d) && d.ValueKind == JsonValueKind.True;
                var remaining = ExtractRemainingFraction(bucket);
                if (disabled || remaining is null) continue;

                var bucketId = StringProp(bucket, "bucketId", "bucket_id", "id");
                var displayName = StringProp(bucket, "displayName", "display_name", "name") ?? bucketId ?? "Quota";
                if (string.IsNullOrWhiteSpace(bucketId)) bucketId = displayName;

                var windowHint = StringProp(bucket, "window");
                var resetAt = ParseResetTime(bucket);
                var cadence = ClassifyBucketCadence(bucketId, displayName, windowHint);
                buckets.Add(new QuotaBucket(bucketId, displayName, remaining.Value, resetAt, cadence));
            }

            if (buckets.Count > 0)
            {
                parsedGroups.Add((groupTitle, GroupSortRank(groupTitle), buckets));
            }
        }

        var windows = new List<RateWindow>();
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in parsedGroups.OrderBy(g => g.Rank))
        {
            foreach (var bucket in group.Buckets.OrderBy(b => (int)b.Cadence))
            {
                var cadenceTitle = bucket.Cadence switch
                {
                    BucketCadence.Session => "5h",
                    BucketCadence.Weekly => "Weekly",
                    _ => bucket.DisplayName
                };
                var title = $"{group.DisplayName} ({cadenceTitle})";
                var id = BuildWindowId(group.DisplayName, bucket);
                if (!usedIds.Add(id))
                    id = $"{id}-{windows.Count + 1}";

                var percentUsed = Math.Clamp(1D - Math.Clamp(bucket.RemainingFraction, 0D, 1D), 0D, 1D);
                windows.Add(new RateWindow(id, title, percentUsed, bucket.ResetAt));
            }
        }

        return windows;
    }

    private static string BuildWindowId(string groupTitle, QuotaBucket bucket)
    {
        var groupSlug = groupTitle switch
        {
            "Gemini" => "gemini",
            "Claude/GPT" => "claude-gpt",
            _ => Slug(groupTitle)
        };
        return bucket.Cadence switch
        {
            BucketCadence.Session => $"{groupSlug}-5h",
            BucketCadence.Weekly => $"{groupSlug}-weekly",
            _ => Slug(bucket.BucketId)
        };
    }

    private static string NormalizeQuotaGroupTitle(string raw)
    {
        var title = raw.Trim();
        var lower = title.ToLowerInvariant();
        if (lower.Contains("gemini", StringComparison.Ordinal) && !title.Any(char.IsDigit))
            return "Gemini";
        if (lower.Contains("claude", StringComparison.Ordinal) || lower.Contains("gpt", StringComparison.Ordinal))
            return "Claude/GPT";
        return string.IsNullOrWhiteSpace(title) ? "Quota" : title;
    }

    private static int GroupSortRank(string title) => title switch
    {
        "Gemini" => 0,
        "Claude/GPT" => 1,
        _ => 2
    };

    private static BucketCadence ClassifyBucketCadence(string bucketId, string displayName, string? windowHint)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = !string.IsNullOrWhiteSpace(windowHint)
            ? new[] { windowHint }
            : [bucketId, displayName];

        foreach (var raw in values)
        {
            var normalized = raw.Trim().ToLowerInvariant().Replace('_', '-');
            if (string.IsNullOrWhiteSpace(normalized)) continue;

            var forms = new List<string> { normalized };
            if (normalized.EndsWith(" limit", StringComparison.Ordinal))
                forms.Add(normalized[..^" limit".Length].Trim());

            foreach (var form in forms)
            {
                candidates.Add(form);
                foreach (var alias in SessionCadenceAliases)
                {
                    if (form.EndsWith("-" + alias, StringComparison.Ordinal) || form.EndsWith(" " + alias, StringComparison.Ordinal))
                        candidates.Add(alias);
                }
                if (form.EndsWith("-weekly", StringComparison.Ordinal) || form.EndsWith(" weekly", StringComparison.Ordinal))
                    candidates.Add("weekly");
            }
        }

        if (candidates.Overlaps(SessionCadenceAliases)) return BucketCadence.Session;
        if (candidates.Contains("weekly")) return BucketCadence.Weekly;
        return BucketCadence.Other;
    }

    private static double? ExtractRemainingFraction(JsonElement bucket)
    {
        var direct = ProviderHelpers.FirstNumber(bucket, "remainingFraction", "remaining_fraction");
        if (direct is not null) return direct;

        if (bucket.TryGetProperty("remaining", out var remaining) && remaining.ValueKind == JsonValueKind.Object)
        {
            var nested = ProviderHelpers.FirstNumber(remaining, "remainingFraction", "remaining_fraction");
            if (nested is not null) return nested;

            var oneofCase = StringProp(remaining, "case");
            if (string.Equals(oneofCase, "remainingFraction", StringComparison.OrdinalIgnoreCase)
                || string.Equals(oneofCase, "remaining_fraction", StringComparison.OrdinalIgnoreCase))
            {
                return ProviderHelpers.FirstNumber(remaining, "value");
            }
        }

        return null;
    }

    private static DateTimeOffset? ParseResetTime(JsonElement element)
    {
        var text = StringProp(element, "resetTime", "reset_time", "resetsAt", "resets_at");
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                return parsed;
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
            {
                try { return DateTimeOffset.FromUnixTimeSeconds((long)seconds); }
                catch (ArgumentOutOfRangeException) { }
            }
        }

        return ProviderHelpers.ResetFrom(element);
    }

    internal static List<ModelQuota> ParseAvailableModels(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("models", out var models)
            || models.ValueKind != JsonValueKind.Object)
            return [];

        var list = new List<ModelQuota>();
        foreach (var entry in models.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
            if (!entry.Value.TryGetProperty("quotaInfo", out var quotaInfo) || quotaInfo.ValueKind != JsonValueKind.Object) continue;
            var fraction = ProviderHelpers.FirstNumber(quotaInfo, "remainingFraction", "remaining_fraction");
            var resetAt = ParseResetTime(quotaInfo);
            var label = StringProp(entry.Value, "displayName", "label") ?? entry.Name;
            list.Add(new ModelQuota(entry.Name, label, fraction, resetAt));
        }

        return list;
    }

    internal static List<ModelQuota> ParseUserQuotaBuckets(string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("buckets", out var buckets)
            || buckets.ValueKind != JsonValueKind.Array)
            return [];

        var byModel = new Dictionary<string, ModelQuota>(StringComparer.OrdinalIgnoreCase);
        foreach (var bucket in buckets.EnumerateArray())
        {
            if (bucket.ValueKind != JsonValueKind.Object) continue;
            var modelId = StringProp(bucket, "modelId", "model_id");
            if (string.IsNullOrWhiteSpace(modelId)) continue;
            var fraction = ProviderHelpers.FirstNumber(bucket, "remainingFraction", "remaining_fraction");
            var resetAt = ParseResetTime(bucket);
            if (byModel.TryGetValue(modelId, out var existing)
                && (existing.RemainingFraction ?? double.MaxValue) <= (fraction ?? double.MaxValue))
                continue;
            byModel[modelId] = new ModelQuota(modelId, modelId, fraction, resetAt);
        }

        return byModel.Values.OrderBy(m => m.ModelId, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<ModelQuota> MergeVerifiedQuotas(List<ModelQuota> models, List<ModelQuota> verified)
    {
        var verifiedById = verified.ToDictionary(m => m.ModelId.Trim().ToLowerInvariant(), StringComparer.Ordinal);
        var merged = new List<ModelQuota>();
        foreach (var model in models)
        {
            var key = model.ModelId.Trim().ToLowerInvariant();
            if (!verifiedById.Remove(key, out var verifiedQuota)) continue;
            merged.Add(new ModelQuota(model.ModelId, model.Label,
                verifiedQuota.RemainingFraction ?? model.RemainingFraction,
                verifiedQuota.ResetAt ?? model.ResetAt));
        }

        merged.AddRange(verifiedById.Values.Where(v => v.RemainingFraction is not null));
        return merged;
    }

    private static List<RateWindow> BuildModelPoolWindows(List<ModelQuota> models)
    {
        var known = models.Where(m => m.RemainingFraction is not null).ToList();
        if (known.Count == 0) return [];

        bool IsExcluded(ModelQuota m)
        {
            var text = $"{m.ModelId} {m.Label}".ToLowerInvariant();
            return text.Contains("image", StringComparison.Ordinal) || text.Contains("autocomplete", StringComparison.Ordinal);
        }

        var selectable = known.Where(m => !IsExcluded(m)).ToList();
        if (selectable.Count == 0) selectable = known;

        var gemini = selectable
            .Where(m => $"{m.ModelId} {m.Label}".Contains("gemini", StringComparison.OrdinalIgnoreCase))
            .OrderBy(m => m.RemainingFraction)
            .FirstOrDefault();

        var claudeGpt = selectable
            .Where(m =>
            {
                var text = $"{m.ModelId} {m.Label}";
                return text.Contains("claude", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("gpt", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(m => m.RemainingFraction)
            .FirstOrDefault();

        var windows = new List<RateWindow>();
        if (gemini is not null)
            windows.Add(new RateWindow("gemini-5h", "Gemini Models", Math.Clamp(1D - Math.Clamp(gemini.RemainingFraction!.Value, 0D, 1D), 0D, 1D), gemini.ResetAt));
        if (claudeGpt is not null)
            windows.Add(new RateWindow("claude-gpt-5h", "Claude / GPT", Math.Clamp(1D - Math.Clamp(claudeGpt.RemainingFraction!.Value, 0D, 1D), 0D, 1D), claudeGpt.ResetAt));

        if (windows.Count == 0)
        {
            var fallback = selectable.OrderBy(m => m.RemainingFraction).First();
            windows.Add(new RateWindow("session", fallback.Label, Math.Clamp(1D - Math.Clamp(fallback.RemainingFraction!.Value, 0D, 1D), 0D, 1D), fallback.ResetAt));
        }

        return windows;
    }

    private static string? ExtractProjectId(JsonElement root)
    {
        if (!root.TryGetProperty("cloudaicompanionProject", out var project)) return null;
        if (project.ValueKind == JsonValueKind.String) return NonEmpty(project.GetString());
        if (project.ValueKind == JsonValueKind.Object) return StringProp(project, "id", "projectId");
        return null;
    }

    private static bool RejectsClientForConsumerTier(JsonElement root)
    {
        if (root.TryGetProperty("currentTier", out var tier) && tier.ValueKind == JsonValueKind.Object) return false;
        if (!root.TryGetProperty("ineligibleTiers", out var ineligible) || ineligible.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in ineligible.EnumerateArray())
        {
            if (string.Equals(StringProp(item, "reasonCode"), "GOOGLE_TOS_NOT_SUPPORTED_BY_CLIENT", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string? ResolvePlan(JsonElement root)
    {
        if (root.TryGetProperty("paidTier", out var paidTier) && paidTier.ValueKind == JsonValueKind.Object)
        {
            var name = StringProp(paidTier, "name");
            var id = StringProp(paidTier, "id");
            if (name is not null || id is not null) return name ?? "Paid";
        }

        if (root.TryGetProperty("planInfo", out var planInfo) && planInfo.ValueKind == JsonValueKind.Object)
        {
            var planType = StringProp(planInfo, "planType");
            if (planType is not null) return planType;
        }

        if (root.TryGetProperty("currentTier", out var currentTier) && currentTier.ValueKind == JsonValueKind.Object)
        {
            var id = StringProp(currentTier, "id");
            return id switch
            {
                "standard-tier" => "Paid",
                "free-tier" => "Free",
                "legacy-tier" => "Legacy",
                _ => StringProp(currentTier, "name")
            };
        }

        return null;
    }

    private static UsageSnapshot SignedOut(string source) => UsageSnapshot.Failure("antigravity", source,
        "Antigravity is not signed in. Open Settings > Providers > Antigravity and sign in.", new("error.auth", "Antigravity"));

    private static string? StringProp(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = NonEmpty(prop.GetString());
                if (value is not null) return value;
            }
        }

        return null;
    }

    private static string? NonEmpty(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static string Slug(string value)
    {
        var chars = value.Trim().ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var joined = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(joined) ? "quota" : joined;
    }

    private static void TryKillTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private enum BucketCadence
    {
        Session = 0,
        Weekly = 1,
        Other = 2
    }

    private sealed record QuotaBucket(string BucketId, string DisplayName, double RemainingFraction, DateTimeOffset? ResetAt, BucketCadence Cadence);

    internal sealed record ModelQuota(string ModelId, string Label, double? RemainingFraction, DateTimeOffset? ResetAt);
}

internal enum AntigravityCliUsageKind
{
    Success,
    NotInstalled,
    UnsupportedVersion,
    AuthenticationRequired,
    TimedOut,
    Failed
}

internal sealed record AntigravityCliUsageResult(AntigravityCliUsageKind Kind, string? Output = null, string? Error = null);

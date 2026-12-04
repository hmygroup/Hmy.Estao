using System.Net;
using System.Text;
using System.Text.Json;
using Hmy.Estao.Core.Harnesses.Installer;
using Hmy.Estao.Core.Security;
using Hmy.Estao.Desktop.HarnessHub;

namespace Hmy.Estao.Desktop.Tests;

public sealed class HarnessHubSessionTests
{
    [Fact]
    public async Task BundledKeyIsPresentAndReadableWithoutASeparatePemFile()
    {
        var pem = await Hmy.Estao.Desktop.DesktopWindow.ReadBundledGitHubAppKeyAsync(CancellationToken.None);
        using var rsa = System.Security.Cryptography.RSA.Create();
        rsa.ImportFromPem(pem);
        Assert.True(rsa.KeySize >= 2048);
    }

    [Fact]
    public async Task BundledAppKeyLoadsLibraryWithoutLocalKeyOrUserAuthorization()
    {
        using var fixture = new Fixture();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();
        using var session = fixture.Session(
            candidates: _ => throw new InvalidOperationException("User credentials must not be requested."),
            bundledKeyReader: _ => Task.FromResult(pem));

        session.Command(new("check")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.True(session.State.Connected);
        Assert.True(session.State.LibraryLoaded);
        Assert.Null(session.State.DeviceCode);
        Assert.False(File.Exists(Path.Combine(fixture.Directory, "harness-github", "private-key.pem")));
        var state = JsonSerializer.Serialize(session.State);
        Assert.DoesNotContain("installation-test-token", state);
        Assert.DoesNotContain("PRIVATE KEY", state);
    }

    [Fact]
    public async Task LocalAppKeyLoadsLibraryWithoutUserAuthorization()
    {
        using var fixture = new Fixture();
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var key = Path.Combine(fixture.Directory, "harness-github", "private-key.pem");
        Directory.CreateDirectory(Path.GetDirectoryName(key)!);
        await File.WriteAllTextAsync(key, rsa.ExportRSAPrivateKeyPem());
        using var session = fixture.Session(candidates: _ => throw new InvalidOperationException("User credentials must not be requested."));

        session.Command(new("check")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.True(session.State.Connected);
        Assert.True(session.State.LibraryLoaded);
        Assert.Null(session.State.DeviceCode);
        Assert.DoesNotContain("installation-test-token", JsonSerializer.Serialize(session.State));
        Assert.Contains("/repos/hmygroup/hmy-prompt-engineer/installation", fixture.Requests);
        Assert.Contains("/app/installations/42/access_tokens", fixture.Requests);

        session.Command(new("connect")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Null(session.State.DeviceCode);
        Assert.Equal(1, fixture.Requests.Count(path => path == "/app/installations/42/access_tokens"));
    }

    [Fact]
    public async Task UninstallWorksWithoutAuthorizationAndRefreshesAllSharedObservers()
    {
        using var fixture = new Fixture();
        var file = Path.Combine(fixture.Adapter("codex").SkillsRoot, "personal", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "---\nname: personal\ndescription: Offline personal skill\n---\n");
        using var session = fixture.Session(candidates: _ => Task.FromResult<IReadOnlyList<string>>([]));
        session.Command(new("check")); await session.CurrentOperation;
        Assert.False(session.State.Connected);
        Assert.NotEmpty(Assert.Single(session.State.Skills!).Occurrences);
        fixture.Requests.Clear();

        session.Command(new("uninstall-skill", SkillId: "personal")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.False(session.State.Busy);
        Assert.Empty(session.State.Skills!);
        Assert.Empty(fixture.Requests);
        Assert.False(File.Exists(file));
        Assert.Equal("hub.uninstall_complete", session.State.ProgressMessage?.Code);
        Assert.Throws<ArgumentException>(() => session.Command(new("uninstall-skill", SkillId: "personal")));
    }

    [Fact]
    public async Task CheckRefreshesExternallyAddedAndRemovedSkills()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session(candidates: _ => Task.FromResult<IReadOnlyList<string>>([]));
        session.Command(new("check")); await session.CurrentOperation;
        var directory = Path.Combine(fixture.Adapter("claude").SkillsRoot, "added");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "SKILL.md"), "---\nname: added\ndescription: Added externally\n---\n");
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Equal("added", Assert.Single(session.State.Skills!).Name);
        Directory.Delete(directory, recursive: true);
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Empty(session.State.Skills!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonCatalogMcpCanBeUninstalledOfflineByItsActualServerName(bool packageManager)
    {
        using var fixture = new Fixture();
        const string name = "Third Party.DB";
        var adapter = fixture.Adapter("claude");
        Directory.CreateDirectory(Path.GetDirectoryName(adapter.McpPath)!);
        var executable = Path.Combine(fixture.Directory, "manual", "third-party.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        await File.WriteAllTextAsync(executable, "External application");
        var server = packageManager ? new { command = "npx", args = new[] { "-y", "third-party-mcp" } }
            : new { command = executable, args = Array.Empty<string>() };
        await File.WriteAllTextAsync(adapter.McpPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object> { [name] = server, ["untouched"] = new { url = "https://example.test/mcp" } }
        }));
        using var session = fixture.Session(candidates: _ => Task.FromResult<IReadOnlyList<string>>([]));
        session.Command(new("check")); await session.CurrentOperation;
        var item = Assert.Single(session.State.Skills!, item => item.Id == "mcp:" + name);
        Assert.False(item.Curated);
        Assert.Equal(name, item.CommandName);
        Assert.Throws<ArgumentException>(() => session.Command(new("install-package", SkillId: item.Id)));
        session.Command(new("uninstall-package", SkillId: item.Id)); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.DoesNotContain(session.State.Skills!, item => item.Id == "mcp:" + name);
        Assert.Contains(session.State.Skills!, item => item.Name == "untouched");
        Assert.Equal(packageManager, File.Exists(executable));
        Assert.False(session.State.Connected);
    }

    [Fact]
    public async Task MultiToolInstallationReusesImmutableDownloadsAndTheVerifiedCredential()
    {
        using var fixture = new Fixture { IncludeExtraSkills = true, IncludeExtraPayload = true };
        var credentialSearches = 0;
        using var session = fixture.Session(candidates: _ =>
        {
            credentialSearches++;
            return Task.FromResult<IReadOnlyList<string>>(["fixture-token"]);
        });
        session.Command(new("check")); await session.CurrentOperation;
        fixture.Requests.Clear();
        session.Command(new("install-skill", SkillId: "sample")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Equal(1, credentialSearches);
        Assert.Equal(3, session.State.Results.Count(result => result.Outcome == "installed"));
        Assert.Single(fixture.Requests, path => path.EndsWith("/contents/", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Requests, path => path.Contains("/commits/", StringComparison.Ordinal) || path.Contains("/git/trees/", StringComparison.Ordinal));
        Assert.Single(fixture.Requests, path => path.EndsWith("/" + InstallerPaths.GitBlob(Fixture.ExtraPayload), StringComparison.Ordinal));
        Assert.Equal(2, fixture.Requests.Count);
    }

    [Fact]
    public async Task CheckReadsInstructionsWhileSkillMetadataIsBlockedAndRefreshesMain()
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        using var session = fixture.Session();
        var skillEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var instructionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var skillSha = InstallerPaths.GitBlob(Encoding.UTF8.GetBytes("---\nname: sample\ndescription: Shared test skill\n---\nFixture, never execute.\n"));
        var instructionSha = InstallerPaths.GitBlob(Encoding.UTF8.GetBytes(fixture.InstructionContent));
        fixture.BeforeRead = async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/" + skillSha, StringComparison.Ordinal))
            {
                skillEntered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            if (path.EndsWith("/" + instructionSha, StringComparison.Ordinal)) instructionEntered.TrySetResult();
        };
        session.Command(new("check"));
        try { await Task.WhenAll(skillEntered.Task, instructionEntered.Task).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { release.TrySetResult(); await session.CurrentOperation; }
        Assert.True(session.State.LibraryLoaded);

        fixture.Requests.Clear();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Contains(fixture.Requests, path => path.EndsWith("/commits/main", StringComparison.Ordinal));
        Assert.Contains(fixture.Requests, path => path.EndsWith("/contents/", StringComparison.Ordinal));

        fixture.DenyAccess = true;
        session.Command(new("check")); await session.CurrentOperation;
        Assert.False(session.State.Connected);
        Assert.False(session.State.LibraryLoaded);
    }

    [Fact]
    public async Task CheckStartsRemoteAccessWhileLocalToolDetectionIsBlocked()
    {
        using var fixture = new Fixture();
        var detected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var remote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        fixture.BeforeRead = (_, _) =>
        {
            remote.TrySetResult();
            return Task.CompletedTask;
        };
        using var session = fixture.Session(detect: _ =>
        {
            detected.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            return false;
        });
        session.Command(new("check"));
        try { await Task.WhenAll(detected.Task, remote.Task).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { release.Set(); await session.CurrentOperation; }
        Assert.True(session.State.LibraryLoaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogInstallationAppliesConfirmedItemsWithoutPublishingAReview(bool installAll)
    {
        using var fixture = new Fixture { IncludeExtraSkills = true, IncludeFileItems = true, IncludeMcp = true };
        using var session = fixture.Session();
        Directory.CreateDirectory(fixture.McpSource);
        await File.WriteAllTextAsync(Path.Combine(fixture.McpSource, "utility.exe"), "Fixture package");
        session.Command(new("check")); await session.CurrentOperation;
        var commit = session.State.LibraryCommit;
        Assert.Throws<InvalidOperationException>(() => session.Command(new("install-catalog", ItemIds: ["sample"], CatalogCommit: "stale")));
        Assert.Throws<ArgumentException>(() => session.Command(new("install-catalog", ItemIds: ["sample", "example-template"], CatalogCommit: commit)));

        var confirmed = installAll ? new[] { "sample", "base", "unrelated", "database-instructions", "utility" } : ["sample", "database-instructions"];
        session.Command(new("install-catalog", ItemIds: confirmed, CatalogCommit: commit));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Null(session.State.Review);
        Assert.Equal("hub.catalog_install_finished", session.State.ProgressMessage?.Code);
        Assert.Equal(new HubInstallProgress(confirmed.Length, confirmed.Length), session.State.InstallProgress);
        Assert.All(session.State.Results.Where(result => result.Outcome != "skipped"), result => Assert.Equal("installed", result.Outcome));
        var adapter = fixture.Adapter("claude");
        Assert.True(File.Exists(Path.Combine(adapter.SkillsRoot, "sample", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(adapter.SkillsRoot, "base", "SKILL.md")));
        Assert.Equal(installAll, File.Exists(Path.Combine(adapter.SkillsRoot, "unrelated", "SKILL.md")));
        Assert.Contains(fixture.InstructionContent, await File.ReadAllTextAsync(HubInstructionInstaller.Destination(adapter)));
        var instruction = Assert.Single(session.State.Skills!, item => item.ItemType == "instruction");
        Assert.Equal(new[] { "codex", "claude", "copilot" }, instruction.Occurrences.Select(copy => copy.ToolId));
        var config = await HubMcpConfiguration.ReadAsync(adapter, default);
        Assert.Equal(installAll, File.Exists(config.Executable("utility")));
    }

    [Fact]
    public async Task CatalogProgressCountsASkillAfterAllItsDetectedTargetsFinish()
    {
        using var fixture = new Fixture { IncludeExtraSkills = true };
        using var releaseClaude = new ManualResetEventSlim();
        var claudeApplying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var installing = false;
        var claudeChecks = 0;
        using var session = fixture.Session(detect: id =>
        {
            if (installing && id == "claude" && Interlocked.Increment(ref claudeChecks) == 2)
            {
                claudeApplying.TrySetResult();
                releaseClaude.Wait(TimeSpan.FromSeconds(10));
            }
            return id is "codex" or "claude";
        });
        session.Command(new("check"));
        await session.CurrentOperation;

        installing = true;
        session.Command(new("install-catalog", ItemIds: ["sample", "unrelated"], CatalogCommit: session.State.LibraryCommit));
        try
        {
            await claudeApplying.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(session.State.Results, result => result.Id == "codex" && result.Outcome == "installed");
            Assert.Equal(new HubInstallProgress(0, 2), session.State.InstallProgress);
        }
        finally
        {
            releaseClaude.Set();
            await session.CurrentOperation;
        }
        Assert.Equal(new HubInstallProgress(2, 2), session.State.InstallProgress);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("503")]
    [InlineData("truncated")]
    public async Task CatalogContinuesAfterIndependentSkillAndPackageFailures(string blobFailure)
    {
        using var fixture = new Fixture { IncludeExtraSkills = true, IncludeExtraPayload = true, IncludeFileItems = true, IncludeMcp = true };
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        var payloadSha = InstallerPaths.GitBlob(Fixture.ExtraPayload);
        if (blobFailure == "503")
            fixture.UnavailableBlob = payloadSha;
        else if (blobFailure == "truncated")
            fixture.TruncatedBlob = payloadSha;
        else
            fixture.BeforeRead = (request, _) => request.RequestUri!.AbsolutePath.EndsWith("/" + payloadSha, StringComparison.Ordinal)
                ? Task.FromException(new InvalidDataException("Fixture payload cannot be read.")) : Task.CompletedTask;

        session.Command(new("install-catalog", ItemIds: ["sample", "unrelated", "utility", "database-instructions"], CatalogCommit: session.State.LibraryCommit));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Equal(new HubInstallProgress(4, 4), session.State.InstallProgress);
        Assert.Contains(session.State.Results, result => result.Id == "item:sample:claude" && result.Outcome == "failed");
        Assert.Contains(session.State.Results, result => result.Id == "item:utility" && result.Outcome == "failed");
        Assert.Contains(session.State.Results, result => result.Id == "item:database-instructions:claude" && result.Outcome == "installed");
        var adapter = fixture.Adapter("claude");
        Assert.True(File.Exists(Path.Combine(adapter.SkillsRoot, "unrelated", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(adapter.SkillsRoot, "sample")));
        Assert.False(Directory.Exists(Path.Combine(adapter.SkillsRoot, "base")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeneralReviewAndInstructionBatchRefreshExternallyChangedLocalSkills(bool review)
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        var removed = WriteLocalSkill("removed");
        using var session = fixture.Session();
        session.Command(new("check"));
        await session.CurrentOperation;
        Assert.Contains(session.State.Skills!, skill => skill.Id == "removed");

        File.Delete(removed);
        WriteLocalSkill("added");
        session.Command(review ? new("review") :
            new("install-catalog", ItemIds: ["database-instructions"], CatalogCommit: session.State.LibraryCommit));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Equal(review, session.State.Review is not null);
        Assert.DoesNotContain(session.State.Skills!, skill => skill.Id == "removed");
        Assert.Contains(session.State.Skills!, skill => skill.Id == "added");

        string WriteLocalSkill(string name)
        {
            var path = Path.Combine(fixture.Adapter("claude").SkillsRoot, name, "SKILL.md");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"---\nname: {name}\ndescription: Local skill\n---\n");
            return path;
        }
    }

    [Fact]
    public async Task GeneralReviewRemovesLocalOccurrencesWhenTheLastToolDisappears()
    {
        using var fixture = new Fixture();
        var detected = true;
        using var session = fixture.Session(detect: id => detected && id == "claude");
        var local = Path.Combine(fixture.Adapter("claude").SkillsRoot, "personal", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "---\nname: personal\ndescription: A local skill\n---\n");
        session.Command(new("check"));
        await session.CurrentOperation;
        Assert.Contains(session.State.Skills!, skill => skill.Id == "personal");
        fixture.Requests.Clear();

        detected = false;
        session.Command(new("review", "claude"));
        await session.CurrentOperation;

        Assert.Equal("hub.no_tools", session.State.ErrorMessage?.Code);
        Assert.DoesNotContain(session.State.Skills!, skill => skill.Id == "personal");
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task RepositoryInventoryDownloadsSkillMetadataConcurrently()
    {
        using var fixture = new Fixture { IncludeExtraSkills = true };
        var hashes = new[] { "base", "unrelated" }.Select(id => InstallerPaths.GitBlob(
            Encoding.UTF8.GetBytes($"---\nname: {id}\ndescription: Test skill\n---\n"))).Append(InstallerPaths.GitBlob(
            Encoding.UTF8.GetBytes("---\nname: sample\ndescription: Shared test skill\n---\nFixture, never execute.\n"))).ToHashSet();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrentReads = 0;
        fixture.BeforeRead = async (request, ct) =>
        {
            if (!hashes.Contains(request.RequestUri!.Segments.Last())) return;
            if (Interlocked.Increment(ref concurrentReads) == 3) entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        using var session = fixture.Session();
        session.Command(new("check"));
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { release.TrySetResult(); }
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.True(session.State.LibraryLoaded);
        Assert.Equal(3, session.State.Skills!.Count);
    }

    [Fact]
    public async Task InstallingOneSkillRefreshesOnlyItsDependenciesAndSharedOccurrences()
    {
        using var fixture = new Fixture { IncludeExtraSkills = true };
        var local = Path.Combine(fixture.Adapter("claude").SkillsRoot, "personal", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "---\nname: personal\ndescription: Personal skill\n---\n");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        var personal = Assert.Single(session.State.Skills!, skill => skill.Id == "personal");
        var unrelated = Assert.Single(session.State.Skills!, skill => skill.Id == "unrelated");
        await File.WriteAllTextAsync(local, "Changed externally; do not rescan this unrelated skill.");

        session.Command(new("install-skill", "codex", SkillId: "sample"));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Same(personal, Assert.Single(session.State.Skills!, skill => skill.Id == "personal"));
        Assert.Same(unrelated, Assert.Single(session.State.Skills!, skill => skill.Id == "unrelated"));
        foreach (var id in new[] { "sample", "base" })
        {
            var installed = Assert.Single(session.State.Skills!, skill => skill.Id == id);
            Assert.Contains(installed.Occurrences, occurrence => occurrence.ToolId == "codex");
            Assert.Contains(installed.Occurrences, occurrence => occurrence.ToolId == "copilot");
        }
    }

    [Fact]
    public async Task TargetedRefreshRetainsOtherToolsCopiesOfTheInstalledSkill()
    {
        using var fixture = new Fixture();
        var file = Path.Combine(fixture.Adapter("claude").SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "---\nname: sample\ndescription: Personal sample\n---\n");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        session.Command(new("install-skill", "codex", SkillId: "sample")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        var skill = Assert.Single(session.State.Skills!, skill => skill.Id == "sample");
        Assert.Contains(skill.Occurrences, occurrence => occurrence.ToolId == "claude" && occurrence.Path == file);
        Assert.Contains(skill.Occurrences, occurrence => occurrence.ToolId == "codex");
        Assert.NotNull(skill.Issue);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task DirectSkillInstallationUsesTheChosenTargetsAndIncludesDependencies(string? target)
    {
        using var fixture = new Fixture { IncludeExtraSkills = true };
        using var session = fixture.Session();
        session.Command(new("install-skill", target, SkillId: "sample"));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Null(session.State.Review);
        Assert.False(session.State.Busy);
        Assert.Equal(target is null ? new[] { "codex", "claude", "copilot" } : [target],
            session.State.Results.Where(result => result.Outcome == "installed").Select(result => result.Id));
        foreach (var id in new[] { "codex", "claude" })
        {
            Assert.Equal(target is null || target == id, File.Exists(Path.Combine(fixture.Adapter(id).SkillsRoot, "sample", "SKILL.md")));
            Assert.Equal(target is null || target == id, File.Exists(Path.Combine(fixture.Adapter(id).SkillsRoot, "base", "SKILL.md")));
            Assert.False(File.Exists(Path.Combine(fixture.Adapter(id).SkillsRoot, "unrelated", "SKILL.md")));
        }
    }

    [Fact]
    public async Task DirectSkillInstallationReplacesLocalDifferences()
    {
        using var fixture = new Fixture();
        var file = Path.Combine(fixture.Adapter("claude").SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "Personal skill");
        using var session = fixture.Session();
        session.Command(new("install-skill", "claude", SkillId: "sample"));
        await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Null(session.State.Review);
        Assert.Contains("Fixture, never execute.", await File.ReadAllTextAsync(file));
        Assert.Contains(session.State.Results, result => result.Id == "claude" && result.Outcome == "installed" && result.Updated == 1 && result.Conflicts == 0);
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("copilot")]
    [InlineData("opencode")]
    public async Task SelectingOneSharedToolRefreshesAllThreeObserversWithoutInstallingForClaude(string target)
    {
        using var fixture = new Fixture { IncludeOpenCode = true, IncludeExtraSkills = true };
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        session.Command(new("install-skill", target, SkillId: "sample")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        var result = Assert.Single(session.State.Results);
        Assert.Equal(target, result.Id);
        Assert.Equal("installed", result.Outcome);
        Assert.Equal(2, result.Created);
        foreach (var id in new[] { "sample", "base" })
        {
            var skill = Assert.Single(session.State.Skills!, skill => skill.Id == id);
            Assert.Equal(["codex", "copilot", "opencode"], skill.Occurrences.Select(occurrence => occurrence.ToolId).Order());
            Assert.All(skill.Occurrences, occurrence =>
            {
                Assert.True(occurrence.Shared);
                Assert.Equal(Path.Combine(fixture.Directory, "home", ".agents", "skills", id, "SKILL.md"), occurrence.Path);
            });
            Assert.Null(skill.Issue);
        }
        Assert.False(Directory.Exists(fixture.Adapter("claude").SkillsRoot));
        foreach (var id in new[] { "codex", "copilot", "opencode" })
            Assert.False(Directory.Exists(Path.Combine(fixture.Adapter(id).Profile, "skills")));
    }

    [Fact]
    public async Task InstallingForAllFourToolsWritesTheSharedSkillOnlyOnce()
    {
        using var fixture = new Fixture { IncludeOpenCode = true };
        using var session = fixture.Session();
        session.Command(new("install-skill", SkillId: "sample")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        // Antigravity is not detected here, so it only appears as skipped.
        Assert.Equal("antigravity", Assert.Single(session.State.Results, result => result.Outcome == "skipped").Id);
        Assert.Equal(4, session.State.Results.Count(result => result.Outcome != "skipped"));
        Assert.All(session.State.Results.Where(result => result.Outcome != "skipped"), result => Assert.Equal("installed", result.Outcome));
        Assert.Equal(2, session.State.Results.Sum(result => result.Created));
        foreach (var id in new[] { "copilot", "opencode" })
            Assert.Contains(session.State.Results, result => result.Id == id && result.Created == 0 && result.Unchanged == 1);
        var skill = Assert.Single(session.State.Skills!);
        Assert.Equal(2, skill.Occurrences.Select(occurrence => occurrence.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(skill.Occurrences, occurrence => occurrence.ToolId == "claude" &&
            occurrence.Path == Path.Combine(fixture.Adapter("claude").Profile, "skills", "sample", "SKILL.md"));
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("copilot")]
    [InlineData("opencode")]
    public async Task SharedRootDifferencesAreReplacedRegardlessOfSelectedTool(string target)
    {
        using var fixture = new Fixture { IncludeOpenCode = true };
        var file = Path.Combine(fixture.Directory, "home", ".agents", "skills", "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        const string content = "---\nname: sample\ndescription: Personal shared skill\n---\nDo not replace.";
        await File.WriteAllTextAsync(file, content);
        using var session = fixture.Session();
        session.Command(new("install-skill", target, SkillId: "sample")); await session.CurrentOperation;

        Assert.Null(session.State.Error);
        Assert.Contains("Fixture, never execute.", await File.ReadAllTextAsync(file));
        var result = Assert.Single(session.State.Results);
        Assert.Equal(target, result.Id);
        Assert.Equal("installed", result.Outcome);
        Assert.Equal(0, result.Conflicts);
        Assert.Equal(1, result.Updated);
        Assert.Equal(0, result.Created);
        var skill = Assert.Single(session.State.Skills!);
        Assert.Equal(["codex", "copilot", "opencode"], skill.Occurrences.Select(occurrence => occurrence.ToolId).Order());
        Assert.False(Directory.Exists(fixture.Adapter("claude").SkillsRoot));
        foreach (var id in new[] { "codex", "copilot", "opencode" })
            Assert.False(Directory.Exists(Path.Combine(fixture.Adapter(id).Profile, "skills")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unknown")]
    public async Task DirectInstallationRequiresAValidSkill(string? skillId)
    {
        using var fixture = new Fixture();
        using var session = fixture.Session();
        if (skillId is null)
            Assert.Throws<ArgumentException>(() => session.Command(new("install-skill", SkillId: skillId)));
        else
        {
            session.Command(new("install-skill", SkillId: skillId));
            await session.CurrentOperation;
            Assert.NotNull(session.State.Error);
        }
        Assert.Null(session.State.Review);
        Assert.False(File.Exists(Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthorizationRemainsUnknownUntilTheInitialCheckCompletes(bool connected)
    {
        using var fixture = new Fixture { DenyAccess = !connected };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = fixture.Session(candidates: ct =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        });
        Assert.False(session.State.AuthorizationChecked);
        session.Command(new("check"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.State.CheckingAuthorization);
        Assert.False(session.State.AuthorizationChecked);
        release.SetResult(["fixture-token"]);
        await session.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.State.AuthorizationChecked);
        Assert.False(session.State.CheckingAuthorization);
        Assert.Equal(connected, session.State.Connected);
    }

    [Fact]
    public async Task FailedAccessChecksDoNotPretendTheUserIsSignedOut()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session(candidates: _ => throw new HttpRequestException("Fixture network failure"));
        session.Command(new("check"));
        await session.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.State.AuthorizationChecked);
        Assert.False(session.State.CheckingAuthorization);
        Assert.NotNull(session.State.Error);
        Assert.Equal("error.network", session.State.ErrorMessage!.Code);
    }

    [Fact]
    public async Task CancellingAnInitialAccessCheckClearsCheckingAndAllowsRetry()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = fixture.Session(candidates: ct =>
        {
            entered.TrySetResult();
            return release.Task.WaitAsync(ct);
        });
        session.Command(new("check"));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.Command(new("cancel"));
        await session.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(session.State.CheckingAuthorization);
        Assert.False(session.State.AuthorizationChecked);
        Assert.False(session.State.Busy);
        release.SetResult(["fixture-token"]);
        session.Command(new("check"));
        await session.CurrentOperation.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(session.State.AuthorizationChecked);
        Assert.True(session.State.Connected);
    }

    [Fact]
    public async Task InstallAllUsesOneCommitSkipsMissingToolsAndReplacesLocalDifferences()
    {
        using var fixture = new Fixture();
        var claude = fixture.Adapter("claude");
        var existing = Path.Combine(claude.SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        await File.WriteAllTextAsync(existing, "Personal skill. Must not be overwritten.");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.True(session.State.Connected);
        fixture.Requests.Clear();
        session.Command(new("review")); await session.CurrentOperation;
        var review = Assert.IsType<HubReview>(session.State.Review);
        Assert.Equal(3, review.Tools.Count);
        Assert.Equal("update", Assert.Single(review.Tools.Single(t => t.Id == "claude").Artifacts).Status);
        Assert.Equal("new", Assert.Single(review.Tools.Single(t => t.Id == "codex").Artifacts).Status);
        Assert.Contains(session.State.Results, r => r.Id == "opencode" && r.Outcome == "skipped");
        Assert.DoesNotContain(fixture.Requests, r => r.EndsWith("/commits/main", StringComparison.Ordinal));
        Assert.EndsWith("/contents/", Assert.Single(fixture.Requests));
        Assert.False(File.Exists(Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md")));

        session.Command(new("install", ReviewId: review.Id, Selection: review.Tools.ToDictionary(t => t.Id, _ => new[] { "sample" })));
        await session.CurrentOperation;
        Assert.Null(session.State.Review);
        Assert.Contains(session.State.Results, r => r.Id == "codex" && r.Outcome == "installed" && r.Created == 1);
        Assert.Contains(session.State.Results, r => r.Id == "claude" && r.Outcome == "installed" && r.Updated == 1 && r.Conflicts == 0);
        Assert.Contains(session.State.Results, r => r.Id == "copilot" && r.Outcome == "installed" && r.Created == 0 && r.Unchanged == 1);
        Assert.Contains("Fixture, never execute.", await File.ReadAllTextAsync(existing));
        Assert.True(File.Exists(Path.Combine(fixture.Adapter("copilot").SkillsRoot, "sample", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Adapter("copilot").Profile, "skills")));
        var sample = Assert.Single(session.State.Skills!, skill => skill.Id == "sample");
        Assert.True(sample.InLibrary);
        Assert.Contains(sample.Occurrences, occurrence => occurrence.ToolId == "codex");
    }

    [Fact]
    public async Task LocalChangesAfterReviewFailThatToolButDoNotStopOthers()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session();
        session.Command(new("review")); await session.CurrentOperation;
        var review = Assert.IsType<HubReview>(session.State.Review);
        var path = Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "Created after review");
        session.Command(new("install", ReviewId: review.Id, Selection: review.Tools.ToDictionary(t => t.Id, _ => new[] { "sample" })));
        await session.CurrentOperation;
        Assert.Contains(session.State.Results, r => r.Id == "codex" && r.Outcome == "failed");
        Assert.Contains(session.State.Results, r => r.Id == "claude" && r.Outcome == "installed");
        Assert.Equal("Created after review", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task InvalidReviewAndArtifactIdsNeverWriteFiles()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session();
        session.Command(new("review", "codex")); await session.CurrentOperation;
        var review = Assert.IsType<HubReview>(session.State.Review);
        Assert.Throws<ArgumentException>(() => session.Command(new("install", ReviewId: "stale", Selection: new() { ["codex"] = ["sample"] })));
        Assert.Throws<ArgumentException>(() => session.Command(new("install", ReviewId: review.Id, Selection: new() { ["codex"] = ["unknown"] })));
        Assert.False(File.Exists(Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md")));
    }

    [Fact]
    public async Task CopilotTokenIsReusedOnlyAfterPrivateRepositoryAccessIsVerified()
    {
        using var fixture = new Fixture();
        var tokenFile = Path.Combine(fixture.Directory, "oauth-secrets.json");
        await new SecureOAuthTokenStore(tokenFile).SaveAsync("copilot", new OAuthToken("copilot-test-token", "fixture"));
        var before = await File.ReadAllBytesAsync(tokenFile);
        using var session = fixture.Session("copilot-test-token");
        session.Command(new("check")); await session.CurrentOperation;
        Assert.True(session.State.Connected);
        Assert.Contains("Copilot", session.State.Connection);
        fixture.DenyAccess = true;
        session.Command(new("check")); await session.CurrentOperation;
        Assert.False(session.State.Connected);
        Assert.Contains("cannot read", session.State.Connection);
        Assert.Equal(before, await File.ReadAllBytesAsync(tokenFile));
    }

    [Fact]
    public async Task RepositoryLibraryFailureKeepsLocalSkillsAvailable()
    {
        using var fixture = new Fixture { FailTree = true };
        var local = Path.Combine(fixture.Adapter("codex").SkillsRoot, "personal", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await File.WriteAllTextAsync(local, "---\nname: personal\ndescription: Local skill\n---\nBody");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.False(session.State.LibraryLoaded);
        Assert.NotNull(session.State.LibraryError);
        Assert.Contains(session.State.Skills!, skill => skill.Id == "personal" && !skill.InLibrary);
    }

    [Fact]
    public async Task StandardSkillsCanBeReviewedForAllDetectedToolsWithoutAuthoredHarnessLists()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session();
        session.Command(new("review", SkillId: "sample")); await session.CurrentOperation;
        var review = Assert.IsType<HubReview>(session.State.Review);
        Assert.Equal(["codex", "claude", "copilot"], review.Tools.Select(tool => tool.Id));
        Assert.DoesNotContain(session.State.Results, result => result.Outcome == "failed");
    }

    [Fact]
    public async Task LibraryAndLocalOccurrencesAreReplacedOnRefreshRatherThanAccumulated()
    {
        using var fixture = new Fixture();
        var file = Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "---\nname: sample\ndescription: Personal sample\n---\n");
        using var session = fixture.Session();
        for (var i = 0; i < 2; i++)
        {
            session.Command(new("check")); await session.CurrentOperation;
            Assert.Null(session.State.Error);
            Assert.True(session.State.LibraryLoaded);
            Assert.Equal(Fixture.Commit, session.State.LibraryCommit);
            var skill = Assert.Single(session.State.Skills!);
            Assert.True(skill.InLibrary);
            Assert.True(skill.Installable);
            Assert.Equal(2, skill.Occurrences.Count); // Codex and Copilot observe the same root.
        }
        File.Delete(file);
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Empty(Assert.Single(session.State.Skills!).Occurrences);
    }

    [Fact]
    public async Task SingleSkillReviewIncludesOnlyTheSkillAndItsDependencyClosure()
    {
        using var fixture = new Fixture { IncludeExtraSkills = true };
        using var session = fixture.Session();
        session.Command(new("review", "codex", SkillId: "sample")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        var review = Assert.IsType<HubReview>(session.State.Review);
        Assert.Equal(["base", "sample"], Assert.Single(review.Tools).Artifacts.Select(artifact => artifact.Id).Order());
        Assert.DoesNotContain(Assert.Single(review.Tools).Artifacts, artifact => artifact.Id == "unrelated");
    }

    [Fact]
    public async Task CatalogIncludesLocalizedSkillsInstructionsAndFilesWithoutInventedCompatibilityWarnings()
    {
        using var fixture = new Fixture { IncludeFileItems = true, LocalizedSkill = true };
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Null(session.State.CatalogError);
        Assert.Equal("en", session.State.CatalogDefaultLanguage);
        Assert.Equal("General", session.State.CatalogCategories!["core"]["es"]);
        Assert.Equal(["file", "instruction", "skill"], session.State.Skills!.Select(item => item.ItemType).Order());
        Assert.All(session.State.Skills!, item =>
        {
            Assert.True(item.Curated);
            Assert.Equal(["core"], item.Categories);
            if (item.ItemType == "skill") Assert.Equal("Skill de prueba", item.Descriptions!["es"]);
            else
            {
                Assert.Null(item.Descriptions);
                Assert.Empty(item.Description);
            }
            Assert.Null(item.Issue);
            Assert.Equal(item.ItemType is "skill" or "instruction", item.Installable);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrInvalidManifestLeavesOtherSkillsReviewable(bool invalid)
    {
        using var fixture = new Fixture { OmitManifest = !invalid, InvalidManifest = invalid };
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.True(session.State.LibraryLoaded);
        Assert.NotNull(session.State.CatalogError);
        var skill = Assert.Single(session.State.Skills!);
        Assert.False(skill.Curated);
        Assert.True(skill.InLibrary);
        Assert.True(skill.Installable);
        Assert.Null(skill.Issue);
        session.Command(new("review", "codex", SkillId: skill.Id)); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(skill.Id, Assert.Single(Assert.Single(session.State.Review!.Tools).Artifacts).Id);
    }

    [Fact]
    public async Task CatalogIdsAreIndependentOfSkillFolderNamesForLocalMatchingAndReview()
    {
        using var fixture = new Fixture { SampleId = "curated-sample" };
        var file = Path.Combine(fixture.Adapter("codex").SkillsRoot, "sample", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "---\nname: sample\ndescription: Personal copy\n---\n");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        var item = Assert.Single(session.State.Skills!);
        Assert.Equal("curated-sample", item.Id);
        Assert.Equal(2, item.Occurrences.Count);
        session.Command(new("review", "codex", SkillId: item.Id)); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        var artifact = Assert.Single(Assert.Single(session.State.Review!.Tools).Artifacts);
        Assert.Equal(item.Id, artifact.Id);
        Assert.All(artifact.Files, file => Assert.Contains(Path.Combine("sample", "SKILL.md"), file.Path));
    }

    [Fact]
    public async Task InstructionsShowFrontmatterDescriptionsAndInstallForAllDetectedToolsFromPinnedCommit()
    {
        using var fixture = new Fixture { IncludeFileItems = true, IncludeOpenCode = true,
            InstructionContent = "---\nname: tfvc-workspaces\ndescription: TFVC workspace rules.\ndescriptions:\n  es: Reglas TFVC.\n---\n# TFVC\nCheck out before editing.\n" };
        var codex = fixture.Adapter("codex");
        var content = Encoding.UTF8.GetBytes(fixture.InstructionContent);
        await HubInstructionInstaller.InstallAsync(codex, "database-instructions", content, fixture.Directory, default);
        var codexOverride = Path.Combine(codex.Profile, "AGENTS.override.md");
        await File.WriteAllTextAsync(codexOverride, "Active personal guidance");
        var claude = fixture.Adapter("claude");
        await HubInstructionInstaller.InstallAsync(claude, "database-instructions", content, fixture.Directory, default);
        var skillDirectory = Path.Combine(claude.SkillsRoot, "database-instructions");
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(Path.Combine(skillDirectory, "SKILL.md"),
            "---\nname: database-instructions\ndescription: A local skill.\n---\n");

        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        var instruction = Assert.Single(session.State.Skills!, item => item.ItemType == "instruction");
        Assert.Equal("TFVC workspace rules.", instruction.Description);
        Assert.Equal("Reglas TFVC.", instruction.Descriptions!["es"]);
        Assert.Equal("tfvc-workspaces", instruction.Name);
        Assert.True(instruction.Installable);
        Assert.Equal(new HubSkillOccurrence("claude", HubInstructionInstaller.Destination(claude), false, null),
            Assert.Single(instruction.Occurrences));
        Assert.Contains(session.State.Skills!, item => item.Id == "local:database-instructions" && item.ItemType == "skill");
        fixture.Requests.Clear();
        session.Command(new("install-instruction", SkillId: instruction.Id)); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(4, session.State.Results.Count);
        Assert.All(session.State.Results, result => Assert.Equal("installed", result.Outcome));
        Assert.DoesNotContain(fixture.Requests, path => path.EndsWith("/commits/main", StringComparison.Ordinal));
        string[] detectedIds = ["codex", "claude", "copilot", "opencode"];
        foreach (var id in detectedIds)
        {
            var text = await File.ReadAllTextAsync(HubInstructionInstaller.Destination(fixture.Adapter(id)));
            Assert.Contains("Check out before editing.", text);
            Assert.DoesNotContain("description:", text);
        }
        var installed = Assert.Single(session.State.Skills!, item => item.Id == instruction.Id).Occurrences;
        Assert.Equal(detectedIds, installed.Select(copy => copy.ToolId));
        Assert.Equal(codexOverride, installed[0].Path);
        Assert.All(installed, copy => Assert.Equal(HubInstructionInstaller.Destination(fixture.Adapter(copy.ToolId)), copy.Path));

        File.Delete(HubInstructionInstaller.Destination(claude));
        session.Command(new("check")); await session.CurrentOperation;
        Assert.DoesNotContain(Assert.Single(session.State.Skills!, item => item.Id == instruction.Id).Occurrences, copy => copy.ToolId == "claude");
        Assert.Throws<ArgumentException>(() => session.Command(new("install-instruction", SkillId: "example-template")));
        Assert.Throws<ArgumentException>(() => session.Command(new("install-instruction", SkillId: "sample")));
    }

    [Fact]
    public async Task AntigravityIsListedAndItsSkillsAndInstructionsLandInItsOwnLocations()
    {
        using var fixture = new Fixture { IncludeFileItems = true, IncludeOpenCode = true, IncludeAntigravity = true };
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(HarnessAdapter.Ids, session.State.Tools.Select(tool => tool.Id));
        Assert.Equal("Google Antigravity", session.State.Tools.Single(tool => tool.Id == "antigravity").Name);
        Assert.All(session.State.Tools, tool => Assert.True(tool.Detected));

        // Antigravity does not read ~/.agents/skills: it installs into its own folder.
        session.Command(new("install-skill", "antigravity", SkillId: "sample")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal("antigravity", Assert.Single(session.State.Results).Id);
        var own = Path.Combine(fixture.Adapter("antigravity").SkillsRoot, "sample", "SKILL.md");
        Assert.True(File.Exists(own));
        Assert.False(File.Exists(Path.Combine(fixture.Directory, "home", ".agents", "skills", "sample", "SKILL.md")));
        var copy = Assert.Single(Assert.Single(session.State.Skills!, skill => skill.Id == "sample").Occurrences);
        Assert.Equal(("antigravity", own), (copy.ToolId, copy.Path));

        session.Command(new("install-instruction", SkillId: "database-instructions")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(HarnessAdapter.Ids.Length, session.State.Results.Count);
        Assert.All(session.State.Results, result => Assert.Equal("installed", result.Outcome));
        var rules = Path.Combine(fixture.Directory, "home", ".gemini", "GEMINI.md");
        Assert.Equal(rules, HubInstructionInstaller.Destination(fixture.Adapter("antigravity")));
        Assert.Contains("estao-instruction:database-instructions:start", await File.ReadAllTextAsync(rules));
    }

    [Fact]
    public async Task InstructionFailureIsReportedPerToolAndDoesNotHideOtherSuccessfulTargets()
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        var path = HubInstructionInstaller.Destination(fixture.Adapter("codex"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "<!-- estao-instruction:database-instructions:start -->\nMalformed local content\n");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;
        session.Command(new("install-instruction", SkillId: "database-instructions")); await session.CurrentOperation;
        Assert.Equal("failed", Assert.Single(session.State.Results, result => result.Id == "codex").Outcome);
        Assert.Equal(2, session.State.Results.Count(result => result.Outcome == "installed"));
        Assert.Contains("Malformed local content", await File.ReadAllTextAsync(path));
        Assert.False(File.Exists(HubInstructionInstaller.Destination(fixture.Adapter("opencode"))));
    }

    [Fact]
    public async Task InstructionsUpdateExistingBlocksAndUninstallFromAllTools()
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        var codexPath = HubInstructionInstaller.Destination(fixture.Adapter("codex"));
        Directory.CreateDirectory(Path.GetDirectoryName(codexPath)!);
        await File.WriteAllTextAsync(codexPath, "<!-- estao-instruction:database-instructions:start -->\nOld content\n<!-- estao-instruction:database-instructions:end -->\n");
        using var session = fixture.Session();
        session.Command(new("check")); await session.CurrentOperation;

        session.Command(new("install-instruction", SkillId: "database-instructions")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(3, session.State.Results.Count(result => result.Outcome == "installed"));
        var codexText = await File.ReadAllTextAsync(codexPath);
        Assert.DoesNotContain("Old content", codexText);
        Assert.Contains(fixture.InstructionContent.Trim(), codexText);
        Assert.Equal(3, Assert.Single(session.State.Skills!, item => item.Id == "database-instructions").Occurrences.Count);

        session.Command(new("uninstall-instruction", SkillId: "database-instructions")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal(3, session.State.Results.Count(result => result.Outcome == "uninstalled"));
        Assert.Empty(Assert.Single(session.State.Skills!, item => item.Id == "database-instructions").Occurrences);
        foreach (var id in new[] { "codex", "claude", "copilot" })
            Assert.False(File.Exists(HubInstructionInstaller.Destination(fixture.Adapter(id))));
        Assert.Throws<ArgumentException>(() => session.Command(new("uninstall-instruction", SkillId: "database-instructions")));
    }

    [Fact]
    public async Task CatalogFileExportUsesChosenDestinationAndPinnedSnapshotWithoutConfigInstallation()
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        var destination = Path.Combine(fixture.Directory, "exported.json");
        Directory.CreateDirectory(fixture.Directory);
        using var session = fixture.Session(exportDestination: _ => destination);
        session.Command(new("check")); await session.CurrentOperation;
        fixture.Requests.Clear();
        session.Command(new("export-item", SkillId: "example-template")); await session.CurrentOperation;
        Assert.Null(session.State.Error);
        Assert.Equal("{\"sample\":true}", await File.ReadAllTextAsync(destination));
        Assert.DoesNotContain(fixture.Requests, request => request.EndsWith("/commits/main", StringComparison.Ordinal));
        Assert.False(Directory.Exists(fixture.Adapter("codex").SkillsRoot));
        Assert.Throws<ArgumentException>(() => session.Command(new("export-item", SkillId: "sample")));
    }

    [Fact]
    public async Task CancelledSaveDialogDoesNotDownloadOrWriteCatalogFiles()
    {
        using var fixture = new Fixture { IncludeFileItems = true };
        using var session = fixture.Session(exportDestination: _ => null);
        session.Command(new("check")); await session.CurrentOperation;
        fixture.Requests.Clear();
        session.Command(new("export-item", SkillId: "database-instructions"));
        Assert.False(session.State.Busy);
        Assert.Empty(fixture.Requests);
    }

    [Fact]
    public async Task MissingToolsCannotBePreparedAndCancellationAllowsAnotherOperation()
    {
        using var fixture = new Fixture();
        using var session = fixture.Session();
        session.Command(new("review", "opencode")); await session.CurrentOperation;
        Assert.Null(session.State.Review);
        Assert.Contains("No selected tool", session.State.Error);
        fixture.BlockReads = true;
        session.Command(new("review", "codex"));
        Assert.True(session.State.Busy);
        Assert.Throws<InvalidOperationException>(() => session.Command(new("review", "claude")));
        session.Command(new("cancel")); await session.CurrentOperation;
        Assert.False(session.State.Busy);
        Assert.Null(session.State.Review);
        fixture.BlockReads = false;
        session.Command(new("review", "codex")); await session.CurrentOperation;
        Assert.NotNull(session.State.Review);
    }

    private sealed class Fixture : IDisposable
    {
        public const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        public static readonly byte[] ExtraPayload = Encoding.UTF8.GetBytes("Fixture payload.");
        private const string Tree = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        public string Directory { get; } = Path.Combine(Path.GetTempPath(), "estao-hub-session-" + Guid.NewGuid().ToString("N"));
        public List<string> Requests { get; } = [];
        public bool DenyAccess { get; set; }
        public bool BlockReads { get; set; }
        public Func<HttpRequestMessage, CancellationToken, Task>? BeforeRead { get; set; }
        public bool FailTree { get; set; }
        public string? UnavailableBlob { get; set; }
        public string? TruncatedBlob { get; set; }
        public bool IncludeExtraSkills { get; set; }
        public bool IncludeExtraPayload { get; set; }
        public bool IncludeOpenCode { get; set; }
        // Antigravity is only detected when a test opts in, so older scenarios keep their four tools.
        public bool IncludeAntigravity { get; set; }
        public bool IncludeFileItems { get; set; }
        public bool IncludeMcp { get; set; }
        public string McpSource => Path.Combine(Directory, "packages", "utility");
        public string InstructionContent { get; set; } = "Project database guidance. Never execute.";
        public bool LocalizedSkill { get; set; }
        public bool OmitManifest { get; set; }
        public bool InvalidManifest { get; set; }
        public string SampleId { get; set; } = "sample";
        public HarnessAdapter Adapter(string id) => new(id, Path.Combine(Directory, "home"), _ => null);
        public HarnessHubSession Session(string token = "fake-test-token", Func<CancellationToken, Task<IReadOnlyList<string>>>? candidates = null,
            Func<HubSkill, string?>? exportDestination = null, Func<CancellationToken, Task<string>>? bundledKeyReader = null, Func<string, bool>? detect = null) => new(Path.Combine(Directory, "config.json"),
            new HttpClient(new Handler(this)), detect ?? (id => (IncludeOpenCode || id != "opencode") && (IncludeAntigravity || id != "antigravity")), Adapter,
            candidates ?? (_ => Task.FromResult<IReadOnlyList<string>>([token])), exportDestination, bundledKeyReader);

        private HttpResponseMessage Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (Requests) Requests.Add(path);
            if (DenyAccess) return new(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
            if (path.EndsWith("/installation", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"id\":42}") };
            if (path == "/app/installations/42/access_tokens")
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                {
                    token = "installation-test-token", expires_at = DateTimeOffset.UtcNow.AddHours(1)
                })) };
            if (FailTree && path.Contains("/git/trees/", StringComparison.Ordinal)) return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            if (UnavailableBlob is { } sha && path.EndsWith("/git/blobs/" + sha, StringComparison.Ordinal))
                return new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            if (TruncatedBlob is { } truncated && path.EndsWith("/git/blobs/" + truncated, StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new StreamContent(new InterruptedResponseStream()) };
            var skill = Encoding.UTF8.GetBytes("---\nname: sample\ndescription: Shared test skill\n" +
                (LocalizedSkill ? "descriptions:\n  es: Skill de prueba\n  fr: Compétence de test\n" : "") + "---\nFixture, never execute.\n");
            var skills = new List<HubSkillEntry> { new() { Id = SampleId, Path = "skills/sample", Categories = "core", Dependencies = IncludeExtraSkills ? ["base"] : [] } };
            var instructions = new List<HubInstructionEntry>();
            var files = new List<HubFileEntry>();
            var extras = new Dictionary<string, byte[]>();
            if (IncludeExtraPayload) extras["skills/sample/example.txt"] = ExtraPayload;
            if (IncludeExtraSkills)
            {
                foreach (var id in new[] { "base", "unrelated" })
                {
                    extras["skills/" + id + "/SKILL.md"] = Encoding.UTF8.GetBytes($"---\nname: {id}\ndescription: Test skill\n---\n");
                    skills.Add(new() { Id = id, Path = "skills/" + id, Categories = "core" });
                }
            }
            if (IncludeFileItems)
            {
                extras["instructions/database.md"] = Encoding.UTF8.GetBytes(InstructionContent);
                extras["templates/example.json"] = Encoding.UTF8.GetBytes("{\"sample\":true}");
                instructions.Add(new() { Id = "database-instructions", Path = "instructions/database.md", Categories = "core" });
                files.Add(new() { Id = "example-template", Path = "templates/example.json", Categories = "core" });
            }
            var mcps = new List<HubMcpEntry>();
            if (IncludeMcp)
                mcps.Add(new() { Id = "utility", Path = McpSource, Categories = "core", Description = "Test package" });
            extras["skills/sample/SKILL.md"] = skill;
            if (!OmitManifest)
                extras["hub-manifest.json"] = InvalidManifest ? Encoding.UTF8.GetBytes("{invalid-json") :
                    JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        schemaVersion = 2, defaultLanguage = "en",
                        categories = new Dictionary<string, Dictionary<string, string>> { ["core"] = new() { ["en"] = "Core", ["es"] = "General" } },
                        skills, instructions, files, mcps
                    }, InstallerJson.Options);
            var entries = extras.Select(pair => new { path = pair.Key, sha = InstallerPaths.GitBlob(pair.Value), size = pair.Value.Length, mode = "100644", type = "blob" }).ToArray();
            var blob = extras.Values.FirstOrDefault(bytes => path.EndsWith("/" + InstallerPaths.GitBlob(bytes), StringComparison.Ordinal));
            object body = path.Contains("/contents/", StringComparison.Ordinal) ? Array.Empty<object>()
                : path.Contains("/commits/", StringComparison.Ordinal) ? new { sha = Commit, commit = new { tree = new { sha = Tree } } }
                : path.Contains("/git/trees/", StringComparison.Ordinal) ? new { truncated = false, tree = entries }
                : blob is not null ? new { encoding = "base64", content = Convert.ToBase64String(blob) }
                : new { full_name = GitHubRepositorySource.Repository };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
        public void Dispose() { if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true); }
        private sealed class InterruptedResponseStream() : MemoryStream(Encoding.UTF8.GetBytes("{"))
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                Position < Length ? base.ReadAsync(buffer, cancellationToken) :
                ValueTask.FromException<int>(new HttpIOException(HttpRequestError.ResponseEnded, "Fixture connection closed mid-body."));
        }

        private sealed class Handler(Fixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (fixture.BlockReads) await Task.Delay(Timeout.Infinite, ct);
                if (fixture.BeforeRead is { } beforeRead) await beforeRead(request, ct);
                ct.ThrowIfCancellationRequested();
                return fixture.Respond(request);
            }
        }
    }
}

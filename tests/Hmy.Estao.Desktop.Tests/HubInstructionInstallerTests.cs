using System.Text;
using Hmy.Estao.Core.Harnesses.Installer;
using Hmy.Estao.Desktop.HarnessHub;

namespace Hmy.Estao.Desktop.Tests;

public sealed class HubInstructionInstallerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "estao-instructions-" + Guid.NewGuid().ToString("N"));
    private HarnessAdapter Adapter(string id) => new(id, Path.Combine(_directory, "home"), _ => null);
    private static byte[] Content(string body = "Check out files before editing.") => Encoding.UTF8.GetBytes(
        "---\nname: tfvc-workspaces\ndescription: Rules for TFVC workspaces.\ndescriptions:\n  es: Reglas TFVC.\n---\n# TFVC\n\n" + body);

    [Theory]
    [InlineData("codex", ".codex", "AGENTS.md")]
    [InlineData("claude", ".claude", "CLAUDE.md")]
    [InlineData("copilot", ".copilot", "copilot-instructions.md")]
    [InlineData("opencode", ".config/opencode", "AGENTS.md")]
    // Antigravity's profile is ~/.gemini/config, but its instructions are the parent's GEMINI.md.
    [InlineData("antigravity", ".gemini", "GEMINI.md")]
    public async Task InstallsInNativePersonalInstructionFilesAndStripsMetadata(string id, string profile, string filename)
    {
        var adapter = Adapter(id);
        var expected = Path.Combine(_directory, "home", profile.Replace('/', Path.DirectorySeparatorChar), filename);
        Assert.Equal(expected, HubInstructionInstaller.Destination(adapter));
        await HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content(), Path.Combine(_directory, "data"), default);
        var installed = await File.ReadAllTextAsync(expected);
        Assert.Contains("# TFVC", installed);
        Assert.Contains("Check out files before editing.", installed);
        Assert.DoesNotContain("description:", installed);
        Assert.DoesNotContain("name:", installed);
        Assert.False(Directory.Exists(adapter.SkillsRoot));
    }

    [Fact]
    public async Task AppendsUpdatesInPlaceAndKeepsExactBackups()
    {
        var adapter = Adapter("claude");
        var destination = HubInstructionInstaller.Destination(adapter);
        Directory.CreateDirectory(adapter.Profile);
        var original = Encoding.UTF8.GetBytes("# Personal rules\r\nKeep these rules.\r\n");
        await File.WriteAllBytesAsync(destination, original);
        var data = Path.Combine(_directory, "data");
        await HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content(), data, default);
        Assert.StartsWith(Encoding.UTF8.GetString(original), await File.ReadAllTextAsync(destination));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(data, "instruction-backups"), "*.md", SearchOption.AllDirectories));
        Assert.Equal(original, await File.ReadAllBytesAsync(backup));
        var once = await File.ReadAllBytesAsync(destination);
        await HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content(), data, default);
        Assert.Equal(once, await File.ReadAllBytesAsync(destination));
        Assert.Single(Directory.GetFiles(Path.Combine(data, "instruction-backups"), "*.md", SearchOption.AllDirectories));

        await HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content("Changed guidance"), data, default);
        var updatedText = await File.ReadAllTextAsync(destination);
        Assert.StartsWith(Encoding.UTF8.GetString(original), updatedText);
        Assert.Contains("Changed guidance", updatedText);
        Assert.DoesNotContain("Check out files before editing.", updatedText);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(data, "instruction-backups"), "*.md", SearchOption.AllDirectories).Length);

        await File.WriteAllTextAsync(destination, "<!-- estao-instruction:global-instructions:start -->\nMalformed without end\n");
        await Assert.ThrowsAsync<IOException>(() => HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content("Changed guidance"), data, default));
    }

    [Fact]
    public async Task UninstallRemovesBlockPreservingOtherContentAndDeletesEmptyFiles()
    {
        var data = Path.Combine(_directory, "data");
        var claude = Adapter("claude");
        var claudePath = HubInstructionInstaller.Destination(claude);
        Directory.CreateDirectory(claude.Profile);
        var original = "# Personal rules\r\nKeep these rules.\r\n";
        await File.WriteAllTextAsync(claudePath, original);
        await HubInstructionInstaller.InstallAsync(claude, "first", Content("First guidance"), data, default);
        await HubInstructionInstaller.InstallAsync(claude, "second", Content("Second guidance"), data, default);

        Assert.True(await HubInstructionInstaller.UninstallAsync(claude, "first", data, default));
        var afterFirst = await File.ReadAllTextAsync(claudePath);
        Assert.StartsWith(original, afterFirst);
        Assert.DoesNotContain("First guidance", afterFirst);
        Assert.Contains("Second guidance", afterFirst);

        Assert.True(await HubInstructionInstaller.UninstallAsync(claude, "second", data, default));
        Assert.Equal(original, await File.ReadAllTextAsync(claudePath));
        Assert.False(await HubInstructionInstaller.UninstallAsync(claude, "second", data, default));

        var copilot = Adapter("copilot");
        var copilotPath = HubInstructionInstaller.Destination(copilot);
        await HubInstructionInstaller.InstallAsync(copilot, "only-block", Content("Only guidance"), data, default);
        Assert.True(File.Exists(copilotPath));
        Assert.True(await HubInstructionInstaller.UninstallAsync(copilot, "only-block", data, default));
        Assert.False(File.Exists(copilotPath));

        var codex = Adapter("codex");
        var codexBase = Path.Combine(codex.Profile, "AGENTS.md");
        var codexOverride = Path.Combine(codex.Profile, "AGENTS.override.md");
        await HubInstructionInstaller.InstallAsync(codex, "shared-id", Content("Base guidance"), data, default);
        await File.WriteAllTextAsync(codexOverride, "Override rules\n");
        await HubInstructionInstaller.InstallAsync(codex, "shared-id", Content("Override guidance"), data, default);
        Assert.True(await HubInstructionInstaller.UninstallAsync(codex, "shared-id", data, default));
        Assert.False(File.Exists(codexBase));
        Assert.Equal("Override rules\n", await File.ReadAllTextAsync(codexOverride));
    }

    [Fact]
    public async Task CodexUsesActiveOverrideAndLeavesInactiveBaseAlone()
    {
        var adapter = Adapter("codex");
        Directory.CreateDirectory(adapter.Profile);
        var path = Path.Combine(adapter.Profile, "AGENTS.override.md");
        await File.WriteAllTextAsync(path, "Active override");
        await File.WriteAllTextAsync(Path.Combine(adapter.Profile, "AGENTS.md"), "Inactive base");
        await HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Content(), Path.Combine(_directory, "data"), default);
        Assert.StartsWith("Active override", await File.ReadAllTextAsync(path));
        Assert.Contains("# TFVC", await File.ReadAllTextAsync(path));
        Assert.Equal("Inactive base", await File.ReadAllTextAsync(Path.Combine(adapter.Profile, "AGENTS.md")));
    }

    [Fact]
    public async Task RejectsEmptyBodyAndInvalidTextWithoutWriting()
    {
        var adapter = Adapter("claude");
        var data = Path.Combine(_directory, "data");
        await Assert.ThrowsAsync<InvalidDataException>(() => HubInstructionInstaller.InstallAsync(adapter, "global-instructions", Encoding.UTF8.GetBytes("---\nname: empty\n---\n"), data, default));
        await Assert.ThrowsAsync<DecoderFallbackException>(() => HubInstructionInstaller.InstallAsync(adapter, "global-instructions", [0xff], data, default));
        Assert.False(File.Exists(HubInstructionInstaller.Destination(adapter)));
    }

    [Fact]
    public void DescriptionAndTranslationsComeFromOptionalFrontmatter()
    {
        var document = InstructionDocument.Read(Content());
        Assert.Equal("Rules for TFVC workspaces.", document.Metadata!.Description);
        Assert.Equal("Reglas TFVC.", document.Metadata.Descriptions["es"]);
        Assert.StartsWith("# TFVC", document.Body);
        Assert.Null(InstructionDocument.Read(Encoding.UTF8.GetBytes("Plain markdown")).Metadata);
        Assert.Equal("Plain markdown", InstructionDocument.Read(Encoding.UTF8.GetBytes("Plain markdown")).Body);
        Assert.NotNull(InstructionDocument.Read(Encoding.UTF8.GetPreamble().Concat(Content()).ToArray()).Metadata);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}

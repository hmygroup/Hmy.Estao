using Hmy.Estao.Core.Harnesses.Installer;
using Hmy.Estao.Desktop.HarnessHub;

namespace Hmy.Estao.Desktop.Tests;

public sealed class HubToolInventoryTests : IDisposable
{
    private readonly string _home = Path.Combine(Path.GetTempPath(), "estao-inventory-" + Guid.NewGuid().ToString("N"));
    private HarnessAdapter Adapter(string id) => new(id, _home, _ => null);
    private static HubSkill Item(string id, string type) => new(id, id, "Utility", true, false, [], [],
        @"\\server\share\folder", Curated: true, ItemType: type);

    [Fact]
    public async Task McpUsesNativeConfigurationsAndRetainsUnlistedServers()
    {
        var codex = Adapter("codex");
        Directory.CreateDirectory(codex.Profile);
        await File.WriteAllTextAsync(codex.McpPath, "[mcp_servers.database]\ncommand = 'db'\n");
        var claude = Adapter("claude");
        await File.WriteAllTextAsync(claude.McpPath, """{"mcpServers":{"extra":{"command":"db","env":{"TOKEN":"secret"}}}}""");
        var result = await HubToolInventory.ScanAsync(["codex", "claude"], Adapter, [Item("database", "mcp")]);
        Assert.Equal("codex", Assert.Single(result.Single(item => item.Id == "database").Occurrences).ToolId);
        Assert.Equal("claude", Assert.Single(result.Single(item => item.Name == "extra").Occurrences).ToolId);
        Assert.Equal("extra", result.Single(item => item.Id == "mcp:extra").CommandName);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task CliExecutableIsSharedAcrossDetectedToolsAndNeverExecuted()
    {
        var result = await HubToolInventory.ScanAsync(["codex", "claude"], Adapter,
            [Item("utility", "cli"), Item("missing", "cli")], findExecutable: name => name == "utility" ? @"C:\bin\utility.cmd" : null);
        Assert.Equal("global", Assert.Single(result.Single(item => item.Id == "utility").Occurrences).ToolId);
        Assert.All(result.Single(item => item.Id == "utility").Occurrences, copy => Assert.True(copy.Shared));
        Assert.Empty(result.Single(item => item.Id == "missing").Occurrences);
    }

    [Fact]
    public async Task CliSuffixResolvesCommandEvenWithoutAnyHarnessInstalled()
    {
        var result = await HubToolInventory.ScanAsync([], Adapter, [Item("tengu-cli", "cli")],
            findExecutable: name => name == "tengu" ? @"C:\bin\tengu.exe" : null);
        var item = Assert.Single(result);
        Assert.Equal("tengu", item.CommandName);
        Assert.Equal("global", Assert.Single(item.Occurrences).ToolId);
        Assert.True(item.Installable);
        Assert.Empty(item.CompatibleTools);
    }

    [Fact]
    public async Task JsoncAndCopilotReuseNativeMcpReader()
    {
        foreach (var id in new[] { "opencode", "copilot" })
        {
            var adapter = Adapter(id);
            Directory.CreateDirectory(adapter.Profile);
            var json = id == "opencode"
                ? """{/* comment */ "mcp":{"servers":{"database":{"type":"local","command":["db"],},},},}"""
                : """{"mcpServers":{"database":{"command":"db"}}}""";
            await File.WriteAllTextAsync(adapter.McpPath, json);
        }
        var result = await HubToolInventory.ScanAsync(["opencode", "copilot"], Adapter, [Item("database", "mcp")]);
        Assert.Equal(2, Assert.Single(result).Occurrences.Count);
        Assert.All(Assert.Single(result).Occurrences, copy => Assert.Null(copy.Error));
    }

    [Fact]
    public async Task AntigravityReadsItsDedicatedMcpFile()
    {
        var antigravity = Adapter("antigravity");
        Directory.CreateDirectory(antigravity.Profile);
        await File.WriteAllTextAsync(antigravity.McpPath, """{"mcpServers":{"database":{"command":"db"},"off":{"serverUrl":"https://example.test","disabled":true}}}""");
        Assert.Equal(["database", "off"], (await antigravity.ReadMcpServerNamesAsync()).Order());
        var result = await HubToolInventory.ScanAsync(["antigravity"], Adapter, [Item("database", "mcp")]);
        Assert.Equal("antigravity", Assert.Single(result.Single(item => item.Id == "database").Occurrences).ToolId);
    }

    [Fact]
    public async Task MalformedConfigurationIsUnknownRatherThanMissing()
    {
        var adapter = Adapter("opencode");
        Directory.CreateDirectory(adapter.Profile);
        await File.WriteAllTextAsync(adapter.McpPath, "{invalid");
        var result = await HubToolInventory.ScanAsync(["opencode"], Adapter, [Item("database", "mcp")]);
        var copy = Assert.Single(Assert.Single(result).Occurrences);
        Assert.NotNull(copy.Error);
        Assert.Empty(copy.Path);
    }

    [Fact]
    public async Task InstructionsRequireCompleteTaggedBlocksAndScanIndependentlyOfMcp()
    {
        var codex = Adapter("codex");
        Directory.CreateDirectory(codex.Profile);
        await File.WriteAllTextAsync(codex.McpPath, "[broken");
        var path = HubInstructionInstaller.Destination(codex);
        var text = """
            <!-- estao-instruction:database:start -->
            Personal guidance.
            <!-- estao-instruction:database:end -->

            <!-- estao-instruction:editor:start -->
            More guidance.
            <!-- estao-instruction:editor:end -->

            <!-- estao-instruction:incomplete:start -->
            Unclosed guidance.
            <!-- estao-instruction:unrelated:end -->
            """;
        await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\r\n"), System.Text.Encoding.UTF8);

        var claude = Adapter("claude");
        Directory.CreateDirectory(claude.Profile);
        await File.WriteAllBytesAsync(HubInstructionInstaller.Destination(claude), [0xff]);
        await File.WriteAllTextAsync(claude.McpPath, """{"mcpServers":{"database":{"command":"db"}}}""");
        var result = await HubToolInventory.ScanAsync(["codex", "claude"], Adapter,
            [Item("database", "instruction"), Item("editor", "instruction"), Item("incomplete", "instruction"), Item("database", "mcp")]);

        foreach (var item in result.Where(item => item.ItemType == "instruction"))
        {
            var error = Assert.Single(item.Occurrences, copy => copy.ToolId == "claude");
            Assert.Empty(error.Path);
            Assert.NotNull(error.Error);
            if (item.Id == "incomplete")
                Assert.DoesNotContain(item.Occurrences, copy => copy.ToolId == "codex");
            else
                Assert.Equal(new HubSkillOccurrence("codex", path, false, null), Assert.Single(item.Occurrences, copy => copy.ToolId == "codex"));
        }
        var mcp = Assert.Single(result, item => item.ItemType == "mcp");
        Assert.Equal(claude.McpPath, Assert.Single(mcp.Occurrences, copy => copy.ToolId == "claude").Path);
        Assert.DoesNotContain("Personal guidance.", System.Text.Json.JsonSerializer.Serialize(result));
    }

    public void Dispose()
    {
        if (Directory.Exists(_home)) Directory.Delete(_home, true);
    }
}

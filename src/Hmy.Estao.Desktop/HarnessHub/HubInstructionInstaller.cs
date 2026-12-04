using System.Text;
using Hmy.Estao.Core.Harnesses.Installer;
using Hmy.Estao.Core.Models;

namespace Hmy.Estao.Desktop.HarnessHub;

internal static class HubInstructionInstaller
{
    private const string BlockPrefix = "<!-- estao-instruction:";
    private const string StartSuffix = ":start -->";
    private const string EndSuffix = ":end -->";

    public static string Destination(HarnessAdapter adapter) => adapter.Id switch
    {
        "codex" => Path.Combine(adapter.Profile, File.Exists(Path.Combine(adapter.Profile, "AGENTS.override.md")) &&
            new FileInfo(Path.Combine(adapter.Profile, "AGENTS.override.md")).Length > 0 ? "AGENTS.override.md" : "AGENTS.md"),
        "claude" => Path.Combine(adapter.Profile, "CLAUDE.md"),
        "copilot" => Path.Combine(adapter.Profile, "copilot-instructions.md"),
        "opencode" => Path.Combine(adapter.Profile, "AGENTS.md"),
        // Antigravity's profile is ~/.gemini/config, but its personal rules live in ~/.gemini/GEMINI.md.
        "antigravity" => Path.Combine(Path.GetDirectoryName(adapter.Profile)!, "GEMINI.md"),
        _ => throw new ArgumentException("Unknown instruction target.")
    };

    private static IReadOnlyList<string> Destinations(HarnessAdapter adapter) => adapter.Id switch
    {
        "codex" => [Path.Combine(adapter.Profile, "AGENTS.override.md"), Path.Combine(adapter.Profile, "AGENTS.md")],
        _ => [Destination(adapter)]
    };

    internal static async Task<IReadOnlyCollection<string>> ReadInstalledIdsAsync(string path, CancellationToken ct)
    {
        InstallerPaths.CheckLocal(path);
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        await using var file = stream;
        if (file.Length > 16 * 1024 * 1024)
            throw new IOException("Instruction file exceeds the safe read limit.");

        using var reader = new StreamReader(file, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string? openId = null;
        var hasBody = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith(BlockPrefix, StringComparison.Ordinal))
            {
                var marker = line.AsSpan(BlockPrefix.Length);
                if (hasBody && openId is not null && marker.EndsWith(EndSuffix, StringComparison.Ordinal) &&
                    marker[..^EndSuffix.Length].SequenceEqual(openId))
                    ids.Add(openId);
                openId = marker.EndsWith(StartSuffix, StringComparison.Ordinal) ? marker[..^StartSuffix.Length].ToString() : null;
                hasBody = false;
            }
            else if (openId is not null && !string.IsNullOrWhiteSpace(line))
            {
                hasBody = true;
            }
        }
        return ids;
    }

    public static async Task InstallAsync(HarnessAdapter adapter, string id, byte[] content, string dataDirectory, CancellationToken ct)
    {
        InstallerPaths.Relative(id);
        if (id.Contains('/')) throw new InvalidDataException("Invalid instruction identity.");
        var body = InstructionDocument.Read(content).Body.Trim();
        if (string.IsNullOrWhiteSpace(body) || body.Contains(BlockPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("Invalid or empty instruction body.");
        // Coordinate with the skill installer's writes and recovery in other Hub windows.
        var lockDirectory = Path.Combine(dataDirectory, "harness-installer");
        InstallerPaths.EnsurePrivateDirectory(lockDirectory);
        using var gate = new FileStream(InstallerPaths.Within(lockDirectory, "installer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (await new HarnessInstallationService(dataDirectory).GetInstallationStatusAsync(adapter) == HubOperationState.RecoveryRequired)
            throw new InvalidOperationException("Recover the interrupted installation first.").WithUserMessage("hub.recovery_required");
        var destination = Destination(adapter);
        var beforeHash = InstallerPaths.FileHash(destination);
        var before = beforeHash is null ? [] : await File.ReadAllBytesAsync(destination, ct);
        if (beforeHash is not null && InstallerPaths.Hash(before) != beforeHash)
            throw new IOException("Instructions changed while reading.").WithUserMessage("hub.review_changed");
        var existing = new UTF8Encoding(false, true).GetString(before);
        var start = BlockPrefix + id + StartSuffix;
        var end = BlockPrefix + id + EndSuffix;
        var block = start + "\n" + body + "\n" + end;
        string updated;
        if (existing.Contains(start, StringComparison.Ordinal) || existing.Contains(end, StringComparison.Ordinal))
        {
            if (!TryFindBlock(existing, start, end, out var startIndex, out var endIndex))
                throw new IOException("An instruction block with this ID is malformed. Existing instructions were preserved.")
                    .WithUserMessage("hub.instruction_conflict");
            var existingBlock = existing[startIndex..endIndex];
            if (existingBlock.Replace("\r\n", "\n", StringComparison.Ordinal) == block) return;
            updated = existing[..startIndex] + block + existing[endIndex..];
        }
        else
        {
            var separator = existing.Length == 0 || existing.EndsWith("\n\n", StringComparison.Ordinal) ? "" : existing.EndsWith('\n') ? "\n" : "\n\n";
            updated = existing + separator + block + "\n";
        }
        var after = Encoding.UTF8.GetBytes(updated);
        if (beforeHash is not null)
        {
            var backup = Path.Combine(dataDirectory, "instruction-backups", Guid.NewGuid().ToString("N"));
            InstallerPaths.EnsurePrivateDirectory(backup);
            await File.WriteAllBytesAsync(Path.Combine(backup, adapter.Id + ".md"), before, ct);
        }
        InstallerPaths.CheckLocal(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        await HubFileExporter.WriteAsync(destination, after, beforeHash, ct);
    }

    public static async Task<bool> UninstallAsync(HarnessAdapter adapter, string id, string dataDirectory, CancellationToken ct)
    {
        InstallerPaths.Relative(id);
        if (id.Contains('/')) throw new InvalidDataException("Invalid instruction identity.");
        // Coordinate with the skill installer's writes and recovery in other Hub windows.
        var lockDirectory = Path.Combine(dataDirectory, "harness-installer");
        InstallerPaths.EnsurePrivateDirectory(lockDirectory);
        using var gate = new FileStream(InstallerPaths.Within(lockDirectory, "installer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (await new HarnessInstallationService(dataDirectory).GetInstallationStatusAsync(adapter) == HubOperationState.RecoveryRequired)
            throw new InvalidOperationException("Recover the interrupted installation first.").WithUserMessage("hub.recovery_required");

        var start = BlockPrefix + id + StartSuffix;
        var end = BlockPrefix + id + EndSuffix;
        var removed = false;
        foreach (var path in Destinations(adapter))
        {
            ct.ThrowIfCancellationRequested();
            var beforeHash = InstallerPaths.FileHash(path);
            if (beforeHash is null) continue;
            var before = await File.ReadAllBytesAsync(path, ct);
            if (InstallerPaths.Hash(before) != beforeHash)
                throw new IOException("Instructions changed while reading.").WithUserMessage("hub.review_changed");
            var existing = new UTF8Encoding(false, true).GetString(before);
            if (!existing.Contains(start, StringComparison.Ordinal) && !existing.Contains(end, StringComparison.Ordinal))
                continue;
            if (!TryFindBlock(existing, start, end, out var startIndex, out var endIndex))
                throw new IOException("An instruction block with this ID is malformed. Existing instructions were preserved.")
                    .WithUserMessage("hub.instruction_conflict");
            var updated = RemoveBlock(existing, startIndex, endIndex);
            var backup = Path.Combine(dataDirectory, "instruction-backups", Guid.NewGuid().ToString("N"));
            InstallerPaths.EnsurePrivateDirectory(backup);
            await File.WriteAllBytesAsync(Path.Combine(backup, adapter.Id + ".md"), before, ct);
            InstallerPaths.CheckLocal(path);
            if (updated.Length == 0)
            {
                if (InstallerPaths.FileHash(path) != beforeHash)
                    throw new IOException("Instructions changed while reading.").WithUserMessage("hub.review_changed");
                File.Delete(path);
            }
            else
            {
                await HubFileExporter.WriteAsync(path, Encoding.UTF8.GetBytes(updated), beforeHash, ct);
            }
            removed = true;
        }
        return removed;
    }

    private static bool TryFindBlock(string text, string start, string end, out int startIndex, out int endExclusive)
    {
        startIndex = text.IndexOf(start, StringComparison.Ordinal);
        var endIndex = text.IndexOf(end, StringComparison.Ordinal);
        endExclusive = endIndex + end.Length;
        return startIndex >= 0 &&
            endIndex >= startIndex + start.Length &&
            text.IndexOf(start, startIndex + start.Length, StringComparison.Ordinal) < 0 &&
            text.IndexOf(end, endExclusive, StringComparison.Ordinal) < 0;
    }

    private static string RemoveBlock(string text, int startIndex, int endExclusive)
    {
        var before = text[..startIndex];
        var after = text[endExclusive..];
        var hasBefore = !string.IsNullOrWhiteSpace(before.TrimStart('\uFEFF'));
        var hasAfter = !string.IsNullOrWhiteSpace(after);
        if (!hasBefore && !hasAfter) return "";
        if (!hasBefore) return (before.StartsWith('\uFEFF') ? "\uFEFF" : "") + after.TrimStart('\r', '\n');
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (!hasAfter) return before.TrimEnd('\r', '\n') + newline;
        return before.TrimEnd('\r', '\n') + newline + newline + after.TrimStart('\r', '\n');
    }
}

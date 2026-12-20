using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Lasteast.Core.Boot;
using Lasteast.Core.Logging;
using Lasteast.Core.Models;
using Lasteast.Core.Operations;
using Lasteast.Storage.Windows.Detection;
using Lasteast.Storage.Windows.Operations;

namespace Lasteast.IntegrationTests;

/// <summary>Phase 8 on the runner: read the real BCD store, and restore a partition table from the engine's own automatic backup.</summary>
[SupportedOSPlatform("windows")]
public static class BootToolsIntegrationTests
{
    [Test]
    public static async Task Bcd_store_of_the_runner_is_parsed_read_only()
    {
        var entries = await new WindowsBootTools().EnumerateBcdAsync();
        Assert.True(entries.Count >= 2, $"{entries.Count} entries");
        Assert.True(entries.Any(e => e.Identifier == "{bootmgr}" || e.Get("path")?.Contains("bootmgfw", StringComparison.OrdinalIgnoreCase) == true || e.Get("path")?.Contains("bootmgr", StringComparison.OrdinalIgnoreCase) == true), "boot manager entry");
        Assert.True(entries.Any(e => e.Get("path")?.Contains("winload", StringComparison.OrdinalIgnoreCase) == true), "Windows loader entry");
    }

    [Test]
    public static async Task Partition_deleted_through_the_engine_comes_back_from_its_automatic_table_backup()
    {
        using var vd = await VirtualDisk.CreateAsync(2110, "convert gpt", "create partition primary size=200", "format fs=ntfs quick label=LE-TB1",
            "create partition primary size=200", "format fs=ntfs quick label=LE-TB2");
        var dir = Path.Combine(Path.GetTempPath(), "lasteast-itest", "tb-" + Guid.NewGuid().ToString("N"));
        var log = new FileLog(Path.Combine(dir, "logs"));
        var priv = new WindowsPrivilegeService();
        var provider = new WindowsStorageInventoryProvider(log, priv);
        var engine = new GuardedExecutionEngine(provider, new WindowsOperationExecutor(provider, log, Path.Combine(dir, "journal")),
            new PartitionTableBackupService(Path.Combine(dir, "backups")), priv, new JsonlOperationHistory(Path.Combine(dir, "h.jsonl")), log);

        var disk = await vd.ReadAsync();
        var second = disk.Partitions.Single(p => p.Volume?.Label == "LE-TB2");
        var del = await engine.ExecuteAsync(new DiskOperation[] { new DeletePartitionOp(vd.Number, second.OffsetBytes) }, await provider.GetInventoryAsync(), new ExecutionPolicy(false), "APPLY");
        Assert.True(del.Succeeded, $"{del.FailureKey} {del.FailureDetail}");
        Assert.True((await vd.ReadAsync()).Partitions.All(p => p.OffsetBytes != second.OffsetBytes), "deleted");

        var b = TableBackups.Load(del.Backups[0].Folder);
        Assert.True(b.Partitions.Contains((second.OffsetBytes, second.SizeBytes)), "backup has the deleted partition");
        var op = new RestoreTableOp(vd.Number, b.Folder, b.DiskSize, b.Serial, b.Model, b.Style, b.Partitions, b.Created);
        var r = await engine.ExecuteAsync(new DiskOperation[] { op }, await provider.GetInventoryAsync(), new ExecutionPolicy(false), "APPLY");
        Assert.True(r.Succeeded, $"{r.FailureKey} {r.FailureDetail}");
        Assert.True(r.Backups[0].Folder != b.Folder, "the pre-restore backup gets its own folder");
        Assert.True(TableBackups.Load(b.Folder).Partitions.Count == b.Partitions.Count, "the restored backup was not overwritten");

        for (int i = 0; i < 20; i++)
        {
            var p = (await vd.ReadAsync()).Partitions.FirstOrDefault(x => x.OffsetBytes == second.OffsetBytes);
            if (p?.Volume?.Label == "LE-TB2") return; // the volume (its data was never touched) mounts again
            await Task.Delay(1000);
        }
        throw new AssertionException("restored partition's volume did not come back");
    }

    private static string Bcd(string store, string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), $"/store \"{store}\" {args}")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new AssertionException($"bcdedit {args}: {o}");
        return o;
    }

    /// <summary>
    /// Lasteast Rescue on this PC, on a BCD store file of its own (the runner's boot menu is never touched) and a
    /// virtual disk: files copied and checked, entry added with the right loader, menu wait set and put back, and
    /// removing leaves nothing behind. The image files are stand-ins: no ADK on the runner.
    /// </summary>
    [Test]
    public static async Task Rescue_on_this_pc_is_added_to_and_removed_from_a_boot_store()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var letter = Enumerable.Range('G', 'Z' - 'G' + 1).Select(c => (char)c).Reverse().First(c => !used.Contains(c));
        using var vd = await VirtualDisk.CreateAsync(1519, "convert gpt", "create partition primary size=300", "format fs=ntfs quick label=LE-RPC", $"assign letter={letter}");
        var dir = Path.Combine(Path.GetTempPath(), "lasteast-itest", "rpc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = Path.Combine(dir, "BCD");
        var create = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), $"/createstore \"{store}\"") { UseShellExecute = false, CreateNoWindow = true })!;
        create.WaitForExit();
        Assert.True(File.Exists(store), "test store created");
        Bcd(store, "/create {bootmgr} /d \"Windows Boot Manager\"");
        Bcd(store, "/timeout 30");

        var media = Path.Combine(dir, "media");
        Directory.CreateDirectory(Path.Combine(media, "sources"));
        Directory.CreateDirectory(Path.Combine(media, "boot"));
        var wim = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
        var sdi = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        File.WriteAllBytes(Path.Combine(media, "sources", "boot.wim"), wim);
        File.WriteAllBytes(Path.Combine(media, "boot", "boot.sdi"), sdi);
        var backups = Path.Combine(dir, "bcd-backups");
        var inst = new RescueOnDiskInstaller(null, store, backups);
        var log = new Progress<string>(_ => { });

        await inst.InstallAsync(letter, media, FirmwareKind.Uefi, 5, "Standard", log, CancellationToken.None);
        var st = await inst.StatusAsync();
        Assert.True(st.Installed && st.Entries.Count == 1, $"{st.Entries.Count} entries");
        var e = st.Entries[0];
        Assert.Equal(letter, e.Volume!.Value);
        Assert.True(st.State is { PreviousTimeout: 30, Timeout: 5 }, $"state {st.State}");
        var folder = $"{letter}:\\Lasteast\\Rescue";
        Assert.True(File.ReadAllBytes(Path.Combine(folder, "boot.wim")).AsSpan().SequenceEqual(wim), "boot.wim copied exactly");
        Assert.True(File.ReadAllBytes(Path.Combine(folder, "boot.sdi")).AsSpan().SequenceEqual(sdi), "boot.sdi copied exactly");
        Assert.Equal(Convert.ToHexString(SHA256.HashData(wim)), st.State!.WimSha256);

        var entries = BcdParser.Parse(Bcd(store, "/enum all /v"));
        var loader = entries.Single(x => x.Identifier.Equals(e.Id, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(@"\windows\system32\boot\winload.efi", loader.Get("path"));
        Assert.Equal("Lasteast Rescue", loader.Get("description"));
        Assert.True(string.Equals(loader.Get("winpe"), "Yes", StringComparison.OrdinalIgnoreCase), "winpe");
        var options = entries.Single(x => x.Identifier.Equals(e.OptionsId, StringComparison.OrdinalIgnoreCase));
        Assert.True(options.Get("ramdisksdipath")?.Equals(@"\Lasteast\Rescue\boot.sdi", StringComparison.OrdinalIgnoreCase) == true, "sdi path");
        var mgr = entries.Single(x => x.Identifier == "{9dea862c-5cdd-4e70-acc1-f32b344d4795}");
        Assert.True(mgr.Get("displayorder")?.Contains(e.Id, StringComparison.OrdinalIgnoreCase) == true, "in the menu");
        Assert.Equal(5, RescueOnDisk.MenuTimeout(entries)!.Value);
        Assert.True(Directory.GetFiles(backups).Length == 1, "store backed up before the change");

        // reinstalling replaces it (one entry) and still remembers the user's own 30 s
        await inst.InstallAsync(letter, media, FirmwareKind.Uefi, 10, "Advanced", log, CancellationToken.None);
        st = await inst.StatusAsync();
        Assert.True(st.Entries.Count == 1 && st.State is { PreviousTimeout: 30, Timeout: 10, Level: "Advanced" }, $"after reinstall: {st.Entries.Count} {st.State}");
        Assert.True(BcdParser.Parse(Bcd(store, "/enum all /v")).All(x => !x.Identifier.Equals(e.Id, StringComparison.OrdinalIgnoreCase)), "old entry gone");

        var n = await inst.RemoveAsync(log);
        Assert.Equal(1, n);
        entries = BcdParser.Parse(Bcd(store, "/enum all /v"));
        Assert.Equal(0, RescueOnDisk.Find(entries).Count);
        Assert.Equal(30, RescueOnDisk.MenuTimeout(entries)!.Value);
        Assert.True(entries.All(x => x.Get("ramdisksdipath") is null), "RAM disk options entry removed");
        Assert.True(!Directory.Exists($"{letter}:\\Lasteast"), "files removed");
        Assert.Equal(0, await inst.RemoveAsync(log));
    }
}

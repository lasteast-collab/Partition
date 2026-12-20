using Lasteast.Core.Backup;
using Lasteast.Core.Formatting;
using Lasteast.Core.Localization;
using Lasteast.Core.Models;
using Lasteast.Core.Operations;
using Lasteast.Core.Performance;
using Lasteast.Core.Rescue;
using Lasteast.Storage.Windows.Detection;
using Lasteast.Storage.Windows.Health;
using Lasteast.Storage.Windows.Operations;

/// <summary>
/// Module 39 §2 / §10 — the Lasteast Rescue Boot console. It runs in Windows PE (no desktop UI there), uses the same
/// engine as the app for every change (checks, partition-table backup, verification) and asks for explicit confirmation.
/// </summary>
internal static partial class Cli
{
    private static readonly string[] Penguin =
    {
        @"      .--.     ",
        @"     |o_o |    LASTEAST RESCUE BOOT",
        @"     |:_/ |    Your computer. Your data. Your recovery.",
        @"    //   \ \   ",
        @"   (|     | )  Nothing is changed without your confirmation.",
        @"  /'\_   _/`\  Recovered data is never written to the disk it comes from.",
        @"  \___)=(___/  ",
    };

    private static async Task<int> Rescue()
    {
        foreach (var l in Penguin) Console.WriteLine(l);
        await PrintSystemDisk();
        while (true)
        {
            Console.WriteLine();
            Console.WriteLine("   1  Disk & Partition Manager            7  File Backup");
            Console.WriteLine("   2  Windows Password & Account Recovery 8  Disk Health");
            Console.WriteLine("   3  Windows Boot Repair                 9  Storage Diagnostics (surface scan)");
            Console.WriteLine("   4  Disk Clone                         10  Secure Disk Wipe");
            Console.WriteLine("   5  Partition Recovery                 11  Virtual Disk Tools");
            Console.WriteLine("   6  File Recovery                      12  Exit and Restart");
            Console.WriteLine("   V  Verify this rescue media    C  Command prompt    S  Shut down    0  Leave the menu");
            var choice = Ask("> ").ToUpperInvariant();
            try
            {
                switch (choice)
                {
                    case "1": await DiskManager(); break;
                    case "2": await AccountWizard(); break;
                    case "3": await BootRepairMenu(); break;
                    case "4": await GuidedClone(); break;
                    case "5": await PartitionRecovery(); break;
                    case "6": await FileRecovery(); break;
                    case "7": GuidedBackup(); break;
                    case "8": await DiskHealth(); break;
                    case "9": await SurfaceScan(); break;
                    case "10": await GuidedWipe(); break;
                    case "11": VirtualDiskMenu(); break;
                    case "12": Restart("reboot"); return 0;
                    case "S": Restart("shutdown"); return 0;
                    case "V": VerifyMedia(); break;
                    case "C": System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false })?.WaitForExit(); break;
                    case "0": return 0;
                }
            }
            catch (Exception ex) { Console.WriteLine("  Error: " + ex.Message); }
        }
    }

    private static void Restart(string how)
    {
        // wpeutil exists only in Windows PE; elsewhere use shutdown.exe
        try { System.Diagnostics.Process.Start("wpeutil", how); }
        catch (System.ComponentModel.Win32Exception) { System.Diagnostics.Process.Start("shutdown", how == "reboot" ? "/r /t 0" : "/s /t 0"); }
    }

    /// <summary>§9 "Identify the system disk clearly".</summary>
    private static async Task PrintSystemDisk()
    {
        try
        {
            var inv = await Inv();
            var wins = new WindowsInstallationProbe().Scan(inv);
            foreach (var w in wins)
            {
                Console.WriteLine($"  Installed: {w.FamilyName} on {w.Root} (disk {w.DiskNumber}){(w.State != InstallState.Ok ? "  [" + w.State + "]" : "")}");
                if (Hibernated(w.Root))
                {
                    Console.WriteLine($"  !! Windows on {w.Root} was hibernated or shut down with Fast Startup. Its disks are not cleanly closed:");
                    Console.WriteLine("     changing them now can lose data. Exit (12), start Windows, and use Restart (not Shut down) to come back here.");
                }
            }
            if (wins.Count == 0) Console.WriteLine("  No installed Windows found on unlocked drives.");
        }
        catch (Exception ex) { Console.WriteLine("  (disk list unavailable: " + ex.Message + ")"); }
    }

    private static bool Hibernated(string root)
    {
        try
        {
            using var f = new FileStream(Path.Combine(root, "hiberfil.sys"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[4];
            return f.Read(head) == 4 && Lasteast.Core.Boot.RescueOnDisk.IsHibernationImage(head);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string DiskLine(DiskInfo d) =>
        $"  {d.Number,2}  {d.Model,-28} {ByteSize.Format(d.SizeBytes, C),10}  {d.Style,-4} {d.Bus,-6}" +
        (d.IsWindowsDisk ? "  << WINDOWS SYSTEM DISK" : "") + (d.Bus == BusKind.Usb || d.IsRemovable ? "  (external)" : "");

    // ------------------------------------------------------------------ 1 disk & partition manager

    private static async Task DiskManager()
    {
        var inv = await Inv();
        PrintInventory(inv);
        Console.WriteLine();
        Console.WriteLine("  Type an operation as:  <disk> <kind> key=value ...   (empty line = back)");
        Console.WriteLine("  kinds: " + string.Join(", ", OperationParser.Kinds));
        Console.WriteLine("  e.g.  1 create offset=1MiB size=20GB fs=NTFS label=Data   ·   1 resize offset=1MiB size=40GB   ·   1 check offset=1MiB");
        var line = Ask("op> ");
        if (line.Length == 0) return;
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0], out var n)) { Console.WriteLine("  Format: <disk> <kind> key=value ..."); return; }
        var op = OperationParser.Parse(n, parts[1], OperationParser.Pairs(parts.Skip(2)));
        await PreviewAndApply(inv, new[] { op });
    }

    /// <summary>Simulates, shows the result, then applies only after the user types APPLY (and the disk number for physical disks).</summary>
    private static async Task<bool> PreviewAndApply(StorageInventory inv, IReadOnlyList<DiskOperation> ops)
    {
        var byDisk = ops.GroupBy(o => o.DiskNumber).ToList();
        var ok = true;
        foreach (var g in byDisk)
        {
            var disk = inv.Disks.FirstOrDefault(d => d.Number == g.Key) ?? throw new ArgumentException($"disk {g.Key} not found");
            var sim = LayoutSimulator.Simulate(disk, g.ToList(), null, k => inv.Disks.FirstOrDefault(d => d.Number == k));
            Console.WriteLine($"  Disk {disk.Number} ({disk.Model}) after the change:");
            foreach (var i in sim.AllIssues) Console.WriteLine($"    {(i.IsError ? "ERROR" : "note ")} {Loc.Instance.Format(i.Key, i.Args)}");
            foreach (var p in sim.After.Partitions)
                Console.WriteLine($"    @{p.OffsetBytes,-14} {ByteSize.Format(p.SizeBytes, C),12}  {p.Volume?.FileSystem ?? "-",-6} {p.Volume?.Label}{(p.IsPending ? "  (changed)" : "")}");
            ok &= sim.IsValid;
        }
        if (!ok) { Console.WriteLine("  Not possible as planned — nothing was changed."); return false; }
        if (ops.Any(o => o.DestroysData)) Console.WriteLine("  !! This ERASES data. Make sure you have a backup.");
        var physical = byDisk.Select(g => inv.Disks.First(d => d.Number == g.Key)).Where(d => !d.IsVirtual).ToList();
        if (Ask("  Type APPLY to make this change: ") != "APPLY") { Console.WriteLine("  Cancelled — nothing was changed."); return false; }
        foreach (var d in physical)
            if (Ask($"  Disk {d.Number} is a physical disk ({d.Model}). Type its number again to confirm: ") != d.Number.ToString())
            { Console.WriteLine("  Cancelled — nothing was changed."); return false; }
        return await Apply(ops, inv, allowPhysical: physical.Count > 0, "APPLY");
    }

    // ------------------------------------------------------------------ 2 account recovery wizard (guidance only)

    private static async Task AccountWizard()
    {
        Console.WriteLine();
        Console.WriteLine("  " + Loc.Instance["Acc.Policy"]);
        Console.WriteLine("  Only use this on a computer you own or are authorized to administer.");
        var inv = await Inv();
        var wins = new WindowsInstallationProbe().Scan(inv);
        if (wins.Count == 0)
        {
            Console.WriteLine("  No installed Windows found. BitLocker drives must first be unlocked with your recovery key (manage-bde -unlock C: -rp <key>).");
            AccountHelp();
            return;
        }
        for (var i = 0; i < wins.Count; i++)
        {
            var w = wins[i];
            Console.WriteLine($"  {i + 1}  {w.FamilyName} {w.Edition} {w.DisplayVersion} (build {w.Build}) on {w.Root}, disk {w.DiskNumber}, {w.BootMode}  [{w.State}]");
            foreach (var p in w.Problems) Console.WriteLine("       ! " + Loc.Instance[p]);
        }
        if (!int.TryParse(Ask("  Which Windows: "), out var k) || k < 1 || k > wins.Count) return;
        var win = wins[k - 1];
        if (win.Encrypted) Console.WriteLine("  " + Loc.Instance["Acc.EncryptedWarning"]);
        AccountKind kind = AccountKind.Unknown;
        if (win.Profiles.Count > 0)
        {
            for (var i = 0; i < win.Profiles.Count; i++)
            {
                var p = win.Profiles[i];
                Console.WriteLine($"  {i + 1}  {p.UserName} — {Loc.Instance["Acc.Kind." + p.Kind]}{(p.MicrosoftAccountHint is { } h ? $" ({h})" : "")}");
            }
            if (int.TryParse(Ask("  Which account: "), out var a) && a >= 1 && a <= win.Profiles.Count) kind = win.Profiles[a - 1].Kind;
        }
        foreach (var m in AccountRecovery.MethodsFor(win.Family, kind, win.Encrypted))
        {
            Console.WriteLine();
            Console.WriteLine("  ■ " + Loc.Instance[m.TitleKey]);
            Console.WriteLine(Indent(Loc.Instance[m.StepsKey]));
            Console.WriteLine(Indent(Loc.Instance[m.ImpactKey]));
            if (m.Link is { } link) Console.WriteLine("    " + link + "  (open it on another device)");
            if (m.NeedsBackupFirst) Console.WriteLine("    → Back up your files first: menu option 7.");
        }
        Console.WriteLine();
        Console.WriteLine(Indent(Loc.Instance["Acc.Wizard.Verify"]));
    }

    private static string Indent(string text) => string.Join("\n", text.Split('\n').Select(l => "    " + l));

    // ------------------------------------------------------------------ 3 boot repair

    private static async Task BootRepairMenu()
    {
        var inv = await Inv();
        foreach (var w in new WindowsInstallationProbe().Scan(inv))
            Console.WriteLine($"  {w.FamilyName} on {w.Root}: {w.State}{(w.Problems.Count > 0 ? " — " + string.Join("; ", w.Problems.Select(p => Loc.Instance[p])) : "")}");
        foreach (var d in inv.Disks.Where(d => d.Partitions.Any(p => p.Role == PartitionRole.EfiSystem) || d.Style == PartitionStyle.Mbr && d.Partitions.Any(p => p.MbrActive)))
        {
            var esp = d.Partitions.FirstOrDefault(p => p.Role == PartitionRole.EfiSystem);
            var active = d.Partitions.FirstOrDefault(p => p.MbrActive);
            Console.WriteLine(esp is not null
                ? $"  Disk {d.Number}: EFI system partition {ByteSize.Format(esp.SizeBytes, C)}, {esp.Volume?.FileSystem ?? "unreadable"} (UEFI boot)"
                : $"  Disk {d.Number}: MBR, active partition @{active!.OffsetBytes} {active.Volume?.FileSystem} (BIOS boot)");
        }
        Console.WriteLine("  1  Back up the boot configuration (bcdedit /export)");
        Console.WriteLine("  2  Rebuild boot files of an installed Windows (bcdboot)");
        Console.WriteLine("  3  Windows Startup Repair guidance");
        switch (Ask("> "))
        {
            case "1":
            {
                var to = Ask("  Save to folder on another disk: ");
                if (to.Length == 0) return;
                var f = await new WindowsBootTools().ExportBcdAsync(to);
                Console.WriteLine("  Saved: " + f);
                break;
            }
            case "2": await RepairBoot(); break;
            case "3":
                Console.WriteLine("  Start from the Windows installation or recovery media of the same version: Repair your computer › Troubleshoot ›");
                Console.WriteLine("  Startup Repair. It is Microsoft's supported repair and works alongside option 2.");
                break;
        }
    }

    // ------------------------------------------------------------------ 4 clone, 10 wipe

    private static async Task GuidedClone()
    {
        var inv = await Inv();
        foreach (var d in inv.Disks) Console.WriteLine(DiskLine(d));
        if (!int.TryParse(Ask("  Copy FROM disk: "), out var src) || !int.TryParse(Ask("  Copy TO disk (everything on it is replaced): "), out var dst)) return;
        var sector = Confirm("  Copy every sector (slower; for unknown file systems)? (y/N) ");
        var op = new CloneDiskOp(dst, src, sector ? Lasteast.Core.RawDisk.CloneMode.SectorBySector : Lasteast.Core.RawDisk.CloneMode.UsedSpace,
            NewIdentifiers: Confirm("  Will both disks stay connected to this computer? (y/N) "), Verify: true);
        await PreviewAndApply(inv, new DiskOperation[] { op });
    }

    private static async Task GuidedWipe()
    {
        var inv = await Inv();
        foreach (var d in inv.Disks) Console.WriteLine(DiskLine(d));
        if (!int.TryParse(Ask("  Disk to wipe: "), out var n)) return;
        var disk = inv.Disks.FirstOrDefault(d => d.Number == n);
        if (disk is null) return;
        if (disk.IsWindowsDisk) { Console.WriteLine("  This is the Windows system disk. Wiping it is refused here."); return; }
        if (disk.Media == MediaKind.Ssd) Console.WriteLine("  This is an SSD: overwriting cannot reach every cell. Prefer the drive's own sanitize (app: Secure erase).");
        var tail = disk.SerialNumber is { Length: >= 4 } s ? s[^4..] : null;
        if (tail is not null && !string.Equals(Ask($"  Type the last 4 characters of its serial number ({new string('*', Math.Max(0, (disk.SerialNumber?.Length ?? 4) - 4))}????): "), tail, StringComparison.OrdinalIgnoreCase))
        { Console.WriteLine("  Serial does not match — nothing was changed."); return; }
        await PreviewAndApply(inv, new DiskOperation[] { new WipeOp(n, null, WipeMethod.Zeros, true, disk.SizeBytes) });
    }

    // ------------------------------------------------------------------ 5 / 6 / 7 recovery and backup

    private static async Task PartitionRecovery()
    {
        var disk = await PickDisk();
        if (disk is null) return;
        var found = FindLost(disk, Confirm("  Deep scan (every sector, slow)? (y/N) "));
        if (found.Count == 0) Console.WriteLine("  No lost partitions found.");
        foreach (var f in found) Console.WriteLine($"  {f.FileSystem} at {f.OffsetBytes}, {ByteSize.Format(f.SizeBytes, C)}, confidence {f.Confidence}");
        if (found.Count == 0) return;
        Console.WriteLine("  Safest: copy the files off first (menu 6, with offset and size). Or restore the partition entry now.");
        if (!int.TryParse(Ask("  Restore which (number, empty = none): "), out var k) || k < 1 || k > found.Count) return;
        var inv = await Inv();
        var f0 = found[k - 1];
        await PreviewAndApply(inv, new DiskOperation[] { new RecoverPartitionOp(disk.Number, f0.OffsetBytes, f0.SizeBytes, f0.FileSystem, RestoreBootSector: f0.FromBackupBootSector) });
    }

    private static async Task FileRecovery()
    {
        var inv = await Inv();
        var disk = await PickDisk();
        if (disk is null) return;
        var vols = disk.Partitions.Where(p => p.Volume?.FileSystem is "NTFS" or "FAT32" or "exFAT" || p.Volume is null || p.Volume.AccessError is not null).ToList();
        for (var i = 0; i < vols.Count; i++)
            Console.WriteLine($"  {i + 1}  @{vols[i].OffsetBytes}  {ByteSize.Format(vols[i].SizeBytes, C)}  {vols[i].Volume?.FileSystem ?? "RAW"}  {vols[i].Volume?.Label}");
        Console.WriteLine("  (or type: <offset> <size> for a lost partition)");
        var sel = Ask("  Volume: ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ulong off, size;
        if (sel.Length == 2 && ulong.TryParse(sel[0], out off) && ulong.TryParse(sel[1], out size)) { }
        else if (sel.Length == 1 && int.TryParse(sel[0], out var k) && k >= 1 && k <= vols.Count) { off = vols[k - 1].OffsetBytes; size = vols[k - 1].SizeBytes; }
        else return;
        var to = Ask("  Copy to a folder on ANOTHER disk (e.g. E:\\Recovered): ");
        if (to.Length == 0) return;
        RecoverFiles(inv, disk, off, size, to, Confirm("  Also copy files that were not deleted? (y/N) "), interactive: true,
            byContent: Confirm("  Also search by file content (photos, videos, documents)? (y/N) "));
    }

    /// <summary>§7 — backup wizard: size estimate, destination space check, verified copy, report file.</summary>
    private static void GuidedBackup()
    {
        var src = Ask("  Folders or files to back up (separate with ;), e.g. D:\\Users\\Anna: ")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => Directory.Exists(p) || File.Exists(p)).ToList();
        if (src.Count == 0) { Console.WriteLine("  Nothing to back up (paths not found; encrypted drives must be unlocked first)."); return; }
        long bytes = 0, files = 0;
        foreach (var s in src)
        {
            if (File.Exists(s)) { files++; bytes += new FileInfo(s).Length; continue; }
            var (f, b) = Lasteast.Core.Files.TreeCopier.Measure(s);
            files += f; bytes += b;
        }
        Console.WriteLine($"  About {files} file(s), {ByteSize.Format((ulong)bytes, C)}.");
        var to = Ask("  Back up to (a folder on another disk, a USB drive or \\\\server\\share): ");
        if (to.Length == 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(to));
            if (root is { Length: > 0 } && !root.StartsWith(@"\\") && new DriveInfo(root).AvailableFreeSpace < bytes)
            { Console.WriteLine($"  Not enough space on {root}: {ByteSize.Format((ulong)new DriveInfo(root).AvailableFreeSpace, C)} free."); return; }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        var folders = src.Where(Directory.Exists).ToList();
        var single = src.Where(File.Exists).ToList();
        var target = Path.Combine(to, $"Lasteast Backup {DateTime.Now:yyyy-MM-dd HHmm}");
        var progress = new SyncBackupProgress(p => Console.Write($"\r  {p.Files} files · {ByteSize.Format((ulong)p.Bytes, C)}      "));
        var r = FolderBackup.Run(folders, target, true, progress, CancellationToken.None);
        var copiedSingles = 0;
        foreach (var f in single)
        {
            var dest = Path.Combine(target, "Files", Path.GetFileName(f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, false);
            if (new FileInfo(dest).Length == new FileInfo(f).Length) copiedSingles++;
        }
        Console.WriteLine();
        var report = $"Lasteast Rescue Boot — backup report\r\nCreated: {DateTime.Now:F}\r\nSources:\r\n  {string.Join("\r\n  ", src)}\r\n" +
                     $"Copied and verified: {r.Copied + copiedSingles} file(s), {ByteSize.Format((ulong)r.Bytes, C)}\r\nSkipped: {r.Skipped}\r\nFailed: {r.Failed}\r\n" +
                     string.Concat(r.Errors.Select(e => $"  ! {e.Path}: {e.Error}\r\n"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "Backup report.txt"), report);
        Console.WriteLine($"  Copied {r.Copied + copiedSingles} file(s), failed {r.Failed}. Report: {Path.Combine(target, "Backup report.txt")}");
    }

    // ------------------------------------------------------------------ 8 health, 9 surface scan

    private static async Task DiskHealth()
    {
        var inv = await Inv();
        var health = new WindowsHealthProvider();
        foreach (var d in inv.Disks)
        {
            var h = await health.ReadAsync(d);
            Console.WriteLine($"  Disk {d.Number} {d.Model}: {Loc.Instance["Health.Verdict." + h.Verdict]}" +
                              (h.Temperature is { } t ? $", {t} °C" : "") + (h.PowerOnHours is { } p ? $", {p} h" : "") + (h.WearPercent is { } w ? $", wear {w} %" : ""));
            foreach (var f in h.Findings) Console.WriteLine("      " + Loc.Instance.Format(f.Key, f.Args));
            if (!h.HasData) Console.WriteLine("      No SMART data is reported for this disk (common for USB adapters).");
        }
    }

    private static async Task SurfaceScan()
    {
        var disk = await PickDisk();
        if (disk is null) return;
        Console.WriteLine("  Read-only scan of every sector. Press Ctrl+C to stop.");
        using var dev = new PhysicalDiskDevice(disk, writable: false);
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler stop = (_, e) => { e.Cancel = true; cts.Cancel(); };
        Console.CancelKeyPress += stop;
        try
        {
            var r = SurfaceScanner.Scan(dev, TimeSpan.FromMilliseconds(500),
                new SyncSurfaceProgress(p => Console.Write($"\r  {p.Done * 100 / Math.Max(1, p.Total)} %  errors {p.Errors}  slow {p.Slow}     ")), cts.Token);
            Console.WriteLine();
            Console.WriteLine($"  {(r.Completed ? "Finished" : "Stopped")}: {ByteSize.Format((ulong)r.BytesScanned, C)} read in {r.Duration:hh\\:mm\\:ss}, " +
                              $"{r.ErrorBlocks} unreadable area(s), {r.SlowBlocks} slow area(s).");
            if (r.ErrorBlocks > 0) Console.WriteLine("  Unreadable areas: copy important files off this disk now (menu 6 or 7), then replace it.");
        }
        finally { Console.CancelKeyPress -= stop; }
    }

    private sealed class SyncSurfaceProgress(Action<SurfaceProgress> a) : IProgress<SurfaceProgress> { public void Report(SurfaceProgress v) => a(v); }

    // ------------------------------------------------------------------ 11 virtual disks, V verify media

    private static void VirtualDiskMenu()
    {
        Console.WriteLine("  1  Create  2  Attach  3  Detach");
        var c = Ask("> ");
        var file = Ask("  VHD/VHDX file: ");
        if (file.Length == 0) return;
        switch (c)
        {
            case "1": VDisk(new[] { "vdisk", "create", file, Ask("  Size (e.g. 20GB): ") }); break;
            case "2": VDisk(new[] { "vdisk", "attach", file }); break;
            case "3": VDisk(new[] { "vdisk", "detach", file }); break;
        }
    }

    /// <summary>§9 — checks every file of the rescue media against its manifest.</summary>
    private static void VerifyMedia()
    {
        var roots = DriveInfo.GetDrives().Where(d => d.IsReady && File.Exists(Path.Combine(d.RootDirectory.FullName, MediaManifest.RelativePath))).ToList();
        if (roots.Count == 0) { Console.WriteLine("  No Lasteast rescue media found (an ISO started in a virtual machine has no manifest to check)."); return; }
        foreach (var d in roots)
        {
            Console.WriteLine($"  Checking {d.RootDirectory.FullName} …");
            var r = MediaManifest.Verify(d.RootDirectory.FullName);
            Console.WriteLine(r.Ok ? $"  OK: all {r.Files} files match." : $"  PROBLEM: {r.Missing} missing, {r.Changed} changed — recreate the rescue media. {string.Join(", ", r.Problems.Take(5))}");
        }
    }
}

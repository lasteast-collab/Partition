using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Lasteast.Core;
using Lasteast.Core.Abstractions;
using Lasteast.Core.Boot;
using Lasteast.Core.Info;
using Lasteast.Core.Logging;
using Lasteast.Core.Models;
using Lasteast.Core.Operations;
using Lasteast.Storage.Windows.Info;

namespace Lasteast.Storage.Windows.Operations;

/// <summary>
/// Installs Lasteast Rescue on this PC (see <see cref="RescueOnDisk"/>). Every change to the boot configuration is
/// preceded by a backup of the store; BitLocker protection of the Windows volume is suspended for one restart before the
/// boot menu changes, as Microsoft advises, and resumes by itself. A half-finished install is rolled back.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RescueOnDiskInstaller : IRescueOnDiskInstaller
{
    private readonly IAppLog _log;
    private readonly string? _store;
    private readonly string _backups;

    /// <param name="store">A BCD store file to work on instead of the system store (tests).</param>
    public RescueOnDiskInstaller(IAppLog? log = null, string? store = null, string? backupFolder = null)
    {
        _log = log ?? NullLog.Instance;
        _store = store;
        _backups = backupFolder ?? AppPaths.Bcd;
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private string Bcdedit(string args, bool check = true)
    {
        var full = (_store is null ? "" : $"/store \"{_store}\" ") + args;
        var (code, output) = Proc.Run(Proc.System32("bcdedit.exe"), full);
        _log.Info($"bcdedit {full}: exit {code} {output.Trim()}");
        if (check && code != 0) throw new OperationFailedException("Boot.Error.Bcdedit", $"{args}: {output.Trim()}");
        return output;
    }

    private IReadOnlyList<BcdEntry> Enumerate() => BcdParser.Parse(Bcdedit("/enum all /v"));

    private string Backup()
    {
        Directory.CreateDirectory(_backups);
        var file = Path.Combine(_backups, $"BCD-{DateTime.Now:yyyyMMdd-HHmmss-fff}.bcd");
        if (_store is not null) File.Copy(_store, file);
        else Bcdedit($"/export \"{file}\"");
        if (!File.Exists(file)) throw new OperationFailedException("Boot.Error.Bcdedit", "export " + file);
        return file;
    }

    /// <summary>Suspends BitLocker on the Windows volume for one restart, if it is protecting it. System store only.</summary>
    private void SuspendBitLocker(IProgress<string> log)
    {
        if (_store is not null) return;
        var sys = char.ToUpperInvariant(Environment.SystemDirectory[0]);
        IReadOnlyList<BitLockerVolume> vols;
        try { vols = new WindowsSystemInfo(_log).BitLockerAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.Warn("BitLocker query: " + ex.Message); return; }
        var v = vols.FirstOrDefault(x => x.DriveLetter == sys);
        if (v is null || v.Protection != BitLockerProtection.On) return;
        log.Report($"» BitLocker: suspending protection of {sys}: for one restart");
        var (code, output) = Proc.Run(Proc.System32("manage-bde.exe"), $"-protectors -disable {sys}: -RebootCount 1");
        _log.Info($"manage-bde -protectors -disable {sys}: -RebootCount 1: exit {code} {output.Trim()}");
        if (code != 0) throw new OperationFailedException("RescuePc.Error.BitLocker", output.Trim());
    }

    private static string Folder(char volume) => $"{char.ToUpperInvariant(volume)}:{RescueOnDisk.FolderPath}";

    private static RescueOnDisk.State? ReadState(char? volume)
    {
        if (volume is null) return null;
        try
        {
            var f = Path.Combine(Folder(volume.Value), RescueOnDisk.StateName);
            return File.Exists(f) ? JsonSerializer.Deserialize<RescueOnDisk.State>(File.ReadAllText(f)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public Task<RescuePcStatus> StatusAsync() => Task.Run(() =>
    {
        var entries = RescueOnDisk.Find(Enumerate());
        return new RescuePcStatus(entries, ReadState(entries.FirstOrDefault()?.Volume));
    });

    private static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    public Task InstallAsync(char volume, string mediaFolder, FirmwareKind firmware, int menuSeconds, string level, IProgress<string> log, CancellationToken ct) => Task.Run(() =>
    {
        volume = char.ToUpperInvariant(volume);
        var wimSrc = Path.Combine(mediaFolder, "sources", "boot.wim");
        var sdiSrc = Path.Combine(mediaFolder, "boot", "boot.sdi");
        if (!File.Exists(wimSrc) || !File.Exists(sdiSrc)) throw new OperationFailedException("RescuePc.Error.NoImage", mediaFolder);
        if (firmware is not (FirmwareKind.Uefi or FirmwareKind.Bios)) throw new OperationFailedException("RescuePc.Error.Firmware");
        var drive = new DriveInfo(volume + ":\\");
        if (!drive.IsReady || !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)) throw new OperationFailedException("RescuePc.Problem.NotNtfs", volume + ":");
        if (_store is null)
        {
            // the boot manager can't read the image from an encrypted volume
            var bl = new WindowsSystemInfo(_log).BitLockerAsync().GetAwaiter().GetResult().FirstOrDefault(b => b.DriveLetter == volume);
            if (bl is not null && (bl.Protection != BitLockerProtection.Off || bl.PercentEncrypted is > 0)) throw new OperationFailedException("RescuePc.Problem.Encrypted", volume + ":");
        }
        var need = (ulong)(new FileInfo(wimSrc).Length + new FileInfo(sdiSrc).Length);
        // a previous installation on the same volume is replaced, so its files count as free
        var old = Directory.Exists(Folder(volume)) ? (ulong)Directory.EnumerateFiles(Folder(volume)).Sum(f => new FileInfo(f).Length) : 0;
        if ((ulong)drive.AvailableFreeSpace + old < need + RescueOnDisk.SpareBytes) throw new OperationFailedException("RescuePc.Problem.NoSpace", volume + ":");

        // a reinstall keeps the menu wait from before the first install, so removing restores the user's own value
        var existing = RescueOnDisk.Find(Enumerate());
        var carried = existing.Select(e => ReadState(e.Volume)).FirstOrDefault(x => x is not null)?.PreviousTimeout;
        if (existing.Count > 0)
        {
            log.Report("» Remove the previous Lasteast Rescue");
            RemoveCore(log, restoreTimeout: false);
        }

        // 1) the files, copied under temporary names and checked before they get their real names
        ct.ThrowIfCancellationRequested();
        var folder = Folder(volume);
        Directory.CreateDirectory(folder);
        log.Report($"» Copy the rescue image to {folder}");
        var wimSha = Sha256(wimSrc);
        foreach (var (src, name, sha) in new[] { (wimSrc, RescueOnDisk.WimName, wimSha), (sdiSrc, RescueOnDisk.SdiName, Sha256(sdiSrc)) })
        {
            var tmp = Path.Combine(folder, name + ".partial");
            File.Copy(src, tmp, overwrite: true);
            if (Sha256(tmp) != sha) { File.Delete(tmp); throw new OperationFailedException("RescuePc.Error.Copy", name); }
            File.Move(tmp, Path.Combine(folder, name), overwrite: true);
        }

        // 2) the boot entry; rolled back if any step fails
        ct.ThrowIfCancellationRequested();
        var backup = Backup();
        log.Report("» Boot configuration backed up to " + backup);
        SuspendBitLocker(log);
        var before = Enumerate();
        int? previousTimeout = carried ?? RescueOnDisk.MenuTimeout(before);
        string? optionsId = null, entryId = null;
        try
        {
            log.Report("» Add \"" + RescueOnDisk.Description + "\" to the boot menu");
            optionsId = RescueOnDisk.CreatedId(Bcdedit($"/create /d \"{RescueOnDisk.Description}\" /device"))
                        ?? throw new OperationFailedException("Boot.Error.Bcdedit", "create /device: no identifier");
            foreach (var c in RescueOnDisk.OptionsCommands(optionsId, volume)) Bcdedit(c);
            entryId = RescueOnDisk.CreatedId(Bcdedit($"/create /d \"{RescueOnDisk.Description}\" /application osloader"))
                      ?? throw new OperationFailedException("Boot.Error.Bcdedit", "create osloader: no identifier");
            foreach (var c in RescueOnDisk.EntryCommands(entryId, optionsId, volume, firmware)) Bcdedit(c);
            var seconds = Math.Clamp(menuSeconds, 1, 999);
            Bcdedit($"/timeout {seconds}");

            // 3) check what was written
            var found = RescueOnDisk.Find(Enumerate()).SingleOrDefault(e => e.Id == entryId)
                        ?? throw new OperationFailedException("RescuePc.Error.Verify", entryId);
            if (found.OptionsId != optionsId) throw new OperationFailedException("RescuePc.Error.Verify", found.Device);

            var state = new RescueOnDisk.State(entryId, optionsId, previousTimeout, seconds, level, DateTimeOffset.Now, wimSha);
            File.WriteAllText(Path.Combine(folder, RescueOnDisk.StateName), JsonSerializer.Serialize(state, Json));
            log.Report("✓ Lasteast Rescue is in the boot menu (" + entryId + ")");
        }
        catch
        {
            log.Report("» Something failed: undo the boot menu changes");
            if (entryId is not null) Bcdedit($"/delete {entryId} /cleanup", check: false);
            if (optionsId is not null) Bcdedit($"/delete {optionsId}", check: false);
            if (previousTimeout is { } t) Bcdedit($"/timeout {t}", check: false);
            throw;
        }
    }, ct);

    public Task<int> RemoveAsync(IProgress<string> log) => Task.Run(() => RemoveCore(log, restoreTimeout: true));

    private int RemoveCore(IProgress<string> log, bool restoreTimeout)
    {
        var entries = RescueOnDisk.Find(Enumerate());
        if (entries.Count == 0) { log.Report("Lasteast Rescue is not in the boot menu."); return 0; }
        var backup = Backup();
        log.Report("» Boot configuration backed up to " + backup);
        SuspendBitLocker(log);
        var states = entries.Select(e => ReadState(e.Volume)).Where(s => s is not null).ToList();
        foreach (var e in entries)
        {
            log.Report("» Remove boot entry " + e.Id);
            Bcdedit($"/delete {e.Id} /cleanup");
            // the options entry is ours only if it is not shared with another entry
            if (e.OptionsId is not null && entries.Count(x => x.OptionsId == e.OptionsId) == 1 && !e.OptionsId.Equals("{ramdiskoptions}", StringComparison.OrdinalIgnoreCase))
                Bcdedit($"/delete {e.OptionsId}", check: false);
        }
        // the menu wait goes back to what it was, unless someone changed it since
        if (restoreTimeout && states.FirstOrDefault() is { PreviousTimeout: { } prev } st && RescueOnDisk.MenuTimeout(Enumerate()) == st.Timeout)
            Bcdedit($"/timeout {prev}");
        foreach (var v in entries.Select(e => e.Volume).Where(v => v is not null).Distinct())
        {
            var folder = Folder(v!.Value);
            if (!Directory.Exists(folder)) continue;
            log.Report("» Delete " + folder);
            foreach (var name in new[] { RescueOnDisk.WimName, RescueOnDisk.SdiName, RescueOnDisk.StateName, RescueOnDisk.WimName + ".partial", RescueOnDisk.SdiName + ".partial" })
            {
                var f = Path.Combine(folder, name);
                if (File.Exists(f)) File.Delete(f);
            }
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            var parent = Path.GetDirectoryName(folder)!;
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        if (RescueOnDisk.Find(Enumerate()).Count > 0) throw new OperationFailedException("RescuePc.Error.Verify", "entries remain");
        log.Report("✓ Lasteast Rescue removed from the boot menu");
        return entries.Count;
    }

    public Task RestartIntoAsync(string entryId) => Task.Run(() =>
    {
        if (_store is not null) throw new InvalidOperationException("restart needs the system store");
        if (!RescueOnDisk.Find(Enumerate()).Any(e => e.Id.Equals(entryId, StringComparison.OrdinalIgnoreCase)))
            throw new OperationFailedException("RescuePc.Error.Verify", entryId);
        // no BitLocker suspension here: a one-time boot choice doesn't need it, and an encrypted C: stays locked in the
        // rescue system until the owner enters the recovery key
        Bcdedit($"/bootsequence {entryId}");
        var (code, output) = Proc.Run(Proc.System32("shutdown.exe"), "/r /t 5 /c \"Lasteast Rescue\"");
        if (code != 0)
        {
            Bcdedit("/deletevalue {bootmgr} bootsequence", check: false);
            throw new OperationFailedException("RescuePc.Error.Restart", output.Trim());
        }
    });
}

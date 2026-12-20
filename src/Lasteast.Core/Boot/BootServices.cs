using Lasteast.Core.Models;
namespace Lasteast.Core.Boot;

/// <summary>Read-mostly boot tools of the running Windows (bcdedit, the EFI system partition).</summary>
public interface IBootTools
{
    Task<IReadOnlyList<BcdEntry>> EnumerateBcdAsync();
    /// <summary>Exports the BCD store into <paramref name="folder"/>; returns the file path.</summary>
    Task<string> ExportBcdAsync(string folder);
    /// <summary>Files on the EFI system partition of the running Windows (relative paths, sizes).</summary>
    Task<IReadOnlyList<(string Path, long Size)>> ListEspAsync();
    /// <summary>Copies the EFI system partition's files into <paramref name="folder"/>; returns the number of files.</summary>
    Task<int> BackupEspAsync(string folder);

    // ---- editing (each call exports the BCD store first and returns the export's path)
    Task<string> SetDefaultAsync(string identifier) => throw new NotSupportedException();
    Task<string> SetTimeoutAsync(int seconds) => throw new NotSupportedException();
    Task<string> SetDisplayOrderAsync(IReadOnlyList<string> identifiers) => throw new NotSupportedException();
    Task<string> SetDescriptionAsync(string identifier, string description) => throw new NotSupportedException();

    /// <summary>Copies a previous ESP backup back onto the ESP (the current ESP is backed up first). Returns the number of files.</summary>
    Task<int> RestoreEspAsync(string backupFolder) => throw new NotSupportedException();
    Task<WinReStatus> WinReAsync() => Task.FromResult(new WinReStatus(null, null));
    /// <summary>reagentc /enable or /disable.</summary>
    Task<string> SetWinReAsync(bool enable) => throw new NotSupportedException();
}

public sealed record WinReStatus(bool? Enabled, string? Location);

/// <summary>What a Windows boot needs on the EFI system partition, checked against its file list.</summary>
public static class EspAnalyzer
{
    public static readonly IReadOnlyList<string> Required = new[] { @"EFI\Microsoft\Boot\bootmgfw.efi", @"EFI\Microsoft\Boot\BCD" };
    public const string Fallback = @"EFI\Boot\bootx64.efi";

    /// <summary>Required files that are missing; the removable-media fallback loader is reported separately (optional).</summary>
    public static (IReadOnlyList<string> Missing, bool HasFallback) Check(IEnumerable<string> relativePaths)
    {
        var set = relativePaths.Select(p => p.Replace('/', '\\').TrimStart('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (Required.Where(r => !set.Contains(r)).ToList(), set.Contains(Fallback));
    }
}

public sealed record AdkStatus(bool AdkInstalled, bool WinPeInstalled, string? KitsRoot, string? RescuePayload);

/// <summary>Module 39 §1 — what goes into the rescue environment.</summary>
public enum RescueLevel { Standard, Advanced, Full, Custom }

public sealed record RescueMediaOptions(RescueLevel Level, IReadOnlyList<string>? Components = null);

/// <summary>Windows PE optional components (from the user's ADK) per rescue level.</summary>
public static class RescueComponents
{
    /// <summary>Disk management (WMI / Storage WMI), BitLocker unlock with the owner's key, file recovery API.</summary>
    public static readonly IReadOnlyList<string> Standard = new[] { "WinPE-WMI", "WinPE-StorageWMI", "WinPE-SecureStartup", "WinPE-FMAPI", "WinPE-EnhancedStorage" };
    /// <summary>+ scripting, .NET, PowerShell and DISM cmdlets for technicians.</summary>
    public static readonly IReadOnlyList<string> Advanced = Standard.Concat(new[] { "WinPE-Scripting", "WinPE-NetFx", "WinPE-PowerShell", "WinPE-DismCmdlets" }).ToList();
    /// <summary>+ wired network (backup to network storage) and Windows RE configuration tools.</summary>
    public static readonly IReadOnlyList<string> Full = Advanced.Concat(new[] { "WinPE-Dot3Svc", "WinPE-WinReCfg", "WinPE-HTA" }).ToList();
    public static IReadOnlyList<string> All => Full;

    /// <summary>Components in dependency order (WMI and NetFx before what needs them). Custom always keeps the Standard base.</summary>
    public static IReadOnlyList<string> For(RescueMediaOptions o)
    {
        var chosen = o.Level switch
        {
            RescueLevel.Advanced => Advanced,
            RescueLevel.Full => Full,
            RescueLevel.Custom => Standard.Concat(o.Components ?? Array.Empty<string>()).ToList(),
            _ => Standard,
        };
        return Full.Where(c => chosen.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
    }
}

/// <summary>Builds the Lasteast Rescue Boot media from the user's own Windows ADK + WinPE add-on (licensed by Microsoft to them).</summary>
public interface IRescueMediaBuilder
{
    AdkStatus Detect();
    /// <summary>A bootable ISO (UEFI and legacy BIOS).</summary>
    Task<string> BuildIsoAsync(string isoPath, RescueMediaOptions options, IProgress<string> log, CancellationToken ct);
    /// <summary>The media files (for writing to a USB disk), with an integrity manifest.</summary>
    Task<string> BuildMediaFolderAsync(string folder, RescueMediaOptions options, IProgress<string> log, CancellationToken ct);
}


/// <summary>Lasteast Rescue entries in the boot menu of this PC, and what was recorded when it was installed.</summary>
public sealed record RescuePcStatus(IReadOnlyList<RescueOnDisk.Entry> Entries, RescueOnDisk.State? State)
{
    public bool Installed => Entries.Count > 0;
}

/// <summary>Puts the rescue image on an internal volume and adds it to the Windows boot menu (see <see cref="RescueOnDisk"/>).</summary>
public interface IRescueOnDiskInstaller
{
    Task<RescuePcStatus> StatusAsync();
    /// <summary>Copies <c>sources\boot.wim</c> and <c>boot\boot.sdi</c> from <paramref name="mediaFolder"/> and adds the boot entry. A previous installation is replaced.</summary>
    Task InstallAsync(char volume, string mediaFolder, FirmwareKind firmware, int menuSeconds, string level, IProgress<string> log, CancellationToken ct);
    /// <summary>Removes every Lasteast Rescue entry and its files, and puts the menu wait back. Returns the number of entries removed.</summary>
    Task<int> RemoveAsync(IProgress<string> log);
    /// <summary>Starts Lasteast Rescue once at the next start, then restarts the PC (a full restart, not Fast Startup).</summary>
    Task RestartIntoAsync(string entryId);
}

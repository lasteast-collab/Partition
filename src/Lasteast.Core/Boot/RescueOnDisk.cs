using System.Text.RegularExpressions;
using Lasteast.Core.Info;
using Lasteast.Core.Models;

namespace Lasteast.Core.Boot;

/// <summary>
/// Lasteast Rescue installed on this PC: the same Windows PE image as the rescue USB (built from the user's own ADK),
/// stored as <c>\Lasteast\Rescue\boot.wim</c> on an internal NTFS volume and started from the Windows boot menu through a
/// RAM disk entry, the way Microsoft documents booting Windows PE from a hard drive. Windows stays the default entry.
/// </summary>
public static class RescueOnDisk
{
    public const string FolderPath = @"\Lasteast\Rescue";
    public const string WimName = "boot.wim";
    public const string SdiName = "boot.sdi";
    public const string StateName = "install.json";
    public const string Description = "Lasteast Rescue";
    public static string WimPath => FolderPath + "\\" + WimName;
    public static string SdiPath => FolderPath + "\\" + SdiName;
    /// <summary>Head-room on the volume beyond the image itself.</summary>
    public const ulong SpareBytes = 256UL << 20;
    /// <summary>Windows PE runs from memory: the image is loaded whole, plus room to work.</summary>
    public const ulong MinMemoryBytes = 2UL << 30;
    public static readonly int[] MenuSeconds = { 3, 5, 10, 30 };
    public const int DefaultMenuSeconds = 5;

    private static readonly Regex Guid = new(@"\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}", RegexOptions.Compiled);

    /// <summary>The identifier in <c>bcdedit /create</c>'s reply. The sentence is localized; the identifier is not.</summary>
    public static string? CreatedId(string bcdeditOutput)
    {
        var m = Guid.Matches(bcdeditOutput);
        return m.Count == 1 ? m[0].Value.ToLowerInvariant() : null;
    }

    /// <summary>A Lasteast Rescue boot entry found in the store: its identifier, its RAM disk options entry and the volume holding the image.</summary>
    public sealed record Entry(string Id, string? OptionsId, char? Volume, string Device);

    /// <summary>Boot entries whose device is Lasteast's rescue image, wherever it was installed and whatever it is called now.</summary>
    public static IReadOnlyList<Entry> Find(IEnumerable<BcdEntry> entries)
    {
        var list = new List<Entry>();
        foreach (var e in entries)
        {
            var device = e.Get("device") ?? e.Get("osdevice");
            if (device is null || !device.Contains(WimPath, StringComparison.OrdinalIgnoreCase) || !device.StartsWith("ramdisk=", StringComparison.OrdinalIgnoreCase)) continue;
            var opt = Guid.Matches(device).Select(m => m.Value.ToLowerInvariant()).LastOrDefault();
            var vm = Regex.Match(device, @"^ramdisk=\[([A-Za-z]):\]");
            list.Add(new Entry(e.Identifier.ToLowerInvariant(), opt, vm.Success ? char.ToUpperInvariant(vm.Groups[1].Value[0]) : null, device));
        }
        return list;
    }

    /// <summary>The boot manager's menu wait, from <c>bcdedit /enum all /v</c>.</summary>
    public static int? MenuTimeout(IEnumerable<BcdEntry> entries)
    {
        var mgr = entries.FirstOrDefault(e => e.Identifier.Equals("{9dea862c-5cdd-4e70-acc1-f32b344d4795}", StringComparison.OrdinalIgnoreCase));
        return int.TryParse(mgr?.Get("timeout"), out var t) ? t : null;
    }

    /// <summary>Settings of the RAM disk options entry: where boot.sdi is.</summary>
    public static IReadOnlyList<string> OptionsCommands(string optionsId, char volume) => new[]
    {
        $"/set {optionsId} ramdisksdidevice partition={char.ToUpperInvariant(volume)}:",
        $"/set {optionsId} ramdisksdipath {SdiPath}",
    };

    /// <summary>Settings of the boot entry itself: Windows PE from the RAM disk, signed Microsoft loader, nothing weakened.</summary>
    public static IReadOnlyList<string> EntryCommands(string entryId, string optionsId, char volume, FirmwareKind firmware)
    {
        if (firmware is not (FirmwareKind.Uefi or FirmwareKind.Bios)) throw new ArgumentException("firmware type unknown", nameof(firmware));
        var ramdisk = $"ramdisk=[{char.ToUpperInvariant(volume)}:]{WimPath},{optionsId}";
        return new[]
        {
            $"/set {entryId} device {ramdisk}",
            $"/set {entryId} osdevice {ramdisk}",
            $"/set {entryId} path \\windows\\system32\\boot\\{(firmware == FirmwareKind.Uefi ? "winload.efi" : "winload.exe")}",
            $"/set {entryId} systemroot \\windows",
            $"/set {entryId} winpe yes",
            $"/set {entryId} detecthal yes",
            $"/displayorder {entryId} /addlast",
        };
    }

    /// <summary>Why a volume can't hold the rescue image (string keys), or nothing when it can.</summary>
    public static IReadOnlyList<string> Problems(DiskInfo disk, PartitionInfo part, BitLockerVolume? bitLocker, ulong imageBytes)
    {
        var v = part.Volume;
        var p = new List<string>();
        if (v?.DriveLetter is null) p.Add("RescuePc.Problem.NoLetter");
        if (!string.Equals(v?.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase)) p.Add("RescuePc.Problem.NotNtfs");
        if (disk.IsExternal || disk.IsVirtual) p.Add("RescuePc.Problem.NotInternal");
        // the boot manager reads the image before Windows unlocks anything
        if (bitLocker is not null && (bitLocker.Protection != BitLockerProtection.Off || bitLocker.PercentEncrypted is > 0)) p.Add("RescuePc.Problem.Encrypted");
        if (v is not null && v.FreeBytes < imageBytes + SpareBytes) p.Add("RescuePc.Problem.NoSpace");
        return p;
    }

    /// <summary>
    /// True when hiberfil.sys holds a saved Windows session ("HIBR"): Windows was hibernated or shut down with Fast
    /// Startup, so its volumes are not cleanly closed and must not be changed from another system.
    /// </summary>
    public static bool IsHibernationImage(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && (head[..4].SequenceEqual("HIBR"u8) || head[..4].SequenceEqual("hibr"u8));

    /// <summary>What is kept next to the image, so removing can put the menu wait back as it was.</summary>
    public sealed record State(string EntryId, string OptionsId, int? PreviousTimeout, int Timeout, string Level, DateTimeOffset Installed, string WimSha256);
}

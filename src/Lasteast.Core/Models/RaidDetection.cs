namespace Lasteast.Core.Models;

public enum RaidKind
{
    /// <summary>The disk Windows sees is a volume of a hardware or firmware (Intel RST / AMD RAID) controller.</summary>
    ControllerVolume,
    /// <summary>A Storage Spaces virtual disk (mirror / parity across physical disks).</summary>
    StorageSpace,
    /// <summary>A Windows dynamic disk, which may hold mirrored, striped or RAID-5 volumes.</summary>
    DynamicDisk,
    /// <summary>A Linux software RAID (md) member partition.</summary>
    LinuxMdMember,
    /// <summary>A partition of a Storage Spaces pool member (the pool's own data).</summary>
    SpacesPoolMember,
}

public sealed record RaidFinding(int DiskNumber, RaidKind Kind, ulong? PartitionOffset)
{
    /// <summary>Localization key of the explanation, "Raid.&lt;Kind&gt;".</summary>
    public string Key => "Raid." + Kind;
}

/// <summary>
/// Recognises RAID arrangements from what Windows reports, so the app can warn before a change: editing one member of
/// an array (or a controller volume's members) can break the whole array. Detection only — RAID is never built or changed.
/// </summary>
public static class RaidDetection
{
    public static readonly Guid LinuxRaid = new("A19D880F-05FC-4D3B-A006-743F0F84911E");
    public static readonly Guid SpacesPartition = new("E75CAF8F-F680-4CEE-AFA3-B001E56EFC2D");
    public const byte MbrLinuxRaid = 0xFD;

    public static IReadOnlyList<RaidFinding> Detect(StorageInventory inv)
    {
        var list = new List<RaidFinding>();
        foreach (var d in inv.Disks)
        {
            if (d.Bus == BusKind.Raid) list.Add(new(d.Number, RaidKind.ControllerVolume, null));
            if (d.Bus == BusKind.Spaces) list.Add(new(d.Number, RaidKind.StorageSpace, null));
            if (d.IsDynamic) list.Add(new(d.Number, RaidKind.DynamicDisk, null));
            foreach (var p in d.Partitions)
            {
                if (p.GptType == LinuxRaid || p.MbrType == MbrLinuxRaid) list.Add(new(d.Number, RaidKind.LinuxMdMember, p.OffsetBytes));
                else if (p.GptType == SpacesPartition) list.Add(new(d.Number, RaidKind.SpacesPoolMember, p.OffsetBytes));
            }
        }
        return list;
    }

    /// <summary>Whether changes to this disk need the "member of an array" warning.</summary>
    public static bool IsArrayMember(DiskInfo d) =>
        d.IsDynamic || d.Partitions.Any(p => p.GptType == LinuxRaid || p.MbrType == MbrLinuxRaid || p.GptType == SpacesPartition);
}

using Lasteast.Core.Models;
using Lasteast.Core.Operations;

namespace Lasteast.Core.Migration;

public sealed record CloneFitPlan(IReadOnlyList<DiskOperation> Preparation, PartitionInfo? Shrunk, ulong NewSize, ulong NeededBytes)
{
    public bool Fits => Preparation.Count == 0 && NeededBytes == 0;
    public bool Possible => Preparation.Count > 0;
}

/// <summary>
/// Clone to a smaller disk: when the source's partitions end beyond the destination, one NTFS data partition of the
/// source is shrunk (its used data plus headroom is kept) and the partitions after it move left, so the whole layout
/// fits. These steps change the source and are applied first, on their own; the clone is added afterwards.
/// </summary>
public static class CloneFitPlanner
{
    private const ulong MiB = 1024 * 1024;
    public const ulong Headroom = 2UL * 1024 * MiB;

    public static ulong UsableEnd(DiskInfo src, DiskInfo dest) =>
        src.Style == PartitionStyle.Gpt ? dest.SizeBytes - LayoutSimulator.GptTailBytes(dest) : Math.Min(dest.SizeBytes, LayoutSimulator.Mbr2TiB);

    public static CloneFitPlan Plan(DiskInfo src, DiskInfo dest)
    {
        var parts = src.Partitions.Where(p => p.Role != PartitionRole.MbrExtended && p.SizeBytes > 0).OrderBy(p => p.OffsetBytes).ToList();
        if (parts.Count == 0) return new(Array.Empty<DiskOperation>(), null, 0, 0);
        var lastEnd = parts.Max(p => p.EndBytes);
        var usableEnd = UsableEnd(src, dest) / MiB * MiB;
        if (lastEnd <= usableEnd) return new(Array.Empty<DiskOperation>(), null, 0, 0);
        var need = (lastEnd - usableEnd + MiB - 1) / MiB * MiB;
        if (parts.Any(p => p.Role == PartitionRole.MbrLogical)) return new(Array.Empty<DiskOperation>(), null, 0, need);

        // the last partition that can give up enough space: fewest partitions to move
        foreach (var p in Enumerable.Reverse(parts))
        {
            if (p.Volume is not { FileSystem: "NTFS", UsedBytes: { } used, AccessError: null } || p.Role != PartitionRole.BasicData || p.IsServicePartition) continue;
            var floor = Math.Max(LayoutSimulator.MinShrinkSize(p), (used + Headroom + MiB - 1) / MiB * MiB);
            if (p.SizeBytes < need || p.SizeBytes - need < floor) continue;
            var newSize = (p.SizeBytes - need) / MiB * MiB;
            var prep = new List<DiskOperation> { new ResizePartitionOp(src.Number, p.OffsetBytes, newSize) };
            var cursor = p.OffsetBytes + newSize;
            foreach (var t in parts.Where(x => x.OffsetBytes > p.OffsetBytes))
            {
                var to = Math.Max(cursor, t.OffsetBytes - need) / MiB * MiB;
                if (to < cursor) to = (cursor + MiB - 1) / MiB * MiB;
                if (to != t.OffsetBytes) prep.Add(new MovePartitionOp(src.Number, t.OffsetBytes, to, t.SizeBytes));
                cursor = to + t.SizeBytes;
            }
            if (cursor > usableEnd) continue;
            var sim = LayoutSimulator.Simulate(src, prep);
            if (sim.IsValid) return new(prep, p, newSize, need);
        }
        return new(Array.Empty<DiskOperation>(), null, 0, need);
    }
}

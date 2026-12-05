using Lasteast.Core.Migration;
using Lasteast.Core.Models;
using Lasteast.Core.Operations;
using Lasteast.Core.RawDisk;

namespace Lasteast.Tests;

public static class MigrationTests
{
    private const ulong MiB = 1024 * 1024, GiB = 1024 * MiB;

    /// <summary>Sample inventory with 130 GiB used on C: and an empty disk of <paramref name="destGiB"/> as disk 5.</summary>
    private static StorageInventory With(ulong destGiB)
    {
        var inv = Fixtures.Real();
        var disks = inv.Disks.Select(d => d with
        {
            Partitions = d.Partitions.Select(p => p.Volume?.IsWindowsVolume == true
                ? p with { Volume = p.Volume with { FreeBytes = p.SizeBytes - 130 * GiB } } : p).ToList(),
        }).ToList();
        disks.Add(new DiskInfo { Number = 5, DevicePath = "x", Model = "New SSD", SizeBytes = destGiB * GiB, Style = PartitionStyle.Raw, Bus = BusKind.FileBackedVirtual, Partitions = new List<PartitionInfo>() });
        return inv with { Disks = disks };
    }

    [Test]
    public static void System_partitions_are_esp_msr_windows_and_recovery()
    {
        var sys = OsMigrationPlanner.SystemPartitionsOf(Fixtures.Disk(Fixtures.Real(), 0));
        Assert.Equal(4, sys.Count);
        Assert.True(sys.Select(p => p.Role).SequenceEqual(new[] { PartitionRole.EfiSystem, PartitionRole.MicrosoftReserved, PartitionRole.BasicData, PartitionRole.Recovery }));
    }

    [Test]
    public static void Large_destination_fits_and_replace_mode_keeps_ids_without_boot_step()
    {
        var plan = OsMigrationPlanner.Plan(With(2000), 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.Fits, plan.Fit);
        var clone = (CloneDiskOp)plan.Migration.Single();
        Assert.True(!clone.NewIdentifiers && clone.Verify && clone.Mode == CloneMode.UsedSpace);
        Assert.Equal(4, clone.OnlyPartitions!.Count);
    }

    [Test]
    public static void Keep_both_mode_adds_boot_preparation_and_validates_as_a_queue()
    {
        var inv = With(2000);
        var plan = OsMigrationPlanner.Plan(inv, 5, MigrationTarget.KeepBoth);
        Assert.Equal(MigrationFit.Fits, plan.Fit);
        Assert.Equal(2, plan.Migration.Count);
        Assert.True(plan.Migration[0] is CloneDiskOp { NewIdentifiers: true } && plan.Migration[1] is PrepareBootOp);
        var q = new OperationQueue();
        q.Rebase(inv);
        foreach (var op in plan.Migration) Assert.True(q.TryAdd(op).All(i => !i.IsError), op.ToString());
        Assert.True(q.IsValid);
    }

    [Test]
    public static void Smaller_destination_needs_shrink_and_recovery_move_first()
    {
        var inv = With(500);
        var plan = OsMigrationPlanner.Plan(inv, 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.NeedsPreparation, plan.Fit);
        Assert.Equal(0, plan.Migration.Count);
        Assert.True(plan.Preparation[0] is ResizePartitionOp && plan.Preparation[1] is MovePartitionOp);
        var sim = LayoutSimulator.Simulate(Fixtures.Disk(inv, 0), plan.Preparation);
        Assert.True(sim.IsValid, string.Join(",", sim.AllIssues.Select(i => i.Key)));

        // after applying the preparation, the plan fits
        var prepared = inv with { Disks = inv.Disks.Select(d => d.Number == 0 ? sim.After : d).ToList() };
        var again = OsMigrationPlanner.Plan(prepared, 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.Fits, again.Fit);
        Assert.True(again.RequiredBytes <= 500 * GiB);
    }

    [Test]
    public static void Too_small_destination_is_refused()
    {
        var plan = OsMigrationPlanner.Plan(With(100), 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.TooSmall, plan.Fit);
        Assert.True(plan.Issues.Any(i => i.IsError && i.Key == "Mig.Error.TooSmall"));
    }

    [Test]
    public static void Prepare_boot_refuses_running_windows_and_disks_without_esp()
    {
        var inv = Fixtures.Real();
        Assert.True(LayoutSimulator.Simulate(Fixtures.Disk(inv, 0), new[] { new PrepareBootOp(0) }).AllIssues.Any(i => i.Key == "Boot.Error.RunningSystem"));
        var gptNoEsp = Fixtures.Disk(inv, 0) with { IsWindowsDisk = false, IsBootDisk = false, Partitions = Fixtures.Disk(inv, 0).Partitions.Where(p => p.Role != PartitionRole.EfiSystem).ToList() };
        Assert.True(LayoutSimulator.Simulate(gptNoEsp, new[] { new PrepareBootOp(0) }).AllIssues.Any(i => i.Key == "Boot.Error.NoEsp"));
    }
    /// <summary>Disk 0 of <see cref="With"/> with C: ending <paramref name="dataGiB"/> earlier and an NTFS data partition in that space, between C: and Recovery.</summary>
    private static StorageInventory WithDataBetween(ulong destGiB, ulong dataGiB, ulong usedOnCGiB = 130)
    {
        var inv = With(destGiB);
        var d0 = Fixtures.Disk(inv, 0);
        var c = d0.Partitions.First(p => p.Volume?.IsWindowsVolume == true);
        var newC = c with { SizeBytes = c.SizeBytes - dataGiB * GiB, Volume = c.Volume! with { CapacityBytes = c.SizeBytes - dataGiB * GiB, FreeBytes = c.SizeBytes - dataGiB * GiB - usedOnCGiB * GiB } };
        var data = c with
        {
            PartitionNumber = d0.Partitions.Max(p => p.PartitionNumber) + 1, OffsetBytes = newC.EndBytes, SizeBytes = dataGiB * GiB, GptId = Guid.NewGuid(),
            Volume = c.Volume! with { IsWindowsVolume = false, DriveLetter = 'E', VolumeGuidPath = @"\\?\Volume{0e000000-0000-0000-0000-00000000000e}\", CapacityBytes = dataGiB * GiB, FreeBytes = dataGiB * GiB / 2 },
        };
        var parts = d0.Partitions.Select(p => ReferenceEquals(p, c) ? newC : p).Append(data).OrderBy(p => p.OffsetBytes).ToList();
        return inv with { Disks = inv.Disks.Select(d => d.Number == 0 ? d0 with { Partitions = parts } : d).ToList() };
    }

    [Test]
    public static void Data_partition_between_windows_and_recovery_stays_and_recovery_moves_in_front_of_it()
    {
        var inv = WithDataBetween(500, 300);
        var d0 = Fixtures.Disk(inv, 0);
        var dataPart = d0.Partitions.First(p => p.Volume?.DriveLetter == 'E');
        var plan = OsMigrationPlanner.Plan(inv, 5, MigrationTarget.ReplaceOldDisk);
        Assert.True(plan.Fit == MigrationFit.NeedsPreparation, plan.Fit + ": " + string.Join(",", plan.Issues.Select(i => i.Key)));
        Assert.True(plan.LeftBehind.Contains(dataPart));
        Assert.True(plan.Preparation.All(o => o is not MovePartitionOp m || m.OffsetBytes != dataPart.OffsetBytes), "the data partition must not move");
        var sim = LayoutSimulator.Simulate(d0, plan.Preparation);
        Assert.True(sim.IsValid, string.Join(",", sim.AllIssues.Select(i => i.Key)));
        var rec = sim.After.Partitions.Single(p => p.Role == PartitionRole.Recovery);
        Assert.True(rec.EndBytes <= dataPart.OffsetBytes, "Recovery now sits in front of the data partition");
        Assert.True(sim.After.Partitions.Any(p => p.OffsetBytes == dataPart.OffsetBytes && p.SizeBytes == dataPart.SizeBytes));

        var prepared = inv with { Disks = inv.Disks.Select(d => d.Number == 0 ? sim.After : d).ToList() };
        var again = OsMigrationPlanner.Plan(prepared, 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.Fits, again.Fit);
        Assert.True(again.RequiredBytes <= 500 * GiB);
        Assert.Equal(4, ((CloneDiskOp)again.Migration.Single()).OnlyPartitions!.Count);
    }

    [Test]
    public static void Data_partition_right_behind_a_full_windows_partition_is_refused_with_advice()
    {
        // C: keeps only 133 GiB with 130 GiB used: no room for 4 GiB head-room plus Recovery in front of the data partition
        var inv = WithDataBetween(500, Fixtures.Disk(With(500), 0).Partitions.First(p => p.Volume?.IsWindowsVolume == true).SizeBytes / GiB - 133);
        var plan = OsMigrationPlanner.Plan(inv, 5, MigrationTarget.ReplaceOldDisk);
        Assert.Equal(MigrationFit.Invalid, plan.Fit);
        Assert.True(plan.Issues.Any(i => i.IsError && i.Key == "Mig.Error.Layout"));
        Assert.Equal(0, plan.Preparation.Count);
    }
}

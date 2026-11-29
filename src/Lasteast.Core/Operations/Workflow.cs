using System.Text.Json;
using System.Text.Json.Serialization;
using Lasteast.Core.Models;

namespace Lasteast.Core.Operations;

/// <summary>A disk the workflow was planned on: loading onto a different disk is reported before anything is queued.</summary>
public sealed record WorkflowDisk(int Number, string Identity, string? Model, ulong SizeBytes);

public sealed record WorkflowStep(string Type, JsonElement Data);

/// <summary>A saved pending-operation queue (technician workflow). It holds plans only; loading always re-simulates every step.</summary>
public sealed record WorkflowFile(int Version, string Name, DateTimeOffset Created, IReadOnlyList<WorkflowDisk> Disks, IReadOnlyList<WorkflowStep> Steps);

public sealed record WorkflowDiskMismatch(int Number, string? PlannedModel, ulong PlannedSize, bool Missing);

public static class Workflows
{
    public const int CurrentVersion = 1;
    public const string Extension = ".lpworkflow";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        IncludeFields = true, // value tuples (restore table partitions)
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Only the operation records of this library can be loaded: a file can never name an arbitrary .NET type.</summary>
    private static readonly IReadOnlyDictionary<string, Type> Known = typeof(DiskOperation).Assembly.GetTypes()
        .Where(t => !t.IsAbstract && typeof(DiskOperation).IsAssignableFrom(t))
        .ToDictionary(t => t.Name, StringComparer.Ordinal);

    public static string Save(string name, IReadOnlyList<DiskOperation> ops, StorageInventory? inventory)
    {
        var disks = ops.SelectMany(Disks).Distinct()
            .Select(n => inventory?.Disks.FirstOrDefault(d => d.Number == n))
            .Where(d => d is not null)
            .Select(d => new WorkflowDisk(d!.Number, DiskFingerprint.Identity(d), d.Model, d.SizeBytes))
            .ToList();
        var steps = ops.Select(o => new WorkflowStep(o.GetType().Name, JsonSerializer.SerializeToElement(o, o.GetType(), Options))).ToList();
        return JsonSerializer.Serialize(new WorkflowFile(CurrentVersion, name, DateTimeOffset.Now, disks, steps), Options);
    }

    /// <summary>Parses a workflow file. Throws <see cref="FormatException"/> for an unknown version or operation type.</summary>
    public static (WorkflowFile File, IReadOnlyList<DiskOperation> Operations) Load(string json)
    {
        WorkflowFile? file;
        try { file = JsonSerializer.Deserialize<WorkflowFile>(json, Options); }
        catch (JsonException ex) { throw new FormatException(ex.Message, ex); }
        if (file is null || file.Steps is null) throw new FormatException("empty workflow");
        if (file.Version > CurrentVersion) throw new FormatException($"workflow version {file.Version} is newer than this app");
        var ops = new List<DiskOperation>();
        foreach (var s in file.Steps)
        {
            if (!Known.TryGetValue(s.Type ?? "", out var type)) throw new FormatException($"unknown operation '{s.Type}'");
            try { ops.Add((DiskOperation)(s.Data.Deserialize(type, Options) ?? throw new FormatException($"empty '{s.Type}'"))); }
            catch (JsonException ex) { throw new FormatException($"'{s.Type}': {ex.Message}", ex); }
        }
        return (file with { Disks = file.Disks ?? Array.Empty<WorkflowDisk>() }, ops);
    }

    /// <summary>Disks of the plan that are missing or are a different disk now (other model, size or table identifiers).</summary>
    public static IReadOnlyList<WorkflowDiskMismatch> Mismatches(WorkflowFile file, StorageInventory inventory) =>
        file.Disks.Select(w => (w, live: inventory.Disks.FirstOrDefault(d => d.Number == w.Number)))
            .Where(x => x.live is null || DiskFingerprint.Identity(x.live) != x.w.Identity)
            .Select(x => new WorkflowDiskMismatch(x.w.Number, x.w.Model, x.w.SizeBytes, x.live is null))
            .ToList();

    /// <summary>Every disk an operation reads or writes.</summary>
    public static IEnumerable<int> Disks(DiskOperation op)
    {
        yield return op.DiskNumber;
        switch (op)
        {
            case CloneDiskOp c: yield return c.SourceDiskNumber; break;
            case CopyFilesOp f: yield return f.SourceDiskNumber; break;
            case CopyPartitionOp p: yield return p.SourceDiskNumber; break;
        }
    }
}

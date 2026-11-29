using System.Runtime.Versioning;
using Lasteast.Core.Abstractions;
using Lasteast.Core.Operations;

namespace Lasteast.Storage.Windows.Operations;

/// <summary>Windows Update cleanup with Microsoft's own DISM (never by deleting SoftwareDistribution files by hand).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSystemMaintenance : ISystemMaintenance
{
    public Task<string> ComponentCleanupAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        var (exit, output) = Tool.Run(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "dism.exe"),
            "/Online /Cleanup-Image /StartComponentCleanup", timeoutMs: 4 * 3600 * 1000);
        var tail = string.Join(" ", output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(2));
        if (exit != 0) throw new OperationFailedException("Clean.WuFailed", tail);
        return tail;
    }, ct);
}

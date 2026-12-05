using Lasteast.Core.Models;

namespace Lasteast.Core.Abstractions;

/// <summary>
/// Read-only storage detection layer. Implementations must never write to any disk.
/// </summary>
public interface IStorageInventoryProvider
{
    Task<StorageInventory> GetInventoryAsync(CancellationToken cancellationToken = default);
}

public interface IPrivilegeService
{
    bool IsElevated { get; }
    /// <summary>Relaunches the application elevated (UAC prompt). Returns false if the user declined.</summary>
    bool TryRestartElevated(string[] args);
}

public interface IAppLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}

/// <summary>Read-only file-system checks (chkdsk without /f): nothing is changed.</summary>
public interface IFileSystemTools
{
    /// <summary>Scans the volume and returns the tool's report.</summary>
    Task<string> CheckAsync(PartitionInfo partition, CancellationToken ct = default);
}

public sealed class NullFileSystemTools : IFileSystemTools
{
    public Task<string> CheckAsync(PartitionInfo partition, CancellationToken ct = default) => Task.FromResult("");
}

/// <summary>Microsoft-supported maintenance tasks (DISM).</summary>
public interface ISystemMaintenance
{
    /// <summary>DISM /Online /Cleanup-Image /StartComponentCleanup: removes superseded Windows Update components. Returns the tool's last lines.</summary>
    Task<string> ComponentCleanupAsync(CancellationToken ct = default);
}

/// <summary>Start-with-Windows registration for the current user.</summary>
public interface IStartupRegistration
{
    bool IsEnabled { get; }
    void Set(bool enabled);
}

/// <summary>A per-user scheduled check that runs while the app is closed (Windows Task Scheduler).</summary>
public interface IBackgroundMonitorRegistration
{
    bool IsEnabled { get; }
    void Set(bool enabled, int intervalMinutes);
}

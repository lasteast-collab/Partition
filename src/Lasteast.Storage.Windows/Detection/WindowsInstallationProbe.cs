using System.Runtime.Versioning;
using Lasteast.Core.Models;
using Lasteast.Core.Rescue;
using Microsoft.Win32;

namespace Lasteast.Storage.Windows.Detection;

/// <summary>
/// Finds installed Windows systems on the mounted volumes (Module 39 §4). Hive files are opened read-only with full
/// sharing; the hives of the running Windows are locked by the kernel, so for it the live registry is read instead.
/// Only SOFTWARE and SYSTEM are read.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsInstallationProbe : IWindowsInstallationScanner
{
    public IReadOnlyList<WindowsInstallation> Scan(StorageInventory inventory, Func<VolumeInfo, bool>? encrypted = null, CancellationToken ct = default)
    {
        var list = new List<WindowsInstallation>();
        foreach (var c in WindowsInstallations.Candidates(inventory, encrypted))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var running = c.IsRunningSystem || string.Equals(Path.GetPathRoot(Environment.SystemDirectory), c.Root, StringComparison.OrdinalIgnoreCase);
                var found = WindowsInstallations.Inspect(c with { IsRunningSystem = running }, new VolumeFiles(c.Root),
                    running ? new LiveRegistry("SOFTWARE") : null, running ? new LiveRegistry("SYSTEM") : null);
                if (found is not null) list.Add(found);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    private sealed class VolumeFiles(string root) : IInstallFiles
    {
        public bool Exists(string relativePath)
        {
            var p = Path.Combine(root, relativePath);
            return File.Exists(p) || Directory.Exists(p);
        }

        public IRegistrySource? Hive(string relativePath)
        {
            try
            {
                using var fs = new FileStream(Path.Combine(root, relativePath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length is < 8192 or > 1L << 30) return null;
                var data = new byte[fs.Length];
                fs.ReadExactly(data);
                return new OfflineHive(data);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException) { return null; }
        }
    }

    private sealed class LiveRegistry(string hive) : IRegistrySource
    {
        private RegistryKey? Open(string path)
        {
            try { return Registry.LocalMachine.OpenSubKey(hive + "\\" + path); }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { return null; }
        }

        public string? GetString(string keyPath, string valueName) { using var k = Open(keyPath); return k?.GetValue(valueName) as string; }
        public uint? GetDword(string keyPath, string valueName) { using var k = Open(keyPath); return k?.GetValue(valueName) is int i ? unchecked((uint)i) : null; }
        public IReadOnlyList<string> SubKeys(string keyPath)
        {
            using var k = Open(keyPath);
            try { return k?.GetSubKeyNames() ?? Array.Empty<string>(); }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return Array.Empty<string>(); }
        }
    }
}

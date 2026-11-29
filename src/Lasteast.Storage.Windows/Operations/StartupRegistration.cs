using System.Runtime.Versioning;
using Lasteast.Core.Abstractions;
using Microsoft.Win32;

namespace Lasteast.Storage.Windows.Operations;

/// <summary>HKCU\...\Run entry (current user only, no elevation, removed again when switched off).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsStartupRegistration : IStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LasteastPartition";
    private readonly string _exe;

    public WindowsStartupRegistration(string exePath) => _exe = exePath;

    public bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string s && s.Contains(_exe, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void Set(bool enabled)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
        if (enabled) k.SetValue(ValueName, $"\"{_exe}\" --minimized");
        else if (k.GetValue(ValueName) is not null) k.DeleteValue(ValueName);
    }
}

using System.Runtime.Versioning;
using Lasteast.Core.Abstractions;

namespace Lasteast.Storage.Windows.Operations;

/// <summary>
/// "Keep checking when the app is closed": a scheduled task in the current user's Task Scheduler library that starts
/// the app with <c>--monitor-once</c> (no window; one check; a notification for new problems; exits). No elevation, no
/// service; removed again when switched off or when the app is uninstalled.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BackgroundMonitorRegistration(string exePath) : IBackgroundMonitorRegistration
{
    public const string TaskName = @"Lasteast Partition\Monitor";

    public bool IsEnabled => Tool.Run("schtasks.exe", $"/Query /TN \"{TaskName}\"").Exit == 0;

    public void Set(bool enabled, int intervalMinutes)
    {
        if (!enabled)
        {
            if (IsEnabled) Check(Tool.Run("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F"));
            return;
        }
        var minutes = Math.Clamp(intervalMinutes, 15, 1439);
        // /RL LIMITED: runs with the user's normal rights; /IT: only while the user is signed in (notifications need a desktop)
        Check(Tool.Run("schtasks.exe", $"/Create /F /TN \"{TaskName}\" /SC MINUTE /MO {minutes} /RL LIMITED /IT /TR \"\\\"{exePath}\\\" --monitor-once\""));
    }

    private static void Check((int Exit, string Output) r)
    {
        if (r.Exit != 0) throw new IOException(r.Output.Length > 0 ? r.Output : $"schtasks exit {r.Exit}");
    }
}

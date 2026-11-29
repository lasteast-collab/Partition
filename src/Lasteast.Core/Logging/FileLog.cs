using Lasteast.Core.Abstractions;

namespace Lasteast.Core.Logging;

/// <summary>Append-only text log, one file per day, under %LOCALAPPDATA%\Lasteast\Partition\logs.</summary>
public sealed class FileLog : IAppLog
{
    private readonly string _directory;
    private readonly object _gate = new();

    public FileLog(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    public static string DefaultDirectory => Lasteast.Core.AppPaths.Logs;

    public string CurrentFile => Path.Combine(_directory, $"lasteast-{DateTime.Now:yyyy-MM-dd}.log");

    /// <summary>Deletes daily log files older than <paramref name="days"/> (0 = keep all). Returns how many were removed.</summary>
    public int Prune(int days, DateTime? now = null)
    {
        if (days <= 0) return 0;
        var limit = (now ?? DateTime.Now).Date.AddDays(-days);
        var removed = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(_directory, "lasteast-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(f)["lasteast-".Length..];
                if (DateTime.TryParseExact(name, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) && day < limit)
                    try { File.Delete(f); removed++; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return removed;
    }

    public void Info(string message) => Write("INFO ", message);
    public void Warn(string message) => Write("WARN ", message);
    public void Error(string message, Exception? ex = null) => Write("ERROR", ex is null ? message : $"{message}{Environment.NewLine}{ex}");

    private void Write(string level, string message)
    {
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {message}{Environment.NewLine}";
        lock (_gate)
        {
            try { File.AppendAllText(CurrentFile, line); }
            catch (IOException) { /* logging must never crash the app */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}

public sealed class NullLog : IAppLog
{
    public static readonly NullLog Instance = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}

using System.Security.Cryptography;

namespace Lasteast.Core.Rescue;

public sealed record ManifestCheck(int Files, int Missing, int Changed, IReadOnlyList<string> Problems)
{
    public bool Ok => Files > 0 && Missing == 0 && Changed == 0;
}

/// <summary>
/// Module 39 §9 — rescue media integrity: a SHA-256 list of every file on the media, written last, so the media (and
/// the rescue menu running from it) can check that nothing is missing or altered.
/// </summary>
public static class MediaManifest
{
    public const string RelativePath = @"Lasteast\media.sha256";

    public static string Create(string root, CancellationToken ct = default)
    {
        var lines = new List<string>();
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(root, f);
            // Windows adds and keeps changing its own files on every mounted volume (System Volume Information, $RECYCLE.BIN)
            if (Lasteast.Core.Files.TreeCopier.IsVolumeSystemEntry(rel.Split('\\', '/')[0])) continue;
            if (rel.Equals(RelativePath, StringComparison.OrdinalIgnoreCase) || rel.Replace('/', '\\').Equals(RelativePath, StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add($"{Hash(f)}  {rel.Replace('/', '\\')}");
        }
        return string.Join("\n", lines) + "\n";
    }

    public static void Write(string root, CancellationToken ct = default)
    {
        var path = Path.Combine(root, RelativePath.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Create(root, ct));
    }

    /// <summary>Re-reads every listed file from <paramref name="root"/> and compares it with the manifest.</summary>
    public static ManifestCheck Verify(string root, CancellationToken ct = default)
    {
        var path = Path.Combine(root, RelativePath.Replace('\\', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return new ManifestCheck(0, 0, 0, new[] { RelativePath });
        int files = 0, missing = 0, changed = 0;
        var problems = new List<string>();
        foreach (var line in File.ReadAllLines(path))
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length < 67 || line[64] != ' ') continue;
            var hash = line[..64];
            var rel = line[66..];
            var full = Path.Combine(root, rel.Replace('\\', Path.DirectorySeparatorChar));
            files++;
            if (!File.Exists(full)) { missing++; problems.Add(rel); continue; }
            if (!string.Equals(Hash(full), hash, StringComparison.OrdinalIgnoreCase)) { changed++; problems.Add(rel); }
        }
        return new ManifestCheck(files, missing, changed, problems);
    }

    private static string Hash(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
}

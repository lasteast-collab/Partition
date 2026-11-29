using System.Net.Http.Headers;
using System.Text.Json;

namespace Lasteast.Core.Updates;

public sealed record UpdateInfo(Version Latest, string Tag, string PageUrl, bool IsNewer, string? Notes);

/// <summary>
/// Asks GitHub for the latest published release. Off by default (privacy): nothing is sent except the request itself,
/// and nothing is downloaded or installed — the user opens the release page.
/// </summary>
public static class UpdateChecker
{
    public const string Repository = "lasteast-collab/Partition";
    public static string ReleasesApi => $"https://api.github.com/repos/{Repository}/releases/latest";

    /// <summary>"v0.9.2-preview.3" → 0.9.2 (pre-release suffix ignored).</summary>
    public static Version? ParseTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim().TrimStart('v', 'V');
        var cut = t.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) t = t[..cut];
        if (!t.Contains('.')) t += ".0";
        return Version.TryParse(t, out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;
    }

    public static UpdateInfo? Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
        var v = ParseTag(tag);
        if (v is null) return null;
        var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
        if (url is null || !url.StartsWith("https://github.com/" + Repository + "/", StringComparison.OrdinalIgnoreCase)) url = $"https://github.com/{Repository}/releases";
        var notes = root.TryGetProperty("body", out var b) ? b.GetString() : null;
        if (notes is { Length: > 600 }) notes = notes[..600] + "…";
        var cur = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
        return new UpdateInfo(v, tag!, url, v > cur, notes);
    }

    public static async Task<UpdateInfo?> CheckAsync(Version current, HttpClient? http = null, CancellationToken ct = default)
    {
        var client = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("LasteastPartition", current.ToString(3)));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"GitHub answered {(int)resp.StatusCode}");
            return Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false), current);
        }
        finally { if (http is null) client.Dispose(); }
    }
}

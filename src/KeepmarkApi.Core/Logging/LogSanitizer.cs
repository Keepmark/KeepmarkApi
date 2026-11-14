using System.Text.RegularExpressions;

namespace KeepmarkApi.Logging;

/// <summary>Server-side redaction gate. Sync IDs are bearer tokens (capability
/// URLs) and must never land in logs in full. Mirrors the Keepmark client
/// LogSanitizer policy: truncate, never drop the log line.</summary>
public static partial class LogSanitizer
{
    [GeneratedRegex("[0-9a-fA-F]{32}")]
    private static partial Regex SyncIdRegex();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex DashedSyncIdRegex();

    /// <summary>43 base64url chars at the start of a path segment, not followed
    /// by another base64url char: a handoff ID, also when a client appends
    /// padding or an encoded character (<c>…=</c>, <c>…%3D</c>).</summary>
    [GeneratedRegex("(?<=/)[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])")]
    private static partial Regex HandoffIdRegex();

    public static string SyncId(string? syncId)
    {
        if (string.IsNullOrEmpty(syncId) || syncId.Length <= 8)
        {
            return "…";
        }

        return $"{syncId[..4]}…{syncId[^2..]}";
    }

    public static string Path(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        path = HandoffIdRegex().Replace(path, m => SyncId(m.Value));
        path = DashedSyncIdRegex().Replace(path, m => SyncId(m.Value));
        return SyncIdRegex().Replace(path, m => SyncId(m.Value));
    }
}

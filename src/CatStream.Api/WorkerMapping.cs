namespace CatStream.Api;

public static class WorkerMapping
{
    public static string? MapKind(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var value = location.ToLowerInvariant();
        string? best = null;
        var bestAt = int.MaxValue;
        foreach (var word in new[] { "food", "water", "room" })
        {
            var at = value.IndexOf(word, StringComparison.Ordinal);
            if (at >= 0 && at < bestAt)
            {
                bestAt = at;
                best = word;
            }
        }

        return best;
    }

    public static string? ResolveKind(
        string cameraId,
        string? role,
        string? location,
        IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.TryGetValue(cameraId, out var configured))
        {
            return configured;
        }

        if (NormalizeKind(role) is { } fromRole)
        {
            return fromRole;
        }

        return MapKind(location);
    }

    public static string? NormalizeKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var value = kind.Trim().ToLowerInvariant();
        return value is "food" or "water" or "room" ? value : null;
    }

    /// <summary>
    /// A missing heartbeat is unknown. A heartbeat older than <paramref name="maxAge"/>
    /// is offline, including when <paramref name="connected"/> is still true.
    /// A null <paramref name="maxAge"/> trusts the connected flag.
    /// </summary>
    public static string MapStatus(bool? connected, DateTimeOffset? updatedAt, DateTimeOffset now, TimeSpan? maxAge)
    {
        if (connected is null || updatedAt is null)
        {
            return "unknown";
        }

        if (maxAge is { } age && now - updatedAt.Value > age)
        {
            return "offline";
        }

        return connected.Value ? "online" : "offline";
    }

    public static string ToLabel(string cat, string activity)
    {
        return string.Concat(cat, "_", activity).ToLowerInvariant();
    }
}

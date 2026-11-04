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
        var foodAt = value.IndexOf("food", StringComparison.Ordinal);
        var waterAt = value.IndexOf("water", StringComparison.Ordinal);
        if (foodAt < 0 && waterAt < 0)
        {
            return null;
        }

        if (foodAt >= 0 && (waterAt < 0 || foodAt <= waterAt))
        {
            return "food";
        }

        return "water";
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

namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    private static IReadOnlyDictionary<string, string> ParseCameraKinds(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (text is null)
        {
            return map;
        }

        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0 || eq == entry.Length - 1)
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS entries must be id=kind.");
            }

            var id = entry[..eq].Trim();
            var kind = WorkerMapping.NormalizeKind(entry[(eq + 1)..]);
            if (!ProxyPath.IsCameraId(id) || kind is null)
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS entries must be id=food, id=water, or id=room.");
            }

            if (!map.TryAdd(id, kind))
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS lists an id more than once.");
            }
        }

        return map;
    }

    private static IReadOnlySet<string> ParseIdList(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ProxyPath.IsCameraId(id))
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_IDS contains an invalid id.");
            }

            set.Add(id);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_CAMERA_IDS is empty.");
        }

        return set;
    }

    private static TimeSpan? ParseStatusMaxAge(string? text)
    {
        var raw = text ?? DefaultStatusMaxAgeSeconds.ToString();
        if (!int.TryParse(raw, out var seconds) || seconds < 0)
        {
            throw new InvalidOperationException("CATSTREAM_STATUS_MAX_AGE_SECONDS must be a non-negative number of seconds.");
        }

        return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
    }
}

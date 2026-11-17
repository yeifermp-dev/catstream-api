namespace CatStream.Api;

public sealed partial class CatStreamSettings
{
    private static PushSettings LoadPush(IConfiguration configuration)
    {
        var enabled = ParseBool(Pick(configuration, "CATSTREAM_PUSH_ENABLED", "CatStream:PushEnabled"), false, "CATSTREAM_PUSH_ENABLED");
        var activities = ParseActivities(Pick(configuration, "CATSTREAM_PUSH_ACTIVITIES", "CatStream:PushActivities"));
        var cameras = ParsePushCameras(Pick(configuration, "CATSTREAM_PUSH_CAMERAS", "CatStream:PushCameras"));
        var minInterval = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_MIN_INTERVAL_SECONDS", "CatStream:PushMinIntervalSeconds"),
            PushSettings.DefaultMinIntervalSeconds,
            "CATSTREAM_PUSH_MIN_INTERVAL_SECONDS",
            allowZero: true);
        var poll = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_POLL_SECONDS", "CatStream:PushPollSeconds"),
            PushSettings.DefaultPollSeconds,
            "CATSTREAM_PUSH_POLL_SECONDS",
            allowZero: false);
        var receiptDelay = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS", "CatStream:PushReceiptDelaySeconds"),
            PushSettings.DefaultReceiptDelaySeconds,
            "CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS",
            allowZero: true);
        var expoAccessToken = Pick(configuration, "CATSTREAM_EXPO_ACCESS_TOKEN", "CatStream:ExpoAccessToken");
        return new PushSettings(
            enabled,
            activities,
            cameras,
            TimeSpan.FromSeconds(minInterval),
            TimeSpan.FromSeconds(poll),
            TimeSpan.FromSeconds(receiptDelay),
            expoAccessToken);
    }

    private static IReadOnlySet<string> ParseActivities(string? text)
    {
        if (text is null)
        {
            return new HashSet<string>(StringComparer.Ordinal) { "eating" };
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var activity in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (activity is not ("eating" or "drinking"))
            {
                throw new InvalidOperationException("CATSTREAM_PUSH_ACTIVITIES must list eating, drinking, or both.");
            }

            set.Add(activity);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_PUSH_ACTIVITIES is empty.");
        }

        return set;
    }

    private static IReadOnlySet<string> ParsePushCameras(string? text)
    {
        if (text is null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ProxyPath.IsCameraId(id))
            {
                throw new InvalidOperationException("CATSTREAM_PUSH_CAMERAS contains an invalid id.");
            }

            set.Add(id);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_PUSH_CAMERAS is empty.");
        }

        return set;
    }
}

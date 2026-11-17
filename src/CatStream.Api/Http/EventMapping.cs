namespace CatStream.Api;

internal static class EventMapping
{
    public static EventResponse ToEvent(EventRow row)
    {
        CorrectionResponse? correction = null;
        if (row.CorrectionStatus is not null && row.CorrectionUpdatedAt is { } updated)
        {
            correction = new CorrectionResponse(row.CorrectionLabel, row.CorrectionStatus, ToOffset(updated));
        }

        return new EventResponse(
            row.Id,
            row.CameraId,
            WorkerMapping.ToLabel(row.Cat, row.Activity),
            row.Cat,
            row.Activity,
            row.Confidence,
            ToOffset(row.StartedAt),
            row.EndedAt is { } ended ? ToOffset(ended) : null,
            row.PredictedLabel,
            row.SnapshotConfidence,
            row.HasSnapshot,
            correction);
    }

    public static DateTimeOffset ToOffset(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return new DateTimeOffset(utc);
    }
}

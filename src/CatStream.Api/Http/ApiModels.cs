namespace CatStream.Api;

public sealed record CameraResponse(
    string Id,
    string Name,
    string? Kind,
    string Status,
    DateTimeOffset? LastSeenAt,
    string HlsUrl);

public sealed record EventResponse(
    Guid Id,
    string CameraId,
    string Label,
    string? Cat,
    string Activity,
    double? Confidence,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? PredictedLabel,
    double? SnapshotConfidence,
    bool HasSnapshot,
    CorrectionResponse? Correction);

public sealed record CorrectionResponse(string? Label, string Status, DateTimeOffset UpdatedAt);

public sealed record LabelsResponse(IReadOnlyList<string> Labels);

public sealed record DailyStatsResponse(string Date, string Timezone, IReadOnlyList<CatCountResponse> Cats);

public sealed record CatCountResponse(string Cat, int Eating, int Drinking);

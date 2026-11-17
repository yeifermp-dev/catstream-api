namespace CatStream.Api;

public sealed class CameraRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    public string? Role { get; set; }
    public bool? Connected { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public sealed class EventRow
{
    public Guid Id { get; set; }
    public string CameraId { get; set; } = "";
    public string Cat { get; set; } = "";
    public string Activity { get; set; } = "";
    public double? Confidence { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public string? PredictedLabel { get; set; }
    public double? SnapshotConfidence { get; set; }
    public bool HasSnapshot { get; set; }
    public string? CorrectionLabel { get; set; }
    public string? CorrectionStatus { get; set; }
    public DateTime? CorrectionUpdatedAt { get; set; }
}

public sealed record EventDeleteResult(int Deleted, IReadOnlyList<string> SnapshotPaths);

public sealed class CorrectionRow
{
    public string? Label { get; set; }
    public string Status { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

public sealed class CatCountRow
{
    public string Cat { get; set; } = "";
    public long Eating { get; set; }
    public long Drinking { get; set; }
}

using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
    public async Task<IReadOnlyList<EventRow>> GetEventsAsync(
        string? cameraId,
        DateTime? beforeUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var shape = await DescribeEventsAsync(connection, cancellationToken);
        var rows = await connection.QueryAsync<EventRow>(new CommandDefinition(
            $"""
            SELECT {shape.Columns}
            FROM events e
            {shape.Join}
            WHERE (@CameraId::text IS NULL OR e.camera_id = @CameraId)
              AND (@Before::timestamptz IS NULL OR e.started_at < @Before)
            ORDER BY e.started_at DESC, e.id DESC
            LIMIT @Limit
            """,
            new { CameraId = cameraId, Before = beforeUtc, Limit = limit },
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<EventRow?> GetEventAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var shape = await DescribeEventsAsync(connection, cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<EventRow>(new CommandDefinition(
            $"""
            SELECT {shape.Columns}
            FROM events e
            {shape.Join}
            WHERE e.id = @Id
            """,
            new { Id = id },
            cancellationToken: cancellationToken));
    }

    public async Task<string?> GetSnapshotRelativePathAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var hasColumn = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = 'events'
                  AND column_name = 'snapshot_path'
            )
            """,
            cancellationToken: cancellationToken));
        if (!hasColumn)
        {
            return null;
        }

        return await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT snapshot_path FROM events WHERE id = @Id",
            new { Id = id },
            cancellationToken: cancellationToken));
    }

    private readonly record struct EventShape(string Columns, string Join);

    private static async Task<EventShape> DescribeEventsAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var columns = (await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT column_name
            FROM information_schema.columns
            WHERE table_schema = 'public'
              AND table_name = 'events'
              AND column_name = ANY(@Names)
            """,
            new { Names = new[] { "snapshot_path", "predicted_label", "snapshot_confidence" } },
            cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal);
        var corrections = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.tables
                WHERE table_schema = 'public'
                  AND table_name = 'event_corrections'
            )
            """,
            cancellationToken: cancellationToken));

        var predicted = columns.Contains("predicted_label") ? "e.predicted_label" : "NULL::text";
        var confidence = columns.Contains("snapshot_confidence")
            ? "e.snapshot_confidence::double precision"
            : "NULL::double precision";
        var hasSnapshot = columns.Contains("snapshot_path")
            ? "(NULLIF(btrim(e.snapshot_path), '') IS NOT NULL)"
            : "false";
        var join = "";
        var correctionLabel = "NULL::text";
        var correctionStatus = "NULL::text";
        var correctionUpdated = "NULL::timestamptz";
        if (corrections)
        {
            join = "LEFT JOIN event_corrections c ON c.event_id = e.id";
            correctionLabel = "c.label";
            correctionStatus = "c.status";
            correctionUpdated = "c.updated_at";
        }

        var select = $"""
            e.id, e.camera_id, e.cat, e.activity, e.confidence, e.started_at, e.ended_at,
            {predicted} AS predicted_label,
            {confidence} AS snapshot_confidence,
            {hasSnapshot} AS has_snapshot,
            {correctionLabel} AS correction_label,
            {correctionStatus} AS correction_status,
            {correctionUpdated} AS correction_updated_at
            """;
        return new EventShape(select, join);
    }
}

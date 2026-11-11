using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed class StreamCatalog
{
    private readonly NpgsqlDataSource? _dataSource;

    static StreamCatalog()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public StreamCatalog(NpgsqlDataSource? dataSource)
    {
        _dataSource = dataSource;
    }

    public bool HasDatabase => _dataSource is not null;

    public async Task<bool> CanConnectAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            return false;
        }

        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            var value = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: cancellationToken));
            return value == 1;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<CameraRow>> GetCamerasAsync(IReadOnlyCollection<string> cameraIds, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var hasRole = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = 'cameras'
                  AND column_name = 'role'
            )
            """,
            cancellationToken: cancellationToken));
        var sql = hasRole
            ? """
              SELECT c.id, c.name, c.location, c.role, s.connected, s.updated_at
              FROM cameras c
              LEFT JOIN camera_status s ON s.camera_id = c.id
              WHERE c.id = ANY(@Ids)
              ORDER BY c.id
              """
            : """
              SELECT c.id, c.name, c.location, s.connected, s.updated_at
              FROM cameras c
              LEFT JOIN camera_status s ON s.camera_id = c.id
              WHERE c.id = ANY(@Ids)
              ORDER BY c.id
              """;
        var rows = await connection.QueryAsync<CameraRow>(new CommandDefinition(
            sql,
            new { Ids = cameraIds.ToArray() },
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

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

    public async Task<EventDeleteResult> DeleteEventAsync(Guid id, CancellationToken cancellationToken)
    {
        return await DeleteAsync(id, cancellationToken);
    }

    public async Task<EventDeleteResult> DeleteAllEventsAsync(CancellationToken cancellationToken)
    {
        return await DeleteAsync(null, cancellationToken);
    }

    private async Task<EventDeleteResult> DeleteAsync(Guid? id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var paths = await SnapshotPathsAsync(connection, tx, id, cancellationToken);
        var deleted = await connection.ExecuteAsync(new CommandDefinition(
            id is null ? "DELETE FROM events" : "DELETE FROM events WHERE id = @Id",
            new { Id = id },
            tx,
            cancellationToken: cancellationToken));
        await tx.CommitAsync(cancellationToken);
        return new EventDeleteResult(deleted, paths);
    }

    private static async Task<IReadOnlyList<string>> SnapshotPathsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction tx,
        Guid? id,
        CancellationToken cancellationToken)
    {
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
            transaction: tx,
            cancellationToken: cancellationToken));
        if (!hasColumn)
        {
            return [];
        }

        var sql = id is null
            ? """
              SELECT snapshot_path
              FROM events
              WHERE NULLIF(btrim(snapshot_path), '') IS NOT NULL
              """
            : """
              SELECT snapshot_path
              FROM events
              WHERE id = @Id
                AND NULLIF(btrim(snapshot_path), '') IS NOT NULL
              """;
        var rows = await connection.QueryAsync<string>(new CommandDefinition(
            sql,
            new { Id = id },
            tx,
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<CorrectionRow?> UpsertCorrectionAsync(Guid eventId, string? label, string status, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM events WHERE id = @Id)",
            new { Id = eventId },
            cancellationToken: cancellationToken));
        if (!exists)
        {
            return null;
        }

        try
        {
            return await connection.QuerySingleAsync<CorrectionRow>(new CommandDefinition(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES (@EventId, @Label, @Status)
                ON CONFLICT (event_id) DO UPDATE
                SET label = EXCLUDED.label,
                    status = EXCLUDED.status,
                    updated_at = now()
                RETURNING label, status, updated_at
                """,
                new { EventId = eventId, Label = label, Status = status },
                cancellationToken: cancellationToken));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return null;
        }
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

    public async Task<IReadOnlyList<CatCountRow>> GetDailyCountsAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CatCountRow>(new CommandDefinition(
            """
            SELECT cat,
                   COUNT(*) FILTER (WHERE activity = 'eating') AS eating,
                   COUNT(*) FILTER (WHERE activity = 'drinking') AS drinking
            FROM events
            WHERE started_at >= @Start AND started_at < @End
            GROUP BY cat
            HAVING COUNT(*) FILTER (WHERE activity IN ('eating', 'drinking')) > 0
            ORDER BY cat
            """,
            new { Start = startUtc, End = endUtc },
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            throw new InvalidOperationException("Database is not configured.");
        }

        return await _dataSource.OpenConnectionAsync(cancellationToken);
    }
}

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

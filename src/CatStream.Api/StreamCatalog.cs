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
        var rows = await connection.QueryAsync<EventRow>(new CommandDefinition(
            """
            SELECT id, camera_id, cat, activity, confidence, started_at, ended_at
            FROM events
            WHERE (@CameraId::text IS NULL OR camera_id = @CameraId)
              AND (@Before::timestamptz IS NULL OR started_at < @Before)
            ORDER BY started_at DESC, id DESC
            LIMIT @Limit
            """,
            new { CameraId = cameraId, Before = beforeUtc, Limit = limit },
            cancellationToken: cancellationToken));
        return rows.AsList();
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
}

public sealed class CatCountRow
{
    public string Cat { get; set; } = "";
    public long Eating { get; set; }
    public long Drinking { get; set; }
}

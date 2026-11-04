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

    public async Task<IReadOnlyList<CameraStatusRow>> GetCameraStatusAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CameraStatusRow>(new CommandDefinition(
            """
            SELECT camera_id, status, last_seen_at
            FROM camera_status
            """,
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<EventRow>> GetEventsAsync(
        string? cameraId,
        DateTime? beforeUtc,
        long? beforeId,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<EventRow>(new CommandDefinition(
            """
            SELECT id, camera_id, label, confidence, started_at, ended_at
            FROM events
            WHERE (@CameraId::text IS NULL OR camera_id = @CameraId)
              AND (
                    @Before::timestamptz IS NULL
                    OR started_at < @Before
                    OR (@BeforeId::bigint IS NOT NULL AND started_at = @Before AND id < @BeforeId)
                  )
            ORDER BY started_at DESC, id DESC
            LIMIT @Limit
            """,
            new { CameraId = cameraId, Before = beforeUtc, BeforeId = beforeId, Limit = limit },
            cancellationToken: cancellationToken));
        return rows.AsList();
    }

    public async Task<IReadOnlyList<LabelCountRow>> GetLabelCountsAsync(
        DateTime startUtc,
        DateTime endUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<LabelCountRow>(new CommandDefinition(
            """
            SELECT label, COUNT(*) AS count
            FROM events
            WHERE started_at >= @Start AND started_at < @End
            GROUP BY label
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

public sealed class CameraStatusRow
{
    public string CameraId { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime? LastSeenAt { get; set; }
}

public sealed class EventRow
{
    public long Id { get; set; }
    public string CameraId { get; set; } = "";
    public string Label { get; set; } = "";
    public double? Confidence { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

public sealed class LabelCountRow
{
    public string Label { get; set; } = "";
    public long Count { get; set; }
}

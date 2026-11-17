using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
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
}

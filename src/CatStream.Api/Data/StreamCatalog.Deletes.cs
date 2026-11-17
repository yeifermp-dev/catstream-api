using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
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
}

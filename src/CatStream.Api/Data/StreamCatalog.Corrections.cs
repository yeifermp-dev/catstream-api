using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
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
}

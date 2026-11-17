using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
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
}

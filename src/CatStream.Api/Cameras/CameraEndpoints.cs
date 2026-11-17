using Npgsql;

namespace CatStream.Api;

public static class CameraEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/cameras", async (StreamCatalog catalog, CatStreamSettings settings, ILogger<StreamCatalog> logger, CancellationToken cancellationToken) =>
        {
            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var now = DateTimeOffset.UtcNow;
                var rows = await catalog.GetCamerasAsync(settings.VideoCameraIds, cancellationToken);
                var cameras = rows.Select(row =>
                {
                    DateTimeOffset? lastSeen = row.UpdatedAt is { } seen ? EventMapping.ToOffset(seen) : null;
                    return new CameraResponse(
                        row.Id,
                        row.Name,
                        WorkerMapping.ResolveKind(row.Id, row.Role, row.Location, settings.CameraKinds),
                        WorkerMapping.MapStatus(row.Connected, lastSeen, now, settings.StatusMaxAge),
                        lastSeen,
                        "/api/video/" + row.Id + "/index.m3u8");
                });
                return Results.Ok(cameras);
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "camera query failed");
                return ApiResults.DatabaseUnavailable();
            }
        });
    }
}

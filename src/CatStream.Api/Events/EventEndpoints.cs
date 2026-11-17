using System.Text.Json;
using Npgsql;

namespace CatStream.Api;

public static class EventEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/events", async (
            HttpRequest request,
            StreamCatalog catalog,
            ILogger<StreamCatalog> logger,
            CancellationToken cancellationToken) =>
        {
            if (!EventListQuery.TryRead(request, out var limit, out var cameraId, out var beforeUtc, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var rows = await catalog.GetEventsAsync(cameraId, beforeUtc, limit, cancellationToken);
                return Results.Ok(rows.Select(EventMapping.ToEvent));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "event query failed");
                return ApiResults.DatabaseUnavailable();
            }
        });

        api.MapGet("/events/{id:guid}", async (
            Guid id,
            StreamCatalog catalog,
            ILogger<StreamCatalog> logger,
            CancellationToken cancellationToken) =>
        {
            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var row = await catalog.GetEventAsync(id, cancellationToken);
                return row is null ? Results.NotFound() : Results.Ok(EventMapping.ToEvent(row));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "event query failed");
                return ApiResults.DatabaseUnavailable();
            }
        });

        api.MapGet("/events/{id:guid}/snapshot", async (
            Guid id,
            HttpContext context,
            StreamCatalog catalog,
            CatStreamSettings settings,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            string? relative;
            try
            {
                relative = await catalog.GetSnapshotRelativePathAsync(id, cancellationToken);
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Snapshot").LogWarning(ex, "snapshot lookup failed");
                return ApiResults.DatabaseUnavailable();
            }

            if (string.IsNullOrWhiteSpace(relative))
            {
                return Results.NotFound();
            }

            var opened = SnapshotFiles.Open(settings.SnapshotDir, relative);
            if (opened.Status == SnapshotFiles.OpenStatus.Denied)
            {
                loggerFactory.CreateLogger("CatStream.Snapshot").LogWarning(
                    "snapshot file is not readable for event {EventId}",
                    id);
                return Results.NotFound();
            }

            if (opened.Status == SnapshotFiles.OpenStatus.Rejected)
            {
                opened.Stream?.Dispose();
                return Results.BadRequest(new { error = "invalid snapshot" });
            }

            if (opened.Status != SnapshotFiles.OpenStatus.Opened || opened.Stream is null)
            {
                opened.Stream?.Dispose();
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "private";
            return Results.Stream(opened.Stream, "image/jpeg");
        });

        api.MapPut("/events/{id:guid}/correction", async (
            Guid id,
            HttpRequest request,
            StreamCatalog catalog,
            CatStreamSettings settings,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            CorrectionInput? input;
            try
            {
                input = await request.ReadFromJsonAsync<CorrectionInput>(cancellationToken);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "correction body is invalid" });
            }

            if (input is null)
            {
                return Results.BadRequest(new { error = "correction body is invalid" });
            }

            if (!CorrectionInput.TryNormalize(input, out var label, out var status, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (label is not null)
            {
                var loaded = LabelCatalog.Load(settings.LabelsPath);
                if (!loaded.Succeeded)
                {
                    return ApiResults.LabelsUnavailable(loggerFactory, loaded);
                }

                if (!loaded.Labels.Contains(label, StringComparer.Ordinal))
                {
                    return Results.BadRequest(new { error = "unknown label" });
                }
            }

            if (!catalog.HasDatabase)
            {
                loggerFactory.CreateLogger("CatStream.Corrections").LogWarning(
                    "correction upsert failed: {Reason}",
                    CorrectionFailures.NotConfigured);
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var saved = await catalog.UpsertCorrectionAsync(id, label, status, cancellationToken);
                if (saved is null)
                {
                    return Results.NotFound();
                }

                return Results.Ok(new CorrectionResponse(saved.Label, saved.Status, EventMapping.ToOffset(saved.UpdatedAt)));
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                loggerFactory.CreateLogger("CatStream.Corrections").LogWarning(
                    "correction upsert failed: {Reason}",
                    CorrectionFailures.Describe(ex));
                return Results.Json(
                    new { error = "event_corrections is unavailable" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Corrections").LogWarning(
                    "correction upsert failed: {Reason}",
                    CorrectionFailures.Describe(ex));
                return ApiResults.DatabaseUnavailable();
            }
        });

        api.MapDelete("/events/{id}", async (
            string id,
            StreamCatalog catalog,
            CatStreamSettings settings,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var eventId))
            {
                return Results.BadRequest(new { error = "id must be a uuid" });
            }

            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var deleted = await catalog.DeleteEventAsync(eventId, cancellationToken);
                if (deleted.Deleted == 0)
                {
                    return Results.NotFound();
                }

                SnapshotCleanup.Remove(settings.SnapshotDir, deleted.SnapshotPaths, loggerFactory);
                return Results.NoContent();
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Events").LogWarning(ex, "event delete failed");
                return ApiResults.DatabaseUnavailable();
            }
        });

        api.MapDelete("/events", async (
            HttpRequest request,
            StreamCatalog catalog,
            CatStreamSettings settings,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!string.Equals(request.Query["confirm"].ToString(), "all", StringComparison.Ordinal))
            {
                return Results.BadRequest(new { error = "confirm=all is required" });
            }

            if (!catalog.HasDatabase)
            {
                return ApiResults.DatabaseUnavailable();
            }

            try
            {
                var deleted = await catalog.DeleteAllEventsAsync(cancellationToken);
                SnapshotCleanup.Remove(settings.SnapshotDir, deleted.SnapshotPaths, loggerFactory);
                return Results.Ok(new { deleted = deleted.Deleted });
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Events").LogWarning(ex, "event delete failed");
                return ApiResults.DatabaseUnavailable();
            }
        });
    }
}

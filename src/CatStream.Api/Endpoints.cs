using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace CatStream.Api;

public static class Endpoints
{
    public static WebApplication MapCatStream(this WebApplication app)
    {
        app.MapGet("/health", async (StreamCatalog catalog, ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                if (await catalog.CanConnectAsync(timeout.Token))
                {
                    return Results.Ok(new { status = "ok", database = "ok" });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                loggerFactory.CreateLogger("CatStream.Health").LogWarning(ex, "database health check failed");
            }

            return Results.Json(new { status = "degraded", database = "error" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        var api = app.MapGroup("/api");

        api.MapGet("/cameras", async (StreamCatalog catalog, CatStreamSettings settings, ILogger<StreamCatalog> logger, CancellationToken cancellationToken) =>
        {
            if (!catalog.HasDatabase)
            {
                return DatabaseUnavailable();
            }

            try
            {
                var now = DateTimeOffset.UtcNow;
                var rows = await catalog.GetCamerasAsync(settings.VideoCameraIds, cancellationToken);
                var cameras = rows.Select(row =>
                {
                    DateTimeOffset? lastSeen = row.UpdatedAt is { } seen ? ToOffset(seen) : null;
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
                return DatabaseUnavailable();
            }
        });

        api.MapGet("/events", async (
            HttpRequest request,
            StreamCatalog catalog,
            ILogger<StreamCatalog> logger,
            CancellationToken cancellationToken) =>
        {
            if (!TryLimit(request, out var limit, out var limitError))
            {
                return Results.BadRequest(new { error = limitError });
            }

            string? cameraId = null;
            if (request.Query.ContainsKey("cameraId"))
            {
                cameraId = request.Query["cameraId"].ToString();
                if (!ProxyPath.IsCameraId(cameraId))
                {
                    return Results.BadRequest(new { error = "cameraId is invalid" });
                }
            }

            DateTime? beforeUtc = null;
            if (request.Query.ContainsKey("before"))
            {
                if (!DateTimeOffset.TryParse(
                        request.Query["before"],
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out var before))
                {
                    return Results.BadRequest(new { error = "before must be an ISO-8601 timestamp" });
                }

                beforeUtc = before.UtcDateTime;
            }

            if (!catalog.HasDatabase)
            {
                return DatabaseUnavailable();
            }

            try
            {
                var rows = await catalog.GetEventsAsync(cameraId, beforeUtc, limit, cancellationToken);
                return Results.Ok(rows.Select(ToEvent));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "event query failed");
                return DatabaseUnavailable();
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
                return DatabaseUnavailable();
            }

            try
            {
                var row = await catalog.GetEventAsync(id, cancellationToken);
                return row is null ? Results.NotFound() : Results.Ok(ToEvent(row));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "event query failed");
                return DatabaseUnavailable();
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
                return DatabaseUnavailable();
            }

            string? relative;
            try
            {
                relative = await catalog.GetSnapshotRelativePathAsync(id, cancellationToken);
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Snapshot").LogWarning(ex, "snapshot lookup failed");
                return DatabaseUnavailable();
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
                    return LabelsUnavailable(loggerFactory, loaded);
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
                return DatabaseUnavailable();
            }

            try
            {
                var saved = await catalog.UpsertCorrectionAsync(id, label, status, cancellationToken);
                if (saved is null)
                {
                    return Results.NotFound();
                }

                return Results.Ok(new CorrectionResponse(saved.Label, saved.Status, ToOffset(saved.UpdatedAt)));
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
                return DatabaseUnavailable();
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
                return DatabaseUnavailable();
            }

            try
            {
                var deleted = await catalog.DeleteEventAsync(eventId, cancellationToken);
                if (deleted.Deleted == 0)
                {
                    return Results.NotFound();
                }

                RemoveSnapshots(settings.SnapshotDir, deleted.SnapshotPaths, loggerFactory);
                return Results.NoContent();
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Events").LogWarning(ex, "event delete failed");
                return DatabaseUnavailable();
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
                return DatabaseUnavailable();
            }

            try
            {
                var deleted = await catalog.DeleteAllEventsAsync(cancellationToken);
                RemoveSnapshots(settings.SnapshotDir, deleted.SnapshotPaths, loggerFactory);
                return Results.Ok(new { deleted = deleted.Deleted });
            }
            catch (NpgsqlException ex)
            {
                loggerFactory.CreateLogger("CatStream.Events").LogWarning(ex, "event delete failed");
                return DatabaseUnavailable();
            }
        });

        api.MapGet("/labels", (CatStreamSettings settings, ILoggerFactory loggerFactory) =>
        {
            var loaded = LabelCatalog.Load(settings.LabelsPath);
            if (!loaded.Succeeded)
            {
                return LabelsUnavailable(loggerFactory, loaded);
            }

            return Results.Ok(new LabelsResponse(loaded.Labels));
        });

        api.MapGet("/stats/daily", async (
            HttpRequest request,
            StreamCatalog catalog,
            ILogger<StreamCatalog> logger,
            CancellationToken cancellationToken) =>
        {
            var dateText = request.Query["date"].ToString();
            var timeZoneId = request.Query["tz"].ToString();
            if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return Results.BadRequest(new { error = "date must be YYYY-MM-DD" });
            }

            if (string.IsNullOrWhiteSpace(timeZoneId))
            {
                return Results.BadRequest(new { error = "tz is required" });
            }

            if (!LocalDay.TryGetUtcRange(date, timeZoneId, out var startUtc, out var endUtc, out var error))
            {
                return Results.BadRequest(new { error });
            }

            if (!catalog.HasDatabase)
            {
                return DatabaseUnavailable();
            }

            try
            {
                var rows = await catalog.GetDailyCountsAsync(startUtc, endUtc, cancellationToken);
                var cats = rows.Select(row => new CatCountResponse(row.Cat, (int)row.Eating, (int)row.Drinking)).ToArray();
                return Results.Ok(new DailyStatsResponse(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), timeZoneId, cats));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "daily stats query failed");
                return DatabaseUnavailable();
            }
        });

        PushEndpoints.Map(api);
        WebPushEndpoints.Map(api);

        api.MapGet("/video/{cameraId}/{**path}", async (
            string cameraId,
            string path,
            HttpContext context,
            VideoProxy proxy,
            CancellationToken cancellationToken) =>
        {
            await proxy.ForwardAsync(cameraId, path, context, cancellationToken);
        });

        return app;
    }

    private static IResult DatabaseUnavailable()
    {
        return Results.Json(new { error = "database unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static bool TryLimit(HttpRequest request, out int limit, out string error)
    {
        limit = 50;
        error = "";
        if (!request.Query.ContainsKey("limit"))
        {
            return true;
        }

        if (!int.TryParse(request.Query["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 200)
        {
            error = "limit must be between 1 and 200";
            return false;
        }

        limit = parsed;
        return true;
    }

    private static void RemoveSnapshots(string snapshotDir, IReadOnlyList<string> paths, ILoggerFactory loggerFactory)
    {
        var denied = 0;
        var rejected = 0;
        foreach (var path in paths)
        {
            var status = SnapshotFiles.Remove(snapshotDir, path);
            if (status == SnapshotFiles.OpenStatus.Denied)
            {
                denied++;
            }
            else if (status == SnapshotFiles.OpenStatus.Rejected)
            {
                rejected++;
            }
        }

        var logger = loggerFactory.CreateLogger("CatStream.Snapshot");
        if (denied > 0)
        {
            logger.LogWarning("snapshot delete was not permitted for {Count} file(s)", denied);
        }

        if (rejected > 0)
        {
            logger.LogWarning("snapshot delete skipped {Count} path(s) outside the snapshot directory", rejected);
        }
    }

    private static IResult LabelsUnavailable(ILoggerFactory loggerFactory, LabelCatalog.LoadResult loaded)
    {
        var logger = loggerFactory.CreateLogger("CatStream.Labels");
        if (loaded.Path is null)
        {
            logger.LogWarning("labels file is unavailable: {Reason}", loaded.Reason);
        }
        else
        {
            logger.LogWarning("labels file is unavailable: {Reason} {Path}", loaded.Reason, loaded.Path);
        }

        return Results.Json(new { error = "labels are unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    private static EventResponse ToEvent(EventRow row)
    {
        CorrectionResponse? correction = null;
        if (row.CorrectionStatus is not null && row.CorrectionUpdatedAt is { } updated)
        {
            correction = new CorrectionResponse(row.CorrectionLabel, row.CorrectionStatus, ToOffset(updated));
        }

        return new EventResponse(
            row.Id,
            row.CameraId,
            WorkerMapping.ToLabel(row.Cat, row.Activity),
            row.Cat,
            row.Activity,
            row.Confidence,
            ToOffset(row.StartedAt),
            row.EndedAt is { } ended ? ToOffset(ended) : null,
            row.PredictedLabel,
            row.SnapshotConfidence,
            row.HasSnapshot,
            correction);
    }

    private static DateTimeOffset ToOffset(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return new DateTimeOffset(utc);
    }
}

public static class LocalDay
{
    public static bool TryGetUtcRange(DateOnly date, string timeZoneId, out DateTime startUtc, out DateTime endUtc, out string error)
    {
        startUtc = default;
        endUtc = default;
        if (timeZoneId.Length is 0 or > 100 || timeZoneId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '+')))
        {
            error = "tz must be an IANA timezone id";
            return false;
        }

        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            error = "tz must be an IANA timezone id";
            return false;
        }

        try
        {
            var start = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            var end = date.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            startUtc = TimeZoneInfo.ConvertTimeToUtc(start, zone);
            endUtc = TimeZoneInfo.ConvertTimeToUtc(end, zone);
            error = "";
            return true;
        }
        catch (ArgumentException)
        {
            error = "tz cannot be applied to that date";
            return false;
        }
    }
}

public sealed record CameraResponse(
    string Id,
    string Name,
    string? Kind,
    string Status,
    DateTimeOffset? LastSeenAt,
    string HlsUrl);

public sealed record EventResponse(
    Guid Id,
    string CameraId,
    string Label,
    string? Cat,
    string Activity,
    double? Confidence,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? PredictedLabel,
    double? SnapshotConfidence,
    bool HasSnapshot,
    CorrectionResponse? Correction);

public sealed record CorrectionResponse(string? Label, string Status, DateTimeOffset UpdatedAt);

public sealed record LabelsResponse(IReadOnlyList<string> Labels);

public sealed record DailyStatsResponse(string Date, string Timezone, IReadOnlyList<CatCountResponse> Cats);

public sealed record CatCountResponse(string Cat, int Eating, int Drinking);

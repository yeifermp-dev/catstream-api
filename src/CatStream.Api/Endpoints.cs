using System.Globalization;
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
                var rows = await catalog.GetCameraStatusAsync(cancellationToken);
                var byId = rows.ToDictionary(row => row.CameraId, StringComparer.Ordinal);
                var cameras = settings.Cameras.Select(camera =>
                {
                    byId.TryGetValue(camera.Id, out var row);
                    DateTimeOffset? lastSeen = row?.LastSeenAt is { } seen ? ToOffset(seen) : null;
                    return new CameraResponse(
                        camera.Id,
                        camera.Name,
                        camera.Kind,
                        NormalizeStatus(row?.Status),
                        lastSeen,
                        "/api/video/" + camera.Id + "/index.m3u8");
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
                var events = new List<EventResponse>();
                DateTime? cursorUtc = beforeUtc;
                long? cursorId = null;
                for (var pass = 0; events.Count < limit && pass < 20; pass++)
                {
                    var rows = await catalog.GetEventsAsync(cameraId, cursorUtc, cursorId, limit, cancellationToken);
                    if (rows.Count == 0)
                    {
                        break;
                    }

                    foreach (var row in rows)
                    {
                        if (!LabelGrammar.TryParse(row.Label, out var meaning))
                        {
                            continue;
                        }

                        events.Add(new EventResponse(
                            row.Id,
                            row.CameraId,
                            row.Label,
                            meaning.Cat,
                            meaning.Activity,
                            row.Confidence,
                            ToOffset(row.StartedAt),
                            row.EndedAt is { } ended ? ToOffset(ended) : null));
                        if (events.Count == limit)
                        {
                            break;
                        }
                    }

                    var last = rows[^1];
                    cursorUtc = ToOffset(last.StartedAt).UtcDateTime;
                    cursorId = last.Id;
                    if (rows.Count < limit)
                    {
                        break;
                    }
                }

                return Results.Ok(events);
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "event query failed");
                return DatabaseUnavailable();
            }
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
                var rows = await catalog.GetLabelCountsAsync(startUtc, endUtc, cancellationToken);
                var totals = new SortedDictionary<string, MutableCount>(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    if (!LabelGrammar.TryParse(row.Label, out var meaning) || meaning.Cat is null)
                    {
                        continue;
                    }

                    if (meaning.Activity is not ("eating" or "drinking"))
                    {
                        continue;
                    }

                    if (!totals.TryGetValue(meaning.Cat, out var count))
                    {
                        count = new MutableCount();
                        totals[meaning.Cat] = count;
                    }

                    if (meaning.Activity == "eating")
                    {
                        count.Eating += (int)row.Count;
                    }
                    else
                    {
                        count.Drinking += (int)row.Count;
                    }
                }

                var cats = totals.Select(pair => new CatCountResponse(pair.Key, pair.Value.Eating, pair.Value.Drinking)).ToArray();
                return Results.Ok(new DailyStatsResponse(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), timeZoneId, cats));
            }
            catch (NpgsqlException ex)
            {
                logger.LogWarning(ex, "daily stats query failed");
                return DatabaseUnavailable();
            }
        });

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

    private static string NormalizeStatus(string? status)
    {
        return status?.Trim().ToLowerInvariant() switch
        {
            "online" => "online",
            "offline" => "offline",
            "unknown" => "unknown",
            _ => "unknown",
        };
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

    private sealed class MutableCount
    {
        public int Eating { get; set; }
        public int Drinking { get; set; }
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
    string Kind,
    string Status,
    DateTimeOffset? LastSeenAt,
    string HlsUrl);

public sealed record EventResponse(
    long Id,
    string CameraId,
    string Label,
    string? Cat,
    string Activity,
    double? Confidence,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

public sealed record DailyStatsResponse(string Date, string Timezone, IReadOnlyList<CatCountResponse> Cats);

public sealed record CatCountResponse(string Cat, int Eating, int Drinking);

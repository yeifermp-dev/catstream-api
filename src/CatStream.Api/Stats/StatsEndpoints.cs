using System.Globalization;
using Npgsql;

namespace CatStream.Api;

public static class StatsEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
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
                return ApiResults.DatabaseUnavailable();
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
                return ApiResults.DatabaseUnavailable();
            }
        });
    }
}

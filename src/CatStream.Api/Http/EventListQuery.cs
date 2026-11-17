using System.Globalization;

namespace CatStream.Api;

internal static class EventListQuery
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static bool TryRead(HttpRequest request, out int limit, out string? cameraId, out DateTime? beforeUtc, out string error)
    {
        limit = DefaultLimit;
        cameraId = null;
        beforeUtc = null;
        error = "";
        if (!TryLimit(request, out limit, out error))
        {
            return false;
        }

        if (request.Query.ContainsKey("cameraId"))
        {
            cameraId = request.Query["cameraId"].ToString();
            if (!ProxyPath.IsCameraId(cameraId))
            {
                error = "cameraId is invalid";
                return false;
            }
        }

        if (request.Query.ContainsKey("before"))
        {
            if (!DateTimeOffset.TryParse(
                    request.Query["before"],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var before))
            {
                error = "before must be an ISO-8601 timestamp";
                return false;
            }

            beforeUtc = before.UtcDateTime;
        }

        return true;
    }

    private static bool TryLimit(HttpRequest request, out int limit, out string error)
    {
        limit = DefaultLimit;
        error = "";
        if (!request.Query.ContainsKey("limit"))
        {
            return true;
        }

        if (!int.TryParse(request.Query["limit"], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > MaxLimit)
        {
            error = "limit must be between 1 and 200";
            return false;
        }

        limit = parsed;
        return true;
    }
}

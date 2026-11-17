namespace CatStream.Api;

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

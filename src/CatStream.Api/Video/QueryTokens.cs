namespace CatStream.Api;

public static class QueryTokens
{
    public const string AccessToken = "access_token";
    public const string AuthorizedItem = "CatStream.QueryAccessToken";

    public static bool AllowsAccessToken(PathString path)
    {
        if (path.StartsWithSegments("/api/video"))
        {
            return true;
        }

        if (!path.StartsWithSegments("/api/events", out var rest))
        {
            return false;
        }

        var value = rest.Value ?? "";
        return value.Length > "/snapshot".Length
            && value.EndsWith("/snapshot", StringComparison.Ordinal)
            && value.Count(c => c == '/') == 2;
    }

    public static string WithoutAccessToken(string? query)
    {
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return "";
        }

        var raw = query[0] == '?' ? query[1..] : query;
        var kept = new List<string>();
        foreach (var pair in raw.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = pair;
            var eq = pair.IndexOf('=');
            if (eq >= 0)
            {
                name = pair[..eq];
            }

            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(name);
            }
            catch (UriFormatException)
            {
                decoded = name;
            }

            if (decoded.Equals(AccessToken, StringComparison.Ordinal))
            {
                continue;
            }

            kept.Add(pair);
        }

        return kept.Count == 0 ? "" : "?" + string.Join('&', kept);
    }

    public static string? AuthorizedAccessToken(HttpContext context)
    {
        if (context.Items[AuthorizedItem] is not true)
        {
            return null;
        }

        if (!context.Request.Query.TryGetValue(AccessToken, out var values) || values.Count != 1)
        {
            return null;
        }

        var token = values.ToString();
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }
}

using Microsoft.Extensions.Primitives;

namespace CatStream.Api;

public static class AccessToken
{
    public const string AssertionHeader = "Cf-Access-Jwt-Assertion";
    public const string ClientHeader = "cf-access-token";

    public static string? Read(IHeaderDictionary headers)
    {
        if (Presented(headers[AssertionHeader]))
        {
            return Single(headers[AssertionHeader]);
        }

        if (Presented(headers[ClientHeader]))
        {
            return Single(headers[ClientHeader]);
        }

        return null;
    }

    private static bool Presented(StringValues values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }

    private static string? Single(StringValues values)
    {
        string? token = null;
        var seen = 0;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            seen++;
            token = value.Trim();
        }

        return seen == 1 ? token : null;
    }
}

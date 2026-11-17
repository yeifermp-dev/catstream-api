using System.Security.Claims;

namespace CatStream.Api;

public static class CallerIdentity
{
    public const int MaxLength = 256;

    public static bool TryResolve(HttpContext context, out string userKey)
    {
        return TryEntra(context.User, out userKey);
    }

    public static bool TryEntra(ClaimsPrincipal user, out string userKey)
    {
        userKey = "";
        if (user.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        var value = First(user, "oid", "http://schemas.microsoft.com/identity/claims/objectidentifier")
            ?? First(user, "sub", ClaimTypes.NameIdentifier);
        return Accept(value, out userKey);
    }

    private static string? First(ClaimsPrincipal user, params string[] types)
    {
        foreach (var type in types)
        {
            var value = user.FindFirst(type)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool Accept(string? value, out string userKey)
    {
        userKey = "";
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length is < 1 or > MaxLength)
        {
            return false;
        }

        foreach (var c in trimmed)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                return false;
            }
        }

        userKey = trimmed;
        return true;
    }
}

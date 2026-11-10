using System.Security.Claims;
using Microsoft.IdentityModel.JsonWebTokens;

namespace CatStream.Api;

public static class CallerIdentity
{
    public const int MaxLength = 256;

    public static bool TryResolve(HttpContext context, out string userKey)
    {
        if (TryEntra(context.User, out userKey))
        {
            return true;
        }

        var token = AccessToken.Read(context.Request.Headers);
        return TryAccess(token, out userKey);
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

    public static bool TryAccess(string? token, out string userKey)
    {
        userKey = "";
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        JsonWebToken jwt;
        try
        {
            jwt = new JsonWebToken(token);
        }
        catch (ArgumentException)
        {
            return false;
        }

        string? sub = null;
        string? email = null;
        foreach (var claim in jwt.Claims)
        {
            if (sub is null && claim.Type == "sub" && !string.IsNullOrWhiteSpace(claim.Value))
            {
                sub = claim.Value;
            }
            else if (email is null && claim.Type == "email" && !string.IsNullOrWhiteSpace(claim.Value))
            {
                email = claim.Value;
            }
        }

        return Accept(sub ?? email, out userKey);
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

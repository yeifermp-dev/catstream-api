using System.Text.RegularExpressions;

namespace CatStream.Api;

public static class ExpoPushToken
{
    private static readonly Regex Pattern = new(
        @"^(ExponentPushToken|ExpoPushToken)\[[A-Za-z0-9_-]{8,200}\]$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static bool IsToken(string? token)
    {
        return token is not null && Pattern.IsMatch(token);
    }

    public static bool IsPlatform(string? platform)
    {
        return platform is "ios" or "android";
    }
}

using System.Text.RegularExpressions;

namespace CatStream.Api;

public static partial class M3u8Rewrite
{
    public static string Rewrite(string playlist, string cameraId, string mediaMtxBaseUrl, string? sessionId = null, string? accessToken = null)
    {
        var normalized = playlist.Replace("\r\n", "\n", StringComparison.Ordinal);
        var trailingNewline = normalized.EndsWith('\n');
        var lines = normalized.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith('#'))
            {
                lines[i] = UriAttribute().Replace(line, match =>
                {
                    var rewritten = ApplyAccessToken(ApplySession(ToProxyRelative(match.Groups[1].Value, cameraId, mediaMtxBaseUrl), sessionId), accessToken);
                    return "URI=\"" + rewritten + "\"";
                });
                continue;
            }

            lines[i] = ApplyAccessToken(ApplySession(ToProxyRelative(line.Trim(), cameraId, mediaMtxBaseUrl), sessionId), accessToken);
        }

        var rewrittenPlaylist = string.Join('\n', lines);
        if (trailingNewline && !rewrittenPlaylist.EndsWith('\n'))
        {
            rewrittenPlaylist += "\n";
        }

        return rewrittenPlaylist;
    }

    public static string ToProxyRelative(string value, string cameraId, string mediaMtxBaseUrl)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return trimmed;
        }

        string pathAndQuery;
        if (trimmed.StartsWith('/'))
        {
            pathAndQuery = trimmed;
        }
        else if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) && absolute.IsAbsoluteUri && absolute.Scheme is "http" or "https")
        {
            var baseUri = Uri.TryCreate(mediaMtxBaseUrl, UriKind.Absolute, out var root) ? root : null;
            if (baseUri is not null && !absolute.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase) && !PathBelongsToCamera(absolute.AbsolutePath, cameraId))
            {
                return SafeFileName(absolute.AbsolutePath) + absolute.Query;
            }

            pathAndQuery = absolute.PathAndQuery;
        }
        else
        {
            return trimmed;
        }

        var query = "";
        var path = pathAndQuery;
        var queryIndex = path.IndexOf('?');
        if (queryIndex >= 0)
        {
            query = path[queryIndex..];
            path = path[..queryIndex];
        }

        var prefix = "/" + cameraId + "/";
        if (path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return path[prefix.Length..] + query;
        }

        return SafeFileName(path) + query;
    }

    private static string ApplySession(string value, string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId) || value.Length == 0 || value.StartsWith('#'))
        {
            return value;
        }

        if (!IsSafeSession(sessionId) || QueryHasKey(value, "session"))
        {
            return value;
        }

        var hash = value.IndexOf('#');
        var withoutHash = hash >= 0 ? value[..hash] : value;
        var fragment = hash >= 0 ? value[hash..] : "";
        var joiner = withoutHash.Contains('?') ? "&" : "?";
        return withoutHash + joiner + "session=" + Uri.EscapeDataString(sessionId) + fragment;
    }

    private static string ApplyAccessToken(string value, string? accessToken)
    {
        if (string.IsNullOrEmpty(accessToken) || value.Length == 0 || value.StartsWith('#'))
        {
            return value;
        }

        if (!IsSafeAccessToken(accessToken) || QueryHasKey(value, "access_token"))
        {
            return value;
        }

        var hash = value.IndexOf('#');
        var withoutHash = hash >= 0 ? value[..hash] : value;
        var fragment = hash >= 0 ? value[hash..] : "";
        var joiner = withoutHash.Contains('?') ? "&" : "?";
        return withoutHash + joiner + "access_token=" + Uri.EscapeDataString(accessToken) + fragment;
    }

    private static bool IsSafeAccessToken(string value)
    {
        if (value.Length is 0 or > 8192)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsControl(c) || c is '"' or '\'' or ' ' or '#' or '&' or '?' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    private static bool QueryHasKey(string value, string key)
    {
        var queryIndex = value.IndexOf('?');
        if (queryIndex < 0 || queryIndex == value.Length - 1)
        {
            return false;
        }

        var query = value[(queryIndex + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0)
        {
            query = query[..hash];
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
            if (name.Equals(key, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSafeSession(string value)
    {
        if (value.Length is 0 or > 128)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool PathBelongsToCamera(string path, string cameraId)
    {
        return path.StartsWith("/" + cameraId + "/", StringComparison.Ordinal);
    }

    private static string SafeFileName(string path)
    {
        var name = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return name.Contains("..", StringComparison.Ordinal) ? "" : name;
    }

    [GeneratedRegex("URI=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex UriAttribute();
}

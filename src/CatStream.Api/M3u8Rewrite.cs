using System.Text.RegularExpressions;

namespace CatStream.Api;

public static partial class M3u8Rewrite
{
    public static string Rewrite(string playlist, string cameraId, string mediaMtxBaseUrl)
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
                    var rewritten = ToProxyPath(match.Groups[1].Value, cameraId, mediaMtxBaseUrl);
                    return "URI=\"" + rewritten + "\"";
                });
                continue;
            }

            lines[i] = ToProxyPath(line.Trim(), cameraId, mediaMtxBaseUrl);
        }

        var rewrittenPlaylist = string.Join('\n', lines);
        if (trailingNewline && !rewrittenPlaylist.EndsWith('\n'))
        {
            rewrittenPlaylist += "\n";
        }

        return rewrittenPlaylist;
    }

    public static string ToProxyPath(string value, string cameraId, string mediaMtxBaseUrl)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
        {
            return trimmed;
        }

        var relative = RelativeMediaPath(trimmed, cameraId, mediaMtxBaseUrl);
        if (relative.Contains("..", StringComparison.Ordinal) || relative.Contains('\\') || relative.Contains(':') || relative.StartsWith('/'))
        {
            relative = SafeFileName(relative);
        }

        return "/api/video/" + cameraId + "/" + relative.TrimStart('/');
    }

    private static string RelativeMediaPath(string trimmed, string cameraId, string mediaMtxBaseUrl)
    {
        string pathAndQuery;
        if (trimmed.StartsWith('/'))
        {
            pathAndQuery = trimmed;
        }
        else if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) && absolute.IsAbsoluteUri && absolute.Scheme is "http" or "https")
        {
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

        const string proxyPrefix = "/api/video/";
        var cameraProxy = proxyPrefix + cameraId + "/";
        if (path.StartsWith(cameraProxy, StringComparison.Ordinal))
        {
            return path[cameraProxy.Length..] + query;
        }

        var prefix = "/" + cameraId + "/";
        if (path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return path[prefix.Length..] + query;
        }

        return SafeFileName(path) + query;
    }

    private static string SafeFileName(string path)
    {
        var name = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return name.Contains("..", StringComparison.Ordinal) ? "" : name;
    }

    [GeneratedRegex("URI=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex UriAttribute();
}

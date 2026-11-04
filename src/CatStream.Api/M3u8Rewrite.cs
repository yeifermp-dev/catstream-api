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
                    var rewritten = ToProxyRelative(match.Groups[1].Value, cameraId, mediaMtxBaseUrl);
                    return "URI=\"" + rewritten + "\"";
                });
                continue;
            }

            lines[i] = ToProxyRelative(line.Trim(), cameraId, mediaMtxBaseUrl);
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

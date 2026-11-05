namespace CatStream.Api;

public static class ProxyPath
{
    public static bool IsCameraId(string value)
    {
        if (value.Length is 0 or > 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    public static bool TryNormalize(
        string? cameraId,
        string? path,
        IReadOnlySet<string> allowedCameras,
        out string relative,
        out string error)
    {
        relative = "";
        if (string.IsNullOrWhiteSpace(cameraId) || !allowedCameras.Contains(cameraId))
        {
            error = "unknown camera";
            return false;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "invalid path";
            return false;
        }

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(path);
            decoded = Uri.UnescapeDataString(decoded);
        }
        catch (UriFormatException)
        {
            error = "invalid path";
            return false;
        }

        if (decoded.Contains('\0') || decoded.Contains('\\') || decoded.Contains(':') || decoded.Contains("..", StringComparison.Ordinal))
        {
            error = "invalid path";
            return false;
        }

        var segments = decoded.Split('/', StringSplitOptions.None);
        if (segments.Length == 0)
        {
            error = "invalid path";
            return false;
        }

        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." || !IsSafeSegment(segment))
            {
                error = "invalid path";
                return false;
            }
        }

        relative = string.Join('/', segments);
        error = "";
        return true;
    }

    public static bool TryCreateUpstream(string baseUrl, string cameraId, string relativePath, out Uri upstream)
    {
        return TryCreateUpstream(baseUrl, cameraId, relativePath, null, out upstream);
    }

    public static bool TryCreateUpstream(string baseUrl, string cameraId, string relativePath, string? query, out Uri upstream)
    {
        upstream = null!;
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var root))
        {
            return false;
        }

        if (root.Scheme is not ("http" or "https") || !root.AbsoluteUri.EndsWith('/'))
        {
            return false;
        }

        if (!TryNormalizeQuery(query, out var normalizedQuery))
        {
            return false;
        }

        var path = root.AbsolutePath + cameraId + "/" + relativePath;
        var raw = root.AbsoluteUri + cameraId + "/" + relativePath + normalizedQuery;
        if (!Uri.TryCreate(raw, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var candidate))
        {
            return false;
        }

        if (!string.Equals(candidate.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase)
            || candidate.Port != root.Port
            || !string.IsNullOrEmpty(candidate.UserInfo)
            || !string.Equals(candidate.AbsolutePath, path, StringComparison.Ordinal)
            || !candidate.AbsoluteUri.StartsWith(root.AbsoluteUri, StringComparison.Ordinal))
        {
            return false;
        }

        upstream = candidate;
        return true;
    }

    public static bool TryFollowUpstream(string baseUrl, string cameraId, Uri current, string location, out Uri next)
    {
        next = null!;
        if (string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(cameraId))
        {
            return false;
        }

        location = location.Trim();
        if (HasUnsafeLocationChar(location))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var root))
        {
            return false;
        }

        string pathAndQuery;
        if (location.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(location, UriKind.Absolute, out var absolute)
                || !string.IsNullOrEmpty(absolute.UserInfo)
                || !SameOrigin(absolute, root))
            {
                return false;
            }

            pathAndQuery = absolute.AbsolutePath + absolute.Query;
        }
        else if (location.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }
        else if (location.StartsWith('/'))
        {
            pathAndQuery = location;
        }
        else if (location.StartsWith('?'))
        {
            pathAndQuery = current.AbsolutePath + location;
        }
        else
        {
            var dir = current.AbsolutePath;
            var slash = dir.LastIndexOf('/');
            var prefix = slash >= 0 ? dir[..(slash + 1)] : "/";
            pathAndQuery = prefix + location;
        }

        var queryIndex = pathAndQuery.IndexOf('?');
        var path = queryIndex >= 0 ? pathAndQuery[..queryIndex] : pathAndQuery;
        var query = queryIndex >= 0 ? pathAndQuery[queryIndex..] : "";
        var rootPath = root.AbsolutePath;
        if (!path.StartsWith(rootPath, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = path[rootPath.Length..];
        var cameraPrefix = cameraId + "/";
        if (!rest.StartsWith(cameraPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal) { cameraId };
        if (!TryNormalize(cameraId, rest[cameraPrefix.Length..], allowed, out var relative, out _))
        {
            return false;
        }

        return TryCreateUpstream(baseUrl, cameraId, relative, query, out next);
    }

    private static bool SameOrigin(Uri candidate, Uri root)
    {
        return string.Equals(candidate.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.IdnHost, root.IdnHost, StringComparison.OrdinalIgnoreCase)
            && candidate.Port == root.Port;
    }

    private static bool HasUnsafeLocationChar(string location)
    {
        foreach (var c in location)
        {
            if (c is '\r' or '\n' or '\0' or '\\')
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryNormalizeQuery(string? query, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return true;
        }

        var value = query.StartsWith('?') ? query : "?" + query;
        if (value.Length > 4096 || value.IndexOf('?', 1) >= 0)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c < ' ' || c > '~' || c is ' ' or '#' or '\\' or '"')
            {
                return false;
            }
        }

        normalized = value;
        return true;
    }

    private static bool IsSafeSegment(string segment)
    {
        if (segment.Length is 0 or > 200)
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}

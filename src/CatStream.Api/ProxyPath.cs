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
        upstream = null!;
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var root))
        {
            return false;
        }

        if (root.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var candidate = new Uri(root, cameraId + "/" + relativePath);
        if (!candidate.AbsoluteUri.StartsWith(root.AbsoluteUri, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(candidate.Host, root.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        upstream = candidate;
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

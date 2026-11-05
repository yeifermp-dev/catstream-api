using System.Text;

namespace CatStream.Api;

// MediaMTX v1.18 (April 2026) started tracking HLS sessions. The multivariant
// playlist (index.m3u8) is the only request that redirects: when cookieCheck
// is not already "1", internal/servers/hls/http_server.go sets the cookieCheck
// cookie and returns 302 Location: /{path}?cookieCheck=1, preserving other
// query keys. v1.18 set that cookie twice (a plain cookie and a Secure,
// Partitioned, HttpOnly, SameSite=None cookie). Later revisions set only the
// partitioned cookie. The follow-up creates a session. If the cookie came
// back, the response sets hlsSession to the session secret; otherwise the
// secret is added to playlist URIs as session=. Variant playlists, init.mp4,
// and media segments (.ts, .mp4, .m4s, and .mp) do not redirect. They look up
// hlsSession or session and answer 401 when both are missing.
//
// The origin is usually plain HTTP, so a CookieContainer drops the Secure
// cookie and the follow-up never presents it. These values are stored and
// sent explicitly. Only these two names are forwarded, in either direction.
public sealed class HlsCookies
{
    public const string CheckName = "cookieCheck";
    public const string SessionName = "hlsSession";

    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    public string? Session => _values.TryGetValue(SessionName, out var session) ? session : null;

    public void ReadRequest(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || header.Length > 4096)
        {
            return;
        }

        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            ReadPair(part);
        }
    }

    public void ReadSetCookies(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return;
        }

        foreach (var value in values)
        {
            var pair = value.Split(';', 2)[0].Trim();
            ReadPair(pair);
        }
    }

    public string? ToCookieHeader()
    {
        var parts = new List<string>(2);
        if (_values.TryGetValue(CheckName, out var check))
        {
            parts.Add(CheckName + "=" + check);
        }

        if (_values.TryGetValue(SessionName, out var session))
        {
            parts.Add(SessionName + "=" + session);
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    public static IEnumerable<string> RewriteForClient(HttpResponseMessage response, string cameraId)
    {
        if (!ProxyPath.IsCameraId(cameraId) || !response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            yield break;
        }

        foreach (var value in values)
        {
            if (TryRewriteSetCookie(value, cameraId, out var rewritten))
            {
                yield return rewritten;
            }
        }
    }

    public static bool TryRewriteSetCookie(string raw, string cameraId, out string rewritten)
    {
        rewritten = "";
        if (!ProxyPath.IsCameraId(cameraId) || string.IsNullOrWhiteSpace(raw) || raw.Contains('\r') || raw.Contains('\n'))
        {
            return false;
        }

        var parts = raw.Split(';');
        var pair = parts[0].Trim();
        var eq = pair.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }

        var name = pair[..eq].Trim();
        var value = pair[(eq + 1)..].Trim();
        if (!IsKnownName(name) || !IsSafeValue(value))
        {
            return false;
        }

        var httpOnly = false;
        var secure = false;
        var partitioned = false;
        string? sameSite = null;
        string? maxAge = null;
        string? expires = null;
        for (var i = 1; i < parts.Length; i++)
        {
            var attribute = parts[i].Trim();
            if (attribute.Length == 0)
            {
                continue;
            }

            var separator = attribute.IndexOf('=');
            var key = (separator < 0 ? attribute : attribute[..separator]).Trim();
            var attributeValue = separator < 0 ? "" : attribute[(separator + 1)..].Trim();
            if (key.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
            {
                httpOnly = true;
            }
            else if (key.Equals("Secure", StringComparison.OrdinalIgnoreCase))
            {
                secure = true;
            }
            else if (key.Equals("Partitioned", StringComparison.OrdinalIgnoreCase))
            {
                partitioned = true;
            }
            else if (key.Equals("SameSite", StringComparison.OrdinalIgnoreCase))
            {
                if (attributeValue.Equals("Lax", StringComparison.OrdinalIgnoreCase))
                {
                    sameSite = "Lax";
                }
                else if (attributeValue.Equals("Strict", StringComparison.OrdinalIgnoreCase))
                {
                    sameSite = "Strict";
                }
                else if (attributeValue.Equals("None", StringComparison.OrdinalIgnoreCase))
                {
                    sameSite = "None";
                }
            }
            else if (key.Equals("Max-Age", StringComparison.OrdinalIgnoreCase)
                && attributeValue.Length is > 0 and <= 10
                && attributeValue.All(char.IsAsciiDigit))
            {
                maxAge = attributeValue;
            }
            else if (key.Equals("Expires", StringComparison.OrdinalIgnoreCase) && IsSafeExpires(attributeValue))
            {
                expires = attributeValue;
            }
        }

        var builder = new StringBuilder();
        builder.Append(name).Append('=').Append(value);
        builder.Append("; Path=/api/video/").Append(cameraId).Append('/');
        if (maxAge is not null)
        {
            builder.Append("; Max-Age=").Append(maxAge);
        }

        if (expires is not null)
        {
            builder.Append("; Expires=").Append(expires);
        }

        if (httpOnly)
        {
            builder.Append("; HttpOnly");
        }

        if (secure)
        {
            builder.Append("; Secure");
        }

        if (sameSite is not null)
        {
            builder.Append("; SameSite=").Append(sameSite);
        }

        if (partitioned)
        {
            builder.Append("; Partitioned");
        }

        rewritten = builder.ToString();
        return true;
    }

    private void ReadPair(string pair)
    {
        var eq = pair.IndexOf('=');
        if (eq <= 0)
        {
            return;
        }

        var name = pair[..eq].Trim();
        var value = pair[(eq + 1)..].Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            value = value[1..^1];
        }

        if (!IsKnownName(name) || !IsSafeValue(value))
        {
            return;
        }

        _values[name] = value;
    }

    private static bool IsKnownName(string name)
    {
        return name is CheckName or SessionName;
    }

    private static bool IsSafeValue(string value)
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

    private static bool IsSafeExpires(string value)
    {
        if (value.Length is 0 or > 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is ' ' or ',' or ':' or '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }
}

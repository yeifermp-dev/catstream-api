using System.Net;
using System.Net.Http.Headers;

namespace CatStream.Api;

public sealed class VideoProxy
{
    private const int MaxRedirects = 4;

    private readonly HttpClient _http;
    private readonly CatStreamSettings _settings;
    private readonly ILogger<VideoProxy> _logger;

    public VideoProxy(HttpClient http, CatStreamSettings settings, ILogger<VideoProxy> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    public async Task ForwardAsync(string cameraId, string? path, HttpContext context, CancellationToken cancellationToken)
    {
        if (!ProxyPath.TryNormalize(cameraId, path, _settings.VideoCameraIds, out var relative, out var error))
        {
            context.Response.StatusCode = error == "unknown camera"
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error }, cancellationToken);
            return;
        }

        var query = QueryTokens.WithoutAccessToken(context.Request.QueryString.Value);
        if (!ProxyPath.TryCreateUpstream(_settings.MediaMtxBaseUrl, cameraId, relative, query, out var upstream))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid path" }, cancellationToken);
            return;
        }

        var cookies = new HlsCookies();
        cookies.ReadRequest(context.Request.Headers.Cookie.ToString());

        HttpResponseMessage? response = null;
        try
        {
            for (var redirect = 0; ; redirect++)
            {
                response?.Dispose();
                response = null;

                using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
                var cookieHeader = cookies.ToCookieHeader();
                if (cookieHeader is not null)
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }

                try
                {
                    response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    _logger.LogWarning(ex, "media upstream request failed for {CameraId}", cameraId);
                    context.Response.StatusCode = StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsJsonAsync(new { error = "upstream unavailable" }, cancellationToken);
                    return;
                }

                if (!IsRedirect(response.StatusCode))
                {
                    break;
                }

                var location = RawLocation(response);
                if (redirect >= MaxRedirects || location is null || !ProxyPath.TryFollowUpstream(_settings.MediaMtxBaseUrl, cameraId, upstream, location, out var next))
                {
                    _logger.LogWarning("media upstream redirect rejected for {CameraId}", cameraId);
                    context.Response.StatusCode = StatusCodes.Status502BadGateway;
                    await context.Response.WriteAsJsonAsync(new { error = "upstream redirect" }, cancellationToken);
                    return;
                }

                cookies.ReadSetCookies(response);
                upstream = next;
            }

            if (response is null)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsJsonAsync(new { error = "upstream unavailable" }, cancellationToken);
                return;
            }

            await WriteAsync(response, cookies, cameraId, relative, context, cancellationToken);
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task WriteAsync(
        HttpResponseMessage response,
        HlsCookies cookies,
        string cameraId,
        string relative,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        cookies.ReadSetCookies(response);
        context.Response.StatusCode = (int)response.StatusCode;
        CopyContentType(response.Content.Headers.ContentType, context.Response);
        if (response.Headers.CacheControl is { } cacheControl)
        {
            context.Response.Headers.CacheControl = cacheControl.ToString();
        }

        foreach (var setCookie in HlsCookies.RewriteForClient(response, cameraId))
        {
            context.Response.Headers.Append("Set-Cookie", setCookie);
        }

        if (IsPlaylist(relative, response.Content.Headers.ContentType?.MediaType) && response.IsSuccessStatusCode)
        {
            var playlist = await response.Content.ReadAsStringAsync(cancellationToken);
            var accessToken = QueryTokens.AuthorizedAccessToken(context);
            var rewritten = M3u8Rewrite.Rewrite(playlist, cameraId, _settings.MediaMtxBaseUrl, cookies.Session, accessToken);
            if (string.IsNullOrEmpty(context.Response.ContentType))
            {
                context.Response.ContentType = "application/vnd.apple.mpegurl";
            }

            await context.Response.WriteAsync(rewritten, cancellationToken);
            return;
        }

        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        if (response.Content.Headers.ContentLength is long length)
        {
            context.Response.ContentLength = length;
        }

        await response.Content.CopyToAsync(context.Response.Body, cancellationToken);
    }

    private static string? RawLocation(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Location", out var values))
        {
            return null;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static bool IsRedirect(HttpStatusCode status)
    {
        var code = (int)status;
        return code is 301 or 302 or 303 or 307 or 308;
    }

    private static void CopyContentType(MediaTypeHeaderValue? contentType, HttpResponse response)
    {
        if (contentType is null)
        {
            return;
        }

        response.ContentType = contentType.ToString();
    }

    private static bool IsPlaylist(string relativePath, string? mediaType)
    {
        if (relativePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return mediaType is "application/vnd.apple.mpegurl" or "application/x-mpegurl";
    }
}

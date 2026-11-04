using System.Net.Http.Headers;

namespace CatStream.Api;

public sealed class VideoProxy
{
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

        if (!ProxyPath.TryCreateUpstream(_settings.MediaMtxBaseUrl, cameraId, relative, out var upstream))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "invalid path" }, cancellationToken);
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, upstream);
        HttpResponseMessage response;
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

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            CopyContentType(response.Content.Headers.ContentType, context.Response);
            if (response.Headers.CacheControl is { } cacheControl)
            {
                context.Response.Headers.CacheControl = cacheControl.ToString();
            }

            if (IsPlaylist(relative, response.Content.Headers.ContentType?.MediaType) && response.IsSuccessStatusCode)
            {
                var playlist = await response.Content.ReadAsStringAsync(cancellationToken);
                var rewritten = M3u8Rewrite.Rewrite(playlist, cameraId, _settings.MediaMtxBaseUrl);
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

using CatStream.Api;

namespace CatStream.Api.Tests;

public class ProxyPathTests
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "cam1", "cam2" };

    [Fact]
    public void AllowsPlaylistAndNestedSegmentsForKnownCameras()
    {
        Assert.True(ProxyPath.TryNormalize("cam1", "index.m3u8", Allowed, out var playlist, out _));
        Assert.Equal("index.m3u8", playlist);

        Assert.True(ProxyPath.TryNormalize("cam2", "hls/segment_1.ts", Allowed, out var nested, out _));
        Assert.Equal("hls/segment_1.ts", nested);
    }

    [Theory]
    [InlineData("cam3", "index.m3u8", "unknown camera")]
    [InlineData("cam1", "../secret", "invalid path")]
    [InlineData("cam1", "..%2fsecret.ts", "invalid path")]
    [InlineData("cam1", "%2e%2e/%2e%2e/secret.ts", "invalid path")]
    [InlineData("cam1", "seg\\ment.ts", "invalid path")]
    [InlineData("cam1", "a//b.ts", "invalid path")]
    [InlineData("cam1", "", "invalid path")]
    [InlineData("cam1", "/index.m3u8", "invalid path")]
    public void RejectsUnknownCamerasAndTraversal(string cameraId, string path, string error)
    {
        Assert.False(ProxyPath.TryNormalize(cameraId, path, Allowed, out _, out var actual));
        Assert.Equal(error, actual);
    }

    [Fact]
    public void UpstreamUriStaysUnderTheMediaMtxBase()
    {
        Assert.True(ProxyPath.TryCreateUpstream("http://localhost:8888", "cam1", "index.m3u8", out var upstream));
        Assert.Equal("http://localhost:8888/cam1/index.m3u8", upstream.AbsoluteUri);
    }

    [Fact]
    public void PlaylistRewriteKeepsRelativeUrlsAndStripsTheUpstreamHost()
    {
        const string playlist = "#EXTM3U\n#EXTINF:1,\nseg.ts\n#EXTINF:1,\nhttp://localhost:8888/cam1/abs.ts\n#EXT-X-MAP:URI=\"http://localhost:8888/cam1/init.mp4\"\n";
        var rewritten = M3u8Rewrite.Rewrite(playlist, "cam1", "http://localhost:8888");

        Assert.Contains("\nseg.ts\n", rewritten);
        Assert.Contains("\nabs.ts\n", rewritten);
        Assert.Contains("URI=\"init.mp4\"", rewritten);
        Assert.DoesNotContain("localhost:8888", rewritten);
    }

    [Fact]
    public void UpstreamUriKeepsTheQueryOnTheConfiguredHost()
    {
        Assert.True(ProxyPath.TryCreateUpstream(
            "http://localhost:8888",
            "cam1",
            "video_stream.m3u8",
            "?session=abc&extra=1",
            out var upstream));
        Assert.Equal("http://localhost:8888/cam1/video_stream.m3u8?session=abc&extra=1", upstream.AbsoluteUri);
        Assert.Equal("/cam1/video_stream.m3u8", upstream.AbsolutePath);
        Assert.Equal("localhost", upstream.Host);
    }

    [Fact]
    public void RedirectStaysOnTheSameCameraAndKeepsTheQuery()
    {
        var current = new Uri("http://localhost:8888/cam1/index.m3u8?track=main");
        Assert.True(ProxyPath.TryFollowUpstream(
            "http://localhost:8888",
            "cam1",
            current,
            "/cam1/index.m3u8?cookieCheck=1&track=main",
            out var next));
        Assert.Equal("http://localhost:8888/cam1/index.m3u8?cookieCheck=1&track=main", next.AbsoluteUri);

        Assert.False(ProxyPath.TryFollowUpstream("http://localhost:8888", "cam1", current, "http://127.0.0.1:1/cam1/index.m3u8", out _));
        Assert.False(ProxyPath.TryFollowUpstream("http://localhost:8888", "cam1", current, "/cam2/index.m3u8?cookieCheck=1", out _));
        Assert.False(ProxyPath.TryFollowUpstream("http://localhost:8888", "cam1", current, "/cam1/%2e%2e/secret.ts", out _));
        Assert.False(ProxyPath.TryNormalize("cam1", "index.m3u8?session=abc", Allowed, out _, out _));
    }

    [Fact]
    public void PlaylistRewriteKeepsQueryStringsAndAddsAMissingSession()
    {
        const string session = "11111111-1111-4111-8111-111111111111";
        const string playlist = "#EXTM3U\nvideo_stream.m3u8?session=abc&extra=1\n/cam1/seg.ts?session=abc\nplain.m3u8\n#EXT-X-MAP:URI=\"http://localhost:8888/cam1/init.mp4?session=abc\"\n";
        var rewritten = M3u8Rewrite.Rewrite(playlist, "cam1", "http://localhost:8888", session);

        Assert.Contains("\nvideo_stream.m3u8?session=abc&extra=1\n", rewritten);
        Assert.Contains("\nseg.ts?session=abc\n", rewritten);
        Assert.Contains("\nplain.m3u8?session=" + session + "\n", rewritten);
        Assert.Contains("URI=\"init.mp4?session=abc\"", rewritten);
        Assert.DoesNotContain("session=abc&extra=1&session=", rewritten);
        Assert.DoesNotContain("localhost:8888", rewritten);
    }

    [Fact]
    public void PlaylistRewriteAddsTheQueryAccessTokenToMediaUris()
    {
        const string token = "header.payload.sig";
        const string playlist = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nvideo.m3u8\n#EXTINF:1,\nseg.ts\n#EXT-X-KEY:METHOD=AES-128,URI=\"enc.key\"\n#EXT-X-MAP:URI=\"init.mp4\"\n";
        var rewritten = M3u8Rewrite.Rewrite(playlist, "cam1", "http://localhost:8888", null, token);

        Assert.Contains("\nvideo.m3u8?access_token=" + token + "\n", rewritten);
        Assert.Contains("\nseg.ts?access_token=" + token + "\n", rewritten);
        Assert.Contains("URI=\"enc.key?access_token=" + token + "\"", rewritten);
        Assert.Contains("URI=\"init.mp4?access_token=" + token + "\"", rewritten);

        var plain = M3u8Rewrite.Rewrite(playlist, "cam1", "http://localhost:8888");
        Assert.DoesNotContain("access_token", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void SessionCookieIsScopedUnderTheVideoPath()
    {
        const string raw = "hlsSession=11111111-1111-4111-8111-111111111111; Path=/cam1; Domain=upstream; HttpOnly; Secure; SameSite=None; Partitioned";
        Assert.True(HlsCookies.TryRewriteSetCookie(raw, "cam1", out var rewritten));
        Assert.Equal(
            "hlsSession=11111111-1111-4111-8111-111111111111; Path=/api/video/cam1/; HttpOnly; Secure; SameSite=None; Partitioned",
            rewritten);
        Assert.False(HlsCookies.TryRewriteSetCookie("theme=dark; Path=/", "cam1", out _));
    }
}

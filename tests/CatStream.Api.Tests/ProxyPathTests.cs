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

        Assert.Contains("\n/api/video/cam1/seg.ts\n", rewritten);
        Assert.Contains("\n/api/video/cam1/abs.ts\n", rewritten);
        Assert.Contains("URI=\"/api/video/cam1/init.mp4\"", rewritten);
        Assert.DoesNotContain("localhost:8888", rewritten);
        foreach (var line in rewritten.Split('\n'))
        {
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            Assert.StartsWith("/api/video/cam1/", line);
        }
    }
}

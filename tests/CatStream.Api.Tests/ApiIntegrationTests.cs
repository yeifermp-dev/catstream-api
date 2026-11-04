using System.Net;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;

namespace CatStream.Api.Tests;

public sealed class PostgresFixture : IAsyncLifetime
{
    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        var raw = Environment.GetEnvironmentVariable("CATSTREAM_TEST_DATABASE_URL");
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new InvalidOperationException("Set CATSTREAM_TEST_DATABASE_URL to a PostgreSQL connection string.");
        }

        ConnectionString = ConnectionStrings.Normalize(raw);
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync("DROP TABLE IF EXISTS events; DROP TABLE IF EXISTS camera_status;");
        var sqlPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "001_init.sql");
        var sql = await File.ReadAllTextAsync(sqlPath);
        await connection.ExecuteAsync(sql);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync("TRUNCATE events, camera_status RESTART IDENTITY;");
    }
}

public class ApiIntegrationTests : IClassFixture<PostgresFixture>
{
    private readonly PostgresFixture _postgres;

    public ApiIntegrationTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task HealthCamerasEventsAndDailyCountsMatchTheContract()
    {
        await _postgres.ResetAsync();
        await using var connection = new NpgsqlConnection(_postgres.ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO camera_status (camera_id, status, last_seen_at) VALUES
                ('cam1', 'online', timestamptz '2026-11-04 12:00:00+00'),
                ('cam2', 'offline', timestamptz '2026-11-03 08:00:00+00');

            INSERT INTO events (camera_id, label, confidence, started_at, ended_at) VALUES
                ('cam1', 'cat-a_eating', 0.91, timestamptz '2026-11-04 03:30:00+00', timestamptz '2026-11-04 03:40:00+00'),
                ('cam1', 'cat-a_drinking', 0.80, timestamptz '2026-11-04 18:00:00+00', NULL),
                ('cam2', 'cat-b_eating', 0.70, timestamptz '2026-11-04 18:05:00+00', NULL),
                ('cam1', 'cat_present', 0.50, timestamptz '2026-11-04 18:06:00+00', NULL),
                ('cam1', 'human', NULL, timestamptz '2026-11-04 18:07:00+00', NULL),
                ('cam1', 'empty', 0.99, timestamptz '2026-11-04 18:08:00+00', NULL),
                ('cam1', 'not-a-label', 0.10, timestamptz '2026-11-04 18:09:00+00', NULL);
            """);

        await using var factory = CreateFactory(_postgres.ConnectionString);
        using var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        var healthBody = await ReadAsync(health);
        Assert.Equal("ok", healthBody.GetProperty("status").GetString());
        Assert.Equal("ok", healthBody.GetProperty("database").GetString());

        var cameras = await ReadAsync(await client.GetAsync("/api/cameras"));
        Assert.Equal(2, cameras.GetArrayLength());
        Assert.Equal("cam1", cameras[0].GetProperty("id").GetString());
        Assert.Equal("Food bowl", cameras[0].GetProperty("name").GetString());
        Assert.Equal("food", cameras[0].GetProperty("kind").GetString());
        Assert.Equal("online", cameras[0].GetProperty("status").GetString());
        Assert.Equal("/api/video/cam1/index.m3u8", cameras[0].GetProperty("hlsUrl").GetString());
        Assert.Equal("offline", cameras[1].GetProperty("status").GetString());
        Assert.Equal("water", cameras[1].GetProperty("kind").GetString());

        var events = await ReadAsync(await client.GetAsync("/api/events?limit=3"));
        Assert.Equal(3, events.GetArrayLength());
        Assert.Equal("empty", events[0].GetProperty("activity").GetString());
        Assert.Equal("human", events[1].GetProperty("activity").GetString());
        Assert.Equal("present", events[2].GetProperty("activity").GetString());
        Assert.True(events[2].GetProperty("cat").ValueKind == JsonValueKind.Null);
        Assert.Equal(0.5, events[2].GetProperty("confidence").GetDouble(), 3);
        Assert.True(events[1].GetProperty("confidence").ValueKind == JsonValueKind.Null);
        Assert.True(events[1].GetProperty("endedAt").ValueKind == JsonValueKind.Null);

        var foodOnly = await ReadAsync(await client.GetAsync("/api/events?cameraId=cam2"));
        Assert.Equal(1, foodOnly.GetArrayLength());
        Assert.Equal("cat-b", foodOnly[0].GetProperty("cat").GetString());
        Assert.Equal("eating", foodOnly[0].GetProperty("activity").GetString());

        var page = await ReadAsync(await client.GetAsync("/api/events?before=2026-11-04T18:06:00Z&limit=10"));
        Assert.DoesNotContain(page.EnumerateArray(), item => item.GetProperty("activity").GetString() is "present" or "human" or "empty");
        Assert.Contains(page.EnumerateArray(), item => item.GetProperty("cat").GetString() == "cat-a" && item.GetProperty("activity").GetString() == "drinking");

        var previousDay = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-03&tz=America/Los_Angeles"));
        Assert.Equal("2026-11-03", previousDay.GetProperty("date").GetString());
        Assert.Equal("America/Los_Angeles", previousDay.GetProperty("timezone").GetString());
        Assert.Equal("cat-a", previousDay.GetProperty("cats")[0].GetProperty("cat").GetString());
        Assert.Equal(1, previousDay.GetProperty("cats")[0].GetProperty("eating").GetInt32());
        Assert.Equal(0, previousDay.GetProperty("cats")[0].GetProperty("drinking").GetInt32());

        var localDay = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=America/Los_Angeles"));
        Assert.Equal(2, localDay.GetProperty("cats").GetArrayLength());
        Assert.Equal("cat-a", localDay.GetProperty("cats")[0].GetProperty("cat").GetString());
        Assert.Equal(0, localDay.GetProperty("cats")[0].GetProperty("eating").GetInt32());
        Assert.Equal(1, localDay.GetProperty("cats")[0].GetProperty("drinking").GetInt32());
        Assert.Equal("cat-b", localDay.GetProperty("cats")[1].GetProperty("cat").GetString());
        Assert.Equal(1, localDay.GetProperty("cats")[1].GetProperty("eating").GetInt32());

        var badDate = await client.GetAsync("/api/stats/daily?date=04-11-2026&tz=America/Los_Angeles");
        Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);
        var badZone = await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=Not/AZone");
        Assert.Equal(HttpStatusCode.BadRequest, badZone.StatusCode);
    }

    [Fact]
    public async Task HealthIsDegradedWhenTheDatabaseIsDown()
    {
        await using var factory = CreateFactory("Host=127.0.0.1;Port=1;Username=catstream;Password=catstream;Database=catstream_test;Timeout=2");
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("degraded", body.GetProperty("status").GetString());
        Assert.Equal("error", body.GetProperty("database").GetString());
    }

    [Fact]
    public async Task VideoProxyStreamsPlaylistsAndSegments()
    {
        var hits = new UpstreamHits();
        var holder = new UriHolder();
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        var upstream = upstreamBuilder.Build();
        upstream.MapGet("/cam1/index.m3u8", () =>
        {
            hits.Playlist++;
            var body = "#EXTM3U\n#EXTINF:1,\nseg.ts\n#EXTINF:1,\n" + holder.BaseUrl + "/cam1/abs.ts\n";
            return Results.Text(body, "application/vnd.apple.mpegurl");
        });
        upstream.MapGet("/cam1/seg.ts", () =>
        {
            hits.Segment++;
            return Results.Bytes([1, 2, 3, 4], "video/mp2t");
        });
        upstream.MapGet("/cam1/abs.ts", () =>
        {
            hits.Absolute++;
            return Results.Bytes([9, 9], "video/mp2t");
        });
        await upstream.StartAsync();
        holder.BaseUrl = upstream.Urls.Single().TrimEnd('/');

        try
        {
            await using var factory = CreateFactory(_postgres.ConnectionString, ("CATSTREAM_MEDIAMTX_BASE_URL", holder.BaseUrl));
            using var client = factory.CreateClient();

            var playlist = await client.GetAsync("/api/video/cam1/index.m3u8");
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            Assert.Equal("application/vnd.apple.mpegurl", playlist.Content.Headers.ContentType?.MediaType);
            var text = await playlist.Content.ReadAsStringAsync();
            Assert.Contains("seg.ts", text);
            Assert.Contains("abs.ts", text);
            Assert.DoesNotContain(holder.BaseUrl!, text);

            var segment = await client.GetAsync("/api/video/cam1/seg.ts");
            Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
            Assert.Equal("video/mp2t", segment.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await segment.Content.ReadAsByteArrayAsync());

            var absolute = await client.GetAsync("/api/video/cam1/abs.ts");
            Assert.Equal(new byte[] { 9, 9 }, await absolute.Content.ReadAsByteArrayAsync());

            var unknown = await client.GetAsync("/api/video/cam9/index.m3u8");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            var traversal = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/video/cam1/%2e%2e%2fsecret.ts"));
            Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
            Assert.Equal(1, hits.Playlist);
            Assert.Equal(1, hits.Segment);
            Assert.Equal(1, hits.Absolute);
        }
        finally
        {
            await upstream.StopAsync();
            await upstream.DisposeAsync();
        }
    }

    [Fact]
    public async Task CloudflareAccessProtectsApiAndVideoButNotHealth()
    {
        await using var factory = CreateFactory(
            _postgres.ConnectionString,
            ("CATSTREAM_CF_ACCESS_TEAM", "example"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder"),
            ("CATSTREAM_CORS_ORIGINS", "https://app.example.com"));
        using var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var cameras = await client.GetAsync("/api/cameras");
        Assert.Equal(HttpStatusCode.Unauthorized, cameras.StatusCode);

        var video = await client.GetAsync("/api/video/cam1/index.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, video.StatusCode);

        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/cameras");
        preflight.Headers.Add("Origin", "https://app.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        var cors = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, cors.StatusCode);
        Assert.Equal("https://app.example.com", cors.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task EntraRejectsAnonymousApiCallsAndLeavesHealthOpen()
    {
        await using var factory = CreateFactory(
            _postgres.ConnectionString,
            ("CATSTREAM_ENTRA_ENABLED", "true"),
            ("AZURE_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
            ("AZURE_CLIENT_ID", "00000000-0000-0000-0000-000000000001"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events")).StatusCode);
    }

    private static ApiFactory CreateFactory(string connectionString, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = connectionString,
            ["CATSTREAM_CAMERAS"] = "cam1|Food bowl|food;cam2|Water bowl|water",
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class UpstreamHits
    {
        public int Playlist { get; set; }
        public int Segment { get; set; }
        public int Absolute { get; set; }
    }

    private sealed class UriHolder
    {
        public string? BaseUrl { get; set; }
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;

    public ApiFactory(Dictionary<string, string?> settings)
    {
        _settings = settings;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in _settings)
        {
            if (value is not null)
            {
                builder.UseSetting(key, value);
            }
        }
    }
}

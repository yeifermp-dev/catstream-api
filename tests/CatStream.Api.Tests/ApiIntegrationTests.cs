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
        await connection.ExecuteAsync(
            """
            DROP TABLE IF EXISTS events;
            DROP TABLE IF EXISTS camera_status;
            DROP TABLE IF EXISTS cameras;
            """);
        var sqlPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "001_init.sql");
        var sql = await File.ReadAllTextAsync(sqlPath);
        await connection.ExecuteAsync(sql);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync("TRUNCATE events, camera_status, cameras;");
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
            INSERT INTO cameras (id, name, location) VALUES
                ('cam1', 'Food bowl', 'food bowl'),
                ('cam2', 'Water bowl', 'water bowl');

            INSERT INTO camera_status (camera_id, connected, fps, mode, model_loaded, updated_at) VALUES
                ('cam1', true, 15, 'run', true, timestamptz '2026-11-04 12:00:00+00'),
                ('cam2', false, 0, 'run', true, timestamptz '2026-11-03 08:00:00+00');

            INSERT INTO events (id, camera_id, cat, activity, confidence, started_at, ended_at) VALUES
                ('00000000-0000-4000-8000-000000000001', 'cam1', 'CatA', 'eating', 0.91, timestamptz '2026-11-04 03:30:00+00', timestamptz '2026-11-04 03:40:00+00'),
                ('00000000-0000-4000-8000-000000000002', 'cam1', 'CatA', 'drinking', NULL, timestamptz '2026-11-04 18:00:00+00', NULL),
                ('00000000-0000-4000-8000-000000000003', 'cam2', 'CatB', 'eating', 0.70, timestamptz '2026-11-04 18:05:00+00', NULL);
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

        var events = await ReadAsync(await client.GetAsync("/api/events?limit=2"));
        Assert.Equal(2, events.GetArrayLength());
        Assert.Equal("CatB", events[0].GetProperty("cat").GetString());
        Assert.Equal("eating", events[0].GetProperty("activity").GetString());
        Assert.Equal("catb_eating", events[0].GetProperty("label").GetString());
        Assert.Equal(0.7, events[0].GetProperty("confidence").GetDouble(), 3);
        Assert.InRange(events[0].GetProperty("confidence").GetDouble(), 0, 1);
        Assert.True(events[0].GetProperty("startedAt").GetDateTimeOffset() > events[1].GetProperty("startedAt").GetDateTimeOffset());
        Assert.True(events[0].GetProperty("endedAt").ValueKind == JsonValueKind.Null);
        Assert.Equal("CatA", events[1].GetProperty("cat").GetString());
        Assert.Equal("drinking", events[1].GetProperty("activity").GetString());
        Assert.Equal("cata_drinking", events[1].GetProperty("label").GetString());
        Assert.True(events[1].GetProperty("confidence").ValueKind == JsonValueKind.Null);

        var foodOnly = await ReadAsync(await client.GetAsync("/api/events?cameraId=cam2"));
        Assert.Equal(1, foodOnly.GetArrayLength());
        Assert.Equal("CatB", foodOnly[0].GetProperty("cat").GetString());
        Assert.Equal("eating", foodOnly[0].GetProperty("activity").GetString());

        var before = DateTimeOffset.Parse("2026-11-04T18:05:00Z");
        var page = await ReadAsync(await client.GetAsync("/api/events?before=2026-11-04T18:05:00Z&limit=10"));
        Assert.Equal(2, page.GetArrayLength());
        Assert.All(page.EnumerateArray(), item => Assert.True(item.GetProperty("startedAt").GetDateTimeOffset() < before));
        Assert.Contains(page.EnumerateArray(), item => item.GetProperty("cat").GetString() == "CatA" && item.GetProperty("activity").GetString() == "drinking");

        var previousDay = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-03&tz=America/Los_Angeles"));
        Assert.Equal("2026-11-03", previousDay.GetProperty("date").GetString());
        Assert.Equal("America/Los_Angeles", previousDay.GetProperty("timezone").GetString());
        Assert.Equal("CatA", previousDay.GetProperty("cats")[0].GetProperty("cat").GetString());
        Assert.Equal(1, previousDay.GetProperty("cats")[0].GetProperty("eating").GetInt32());
        Assert.Equal(0, previousDay.GetProperty("cats")[0].GetProperty("drinking").GetInt32());

        var localDay = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=America/Los_Angeles"));
        Assert.Equal(2, localDay.GetProperty("cats").GetArrayLength());
        Assert.Equal("CatA", localDay.GetProperty("cats")[0].GetProperty("cat").GetString());
        Assert.Equal(0, localDay.GetProperty("cats")[0].GetProperty("eating").GetInt32());
        Assert.Equal(1, localDay.GetProperty("cats")[0].GetProperty("drinking").GetInt32());
        Assert.Equal("CatB", localDay.GetProperty("cats")[1].GetProperty("cat").GetString());
        Assert.Equal(1, localDay.GetProperty("cats")[1].GetProperty("eating").GetInt32());

        var missing = await client.GetAsync("/api/missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not found", (await ReadAsync(missing)).GetProperty("error").GetString());

        var badDate = await client.GetAsync("/api/stats/daily?date=04-11-2026&tz=America/Los_Angeles");
        Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace((await ReadAsync(badDate)).GetProperty("error").GetString()));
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
            Assert.Contains("/api/video/cam1/seg.ts", text);
            Assert.Contains("/api/video/cam1/abs.ts", text);
            Assert.DoesNotContain(holder.BaseUrl!, text);
            foreach (var line in text.Split('\n'))
            {
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                Assert.StartsWith("/api/video/cam1/", line);
            }

            var segment = await client.GetAsync("/api/video/cam1/seg.ts");
            Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
            Assert.Equal("video/mp2t", segment.Content.Headers.ContentType?.MediaType);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await segment.Content.ReadAsByteArrayAsync());

            var absolute = await client.GetAsync("/api/video/cam1/abs.ts");
            Assert.Equal(new byte[] { 9, 9 }, await absolute.Content.ReadAsByteArrayAsync());

            var unknown = await client.GetAsync("/api/video/cam9/index.m3u8");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("unknown camera", (await ReadAsync(unknown)).GetProperty("error").GetString());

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
        Assert.Equal("unauthorized", (await ReadAsync(cameras)).GetProperty("error").GetString());

        var video = await client.GetAsync("/api/video/cam1/index.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, video.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(video)).GetProperty("error").GetString());

        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/video/cam1/index.m3u8");
        preflight.Headers.Add("Origin", "https://app.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization,cf-access-token,CF-Access-Client-Id,CF-Access-Client-Secret,range");
        var cors = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, cors.StatusCode);
        Assert.Equal("https://app.example.com", cors.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal("true", cors.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        var allowHeaders = string.Join(',', cors.Headers.GetValues("Access-Control-Allow-Headers"));
        Assert.Contains("authorization", allowHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cf-access-token", allowHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cf-access-client-id", allowHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cf-access-client-secret", allowHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("range", allowHeaders, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("*", allowHeaders);

        var otherOrigin = new HttpRequestMessage(HttpMethod.Options, "/api/cameras");
        otherOrigin.Headers.Add("Origin", "https://other.example.com");
        otherOrigin.Headers.Add("Access-Control-Request-Method", "GET");
        var rejected = await client.SendAsync(otherOrigin);
        Assert.False(rejected.Headers.Contains("Access-Control-Allow-Origin"));

        var healthWithOrigin = new HttpRequestMessage(HttpMethod.Get, "/health");
        healthWithOrigin.Headers.Add("Origin", "https://app.example.com");
        var healthCors = await client.SendAsync(healthWithOrigin);
        Assert.Equal(HttpStatusCode.OK, healthCors.StatusCode);
        Assert.False(healthCors.Headers.Contains("Access-Control-Allow-Origin"));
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
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
            ["CATSTREAM_STATUS_MAX_AGE_SECONDS"] = "0",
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

using System.Net;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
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
            DROP TABLE IF EXISTS event_corrections;
            DROP TABLE IF EXISTS events;
            DROP TABLE IF EXISTS camera_status;
            DROP TABLE IF EXISTS cameras;
            """);
        var sqlPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "001_init.sql");
        var sql = await File.ReadAllTextAsync(sqlPath);
        await connection.ExecuteAsync(sql);
        await using var dataSource = NpgsqlDataSource.Create(ConnectionString);
        await PushSchema.ApplyAsync(dataSource);
        await ResetAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public async Task ResetAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await connection.ExecuteAsync(
            """
            TRUNCATE push_tickets, push_sent, push_tokens, web_push_subscriptions;
            UPDATE push_state SET initialized = false, cursor_at = NULL, cursor_id = NULL WHERE id = 1;
            TRUNCATE event_corrections, events, camera_status, cameras;
            """);
    }
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

[Collection("postgres")]
public class ApiIntegrationTests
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
                ('00000000-0000-4000-8000-000000000002', 'cam1', 'CatA', 'drinking', 0.80, timestamptz '2026-11-04 18:00:00+00', NULL),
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
        Assert.True(events[0].GetProperty("endedAt").ValueKind == JsonValueKind.Null);
        Assert.Equal("CatA", events[1].GetProperty("cat").GetString());
        Assert.Equal("drinking", events[1].GetProperty("activity").GetString());
        Assert.Equal("cata_drinking", events[1].GetProperty("label").GetString());

        var foodOnly = await ReadAsync(await client.GetAsync("/api/events?cameraId=cam2"));
        Assert.Equal(1, foodOnly.GetArrayLength());
        Assert.Equal("CatB", foodOnly[0].GetProperty("cat").GetString());
        Assert.Equal("eating", foodOnly[0].GetProperty("activity").GetString());

        var page = await ReadAsync(await client.GetAsync("/api/events?before=2026-11-04T18:05:00Z&limit=10"));
        Assert.Equal(2, page.GetArrayLength());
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
    public async Task VideoProxyCompletesTheMediaMtxCookieCheck()
    {
        const string session = "11111111-1111-4111-8111-111111111111";
        var calls = new List<UpstreamCall>();
        var holder = new UriHolder();
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        var upstream = upstreamBuilder.Build();
        upstream.Use(async (context, next) =>
        {
            var call = new UpstreamCall
            {
                Path = context.Request.Path.Value ?? "",
                Query = context.Request.QueryString.Value ?? "",
                Cookie = context.Request.Headers.Cookie.ToString(),
            };
            lock (calls)
            {
                calls.Add(call);
            }

            await next();
            call.Status = context.Response.StatusCode;
        });
        upstream.MapGet("/cam1/index.m3u8", (HttpContext context) =>
        {
            if (!HasCookie(context, "cookieCheck", "1"))
            {
                var extra = context.Request.QueryString.Value;
                var location = "/cam1/index.m3u8?cookieCheck=1";
                if (!string.IsNullOrEmpty(extra) && extra != "?")
                {
                    location += "&" + extra.TrimStart('?');
                }

                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = location;
                context.Response.Headers.Append("Set-Cookie", "cookieCheck=1; Path=/cam1; HttpOnly; Secure; SameSite=None; Partitioned");
                return Task.CompletedTask;
            }

            var body = string.Join(
                '\n',
                "#EXTM3U",
                "#EXT-X-STREAM-INF:BANDWIDTH=1000",
                "video_stream.m3u8?session=" + session,
                "#EXT-X-STREAM-INF:BANDWIDTH=2000",
                holder.BaseUrl + "/cam1/alt_stream.m3u8?session=" + session,
                "#EXT-X-STREAM-INF:BANDWIDTH=3000",
                "/cam1/main_stream.m3u8?session=" + session + "&extra=1",
                "#EXT-X-STREAM-INF:BANDWIDTH=4000",
                "plain_stream.m3u8",
                "");
            context.Response.ContentType = "application/vnd.apple.mpegurl";
            context.Response.Headers.Append("Set-Cookie", "hlsSession=" + session + "; Path=/cam1; HttpOnly; Secure; SameSite=None; Partitioned");
            return context.Response.WriteAsync(body);
        });
        upstream.MapGet("/cam1/{name}", (HttpContext context, string name) =>
        {
            if (name is "off.m3u8")
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "/secret.ts";
                return Task.CompletedTask;
            }

            if (name is "away.m3u8")
            {
                context.Response.StatusCode = StatusCodes.Status302Found;
                context.Response.Headers.Location = "http://127.0.0.1:1/cam1/index.m3u8";
                return Task.CompletedTask;
            }

            if (!HasSession(context, session))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            if (name is "video_stream.m3u8" or "alt_stream.m3u8" or "main_stream.m3u8" or "plain_stream.m3u8")
            {
                var body = string.Join(
                    '\n',
                    "#EXTM3U",
                    "#EXT-X-MAP:URI=\"" + holder.BaseUrl + "/cam1/init.mp4?session=" + session + "\"",
                    "#EXTINF:1,",
                    "seg001.m4s?session=" + session,
                    "#EXTINF:1,",
                    "/cam1/seg002.ts?session=" + session,
                    "#EXTINF:1,",
                    "seg003.mp4?session=" + session,
                    "");
                context.Response.ContentType = "application/vnd.apple.mpegurl";
                return context.Response.WriteAsync(body);
            }

            var bytes = name switch
            {
                "init.mp4" => new byte[] { 1, 0, 0 },
                "seg001.m4s" => new byte[] { 2, 0, 0 },
                "seg002.ts" => new byte[] { 3, 0, 0 },
                "seg003.mp4" => new byte[] { 4, 0, 0 },
                _ => null,
            };
            if (bytes is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            }

            context.Response.ContentType = name.EndsWith(".ts", StringComparison.Ordinal) ? "video/mp2t" : "video/mp4";
            return context.Response.Body.WriteAsync(bytes).AsTask();
        });
        await upstream.StartAsync();
        holder.BaseUrl = upstream.Urls.Single().TrimEnd('/');

        try
        {
            await using var factory = CreateFactory(_postgres.ConnectionString, ("CATSTREAM_MEDIAMTX_BASE_URL", holder.BaseUrl));
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = false,
            });

            var index = new HttpRequestMessage(HttpMethod.Get, "/api/video/cam1/index.m3u8?track=main");
            index.Headers.TryAddWithoutValidation("Cookie", "theme=dark");
            var playlist = await client.SendAsync(index);
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            AssertLocationStaysOnCamera(playlist, "cam1");
            Assert.False(playlist.Headers.Contains("Location"));
            var playlistText = await playlist.Content.ReadAsStringAsync();
            var expectedPlaylist = string.Join(
                '\n',
                "#EXTM3U",
                "#EXT-X-STREAM-INF:BANDWIDTH=1000",
                "video_stream.m3u8?session=" + session,
                "#EXT-X-STREAM-INF:BANDWIDTH=2000",
                "alt_stream.m3u8?session=" + session,
                "#EXT-X-STREAM-INF:BANDWIDTH=3000",
                "main_stream.m3u8?session=" + session + "&extra=1",
                "#EXT-X-STREAM-INF:BANDWIDTH=4000",
                "plain_stream.m3u8?session=" + session,
                "");
            Assert.Equal(expectedPlaylist, playlistText);
            Assert.DoesNotContain(holder.BaseUrl!, playlistText);
            Assert.True(playlist.Headers.TryGetValues("Set-Cookie", out var setCookies));
            var sessionCookie = Assert.Single(setCookies);
            Assert.Equal(
                "hlsSession=" + session + "; Path=/api/video/cam1/; HttpOnly; Secure; SameSite=None; Partitioned",
                sessionCookie);
            Assert.DoesNotContain("Path=/cam1;", sessionCookie, StringComparison.Ordinal);

            UpstreamCall[] seen;
            lock (calls)
            {
                seen = calls.ToArray();
            }

            Assert.Equal(2, seen.Length);
            Assert.Equal("/cam1/index.m3u8", seen[0].Path);
            Assert.Equal("?track=main", seen[0].Query);
            Assert.Equal("", seen[0].Cookie);
            Assert.Equal(StatusCodes.Status302Found, seen[0].Status);
            Assert.Equal("/cam1/index.m3u8", seen[1].Path);
            Assert.Equal("?cookieCheck=1&track=main", seen[1].Query);
            Assert.Equal("cookieCheck=1", seen[1].Cookie);
            Assert.Equal(StatusCodes.Status200OK, seen[1].Status);

            var variant = await SendVideoAsync(client, "/api/video/cam1/video_stream.m3u8?session=" + session, session);
            Assert.Equal(HttpStatusCode.OK, variant.StatusCode);
            AssertLocationStaysOnCamera(variant, "cam1");
            var variantText = await variant.Content.ReadAsStringAsync();
            var expectedVariant = string.Join(
                '\n',
                "#EXTM3U",
                "#EXT-X-MAP:URI=\"init.mp4?session=" + session + "\"",
                "#EXTINF:1,",
                "seg001.m4s?session=" + session,
                "#EXTINF:1,",
                "seg002.ts?session=" + session,
                "#EXTINF:1,",
                "seg003.mp4?session=" + session,
                "");
            Assert.Equal(expectedVariant, variantText);
            Assert.DoesNotContain(holder.BaseUrl!, variantText);

            var plain = await SendVideoAsync(client, "/api/video/cam1/plain_stream.m3u8?session=" + session, session);
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            Assert.Equal(expectedVariant, await plain.Content.ReadAsStringAsync());

            var main = await SendVideoAsync(client, "/api/video/cam1/main_stream.m3u8?session=" + session + "&extra=1", session);
            Assert.Equal(HttpStatusCode.OK, main.StatusCode);
            Assert.Equal(expectedVariant, await main.Content.ReadAsStringAsync());

            Assert.Equal(new byte[] { 1, 0, 0 }, await ReadVideoAsync(client, "/api/video/cam1/init.mp4?session=" + session, session, "video/mp4"));
            Assert.Equal(new byte[] { 2, 0, 0 }, await ReadVideoAsync(client, "/api/video/cam1/seg001.m4s?session=" + session, session, "video/mp4"));
            Assert.Equal(new byte[] { 3, 0, 0 }, await ReadVideoAsync(client, "/api/video/cam1/seg002.ts?session=" + session, session, "video/mp2t"));
            Assert.Equal(new byte[] { 4, 0, 0 }, await ReadVideoAsync(client, "/api/video/cam1/seg003.mp4?session=" + session, session, "video/mp4"));

            var bare = await client.GetAsync("/api/video/cam1/seg003.mp4");
            Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);
            AssertLocationStaysOnCamera(bare, "cam1");

            var offCamera = await client.GetAsync("/api/video/cam1/off.m3u8");
            Assert.Equal(HttpStatusCode.BadGateway, offCamera.StatusCode);
            Assert.Equal("upstream redirect", (await ReadAsync(offCamera)).GetProperty("error").GetString());
            AssertLocationStaysOnCamera(offCamera, "cam1");
            Assert.False(offCamera.Headers.Contains("Location"));

            var offOrigin = await client.GetAsync("/api/video/cam1/away.m3u8");
            Assert.Equal(HttpStatusCode.BadGateway, offOrigin.StatusCode);
            Assert.Equal("upstream redirect", (await ReadAsync(offOrigin)).GetProperty("error").GetString());
            Assert.False(offOrigin.Headers.Contains("Location"));
            Assert.DoesNotContain("127.0.0.1:1", await offOrigin.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            lock (calls)
            {
                Assert.All(calls, call =>
                {
                    Assert.StartsWith("/cam1/", call.Path, StringComparison.Ordinal);
                    Assert.DoesNotContain("theme", call.Cookie, StringComparison.Ordinal);
                    Assert.DoesNotContain("secret", call.Path, StringComparison.Ordinal);
                });
                Assert.Contains(calls, call => call.Path == "/cam1/video_stream.m3u8" && call.Query == "?session=" + session && call.Cookie == "hlsSession=" + session && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/main_stream.m3u8" && call.Query == "?session=" + session + "&extra=1" && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/init.mp4" && call.Query == "?session=" + session && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/seg001.m4s" && call.Query == "?session=" + session && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/seg002.ts" && call.Query == "?session=" + session && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/seg003.mp4" && call.Query == "?session=" + session && call.Status == StatusCodes.Status200OK);
                Assert.Contains(calls, call => call.Path == "/cam1/seg003.mp4" && call.Query == "" && call.Status == StatusCodes.Status401Unauthorized);
                Assert.DoesNotContain(calls, call => call.Path == "/secret.ts");
            }

            var unknown = await client.GetAsync("/api/video/cam9/index.m3u8");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            var traversal = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/video/cam1/%2e%2e%2fsecret.ts"));
            Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
        }
        finally
        {
            await upstream.StopAsync();
            await upstream.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnconfiguredEntraClosesApiAndVideoButNotHealth()
    {
        var logs = new List<string>();
        await using var factory = CreateFactory(
            _postgres.ConnectionString,
            ("CATSTREAM_CORS_ORIGINS", "https://app.example.com"));
        factory.OpenWhenUnauthenticated = false;
        factory.InformationLogs = logs;
        using var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var cameras = await client.GetAsync("/api/cameras");
        Assert.Equal(HttpStatusCode.Unauthorized, cameras.StatusCode);
        Assert.Equal("application/json", cameras.Content.Headers.ContentType?.MediaType);
        Assert.Equal("unauthorized", (await ReadAsync(cameras)).GetProperty("error").GetString());
        Assert.Contains("Bearer", cameras.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);

        var video = await client.GetAsync("/api/video/cam1/index.m3u8");
        Assert.Equal(HttpStatusCode.Unauthorized, video.StatusCode);
        Assert.Contains(logs, line => line.Contains("entra bearer is the only auth mode and it is not configured", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("CATSTREAM_ENTRA_TENANT_ID", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("CATSTREAM_ENTRA_API_AUDIENCE", StringComparison.Ordinal));

        var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/cameras");
        preflight.Headers.Add("Origin", "https://app.example.com");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        preflight.Headers.Add("Access-Control-Request-Headers", "authorization");
        var cors = await client.SendAsync(preflight);
        Assert.Equal(HttpStatusCode.NoContent, cors.StatusCode);
        Assert.Equal("https://app.example.com", cors.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.DoesNotContain("*", cors.Headers.GetValues("Access-Control-Allow-Origin").Single(), StringComparison.Ordinal);
        Assert.Equal("true", cors.Headers.GetValues("Access-Control-Allow-Credentials").Single());
        var allowHeaders = string.Join(',', cors.Headers.GetValues("Access-Control-Allow-Headers"));
        Assert.Contains("authorization", allowHeaders, StringComparison.OrdinalIgnoreCase);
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
        var denied = await client.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal("application/json", denied.Content.Headers.ContentType?.MediaType);
        Assert.Equal("unauthorized", (await ReadAsync(denied)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task WebRootDoesNotChangeAHealthyDatabaseCheck()
    {
        var root = Directory.CreateTempSubdirectory("catstream-web-").FullName;
        ApiFactory? factory = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<!doctype html><title>index</title>");
            factory = CreateFactory(_postgres.ConnectionString, ("CATSTREAM_WEB_ROOT", root));
            using var client = factory.CreateClient();
            var health = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
            var body = await ReadAsync(health);
            Assert.Equal("ok", body.GetProperty("status").GetString());
            Assert.Equal("ok", body.GetProperty("database").GetString());
        }
        finally
        {
            if (factory is not null)
            {
                await factory.DisposeAsync();
            }

            Directory.Delete(root, true);
        }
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

    private static void AssertLocationStaysOnCamera(HttpResponseMessage response, string cameraId)
    {
        if (!response.Headers.TryGetValues("Location", out var locations))
        {
            return;
        }

        foreach (var location in locations)
        {
            Assert.StartsWith("/api/video/" + cameraId + "/", location, StringComparison.Ordinal);
        }
    }

    private static async Task<HttpResponseMessage> SendVideoAsync(HttpClient client, string path, string session)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Cookie", "hlsSession=" + session);
        var response = await client.SendAsync(request);
        AssertLocationStaysOnCamera(response, "cam1");
        return response;
    }

    private static async Task<byte[]> ReadVideoAsync(HttpClient client, string path, string session, string mediaType)
    {
        var response = await SendVideoAsync(client, path, session);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static bool HasCookie(HttpContext context, string name, string value)
    {
        return HasPair(context.Request.Headers.Cookie.ToString(), name, value);
    }

    private static bool HasSession(HttpContext context, string session)
    {
        return context.Request.Query["session"] == session && HasCookie(context, "hlsSession", session);
    }

    private static bool HasPair(string header, string name, string value)
    {
        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == name + "=" + value)
            {
                return true;
            }
        }

        return false;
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

    private sealed class UpstreamCall
    {
        public string Path { get; set; } = "";
        public string Query { get; set; } = "";
        public string Cookie { get; set; } = "";
        public int Status { get; set; }
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;
    private readonly List<string>? _warnings;

    public HttpMessageHandler? EntraMetadata { get; set; }

    public List<string>? InformationLogs { get; set; }

    public bool OpenWhenUnauthenticated { get; set; } = true;

    public ApiFactory(Dictionary<string, string?> settings, List<string>? warnings = null)
    {
        _settings = settings;
        _warnings = warnings;
    }

    private static bool RequiresAuthentication(IReadOnlyDictionary<string, string?> settings)
    {
        if (string.Equals(Value(settings, "CATSTREAM_ENTRA_ENABLED"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return HasValue(settings, "CATSTREAM_ENTRA_TENANT_ID") && HasValue(settings, "CATSTREAM_ENTRA_API_AUDIENCE");
    }

    private static bool HasValue(IReadOnlyDictionary<string, string?> settings, string key)
    {
        return settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value);
    }

    private static string? Value(IReadOnlyDictionary<string, string?> settings, string key)
    {
        return settings.TryGetValue(key, out var value) ? value : null;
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

        var warnings = _warnings;
        var entraMetadata = EntraMetadata;
        var information = InformationLogs;
        var open = OpenWhenUnauthenticated && !RequiresAuthentication(_settings);
        if (!open && warnings is null && entraMetadata is null && information is null)
        {
            return;
        }

        builder.ConfigureTestServices(services =>
        {
            if (open)
            {
                services.PostConfigure<AuthorizationOptions>(options => options.FallbackPolicy = null);
            }

            if (entraMetadata is not null)
            {
                services.PostConfigure<JwtBearerOptions>(EntraBearer.Scheme, options =>
                {
                    options.BackchannelHttpHandler = entraMetadata;
                    var httpClient = new HttpClient(entraMetadata, disposeHandler: false);
                    options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                        options.MetadataAddress ?? "",
                        new OpenIdConnectConfigurationRetriever(),
                        new HttpDocumentRetriever(httpClient) { RequireHttps = options.RequireHttpsMetadata });
                });
            }

            if (warnings is not null)
            {
                services.AddSingleton<ILoggerProvider>(new WarningLoggerProvider(warnings));
            }

            if (information is not null)
            {
                services.AddSingleton<ILoggerProvider>(new InformationLoggerProvider(information));
            }
        });
    }

    private sealed class InformationLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _lines;

        public InformationLoggerProvider(List<string> lines)
        {
            _lines = lines;
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new InformationLogger(_lines);
        }

        public void Dispose()
        {
        }

        private sealed class InformationLogger : ILogger
        {
            private readonly List<string> _lines;

            public InformationLogger(List<string> lines)
            {
                _lines = lines;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel >= LogLevel.Information;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Information)
                {
                    return;
                }

                lock (_lines)
                {
                    _lines.Add(formatter(state, exception));
                }
            }
        }
    }

    private sealed class WarningLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _warnings;

        public WarningLoggerProvider(List<string> warnings)
        {
            _warnings = warnings;
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new WarningLogger(_warnings);
        }

        public void Dispose()
        {
        }

        private sealed class WarningLogger : ILogger
        {
            private readonly List<string> _warnings;

            public WarningLogger(List<string> warnings)
            {
                _warnings = warnings;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return logLevel >= LogLevel.Warning;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel < LogLevel.Warning)
                {
                    return;
                }

                var message = formatter(state, exception);
                if (message.StartsWith("No XML encryptor configured.", StringComparison.Ordinal))
                {
                    return;
                }

                lock (_warnings)
                {
                    _warnings.Add(message);
                }
            }
        }
    }
}

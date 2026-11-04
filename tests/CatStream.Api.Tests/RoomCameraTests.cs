using System.Net;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CatStream.Api.Tests;

[Collection("postgres")]
public class RoomCameraTests
{
    private readonly PostgresFixture _postgres;

    public RoomCameraTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task CamerasEventsStatsAndVideoTreatTheRoomCameraAsConfigured()
    {
        await _postgres.ResetAsync();
        await using var connection = Open();
        await AllowPresentAsync(connection);
        try
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO cameras (id, name, location) VALUES
                    ('cam0', 'Overview', 'general room'),
                    ('cam1', 'Food bowl', 'food bowl'),
                    ('cam2', 'Water bowl', 'water bowl');
                INSERT INTO events (id, camera_id, cat, activity, confidence, started_at) VALUES
                    ('00000000-0000-4000-8000-000000000041', 'cam0', 'CatA', 'present', NULL, timestamptz '2026-11-04 18:00:00+00'),
                    ('00000000-0000-4000-8000-000000000042', 'cam1', 'CatA', 'eating', 0.5, timestamptz '2026-11-04 18:10:00+00'),
                    ('00000000-0000-4000-8000-000000000043', 'cam0', 'CatB', 'present', NULL, timestamptz '2026-11-04 18:20:00+00');
                """);

            await using var factory = Factory(("CATSTREAM_CAMERA_IDS", "cam0,cam1,cam2"));
            using var client = factory.CreateClient();

            var cameras = await ReadAsync(await client.GetAsync("/api/cameras"));
            Assert.Equal(3, cameras.GetArrayLength());
            Assert.Equal("cam0", cameras[0].GetProperty("id").GetString());
            Assert.Equal("room", cameras[0].GetProperty("kind").GetString());
            Assert.Equal("/api/video/cam0/index.m3u8", cameras[0].GetProperty("hlsUrl").GetString());
            Assert.Equal("food", cameras[1].GetProperty("kind").GetString());
            Assert.Equal("water", cameras[2].GetProperty("kind").GetString());

            var events = await ReadAsync(await client.GetAsync("/api/events?cameraId=cam0"));
            Assert.Equal(2, events.GetArrayLength());
            Assert.Equal("present", events[0].GetProperty("activity").GetString());
            Assert.Equal("catb_present", events[0].GetProperty("label").GetString());
            Assert.Equal("present", events[1].GetProperty("activity").GetString());

            var stats = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=America/Los_Angeles"));
            Assert.Equal(1, stats.GetProperty("cats").GetArrayLength());
            Assert.Equal("CatA", stats.GetProperty("cats")[0].GetProperty("cat").GetString());
            Assert.Equal(1, stats.GetProperty("cats")[0].GetProperty("eating").GetInt32());
            Assert.Equal(0, stats.GetProperty("cats")[0].GetProperty("drinking").GetInt32());

            await using var defaults = Factory();
            using var defaultClient = defaults.CreateClient();
            var listed = await ReadAsync(await defaultClient.GetAsync("/api/cameras"));
            Assert.DoesNotContain(listed.EnumerateArray(), item => item.GetProperty("id").GetString() == "cam0");
            Assert.Equal(HttpStatusCode.NotFound, (await defaultClient.GetAsync("/api/video/cam0/index.m3u8")).StatusCode);
        }
        finally
        {
            await RestoreActivitiesAsync(connection);
        }
    }

    [Fact]
    public async Task RoleAndKindOverrideBeatLocation()
    {
        await _postgres.ResetAsync();
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            ALTER TABLE cameras ADD COLUMN IF NOT EXISTS role text;
            INSERT INTO cameras (id, name, location, role) VALUES
                ('cam0', 'Overview', 'hallway', 'room'),
                ('cam1', 'Food bowl', 'food bowl', NULL);
            """);
        try
        {
            await using var fromRole = Factory(("CATSTREAM_CAMERA_IDS", "cam0,cam1"));
            using var roleClient = fromRole.CreateClient();
            var roleCameras = await ReadAsync(await roleClient.GetAsync("/api/cameras"));
            Assert.Equal("room", roleCameras[0].GetProperty("kind").GetString());
            Assert.Equal("food", roleCameras[1].GetProperty("kind").GetString());

            await using var overridden = Factory(
                ("CATSTREAM_CAMERA_IDS", "cam0,cam1"),
                ("CATSTREAM_CAMERA_KINDS", "cam0=water"));
            using var overrideClient = overridden.CreateClient();
            var overriddenCameras = await ReadAsync(await overrideClient.GetAsync("/api/cameras"));
            Assert.Equal("water", overriddenCameras[0].GetProperty("kind").GetString());
        }
        finally
        {
            await connection.ExecuteAsync("ALTER TABLE cameras DROP COLUMN IF EXISTS role");
        }
    }

    [Fact]
    public async Task VideoProxyAllowsTheRoomCameraWhenItIsListed()
    {
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        var upstream = upstreamBuilder.Build();
        upstream.MapGet("/cam0/index.m3u8", () => Results.Text("#EXTM3U\n", "application/vnd.apple.mpegurl"));
        await upstream.StartAsync();
        var baseUrl = upstream.Urls.Single().TrimEnd('/');
        try
        {
            await using var factory = Factory(
                ("CATSTREAM_CAMERA_IDS", "cam0,cam1,cam2"),
                ("CATSTREAM_MEDIAMTX_BASE_URL", baseUrl));
            using var client = factory.CreateClient();
            var playlist = await client.GetAsync("/api/video/cam0/index.m3u8");
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            Assert.Equal("application/vnd.apple.mpegurl", playlist.Content.Headers.ContentType?.MediaType);
            Assert.Contains("#EXTM3U", await playlist.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            await upstream.StopAsync();
            await upstream.DisposeAsync();
        }
    }

    private ApiFactory Factory(params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = _postgres.ConnectionString,
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
            ["CATSTREAM_STATUS_MAX_AGE_SECONDS"] = "0",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings);
    }

    private NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_postgres.ConnectionString);
        connection.Open();
        return connection;
    }

    private static async Task AllowPresentAsync(NpgsqlConnection connection)
    {
        await connection.ExecuteAsync(
            """
            ALTER TABLE events DROP CONSTRAINT IF EXISTS events_activity_check;
            ALTER TABLE events ADD CONSTRAINT events_activity_check
                CHECK (activity IN ('eating', 'drinking', 'present'));
            """);
    }

    private static async Task RestoreActivitiesAsync(NpgsqlConnection connection)
    {
        await connection.ExecuteAsync(
            """
            DELETE FROM events WHERE activity = 'present';
            ALTER TABLE events DROP CONSTRAINT IF EXISTS events_activity_check;
            ALTER TABLE events ADD CONSTRAINT events_activity_check
                CHECK (activity IN ('eating', 'drinking'));
            """);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

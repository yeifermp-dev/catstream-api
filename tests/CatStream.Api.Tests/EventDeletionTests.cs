using System.Net;
using System.Text;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Npgsql;

namespace CatStream.Api.Tests;

[Collection("postgres")]
public class EventDeletionTests
{
    private const string EventId = "00000000-0000-4000-8000-0000000000d1";
    private const string OtherId = "00000000-0000-4000-8000-0000000000d2";

    private readonly PostgresFixture _postgres;

    public EventDeletionTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task DeleteOneEventRemovesTheCorrectionAndRejectsABadId()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        await using (var connection = Open())
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES (@Id, 'label-a', 'labeled')
                """,
                new { Id = Guid.Parse(EventId) });
        }

        await using var factory = Factory();
        using var client = factory.CreateClient();

        var bad = await client.DeleteAsync("/api/events/not-a-uuid");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("id must be a uuid", (await ReadAsync(bad)).GetProperty("error").GetString());
        Assert.Equal(2, await EventCountAsync());

        var missing = await client.DeleteAsync("/api/events/00000000-0000-4000-8000-0000000000ff");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", (await ReadAsync(missing)).GetProperty("error").GetString());

        var deleted = await client.DeleteAsync("/api/events/" + EventId);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(string.Empty, await deleted.Content.ReadAsStringAsync());
        Assert.Equal(1, await EventCountAsync());
        await using (var connection = Open())
        {
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM event_corrections WHERE event_id = @Id",
                new { Id = Guid.Parse(EventId) }));
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM events WHERE id = @Id",
                new { Id = Guid.Parse(OtherId) }));
        }
    }

    [Fact]
    public async Task DeleteAllRequiresConfirmAndClearsCorrections()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        await using (var connection = Open())
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status) VALUES
                    (@EventId, 'label-a', 'labeled'),
                    (@OtherId, NULL, 'skip')
                """,
                new { EventId = Guid.Parse(EventId), OtherId = Guid.Parse(OtherId) });
        }

        await using var factory = Factory();
        using var client = factory.CreateClient();

        var missing = await client.DeleteAsync("/api/events");
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("confirm=all is required", (await ReadAsync(missing)).GetProperty("error").GetString());
        var other = await client.DeleteAsync("/api/events?confirm=yes");
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal(2, await EventCountAsync());

        var deleted = await client.DeleteAsync("/api/events?confirm=all");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal(2, (await ReadAsync(deleted)).GetProperty("deleted").GetInt32());
        Assert.Equal(0, await EventCountAsync());
        await using (var connection = Open())
        {
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM event_corrections"));
        }

        var again = await client.DeleteAsync("/api/events?confirm=all");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(0, (await ReadAsync(again)).GetProperty("deleted").GetInt32());
    }

    [Fact]
    public async Task SnapshotUnlinkFailureDoesNotFailTheDelete()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var root = Directory.CreateTempSubdirectory("snap-del-");
        var outside = Directory.CreateTempSubdirectory("snap-del-out-");
        var warnings = new List<string>();
        var relative = "cam1/frame.jpg";
        var directory = Path.Combine(root.FullName, "cam1");
        var file = Path.Combine(directory, "frame.jpg");
        var marker = "SNAPSHOT_BYTES_MARKER";
        try
        {
            await AddSnapshotColumnsAsync();
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(file, marker);
            var secret = Path.Combine(outside.FullName, "secret.jpg");
            await File.WriteAllTextAsync(secret, marker);
            await using (var connection = Open())
            {
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = @Path WHERE id = @Id",
                    new { Path = relative, Id = Guid.Parse(EventId) });
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = @Path WHERE id = @Id",
                    new { Path = "../secret.jpg", Id = Guid.Parse(OtherId) });
            }

            SnapshotPathTests.UnixModes.Set(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await using var factory = Factory(warnings, ("CATSTREAM_SNAPSHOT_DIR", root.FullName));
            using var client = factory.CreateClient();

            var denied = await client.DeleteAsync("/api/events/" + EventId);
            Assert.Equal(HttpStatusCode.NoContent, denied.StatusCode);
            Assert.Equal(marker, await File.ReadAllTextAsync(file));
            var denial = Assert.Single(warnings);
            Assert.Contains("not permitted", denial, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, denial, StringComparison.Ordinal);
            Assert.DoesNotContain(relative, denial, StringComparison.Ordinal);

            warnings.Clear();
            var escaped = await client.DeleteAsync("/api/events/" + OtherId);
            Assert.Equal(HttpStatusCode.NoContent, escaped.StatusCode);
            Assert.Equal(marker, await File.ReadAllTextAsync(secret));
            var skip = Assert.Single(warnings);
            Assert.Contains("outside the snapshot directory", skip, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, skip, StringComparison.Ordinal);
            Assert.DoesNotContain("secret.jpg", skip, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                SnapshotPathTests.UnixModes.Set(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await DropSnapshotColumnsAsync();
            Directory.Delete(root.FullName, true);
            Directory.Delete(outside.FullName, true);
        }
    }

    [Fact]
    public async Task DeleteRemovesASnapshotWhenTheDirectoryIsWritable()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var root = Directory.CreateTempSubdirectory("snap-del-ok-");
        var file = Path.Combine(root.FullName, "cam1", "frame.jpg");
        try
        {
            await AddSnapshotColumnsAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllBytesAsync(file, [1, 2, 3, 4]);
            await using (var connection = Open())
            {
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = 'cam1/frame.jpg' WHERE id = @Id",
                    new { Id = Guid.Parse(EventId) });
            }

            await using var factory = Factory(("CATSTREAM_SNAPSHOT_DIR", root.FullName));
            using var client = factory.CreateClient();
            Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/events/" + EventId)).StatusCode);
            Assert.False(File.Exists(file));
        }
        finally
        {
            await DropSnapshotColumnsAsync();
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public async Task ApiRoleReceivesDeleteOnEventsWhenTheMigratorCanGrant()
    {
        var sql = PushSchema.ReadEventDeleteSql();
        Assert.Contains("GRANT DELETE ON TABLE public.events TO", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT DELETE ON TABLE events TO <API_ROLE>", sql, StringComparison.Ordinal);

        await _postgres.ResetAsync();
        await using var connection = Open();
        await DropRolesAsync(connection);
        try
        {
            await connection.ExecuteAsync("CREATE ROLE api_role");
            await connection.ExecuteAsync("CREATE ROLE worker_role");
            await using (var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString))
            {
                await PushSchema.ApplyAsync(dataSource);
            }

            Assert.True(await connection.ExecuteScalarAsync<bool>(
                "SELECT has_table_privilege('api_role', 'public.events', 'DELETE')"));
            Assert.False(await connection.ExecuteScalarAsync<bool>(
                "SELECT has_table_privilege('worker_role', 'public.events', 'DELETE')"));
            await connection.ExecuteAsync("GRANT SELECT ON TABLE public.events TO api_role");

            await SeedAsync();
            await connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES (@Id, 'label-a', 'labeled')
                """,
                new { Id = Guid.Parse(EventId) });
            await connection.ExecuteAsync("SET ROLE api_role");
            Assert.Equal(1, await connection.ExecuteAsync(
                "DELETE FROM events WHERE id = @Id",
                new { Id = Guid.Parse(EventId) }));
            await connection.ExecuteAsync("RESET ROLE");
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM event_corrections WHERE event_id = @Id",
                new { Id = Guid.Parse(EventId) }));
        }
        finally
        {
            await connection.ExecuteAsync("RESET ROLE");
            await DropRolesAsync(connection);
        }
    }

    [Fact]
    public async Task DeleteRoutesUseApiAuthentication()
    {
        await _postgres.ResetAsync();
        await using var factory = Factory(
            ("CATSTREAM_ENTRA_ENABLED", "true"),
            ("AZURE_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
            ("AZURE_CLIENT_ID", "00000000-0000-0000-0000-000000000001"));
        using var client = factory.CreateClient();

        var one = await client.DeleteAsync("/api/events/" + EventId);
        var all = await client.DeleteAsync("/api/events?confirm=all");
        Assert.Equal(HttpStatusCode.Unauthorized, one.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, all.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(one)).GetProperty("error").GetString());
    }

    private async Task SeedAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO cameras (id, name, location) VALUES ('cam1', 'Food bowl', 'food bowl');
            INSERT INTO events (id, camera_id, cat, activity, confidence, started_at) VALUES
                (@EventId, 'cam1', 'CatA', 'eating', 0.5, timestamptz '2026-11-04 12:00:00+00'),
                (@OtherId, 'cam1', 'CatB', 'drinking', 0.4, timestamptz '2026-11-04 13:00:00+00');
            """,
            new { EventId = Guid.Parse(EventId), OtherId = Guid.Parse(OtherId) });
    }

    private async Task<int> EventCountAsync()
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM events");
    }

    private async Task AddSnapshotColumnsAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync("ALTER TABLE events ADD COLUMN IF NOT EXISTS snapshot_path text");
    }

    private async Task DropSnapshotColumnsAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync("ALTER TABLE events DROP COLUMN IF EXISTS snapshot_path");
    }

    private NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_postgres.ConnectionString);
        connection.Open();
        return connection;
    }

    private ApiFactory Factory(params (string Key, string? Value)[] extra)
    {
        return Factory(null, extra);
    }

    private ApiFactory Factory(List<string>? warnings, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = _postgres.ConnectionString,
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings, warnings: warnings);
    }

    private static async Task DropRolesAsync(NpgsqlConnection connection)
    {
        await connection.ExecuteAsync(
            """
            DO $$
            BEGIN
              IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'api_role') THEN
                IF to_regclass('public.events') IS NOT NULL THEN
                  EXECUTE 'REVOKE ALL PRIVILEGES ON TABLE public.events FROM api_role';
                END IF;
                IF to_regclass('public.event_corrections') IS NOT NULL THEN
                  EXECUTE 'REVOKE ALL PRIVILEGES ON TABLE public.event_corrections FROM api_role';
                  EXECUTE 'REVOKE ALL PRIVILEGES ON SEQUENCE public.event_corrections_id_seq FROM api_role';
                END IF;
                EXECUTE 'DROP ROLE api_role';
              END IF;
              IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'worker_role') THEN
                IF to_regclass('public.event_corrections') IS NOT NULL THEN
                  EXECUTE 'REVOKE ALL PRIVILEGES ON TABLE public.event_corrections FROM worker_role';
                END IF;
                EXECUTE 'DROP ROLE worker_role';
              END IF;
            END
            $$;
            """);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

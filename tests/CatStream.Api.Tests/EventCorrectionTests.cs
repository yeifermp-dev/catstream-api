using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Npgsql;

namespace CatStream.Api.Tests;

[Collection("postgres")]
public class EventCorrectionTests
{
    private const string EventId = "00000000-0000-4000-8000-0000000000aa";
    private const string OtherId = "00000000-0000-4000-8000-0000000000ab";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xD9];
    private static readonly byte[] Secret = [9, 8, 7, 6, 5, 4, 3];

    private readonly PostgresFixture _postgres;

    public EventCorrectionTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task MigrationIsIdempotentAndGrantsTheDocumentedPrivileges()
    {
        var sql = PushSchema.ReadCorrectionSql();
        Assert.Contains("GRANT SELECT, INSERT, UPDATE ON TABLE public.event_corrections TO", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT USAGE ON SEQUENCE public.event_corrections_id_seq TO", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT ON TABLE public.event_corrections TO", sql, StringComparison.Ordinal);
        Assert.Contains("event_id uuid NOT NULL UNIQUE REFERENCES events (id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.Contains("status IN ('labeled', 'skip', 'unclear')", sql, StringComparison.Ordinal);
        Assert.Contains("(status = 'labeled') = (label IS NOT NULL)", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE INDEX IF NOT EXISTS event_corrections_event_id_idx", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE INDEX IF NOT EXISTS event_corrections_updated_at_idx", sql, StringComparison.Ordinal);

        await _postgres.ResetAsync();
        await using var connection = Open();
        await connection.ExecuteAsync("DROP TABLE IF EXISTS event_corrections");
        await DropRolesAsync(connection);
        try
        {
            await using (var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString))
            {
                await PushSchema.ApplyAsync(dataSource);
                await PushSchema.ApplyAsync(dataSource);
            }

            var columns = (await connection.QueryAsync<ColumnInfo>(
                """
                SELECT column_name AS Name, data_type AS Type, is_nullable AS Nullable
                FROM information_schema.columns
                WHERE table_schema = 'public' AND table_name = 'event_corrections'
                """)).ToDictionary(column => column.Name, StringComparer.Ordinal);
            Assert.Equal("bigint", columns["id"].Type);
            Assert.Equal("uuid", columns["event_id"].Type);
            Assert.Equal("NO", columns["event_id"].Nullable);
            Assert.Equal("YES", columns["label"].Nullable);
            Assert.Equal("NO", columns["status"].Nullable);

            await connection.ExecuteAsync(
                """
                INSERT INTO cameras (id, name, location) VALUES ('cam1', 'Food bowl', 'food bowl');
                INSERT INTO events (id, camera_id, cat, activity, started_at) VALUES
                    ('00000000-0000-4000-8000-0000000000c1', 'cam1', 'CatA', 'eating', timestamptz '2026-11-04 12:00:00+00'),
                    ('00000000-0000-4000-8000-0000000000c2', 'cam1', 'CatA', 'drinking', timestamptz '2026-11-04 12:05:00+00');
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c1', 'label-a', 'labeled');
                """);
            await using (var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString))
            {
                await PushSchema.ApplyAsync(dataSource);
            }

            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM event_corrections"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await ExpectPostgresAsync(() => connection.ExecuteAsync(
                """
                UPDATE event_corrections
                SET label = NULL, status = 'labeled'
                WHERE event_id = '00000000-0000-4000-8000-0000000000c1'
                """))).SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await ExpectPostgresAsync(() => connection.ExecuteAsync(
                """
                UPDATE event_corrections
                SET label = 'label-a', status = 'skip'
                WHERE event_id = '00000000-0000-4000-8000-0000000000c1'
                """))).SqlState);
            Assert.Equal(PostgresErrorCodes.CheckViolation, (await ExpectPostgresAsync(() => connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c2', NULL, 'nope')
                """))).SqlState);
            await connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c2', NULL, 'unclear');
                """);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, (await ExpectPostgresAsync(() => connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c2', NULL, 'skip')
                """))).SqlState);

            await connection.ExecuteAsync("DELETE FROM events WHERE id = '00000000-0000-4000-8000-0000000000c1'");
            Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM event_corrections WHERE event_id = '00000000-0000-4000-8000-0000000000c1'"));

            await connection.ExecuteAsync("CREATE ROLE api_role");
            await connection.ExecuteAsync("CREATE ROLE worker_role");
            await using (var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString))
            {
                await PushSchema.ApplyAsync(dataSource);
            }

            Assert.True(await PrivilegeAsync(connection, "has_table_privilege('api_role', 'public.event_corrections', 'SELECT')"));
            Assert.True(await PrivilegeAsync(connection, "has_table_privilege('api_role', 'public.event_corrections', 'INSERT')"));
            Assert.True(await PrivilegeAsync(connection, "has_table_privilege('api_role', 'public.event_corrections', 'UPDATE')"));
            Assert.False(await PrivilegeAsync(connection, "has_table_privilege('api_role', 'public.event_corrections', 'DELETE')"));
            Assert.True(await PrivilegeAsync(connection, "has_sequence_privilege('api_role', 'public.event_corrections_id_seq', 'USAGE')"));
            Assert.True(await PrivilegeAsync(connection, "has_table_privilege('worker_role', 'public.event_corrections', 'SELECT')"));
            Assert.False(await PrivilegeAsync(connection, "has_table_privilege('worker_role', 'public.event_corrections', 'INSERT')"));
            Assert.False(await PrivilegeAsync(connection, "has_table_privilege('worker_role', 'public.event_corrections', 'UPDATE')"));
            Assert.False(await PrivilegeAsync(connection, "has_sequence_privilege('worker_role', 'public.event_corrections_id_seq', 'USAGE')"));

            await connection.ExecuteAsync("SET ROLE worker_role");
            Assert.True(await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM event_corrections") >= 1);
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await ExpectPostgresAsync(() => connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c2', NULL, 'skip')
                """))).SqlState);
            await connection.ExecuteAsync("RESET ROLE");

            await connection.ExecuteAsync("DELETE FROM event_corrections WHERE event_id = '00000000-0000-4000-8000-0000000000c2'");
            await connection.ExecuteAsync("SET ROLE api_role");
            await connection.ExecuteAsync(
                """
                INSERT INTO event_corrections (event_id, label, status)
                VALUES ('00000000-0000-4000-8000-0000000000c2', NULL, 'skip')
                """);
            await connection.ExecuteAsync("RESET ROLE");
            Assert.Equal("skip", await connection.ExecuteScalarAsync<string>(
                "SELECT status FROM event_corrections WHERE event_id = '00000000-0000-4000-8000-0000000000c2'"));
        }
        finally
        {
            await connection.ExecuteAsync("RESET ROLE");
            await DropRolesAsync(connection);
            await using var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
            await PushSchema.ApplyAsync(dataSource);
        }
    }

    [Fact]
    public async Task LabelsAndCorrectionsRoundTripWithoutChangingStats()
    {
        await _postgres.ResetAsync();
        var labelsPath = WriteLabels("label-a", "label-b", "label-c");
        try
        {
            await SeedAsync();
            await using var factory = Factory(("CATSTREAM_LABELS_PATH", labelsPath));
            using var client = factory.CreateClient();

            var labels = await ReadAsync(await client.GetAsync("/api/labels"));
            var names = labels.GetProperty("labels").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal("label-a", names[0]);
            Assert.Equal("label-b", names[1]);
            Assert.Equal("label-c", names[2]);

            var before = await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=UTC"));
            var created = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-a" });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var correction = await ReadAsync(created);
            Assert.Equal("label-a", correction.GetProperty("label").GetString());
            Assert.Equal("labeled", correction.GetProperty("status").GetString());
            Assert.False(string.IsNullOrEmpty(correction.GetProperty("updatedAt").GetString()));

            var detail = await ReadAsync(await client.GetAsync("/api/events/" + EventId));
            Assert.Equal("label-a", detail.GetProperty("correction").GetProperty("label").GetString());
            Assert.Equal("labeled", detail.GetProperty("correction").GetProperty("status").GetString());
            Assert.False(detail.TryGetProperty("snapshotPath", out _));
            Assert.False(detail.GetRawText().Contains("snapshot_path", StringComparison.Ordinal));

            var list = await ReadAsync(await client.GetAsync("/api/events"));
            var corrected = list.EnumerateArray().Single(item => item.GetProperty("id").GetString() == EventId);
            var other = list.EnumerateArray().Single(item => item.GetProperty("id").GetString() == OtherId);
            Assert.Equal("label-a", corrected.GetProperty("correction").GetProperty("label").GetString());
            Assert.Equal(JsonValueKind.Null, other.GetProperty("correction").ValueKind);
            Assert.Equal(before.GetRawText(), (await ReadAsync(await client.GetAsync("/api/stats/daily?date=2026-11-04&tz=UTC"))).GetRawText());

            await using (var connection = Open())
            {
                await connection.ExecuteAsync(
                    "UPDATE event_corrections SET updated_at = timestamptz '2020-01-01 00:00:00+00' WHERE event_id = @Id",
                    new { Id = Guid.Parse(EventId) });
            }

            var updated = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-b" });
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal("label-b", (await ReadAsync(updated)).GetProperty("label").GetString());
            await using (var connection = Open())
            {
                var row = await connection.QuerySingleAsync<(DateTime CreatedAt, DateTime UpdatedAt, string Label)>(
                    "SELECT created_at AS CreatedAt, updated_at AS UpdatedAt, label AS Label FROM event_corrections WHERE event_id = @Id",
                    new { Id = Guid.Parse(EventId) });
                Assert.Equal("label-b", row.Label);
                Assert.True(row.UpdatedAt > row.CreatedAt);
            }

            var unknown = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "missing-label" });
            Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            Assert.Equal("unknown label", (await ReadAsync(unknown)).GetProperty("error").GetString());
            Assert.Equal("label-b", await CurrentLabelAsync());

            var skipped = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
            Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
            var skipBody = await ReadAsync(skipped);
            Assert.Equal(JsonValueKind.Null, skipBody.GetProperty("label").ValueKind);
            Assert.Equal("skip", skipBody.GetProperty("status").GetString());

            var unclear = await client.PutAsJsonAsync("/api/events/" + OtherId + "/correction", new { status = "unclear" });
            Assert.Equal(HttpStatusCode.OK, unclear.StatusCode);
            Assert.Equal("unclear", (await ReadAsync(unclear)).GetProperty("status").GetString());

            var both = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-a", status = "skip" });
            Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
            var empty = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { });
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            var badStatus = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "labeled" });
            Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
            Assert.Equal("status must be skip or unclear", (await ReadAsync(badStatus)).GetProperty("error").GetString());
            var blank = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = " " });
            Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);

            var invalid = new HttpRequestMessage(HttpMethod.Put, "/api/events/" + EventId + "/correction")
            {
                Content = new StringContent("{", Encoding.UTF8, "application/json"),
            };
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(invalid)).StatusCode);

            var missingEvent = await client.PutAsJsonAsync("/api/events/00000000-0000-4000-8000-0000000000ff/correction", new { status = "skip" });
            Assert.Equal(HttpStatusCode.NotFound, missingEvent.StatusCode);
            Assert.Equal("not_found", (await ReadAsync(missingEvent)).GetProperty("error").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/events/not-a-guid")).StatusCode);
            Assert.Null(await CurrentLabelAsync());
        }
        finally
        {
            File.Delete(labelsPath);
        }
    }

    [Fact]
    public async Task MissingLabelsFileRejectsLabelValidation()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        await using var factory = Factory();
        using var client = factory.CreateClient();

        var labels = await client.GetAsync("/api/labels");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, labels.StatusCode);
        var body = await labels.Content.ReadAsStringAsync();
        Assert.Equal("labels are unavailable", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain("labels.json", body, StringComparison.Ordinal);
        Assert.DoesNotContain('/', body);

        var rejected = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-a" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);

        var skipped = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
        Assert.Equal(HttpStatusCode.OK, skipped.StatusCode);
        Assert.Equal("skip", (await ReadAsync(skipped)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task MissingSnapshotColumnsAndFilesStayOff()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var root = Directory.CreateTempSubdirectory("snap-api-");
        try
        {
            await using var factory = Factory(("CATSTREAM_SNAPSHOT_DIR", root.FullName));
            using var client = factory.CreateClient();
            var detail = await ReadAsync(await client.GetAsync("/api/events/" + EventId));
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("predictedLabel").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("snapshotConfidence").ValueKind);
            Assert.False(detail.GetProperty("hasSnapshot").GetBoolean());
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("correction").ValueKind);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/events/" + EventId + "/snapshot")).StatusCode);

            await using (var connection = Open())
            {
                await connection.ExecuteAsync("ALTER TABLE events ADD COLUMN snapshot_path text");
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = @Path WHERE id = @Id",
                    new { Path = "cam1/2026-11-04/frame.jpg", Id = Guid.Parse(EventId) });
            }

            var partial = await ReadAsync(await client.GetAsync("/api/events/" + EventId));
            Assert.True(partial.GetProperty("hasSnapshot").GetBoolean());
            Assert.Equal(JsonValueKind.Null, partial.GetProperty("predictedLabel").ValueKind);
            Assert.Equal(JsonValueKind.Null, partial.GetProperty("snapshotConfidence").ValueKind);
            Assert.False(partial.GetRawText().Contains("frame.jpg", StringComparison.Ordinal));
            var missingFile = await client.GetAsync("/api/events/" + EventId + "/snapshot");
            Assert.Equal(HttpStatusCode.NotFound, missingFile.StatusCode);
            Assert.DoesNotContain(root.FullName, await missingFile.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            await using (var connection = Open())
            {
                await connection.ExecuteAsync("ALTER TABLE events ADD COLUMN predicted_label text");
                await connection.ExecuteAsync("ALTER TABLE events ADD COLUMN snapshot_confidence real");
                await connection.ExecuteAsync(
                    """
                    UPDATE events
                    SET predicted_label = 'label-a', snapshot_confidence = 0.5
                    WHERE id = @Id
                    """,
                    new { Id = Guid.Parse(EventId) });
            }

            Directory.CreateDirectory(Path.Combine(root.FullName, "cam1", "2026-11-04"));
            var image = Path.Combine(root.FullName, "cam1", "2026-11-04", "frame.jpg");
            await File.WriteAllBytesAsync(image, Jpeg);
            var snapshot = await client.GetAsync("/api/events/" + EventId + "/snapshot");
            Assert.Equal(HttpStatusCode.OK, snapshot.StatusCode);
            Assert.Equal("image/jpeg", snapshot.Content.Headers.ContentType?.MediaType);
            Assert.Equal("private", snapshot.Headers.CacheControl?.ToString());
            Assert.Equal(Jpeg, await snapshot.Content.ReadAsByteArrayAsync());
            Assert.Null(snapshot.Content.Headers.ContentDisposition?.FileName);
            var withColumns = await ReadAsync(await client.GetAsync("/api/events/" + EventId));
            Assert.Equal("label-a", withColumns.GetProperty("predictedLabel").GetString());
            Assert.Equal(0.5, withColumns.GetProperty("snapshotConfidence").GetDouble(), 3);
            Assert.True(withColumns.GetProperty("hasSnapshot").GetBoolean());
        }
        finally
        {
            await DropSnapshotColumnsAsync();
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public async Task SnapshotRejectsTraversalAndSymlinkEscape()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var root = Directory.CreateTempSubdirectory("snap-escape-");
        var outside = Directory.CreateTempSubdirectory("snap-secret-");
        try
        {
            await AddSnapshotColumnsAsync();
            var secretPath = Path.Combine(outside.FullName, "secret.jpg");
            await File.WriteAllBytesAsync(secretPath, Secret);
            Directory.CreateSymbolicLink(Path.Combine(root.FullName, "escape"), outside.FullName);
            await using var factory = Factory(("CATSTREAM_SNAPSHOT_DIR", root.FullName));
            using var client = factory.CreateClient();

            foreach (var path in new[] { "../secret.jpg", "cam1/../../secret.jpg", secretPath, "escape/secret.jpg" })
            {
                await using var connection = Open();
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = @Path WHERE id = @Id",
                    new { Path = path, Id = Guid.Parse(EventId) });
                var response = await client.GetAsync("/api/events/" + EventId + "/snapshot");
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                var body = await response.Content.ReadAsByteArrayAsync();
                Assert.Equal("invalid snapshot", (JsonDocument.Parse(body).RootElement).GetProperty("error").GetString());
                Assert.False(Contains(body, Secret));
                var text = Encoding.UTF8.GetString(body);
                Assert.DoesNotContain(outside.FullName, text, StringComparison.Ordinal);
                Assert.DoesNotContain(secretPath, text, StringComparison.Ordinal);
            }
        }
        finally
        {
            await DropSnapshotColumnsAsync();
            Directory.Delete(root.FullName, true);
            Directory.Delete(outside.FullName, true);
        }
    }

    [Fact]
    public async Task SnapshotPermissionDeniedIsNotFoundAndLoggedOnce()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var root = Directory.CreateTempSubdirectory("snap-perm-");
        var warnings = new List<string>();
        var relative = "cam1/2026-11-04/frame.jpg";
        var file = Path.Combine(root.FullName, "cam1", "2026-11-04", "frame.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, Jpeg);
        try
        {
            await AddSnapshotColumnsAsync();
            await using (var connection = Open())
            {
                await connection.ExecuteAsync(
                    "UPDATE events SET snapshot_path = @Path WHERE id = @Id",
                    new { Path = relative, Id = Guid.Parse(EventId) });
            }

            SnapshotPathTests.UnixModes.Set(file, UnixFileMode.None);
            await using var factory = Factory(warnings, ("CATSTREAM_SNAPSHOT_DIR", root.FullName));
            using var client = factory.CreateClient();
            var response = await client.GetAsync("/api/events/" + EventId + "/snapshot");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync();
            Assert.Equal("not_found", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain(root.FullName, body, StringComparison.Ordinal);
            Assert.DoesNotContain("frame.jpg", body, StringComparison.Ordinal);
            var warning = Assert.Single(warnings);
            Assert.Contains(EventId, warning, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(root.FullName, warning, StringComparison.Ordinal);
            Assert.DoesNotContain("frame.jpg", warning, StringComparison.Ordinal);
            Assert.DoesNotContain(relative, warning, StringComparison.Ordinal);
        }
        finally
        {
            SnapshotPathTests.UnixModes.Set(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await DropSnapshotColumnsAsync();
            Directory.Delete(root.FullName, true);
        }
    }

    [Fact]
    public async Task StartupCreatesMissingCorrectionTableAndPutSucceeds()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        await using (var connection = Open())
        {
            await connection.ExecuteAsync("DROP TABLE event_corrections");
            Assert.False(await connection.ExecuteScalarAsync<bool>("SELECT to_regclass('public.event_corrections') IS NOT NULL"));
        }

        try
        {
            await using var factory = Factory(("CATSTREAM_MIGRATE", "false"));
            using var client = factory.CreateClient();
            var detail = await ReadAsync(await client.GetAsync("/api/events/" + EventId));
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("correction").ValueKind);
            var created = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            Assert.Equal("skip", (await ReadAsync(created)).GetProperty("status").GetString());
            await using var check = Open();
            Assert.Equal("skip", await check.ExecuteScalarAsync<string>(
                "SELECT status FROM event_corrections WHERE event_id = @Id",
                new { Id = Guid.Parse(EventId) }));
        }
        finally
        {
            await using var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
            await PushSchema.ApplyAsync(dataSource);
        }
    }

    [Fact]
    public async Task CorrectionRoutesUseApiAuthentication()
    {
        await _postgres.ResetAsync();
        await using var factory = Factory(
            ("CATSTREAM_ENTRA_ENABLED", "true"),
            ("AZURE_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
            ("AZURE_CLIENT_ID", "00000000-0000-0000-0000-000000000001"));
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/labels")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events/" + EventId)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/events/" + EventId + "/snapshot")).StatusCode);
        var put = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(put)).GetProperty("error").GetString());
    }

    private async Task SeedAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO cameras (id, name, location) VALUES ('cam1', 'Food bowl', 'food bowl');
            INSERT INTO events (id, camera_id, cat, activity, confidence, started_at, ended_at) VALUES
                (@EventId, 'cam1', 'CatA', 'eating', 0.91, timestamptz '2026-11-04 12:00:00+00', timestamptz '2026-11-04 12:10:00+00'),
                (@OtherId, 'cam1', 'CatB', 'drinking', 0.40, timestamptz '2026-11-04 13:00:00+00', NULL);
            """,
            new { EventId = Guid.Parse(EventId), OtherId = Guid.Parse(OtherId) });
    }

    private async Task AddSnapshotColumnsAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            ALTER TABLE events ADD COLUMN IF NOT EXISTS snapshot_path text;
            ALTER TABLE events ADD COLUMN IF NOT EXISTS predicted_label text;
            ALTER TABLE events ADD COLUMN IF NOT EXISTS snapshot_confidence real;
            """);
    }

    private async Task DropSnapshotColumnsAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            ALTER TABLE events DROP COLUMN IF EXISTS snapshot_path;
            ALTER TABLE events DROP COLUMN IF EXISTS predicted_label;
            ALTER TABLE events DROP COLUMN IF EXISTS snapshot_confidence;
            """);
    }

    private async Task<string?> CurrentLabelAsync()
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT label FROM event_corrections WHERE event_id = @Id",
            new { Id = Guid.Parse(EventId) });
    }

    private NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_postgres.ConnectionString);
        connection.Open();
        return connection;
    }

    private ApiFactory Factory(params (string Key, string? Value)[] extra)
    {
        return Factory(warnings: null, extra);
    }

    private ApiFactory Factory(List<string>? warnings, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = _postgres.ConnectionString,
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_STATUS_MAX_AGE_SECONDS"] = "0",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings, warnings: warnings);
    }

    private static string WriteLabels(params string[] labels)
    {
        var path = Path.Combine(Path.GetTempPath(), "labels-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(labels));
        return path;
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

    private static async Task<bool> PrivilegeAsync(NpgsqlConnection connection, string expression)
    {
        return await connection.ExecuteScalarAsync<bool>("SELECT " + expression);
    }

    private static async Task<PostgresException> ExpectPostgresAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (PostgresException ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Expected a PostgreSQL error.");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ColumnInfo
    {
        public string Name { get; set; } = "";
        public string Type { get; set; } = "";
        public string Nullable { get; set; } = "";
    }
}

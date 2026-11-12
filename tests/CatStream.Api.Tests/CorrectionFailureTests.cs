using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Npgsql;

namespace CatStream.Api.Tests;

public class CorrectionFailureDescriptionTests
{
    [Fact]
    public void DatabaseErrorsAreNamedWithoutRowValues()
    {
        var denied = new PostgresException(
            "permission denied for table event_corrections",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.InsufficientPrivilege,
            "row label-secret",
            null,
            0,
            0,
            "INSERT INTO event_corrections VALUES ('label-secret')",
            null,
            "public",
            "event_corrections",
            null,
            null,
            null,
            null,
            null,
            null);
        var reason = CorrectionFailures.Describe(denied);
        Assert.Equal("permission denied on event_corrections", reason);
        Assert.DoesNotContain("label-secret", reason, StringComparison.Ordinal);

        var missing = new PostgresException(
            "relation \"event_corrections\" does not exist",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.UndefinedTable,
            null,
            null,
            0,
            0,
            null,
            null,
            "public",
            "event_corrections",
            null,
            null,
            null,
            null,
            null,
            null);
        Assert.Equal("relation missing event_corrections", CorrectionFailures.Describe(missing));

        var down = new PostgresException(
            "the database system is shutting down",
            "FATAL",
            "FATAL",
            "57P01",
            "secret-detail",
            null,
            0,
            0,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null);
        Assert.Equal(CorrectionFailures.Unreachable, CorrectionFailures.Describe(down));
        Assert.Equal(CorrectionFailures.Unreachable, CorrectionFailures.Describe(new NpgsqlException("timeout")));
    }
}

[Collection("postgres")]
public class CorrectionFailureTests
{
    private const string EventId = "00000000-0000-4000-8000-0000000000e1";

    private readonly PostgresFixture _postgres;

    public CorrectionFailureTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task LabelFailureIsLoggedBeforeTheDatabaseIsUsed()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var warnings = new List<string>();
        await using var factory = Factory(warnings);
        using var client = factory.CreateClient();
        var response = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-secret" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("labels are unavailable", (await ReadAsync(response)).GetProperty("error").GetString());
        var warning = Assert.Single(warnings);
        Assert.Contains("labels file is unavailable:", warning, StringComparison.Ordinal);
        Assert.Contains(LabelCatalog.NotConfigured, warning, StringComparison.Ordinal);
        Assert.DoesNotContain("label-secret", warning, StringComparison.Ordinal);
        Assert.Equal(0, await CorrectionCountAsync());
    }

    [Fact]
    public async Task WorkerClassesFileAllowsALabelCorrection()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var path = Path.Combine(Path.GetTempPath(), "labels-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, """{"classes":["label-a","label-b"],"input_size":224,"mean":[0.1],"std":[0.2]}""");
        try
        {
            await using var factory = Factory(null, ("CATSTREAM_LABELS_PATH", path));
            using var client = factory.CreateClient();
            var response = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { label = "label-a" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("labeled", (await ReadAsync(response)).GetProperty("status").GetString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingCreatePrivilegeLogsTheTableAndPutReturns503()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var source = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Username = "correction_reader",
            Password = "placeholder",
        };
        var restoredPublicCreate = false;
        await using (var admin = Open())
        {
            await admin.ExecuteAsync("DROP TABLE event_corrections");
            await admin.ExecuteAsync(
                """
                DROP ROLE IF EXISTS correction_reader;
                CREATE ROLE correction_reader LOGIN PASSWORD 'placeholder';
                GRANT USAGE ON SCHEMA public TO correction_reader;
                GRANT SELECT ON TABLE public.events TO correction_reader;
                REVOKE CREATE ON SCHEMA public FROM correction_reader;
                """);
            restoredPublicCreate = await admin.ExecuteScalarAsync<bool>(
                """
                SELECT n.nspacl IS NULL
                    OR EXISTS (
                        SELECT 1
                        FROM aclexplode(n.nspacl) AS acl
                        WHERE acl.grantee = 0
                          AND acl.privilege_type = 'CREATE'
                    )
                FROM pg_namespace AS n
                WHERE n.nspname = 'public'
                """);
            if (restoredPublicCreate)
            {
                await admin.ExecuteAsync("REVOKE CREATE ON SCHEMA public FROM PUBLIC");
            }
        }

        var warnings = new List<string>();
        try
        {
            await using var factory = Factory(warnings, ("DATABASE_URL", source.ConnectionString), ("CATSTREAM_MIGRATE", "false"));
            using var client = factory.CreateClient();
            var response = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("event_corrections is unavailable", (await ReadAsync(response)).GetProperty("error").GetString());
            Assert.Contains(warnings, line => line.Contains("event_corrections is missing and was not created", StringComparison.Ordinal));
            Assert.Contains(warnings, line => line.Contains("relation missing event_corrections", StringComparison.Ordinal));
            Assert.DoesNotContain(warnings, line => line.Contains(source.ConnectionString, StringComparison.Ordinal));
            Assert.DoesNotContain(warnings, line => line.Contains("placeholder", StringComparison.Ordinal));
        }
        finally
        {
            await using var admin = Open();
            if (restoredPublicCreate)
            {
                await admin.ExecuteAsync("GRANT CREATE ON SCHEMA public TO PUBLIC");
            }

            await admin.ExecuteAsync(
                """
                REVOKE ALL PRIVILEGES ON TABLE public.events FROM correction_reader;
                REVOKE ALL PRIVILEGES ON SCHEMA public FROM correction_reader;
                DROP ROLE IF EXISTS correction_reader;
                """);
            await using var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
            await PushSchema.ApplyAsync(dataSource);
        }
    }

    [Fact]
    public async Task MissingTablePrivilegesAreLoggedWithoutTheSubmittedValue()
    {
        await _postgres.ResetAsync();
        await SeedAsync();
        var source = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Username = "correction_reader",
            Password = "catstream",
        };
        await using (var admin = Open())
        {
            await admin.ExecuteAsync(
                """
                DROP ROLE IF EXISTS correction_reader;
                CREATE ROLE correction_reader LOGIN PASSWORD 'catstream';
                GRANT USAGE ON SCHEMA public TO correction_reader;
                GRANT SELECT ON TABLE public.events TO correction_reader;
                """);
        }

        var warnings = new List<string>();
        try
        {
            await using var factory = Factory(warnings, ("DATABASE_URL", source.ConnectionString));
            using var client = factory.CreateClient();
            var response = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var warning = Assert.Single(warnings);
            Assert.Contains("permission denied on event_corrections", warning, StringComparison.Ordinal);
            Assert.DoesNotContain("skip", warning, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await using var admin = Open();
            await admin.ExecuteAsync(
                """
                REVOKE ALL PRIVILEGES ON TABLE public.events FROM correction_reader;
                REVOKE ALL PRIVILEGES ON SCHEMA public FROM correction_reader;
                DROP ROLE IF EXISTS correction_reader;
                """);
        }
    }

    [Fact]
    public async Task UnreachableDatabaseIsNamed()
    {
        var warnings = new List<string>();
        var source = new NpgsqlConnectionStringBuilder(_postgres.ConnectionString)
        {
            Port = 1,
            Timeout = 2,
        };
        await using var factory = Factory(warnings, ("DATABASE_URL", source.ConnectionString));
        using var client = factory.CreateClient();
        var response = await client.PutAsJsonAsync("/api/events/" + EventId + "/correction", new { status = "skip" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(warnings, line => line.Contains(CorrectionFailures.Unreachable, StringComparison.Ordinal));
        Assert.DoesNotContain(warnings, line => line.Contains(_postgres.ConnectionString, StringComparison.Ordinal));
    }

    private async Task SeedAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO cameras (id, name, location) VALUES ('cam1', 'Food bowl', 'food bowl');
            INSERT INTO events (id, camera_id, cat, activity, started_at)
            VALUES (@Id, 'cam1', 'CatA', 'eating', timestamptz '2026-11-04 12:00:00+00');
            """,
            new { Id = Guid.Parse(EventId) });
    }

    private async Task<int> CorrectionCountAsync()
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM event_corrections");
    }

    private NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_postgres.ConnectionString);
        connection.Open();
        return connection;
    }

    private ApiFactory Factory(List<string>? warnings, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["DATABASE_URL"] = _postgres.ConnectionString,
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings, warnings: warnings);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

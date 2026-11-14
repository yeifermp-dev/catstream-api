using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CatStream.Api.Tests;

public class WebPushConfigTests
{
    [Fact]
    public void WebPushStaysOffUntilItIsConfigured()
    {
        var defaults = CatStreamSettings.Load(Config());
        Assert.False(defaults.WebPush.Enabled);
        Assert.Null(defaults.WebPush.PublicKey);
        Assert.Null(defaults.WebPush.PrivateKey);
        Assert.Null(defaults.WebPush.Subject);
        Assert.Equal("WebPushSettings(disabled)", defaults.WebPush.ToString());

        var (publicKey, privateKey) = VapidPair();
        var enabled = CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CatStream:VapidPublicKey", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush")));
        Assert.True(enabled.WebPush.Enabled);
        Assert.Equal(publicKey, enabled.WebPush.PublicKey);
        Assert.Equal(privateKey, enabled.WebPush.PrivateKey);
        Assert.Equal("https://127.0.0.1/webpush", enabled.WebPush.Subject);
        Assert.Equal("WebPushSettings(enabled)", enabled.WebPush.ToString());
        Assert.DoesNotContain(privateKey, enabled.WebPush.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DisabledWebPushIgnoresMissingAndUnsafeKeyMaterial()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "BEGIN PRIVATE KEY\nnot-a-key\n");
            SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            var settings = CatStreamSettings.Load(Config(
                ("CATSTREAM_WEBPUSH_ENABLED", "false"),
                ("CATSTREAM_VAPID_PUBLIC_KEY", "not-a-key"),
                ("CATSTREAM_VAPID_PRIVATE_KEY_FILE", path),
                ("CATSTREAM_VAPID_SUBJECT", "not-a-subject")));
            Assert.False(settings.WebPush.Enabled);
            Assert.Null(settings.WebPush.PrivateKey);
        }
        finally
        {
            File.Delete(path);
        }

        var missingFile = CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "false"),
            ("CATSTREAM_VAPID_PRIVATE_KEY_FILE", Path.Combine(Path.GetTempPath(), "missing-vapid-private.pem"))));
        Assert.False(missingFile.WebPush.Enabled);
    }

    [Fact]
    public void EnabledWebPushFailsStartupWhenKeysAreMissingOrInvalid()
    {
        var missing = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_WEBPUSH_ENABLED", "true"))));
        Assert.Contains("CATSTREAM_VAPID_PUBLIC_KEY", missing.Message, StringComparison.Ordinal);
        Assert.Contains("CATSTREAM_VAPID_PRIVATE_KEY", missing.Message, StringComparison.Ordinal);
        Assert.Contains("CATSTREAM_VAPID_SUBJECT", missing.Message, StringComparison.Ordinal);

        var (publicKey, privateKey) = VapidPair();
        var (otherPublic, otherPrivate) = VapidPair();
        var subject = Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey));
        var subjectError = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(subject));
        Assert.Contains("CATSTREAM_VAPID_SUBJECT", subjectError.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, subjectError.Message, StringComparison.Ordinal);

        var badSubject = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
            ("CATSTREAM_VAPID_SUBJECT", "mailto:"))));
        Assert.Contains("mailto:", badSubject.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, badSubject.Message, StringComparison.Ordinal);

        var mismatch = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", otherPrivate),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"))));
        Assert.Contains("does not match", mismatch.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, mismatch.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(otherPrivate, mismatch.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(publicKey, mismatch.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(otherPublic, mismatch.Message, StringComparison.Ordinal);

        var badPublic = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", "AAAA"),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"))));
        Assert.Contains("CATSTREAM_VAPID_PUBLIC_KEY", badPublic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, badPublic.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_WEBPUSH_ENABLED", "yes"))));
        Assert.True(VapidKeys.IsSubject("mailto:" + "a@b"));
        Assert.False(VapidKeys.IsSubject("mailto:"));
    }

    [Fact]
    public void PrivateKeyFileMustBeOwnerReadableAndCanBePem()
    {
        var (publicKey, privateKey) = VapidPair();
        var missing = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY_FILE", Path.Combine(Path.GetTempPath(), "missing-vapid-private.pem")),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"))));
        Assert.Contains("could not be read", missing.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, missing.Message, StringComparison.Ordinal);
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(true);
        var pemPublic = EncodePublic(parameters);
        var pemPrivate = Encode(Pad(parameters.D!));

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, ecdsa.ExportECPrivateKeyPem());
            SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            var mode = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
                ("CATSTREAM_WEBPUSH_ENABLED", "true"),
                ("CATSTREAM_VAPID_PUBLIC_KEY", pemPublic),
                ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
                ("CATSTREAM_VAPID_PRIVATE_KEY_FILE", path),
                ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"))));
            Assert.Contains("0600", mode.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("PRIVATE KEY", mode.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(privateKey, mode.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(pemPrivate, mode.Message, StringComparison.Ordinal);

            SetMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var loaded = CatStreamSettings.Load(Config(
                ("CATSTREAM_WEBPUSH_ENABLED", "true"),
                ("CATSTREAM_VAPID_PUBLIC_KEY", pemPublic),
                ("CATSTREAM_VAPID_PRIVATE_KEY", "not-the-file-key"),
                ("CATSTREAM_VAPID_PRIVATE_KEY_FILE", path),
                ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush")));
            Assert.Equal(pemPrivate, loaded.WebPush.PrivateKey);
            Assert.DoesNotContain(pemPrivate, loaded.WebPush.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MigrationSqlDeclaresTheSubscriptionTableAndGrants()
    {
        var sql = PushSchema.ReadWebPushSql();
        Assert.Contains("CREATE TABLE IF NOT EXISTS web_push_subscriptions", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT SELECT, INSERT, UPDATE, DELETE ON web_push_subscriptions TO <DB_USER>", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT USAGE, SELECT ON SEQUENCE web_push_subscriptions_id_seq TO <DB_USER>", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("TABLE events", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FROM events", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("003_", sql, StringComparison.Ordinal);
        Assert.Contains("push_tokens", PushSchema.ReadSql(), StringComparison.Ordinal);
    }

    [Fact]
    public void CallerIdentityUsesEntraClaims()
    {
        var entra = new DefaultHttpContext();
        entra.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("oid", "entra-subscriber")],
            authenticationType: "Bearer"));
        Assert.True(CallerIdentity.TryResolve(entra, out var entraKey));
        Assert.Equal("entra-subscriber", entraKey);

        var oidUri = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("http://schemas.microsoft.com/identity/claims/objectidentifier", "entra-oid")],
            authenticationType: "Bearer"));
        Assert.True(CallerIdentity.TryEntra(oidUri, out var oidKey));
        Assert.Equal("entra-oid", oidKey);

        var subOnly = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "entra-sub")],
            authenticationType: "Bearer"));
        Assert.True(CallerIdentity.TryEntra(subOnly, out var subKey));
        Assert.Equal("entra-sub", subKey);
        Assert.False(CallerIdentity.TryResolve(new DefaultHttpContext(), out _));
    }

    [Fact]
    public async Task DisabledRoutesReportTheFeatureAndMisconfiguredStartupFails()
    {
        await using (var disabled = new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
        }))
        {
            using var client = disabled.CreateClient();
            var key = await client.GetAsync("/api/push/web/vapid-public-key");
            Assert.Equal(HttpStatusCode.NotFound, key.StatusCode);
            Assert.False((await ReadAsync(key)).GetProperty("enabled").GetBoolean());

            var created = await client.PostAsJsonAsync("/api/push/web/subscriptions", new { endpoint = "https://127.0.0.1/push/one" });
            Assert.Equal(HttpStatusCode.NotFound, created.StatusCode);
            Assert.False((await ReadAsync(created)).GetProperty("enabled").GetBoolean());
        }

        await using var broken = new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_WEBPUSH_ENABLED"] = "true",
        });
        var error = Assert.ThrowsAny<Exception>(() => broken.CreateClient());
        Assert.Contains("CATSTREAM_VAPID_PUBLIC_KEY", error.ToString(), StringComparison.Ordinal);
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value)).Build();
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    internal static (string PublicKey, string PrivateKey) VapidPair()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(true);
        return (EncodePublic(parameters), Encode(Pad(parameters.D!)));
    }

    internal static (string P256dh, string Auth) SubscriptionKeys()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(false);
        var auth = new byte[16];
        RandomNumberGenerator.Fill(auth);
        return (EncodePublic(parameters), Encode(auth));
    }

    internal static string SignedToken(RSA rsa, string? sub)
    {
        var claims = new Dictionary<string, object>
        {
            ["scp"] = "CatStream.Access",
        };
        if (sub is not null)
        {
            claims["sub"] = sub;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0",
            Audience = "api://00000000-0000-0000-0000-000000000001",
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
    }

    private static string EncodePublic(ECParameters parameters)
    {
        var point = new byte[65];
        point[0] = 0x04;
        Pad(parameters.Q.X!).CopyTo(point, 1);
        Pad(parameters.Q.Y!).CopyTo(point, 33);
        return Encode(point);
    }

    private static byte[] Pad(byte[] value)
    {
        if (value.Length == 32)
        {
            return value;
        }

        var padded = new byte[32];
        value.CopyTo(padded, 32 - value.Length);
        return padded;
    }

    private static string Encode(byte[] value)
    {
        return Base64UrlEncoder.Encode(value);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    private static void SetMode(string path, UnixFileMode mode)
    {
        File.SetUnixFileMode(path, mode);
    }
}

[Collection("postgres")]
public class WebPushTests
{
    private readonly PostgresFixture _postgres;

    public WebPushTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task MigrationIsIdempotentAndIndependent()
    {
        await _postgres.ResetAsync();
        await using var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
        await PushSchema.ApplyAsync(dataSource);
        await PushSchema.ApplyAsync(dataSource);

        await using var connection = Open();
        var columns = (await connection.QueryAsync<string>(
            """
            SELECT column_name
            FROM information_schema.columns
            WHERE table_schema = 'public' AND table_name = 'web_push_subscriptions'
            ORDER BY ordinal_position
            """)).AsList();
        Assert.Equal(
            ["id", "user_key", "endpoint", "p256dh", "auth", "user_agent", "created_at", "last_success_at", "failure_count"],
            columns);

        var sequence = await connection.ExecuteScalarAsync<string>(
            "SELECT pg_get_serial_sequence('web_push_subscriptions', 'id')");
        Assert.Equal("public.web_push_subscriptions_id_seq", sequence);
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT to_regclass('public.event_corrections') IS NOT NULL"));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT has_sequence_privilege(current_user, 'web_push_subscriptions_id_seq', 'USAGE')"));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT has_table_privilege(current_user, 'web_push_subscriptions', 'INSERT')"));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT has_table_privilege(current_user, 'web_push_subscriptions', 'UPDATE')"));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT has_table_privilege(current_user, 'web_push_subscriptions', 'DELETE')"));
        Assert.True(await connection.ExecuteScalarAsync<bool>(
            "SELECT has_table_privilege(current_user, 'web_push_subscriptions', 'SELECT')"));

        var id = Guid.Parse("00000000-0000-4000-8000-0000000000a1");
        await connection.ExecuteAsync(
            """
            INSERT INTO cameras (id, name, location) VALUES ('cam1', 'Food bowl', 'food bowl');
            INSERT INTO events (id, camera_id, cat, activity, started_at, created_at)
            VALUES (@Id, 'cam1', 'CatA', 'eating', now(), now());
            """,
            new { Id = id });
        await PushSchema.ApplyAsync(dataSource);
        Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM events WHERE id = @Id", new { Id = id }));

        var keys = WebPushConfigTests.SubscriptionKeys();
        await connection.ExecuteAsync(
            """
            INSERT INTO web_push_subscriptions (user_key, endpoint, p256dh, auth)
            VALUES ('subscriber-a', 'https://127.0.0.1/push/one', @P256dh, @Auth)
            """,
            new { P256dh = keys.P256dh, Auth = keys.Auth });
        var failure = await connection.ExecuteScalarAsync<int>(
            "SELECT failure_count FROM web_push_subscriptions WHERE endpoint = 'https://127.0.0.1/push/one'");
        Assert.Equal(0, failure);
        await Assert.ThrowsAnyAsync<PostgresException>(() => connection.ExecuteAsync(
            """
            INSERT INTO web_push_subscriptions (user_key, endpoint, p256dh, auth)
            VALUES ('subscriber-b', 'https://127.0.0.1/push/one', @P256dh, @Auth)
            """,
            new { P256dh = keys.P256dh, Auth = keys.Auth }));
        await Assert.ThrowsAnyAsync<PostgresException>(() => connection.ExecuteAsync(
            """
            INSERT INTO web_push_subscriptions (user_key, endpoint, p256dh, auth)
            VALUES ('subscriber-b', 'http://127.0.0.1/push/two', @P256dh, @Auth)
            """,
            new { P256dh = keys.P256dh, Auth = keys.Auth }));
    }

    [Fact]
    public async Task SubscribeAndUnsubscribeEnforceAuthAndOwnership()
    {
        await _postgres.ResetAsync();
        using var rsa = RSA.Create(2048);
        var (publicKey, privateKey) = WebPushConfigTests.VapidPair();
        var keys = WebPushConfigTests.SubscriptionKeys();
        var updated = WebPushConfigTests.SubscriptionKeys();
        await using var factory = Factory(
            ("CATSTREAM_ENTRA_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
            ("CATSTREAM_ENTRA_API_AUDIENCE", "api://00000000-0000-0000-0000-000000000001"),
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"));
        factory.EntraMetadata = MetadataHandler(rsa);
        using var client = factory.CreateClient();
        var endpoint = "https://127.0.0.1/push/owned";
        var owner = WebPushConfigTests.SignedToken(rsa, "subscriber-a");
        var other = WebPushConfigTests.SignedToken(rsa, "subscriber-b");

        var anonymousKey = await client.GetAsync("/api/push/web/vapid-public-key");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousKey.StatusCode);

        var keyRequest = new HttpRequestMessage(HttpMethod.Get, "/api/push/web/vapid-public-key");
        keyRequest.Headers.TryAddWithoutValidation("Authorization", "Bearer " + owner);
        var key = await client.SendAsync(keyRequest);
        Assert.Equal(HttpStatusCode.OK, key.StatusCode);
        var keyJson = await ReadAsync(key);
        Assert.Equal(publicKey, keyJson.GetProperty("publicKey").GetString());
        Assert.DoesNotContain(privateKey, keyJson.ToString(), StringComparison.Ordinal);

        var anonymous = await client.PostAsJsonAsync("/api/push/web/subscriptions", Body(endpoint, keys));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var cookie = new HttpRequestMessage(HttpMethod.Post, "/api/push/web/subscriptions")
        {
            Content = JsonContent.Create(Body(endpoint, keys)),
        };
        cookie.Headers.TryAddWithoutValidation("Cookie", "session=" + owner);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(cookie)).StatusCode);

        var nameless = WebPushConfigTests.SignedToken(rsa, null);
        var noIdentity = new HttpRequestMessage(HttpMethod.Post, "/api/push/web/subscriptions")
        {
            Content = JsonContent.Create(Body(endpoint, keys)),
        };
        noIdentity.Headers.TryAddWithoutValidation("Authorization", "Bearer " + nameless);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(noIdentity)).StatusCode);

        var created = await SendAsync(client, HttpMethod.Post, owner, Body(endpoint, keys), "web-push-test");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("subscriber-a", await UserKeyAsync(endpoint));
        Assert.Equal("web-push-test", await UserAgentAsync(endpoint));

        await using (var connection = Open())
        {
            await connection.ExecuteAsync(
                "UPDATE web_push_subscriptions SET failure_count = 4 WHERE endpoint = @Endpoint",
                new { Endpoint = endpoint });
        }

        var again = await SendAsync(client, HttpMethod.Post, owner, Body(endpoint, updated), new string('a', 600));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(updated.Auth, await AuthAsync(endpoint));
        Assert.Equal(0, await FailureCountAsync(endpoint));
        Assert.Equal(512, (await UserAgentAsync(endpoint))!.Length);

        var stolen = await SendAsync(client, HttpMethod.Post, other, Body(endpoint, keys), null);
        Assert.Equal(HttpStatusCode.Conflict, stolen.StatusCode);
        Assert.Equal("endpoint is already registered", (await ReadAsync(stolen)).GetProperty("error").GetString());
        Assert.Equal("subscriber-a", await UserKeyAsync(endpoint));
        Assert.Equal(updated.Auth, await AuthAsync(endpoint));

        var foreign = await SendAsync(client, HttpMethod.Delete, other, new { endpoint }, null);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("not_found", (await ReadAsync(foreign)).GetProperty("error").GetString());
        Assert.Equal("subscriber-a", await UserKeyAsync(endpoint));

        var removed = await SendAsync(client, HttpMethod.Delete, owner, new { endpoint }, null);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Null(await UserKeyAsync(endpoint));

        var removedAgain = await SendAsync(client, HttpMethod.Delete, owner, new { endpoint }, null);
        Assert.Equal(HttpStatusCode.NoContent, removedAgain.StatusCode);
    }

    [Fact]
    public async Task SubscriptionBodiesAreValidated()
    {
        await _postgres.ResetAsync();
        using var rsa = RSA.Create(2048);
        var (publicKey, privateKey) = WebPushConfigTests.VapidPair();
        var keys = WebPushConfigTests.SubscriptionKeys();
        await using var factory = Factory(
            ("CATSTREAM_ENTRA_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
            ("CATSTREAM_ENTRA_API_AUDIENCE", "api://00000000-0000-0000-0000-000000000001"),
            ("CATSTREAM_WEBPUSH_ENABLED", "true"),
            ("CATSTREAM_VAPID_PUBLIC_KEY", publicKey),
            ("CATSTREAM_VAPID_PRIVATE_KEY", privateKey),
            ("CATSTREAM_VAPID_SUBJECT", "https://127.0.0.1/webpush"));
        factory.EntraMetadata = MetadataHandler(rsa);
        using var client = factory.CreateClient();
        var token = WebPushConfigTests.SignedToken(rsa, "subscriber-a");

        var http = await SendAsync(client, HttpMethod.Post, token, Body("http://127.0.0.1/push/one", keys), null);
        Assert.Equal(HttpStatusCode.BadRequest, http.StatusCode);
        Assert.Equal("endpoint must be an https URL", (await ReadAsync(http)).GetProperty("error").GetString());

        var userInfo = await SendAsync(client, HttpMethod.Post, token, Body("https://user:pw@127.0.0.1/push/one", keys), null);
        Assert.Equal(HttpStatusCode.BadRequest, userInfo.StatusCode);

        var missingKeys = await SendAsync(client, HttpMethod.Post, token, new { endpoint = "https://127.0.0.1/push/one", expirationTime = (string?)null }, null);
        Assert.Equal(HttpStatusCode.BadRequest, missingKeys.StatusCode);
        Assert.Equal("keys.p256dh must be a base64url P-256 public key", (await ReadAsync(missingKeys)).GetProperty("error").GetString());

        var badAuth = await SendAsync(client, HttpMethod.Post, token, new
        {
            endpoint = "https://127.0.0.1/push/one",
            keys = new { p256dh = keys.P256dh, auth = "aaaa" },
        }, null);
        Assert.Equal(HttpStatusCode.BadRequest, badAuth.StatusCode);
        Assert.Equal("keys.auth must be a base64url 16-byte secret", (await ReadAsync(badAuth)).GetProperty("error").GetString());

        var created = await SendAsync(client, HttpMethod.Post, token, Body("https://127.0.0.1/push/one", keys), null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("subscriber-a", await UserKeyAsync("https://127.0.0.1/push/one"));

        await using var unavailable = new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_ENTRA_TENANT_ID"] = "00000000-0000-0000-0000-000000000000",
            ["CATSTREAM_ENTRA_API_AUDIENCE"] = "api://00000000-0000-0000-0000-000000000001",
            ["CATSTREAM_WEBPUSH_ENABLED"] = "true",
            ["CATSTREAM_VAPID_PUBLIC_KEY"] = publicKey,
            ["CATSTREAM_VAPID_PRIVATE_KEY"] = privateKey,
            ["CATSTREAM_VAPID_SUBJECT"] = "https://127.0.0.1/webpush",
        })
        {
            EntraMetadata = MetadataHandler(rsa),
        };
        using var noDatabase = unavailable.CreateClient();
        var database = await SendAsync(noDatabase, HttpMethod.Post, token, Body("https://127.0.0.1/push/two", keys), null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, database.StatusCode);
        Assert.Equal("database unavailable", (await ReadAsync(database)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task SenderUsesTheSameTriggersAsNativePush()
    {
        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            ALTER TABLE events DROP CONSTRAINT IF EXISTS events_activity_check;
            ALTER TABLE events ADD CONSTRAINT events_activity_check
                CHECK (activity IN ('eating', 'drinking', 'present'));
            """);
        try
        {
            var at = Utc(2026, 11, 9, 12, 0, 0);
            var present = Guid.Parse("00000000-0000-4000-8000-0000000000b1");
            var eating = Guid.Parse("00000000-0000-4000-8000-0000000000b2");
            var repeat = Guid.Parse("00000000-0000-4000-8000-0000000000b3");
            var other = Guid.Parse("00000000-0000-4000-8000-0000000000b4");
            var drinking = Guid.Parse("00000000-0000-4000-8000-0000000000b5");
            await SetCursorAsync(at.AddHours(-1), Guid.Empty);
            await InsertEventAsync(present, "cam1", "CatA", "present", at);
            await InsertEventAsync(eating, "cam1", "CatA", "eating", at.AddMinutes(1));
            await InsertEventAsync(repeat, "cam1", "CatA", "eating", at.AddMinutes(2));
            await InsertEventAsync(other, "cam2", "CatB", "eating", at.AddMinutes(3));
            await InsertEventAsync(drinking, "cam2", "CatB", "drinking", at.AddMinutes(4));
            var keys = WebPushConfigTests.SubscriptionKeys();
            await InsertSubscriptionAsync(keys, "https://127.0.0.1/push/trigger");
            await RegisterNativeAsync();

            await using (var poller = Poller(new RecordingWebPush()))
            {
                await poller.Notifier.PollAsync(CancellationToken.None);
                Assert.Equal(2, poller.Web.Messages.Count);
                var payload = JsonDocument.Parse(poller.Web.Messages[0].Payload).RootElement;
                Assert.Equal("CatStream", payload.GetProperty("title").GetString());
                Assert.Equal("CatA is eating", payload.GetProperty("body").GetString());
                Assert.Equal("/events", payload.GetProperty("url").GetString());
                Assert.Equal(eating.ToString("D"), payload.GetProperty("eventId").GetString());
                Assert.Equal("event-" + eating.ToString("D"), payload.GetProperty("tag").GetString());
                Assert.Equal(eating.ToString("N"), poller.Web.Messages[0].Topic);
                Assert.Contains(poller.Web.Messages, message => message.Payload.Contains(other.ToString("D"), StringComparison.Ordinal));
                Assert.DoesNotContain(poller.Web.Messages, message => message.Payload.Contains(present.ToString("D"), StringComparison.Ordinal));
                Assert.DoesNotContain(poller.Web.Messages, message => message.Payload.Contains(repeat.ToString("D"), StringComparison.Ordinal));
                Assert.DoesNotContain(poller.Web.Messages, message => message.Payload.Contains("drinking", StringComparison.Ordinal));
                Assert.DoesNotContain(poller.Web.Messages, message => message.Payload.Contains("present", StringComparison.Ordinal));

                var native = JsonDocument.Parse(Assert.Single(poller.Expo.Sends).Body).RootElement;
                Assert.Equal(2, native.GetArrayLength());
                Assert.Equal(eating.ToString("D"), native[0].GetProperty("data").GetProperty("eventId").GetString());
                Assert.Equal("CatA is eating", native[0].GetProperty("body").GetString());

                await poller.Notifier.PollAsync(CancellationToken.None);
                Assert.Equal(2, poller.Web.Messages.Count);
                Assert.Single(poller.Expo.Sends);
            }

            Assert.Equal(1, await SentCountAsync(eating));
            Assert.Equal(0, await SentCountAsync(present));
            Assert.Equal(0, await SentCountAsync(repeat));

            await _postgres.ResetAsync();
            await SeedCamerasAsync();
            await SetCursorAsync(at.AddHours(-1), Guid.Empty);
            await InsertEventAsync(drinking, "cam1", "CatA", "drinking", at);
            await InsertEventAsync(eating, "cam2", "CatA", "eating", at.AddMinutes(1));
            await InsertSubscriptionAsync(keys, "https://127.0.0.1/push/filtered");
            await using var filtered = Poller(
                new RecordingWebPush(),
                ("CATSTREAM_PUSH_ACTIVITIES", "drinking"),
                ("CATSTREAM_PUSH_CAMERAS", "cam1"));
            await filtered.Notifier.PollAsync(CancellationToken.None);
            var filteredPayload = JsonDocument.Parse(Assert.Single(filtered.Web.Messages).Payload).RootElement;
            Assert.Equal("CatA is drinking", filteredPayload.GetProperty("body").GetString());
            Assert.Equal(drinking.ToString("D"), filteredPayload.GetProperty("eventId").GetString());
        }
        finally
        {
            await connection.ExecuteAsync(
                """
                DELETE FROM events WHERE activity = 'present';
                ALTER TABLE events DROP CONSTRAINT IF EXISTS events_activity_check;
                ALTER TABLE events ADD CONSTRAINT events_activity_check
                    CHECK (activity IN ('eating', 'drinking'));
                """);
        }
    }

    [Fact]
    public async Task GoneSubscriptionsAreDeletedAndOtherFailuresAreCounted()
    {
        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        var at = Utc(2026, 11, 9, 15, 0, 0);
        var eventId = Guid.Parse("00000000-0000-4000-8000-0000000000c1");
        await SetCursorAsync(at.AddHours(-1), Guid.Empty);
        await InsertEventAsync(eventId, "cam1", "CatA", "eating", at);
        var (publicKey, privateKey) = WebPushConfigTests.VapidPair();
        var missingKeys = WebPushConfigTests.SubscriptionKeys();
        var goneKeys = WebPushConfigTests.SubscriptionKeys();
        var failKeys = WebPushConfigTests.SubscriptionKeys();
        var okKeys = WebPushConfigTests.SubscriptionKeys();
        await InsertSubscriptionAsync(missingKeys, "https://127.0.0.1/push/endpoint-marker-missing");
        await InsertSubscriptionAsync(goneKeys, "https://127.0.0.1/push/endpoint-marker-gone");
        await InsertSubscriptionAsync(failKeys, "https://127.0.0.1/push/endpoint-marker-fail");
        await InsertSubscriptionAsync(okKeys, "https://127.0.0.1/push/endpoint-marker-ok");

        var handler = new StatusHandler();
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        var settings = CatStreamSettings.Load(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CATSTREAM_WEBPUSH_ENABLED"] = "true",
            ["CATSTREAM_VAPID_PUBLIC_KEY"] = publicKey,
            ["CATSTREAM_VAPID_PRIVATE_KEY"] = privateKey,
            ["CATSTREAM_VAPID_SUBJECT"] = "https://127.0.0.1/webpush",
            ["CATSTREAM_PUSH_ENABLED"] = "true",
            ["DATABASE_URL"] = _postgres.ConnectionString,
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
        }).Build());
        var logger = new ListLogger<PushNotifier>();
        await using var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
        var notifier = new PushNotifier(
            dataSource,
            null,
            settings,
            logger,
            new WebPushClientSender(http, settings.WebPush));
        await notifier.PollAsync(CancellationToken.None);

        Assert.Null(await UserKeyAsync("https://127.0.0.1/push/endpoint-marker-missing"));
        Assert.Null(await UserKeyAsync("https://127.0.0.1/push/endpoint-marker-gone"));
        Assert.Equal(1, await FailureCountAsync("https://127.0.0.1/push/endpoint-marker-fail"));
        Assert.NotNull(await LastSuccessAsync("https://127.0.0.1/push/endpoint-marker-ok"));
        Assert.Equal(0, await FailureCountAsync("https://127.0.0.1/push/endpoint-marker-ok"));
        Assert.Equal(1, await SentCountAsync(eventId));

        var ok = Assert.Single(handler.Calls, call => call.Path.EndsWith("/endpoint-marker-ok", StringComparison.Ordinal));
        Assert.Equal("3600", ok.Ttl);
        Assert.Equal("normal", ok.Urgency);
        Assert.Equal("aes128gcm", ok.ContentEncoding);
        Assert.Equal(eventId.ToString("N"), ok.Topic);
        Assert.StartsWith("vapid t=", ok.Authorization, StringComparison.Ordinal);
        Assert.Contains("k=" + publicKey, ok.Authorization, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, ok.Authorization, StringComparison.Ordinal);
        Assert.True(ok.BodyLength > 0);
        var token = ok.Authorization["vapid t=".Length..].Split(',', 2)[0];
        var jwt = new JsonWebToken(token);
        Assert.Equal("https://127.0.0.1", jwt.GetPayloadValue<string>("aud"));
        Assert.Equal("https://127.0.0.1/webpush", jwt.GetPayloadValue<string>("sub"));

        var logs = string.Join('\n', logger.Lines);
        Assert.Contains("status 404", logs, StringComparison.Ordinal);
        Assert.Contains("status 410", logs, StringComparison.Ordinal);
        Assert.Contains("status 500", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("endpoint-marker", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(privateKey, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(failKeys.P256dh, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(failKeys.Auth, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(publicKey, logs, StringComparison.Ordinal);
    }

    private ApiFactory Factory(params (string Key, string? Value)[] extra)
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

        return new ApiFactory(settings);
    }

    private static HttpMessageHandler MetadataHandler(RSA rsa)
    {
        const string issuer = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000000/v2.0";
        var jwks = Jwks(rsa);
        var metadata = "{\"issuer\":\"" + issuer
            + "\",\"jwks_uri\":\"" + issuer + "/keys"
            + "\",\"authorization_endpoint\":\"" + issuer + "/authorize"
            + "\",\"token_endpoint\":\"" + issuer + "/token"
            + "\",\"response_types_supported\":[\"id_token\"],\"subject_types_supported\":[\"pairwise\"],\"id_token_signing_alg_values_supported\":[\"RS256\"]}";
        return new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = path.Contains("openid-configuration", StringComparison.Ordinal) ? metadata : jwks;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        });
    }

    private PollScope Poller(RecordingWebPush web, params (string Key, string? Value)[] extra)
    {
        var values = new List<(string Key, string? Value)>
        {
            ("DATABASE_URL", _postgres.ConnectionString),
            ("CATSTREAM_ENTRA_ENABLED", "false"),
            ("CATSTREAM_PUSH_ENABLED", "true"),
            ("CATSTREAM_PUSH_MIN_INTERVAL_SECONDS", "900"),
            ("CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS", "0"),
        };
        values.AddRange(extra);
        var settings = CatStreamSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value)!)
            .Build());
        var expoHandler = new ExpoHandler();
        var http = new HttpClient(expoHandler, disposeHandler: false)
        {
            BaseAddress = new Uri(ExpoPushClient.BaseUrl),
        };
        var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
        var notifier = new PushNotifier(
            dataSource,
            new ExpoPushClient(http, settings),
            settings,
            NullLogger<PushNotifier>.Instance,
            web);
        return new PollScope(expoHandler, web, notifier, http, dataSource);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string token, object body, string? userAgent)
    {
        var request = new HttpRequestMessage(method, "/api/push/web/subscriptions")
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (userAgent is not null)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        return await client.SendAsync(request);
    }

    private async Task SeedCamerasAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO cameras (id, name, location) VALUES
                ('cam1', 'Food bowl', 'food bowl'),
                ('cam2', 'Water bowl', 'water bowl');
            """);
    }

    private async Task InsertEventAsync(Guid id, string cameraId, string cat, string activity, DateTime at)
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO events (id, camera_id, cat, activity, started_at, created_at)
            VALUES (@Id, @CameraId, @Cat, @Activity, @At, @At)
            """,
            new { Id = id, CameraId = cameraId, Cat = cat, Activity = activity, At = at });
    }

    private async Task SetCursorAsync(DateTime at, Guid id)
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            UPDATE push_state
            SET initialized = true, cursor_at = @At, cursor_id = @Id
            WHERE id = 1
            """,
            new { At = at, Id = id });
    }

    private async Task InsertSubscriptionAsync((string P256dh, string Auth) keys, string endpoint)
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO web_push_subscriptions (user_key, endpoint, p256dh, auth)
            VALUES ('subscriber-a', @Endpoint, @P256dh, @Auth)
            """,
            new { Endpoint = endpoint, keys.P256dh, keys.Auth });
    }

    private async Task RegisterNativeAsync()
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO push_tokens (token, platform)
            VALUES ('ExponentPushToken[abcdefghijklmnopqrstuv]', 'ios')
            """);
    }

    private async Task<string?> UserKeyAsync(string endpoint)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT user_key FROM web_push_subscriptions WHERE endpoint = @Endpoint",
            new { Endpoint = endpoint });
    }

    private async Task<string?> UserAgentAsync(string endpoint)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT user_agent FROM web_push_subscriptions WHERE endpoint = @Endpoint",
            new { Endpoint = endpoint });
    }

    private async Task<string?> AuthAsync(string endpoint)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT auth FROM web_push_subscriptions WHERE endpoint = @Endpoint",
            new { Endpoint = endpoint });
    }

    private async Task<int> FailureCountAsync(string endpoint)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT failure_count FROM web_push_subscriptions WHERE endpoint = @Endpoint",
            new { Endpoint = endpoint });
    }

    private async Task<DateTime?> LastSuccessAsync(string endpoint)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<DateTime?>(
            "SELECT last_success_at FROM web_push_subscriptions WHERE endpoint = @Endpoint",
            new { Endpoint = endpoint });
    }

    private async Task<int> SentCountAsync(Guid id)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM push_sent WHERE event_id = @Id",
            new { Id = id });
    }

    private NpgsqlConnection Open()
    {
        var connection = new NpgsqlConnection(_postgres.ConnectionString);
        connection.Open();
        return connection;
    }

    private static DateTime Utc(int year, int month, int day, int hour, int minute, int second)
    {
        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
    }

    private static object Body(string endpoint, (string P256dh, string Auth) keys)
    {
        return new { endpoint, expirationTime = (string?)null, keys = new { p256dh = keys.P256dh, auth = keys.Auth } };
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Jwks(RSA rsa)
    {
        var parameters = rsa.ExportParameters(false);
        return "{\"keys\":[{\"kty\":\"RSA\",\"kid\":\"k1\",\"use\":\"sig\",\"alg\":\"RS256\",\"n\":\""
            + Base64UrlEncoder.Encode(parameters.Modulus)
            + "\",\"e\":\""
            + Base64UrlEncoder.Encode(parameters.Exponent)
            + "\"}]}";
    }

    private sealed class PollScope : IAsyncDisposable
    {
        private readonly HttpClient _http;
        private readonly NpgsqlDataSource _dataSource;

        public PollScope(ExpoHandler expo, RecordingWebPush web, PushNotifier notifier, HttpClient http, NpgsqlDataSource dataSource)
        {
            Expo = expo;
            Web = web;
            Notifier = notifier;
            _http = http;
            _dataSource = dataSource;
        }

        public ExpoHandler Expo { get; }
        public RecordingWebPush Web { get; }
        public PushNotifier Notifier { get; }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _dataSource.DisposeAsync();
        }
    }

    private sealed record ExpoCall(string Path, string Body);

    private sealed class ExpoHandler : HttpMessageHandler
    {
        private int _tickets;
        public List<ExpoCall> Calls { get; } = [];
        public IReadOnlyList<ExpoCall> Sends => Calls.Where(call => call.Path.EndsWith("/push/send", StringComparison.Ordinal)).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri?.AbsolutePath ?? "";
            Calls.Add(new ExpoCall(path, body));
            if (path.EndsWith("/push/getReceipts", StringComparison.Ordinal))
            {
                using var receipts = JsonDocument.Parse(body);
                var parts = receipts.RootElement.GetProperty("ids").EnumerateArray()
                    .Select(id => "\"" + id.GetString() + "\":{\"status\":\"ok\"}");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{" + string.Join(',', parts) + "}}", Encoding.UTF8, "application/json"),
                };
            }

            using var document = JsonDocument.Parse(body);
            var count = document.RootElement.GetArrayLength();
            var tickets = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                tickets.Add("{\"status\":\"ok\",\"id\":\"ticket-" + Interlocked.Increment(ref _tickets) + "\"}");
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"data\":[" + string.Join(',', tickets) + "]}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed record WebCall(string Payload, string Topic);

    private sealed class RecordingWebPush : IWebPushSender
    {
        public List<WebCall> Messages { get; } = [];

        public Task<WebPushSendResult> SendAsync(WebPushSubscriptionTarget target, WebPushMessage message, CancellationToken cancellationToken)
        {
            Messages.Add(new WebCall(message.Payload, message.Topic));
            return Task.FromResult(new WebPushSendResult(WebPushResult.Sent, 201));
        }
    }

    private sealed record PushCall(string Path, string Ttl, string Urgency, string ContentEncoding, string Topic, string Authorization, int BodyLength);

    private sealed class StatusHandler : HttpMessageHandler
    {
        public List<PushCall> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Calls.Add(new PushCall(
                path,
                Header(request, "TTL"),
                Header(request, "Urgency"),
                request.Content?.Headers.ContentEncoding.FirstOrDefault() ?? "",
                Header(request, "Topic"),
                Header(request, "Authorization"),
                body.Length));
            var status = path.EndsWith("/endpoint-marker-missing", StringComparison.Ordinal) ? HttpStatusCode.NotFound
                : path.EndsWith("/endpoint-marker-gone", StringComparison.Ordinal) ? HttpStatusCode.Gone
                : path.EndsWith("/endpoint-marker-fail", StringComparison.Ordinal) ? HttpStatusCode.InternalServerError
                : HttpStatusCode.Created;
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(""),
            };
        }

        private static string Header(HttpRequestMessage request, string name)
        {
            return request.Headers.TryGetValues(name, out var values) ? string.Join(',', values) : "";
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Add(formatter(state, exception));
            if (exception is not null)
            {
                Lines.Add(exception.ToString());
            }
        }
    }
}

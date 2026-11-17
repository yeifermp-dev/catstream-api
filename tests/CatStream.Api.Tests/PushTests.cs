using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CatStream.Api;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CatStream.Api.Tests;

[Collection("postgres")]
public class PushTests
{
    private const string SampleToken = "ExponentPushToken[abcdefghijklmnopqrstuv]";

    private readonly PostgresFixture _postgres;

    public PushTests(PostgresFixture postgres)
    {
        _postgres = postgres;
    }

    [Fact]
    public async Task MigrationIsIdempotentAndTokensUpsert()
    {
        await _postgres.ResetAsync();
        await using (var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString))
        {
            await PushSchema.ApplyAsync(dataSource);
            await PushSchema.ApplyAsync(dataSource);
        }

        await using var factory = Factory();
        using var client = factory.CreateClient();

        var created = await client.PostAsJsonAsync("/api/push/tokens", new { token = SampleToken, platform = "ios" });
        Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);
        Assert.Equal("ios", await PlatformAsync(SampleToken));

        var updated = await client.PostAsJsonAsync("/api/push/tokens", new { token = SampleToken, platform = "android" });
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        Assert.Equal("android", await PlatformAsync(SampleToken));
        Assert.Null(await DisabledAtAsync(SampleToken));

        await using (var connection = Open())
        {
            await connection.ExecuteAsync("UPDATE push_tokens SET disabled_at = now() WHERE token = @Token", new { Token = SampleToken });
        }

        var enabled = await client.PostAsJsonAsync("/api/push/tokens", new { token = SampleToken, platform = "ios" });
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.Null(await DisabledAtAsync(SampleToken));

        var badToken = await client.PostAsJsonAsync("/api/push/tokens", new { token = "not-a-token", platform = "ios" });
        Assert.Equal(HttpStatusCode.BadRequest, badToken.StatusCode);
        Assert.Equal("token must be an Expo push token", (await ReadAsync(badToken)).GetProperty("error").GetString());

        var badPlatform = await client.PostAsJsonAsync("/api/push/tokens", new { token = SampleToken, platform = "web" });
        Assert.Equal(HttpStatusCode.BadRequest, badPlatform.StatusCode);
        Assert.Equal("platform must be ios or android", (await ReadAsync(badPlatform)).GetProperty("error").GetString());

        var removed = await client.DeleteAsync("/api/push/tokens/" + Uri.EscapeDataString(SampleToken));
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Null(await PlatformAsync(SampleToken));
        var removedAgain = await client.DeleteAsync("/api/push/tokens/" + Uri.EscapeDataString(SampleToken));
        Assert.Equal(HttpStatusCode.NoContent, removedAgain.StatusCode);

        var badDelete = await client.DeleteAsync("/api/push/tokens/not-a-token");
        Assert.Equal(HttpStatusCode.BadRequest, badDelete.StatusCode);
    }

    [Fact]
    public async Task PushRoutesRequireTheSameApiAuthentication()
    {
        await _postgres.ResetAsync();
        using var rsa = RSA.Create(2048);
        const string tenant = "00000000-0000-0000-0000-000000000000";
        const string audience = "api://00000000-0000-0000-0000-000000000001";
        var issuer = "https://login.microsoftonline.com/" + tenant + "/v2.0";
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Claims = new Dictionary<string, object> { ["scp"] = "CatStream.Access", ["sub"] = "subscriber-a" },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
        await using var factory = Factory(
            ("CATSTREAM_ENTRA_TENANT_ID", tenant),
            ("CATSTREAM_ENTRA_API_AUDIENCE", audience));
        factory.EntraMetadata = MetadataHandler(rsa, issuer);
        using var client = factory.CreateClient();

        var anonymous = await client.PostAsJsonAsync("/api/push/tokens", new { token = SampleToken, platform = "ios" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(anonymous)).GetProperty("error").GetString());
        Assert.Contains("Bearer", anonymous.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);

        var cookie = new HttpRequestMessage(HttpMethod.Delete, "/api/push/tokens/" + Uri.EscapeDataString(SampleToken));
        cookie.Headers.TryAddWithoutValidation("Cookie", "session=" + token);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(cookie)).StatusCode);

        var registered = new HttpRequestMessage(HttpMethod.Post, "/api/push/tokens")
        {
            Content = JsonContent.Create(new { token = SampleToken, platform = "android" }),
        };
        registered.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(registered)).StatusCode);

        var removed = new HttpRequestMessage(HttpMethod.Delete, "/api/push/tokens/" + Uri.EscapeDataString(SampleToken));
        removed.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(removed)).StatusCode);
        Assert.Null(await PlatformAsync(SampleToken));
    }

    [Fact]
    public async Task PollCursorSendsEachNewEventOnceAndThrottlesPerCat()
    {
        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        var first = Guid.Parse("00000000-0000-4000-8000-000000000010");
        var second = Guid.Parse("00000000-0000-4000-8000-000000000011");
        var other = Guid.Parse("00000000-0000-4000-8000-000000000012");
        var drinking = Guid.Parse("00000000-0000-4000-8000-000000000013");
        var repeat = Guid.Parse("00000000-0000-4000-8000-000000000014");
        var at = Utc(2026, 11, 4, 12, 0, 0);
        await InsertEventAsync(first, "cam1", "CatA", "eating", at);

        await using (var poller = Poller())
        {
            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.Empty(poller.Handler.Sends);
        }

        await InsertEventAsync(second, "cam1", "CatA", "eating", at.AddMinutes(1));
        await InsertEventAsync(other, "cam2", "CatB", "eating", at.AddMinutes(2));
        await InsertEventAsync(drinking, "cam2", "CatB", "drinking", at.AddMinutes(3));
        await InsertEventAsync(repeat, "cam1", "CatA", "eating", at.AddMinutes(4));
        await RegisterAsync(SampleToken);

        await using (var poller = Poller())
        {
            await poller.Notifier.PollAsync(CancellationToken.None);
            var sent = Messages(Assert.Single(poller.Handler.Sends));
            Assert.Equal(2, sent.GetArrayLength());
            var bodies = sent.EnumerateArray().Select(item => item.GetProperty("body").GetString()).ToArray();
            Assert.Equal(1, bodies.Count(body => body == "CatA is eating"));
            Assert.Equal(1, bodies.Count(body => body == "CatB is eating"));
            Assert.DoesNotContain(bodies, body => body != null && body.Contains("drinking", StringComparison.Ordinal));
            Assert.All(Messages(poller.Handler.Sends[0]).EnumerateArray(), item =>
            {
                Assert.False(string.IsNullOrEmpty(item.GetProperty("data").GetProperty("eventId").GetString()));
                Assert.False(string.IsNullOrEmpty(item.GetProperty("data").GetProperty("cameraId").GetString()));
            });

            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.Single(poller.Handler.Sends);
        }

        await SetCursorAsync(at, first);
        await using (var poller = Poller())
        {
            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.Empty(poller.Handler.Sends);
        }
    }

    [Fact]
    public async Task PresentEventsAreNotPushedByDefault()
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
            var at = Utc(2026, 11, 4, 16, 0, 0);
            await SetCursorAsync(at.AddHours(-1), Guid.Empty);
            await InsertEventAsync(Guid.Parse("00000000-0000-4000-8000-000000000030"), "cam1", "CatA", "present", at);
            await InsertEventAsync(Guid.Parse("00000000-0000-4000-8000-000000000031"), "cam1", "CatA", "eating", at.AddMinutes(20));
            await RegisterAsync(SampleToken);
            await using var poller = Poller();
            await poller.Notifier.PollAsync(CancellationToken.None);
            var sent = Messages(Assert.Single(poller.Handler.Sends));
            Assert.Equal(1, sent.GetArrayLength());
            Assert.Equal("CatA is eating", sent[0].GetProperty("body").GetString());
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
    public async Task SenderBatchesReceiptsAndDisablesUnknownTokens()
    {
        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        var at = Utc(2026, 11, 4, 15, 0, 0);
        await SetCursorAsync(at.AddHours(-1), Guid.Empty);
        var eventId = Guid.Parse("00000000-0000-4000-8000-000000000020");
        await InsertEventAsync(eventId, "cam1", "CatA", "eating", at);

        var tokens = Enumerable.Range(0, 101).Select(TokenFor).ToArray();
        foreach (var token in tokens)
        {
            await RegisterAsync(token);
        }

        await using (var poller = Poller(("CATSTREAM_EXPO_ACCESS_TOKEN", "expo-token-placeholder")))
        {
            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.Equal(2, poller.Handler.Sends.Count);
            Assert.Equal(100, Messages(poller.Handler.Sends[0]).GetArrayLength());
            Assert.Equal(1, Messages(poller.Handler.Sends[1]).GetArrayLength());
            Assert.All(poller.Handler.Sends, call => Assert.Equal("Bearer expo-token-placeholder", call.Authorization));
            Assert.All(poller.Handler.Sends, call => Assert.EndsWith("/push/send", call.Path, StringComparison.Ordinal));
            Assert.Contains("CatA is eating", Messages(poller.Handler.Sends[0])[0].GetProperty("body").GetString());
            Assert.Equal(eventId.ToString("D"), Messages(poller.Handler.Sends[0])[0].GetProperty("data").GetProperty("eventId").GetString());
            Assert.Equal("cam1", Messages(poller.Handler.Sends[0])[0].GetProperty("data").GetProperty("cameraId").GetString());
        }

        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        await SetCursorAsync(at.AddHours(-1), Guid.Empty);
        await InsertEventAsync(eventId, "cam1", "CatA", "eating", at);
        await RegisterAsync(SampleToken);
        await using (var poller = Poller())
        {
            poller.Handler.FailTickets = true;
            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.NotNull(await DisabledAtAsync(SampleToken));
        }

        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        await SetCursorAsync(at.AddHours(-1), Guid.Empty);
        await InsertEventAsync(eventId, "cam2", "CatB", "eating", at);
        await RegisterAsync(SampleToken);
        await using (var poller = Poller())
        {
            await poller.Notifier.PollAsync(CancellationToken.None);
            poller.Handler.FailReceipts = true;
            await InsertEventAsync(Guid.Parse("00000000-0000-4000-8000-000000000021"), "cam1", "CatA", "eating", at.AddHours(2));
            await poller.Notifier.PollAsync(CancellationToken.None);
            Assert.NotNull(await DisabledAtAsync(SampleToken));
            Assert.Contains(poller.Handler.Calls, call => call.Path.EndsWith("/push/getReceipts", StringComparison.Ordinal));
        }

        await _postgres.ResetAsync();
        await SeedCamerasAsync();
        await SetCursorAsync(at.AddHours(-1), Guid.Empty);
        await InsertEventAsync(eventId, "cam2", "CatA", "eating", at);
        await InsertEventAsync(Guid.Parse("00000000-0000-4000-8000-000000000022"), "cam1", "CatA", "drinking", at.AddMinutes(1));
        await RegisterAsync(SampleToken);
        await using var filtered = Poller(
            ("CATSTREAM_PUSH_ACTIVITIES", "drinking"),
            ("CATSTREAM_PUSH_CAMERAS", "cam1"));
        await filtered.Notifier.PollAsync(CancellationToken.None);
        var sent = Messages(Assert.Single(filtered.Handler.Sends));
        Assert.Equal("CatA is drinking", sent[0].GetProperty("body").GetString());
        Assert.Equal("cam1", sent[0].GetProperty("data").GetProperty("cameraId").GetString());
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

    private static HttpMessageHandler MetadataHandler(RSA rsa, string issuer)
    {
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

    private PollScope Poller(params (string Key, string? Value)[] extra)
    {
        var values = new List<(string Key, string? Value)>
        {
            ("DATABASE_URL", _postgres.ConnectionString),
            ("CATSTREAM_ENTRA_ENABLED", "false"),
            ("CATSTREAM_PUSH_ENABLED", "true"),
            ("CATSTREAM_PUSH_MIN_INTERVAL_SECONDS", "900"),
            ("CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS", "0"),
            ("CATSTREAM_PUSH_POLL_SECONDS", "15"),
        };
        values.AddRange(extra);
        var settings = CatStreamSettings.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value)!)
            .Build());
        var handler = new ExpoHandler();
        var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(ExpoPushClient.BaseUrl),
        };
        var dataSource = NpgsqlDataSource.Create(_postgres.ConnectionString);
        var notifier = new PushNotifier(dataSource, new ExpoPushClient(http, settings), settings, NullLogger<PushNotifier>.Instance);
        return new PollScope(handler, notifier, http, dataSource);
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

    private async Task RegisterAsync(string token)
    {
        await using var connection = Open();
        await connection.ExecuteAsync(
            """
            INSERT INTO push_tokens (token, platform)
            VALUES (@Token, 'ios')
            ON CONFLICT (token) DO UPDATE SET disabled_at = NULL, last_seen_at = now()
            """,
            new { Token = token });
    }

    private async Task<string?> PlatformAsync(string token)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<string?>(
            "SELECT platform FROM push_tokens WHERE token = @Token",
            new { Token = token });
    }

    private async Task<DateTime?> DisabledAtAsync(string token)
    {
        await using var connection = Open();
        return await connection.ExecuteScalarAsync<DateTime?>(
            "SELECT disabled_at FROM push_tokens WHERE token = @Token",
            new { Token = token });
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

    private static string TokenFor(int index)
    {
        return "ExponentPushToken[" + index.ToString("x16") + "abcd]";
    }

    private static JsonElement Messages(ExpoCall call)
    {
        using var document = JsonDocument.Parse(call.Body);
        return document.RootElement.Clone();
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

        public PollScope(ExpoHandler handler, PushNotifier notifier, HttpClient http, NpgsqlDataSource dataSource)
        {
            Handler = handler;
            Notifier = notifier;
            _http = http;
            _dataSource = dataSource;
        }

        public ExpoHandler Handler { get; }
        public PushNotifier Notifier { get; }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _dataSource.DisposeAsync();
        }
    }

    private sealed record ExpoCall(string Path, string Body, string? Authorization);

    private sealed class ExpoHandler : HttpMessageHandler
    {
        private int _tickets;

        public List<ExpoCall> Calls { get; } = [];

        public bool FailTickets { get; set; }
        public bool FailReceipts { get; set; }

        public IReadOnlyList<ExpoCall> Sends => Calls.Where(call => call.Path.EndsWith("/push/send", StringComparison.Ordinal)).ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri?.AbsolutePath ?? "";
            Calls.Add(new ExpoCall(path, body, request.Headers.Authorization?.ToString()));
            var json = path.EndsWith("/push/getReceipts", StringComparison.Ordinal) ? Receipts(body) : Tickets(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }

        private string Tickets(string body)
        {
            using var document = JsonDocument.Parse(body);
            var count = document.RootElement.GetArrayLength();
            var tickets = new List<string>(count);
            for (var i = 0; i < count; i++)
            {
                if (FailTickets)
                {
                    tickets.Add("{\"status\":\"error\",\"message\":\"unregistered\",\"details\":{\"error\":\"DeviceNotRegistered\"}}");
                    continue;
                }

                var id = "ticket-" + Interlocked.Increment(ref _tickets);
                tickets.Add("{\"status\":\"ok\",\"id\":\"" + id + "\"}");
            }

            return "{\"data\":[" + string.Join(',', tickets) + "]}";
        }

        private string Receipts(string body)
        {
            using var document = JsonDocument.Parse(body);
            var parts = new List<string>();
            foreach (var id in document.RootElement.GetProperty("ids").EnumerateArray())
            {
                var ticketId = id.GetString();
                parts.Add(FailReceipts
                    ? "\"" + ticketId + "\":{\"status\":\"error\",\"details\":{\"error\":\"DeviceNotRegistered\"}}"
                    : "\"" + ticketId + "\":{\"status\":\"ok\"}");
            }

            return "{\"data\":{" + string.Join(',', parts) + "}}";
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
}

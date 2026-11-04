using System.Net;
using System.Security.Cryptography;
using CatStream.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace CatStream.Api.Tests;

public class AuthConfigTests
{
    [Fact]
    public void PlaceholdersDoNotEnableAuthentication()
    {
        var settings = CatStreamSettings.Load(Config(
            ("AZURE_TENANT_ID", "<TENANT_ID>"),
            ("AZURE_CLIENT_ID", "<CLIENT_ID>"),
            ("AZURE_AUDIENCE", "api://<CLIENT_ID>"),
            ("CATSTREAM_CF_ACCESS_TEAM", "<CF_ACCESS_TEAM>"),
            ("CATSTREAM_CF_ACCESS_AUD", "<CF_ACCESS_AUD>")));

        Assert.False(settings.Auth.EntraEnabled);
        Assert.False(settings.Auth.CloudflareEnabled);
        Assert.Equal(["cam1", "cam2"], settings.VideoCameraIds.OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(TimeSpan.FromSeconds(30), settings.StatusMaxAge);
        Assert.Equal("http://localhost:8888", settings.MediaMtxBaseUrl);
        Assert.Empty(settings.CorsOrigins);
    }

    [Fact]
    public void TenantAndClientOrAudienceEnableEntra()
    {
        var withClient = CatStreamSettings.LoadAuth(Config(
            ("AZURE_TENANT_ID", "tenant-placeholder"),
            ("AZURE_CLIENT_ID", "client-placeholder")));
        Assert.True(withClient.EntraEnabled);
        Assert.Equal("tenant-placeholder", withClient.TenantId);
        Assert.Equal("client-placeholder", withClient.Audience);

        var withAudience = CatStreamSettings.LoadAuth(Config(
            ("AzureAd:TenantId", "tenant-placeholder"),
            ("AZURE_AUDIENCE", "api://client-placeholder")));
        Assert.True(withAudience.EntraEnabled);
        Assert.Null(withAudience.ClientId);
        Assert.Equal("api://client-placeholder", withAudience.Audience);

        var tenantOnly = CatStreamSettings.LoadAuth(Config(("AZURE_TENANT_ID", "tenant-placeholder")));
        Assert.False(tenantOnly.EntraEnabled);
    }

    [Fact]
    public void ExplicitEntraFlagOverridesDiscovery()
    {
        var disabled = CatStreamSettings.LoadAuth(Config(
            ("CATSTREAM_ENTRA_ENABLED", "false"),
            ("AZURE_TENANT_ID", "tenant-placeholder"),
            ("AZURE_CLIENT_ID", "client-placeholder")));
        Assert.False(disabled.EntraEnabled);

        var missing = Config(("CATSTREAM_ENTRA_ENABLED", "true"));
        var error = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.LoadAuth(missing));
        Assert.Contains("tenant id", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CloudflareAccessRequiresTeamAndAudience()
    {
        var enabled = CatStreamSettings.LoadAuth(Config(
            ("CATSTREAM_CF_ACCESS_TEAM", "example"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder")));
        Assert.True(enabled.CloudflareEnabled);
        Assert.Equal("example.cloudflareaccess.com", enabled.CloudflareTeamHost);
        Assert.Equal("audience-placeholder", enabled.CloudflareAudience);

        var host = CatStreamSettings.LoadAuth(Config(
            ("CATSTREAM_CF_ACCESS_TEAM", "https://example.cloudflareaccess.com"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder")));
        Assert.Equal("example.cloudflareaccess.com", host.CloudflareTeamHost);

        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.LoadAuth(Config(
            ("CATSTREAM_CF_ACCESS_TEAM", "example"))));
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.LoadAuth(Config(
            ("CATSTREAM_CF_ACCESS_TEAM", "api.example.com"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder"))));
    }

    [Fact]
    public async Task CloudflareValidatorChecksTheTeamToken()
    {
        using var rsa = RSA.Create(2048);
        var jwks = Jwks(rsa);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jwks),
        });
        var auth = new AuthSettings(false, null, null, null, true, "example.cloudflareaccess.com", "audience-placeholder");
        var validator = new CloudflareAccessValidator(new HttpClient(handler), auth, NullLogger<CloudflareAccessValidator>.Instance);

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://example.cloudflareaccess.com",
            Audience = "audience-placeholder",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });

        Assert.True(await validator.IsValidAsync(token, CancellationToken.None));

        var wrongAudience = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://example.cloudflareaccess.com",
            Audience = "other-audience",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
        Assert.False(await validator.IsValidAsync(wrongAudience, CancellationToken.None));
        Assert.False(await validator.IsValidAsync(null, CancellationToken.None));
        Assert.False(await validator.IsValidAsync("not a jwt", CancellationToken.None));
        Assert.False(await validator.IsValidAsync("aaa.bbb", CancellationToken.None));

        var disabled = new CloudflareAccessValidator(
            new HttpClient(handler),
            AuthSettings.Disabled,
            NullLogger<CloudflareAccessValidator>.Instance);
        Assert.True(await disabled.IsValidAsync(null, CancellationToken.None));
    }

    [Fact]
    public void PostgresUrlBecomesAnNpgsqlConnectionString()
    {
        var normalized = ConnectionStrings.Normalize("postgres://catstream:p%40ss@127.0.0.1:55433/catstream_test?sslmode=disable");
        var builder = new NpgsqlConnectionStringBuilder(normalized);
        Assert.Equal("127.0.0.1", builder.Host);
        Assert.Equal(55433, builder.Port);
        Assert.Equal("catstream", builder.Username);
        Assert.Equal("p@ss", builder.Password);
        Assert.Equal("catstream_test", builder.Database);
        Assert.Equal(SslMode.Disable, builder.SslMode);

        const string standard = "Host=127.0.0.1;Port=5432;Username=catstream;Password=catstream;Database=catstream_test";
        Assert.Equal(standard, ConnectionStrings.Normalize(standard));
    }

    [Fact]
    public void WebRootUsesTheEnvironmentVariableOrTheAlias()
    {
        var dir = Directory.CreateTempSubdirectory("catstream-web-root-");
        var other = Directory.CreateTempSubdirectory("catstream-web-alias-");
        try
        {
            var fromEnv = CatStreamSettings.Load(Config(("CATSTREAM_WEB_ROOT", dir.FullName + Path.DirectorySeparatorChar)));
            Assert.False(fromEnv.WebRootMissing);
            Assert.Equal(Path.TrimEndingDirectorySeparator(dir.FullName), fromEnv.WebRoot);

            var fromAlias = CatStreamSettings.Load(Config(("CatStream:WebRoot", other.FullName)));
            Assert.Equal(Path.TrimEndingDirectorySeparator(other.FullName), fromAlias.WebRoot);

            var envWins = CatStreamSettings.Load(Config(
                ("CATSTREAM_WEB_ROOT", dir.FullName),
                ("CatStream:WebRoot", other.FullName)));
            Assert.Equal(Path.TrimEndingDirectorySeparator(dir.FullName), envWins.WebRoot);

            var missing = CatStreamSettings.Load(Config(("CATSTREAM_WEB_ROOT", Path.Combine(dir.FullName, "missing"))));
            Assert.Null(missing.WebRoot);
            Assert.True(missing.WebRootMissing);

            var file = Path.Combine(dir.FullName, "file.txt");
            File.WriteAllText(file, "x");
            var notDir = CatStreamSettings.Load(Config(("CATSTREAM_WEB_ROOT", file)));
            Assert.Null(notDir.WebRoot);
            Assert.True(notDir.WebRootMissing);

            var unset = CatStreamSettings.Load(Config());
            Assert.Null(unset.WebRoot);
            Assert.False(unset.WebRootMissing);
        }
        finally
        {
            dir.Delete(true);
            other.Delete(true);
        }
    }

    [Fact]
    public void CorsRejectsAWildcardOrigin()
    {
        var error = Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(
            ("CATSTREAM_CORS_ORIGINS", "*"))));
        Assert.Contains("origin", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AccessTokenPrefersTheOriginAssertionHeader()
    {
        var headers = new HeaderDictionary
        {
            ["cf-access-token"] = "client-token",
            ["Cf-Access-Jwt-Assertion"] = "assertion-token",
        };
        Assert.Equal("assertion-token", AccessToken.Read(headers));

        var clientOnly = new HeaderDictionary
        {
            ["cf-access-token"] = " client-token ",
        };
        Assert.Equal("client-token", AccessToken.Read(clientOnly));

        var duplicated = new HeaderDictionary
        {
            ["Cf-Access-Jwt-Assertion"] = new StringValues(["one", "two"]),
            ["cf-access-token"] = "client-token",
        };
        Assert.Null(AccessToken.Read(duplicated));
        Assert.Null(AccessToken.Read(new HeaderDictionary()));
    }

    [Fact]
    public void ApiErrorNamesCoverAuthAndClientFailures()
    {
        Assert.Equal("unauthorized", ApiErrors.NameFor(StatusCodes.Status401Unauthorized));
        Assert.Equal("unauthorized", ApiErrors.NameFor(StatusCodes.Status403Forbidden));
        Assert.Equal("not_found", ApiErrors.NameFor(StatusCodes.Status404NotFound));
        Assert.Equal("bad_request", ApiErrors.NameFor(StatusCodes.Status400BadRequest));
        Assert.Null(ApiErrors.NameFor(StatusCodes.Status500InternalServerError));
        Assert.Null(ApiErrors.NameFor(StatusCodes.Status200OK));
    }

    [Fact]
    public void PushStaysOffUntilItIsConfigured()
    {
        var defaults = CatStreamSettings.Load(Config());
        Assert.False(defaults.MigrateOnStartup);
        Assert.False(defaults.Push.Enabled);
        Assert.Equal(["eating"], defaults.Push.Activities.OrderBy(activity => activity, StringComparer.Ordinal));
        Assert.Empty(defaults.Push.CameraIds);
        Assert.Equal(TimeSpan.FromSeconds(PushSettings.DefaultMinIntervalSeconds), defaults.Push.MinInterval);
        Assert.Equal(TimeSpan.FromSeconds(PushSettings.DefaultPollSeconds), defaults.Push.PollInterval);
        Assert.Equal(TimeSpan.FromSeconds(PushSettings.DefaultReceiptDelaySeconds), defaults.Push.ReceiptDelay);
        Assert.Null(defaults.Push.ExpoAccessToken);
        Assert.False(PushSchema.IsMigrateCommand([]));
        Assert.True(PushSchema.IsMigrateCommand(["migrate"]));

        var enabled = CatStreamSettings.Load(Config(
            ("CATSTREAM_MIGRATE", "true"),
            ("CATSTREAM_PUSH_ENABLED", "true"),
            ("CATSTREAM_PUSH_ACTIVITIES", "drinking, eating"),
            ("CatStream:PushCameras", "cam2,cam1"),
            ("CATSTREAM_PUSH_MIN_INTERVAL_SECONDS", "0"),
            ("CATSTREAM_PUSH_POLL_SECONDS", "5"),
            ("CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS", "0"),
            ("CATSTREAM_EXPO_ACCESS_TOKEN", "expo-token-placeholder")));
        Assert.True(enabled.MigrateOnStartup);
        Assert.True(enabled.Push.Enabled);
        Assert.Equal(["drinking", "eating"], enabled.Push.Activities.OrderBy(activity => activity, StringComparer.Ordinal));
        Assert.Equal(["cam1", "cam2"], enabled.Push.CameraIds.OrderBy(id => id, StringComparer.Ordinal));
        Assert.Equal(TimeSpan.Zero, enabled.Push.MinInterval);
        Assert.Equal(TimeSpan.FromSeconds(5), enabled.Push.PollInterval);
        Assert.Equal(TimeSpan.Zero, enabled.Push.ReceiptDelay);
        Assert.Equal("expo-token-placeholder", enabled.Push.ExpoAccessToken);

        Assert.Null(CatStreamSettings.Load(Config(("CATSTREAM_EXPO_ACCESS_TOKEN", "<EXPO_ACCESS_TOKEN>"))).Push.ExpoAccessToken);
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_PUSH_ACTIVITIES", "sleeping"))));
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_PUSH_CAMERAS", "bad id"))));
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_PUSH_POLL_SECONDS", "0"))));
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_PUSH_ENABLED", "yes"))));
    }

    [Fact]
    public void ExpoPushTokenShapeIsLimitedToTheDocumentedForms()
    {
        Assert.True(ExpoPushToken.IsToken("ExponentPushToken[abcdefghijklmnopqrstuv]"));
        Assert.True(ExpoPushToken.IsToken("ExpoPushToken[abcdefghijklmnopqrstuv]"));
        Assert.True(ExpoPushToken.IsPlatform("ios"));
        Assert.True(ExpoPushToken.IsPlatform("android"));
        Assert.False(ExpoPushToken.IsToken("ExponentPushToken[]"));
        Assert.False(ExpoPushToken.IsToken("ExponentPushToken[short]"));
        Assert.False(ExpoPushToken.IsToken("not-a-token"));
        Assert.False(ExpoPushToken.IsPlatform("web"));
        Assert.False(ExpoPushToken.IsPlatform("iOS"));
    }

    [Fact]
    public void CameraKindOverridesUseIdAndKind()
    {
        var kinds = CatStreamSettings.Load(Config(("CatStream:CameraKinds", "cam0=room, cam2=water")));
        Assert.Equal("room", kinds.CameraKinds["cam0"]);
        Assert.Equal("water", kinds.CameraKinds["cam2"]);
        Assert.Empty(CatStreamSettings.Load(Config()).CameraKinds);
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_CAMERA_KINDS", "cam0=kitchen"))));
        Assert.Throws<InvalidOperationException>(() => CatStreamSettings.Load(Config(("CATSTREAM_CAMERA_KINDS", "cam0=room,cam0=food"))));
    }

    [Fact]
    public void ListenAddressDefaultsToLoopbackAndRejectsOtherHosts()
    {
        Assert.Equal("http://127.0.0.1:5080", BindAddress.Resolve(null, null));
        Assert.Equal("http://127.0.0.1:5090", BindAddress.Resolve(null, "http://127.0.0.1:5090"));
        Assert.Equal("http://localhost:5080", BindAddress.Resolve("http://localhost:5080", "http://127.0.0.1:5090"));
        Assert.Throws<InvalidOperationException>(() => BindAddress.Resolve("http://api.example.com:5080", null));
        Assert.Throws<InvalidOperationException>(() => BindAddress.Resolve("ftp://127.0.0.1:5080", null));
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value)).Build();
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

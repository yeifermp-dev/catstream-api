using System.Net;
using System.Security.Cryptography;
using System.Text;
using CatStream.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api.Tests;

public class EntraAuthTests
{
    private const string Tenant = "00000000-0000-0000-0000-000000000000";
    private const string ApiId = "00000000-0000-0000-0000-000000000001";
    private const string Audience = "api://" + ApiId;
    private static readonly string Issuer = "https://login.microsoftonline.com/" + Tenant + "/v2.0";

    [Fact]
    public void BearerSettingsStayOffUntilTenantAndAudienceAreSet()
    {
        Assert.False(CatStreamSettings.Load(Config()).EntraJwt.Enabled);
        var placeholders = CatStreamSettings.Load(Config(
            ("CATSTREAM_ENTRA_TENANT_ID", "<ENTRA_TENANT_ID>"),
            ("CATSTREAM_ENTRA_API_AUDIENCE", "<ENTRA_API_AUDIENCE>")));
        Assert.False(placeholders.EntraJwt.Enabled);

        Assert.True(EntraBearer.TryEnable(Tenant, Audience, null, out var settings));
        Assert.Equal(EntraJwtSettings.DefaultScope, settings.RequiredScope);
        Assert.Equal(ApiId, settings.ApiClientId);
        Assert.True(EntraBearer.TryEnable(Tenant, Audience, Audience + "/CatStream.Access", out var fullScope));
        Assert.Equal("CatStream.Access", fullScope.RequiredScope);
        Assert.Equal(Issuer, EntraBearer.Authority(settings));
        Assert.False(EntraBearer.TryEnable(Tenant, null, null, out _));
        Assert.False(EntraBearer.TryEnable("not-a-guid", Audience, null, out _));
    }

    [Fact]
    public void AccessTokenQueryIsLimitedToVideoAndSnapshotAndIsStripped()
    {
        Assert.True(QueryTokens.AllowsAccessToken("/api/video/cam1/index.m3u8"));
        Assert.True(QueryTokens.AllowsAccessToken("/api/events/00000000-0000-4000-8000-0000000000aa/snapshot"));
        Assert.False(QueryTokens.AllowsAccessToken("/api/events"));
        Assert.False(QueryTokens.AllowsAccessToken("/api/labels"));
        Assert.False(QueryTokens.AllowsAccessToken("/api/events/snapshot"));

        var stripped = QueryTokens.WithoutAccessToken("?session=abc&access_token=secret-token&x=1");
        Assert.DoesNotContain("secret-token", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("access_token", stripped, StringComparison.Ordinal);
        Assert.Contains("session=abc", stripped, StringComparison.Ordinal);
        Assert.Contains("x=1", stripped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidBearerIsAcceptedAndBadTokensAreRejected()
    {
        using var rsa = RSA.Create(2048);
        var logs = new List<string>();
        await using var factory = Factory(rsa, logs);
        using var client = factory.CreateClient();

        Assert.NotEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/health")).StatusCode);
        var anonymous = await client.GetAsync("/api/labels");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains("Bearer", anonymous.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        Assert.Contains(logs, line => line.Contains("api auth rejected: no header", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("auth modes: entra bearer on, cloudflare access off", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("set CATSTREAM_CF_ACCESS_TEAM and CATSTREAM_CF_ACCESS_AUD", StringComparison.Ordinal));

        var valid = Token(rsa, Audience, Issuer, "CatStream.Access");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendBearer(client, "/api/labels", valid)).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendBearer(client, "/api/events", Token(rsa, Audience, Issuer, "Other.Read CatStream.Access"))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await SendBearer(client, "/api/events", Token(rsa, ApiId, Issuer, "CatStream.Access"))).StatusCode);

        var wrongAudienceToken = Token(rsa, "api://00000000-0000-0000-0000-000000000009", Issuer, "CatStream.Access");
        var wrongAudience = await SendBearer(client, "/api/labels", wrongAudienceToken);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongAudience.StatusCode);
        Assert.Contains("Bearer", wrongAudience.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        Assert.Contains(logs, line => line.Contains("wrong audience", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains(wrongAudienceToken, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendBearer(client, "/api/labels", Token(rsa, Audience, Issuer.Replace(Tenant, "00000000-0000-0000-0000-000000000009", StringComparison.Ordinal), "CatStream.Access"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendBearer(client, "/api/labels", Token(rsa, Audience, Issuer, null))).StatusCode);
        var missingScope = Token(rsa, Audience, Issuer, "Other.Read");
        var missingScopeResponse = await SendBearer(client, "/api/labels", missingScope);
        Assert.Equal(HttpStatusCode.Unauthorized, missingScopeResponse.StatusCode);
        Assert.Contains(logs, line => line.Contains("api auth rejected: missing scope", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, line => line.Contains(missingScope, StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendBearer(client, "/api/labels", Token(rsa, Audience, Issuer, null, roles: "App.Role"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendBearer(client, "/api/labels", Token(rsa, Audience, Issuer, "CatStream.Access", expires: DateTime.UtcNow.AddHours(-3)))).StatusCode);

        Assert.DoesNotContain(logs, line => line.Contains(valid, StringComparison.Ordinal));
    }

    [Fact]
    public async Task FullScopeUriAcceptsTheShortScpName()
    {
        using var rsa = RSA.Create(2048);
        var logs = new List<string>();
        await using var factory = Factory(rsa, logs, ("CATSTREAM_ENTRA_REQUIRED_SCOPE", Audience + "/CatStream.Access"));
        using var client = factory.CreateClient();
        var response = await SendBearer(client, "/api/labels", Token(rsa, Audience, Issuer, "CatStream.Access"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task QueryTokenIsAcceptedOnlyForVideoAndSnapshot()
    {
        using var rsa = RSA.Create(2048);
        var token = Token(rsa, Audience, Issuer, "CatStream.Access");
        var logs = new List<string>();
        string? upstreamQuery = null;
        string? upstreamAuthorization = null;
        var holder = new UriHolder();
        var upstreamBuilder = WebApplication.CreateBuilder();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        upstreamBuilder.Logging.ClearProviders();
        var upstream = upstreamBuilder.Build();
        const string playlist = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nvideo.m3u8\n#EXTINF:1,\nseg.ts\n#EXT-X-KEY:METHOD=AES-128,URI=\"enc.key\"\n#EXT-X-MAP:URI=\"init.mp4\"\n";
        upstream.MapGet("/cam1/index.m3u8", (HttpRequest request) =>
        {
            upstreamQuery = request.QueryString.Value;
            upstreamAuthorization = request.Headers.Authorization.ToString();
            return Results.Text(playlist, "application/vnd.apple.mpegurl");
        });
        await upstream.StartAsync();
        holder.Url = upstream.Urls.Single().TrimEnd('/');
        try
        {
            await using var factory = Factory(rsa, logs, ("CATSTREAM_MEDIAMTX_BASE_URL", holder.Url), ("CATSTREAM_CAMERA_IDS", "cam1"));
            using var client = factory.CreateClient();

            var events = await client.GetAsync("/api/events?access_token=" + Uri.EscapeDataString(token));
            Assert.Equal(HttpStatusCode.Unauthorized, events.StatusCode);

            var snapshot = await client.GetAsync("/api/events/00000000-0000-4000-8000-0000000000aa/snapshot?access_token=" + Uri.EscapeDataString(token));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, snapshot.StatusCode);

            var encoded = Uri.EscapeDataString(token);
            var video = await client.GetAsync("/api/video/cam1/index.m3u8?access_token=" + encoded + "&session=abc");
            Assert.Equal(HttpStatusCode.OK, video.StatusCode);
            var body = await video.Content.ReadAsStringAsync();
            Assert.Contains("video.m3u8?access_token=" + encoded, body, StringComparison.Ordinal);
            Assert.Contains("seg.ts?access_token=" + encoded, body, StringComparison.Ordinal);
            Assert.Contains("URI=\"enc.key?access_token=" + encoded + "\"", body, StringComparison.Ordinal);
            Assert.Contains("URI=\"init.mp4?access_token=" + encoded + "\"", body, StringComparison.Ordinal);
            Assert.NotNull(upstreamQuery);
            Assert.DoesNotContain(token, upstreamQuery, StringComparison.Ordinal);
            Assert.DoesNotContain("access_token", upstreamQuery, StringComparison.Ordinal);
            Assert.Contains("session=abc", upstreamQuery, StringComparison.Ordinal);
            Assert.True(string.IsNullOrEmpty(upstreamAuthorization));

            var header = new HttpRequestMessage(HttpMethod.Get, "/api/video/cam1/index.m3u8?access_token=" + encoded);
            header.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            var headerResponse = await client.SendAsync(header);
            Assert.Equal(HttpStatusCode.OK, headerResponse.StatusCode);
            var headerBody = await headerResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain("access_token", headerBody, StringComparison.Ordinal);
            Assert.DoesNotContain(logs, line => line.Contains(token, StringComparison.Ordinal));
        }
        finally
        {
            await upstream.StopAsync();
            await upstream.DisposeAsync();
        }
    }

    [Fact]
    public async Task DisabledBearerLeavesCloudflareAccessInPlace()
    {
        using var rsa = RSA.Create(2048);
        var handler = new StubHandler(_ => Json(Jwks(rsa)));
        var token = AccessToken(rsa);
        await using var factory = new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_ENTRA_TENANT_ID"] = "",
            ["CATSTREAM_CF_ACCESS_TEAM"] = "example",
            ["CATSTREAM_CF_ACCESS_AUD"] = "audience-placeholder",
        }, handler);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/labels")).StatusCode);
        var ok = new HttpRequestMessage(HttpMethod.Get, "/api/labels");
        ok.Headers.TryAddWithoutValidation("cf-access-token", token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(ok)).StatusCode);
    }

    [Fact]
    public async Task EntraWithAValidAccessJwtReturnsOk()
    {
        using var entra = RSA.Create(2048);
        using var access = RSA.Create(2048);
        var labels = Path.Combine(Path.GetTempPath(), "labels-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(labels, "[\"label-a\"]");
        try
        {
            await using var factory = new ApiFactory(new Dictionary<string, string?>
            {
                ["CATSTREAM_ENTRA_ENABLED"] = "false",
                ["CATSTREAM_ENTRA_TENANT_ID"] = Tenant,
                ["CATSTREAM_ENTRA_API_AUDIENCE"] = Audience,
                ["CATSTREAM_LABELS_PATH"] = labels,
                ["CATSTREAM_CF_ACCESS_TEAM"] = "example",
                ["CATSTREAM_CF_ACCESS_AUD"] = "audience-placeholder",
            }, new StubHandler(_ => Json(Jwks(access))))
            {
                EntraMetadata = MetadataHandler(entra),
            };
            using var client = factory.CreateClient();
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/labels");
            request.Headers.TryAddWithoutValidation("Cf-Access-Jwt-Assertion", AccessToken(access));
            var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("label-a", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(labels);
        }
    }

    [Fact]
    public void DeployJobMapsCloudflareVarsOntoTheExistingEnvNames()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, ".github", "workflows", "ci.yml")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var workflow = File.ReadAllText(Path.Combine(dir!.FullName, ".github", "workflows", "ci.yml"));
        Assert.Contains("vars.CF_ACCESS_TEAM_DOMAIN || ''", workflow, StringComparison.Ordinal);
        Assert.Contains("vars.CF_ACCESS_AUD || ''", workflow, StringComparison.Ordinal);
        Assert.Contains("vars.CATSTREAM_CF_ACCESS_TEAM || ''", workflow, StringComparison.Ordinal);
        Assert.Contains("vars.CATSTREAM_CF_ACCESS_AUD || ''", workflow, StringComparison.Ordinal);
        Assert.Contains("append_env CATSTREAM_CF_ACCESS_TEAM", workflow, StringComparison.Ordinal);
        Assert.Contains("append_env CATSTREAM_CF_ACCESS_AUD", workflow, StringComparison.Ordinal);

        var settings = CatStreamSettings.Load(Config(
            ("CATSTREAM_CF_ACCESS_TEAM", "example"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder")));
        Assert.True(settings.Auth.CloudflareEnabled);
        Assert.Equal("example.cloudflareaccess.com", settings.Auth.CloudflareTeamHost);
    }

    [Fact]
    public async Task CloudflareAccessStillAuthorizesWhenBearerAuthIsEnabled()
    {
        using var entra = RSA.Create(2048);
        using var access = RSA.Create(2048);
        var handler = new StubHandler(_ => Json(Jwks(access)));
        var logs = new List<string>();
        await using var factory = new ApiFactory(new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_ENTRA_TENANT_ID"] = Tenant,
            ["CATSTREAM_ENTRA_API_AUDIENCE"] = Audience,
            ["CATSTREAM_CF_ACCESS_TEAM"] = "example",
            ["CATSTREAM_CF_ACCESS_AUD"] = "audience-placeholder",
        }, handler)
        {
            EntraMetadata = MetadataHandler(entra),
            InformationLogs = logs,
        };
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/labels")).StatusCode);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/labels");
        request.Headers.TryAddWithoutValidation("Cf-Access-Jwt-Assertion", AccessToken(access));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(request)).StatusCode);

        var both = new HttpRequestMessage(HttpMethod.Get, "/api/events");
        both.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token(entra, Audience, Issuer, "CatStream.Access"));
        both.Headers.TryAddWithoutValidation("cf-access-token", "not-a-token");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(both)).StatusCode);
    }

    private static ApiFactory Factory(RSA rsa, List<string> logs, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_ENTRA_TENANT_ID"] = Tenant,
            ["CATSTREAM_ENTRA_API_AUDIENCE"] = Audience,
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings)
        {
            EntraMetadata = MetadataHandler(rsa),
            InformationLogs = logs,
        };
    }

    private static HttpMessageHandler MetadataHandler(RSA rsa)
    {
        var jwks = Jwks(rsa);
        var metadata = "{\"issuer\":\"" + Issuer
            + "\",\"jwks_uri\":\"" + Issuer.TrimEnd('/') + "/keys"
            + "\",\"authorization_endpoint\":\"" + Issuer + "/authorize"
            + "\",\"token_endpoint\":\"" + Issuer + "/token"
            + "\",\"response_types_supported\":[\"id_token\"],\"subject_types_supported\":[\"pairwise\"],\"id_token_signing_alg_values_supported\":[\"RS256\"]}";
        return new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? "";
            var body = path.Contains("openid-configuration", StringComparison.Ordinal) ? metadata : jwks;
            return Json(body);
        });
    }

    private static async Task<HttpResponseMessage> SendBearer(HttpClient client, string path, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return await client.SendAsync(request);
    }

    private static string Token(RSA rsa, string audience, string issuer, string? scope, string? roles = null, DateTime? expires = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["oid"] = "00000000-0000-0000-0000-000000000002",
        };
        if (scope is not null)
        {
            claims["scp"] = scope;
        }

        if (roles is not null)
        {
            claims["roles"] = roles;
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = DateTime.UtcNow.AddMinutes(-10),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(10),
            IssuedAt = DateTime.UtcNow.AddMinutes(-1),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
    }

    private static string AccessToken(RSA rsa)
    {
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://example.cloudflareaccess.com",
            Audience = "audience-placeholder",
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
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

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(pair => pair.Key, pair => pair.Value)).Build();
    }

    private sealed class UriHolder
    {
        public string Url { get; set; } = "";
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

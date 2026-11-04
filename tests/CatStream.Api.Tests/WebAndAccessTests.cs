using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CatStream.Api;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api.Tests;

public class WebAndAccessTests
{
    [Fact]
    public async Task WebRootServesStaticFilesAndSpaFallback()
    {
        var root = Directory.CreateTempSubdirectory("catstream-web-").FullName;
        ApiFactory? factory = null;
        try
        {
            await WriteExportAsync(root);
            factory = CreateFactory(("CATSTREAM_WEB_ROOT", root));
            using var client = factory.CreateClient();

            var index = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, index.StatusCode);
            Assert.Equal("text/html", index.Content.Headers.ContentType?.MediaType);
            Assert.Contains("<title>index</title>", await index.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains("no-cache", Cache(index), StringComparison.Ordinal);

            var indexFile = await client.GetAsync("/index.html");
            Assert.Equal(HttpStatusCode.OK, indexFile.StatusCode);
            Assert.Equal("text/html", indexFile.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-cache", Cache(indexFile), StringComparison.Ordinal);

            var events = await client.GetAsync("/events");
            Assert.Equal(HttpStatusCode.OK, events.StatusCode);
            Assert.Equal("text/html", events.Content.Headers.ContentType?.MediaType);
            Assert.Contains("<title>events</title>", await events.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains("no-cache", Cache(events), StringComparison.Ordinal);

            var unknown = await client.GetAsync("/not-a-page");
            Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
            Assert.Contains("<title>index</title>", await unknown.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var asset = await client.GetAsync("/_expo/static/js/web/entry-a1b2c3d4e5f67890.js");
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal("text/javascript", asset.Content.Headers.ContentType?.MediaType);
            Assert.Equal("console.log(1)", await asset.Content.ReadAsStringAsync());
            var assetCache = Cache(asset);
            Assert.Contains("31536000", assetCache, StringComparison.Ordinal);
            Assert.Contains("immutable", assetCache, StringComparison.Ordinal);

            var plain = await client.GetAsync("/plain.js");
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            Assert.Equal("text/javascript", plain.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain("31536000", Cache(plain), StringComparison.Ordinal);

            var css = await client.GetAsync("/app.css");
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
            Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);

            var health = await client.GetAsync("/health");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
            Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
            var healthBody = await ReadAsync(health);
            Assert.Equal("degraded", healthBody.GetProperty("status").GetString());
            Assert.Equal("error", healthBody.GetProperty("database").GetString());

            var apiMissing = await client.GetAsync("/api/does-not-exist");
            Assert.Equal(HttpStatusCode.NotFound, apiMissing.StatusCode);
            Assert.Equal("application/json", apiMissing.Content.Headers.ContentType?.MediaType);
            Assert.Equal("not_found", (await ReadAsync(apiMissing)).GetProperty("error").GetString());

            var secret = await client.GetAsync("/api/secret.txt");
            Assert.Equal(HttpStatusCode.NotFound, secret.StatusCode);
            var secretText = await secret.Content.ReadAsStringAsync();
            Assert.DoesNotContain("secret-marker", secretText, StringComparison.Ordinal);
            using var secretJson = JsonDocument.Parse(secretText);
            Assert.Equal("not_found", secretJson.RootElement.GetProperty("error").GetString());

            var apiRoot = await client.GetAsync("/api");
            Assert.Equal(HttpStatusCode.NotFound, apiRoot.StatusCode);
            Assert.Equal("not_found", (await ReadAsync(apiRoot)).GetProperty("error").GetString());

            var post = await client.PostAsync("/events", new StringContent(""));
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
            Assert.DoesNotContain("<title>", await post.Content.ReadAsStringAsync(), StringComparison.Ordinal);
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

    [Fact]
    public async Task ShellStaysAnonymousWhenApiAuthIsEnabled()
    {
        var root = Directory.CreateTempSubdirectory("catstream-web-").FullName;
        ApiFactory? cloudflare = null;
        ApiFactory? entra = null;
        try
        {
            await WriteExportAsync(root);
            cloudflare = CreateFactory(
                ("CATSTREAM_WEB_ROOT", root),
                ("CATSTREAM_CF_ACCESS_TEAM", "example"),
                ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder"));
            using (var client = cloudflare.CreateClient())
            {
                var index = await client.GetAsync("/");
                Assert.Equal(HttpStatusCode.OK, index.StatusCode);
                Assert.Contains("<title>index</title>", await index.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                var api = await client.GetAsync("/api/cameras");
                Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);
                Assert.Equal("unauthorized", (await ReadAsync(api)).GetProperty("error").GetString());

                var health = await client.GetAsync("/health");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
                Assert.Equal("degraded", (await ReadAsync(health)).GetProperty("status").GetString());
            }

            entra = CreateFactory(
                ("CATSTREAM_WEB_ROOT", root),
                ("CATSTREAM_ENTRA_ENABLED", "true"),
                ("AZURE_TENANT_ID", "00000000-0000-0000-0000-000000000000"),
                ("AZURE_CLIENT_ID", "00000000-0000-0000-0000-000000000001"));
            using var entraClient = entra.CreateClient();
            var shell = await entraClient.GetAsync("/events");
            Assert.Equal(HttpStatusCode.OK, shell.StatusCode);
            Assert.Contains("<title>events</title>", await shell.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var denied = await entraClient.GetAsync("/api/events");
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Equal("unauthorized", (await ReadAsync(denied)).GetProperty("error").GetString());
        }
        finally
        {
            if (cloudflare is not null)
            {
                await cloudflare.DisposeAsync();
            }

            if (entra is not null)
            {
                await entra.DisposeAsync();
            }

            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task UnsetOrMissingWebRootKeepsTheApiOnlyBehavior()
    {
        var root = Directory.CreateTempSubdirectory("catstream-web-").FullName;
        var missing = Path.Combine(Path.GetTempPath(), "catstream-web-missing-" + Guid.NewGuid().ToString("N"));
        ApiFactory? unset = null;
        ApiFactory? absent = null;
        var warnings = new List<string>();
        try
        {
            await WriteExportAsync(root);
            unset = CreateFactory();
            using (var client = unset.CreateClient())
            {
                var home = await client.GetAsync("/");
                Assert.Equal(HttpStatusCode.NotFound, home.StatusCode);
                Assert.NotEqual("text/html", home.Content.Headers.ContentType?.MediaType);
                Assert.DoesNotContain("<title>index</title>", await home.Content.ReadAsStringAsync(), StringComparison.Ordinal);

                var events = await client.GetAsync("/events");
                Assert.Equal(HttpStatusCode.NotFound, events.StatusCode);

                var health = await client.GetAsync("/health");
                Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
                Assert.Equal("degraded", (await ReadAsync(health)).GetProperty("status").GetString());
            }

            absent = CreateFactory(warnings, ("CATSTREAM_WEB_ROOT", missing));
            using var absentClient = absent.CreateClient();
            var absentHome = await absentClient.GetAsync("/");
            Assert.Equal(HttpStatusCode.NotFound, absentHome.StatusCode);
            Assert.DoesNotContain("<title>index</title>", await absentHome.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Contains(warnings, message => message.Contains("CATSTREAM_WEB_ROOT", StringComparison.Ordinal)
                && message.Contains("missing", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (unset is not null)
            {
                await unset.DisposeAsync();
            }

            if (absent is not null)
            {
                await absent.DisposeAsync();
            }

            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CfAccessTokenIsAcceptedAndStaysStrict()
    {
        using var rsa = RSA.Create(2048);
        var jwks = Jwks(rsa);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jwks),
        });
        var token = Token(rsa, "audience-placeholder");
        var wrongAudience = Token(rsa, "other-audience");
        await using var factory = CreateFactory(
            handler,
            ("CATSTREAM_CF_ACCESS_TEAM", "example"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder"));
        using var client = factory.CreateClient();

        var missing = await client.GetAsync("/api/cameras");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(missing)).GetProperty("error").GetString());

        var fromClientHeader = new HttpRequestMessage(HttpMethod.Get, "/api/cameras");
        fromClientHeader.Headers.TryAddWithoutValidation("cf-access-token", token);
        var accepted = await client.SendAsync(fromClientHeader);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, accepted.StatusCode);
        Assert.Equal("database unavailable", (await ReadAsync(accepted)).GetProperty("error").GetString());

        var fromAssertion = new HttpRequestMessage(HttpMethod.Get, "/api/events?limit=0");
        fromAssertion.Headers.TryAddWithoutValidation("Cf-Access-Jwt-Assertion", token);
        var assertion = await client.SendAsync(fromAssertion);
        Assert.Equal(HttpStatusCode.BadRequest, assertion.StatusCode);
        Assert.Equal("application/json", assertion.Content.Headers.ContentType?.MediaType);
        Assert.Equal("limit must be between 1 and 200", (await ReadAsync(assertion)).GetProperty("error").GetString());

        var query = await client.GetAsync("/api/cameras?cf-access-token=" + Uri.EscapeDataString(token));
        Assert.Equal(HttpStatusCode.Unauthorized, query.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(query)).GetProperty("error").GetString());

        var cookie = new HttpRequestMessage(HttpMethod.Get, "/api/cameras");
        cookie.Headers.TryAddWithoutValidation("Cookie", "CF_Authorization=" + token);
        var cookieResponse = await client.SendAsync(cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, cookieResponse.StatusCode);

        var serviceToken = new HttpRequestMessage(HttpMethod.Get, "/api/cameras");
        serviceToken.Headers.TryAddWithoutValidation("CF-Access-Client-Id", "client-id-placeholder");
        serviceToken.Headers.TryAddWithoutValidation("CF-Access-Client-Secret", "client-secret-placeholder");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(serviceToken)).StatusCode);

        var overridden = new HttpRequestMessage(HttpMethod.Get, "/api/cameras");
        overridden.Headers.TryAddWithoutValidation("Cf-Access-Jwt-Assertion", "aaa.bbb.ccc");
        overridden.Headers.TryAddWithoutValidation("cf-access-token", token);
        var rejected = await client.SendAsync(overridden);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("unauthorized", (await ReadAsync(rejected)).GetProperty("error").GetString());

        var other = new HttpRequestMessage(HttpMethod.Get, "/api/cameras");
        other.Headers.TryAddWithoutValidation("cf-access-token", wrongAudience);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(other)).StatusCode);

        Assert.NotEmpty(handler.Urls);
        Assert.All(handler.Urls, uri =>
        {
            Assert.EndsWith(".cloudflareaccess.com", uri.Host, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("/cdn-cgi/access/certs", uri.AbsolutePath);
        });
    }

    [Fact]
    public async Task ApiRoutesReturnJsonErrors()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var missing = await client.GetAsync("/api/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("application/json", missing.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"error\":\"not_found\"}", (await missing.Content.ReadAsStringAsync()).Trim());

        var bad = await client.GetAsync("/api/events?limit=0");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("application/json", bad.Content.Headers.ContentType?.MediaType);
        Assert.Equal("limit must be between 1 and 200", (await ReadAsync(bad)).GetProperty("error").GetString());

        await using var cloudflare = CreateFactory(
            ("CATSTREAM_CF_ACCESS_TEAM", "example"),
            ("CATSTREAM_CF_ACCESS_AUD", "audience-placeholder"));
        using var locked = cloudflare.CreateClient();
        var denied = await locked.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal("application/json", denied.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"error\":\"unauthorized\"}", (await denied.Content.ReadAsStringAsync()).Trim());
    }

    private static ApiFactory CreateFactory(params (string Key, string? Value)[] extra)
    {
        return CreateFactory(cloudflare: null, warnings: null, extra);
    }

    private static ApiFactory CreateFactory(List<string> warnings, params (string Key, string? Value)[] extra)
    {
        return CreateFactory(cloudflare: null, warnings, extra);
    }

    private static ApiFactory CreateFactory(HttpMessageHandler cloudflare, params (string Key, string? Value)[] extra)
    {
        return CreateFactory(cloudflare, warnings: null, extra);
    }

    private static ApiFactory CreateFactory(HttpMessageHandler? cloudflare, List<string>? warnings, params (string Key, string? Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            ["CATSTREAM_ENTRA_ENABLED"] = "false",
            ["CATSTREAM_CAMERA_IDS"] = "cam1,cam2",
        };
        foreach (var (key, value) in extra)
        {
            settings[key] = value;
        }

        return new ApiFactory(settings, cloudflare, warnings);
    }

    private static async Task WriteExportAsync(string root)
    {
        await File.WriteAllTextAsync(Path.Combine(root, "index.html"), "<!doctype html><title>index</title>");
        await File.WriteAllTextAsync(Path.Combine(root, "events.html"), "<!doctype html><title>events</title>");
        await File.WriteAllTextAsync(Path.Combine(root, "app.css"), "body{}");
        await File.WriteAllTextAsync(Path.Combine(root, "plain.js"), "console.log(2)");
        await File.WriteAllTextAsync(Path.Combine(root, "health.html"), "<!doctype html><title>health-file</title>");
        await File.WriteAllTextAsync(Path.Combine(root, "api.html"), "<!doctype html><title>api-file</title>");
        Directory.CreateDirectory(Path.Combine(root, "api"));
        await File.WriteAllTextAsync(Path.Combine(root, "api", "secret.txt"), "secret-marker");
        var jsDir = Path.Combine(root, "_expo", "static", "js", "web");
        Directory.CreateDirectory(jsDir);
        await File.WriteAllTextAsync(Path.Combine(jsDir, "entry-a1b2c3d4e5f67890.js"), "console.log(1)");
    }

    private static string Cache(HttpResponseMessage response)
    {
        return response.Headers.TryGetValues("Cache-Control", out var values)
            ? string.Join(", ", values)
            : "";
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string Token(RSA rsa, string audience)
    {
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://example.cloudflareaccess.com",
            Audience = audience,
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

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<Uri> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!);
            return Task.FromResult(_responder(request));
        }
    }
}

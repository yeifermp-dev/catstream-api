using CatStream.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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
            ("AZURE_AUDIENCE", "api://<CLIENT_ID>")));

        Assert.False(settings.Auth.EntraEnabled);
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

}

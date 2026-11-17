using Npgsql;

namespace CatStream.Api;

public sealed class WebPushSettings
{
    public static WebPushSettings Disabled { get; } = new(false, null, null, null);

    public WebPushSettings(bool enabled, string? publicKey, string? privateKey, string? subject)
    {
        Enabled = enabled;
        PublicKey = publicKey;
        PrivateKey = privateKey;
        Subject = subject;
    }

    public bool Enabled { get; }
    public string? PublicKey { get; }
    public string? PrivateKey { get; }
    public string? Subject { get; }

    public override string ToString()
    {
        return Enabled ? "WebPushSettings(enabled)" : "WebPushSettings(disabled)";
    }
}

public sealed record PushSettings(
    bool Enabled,
    IReadOnlySet<string> Activities,
    IReadOnlySet<string> CameraIds,
    TimeSpan MinInterval,
    TimeSpan PollInterval,
    TimeSpan ReceiptDelay,
    string? ExpoAccessToken)
{
    public const int DefaultMinIntervalSeconds = 900;
    public const int DefaultPollSeconds = 15;
    public const int DefaultReceiptDelaySeconds = 900;

    public static PushSettings Default { get; } = new(
        false,
        new HashSet<string>(StringComparer.Ordinal) { "eating" },
        new HashSet<string>(StringComparer.Ordinal),
        TimeSpan.FromSeconds(DefaultMinIntervalSeconds),
        TimeSpan.FromSeconds(DefaultPollSeconds),
        TimeSpan.FromSeconds(DefaultReceiptDelaySeconds),
        null);
}

public sealed record AuthSettings(
    bool EntraEnabled,
    string? TenantId,
    string? ClientId,
    string? Audience)
{
    public static AuthSettings Disabled { get; } = new(false, null, null, null);
}

public sealed partial class CatStreamSettings
{
    public const string DefaultMediaMtxBaseUrl = "http://localhost:8888";
    public const string DefaultCameraIds = "cam1,cam2";
    public const int DefaultStatusMaxAgeSeconds = 30;
    public const string DefaultSnapshotDir = "/var/lib/catstream/snapshots";

    public string? ConnectionString { get; init; }
    public string MediaMtxBaseUrl { get; init; } = DefaultMediaMtxBaseUrl;
    public IReadOnlySet<string> VideoCameraIds { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, string> CameraKinds { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public TimeSpan? StatusMaxAge { get; init; } = TimeSpan.FromSeconds(DefaultStatusMaxAgeSeconds);
    public IReadOnlyList<string> CorsOrigins { get; init; } = [];
    public string? WebRoot { get; init; }
    public bool WebRootMissing { get; init; }
    public bool MigrateOnStartup { get; init; }
    public PushSettings Push { get; init; } = PushSettings.Default;
    public WebPushSettings WebPush { get; init; } = WebPushSettings.Disabled;
    public AuthSettings Auth { get; init; } = AuthSettings.Disabled;
    public EntraJwtSettings EntraJwt { get; init; } = EntraJwtSettings.Disabled;
    public string SnapshotDir { get; init; } = DefaultSnapshotDir;
    public string? LabelsPath { get; init; }

    public static CatStreamSettings Load(IConfiguration configuration)
    {
        var connectionRaw = Pick(configuration, "DATABASE_URL", "CATSTREAM_CONNECTION_STRING", "ConnectionStrings:Database");
        var connection = connectionRaw is null ? null : ConnectionStrings.Normalize(connectionRaw);

        var mediaMtx = Pick(configuration, "CATSTREAM_MEDIAMTX_BASE_URL", "CatStream:MediaMtxBaseUrl")
            ?? DefaultMediaMtxBaseUrl;
        if (!Uri.TryCreate(mediaMtx, UriKind.Absolute, out var mediaMtxUri) || mediaMtxUri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("CATSTREAM_MEDIAMTX_BASE_URL must be an absolute http or https URL.");
        }

        var videoIds = ParseIdList(Pick(configuration, "CATSTREAM_CAMERA_IDS", "CatStream:CameraIds") ?? DefaultCameraIds);
        var cameraKinds = ParseCameraKinds(Pick(configuration, "CATSTREAM_CAMERA_KINDS", "CatStream:CameraKinds"));
        var statusMaxAge = ParseStatusMaxAge(Pick(configuration, "CATSTREAM_STATUS_MAX_AGE_SECONDS", "CatStream:StatusMaxAgeSeconds"));
        var origins = ParseOrigins(Pick(configuration, "CATSTREAM_CORS_ORIGINS", "CatStream:CorsOrigins"));
        var auth = LoadAuth(configuration);
        var webRootConfigured = Pick(configuration, "CATSTREAM_WEB_ROOT", "CatStream:WebRoot");
        var webRootFound = TryUseWebRoot(webRootConfigured, out var webRoot);
        var migrate = ParseBool(Pick(configuration, "CATSTREAM_MIGRATE", "CatStream:Migrate"), false, "CATSTREAM_MIGRATE");
        var push = LoadPush(configuration);
        var webPush = LoadWebPush(configuration);
        var snapshotDir = Pick(configuration, "CATSTREAM_SNAPSHOT_DIR", "CatStream:SnapshotDir") ?? DefaultSnapshotDir;
        var labelsPath = Pick(configuration, "CATSTREAM_LABELS_PATH", "CatStream:LabelsPath");
        var entraJwt = EntraBearer.Load(configuration);

        return new CatStreamSettings
        {
            ConnectionString = connection,
            MediaMtxBaseUrl = mediaMtx.TrimEnd('/'),
            VideoCameraIds = videoIds,
            CameraKinds = cameraKinds,
            StatusMaxAge = statusMaxAge,
            CorsOrigins = origins,
            WebRoot = webRootFound ? webRoot : null,
            WebRootMissing = webRootConfigured is not null && !webRootFound,
            MigrateOnStartup = migrate,
            Push = push,
            WebPush = webPush,
            Auth = auth,
            EntraJwt = entraJwt,
            SnapshotDir = snapshotDir,
            LabelsPath = labelsPath,
        };
    }
}

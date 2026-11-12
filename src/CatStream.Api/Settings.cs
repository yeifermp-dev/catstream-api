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
    string? Audience,
    bool CloudflareEnabled,
    string? CloudflareTeamHost,
    string? CloudflareAudience)
{
    public static AuthSettings Disabled { get; } = new(false, null, null, null, false, null, null);
}

public sealed class CatStreamSettings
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

    private static WebPushSettings LoadWebPush(IConfiguration configuration)
    {
        var enabled = ParseBool(Pick(configuration, "CATSTREAM_WEBPUSH_ENABLED", "CatStream:WebPushEnabled"), false, "CATSTREAM_WEBPUSH_ENABLED");
        if (!enabled)
        {
            return WebPushSettings.Disabled;
        }

        var publicKey = Pick(configuration, "CATSTREAM_VAPID_PUBLIC_KEY", "CatStream:VapidPublicKey");
        var privateKey = Pick(configuration, "CATSTREAM_VAPID_PRIVATE_KEY", "CatStream:VapidPrivateKey");
        var privateFile = Pick(configuration, "CATSTREAM_VAPID_PRIVATE_KEY_FILE", "CatStream:VapidPrivateKeyFile");
        var subject = Pick(configuration, "CATSTREAM_VAPID_SUBJECT", "CatStream:VapidSubject");
        var missing = new List<string>();
        if (publicKey is null)
        {
            missing.Add("CATSTREAM_VAPID_PUBLIC_KEY");
        }

        if (privateKey is null && privateFile is null)
        {
            missing.Add("CATSTREAM_VAPID_PRIVATE_KEY or CATSTREAM_VAPID_PRIVATE_KEY_FILE");
        }

        if (subject is null)
        {
            missing.Add("CATSTREAM_VAPID_SUBJECT");
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "CATSTREAM_WEBPUSH_ENABLED is true but required Web Push settings are missing: " + string.Join(", ", missing) + ".");
        }

        if (!VapidKeys.IsSubject(subject))
        {
            throw new InvalidOperationException("CATSTREAM_VAPID_SUBJECT must be a mailto: address or an absolute http(s) URL.");
        }

        string material;
        string sourceName;
        if (privateFile is not null)
        {
            if (!VapidKeys.TryReadPrivateFile(privateFile, out material, out var fileError))
            {
                throw new InvalidOperationException(fileError);
            }

            sourceName = "CATSTREAM_VAPID_PRIVATE_KEY_FILE";
        }
        else
        {
            material = privateKey!;
            sourceName = "CATSTREAM_VAPID_PRIVATE_KEY";
        }

        if (!VapidKeys.TryLoadPair(publicKey!, material, sourceName, out var normalizedPrivate, out var keyError))
        {
            throw new InvalidOperationException(keyError);
        }

        return new WebPushSettings(true, publicKey, normalizedPrivate, subject);
    }

    private static IReadOnlyDictionary<string, string> ParseCameraKinds(string? text)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (text is null)
        {
            return map;
        }

        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = entry.IndexOf('=');
            if (eq <= 0 || eq == entry.Length - 1)
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS entries must be id=kind.");
            }

            var id = entry[..eq].Trim();
            var kind = WorkerMapping.NormalizeKind(entry[(eq + 1)..]);
            if (!ProxyPath.IsCameraId(id) || kind is null)
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS entries must be id=food, id=water, or id=room.");
            }

            if (!map.TryAdd(id, kind))
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_KINDS lists an id more than once.");
            }
        }

        return map;
    }

    private static PushSettings LoadPush(IConfiguration configuration)
    {
        var enabled = ParseBool(Pick(configuration, "CATSTREAM_PUSH_ENABLED", "CatStream:PushEnabled"), false, "CATSTREAM_PUSH_ENABLED");
        var activities = ParseActivities(Pick(configuration, "CATSTREAM_PUSH_ACTIVITIES", "CatStream:PushActivities"));
        var cameras = ParsePushCameras(Pick(configuration, "CATSTREAM_PUSH_CAMERAS", "CatStream:PushCameras"));
        var minInterval = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_MIN_INTERVAL_SECONDS", "CatStream:PushMinIntervalSeconds"),
            PushSettings.DefaultMinIntervalSeconds,
            "CATSTREAM_PUSH_MIN_INTERVAL_SECONDS",
            allowZero: true);
        var poll = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_POLL_SECONDS", "CatStream:PushPollSeconds"),
            PushSettings.DefaultPollSeconds,
            "CATSTREAM_PUSH_POLL_SECONDS",
            allowZero: false);
        var receiptDelay = ParseSeconds(
            Pick(configuration, "CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS", "CatStream:PushReceiptDelaySeconds"),
            PushSettings.DefaultReceiptDelaySeconds,
            "CATSTREAM_PUSH_RECEIPT_DELAY_SECONDS",
            allowZero: true);
        var expoAccessToken = Pick(configuration, "CATSTREAM_EXPO_ACCESS_TOKEN", "CatStream:ExpoAccessToken");
        return new PushSettings(
            enabled,
            activities,
            cameras,
            TimeSpan.FromSeconds(minInterval),
            TimeSpan.FromSeconds(poll),
            TimeSpan.FromSeconds(receiptDelay),
            expoAccessToken);
    }

    private static bool ParseBool(string? text, bool fallback, string name)
    {
        if (text is null)
        {
            return fallback;
        }

        if (!bool.TryParse(text, out var value))
        {
            throw new InvalidOperationException(name + " must be true or false.");
        }

        return value;
    }

    private static int ParseSeconds(string? text, int fallback, string name, bool allowZero)
    {
        var raw = text ?? fallback.ToString();
        if (!int.TryParse(raw, out var seconds) || seconds < 0 || (!allowZero && seconds == 0))
        {
            throw new InvalidOperationException(allowZero
                ? name + " must be a non-negative number of seconds."
                : name + " must be a positive number of seconds.");
        }

        return seconds;
    }

    private static IReadOnlySet<string> ParseActivities(string? text)
    {
        if (text is null)
        {
            return new HashSet<string>(StringComparer.Ordinal) { "eating" };
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var activity in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (activity is not ("eating" or "drinking"))
            {
                throw new InvalidOperationException("CATSTREAM_PUSH_ACTIVITIES must list eating, drinking, or both.");
            }

            set.Add(activity);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_PUSH_ACTIVITIES is empty.");
        }

        return set;
    }

    private static IReadOnlySet<string> ParsePushCameras(string? text)
    {
        if (text is null)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ProxyPath.IsCameraId(id))
            {
                throw new InvalidOperationException("CATSTREAM_PUSH_CAMERAS contains an invalid id.");
            }

            set.Add(id);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_PUSH_CAMERAS is empty.");
        }

        return set;
    }

    private static bool TryUseWebRoot(string? configured, out string resolved)
    {
        resolved = "";
        if (configured is null)
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(configured);
            if (!Directory.Exists(full))
            {
                return false;
            }

            resolved = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return resolved.Length > 0;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    public static AuthSettings LoadAuth(IConfiguration configuration)
    {
        var tenant = Pick(configuration, "AZURE_TENANT_ID", "AzureAd:TenantId");
        var client = Pick(configuration, "AZURE_CLIENT_ID", "AzureAd:ClientId");
        var audience = Pick(configuration, "AZURE_AUDIENCE", "AzureAd:Audience");
        var entraFlag = Pick(configuration, "CATSTREAM_ENTRA_ENABLED", "CatStream:EntraEnabled");

        bool entra;
        if (entraFlag is null)
        {
            entra = tenant is not null && (client is not null || audience is not null);
        }
        else if (!bool.TryParse(entraFlag, out entra))
        {
            throw new InvalidOperationException("CATSTREAM_ENTRA_ENABLED must be true or false.");
        }

        if (entra && (tenant is null || (client is null && audience is null)))
        {
            throw new InvalidOperationException("Entra authentication requires a tenant id and a client id or audience.");
        }

        var team = Pick(configuration, "CATSTREAM_CF_ACCESS_TEAM", "CatStream:CloudflareAccessTeam");
        var cloudflareAudience = Pick(configuration, "CATSTREAM_CF_ACCESS_AUD", "CatStream:CloudflareAccessAud");
        if (team is null != cloudflareAudience is null)
        {
            throw new InvalidOperationException("Cloudflare Access requires both CATSTREAM_CF_ACCESS_TEAM and CATSTREAM_CF_ACCESS_AUD.");
        }

        string? teamHost = null;
        var cloudflare = team is not null && cloudflareAudience is not null;
        if (cloudflare)
        {
            teamHost = NormalizeTeamHost(team!);
        }

        return new AuthSettings(
            entra,
            entra ? tenant : null,
            entra ? client : null,
            entra ? audience ?? client : null,
            cloudflare,
            teamHost,
            cloudflare ? cloudflareAudience : null);
    }

    private static IReadOnlySet<string> ParseIdList(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ProxyPath.IsCameraId(id))
            {
                throw new InvalidOperationException("CATSTREAM_CAMERA_IDS contains an invalid id.");
            }

            set.Add(id);
        }

        if (set.Count == 0)
        {
            throw new InvalidOperationException("CATSTREAM_CAMERA_IDS is empty.");
        }

        return set;
    }

    private static TimeSpan? ParseStatusMaxAge(string? text)
    {
        var raw = text ?? DefaultStatusMaxAgeSeconds.ToString();
        if (!int.TryParse(raw, out var seconds) || seconds < 0)
        {
            throw new InvalidOperationException("CATSTREAM_STATUS_MAX_AGE_SECONDS must be a non-negative number of seconds.");
        }

        return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
    }

    private static IReadOnlyList<string> ParseOrigins(string? text)
    {
        if (text is null)
        {
            return [];
        }

        var origins = new List<string>();
        foreach (var origin in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https")
                || uri.AbsolutePath != "/"
                || !string.IsNullOrEmpty(uri.Query))
            {
                throw new InvalidOperationException("CATSTREAM_CORS_ORIGINS entries must be absolute http or https origins.");
            }

            origins.Add(uri.GetLeftPart(UriPartial.Authority));
        }

        return origins;
    }

    private static string NormalizeTeamHost(string team)
    {
        var host = team.Trim();
        if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            host = host["https://".Length..];
        }

        host = host.TrimEnd('/');
        if (!host.Contains('.'))
        {
            host += ".cloudflareaccess.com";
        }

        if (host.Contains('/') || host.Contains(':') || !host.EndsWith(".cloudflareaccess.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Cloudflare Access team must be a cloudflareaccess.com team name.");
        }

        return host.ToLowerInvariant();
    }

    private static string? Pick(IConfiguration configuration, params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = configuration[key];
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var trimmed = value.Trim();
            if (trimmed.StartsWith('<') && trimmed.EndsWith('>'))
            {
                continue;
            }

            return trimmed;
        }

        return null;
    }
}

public static class BindAddress
{
    public const string DefaultUrl = "http://127.0.0.1:5080";

    public static void ApplyProcessDefault()
    {
        var resolved = Resolve(
            Environment.GetEnvironmentVariable("ASPNETCORE_URLS"),
            Environment.GetEnvironmentVariable("CATSTREAM_URLS"));
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", resolved);
    }

    public static string Resolve(string? aspnetcoreUrls, string? dedicatedUrls)
    {
        var chosen = Clean(aspnetcoreUrls) ?? Clean(dedicatedUrls) ?? DefaultUrl;
        if (!IsLoopbackOnly(chosen))
        {
            throw new InvalidOperationException("Refusing to listen outside localhost. Use http://127.0.0.1:5080.");
        }

        return chosen;
    }

    public static bool IsLoopbackOnly(string urls)
    {
        var any = false;
        foreach (var part in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            any = true;
            if (!Uri.TryCreate(part, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme is not ("http" or "https"))
            {
                return false;
            }

            if (uri.AbsolutePath is not "/" || !string.IsNullOrEmpty(uri.Query))
            {
                return false;
            }

            if (!uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && uri.Host != "127.0.0.1")
            {
                return false;
            }
        }

        return any;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.StartsWith('<') && trimmed.EndsWith('>'))
        {
            return null;
        }

        return trimmed;
    }
}

public static class ConnectionStrings
{
    public static string Normalize(string raw)
    {
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            && !trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new InvalidOperationException("DATABASE_URL is not a valid postgres URL.");
        }

        var database = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'));
        if (database.Length == 0 || database.Contains('/'))
        {
            throw new InvalidOperationException("DATABASE_URL is missing a database name.");
        }

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.IsDefaultPort ? 5432 : uri.Port,
            Database = database,
        };

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var info = uri.UserInfo.Split(':', 2);
            builder.Username = Uri.UnescapeDataString(info[0]);
            if (info.Length == 2)
            {
                builder.Password = Uri.UnescapeDataString(info[1]);
            }
        }

        var query = uri.Query.TrimStart('?');
        if (query.Length > 0)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (key.Equals("sslmode", StringComparison.OrdinalIgnoreCase))
                {
                    builder.SslMode = value.ToLowerInvariant() switch
                    {
                        "disable" => SslMode.Disable,
                        "allow" => SslMode.Allow,
                        "prefer" => SslMode.Prefer,
                        "require" => SslMode.Require,
                        "verify-ca" => SslMode.VerifyCA,
                        "verify-full" => SslMode.VerifyFull,
                        _ => throw new InvalidOperationException("DATABASE_URL has an unknown sslmode."),
                    };
                }
                else if (key.Equals("timeout", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var timeout))
                {
                    builder.Timeout = timeout;
                }
                else
                {
                    throw new InvalidOperationException("DATABASE_URL has an unsupported query parameter.");
                }
            }
        }

        return builder.ConnectionString;
    }
}

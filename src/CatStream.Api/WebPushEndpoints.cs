using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace CatStream.Api;

public static class WebPushEndpoints
{
    public const int MaxEndpointLength = 2048;
    public const int MaxUserAgentLength = 512;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/push/web/vapid-public-key", (CatStreamSettings settings) =>
        {
            if (!settings.WebPush.Enabled || settings.WebPush.PublicKey is null)
            {
                return Disabled();
            }

            return Results.Ok(new { publicKey = settings.WebPush.PublicKey });
        });

        api.MapPost("/push/web/subscriptions", async (
            [FromBody] WebPushSubscriptionBody? body,
            HttpContext context,
            CatStreamSettings settings,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (!settings.WebPush.Enabled)
            {
                return Disabled();
            }

            if (!CallerIdentity.TryResolve(context, out var userKey))
            {
                return Unauthorized();
            }

            if (!WebPushSubscriptionValidation.TryValidate(body?.Endpoint, body?.Keys?.P256dh, body?.Keys?.Auth, out var endpoint, out var p256dh, out var auth, out var error))
            {
                return Results.BadRequest(new { error });
            }

            var dataSource = services.GetService<NpgsqlDataSource>();
            if (dataSource is null)
            {
                return DatabaseUnavailable();
            }

            var userAgent = UserAgent(context);
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    var existing = await FindAsync(connection, endpoint, cancellationToken);
                    if (existing is null)
                    {
                        try
                        {
                            await InsertAsync(connection, userKey, endpoint, p256dh, auth, userAgent, cancellationToken);
                            return Results.StatusCode(StatusCodes.Status201Created);
                        }
                        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
                        {
                            continue;
                        }
                    }

                    if (!string.Equals(existing.Value.UserKey, userKey, StringComparison.Ordinal))
                    {
                        return Results.Json(new { error = "endpoint is already registered" }, statusCode: StatusCodes.Status409Conflict);
                    }

                    await UpdateAsync(connection, userKey, endpoint, p256dh, auth, userAgent, cancellationToken);
                    return Results.Ok();
                }

                return Results.Json(new { error = "endpoint is already registered" }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (NpgsqlException)
            {
                return DatabaseUnavailable();
            }
        });

        api.MapDelete("/push/web/subscriptions", async (
            [FromBody] WebPushUnsubscribeBody? body,
            HttpContext context,
            CatStreamSettings settings,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (!settings.WebPush.Enabled)
            {
                return Disabled();
            }

            if (!CallerIdentity.TryResolve(context, out var userKey))
            {
                return Unauthorized();
            }

            if (!WebPushSubscriptionValidation.TryEndpoint(body?.Endpoint, out var endpoint, out var error))
            {
                return Results.BadRequest(new { error });
            }

            var dataSource = services.GetService<NpgsqlDataSource>();
            if (dataSource is null)
            {
                return DatabaseUnavailable();
            }

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var delete = new NpgsqlCommand(
                    """
                    DELETE FROM web_push_subscriptions
                    WHERE endpoint = @endpoint AND user_key = @userKey
                    """,
                    connection);
                delete.Parameters.AddWithValue("endpoint", endpoint);
                delete.Parameters.AddWithValue("userKey", userKey);
                if (await delete.ExecuteNonQueryAsync(cancellationToken) > 0)
                {
                    return Results.NoContent();
                }

                var existing = await FindAsync(connection, endpoint, cancellationToken);
                if (existing is null)
                {
                    return Results.NoContent();
                }

                return Results.Json(new { error = "not_found" }, statusCode: StatusCodes.Status404NotFound);
            }
            catch (NpgsqlException)
            {
                return DatabaseUnavailable();
            }
        });
    }

    private static async Task<(long Id, string UserKey)?> FindAsync(NpgsqlConnection connection, string endpoint, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT id, user_key FROM web_push_subscriptions WHERE endpoint = @endpoint",
            connection);
        command.Parameters.AddWithValue("endpoint", endpoint);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return (reader.GetInt64(0), reader.GetString(1));
    }

    private static async Task InsertAsync(
        NpgsqlConnection connection,
        string userKey,
        string endpoint,
        string p256dh,
        string auth,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO web_push_subscriptions (user_key, endpoint, p256dh, auth, user_agent)
            VALUES (@userKey, @endpoint, @p256dh, @auth, @userAgent)
            """,
            connection);
        command.Parameters.AddWithValue("userKey", userKey);
        command.Parameters.AddWithValue("endpoint", endpoint);
        command.Parameters.AddWithValue("p256dh", p256dh);
        command.Parameters.AddWithValue("auth", auth);
        command.Parameters.AddWithValue("userAgent", (object?)userAgent ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateAsync(
        NpgsqlConnection connection,
        string userKey,
        string endpoint,
        string p256dh,
        string auth,
        string? userAgent,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            UPDATE web_push_subscriptions
            SET p256dh = @p256dh,
                auth = @auth,
                user_agent = @userAgent,
                failure_count = 0
            WHERE endpoint = @endpoint AND user_key = @userKey
            """,
            connection);
        command.Parameters.AddWithValue("userKey", userKey);
        command.Parameters.AddWithValue("endpoint", endpoint);
        command.Parameters.AddWithValue("p256dh", p256dh);
        command.Parameters.AddWithValue("auth", auth);
        command.Parameters.AddWithValue("userAgent", (object?)userAgent ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string? UserAgent(HttpContext context)
    {
        var value = context.Request.Headers.UserAgent.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = new string(value.Where(c => c is not ('\r' or '\n' or '\0')).ToArray()).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        return cleaned.Length <= MaxUserAgentLength ? cleaned : cleaned[..MaxUserAgentLength];
    }

    private static IResult Disabled()
    {
        return Results.Json(new { enabled = false }, statusCode: StatusCodes.Status404NotFound);
    }

    private static IResult Unauthorized()
    {
        return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    private static IResult DatabaseUnavailable()
    {
        return Results.Json(new { error = "database unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

public static class WebPushSubscriptionValidation
{
    public static bool TryValidate(string? endpoint, string? p256dh, string? auth, out string validEndpoint, out string validP256dh, out string validAuth, out string error)
    {
        validP256dh = "";
        validAuth = "";
        if (!TryEndpoint(endpoint, out validEndpoint, out error))
        {
            return false;
        }

        if (!IsPublicKey(p256dh))
        {
            error = "keys.p256dh must be a base64url P-256 public key";
            return false;
        }

        if (!IsAuthSecret(auth))
        {
            error = "keys.auth must be a base64url 16-byte secret";
            return false;
        }

        validP256dh = p256dh!.Trim();
        validAuth = auth!.Trim();
        error = "";
        return true;
    }

    public static bool TryEndpoint(string? endpoint, out string validEndpoint, out string error)
    {
        validEndpoint = "";
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            error = "endpoint must be an https URL";
            return false;
        }

        var trimmed = endpoint.Trim();
        if (trimmed.Length is < 8 or > WebPushEndpoints.MaxEndpointLength
            || trimmed.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || uri.Scheme != "https"
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "endpoint must be an https URL";
            return false;
        }

        validEndpoint = trimmed;
        error = "";
        return true;
    }

    private static bool IsPublicKey(string? value)
    {
        if (!TryDecode(value, out var bytes) || bytes.Length != VapidKeys.PublicKeyBytes || bytes[0] != 0x04)
        {
            return false;
        }

        try
        {
            using var point = System.Security.Cryptography.ECDiffieHellman.Create(new System.Security.Cryptography.ECParameters
            {
                Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
                Q = new System.Security.Cryptography.ECPoint
                {
                    X = bytes[1..33],
                    Y = bytes[33..65],
                },
            });
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private static bool IsAuthSecret(string? value)
    {
        return TryDecode(value, out var bytes) && bytes.Length == 16;
    }

    private static bool TryDecode(string? value, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256)
        {
            return false;
        }

        try
        {
            bytes = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(value.Trim());
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public sealed record WebPushSubscriptionBody(string? Endpoint, WebPushKeyBody? Keys);

public sealed record WebPushKeyBody(string? P256dh, string? Auth);

public sealed record WebPushUnsubscribeBody(string? Endpoint);

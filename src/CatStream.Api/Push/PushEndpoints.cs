using Npgsql;

namespace CatStream.Api;

public static class PushEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/push/tokens", async (
            PushTokenBody body,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (!ExpoPushToken.IsToken(body.Token))
            {
                return Results.BadRequest(new { error = "token must be an Expo push token" });
            }

            if (!ExpoPushToken.IsPlatform(body.Platform))
            {
                return Results.BadRequest(new { error = "platform must be ios or android" });
            }

            var dataSource = services.GetService<NpgsqlDataSource>();
            if (dataSource is null)
            {
                return DatabaseUnavailable();
            }

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var command = new NpgsqlCommand(
                    """
                    INSERT INTO push_tokens (token, platform)
                    VALUES (@token, @platform)
                    ON CONFLICT (token) DO UPDATE
                    SET platform = EXCLUDED.platform,
                        last_seen_at = now(),
                        disabled_at = NULL
                    """,
                    connection);
                command.Parameters.AddWithValue("token", body.Token!);
                command.Parameters.AddWithValue("platform", body.Platform!);
                await command.ExecuteNonQueryAsync(cancellationToken);
                return Results.NoContent();
            }
            catch (NpgsqlException)
            {
                return DatabaseUnavailable();
            }
        });

        api.MapDelete("/push/tokens/{token}", async (
            string token,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            if (!ExpoPushToken.IsToken(token))
            {
                return Results.BadRequest(new { error = "token must be an Expo push token" });
            }

            var dataSource = services.GetService<NpgsqlDataSource>();
            if (dataSource is null)
            {
                return DatabaseUnavailable();
            }

            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
                await using var deleteTickets = new NpgsqlCommand("DELETE FROM push_tickets WHERE token = @token", connection);
                deleteTickets.Parameters.AddWithValue("token", token);
                await deleteTickets.ExecuteNonQueryAsync(cancellationToken);
                await using var deleteToken = new NpgsqlCommand("DELETE FROM push_tokens WHERE token = @token", connection);
                deleteToken.Parameters.AddWithValue("token", token);
                await deleteToken.ExecuteNonQueryAsync(cancellationToken);
                return Results.NoContent();
            }
            catch (NpgsqlException)
            {
                return DatabaseUnavailable();
            }
        });
    }

    private static IResult DatabaseUnavailable()
    {
        return Results.Json(new { error = "database unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

public sealed record PushTokenBody(string? Token, string? Platform);

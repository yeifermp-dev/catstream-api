using Npgsql;

namespace CatStream.Api;

public static class PushSchema
{
    public static bool IsMigrateCommand(IEnumerable<string> args)
    {
        return args.Any(arg => string.Equals(arg, "migrate", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task ApplyAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        await ExecuteAsync(dataSource, ReadSql(), cancellationToken);
        await ExecuteAsync(dataSource, ReadCorrectionSql(), cancellationToken);
        await ExecuteAsync(dataSource, ReadWebPushSql(), cancellationToken);
        await ExecuteAsync(dataSource, ReadEventDeleteSql(), cancellationToken);
    }

    public static async Task EnsureCorrectionsAsync(NpgsqlDataSource dataSource, ILogger logger, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var exists = new NpgsqlCommand("SELECT to_regclass('public.event_corrections') IS NOT NULL", connection);
            if (await exists.ExecuteScalarAsync(cancellationToken) is true)
            {
                return;
            }

            await using var command = new NpgsqlCommand(ReadCorrectionSql(), connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
            logger.LogInformation("created event_corrections");
        }
        catch (PostgresException ex)
        {
            logger.LogError(
                "event_corrections is missing and was not created (SQLSTATE {SqlState})",
                ex.SqlState);
        }
        catch (Exception)
        {
            logger.LogError("event_corrections was not created");
        }
    }

    public static string ReadSql()
    {
        return ReadNamed("002_push.sql");
    }

    public static string ReadCorrectionSql()
    {
        return ReadNamed("003_event_corrections.sql");
    }

    public static string ReadWebPushSql()
    {
        return ReadNamed("004_web_push.sql");
    }

    public static string ReadEventDeleteSql()
    {
        return ReadNamed("005_event_delete.sql");
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ReadNamed(string fileName)
    {
        var assembly = typeof(PushSchema).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith(fileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("Migration SQL is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

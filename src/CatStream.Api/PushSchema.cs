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
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var sql in new[] { ReadSql(), ReadWebPushSql() })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public static string ReadSql()
    {
        return ReadEmbedded("002_push.sql");
    }

    public static string ReadWebPushSql()
    {
        return ReadEmbedded("004_web_push.sql");
    }

    private static string ReadEmbedded(string fileName)
    {
        var assembly = typeof(PushSchema).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith(fileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("Push migration SQL is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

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
        var sql = ReadSql();
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static string ReadSql()
    {
        var assembly = typeof(PushSchema).Assembly;
        var name = assembly.GetManifestResourceNames().Single(resource => resource.EndsWith("002_push.sql", StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("Push migration SQL is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

using Dapper;
using Npgsql;

namespace CatStream.Api;

public sealed partial class StreamCatalog
{
    private readonly NpgsqlDataSource? _dataSource;

    static StreamCatalog()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public StreamCatalog(NpgsqlDataSource? dataSource)
    {
        _dataSource = dataSource;
    }

    public bool HasDatabase => _dataSource is not null;

    public async Task<bool> CanConnectAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            return false;
        }

        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            var value = await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: cancellationToken));
            return value == 1;
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            throw new InvalidOperationException("Database is not configured.");
        }

        return await _dataSource.OpenConnectionAsync(cancellationToken);
    }
}

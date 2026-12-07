using Dapper;
using Microsoft.Data.Sqlite;

namespace ScrapePipeline.Storage;

/// <summary>
/// One SQLite file, one open connection, WAL on.
/// <para>
/// The single connection is not laziness: SQLite has one writer at a time, a
/// long-lived crawl does a few pages a second, and pooling several writers against a
/// file in a container volume buys SQLITE_BUSY errors and nothing else. WAL is what
/// actually matters — it is the difference between "the export query blocks the crawl"
/// and "the export query runs while the crawl runs".
/// </para>
/// </summary>
public sealed class SqliteDatabase : IAsyncDisposable
{
    private readonly SqliteConnection _connection;

    public SqliteDatabase(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            ForeignKeys = true,
        };

        _connection = new SqliteConnection(builder.ToString());
    }

    public SqliteConnection Connection => _connection;

    public async Task InitAsync(CancellationToken ct = default)
    {
        await _connection.OpenAsync(ct);

        // Pragmas are per-connection, which is another reason one connection is the
        // honest design here: set once, true for the run.
        await ExecuteAsync("PRAGMA journal_mode=WAL", ct);
        await ExecuteAsync("PRAGMA synchronous=NORMAL", ct);
        await ExecuteAsync("PRAGMA busy_timeout=5000", ct);
        await ExecuteAsync("PRAGMA foreign_keys=ON", ct);

        await ExecuteAsync(Schema.Ddl, ct);
    }

    public Task<int> ExecuteAsync(string sql, object? parameters = null, CancellationToken ct = default) =>
        _connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));

    /// <summary>The counters a run prints at the end, read back from the file rather than held in memory.</summary>
    public async Task<Dictionary<string, int>> TallyAsync(CancellationToken ct = default)
    {
        var rows = await _connection.QueryAsync<TallyRow>(
            new CommandDefinition(Schema.TallySql, cancellationToken: ct));

        var tally = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
            tally[row.Name] = row.Count;

        return tally;
    }

    public async ValueTask DisposeAsync() => await _connection.DisposeAsync();

    private sealed class TallyRow
    {
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
    }
}

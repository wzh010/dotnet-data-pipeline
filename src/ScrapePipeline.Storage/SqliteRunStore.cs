using Dapper;
using ScrapePipeline.Core;

namespace ScrapePipeline.Storage;

/// <summary>
/// The run ledger: one row opened when a crawl starts and closed when it ends.
/// Opening the row first is the point — a run that was killed halfway is exactly the
/// row you want to find, and it can only be found if it exists with a null
/// <c>finished_at</c>.
/// </summary>
public sealed class SqliteRunStore
{
    private readonly SqliteDatabase _db;

    public SqliteRunStore(SqliteDatabase db) => _db = db;

    public async Task<long> OpenAsync(string profile, DateTimeOffset startedAt, CancellationToken ct = default)
    {
        var id = await _db.Connection.ExecuteScalarAsync<long>(new CommandDefinition(
            "INSERT INTO run (profile, started_at) VALUES ($profile, $started); SELECT last_insert_rowid();",
            new { profile, started = Schema.Timestamp(startedAt) },
            cancellationToken: ct));

        return id;
    }

    public Task CloseAsync(long runId, RunReport report, CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            UPDATE run
               SET finished_at = $finished,
                   pages_fetched = $pages,
                   items_stored = $stored,
                   items_changed = $changed,
                   requests_sent = $requests,
                   retries = $retries,
                   blocked = $blocked,
                   failed = $failed,
                   completed = $completed
             WHERE id = $id
            """,
            new
            {
                id = runId,
                finished = Schema.Timestamp(report.FinishedAt),
                pages = report.PagesFetched,
                stored = report.ItemsStored,
                changed = report.ItemsChanged,
                requests = report.RequestsSent,
                retries = report.Retries,
                blocked = report.BlockedByRobots,
                failed = report.Failed,
                completed = report.Completed ? 1 : 0,
            },
            cancellationToken: ct));

    /// <summary>The last few runs, newest first: the question "did tonight's job finish?" answered without opening a database tool.</summary>
    public async Task<IReadOnlyList<RunSummary>> RecentAsync(int take = 10, CancellationToken ct = default)
    {
        var rows = await _db.Connection.QueryAsync<RunRow>(new CommandDefinition("""
            SELECT id AS Id,
                   profile AS Profile,
                   started_at AS StartedAt,
                   finished_at AS FinishedAt,
                   pages_fetched AS PagesFetched,
                   items_stored AS ItemsStored,
                   items_changed AS ItemsChanged,
                   requests_sent AS RequestsSent,
                   retries AS Retries,
                   blocked AS Blocked,
                   failed AS Failed,
                   completed AS Completed
              FROM run
             ORDER BY id DESC
             LIMIT $take
            """,
            new { take },
            cancellationToken: ct));

        return rows.Select(r => r.ToSummary()).ToList();
    }

    public sealed record RunSummary(
        long Id,
        string Profile,
        string StartedAt,
        string? FinishedAt,
        int Pages,
        int Stored,
        int Changed,
        int Requests,
        int Retries,
        int Blocked,
        int Failed,
        bool Completed);

    private sealed class RunRow
    {
        public long Id { get; set; }
        public string Profile { get; set; } = string.Empty;
        public string StartedAt { get; set; } = string.Empty;
        public string? FinishedAt { get; set; }
        public int PagesFetched { get; set; }
        public int ItemsStored { get; set; }
        public int ItemsChanged { get; set; }
        public int RequestsSent { get; set; }
        public int Retries { get; set; }
        public int Blocked { get; set; }
        public int Failed { get; set; }
        public int Completed { get; set; }

        public RunSummary ToSummary() =>
            new(Id, Profile, StartedAt, FinishedAt, PagesFetched, ItemsStored, ItemsChanged,
                RequestsSent, Retries, Blocked, Failed, Completed != 0);
    }
}

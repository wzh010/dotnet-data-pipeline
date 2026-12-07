using Dapper;
using ScrapePipeline.Core;

namespace ScrapePipeline.Storage;

/// <summary>
/// One row per URL the engine decided anything about — including the decisions that
/// sent no request. That last part is the reason this table exists separately from
/// <c>url</c>: the frontier holds one row per URL, and the interesting history is the
/// attempts, which are many.
/// </summary>
public sealed class SqlitePageLog : IPageLog
{
    private readonly SqliteDatabase _db;

    public SqlitePageLog(SqliteDatabase db) => _db = db;

    public Task RecordAsync(PageLogEntry entry, CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO fetch_log (url, depth, state, outcome, status_code, attempt,
                                   items_found, elapsed_ms, content_hash, note, at)
            VALUES ($url, $depth, $state, $outcome, $status, $attempt,
                    $items, $elapsed, $hash, $note, $at)
            """,
            new
            {
                url = entry.Url.AbsoluteUri,
                depth = entry.Depth,
                state = States.Name(entry.State),
                outcome = entry.Outcome.ToString().ToLowerInvariant(),
                status = entry.StatusCode == 0 ? null : (int?)entry.StatusCode,
                attempt = entry.Attempt,
                items = entry.ItemsFound,
                elapsed = (long)Math.Round(entry.Elapsed.TotalMilliseconds),
                hash = entry.ContentHash,
                note = entry.Note,
                at = Schema.Timestamp(entry.At),
            },
            cancellationToken: ct));

    /// <summary>
    /// The URLs that cost nothing and are the proof the polite rules ran: blocked by
    /// robots or excluded before a request. A client who believes you obeyed their
    /// robots.txt is better shown this query than told.
    /// </summary>
    public async Task<IReadOnlyList<string>> RefusedAsync(int take = 50, CancellationToken ct = default)
    {
        var rows = await _db.Connection.QueryAsync<string>(new CommandDefinition("""
            SELECT url FROM fetch_log
             WHERE outcome IN ('blockedbyrobots', 'skippedbyrules')
             ORDER BY id DESC
             LIMIT $take
            """,
            new { take },
            cancellationToken: ct));

        return rows.ToList();
    }
}

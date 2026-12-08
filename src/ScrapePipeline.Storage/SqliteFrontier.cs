using System.Globalization;
using Dapper;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Storage;

/// <summary>
/// The work queue, in the same file as the results.
/// <para>
/// Two properties here are the entire reason a crawl is resumable. First,
/// <c>dedup_key</c> is unique: a URL that has ever been seen can never be queued
/// twice, which is what stops a site with self-referential canonicals from producing
/// an infinite queue. Second, <c>DequeueAsync</c> flips the row to
/// <c>inflight</c> in the same statement that reads it, so a crash mid-page leaves a
/// row marked inflight rather than a row that was handed out twice — and
/// <see cref="RecoverInFlightAsync"/> puts those rows back when the next process opens
/// the file.
/// </para>
/// </summary>
public sealed class SqliteFrontier : IFrontier
{
    private readonly SqliteDatabase _db;
    private readonly IClock _clock;

    public SqliteFrontier(SqliteDatabase db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<bool> EnqueueAsync(Uri url, int depth, DateTimeOffset now, CancellationToken ct = default)
    {
        var affected = await _db.Connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO url (dedup_key, url, depth, state, attempt, available_at, enqueued_at, updated_at)
            VALUES ($key, $url, $depth, 'pending', 0, $now, $now, $now)
            ON CONFLICT(dedup_key) DO NOTHING
            """,
            new
            {
                key = UrlNormalizer.DedupKey(url),
                url = url.AbsoluteUri,
                depth,
                now = Schema.Timestamp(now),
            },
            cancellationToken: ct));

        return affected == 1;
    }

    public async Task<QueueEntry?> DequeueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        // UPDATE ... RETURNING instead of SELECT then UPDATE: with one reader the race
        // is theoretical, but the shape is what lets a second worker be added without
        // handing the same URL to both of them.
        var row = await _db.Connection.QueryFirstOrDefaultAsync<QueueRow>(new CommandDefinition("""
            UPDATE url
               SET state = 'inflight', updated_at = $now
             WHERE id = (
                 SELECT id FROM url
                  WHERE state = 'pending' AND available_at <= $now
                  ORDER BY available_at, depth, id
                  LIMIT 1
             )
            RETURNING id, url, depth, attempt
            """,
            new { now = Schema.Timestamp(now) },
            cancellationToken: ct));

        return row?.ToEntry();
    }

    public Task MarkSeenAsync(Uri url, int depth, CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO url (dedup_key, url, depth, state, attempt, available_at, enqueued_at, updated_at)
            VALUES ($key, $url, $depth, 'done', 0, $now, $now, $now)
            ON CONFLICT(dedup_key) DO UPDATE
               SET state = 'done',
                   updated_at = excluded.updated_at
            """,
            new
            {
                key = UrlNormalizer.DedupKey(url),
                url = url.AbsoluteUri,
                depth,
                now = Schema.Timestamp(_clock.UtcNow),
            },
            cancellationToken: ct));

    public Task PostponeAsync(long id, DateTimeOffset availableAt, int attempt, CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            UPDATE url
               SET state = 'pending',
                   available_at = $available,
                   attempt = $attempt,
                   updated_at = $now
             WHERE id = $id
            """,
            new
            {
                id,
                available = Schema.Timestamp(availableAt),
                attempt,
                now = Schema.Timestamp(_clock.UtcNow),
            },
            cancellationToken: ct));

    /// <summary>
    /// One statement, because a crash between "read the row" and "mark it taken" is how a
    /// resume refetches a page it already stored. The rows this picks up are exactly the
    /// ones no live process owns: <c>inflight</c> is only reachable by a dequeue.
    /// </summary>
    public async Task<int> RecoverInFlightAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var stamp = Schema.Timestamp(now);

        return await _db.Connection.ExecuteAsync(new CommandDefinition("""
            UPDATE url
               SET state = 'pending',
                   available_at = $now,
                   updated_at = $now
             WHERE state = 'inflight'
            """,
            new { now = stamp },
            cancellationToken: ct));
    }

    public Task MarkAsync(long id, FrontierState state, PageOutcome outcome, CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            UPDATE url
               SET state = $state,
                   outcome = $outcome,
                   updated_at = $now
             WHERE id = $id
            """,
            new
            {
                id,
                state = States.Name(state),
                outcome = outcome.ToString().ToLowerInvariant(),
                now = Schema.Timestamp(_clock.UtcNow),
            },
            cancellationToken: ct));

    public async Task<int> CountAsync(FrontierState? state = null, CancellationToken ct = default)
    {
        var sql = state is null
            ? "SELECT COUNT(*) FROM url"
            : "SELECT COUNT(*) FROM url WHERE state = $state";

        return await _db.Connection.ExecuteScalarAsync<int>(new CommandDefinition(
            sql,
            state is null ? null : new { state = States.Name(state.Value) },
            cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Uri>> PeekAsync(int take, CancellationToken ct = default)
    {
        var rows = await _db.Connection.QueryAsync<string>(new CommandDefinition("""
            SELECT url FROM url
             WHERE state = 'pending'
             ORDER BY available_at, depth, id
             LIMIT $take
            """,
            new { take },
            cancellationToken: ct));

        return rows.Select(url => new Uri(url)).ToList();
    }

    public async Task<DateTimeOffset?> NextDueAsync(CancellationToken ct = default)
    {
        // MIN over the same predicate DequeueAsync uses, so "how long do I sleep" and
        // "what is workable" can never disagree. Returned as a nullable scalar:
        // MAX/MIN of an empty set is NULL, which is the answer "queue is empty".
        var text = await _db.Connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT MIN(available_at) FROM url WHERE state = 'pending'",
            cancellationToken: ct));

        if (string.IsNullOrEmpty(text))
            return null;

        return DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var value)
            ? value.ToUniversalTime()
            : null;
    }

    private sealed class QueueRow
    {
        public long Id { get; set; }
        public string Url { get; set; } = string.Empty;
        public int Depth { get; set; }
        public int Attempt { get; set; }

        public QueueEntry ToEntry() => new(Id, new Uri(Url), Depth, Attempt);
    }
}

/// <summary>
/// Frontier states as stored. Lowercase text rather than the enum's int value: a
/// database somebody reads by hand in six months should say 'failed', not 3.
/// </summary>
public static class States
{
    public const string Pending = "pending";
    public const string InFlight = "inflight";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    public static string Name(FrontierState state) => state switch
    {
        FrontierState.Pending => Pending,
        FrontierState.InFlight => InFlight,
        FrontierState.Done => Done,
        FrontierState.Failed => Failed,
        FrontierState.Skipped => Skipped,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    public static FrontierState Parse(string name) => name switch
    {
        Pending => FrontierState.Pending,
        InFlight => FrontierState.InFlight,
        Done => FrontierState.Done,
        Failed => FrontierState.Failed,
        Skipped => FrontierState.Skipped,
        _ => throw new FormatException($"unknown frontier state \"{name}\""),
    };
}

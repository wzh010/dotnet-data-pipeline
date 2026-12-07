using System.Globalization;
using Dapper;
using ScrapePipeline.Core;

namespace ScrapePipeline.Storage;

/// <summary>
/// robots.txt in the database, not in a dictionary.
/// <para>
/// The reason is the restart: a run that crashes at page 400 and comes back should
/// not ask for the policy file again, and — the part that matters when a site owner
/// asks — the cached row with <c>stored_at</c> is the evidence that this crawler
/// asked once a day and obeyed what it was told.
/// </para>
/// </summary>
public sealed class SqliteRobotsCache : IRobotsCache
{
    private readonly SqliteDatabase _db;

    public SqliteRobotsCache(SqliteDatabase db) => _db = db;

    public async Task<RobotsCacheEntry?> LoadAsync(Uri robotsUrl, DateTimeOffset now, CancellationToken ct = default)
    {
        var row = await _db.Connection.QueryFirstOrDefaultAsync<RobotsRow>(new CommandDefinition("""
            SELECT url AS Url,
                   status_code AS StatusCode,
                   body AS Body,
                   stored_at AS StoredAt,
                   expires_at AS ExpiresAt
              FROM robots
             WHERE url = $url
            """,
            new { url = robotsUrl.AbsoluteUri },
            cancellationToken: ct));

        if (row is null)
            return null;

        var storedAt = Parse(row.StoredAt);
        var expiresAt = Parse(row.ExpiresAt);

        // A row we cannot read the date out of is treated as expired rather than
        // trusted: for robots.txt, the safe failure is to ask again.
        if (storedAt is null || expiresAt is null || expiresAt < now)
            return null;

        return new RobotsCacheEntry(row.StatusCode, row.Body, storedAt.Value, expiresAt.Value);
    }

    public Task SaveAsync(
        Uri robotsUrl,
        TransportResponse response,
        DateTimeOffset now,
        TimeSpan ttl,
        CancellationToken ct = default) =>
        _db.Connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO robots (url, status_code, body, stored_at, expires_at)
            VALUES ($url, $status, $body, $stored, $expires)
            ON CONFLICT(url) DO UPDATE
               SET status_code = excluded.status_code,
                   body = excluded.body,
                   stored_at = excluded.stored_at,
                   expires_at = excluded.expires_at
            """,
            new
            {
                url = robotsUrl.AbsoluteUri,
                status = response.StatusCode,
                // Null on purpose for a 403 or an unreadable body: the status is the
                // policy there, and storing an empty string would read as "the file
                // exists and says nothing", which is a different answer.
                body = response.Body,
                stored = Schema.Timestamp(now),
                expires = Schema.Timestamp(now + ttl),
            },
            cancellationToken: ct));

    public async Task<IReadOnlyList<(string Url, int StatusCode, string StoredAt, string ExpiresAt)>> AuditAsync(
        CancellationToken ct = default)
    {
        var rows = await _db.Connection.QueryAsync<RobotsRow>(new CommandDefinition("""
            SELECT url AS Url,
                   status_code AS StatusCode,
                   body AS Body,
                   stored_at AS StoredAt,
                   expires_at AS ExpiresAt
              FROM robots
             ORDER BY stored_at DESC
             LIMIT 200
            """,
            cancellationToken: ct));

        return rows.Select(r => (r.Url, r.StatusCode, r.StoredAt, r.ExpiresAt)).ToList();
    }

    private static DateTimeOffset? Parse(string? text) =>
        DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var value)
            ? value.ToUniversalTime()
            : null;

    private sealed class RobotsRow
    {
        public string Url { get; set; } = string.Empty;
        public int StatusCode { get; set; }
        public string? Body { get; set; }
        public string StoredAt { get; set; } = string.Empty;
        public string ExpiresAt { get; set; } = string.Empty;
    }
}

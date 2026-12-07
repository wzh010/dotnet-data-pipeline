namespace ScrapePipeline.Storage;

/// <summary>
/// The whole schema in one string, applied with <c>CREATE TABLE IF NOT EXISTS</c>.
/// Two things about it are deliberate and both come from having to answer "what
/// happened on the night it broke" afterwards:
/// <list type="bullet">
/// <item>
/// Timestamps are ISO-8601 in UTC, always with the same offset, so ordering a query
/// by the text column is ordering it by time. A crawl that stores local-time strings
/// cannot answer "what ran between 02:00 and 03:00" without knowing which machine
/// wrote each row.
/// </item>
/// <item>
/// <c>url</c> is the work queue and <c>fetch_log</c> is the history. They are not the
/// same table because a URL is attempted more than once and because the rows worth
/// reading afterwards are the ones where no request was sent at all.
/// </item>
/// </list>
/// </summary>
public static class Schema
{
    public const string Ddl = """
        CREATE TABLE IF NOT EXISTS url (
            id            INTEGER PRIMARY KEY,
            dedup_key     TEXT    NOT NULL UNIQUE,
            url           TEXT    NOT NULL,
            depth         INTEGER NOT NULL,
            state         TEXT    NOT NULL,
            outcome       TEXT,
            attempt       INTEGER NOT NULL DEFAULT 0,
            available_at  TEXT    NOT NULL,
            enqueued_at   TEXT    NOT NULL,
            updated_at    TEXT,
            status_code   INTEGER,
            content_hash  TEXT,
            items_found   INTEGER NOT NULL DEFAULT 0
        );

        CREATE INDEX IF NOT EXISTS url_due
            ON url(state, available_at, depth, id);
        CREATE INDEX IF NOT EXISTS url_state
            ON url(state, outcome);

        CREATE TABLE IF NOT EXISTS fetch_log (
            id           INTEGER PRIMARY KEY,
            url          TEXT    NOT NULL,
            depth        INTEGER NOT NULL,
            state        TEXT    NOT NULL,
            outcome      TEXT    NOT NULL,
            status_code  INTEGER,
            attempt      INTEGER NOT NULL DEFAULT 0,
            items_found  INTEGER NOT NULL DEFAULT 0,
            elapsed_ms   INTEGER NOT NULL DEFAULT 0,
            content_hash TEXT,
            note         TEXT,
            at           TEXT    NOT NULL
        );

        CREATE INDEX IF NOT EXISTS fetch_log_at
            ON fetch_log(at, outcome);

        CREATE TABLE IF NOT EXISTS item (
            id             INTEGER PRIMARY KEY,
            stable_id      TEXT    NOT NULL UNIQUE,
            source_url     TEXT    NOT NULL,
            depth          INTEGER NOT NULL,
            content_hash   TEXT    NOT NULL,
            values_json    TEXT    NOT NULL,
            first_seen_at  TEXT    NOT NULL,
            last_seen_at   TEXT    NOT NULL,
            changed_at     TEXT,
            times_seen     INTEGER NOT NULL DEFAULT 1
        );

        CREATE INDEX IF NOT EXISTS item_seen
            ON item(last_seen_at, stable_id);

        -- The reason a price column is worth having is the question "what was it
        -- last week", which the item table cannot answer on its own.
        CREATE TABLE IF NOT EXISTS item_change (
            id           INTEGER PRIMARY KEY,
            stable_id    TEXT    NOT NULL,
            values_json  TEXT    NOT NULL,
            changed_at   TEXT    NOT NULL
        );

        CREATE INDEX IF NOT EXISTS item_change_key
            ON item_change(stable_id, changed_at);

        CREATE TABLE IF NOT EXISTS robots (
            url          TEXT PRIMARY KEY,
            status_code  INTEGER NOT NULL,
            body         TEXT,
            stored_at    TEXT NOT NULL,
            expires_at   TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS run (
            id             INTEGER PRIMARY KEY,
            profile        TEXT NOT NULL,
            started_at     TEXT NOT NULL,
            finished_at    TEXT,
            pages_fetched  INTEGER NOT NULL DEFAULT 0,
            items_stored   INTEGER NOT NULL DEFAULT 0,
            items_changed  INTEGER NOT NULL DEFAULT 0,
            requests_sent  INTEGER NOT NULL DEFAULT 0,
            retries        INTEGER NOT NULL DEFAULT 0,
            blocked        INTEGER NOT NULL DEFAULT 0,
            failed         INTEGER NOT NULL DEFAULT 0,
            completed      INTEGER NOT NULL DEFAULT 0
        );
        """;

    /// <summary>Outcome counts for the summary line; the numbers a client asks for first.</summary>
    public const string TallySql = """
        SELECT outcome AS Name, COUNT(*) AS Count
          FROM fetch_log
         GROUP BY outcome
         ORDER BY COUNT(*) DESC
        """;

    /// <summary>
    /// UTC ISO-8601 with a fixed offset. <c>"o"</c> on a UTC DateTimeOffset always
    /// ends in <c>+00:00</c>, so every stored value has the same shape and text
    /// order equals time order.
    /// </summary>
    public static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O");
}

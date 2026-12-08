using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using ScrapePipeline.Core;
using ScrapePipeline.Storage;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// The persistence layer against a real SQLite file, because the claims that matter here
/// are the ones an in-memory fake cannot make: that a queue survives a killed process,
/// that a price change is one row plus one history line, and that the CSV a client opens
/// cannot run a formula.
/// </summary>
public class StorageTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private static string NewPath(string extension) =>
        Path.Combine(Path.GetTempPath(), $"scrapepipeline-{Guid.NewGuid():N}{extension}");

    private static async Task WithDbAsync(Func<SqliteDatabase, Task> body)
    {
        var path = NewPath(".db");

        try
        {
            await using (var db = new SqliteDatabase(path))
            {
                await db.InitAsync();
                await body(db);
            }
        }
        finally
        {
            // Draining here rather than on the success path: a failed assertion leaves the
            // connection closed but pooled, and deleting the file would then throw an
            // IOException that replaces the assertion the operator needs to see.
            DrainPools();
            DeleteDb(path);
        }
    }

    /// <summary>
    /// Microsoft.Data.Sqlite keeps pooled handles on the file, and a temp database still
    /// held by the pool is a leaked file nobody can explain later.
    /// </summary>
    private static void DrainPools() => SqliteConnection.ClearAllPools();

    private static void DeleteDb(string path)
    {
        // WAL leaves sidecars behind, and Windows can hold the main file for a moment
        // after the last handle closes.
        foreach (var suffix in new[] { "-wal", "-shm", "-journal", "" })
            File.Delete(path + suffix);
    }

    private static ExtractedItem Book(string title, string? price, string url = "https://shop.example/book")
    {
        var values = new[]
        {
            new ExtractedValue("title", title, title),
            new ExtractedValue("price", price, price is null ? null : $"£{price}"),
        };

        return new ExtractedItem(
            Hashing.StableId(title, url),
            new Uri(url),
            1,
            values,
            Hashing.ContentHash(values),
            Now);
    }

    private static async Task<List<ExportRow>> ReadAllAsync(SqliteItemStore store)
    {
        var rows = new List<ExportRow>();
        await foreach (var row in store.ReadAllAsync())
            rows.Add(row);

        return rows;
    }

    [Fact]
    public async Task Three_spellings_of_one_url_are_one_row_in_the_queue() =>
        await WithDbAsync(async db =>
        {
            var frontier = new SqliteFrontier(db, new FixedClock(Now));

            Assert.True(await frontier.EnqueueAsync("https://shop.example/book".U(), 0, Now));
            Assert.False(await frontier.EnqueueAsync("https://shop.example/book#reviews".U(), 0, Now));
            Assert.False(await frontier.EnqueueAsync("https://shop.example/catalogue/../book".U(), 0, Now));
            Assert.Equal(1, await frontier.CountAsync());
        });

    [Fact]
    public async Task A_dequeued_url_is_not_handed_out_again_while_it_is_in_flight() =>
        await WithDbAsync(async db =>
        {
            var frontier = new SqliteFrontier(db, new FixedClock(Now));
            await frontier.EnqueueAsync("https://shop.example/a".U(), 0, Now);

            Assert.NotNull(await frontier.DequeueAsync(Now));
            Assert.Null(await frontier.DequeueAsync(Now));
            Assert.Equal(0, await frontier.CountAsync(FrontierState.Pending));
            Assert.Equal(1, await frontier.CountAsync(FrontierState.InFlight));
        });

    [Fact]
    public async Task The_queue_is_ordered_by_due_time_then_depth_and_a_postponed_url_waits() =>
        await WithDbAsync(async db =>
        {
            var frontier = new SqliteFrontier(db, new FixedClock(Now));
            await frontier.EnqueueAsync("https://shop.example/deep".U(), 2, Now);
            await frontier.EnqueueAsync("https://shop.example/shallow".U(), 0, Now);

            Assert.Equal("https://shop.example/shallow", (await frontier.DequeueAsync(Now))!.Value.Url.AbsoluteUri);

            var row = await frontier.DequeueAsync(Now);
            await frontier.PostponeAsync(row!.Value.Id, Now + TimeSpan.FromSeconds(30), attempt: 1);

            // Nothing is due, and the loop is told how long to sleep instead of polling.
            Assert.Null(await frontier.DequeueAsync(Now));
            Assert.Equal(Now + TimeSpan.FromSeconds(30), await frontier.NextDueAsync());
            Assert.NotNull(await frontier.DequeueAsync(Now + TimeSpan.FromSeconds(31)));
        });

    [Fact]
    public async Task A_run_killed_mid_page_resumes_the_queued_work_and_recovers_the_stranded_row()
    {
        var path = NewPath(".db");

        try
        {
            await using (var db = new SqliteDatabase(path))
            {
                await db.InitAsync();
                var frontier = new SqliteFrontier(db, new FixedClock(Now));

                await frontier.EnqueueAsync("https://shop.example/finished".U(), 0, Now);
                await frontier.EnqueueAsync("https://shop.example/died-here".U(), 0, Now);
                await frontier.EnqueueAsync("https://shop.example/never-started".U(), 0, Now);

                var first = await frontier.DequeueAsync(Now);
                await frontier.MarkAsync(first!.Value.Id, FrontierState.Done, PageOutcome.Stored);

                // Dequeued, then the process stops. This row is the whole argument for
                // persisting a queue: unrecovered, the URL is lost with no error logged.
                await frontier.DequeueAsync(Now);
            }

            DrainPools();

            await using (var reopened = new SqliteDatabase(path))
            {
                await reopened.InitAsync();
                var frontier = new SqliteFrontier(reopened, new FixedClock(Now));

                Assert.Equal(1, await frontier.CountAsync(FrontierState.Done));
                Assert.Equal(1, await frontier.CountAsync(FrontierState.InFlight));
                Assert.Equal(1, await frontier.CountAsync(FrontierState.Pending));

                Assert.Equal(1, await frontier.RecoverInFlightAsync(Now));
                Assert.Equal(0, await frontier.CountAsync(FrontierState.InFlight));
                Assert.Equal(0, await frontier.RecoverInFlightAsync(Now));

                var due = new List<string>();
                while (await frontier.DequeueAsync(Now) is { } entry)
                    due.Add(entry.Url.AbsoluteUri);

                Assert.Equal(
                    new[] { "https://shop.example/died-here", "https://shop.example/never-started" }, due);
                Assert.Equal(2, await frontier.CountAsync(FrontierState.InFlight));
            }
        }
        finally
        {
            DrainPools();
            DeleteDb(path);
        }
    }

    [Fact]
    public async Task A_redirect_target_marked_seen_can_never_be_queued_again() =>
        await WithDbAsync(async db =>
        {
            var frontier = new SqliteFrontier(db, new FixedClock(Now));
            var moved = "https://shop.example/catalogue/book".U();

            await frontier.MarkSeenAsync(moved, depth: 1);

            Assert.False(await frontier.EnqueueAsync(moved, 1, Now));
            Assert.Null(await frontier.DequeueAsync(Now));
            Assert.Equal(1, await frontier.CountAsync(FrontierState.Done));
        });

    [Fact]
    public async Task A_row_is_new_once_and_a_price_move_leaves_history() =>
        await WithDbAsync(async db =>
        {
            var store = new SqliteItemStore(db);

            var first = await store.UpsertAsync(Book("Dune", "9.99"));
            Assert.True(first.IsNew);
            Assert.False(first.Changed);

            var repeat = await store.UpsertAsync(Book("Dune", "9.99"));
            Assert.False(repeat.IsNew);
            Assert.False(repeat.Changed);

            var cheaper = await store.UpsertAsync(Book("Dune", "7.50"));
            Assert.False(cheaper.IsNew);
            Assert.True(cheaper.Changed);

            // One row for one book across three sightings; the alternative is a table that
            // grows forever and answers nothing.
            Assert.Equal(1, await store.CountAsync());

            var stored = Assert.Single(await ReadAllAsync(store));
            Assert.Equal(3, stored.TimesSeen);
            Assert.Equal(Now.ToString("O"), stored.FirstSeenAt);
            Assert.Equal(Now.ToString("O"), stored.ChangedAt);
            Assert.Equal("https://shop.example/book", stored.SourceUrl);

            // The superseded value lands in the history table and the current one stays on
            // the item row: that split is what makes "what did this cost last week" a query.
            var history = await db.Connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM item_change WHERE stable_id = $id", new { id = stored.StableId });
            var superseded = await db.Connection.QueryFirstOrDefaultAsync<string>(
                "SELECT values_json FROM item_change WHERE stable_id = $id", new { id = stored.StableId });

            Assert.Equal(1, history);
            Assert.Contains("9.99", superseded, StringComparison.Ordinal);
            Assert.DoesNotContain("7.50", superseded, StringComparison.Ordinal);
            Assert.Contains("7.50", stored.ValuesJson, StringComparison.Ordinal);
        });

    [Fact]
    public async Task A_book_that_moved_url_keeps_its_row() =>
        await WithDbAsync(async db =>
        {
            var store = new SqliteItemStore(db);

            await store.UpsertAsync(Book("Dune", "9.99", "https://shop.example/old-path"));
            var moved = await store.UpsertAsync(Book("Dune", "9.99", "https://shop.example/new-path"));

            Assert.False(moved.IsNew);
            Assert.False(moved.Changed);
            Assert.Equal(1, await store.CountAsync());

            // One row, and it points at where the book is now: keeping the row while
            // leaving the old address behind is how a crawl reports a URL that 404s.
            Assert.Equal("https://shop.example/new-path", Assert.Single(await ReadAllAsync(store)).SourceUrl);
        });

    [Fact]
    public async Task A_field_that_appears_is_a_change_not_a_new_row() =>
        await WithDbAsync(async db =>
        {
            var store = new SqliteItemStore(db);

            await store.UpsertAsync(Book("Dune", null));
            Assert.True((await store.UpsertAsync(Book("Dune", "0.00"))).Changed);
            Assert.Equal(1, await store.CountAsync());
        });

    [Fact]
    public async Task The_csv_header_keeps_the_recipe_s_field_order() =>
        await WithDbAsync(async db =>
        {
            var store = new SqliteItemStore(db);
            await store.UpsertAsync(Book("Dune", "9.99"));

            Assert.Equal(new[] { "title", "price" }, await store.FieldNamesAsync());
        });

    [Fact]
    public async Task An_exported_csv_cannot_hold_a_formula_and_opens_correctly_in_excel()
    {
        var dbPath = NewPath(".db");
        var csvPath = NewPath(".csv");

        try
        {
            await using (var db = new SqliteDatabase(dbPath))
            {
                await db.InitAsync();
                var store = new SqliteItemStore(db);

                await store.UpsertAsync(Book("=HYPERLINK(\"http://evil\",\"click\")", "9.99"));
                await store.UpsertAsync(Book("line\r\nbreak", "9.99"));
                await store.UpsertAsync(Book("12,34 \"quoted\"", null));

                Assert.Equal(3, await Exporters.WriteCsvAsync(csvPath, store));
            }

            var bytes = await File.ReadAllBytesAsync(csvPath);

            // The BOM is what stops Excel rendering "£9.99" as "Â£9.99".
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);

            var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

            Assert.Equal(4, lines.Length);
            Assert.Equal("title,price,_source_url,_depth,_first_seen_utc,_last_seen_utc,_changed_utc,_times_seen", lines[0]);

            // A leading = is a formula to Excel, so a product name of =HYPERLINK(...)
            // becomes a click-away the moment the client opens the file.
            Assert.Contains("\"'=HYPERLINK(\"\"http://evil\"\",\"\"click\"\")\"", lines[1], StringComparison.Ordinal);

            // RFC 4180: the newline inside a title belongs to one cell, so it survives
            // quoted rather than inventing a fourth row.
            Assert.Contains("\"line\nbreak\",9.99,", text, StringComparison.Ordinal);
            Assert.Contains("\"12,34 \"\"quoted\"\"\",", text, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(csvPath))
                File.Delete(csvPath);

            DrainPools();
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task An_exported_json_object_leaves_a_blank_value_out_rather_than_nulling_it()
    {
        var dbPath = NewPath(".db");
        var jsonPath = NewPath(".json");

        try
        {
            await using (var db = new SqliteDatabase(dbPath))
            {
                await db.InitAsync();
                var store = new SqliteItemStore(db);
                await store.UpsertAsync(Book("Dune", null));

                Assert.Equal(1, await Exporters.WriteJsonAsync(jsonPath, store));
            }

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
            var record = Assert.Single(doc.RootElement.EnumerateArray());

            Assert.Equal("Dune", record.GetProperty("title").GetString());
            Assert.Equal("1", record.GetProperty("_times_seen").GetString());
            Assert.False(record.TryGetProperty("price", out _));
            Assert.False(record.TryGetProperty("_changed_utc", out _));
        }
        finally
        {
            if (File.Exists(jsonPath))
                File.Delete(jsonPath);

            DrainPools();
            DeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task Robots_txt_is_re_read_only_after_its_ttl_and_the_answer_is_auditable() =>
        await WithDbAsync(async db =>
        {
            var cache = new SqliteRobotsCache(db);
            var url = "https://shop.example/robots.txt".U();
            const string body = "User-agent: *\nDisallow: /admin";

            await cache.SaveAsync(url, Responses.Html(body), Now, TimeSpan.FromHours(24));

            var fresh = await cache.LoadAsync(url, Now + TimeSpan.FromHours(23));
            Assert.NotNull(fresh);
            Assert.Equal(200, fresh!.Value.StatusCode);
            Assert.Equal(body, fresh.Value.Body);
            Assert.Equal(Now, fresh.Value.StoredAt);

            Assert.Null(await cache.LoadAsync(url, Now + TimeSpan.FromHours(25)));

            var audit = await cache.AuditAsync();
            var row = Assert.Single(audit);
            Assert.Equal(url.AbsoluteUri, row.Url);
            Assert.Equal(Now.ToString("O"), row.StoredAt);
            Assert.Equal((Now + TimeSpan.FromHours(24)).ToString("O"), row.ExpiresAt);

            await cache.SaveAsync(
                "https://other.example/robots.txt".U(), Responses.Status(403), Now + TimeSpan.FromHours(2), TimeSpan.FromMinutes(5));

            // Newest first: the question a site owner asks is when we last looked.
            var second = await cache.AuditAsync();
            Assert.Equal(2, second.Count);
            Assert.Equal("https://other.example/robots.txt", second[0].Url);
            Assert.Equal(1, second.Count(r => r.Url == url.AbsoluteUri));
        });

    [Fact]
    public async Task A_refused_robots_txt_keeps_a_null_body_so_it_is_not_read_as_an_empty_file() =>
        await WithDbAsync(async db =>
        {
            var cache = new SqliteRobotsCache(db);
            var url = "https://shop.example/robots.txt".U();

            await cache.SaveAsync(url, Responses.Status(403), Now, TimeSpan.FromHours(24));
            var entry = await cache.LoadAsync(url, Now);

            Assert.Equal(403, entry!.Value.StatusCode);
            Assert.Null(entry.Value.Body);
        });

    [Fact]
    public async Task The_page_log_holds_the_pages_that_never_cost_a_request() =>
        await WithDbAsync(async db =>
        {
            var log = new SqlitePageLog(db);

            await log.RecordAsync(new PageLogEntry(
                "https://shop.example/admin".U(), 1, FrontierState.Skipped, PageOutcome.BlockedByRobots,
                StatusCode: 0, Attempt: 0, ItemsFound: 0, TimeSpan.Zero, null, "robots.txt disallows /admin", Now));

            await log.RecordAsync(new PageLogEntry(
                "https://shop.example/book".U(), 0, FrontierState.Done, PageOutcome.Stored,
                StatusCode: 200, Attempt: 0, ItemsFound: 3, TimeSpan.FromMilliseconds(120), "abc123", "+2 links", Now));

            // The blocked row is the evidence the rule ran before a request was spent, and
            // a status code of 0 means "never asked", not "asked and got 0".
            Assert.Equal(new[] { "https://shop.example/admin" }, await log.RefusedAsync());

            // The fetched page is in the same table: one row per URL the engine made a
            // decision about, whether or not a request left the machine.
            var logged = await db.Connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM fetch_log");
            Assert.Equal(2, logged);

            // A refusal never had a status. Storing 0 would read as a response code from a
            // broken server; NULL is the honest answer, and it is why the column is nullable.
            var refusedStatus = await db.Connection.ExecuteScalarAsync<int?>(
                "SELECT status_code FROM fetch_log WHERE outcome = 'blockedbyrobots'");
            Assert.Null(refusedStatus);

            var tally = await db.TallyAsync();
            Assert.Equal(2, tally.Count);
            Assert.Equal(1, tally["blockedbyrobots"]);
            Assert.Equal(1, tally["stored"]);
        });

    [Fact]
    public async Task A_finished_run_closes_its_ledger_row_and_a_killed_one_does_not() =>
        await WithDbAsync(async db =>
        {
            var runs = new SqliteRunStore(db);

            var closed = await runs.OpenAsync("books.toscrape.com", Now);
            await runs.CloseAsync(closed, new RunReport
            {
                StartedAt = Now,
                FinishedAt = Now + TimeSpan.FromMinutes(9),
                PagesFetched = 41,
                ItemsStored = 120,
                ItemsChanged = 7,
                RequestsSent = 44,
                Retries = 2,
                BlockedByRobots = 3,
                Failed = 1,
                Completed = true,
                StopReason = "drained",
            });

            var interrupted = await runs.OpenAsync("quotes.toscrape.com", Now + TimeSpan.FromHours(3));
            var recent = await runs.RecentAsync();

            // Opening the row before the work starts is the point: the run that was killed
            // halfway is the one you want to be able to find.
            var killRow = recent[0];
            Assert.Equal("quotes.toscrape.com", killRow.Profile);
            Assert.Null(killRow.FinishedAt);
            Assert.False(killRow.Completed);
            Assert.Equal(interrupted, killRow.Id);

            var done = recent[1];
            Assert.Equal(closed, done.Id);
            Assert.Equal("books.toscrape.com", done.Profile);
            Assert.Equal(41, done.Pages);
            Assert.Equal(120, done.Stored);
            Assert.Equal(7, done.Changed);
            Assert.Equal(3, done.Blocked);
            Assert.True(done.Completed);
            Assert.Equal(Now.ToString("O"), done.StartedAt);
        });
}

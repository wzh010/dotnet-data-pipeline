using ScrapePipeline.Core;
using ScrapePipeline.Core.Engine;
using ScrapePipeline.Core.Politeness;
using ScrapePipeline.Core.Retry;
using ScrapePipeline.Core.Robots;
using ScrapePipeline.Core.Urls;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// The crawl loop, tested against fakes. Every fact here is a claim the README makes,
/// asserted without a socket: what gets refused, what gets retried, how long the wait
/// actually was, and what the queue looks like when a run stops early.
/// </summary>
public class EnginePolicyTests
{
    private const string Site = "https://shop.example/";
    private const string Other = "https://other.example/";

    /// <summary>
    /// A whole pipeline with the sharp edges replaced. The injected delay advances the
    /// same clock the engine reads, so a politely scheduled twelve-second wait is a
    /// number in an assertion rather than a twelve-second test.
    /// </summary>
    private sealed class Harness
    {
        public readonly FixedClock Clock = new();
        public readonly FakeTransport Transport = new();
        public readonly InMemoryItems Items = new();
        public readonly RecordingPageLog Log = new();
        public readonly CollectingObserver Observer = new();
        public InMemoryFrontier Frontier = new();
        public FollowRules Rules = new() { MaxDepth = 2, SameOriginOnly = true };
        public IRobotsPolicySource Robots = new AlwaysAllows();
        public StubExtractor Extractor = new();
        public EngineOptions Options = new()
        {
            MaxPages = 100,
            MaxRequests = 100,
            MaxRuntime = TimeSpan.FromMinutes(30),
            MaxQueuedUrls = 1_000,
            MaxRetryDelay = TimeSpan.FromSeconds(30),
        };

        // Spacing is the subject of two tests; elsewhere it must not interfere.
        public PolitenessRules GateRules = new()
        {
            RequestsPerSecond = 1_000,
            MinInterval = TimeSpan.Zero,
            BurstCapacity = 1_000,
        };

        public CrawlerEngine Build(int maxAttempts = 3)
        {
            Frontier = new InMemoryFrontier();

            return new CrawlerEngine(new CrawlerSetup(
                Frontier, Items, Transport, Robots, Extractor,
                new PolitenessGate(GateRules, Clock),
                new BackoffPolicy(maxAttempts, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20)),
                Rules, Clock)
            {
                Options = Options,
                Log = Log,
                Observer = Observer,
                Delay = (wait, _) =>
                {
                    Clock.Advance(wait);
                    return Task.CompletedTask;
                },
            });
        }

        /// <summary>The next scheduled run: same stores and transport, empty queue.</summary>
        public CrawlerEngine Rebuild() => Build();
    }

    private static readonly DateTimeOffset StartTime = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Robots_disallow_means_the_url_is_never_sent_to_the_transport()
    {
        var h = new Harness { Robots = new BlockPath("/secret") };
        h.Transport.RespondHtml(Site + "secret/a.html", "<html>a</html>");
        h.Transport.RespondHtml(Site + "public/a.html", "<html>a</html>");

        var engine = h.Build();
        await engine.SeedAsync([new Uri(Site + "secret/a.html"), new Uri(Site + "public/a.html")]);
        var report = await engine.RunAsync();

        Assert.DoesNotContain(h.Transport.PageRequests, r => r.AbsolutePath.StartsWith("/secret", StringComparison.Ordinal));
        Assert.Contains(h.Transport.PageRequests, r => r.AbsolutePath == "/public/a.html");
        Assert.Equal(1, report.BlockedByRobots);
        Assert.Equal(FrontierState.Skipped.ToString().ToLowerInvariant(), h.Frontier.Rows[0].State);
    }

    [Fact]
    public async Task A_seed_that_breaks_the_follow_rules_is_skipped_without_a_request()
    {
        var h = new Harness
        {
            Rules = new FollowRules { MaxDepth = 2, AllowPathPrefixes = ["/catalogue"] },
        };

        var engine = h.Build();
        await engine.SeedAsync([new Uri(Site + "admin/dashboard")]);
        var report = await engine.RunAsync();

        Assert.Empty(h.Transport.PageRequests);
        Assert.Equal(1, report.SkippedByRules);
        Assert.Equal(PageOutcome.SkippedByRules, Assert.Single(h.Log.Entries).Outcome);
    }

    [Fact]
    public async Task A_429_honours_the_server_hint_and_the_attempt_number_moves()
    {
        var url = Site + "slow.html";
        var h = new Harness();
        h.Transport.RespondSequence(url,
            Responses.WithHeader(HttpHeaderNames.RetryAfter, "5", 429),
            Responses.Html("<html>ok</html>"));

        var engine = h.Build();
        await engine.SeedAsync([new Uri(url)]);
        var report = await engine.RunAsync();

        Assert.Equal(1, report.Retries);
        Assert.Equal(1, report.PagesFetched);
        Assert.Equal(2, h.Transport.PageRequests.Count);

        // The log records the attempt that had just happened, so the retry row proves the
        // queue moved forward rather than looping on attempt 0 forever.
        Assert.Equal(0, h.Log.Entries[0].Attempt);
        Assert.Equal(1, h.Log.Entries[1].Attempt);

        // The wait was the server's five seconds, not our one-second first backoff.
        Assert.Equal(TimeSpan.FromSeconds(5), h.Log.Entries[1].At - h.Log.Entries[0].At);
    }

    [Fact]
    public async Task Without_a_hint_the_gap_between_attempts_is_the_backoff_schedule()
    {
        var url = Site + "flaky.html";
        var h = new Harness();
        h.Transport.RespondSequence(url,
            Responses.Status(500),
            Responses.Status(500),
            Responses.Html("<html>ok</html>"));

        var engine = h.Build();
        await engine.SeedAsync([new Uri(url)]);
        await engine.RunAsync();

        var first = h.Log.Entries[1].At - h.Log.Entries[0].At;
        var second = h.Log.Entries[2].At - h.Log.Entries[1].At;

        // Base 1s doubling, ±25% deterministic jitter. Asserting the band rather than a
        // constant keeps the schedule pinned without freezing the jitter that exists to
        // stop two workers from retrying in lockstep.
        Assert.InRange(first.TotalSeconds, 0.75, 1.25);
        Assert.InRange(second.TotalSeconds, 1.5, 2.5);
        Assert.True(second > first);
    }

    [Fact]
    public async Task Exhausted_attempts_leave_one_failed_row_not_three()
    {
        var url = Site + "broken.html";
        var h = new Harness();
        h.Transport.Respond(url, Responses.Status(503));

        var engine = h.Build(maxAttempts: 3);
        await engine.SeedAsync([new Uri(url)]);
        var report = await engine.RunAsync();

        Assert.Equal(3, h.Transport.PageRequests.Count);
        Assert.Equal(1, report.Failed);
        Assert.Single(h.Frontier.Rows);
        Assert.Contains(h.Frontier.Rows, r => r.State == "failed");
    }

    [Fact]
    public async Task A_url_the_queue_already_knows_is_never_fetched_twice()
    {
        var a = Site + "a.html";
        var b = Site + "b.html";
        var h = new Harness();

        // a links to b and back to itself, which is the shape of every real nav bar.
        h.Extractor = new StubExtractor(page => page.Url.AbsoluteUri == a
            ? new ExtractResult([], [new DiscoveredLink(new Uri(b), 1), new DiscoveredLink(new Uri(a), 1)])
            : new ExtractResult([], []));

        h.Transport.RespondHtml(a, "<html>a</html>");
        h.Transport.RespondHtml(b, "<html>b</html>");

        var engine = h.Build();
        await engine.SeedAsync([new Uri(a)]);
        await engine.RunAsync();

        Assert.Equal(new[] { new Uri(a), new Uri(b) }, h.Transport.PageRequests);
        Assert.Equal(2, h.Frontier.SeenUrls);
    }

    [Fact]
    public async Task The_page_budget_stops_the_loop_before_the_next_fetch()
    {
        var h = new Harness
        {
            Options = new EngineOptions { MaxPages = 2, MaxRequests = 100, MaxRuntime = TimeSpan.FromMinutes(30) },
        };

        for (var i = 0; i < 6; i++)
            h.Transport.RespondHtml($"{Site}p{i}.html", $"<html>{i}</html>");

        var next = 1;
        h.Extractor = new StubExtractor(_ => new ExtractResult([], [new DiscoveredLink(new Uri($"{Site}p{next++}.html"), 1)]));

        var engine = h.Build();
        await engine.SeedAsync([new Uri(Site + "p0.html")]);
        var report = await engine.RunAsync();

        Assert.Equal(2, report.PagesFetched);
        Assert.Equal(2, h.Transport.PageRequests.Count);
        Assert.Equal("page budget", report.StopReason);

        // Hitting a budget is a finished job, not a failed one; the rest is still queued.
        Assert.True(report.Completed);
        Assert.Contains(h.Frontier.Rows, r => r.State == "pending");
    }

    [Fact]
    public async Task A_redirect_target_is_recorded_so_it_is_not_fetched_again()
    {
        var moved = new Uri(Site + "catalogue/book/index.html");
        var h = new Harness();

        h.Transport.Respond(Site + "old.html", Responses.Html("<html>moved content</html>", 200, moved));
        h.Transport.RespondHtml(moved.AbsoluteUri, "<html>never fetched</html>");

        var engine = h.Build();
        await engine.SeedAsync([new Uri(Site + "old.html")]);
        await engine.RunAsync();

        Assert.Single(h.Transport.PageRequests);
        Assert.Contains(h.Frontier.Rows, r => r.Url.AbsoluteUri == moved.AbsoluteUri && r.State == "done");
    }

    [Fact]
    public async Task A_host_that_as_us_to_slow_down_does_not_hold_up_every_other_host()
    {
        var slow = Other + "slow.html";
        var h = new Harness();
        h.Transport.RespondSequence(slow,
            Responses.WithHeader(HttpHeaderNames.RetryAfter, "30", 429),
            Responses.Html("<html>late</html>"));
        h.Transport.RespondHtml(Site + "quick.html", "<html>fine</html>");

        var engine = h.Build();
        await engine.SeedAsync([new Uri(slow), new Uri(Site + "quick.html")]);
        var report = await engine.RunAsync();

        var quick = h.Log.Entries.Single(e => e.Url.AbsoluteUri == Site + "quick.html");

        // Thirty seconds of penalty on one origin cannot idle the other one.
        Assert.Equal(TimeSpan.Zero, quick.At - report.StartedAt);
        Assert.Equal(2, report.PagesFetched);
    }

    [Fact]
    public async Task Items_land_in_the_store_and_a_price_change_counts_as_changed_not_new()
    {
        var url = Site + "list.html";
        var h = new Harness();
        h.Transport.RespondHtml(url, "<html></html>");
        h.Extractor = new StubExtractor(_ => new ExtractResult([Row(url, "9.99")], []));

        var engine = h.Build();
        await engine.SeedAsync([new Uri(url)]);
        var first = await engine.RunAsync();

        Assert.Equal(1, first.ItemsStored);
        Assert.Equal(0, first.ItemsChanged);

        h.Extractor = new StubExtractor(_ => new ExtractResult([Row(url, "7.50")], []));
        var second = h.Rebuild();
        await second.SeedAsync([new Uri(url)]);
        var again = await second.RunAsync();

        // Same stable id, different content hash: the row is updated, not added, and the
        // report says "one thing changed" rather than "one thing found".
        Assert.Equal(0, again.ItemsStored);
        Assert.Equal(1, again.ItemsChanged);
        Assert.Single(h.Items.Rows);
        Assert.Equal(2, h.Items.Rows.Values.First().Times);
    }

    [Fact]
    public async Task An_interrupted_run_leaves_the_rest_of_the_queue_pending()
    {
        var h = new Harness();

        for (var i = 0; i < 5; i++)
            h.Transport.RespondHtml($"{Site}p{i}.html", $"<html>{i}</html>");

        using var cts = new CancellationTokenSource();
        var seen = 0;
        h.Extractor = new StubExtractor(page =>
        {
            if (++seen == 2)
                cts.Cancel();

            return new ExtractResult([], [new DiscoveredLink(new Uri($"{Site}p{seen}.html"), 1)]);
        });

        var engine = h.Build();
        await engine.SeedAsync([new Uri(Site + "p0.html")]);
        var report = await engine.RunAsync(cts.Token);

        Assert.Equal("cancelled", report.StopReason);
        Assert.False(report.Completed);
        Assert.True(report.PagesFetched < 5);
        Assert.Contains(h.Frontier.Rows, r => r.State == "pending");
    }

    [Fact]
    public async Task Every_decision_is_written_down_with_a_reason_anyone_can_read()
    {
        var h = new Harness { Robots = new BlockPath("/secret") };
        h.Transport.RespondHtml(Site + "ok.html", "<html></html>");
        h.Transport.Respond(Site + "gone.html", Responses.Status(404));
        h.Transport.RespondHtml(Site + "secret/x.html", "<html>x</html>");
        h.Transport.RespondHtml(Site + "invoice.pdf", "<html>never</html>");

        var ok = new Uri(Site + "ok.html");
        h.Extractor = new StubExtractor(page =>
            page.Url.AbsoluteUri == ok.AbsoluteUri
                ? new ExtractResult([Row(page.Url, "9.99")], [])
                : new ExtractResult([], []));

        var engine = h.Build();
        await engine.SeedAsync([
            ok, new Uri(Site + "gone.html"),
            new Uri(Site + "secret/x.html"), new Uri(Site + "invoice.pdf"),
        ]);
        var report = await engine.RunAsync();

        Assert.Equal(4, h.Log.Entries.Count);
        Assert.All(h.Log.Entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Note)));
        Assert.Equal(
            new[] { PageOutcome.Stored, PageOutcome.NotFound, PageOutcome.BlockedByRobots, PageOutcome.SkippedByRules },
            h.Log.Entries.Select(e => e.Outcome).ToArray());
        Assert.Equal(h.Log.Entries.Count, h.Observer.Pages.Count);
        Assert.Equal(1, report.Outcomes[PageOutcome.NotFound]);

        // A file extension is not a page: the loop refuses it without spending a request,
        // which is the difference between a crawl and a bill.
        Assert.DoesNotContain(h.Transport.PageRequests, r => r.AbsolutePath.EndsWith(".pdf", StringComparison.Ordinal));
    }

    private static ExtractedItem Row(Uri url, string price) => Row(url.AbsoluteUri, price);

    private static ExtractedItem Row(string url, string price)
    {
        var values = new[]
        {
            new ExtractedValue("title", "A Book", "A Book"),
            new ExtractedValue("price", price, $"£{price}"),
        };

        return new ExtractedItem(
            Hashing.StableId("A Book", url),
            new Uri(url),
            1,
            values,
            Hashing.ContentHash(values),
            StartTime);
    }
}

/// <summary>An extractor that returns exactly what the test says, so the loop is what is under test.</summary>
internal sealed class StubExtractor(Func<FetchedPage, ExtractResult>? plan = null) : IExtractor
{
    private static readonly Func<FetchedPage, ExtractResult> Nothing = _ => new ExtractResult([], []);

    public Task<ExtractResult> ExtractAsync(FetchedPage page, CancellationToken ct = default) =>
        Task.FromResult((plan ?? Nothing)(page));
}

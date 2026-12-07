using System.Diagnostics;
using ScrapePipeline.Core.Politeness;
using ScrapePipeline.Core.Retry;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Core.Engine;

/// <summary>
/// Everything the engine noticed, as far as the outside world is concerned.
/// <para>
/// It is an interface with no dependencies rather than a logger, so that the loop
/// stays in <c>Core</c> — the package-free project that can be unit-tested without a
/// socket, a database, or a logging provider. The Worker adapts this to
/// <c>ILogger</c>; the tests adapt it to a list.
/// </para>
/// </summary>
public interface ICrawlObserver
{
    void Page(PageEvent page);
    void Note(string message);
}

public readonly record struct PageEvent(
    Uri Url,
    int Depth,
    FrontierState State,
    PageOutcome Outcome,
    int StatusCode,
    int Attempt,
    int ItemsFound,
    TimeSpan Elapsed,
    string? Note);

public abstract class CrawlObserver : ICrawlObserver
{
    public static readonly ICrawlObserver Null = new NullObserver();

    public virtual void Page(PageEvent page)
    {
    }

    public virtual void Note(string message)
    {
    }

    private sealed class NullObserver : CrawlObserver
    {
    }
}

/// <summary>The engine's collaborators, in one place, because there are eight of them.</summary>
public sealed record CrawlerSetup(
    IFrontier Frontier,
    IItemStore Items,
    IHttpTransport Transport,
    IRobotsPolicySource Robots,
    IExtractor Extractor,
    PolitenessGate Gate,
    BackoffPolicy Backoff,
    FollowRules Rules,
    IClock Clock)
{
    public EngineOptions Options { get; init; } = new();

    /// <summary>
    /// How the loop waits. A test replaces it with a delay that advances its own
    /// clock, so a crawl that politely spends twenty-six minutes on a host is asserted
    /// in microseconds — and the production default is exactly Task.Delay.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } =
        static (wait, ct) => Task.Delay(wait, ct);
    public IPageLog? Log { get; init; }
    public ICrawlObserver Observer { get; init; } = CrawlObserver.Null;
}

/// <summary>
/// The crawl loop: dequeue, obey, fetch, extract, enqueue, record.
/// <para>
/// Two shapes in here are worth pointing at.
/// </para>
/// <list type="number">
/// <item>
/// Politeness is scheduling, not sleeping. When a host is not due for another 1.4
/// seconds the row is pushed back with a new <c>available_at</c> rather than the
/// thread parking. A worker with three hosts then interleaves them correctly instead
/// of blocking on whichever it dequeued first, and the wait survives a crash.
/// </item>
/// <item>
/// Nothing is decided twice. The rules are in <see cref="LinkScout"/>, the robots
/// answer is in <see cref="IRobotsPolicySource"/>, and what a status code means is in
/// <see cref="RetryDecider"/> — the loop only reads their answers and writes them
/// down. That is what makes "why was this URL skipped?" a question with one place to
/// look.
/// </item>
/// </list>
/// </summary>
public sealed class CrawlerEngine
{
    private readonly IFrontier _frontier;
    private readonly IItemStore _items;
    private readonly IHttpTransport _transport;
    private readonly IRobotsPolicySource _robots;
    private readonly IExtractor _extractor;
    private readonly PolitenessGate _gate;
    private readonly BackoffPolicy _backoff;
    private readonly FollowRules _rules;
    private readonly IClock _clock;
    private readonly EngineOptions _options;
    private readonly IPageLog? _log;
    private readonly ICrawlObserver _observer;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly List<Uri> _origins = [];

    public CrawlerEngine(CrawlerSetup setup)
    {
        _frontier = setup.Frontier;
        _items = setup.Items;
        _transport = setup.Transport;
        _robots = setup.Robots;
        _extractor = setup.Extractor;
        _gate = setup.Gate;
        _backoff = setup.Backoff;
        _rules = setup.Rules;
        _clock = setup.Clock;
        _options = setup.Options;
        _log = setup.Log;
        _observer = setup.Observer;
        _delay = setup.Delay;
    }

    /// <summary>Queue the starting points. Depth 0, due immediately, deduplicated like any other URL.</summary>
    public async Task<int> SeedAsync(IEnumerable<Uri> seeds, CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var added = 0;

        foreach (var seed in seeds)
        {
            if (!_origins.Any(o => UrlNormalizer.IsSameOrigin(o, seed, _rules.TreatWwwAsSameOrigin)))
                _origins.Add(seed);

            if (await _frontier.EnqueueAsync(seed, 0, now, ct))
                added++;
        }

        return added;
    }

    public async Task<RunReport> RunAsync(CancellationToken ct = default)
    {
        var report = new RunReport { StartedAt = _clock.UtcNow };

        if (_origins.Count == 0)
        {
            report.StopReason = "no seeds";
            report.FinishedAt = _clock.UtcNow;
            return report;
        }

        if (_options.IgnoreRobots)
            report.Notes.Add("robots.txt ignored by operator choice");

        var deadline = report.StartedAt + _options.MaxRuntime;

        while (!ct.IsCancellationRequested)
        {
            if (!WithinBudget(report))
                break;

            if (_clock.UtcNow >= deadline)
            {
                report.StopReason = "deadline";
                break;
            }

            var entry = await _frontier.DequeueAsync(_clock.UtcNow, ct);
            if (entry is null)
            {
                if (!await WaitForWorkAsync(report, deadline, ct))
                    break;

                continue;
            }

            await ProcessAsync(entry.Value, report, ct);
        }

        if (ct.IsCancellationRequested)
            report.StopReason = "cancelled";

        report.FinishedAt = _clock.UtcNow;

        // "Completed" means the run stopped because it was done with what it was
        // allowed to do, not because it ran out of time or was cancelled. A scheduler
        // should page on the second group and not the first.
        report.Completed = report.StopReason is "drained" or "page budget" or "request budget";

        foreach (var host in _gate.Hosts)
        {
            var timing = _gate.Snapshot(host);
            if (timing.BlockedUntil > report.StartedAt)
                report.Notes.Add($"host {host} still penalised until {timing.BlockedUntil:HH:mm:ss}Z");
        }

        return report;
    }

    private bool WithinBudget(RunReport report)
    {
        if (report.RequestsSent >= _options.MaxRequests)
        {
            report.StopReason = "request budget";
            return false;
        }

        if (report.PagesFetched >= _options.MaxPages)
        {
            report.StopReason = "page budget";
            return false;
        }

        return true;
    }

    /// <summary>False means there is no point looping again: nothing pending, or past the deadline.</summary>
    private async Task<bool> WaitForWorkAsync(RunReport report, DateTimeOffset deadline, CancellationToken ct)
    {
        var nextDue = await _frontier.NextDueAsync(ct);
        if (nextDue is null)
        {
            report.StopReason = "drained";
            return false;
        }

        var wait = nextDue.Value - _clock.UtcNow;
        if (wait <= TimeSpan.Zero)
            wait = TimeSpan.FromMilliseconds(25);

        if (_clock.UtcNow + wait > deadline)
        {
            report.StopReason = "deadline";
            return false;
        }

        try
        {
            await _delay(wait, ct);
        }
        catch (OperationCanceledException)
        {
            report.StopReason = "cancelled";
            return false;
        }

        return true;
    }

    private async Task ProcessAsync(QueueEntry entry, RunReport report, CancellationToken ct)
    {
        var url = entry.Url;
        var host = url.Host;

        // Seeds arrive here without having passed through LinkScout, which is why the
        // same predicate is applied to them: a config file is not a trusted source
        // about its own extensions and depth.
        if (!LinkScout.Allows(url, OriginFor(url), entry.Depth, _rules))
        {
            report.Count(PageOutcome.SkippedByRules);
            report.SkippedByRules++;
            await FinishAsync(entry, FrontierState.Skipped, PageOutcome.SkippedByRules, 0, null,
                TimeSpan.Zero, 0, "excluded by follow rules", ct);
            return;
        }

        if (!_options.IgnoreRobots)
        {
            var policy = await _robots.GetAsync(SiteOf(url), ct);
            if (!policy.CanFetch(url))
            {
                report.Count(PageOutcome.BlockedByRobots);
                report.BlockedByRobots++;
                await FinishAsync(entry, FrontierState.Skipped, PageOutcome.BlockedByRobots, 0, null,
                    TimeSpan.Zero, 0, "robots.txt disallows", ct);
                return;
            }
        }

        var wait = _gate.DelayFor(host, _clock.UtcNow);
        if (wait > TimeSpan.Zero)
        {
            // Not a failure, not an attempt: the URL simply is not due yet.
            await _frontier.PostponeAsync(entry.Id, _clock.UtcNow + wait, entry.Attempt, ct);
            return;
        }

        await FetchAndProcessAsync(entry, report, ct);
    }

    private async Task FetchAndProcessAsync(QueueEntry entry, RunReport report, CancellationToken ct)
    {
        var url = entry.Url;
        var host = url.Host;
        var started = Stopwatch.GetTimestamp();

        report.RequestsSent++;
        var response = await _transport.GetAsync(url, ct);

        // Measured from the request, not the completion: the gate is about how often
        // this host was contacted, and a page that took 12 seconds to arrive was
        // twelve seconds of pressure on it.
        _gate.RecordFetch(host, _clock.UtcNow);

        var elapsed = Stopwatch.GetElapsedTime(started);
        var hint = RetryAfter.Parse(response.Header(HttpHeaderNames.RetryAfter), _clock.UtcNow);
        var decision = RetryDecider.Decide(response, entry.Attempt, _backoff, _clock.UtcNow, hint);

        switch (decision.Choice)
        {
            case RetryChoice.Retry:
            {
                var delay = decision.Delay > _options.MaxRetryDelay ? _options.MaxRetryDelay : decision.Delay;

                if (response.StatusCode is 429 or 503)
                    _gate.Penalize(host, delay, _clock.UtcNow);

                report.Retries++;
                report.Count(decision.Outcome);
                await FinishAsync(entry, FrontierState.Pending, decision.Outcome, response.StatusCode, null,
                    elapsed, 0, decision.Reason, ct, requeue: true);
                await _frontier.PostponeAsync(entry.Id, _clock.UtcNow + delay, entry.Attempt + 1, ct);
                return;
            }
            case RetryChoice.GiveUp:
            {
                report.Failed++;
                report.Count(decision.Outcome);

                // 404 is an answer about the URL, so the row is done rather than
                // failed; "failed" should mean "we never learned anything".
                var state = decision.Outcome == PageOutcome.NotFound ? FrontierState.Done : FrontierState.Failed;
                await FinishAsync(entry, state, decision.Outcome, response.StatusCode, null,
                    elapsed, 0, decision.Reason, ct);
                return;
            }
        }

        if (decision.Outcome == PageOutcome.Redirected)
        {
            // The transport follows hops itself; a 3xx reaching here is one it could
            // not follow, which is a fact about the URL, not a retryable state.
            report.Count(PageOutcome.Redirected);
            await FinishAsync(entry, FrontierState.Done, PageOutcome.Redirected, response.StatusCode, null,
                elapsed, 0, "unfollowable redirect", ct);
            return;
        }

        await StorePageAsync(entry, report, response, elapsed, ct);
    }

    private async Task StorePageAsync(
        QueueEntry entry,
        RunReport report,
        TransportResponse response,
        TimeSpan elapsed,
        CancellationToken ct)
    {
        var body = response.Body ?? string.Empty;
        var pageUrl = response.RedirectTarget ?? entry.Url;

        if (response.RedirectTarget is { } moved)
        {
            // We already have the target's content, so the only thing left is to make
            // sure the queue never hands it back to us for a second fetch.
            await _frontier.MarkSeenAsync(moved, entry.Depth, ct);
        }

        report.PagesFetched++;

        var page = new FetchedPage(
            pageUrl,
            response.StatusCode,
            response.ContentType,
            body,
            entry.Depth,
            Hashing.Sha256Hex(body),
            _clock.UtcNow,
            elapsed);

        var result = await _extractor.ExtractAsync(page, ct);

        var stored = 0;
        foreach (var item in result.Items)
        {
            var write = await _items.UpsertAsync(item, ct);
            if (write.IsNew)
                stored++;

            if (write.Changed)
                report.ItemsChanged++;
        }

        report.ItemsStored += stored;

        var queued = await EnqueueLinksAsync(result.Links, ct);
        var outcome = result.Items.Count > 0 ? PageOutcome.Stored : PageOutcome.Empty;

        report.Count(outcome);
        await FinishAsync(entry, FrontierState.Done, outcome, response.StatusCode, page.ContentHash,
            elapsed, result.Items.Count, Describe(result, stored, queued), ct);
    }

    private async Task<int> EnqueueLinksAsync(IReadOnlyList<DiscoveredLink> links, CancellationToken ct)
    {
        if (await _frontier.CountAsync(null, ct) >= _options.MaxQueuedUrls)
            return 0;

        var now = _clock.UtcNow;
        var queued = 0;

        foreach (var link in links)
        {
            if (await _frontier.EnqueueAsync(link.Url, link.Depth, now, ct))
                queued++;
        }

        return queued;
    }

    private static string? Describe(ExtractResult result, int stored, int queued)
    {
        if (result.Diagnostic is { Length: > 0 } problem && result.Items.Count == 0)
            return $"{problem}; +{queued} links";

        return $"+{queued} links, {stored} new rows";
    }

    private async Task FinishAsync(
        QueueEntry entry,
        FrontierState state,
        PageOutcome outcome,
        int statusCode,
        string? contentHash,
        TimeSpan elapsed,
        int items,
        string? note,
        CancellationToken ct,
        bool requeue = false)
    {
        if (!requeue)
            await _frontier.MarkAsync(entry.Id, state, outcome, ct);

        if (_log is not null)
        {
            await _log.RecordAsync(new PageLogEntry(
                entry.Url, entry.Depth, state, outcome, statusCode, entry.Attempt,
                items, elapsed, contentHash, note, _clock.UtcNow), ct);
        }

        _observer.Page(new PageEvent(entry.Url, entry.Depth, state, outcome, statusCode, entry.Attempt,
            items, elapsed, note));
    }

    private Uri OriginFor(Uri url) =>
        _origins.FirstOrDefault(o => UrlNormalizer.IsSameOrigin(o, url, _rules.TreatWwwAsSameOrigin)) ?? url;

    private static Uri SiteOf(Uri url) => new($"{url.Scheme}://{url.Authority}/");
}

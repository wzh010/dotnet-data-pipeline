using ScrapePipeline.Core.Robots;

namespace ScrapePipeline.Core;

/// <summary>
/// The only network contract the engine needs. Keeping it this narrow is what
/// lets the whole crawl loop run in tests against a canned transport, with no
/// socket, no retries-through-timeouts and no rate limiter actually waiting.
/// </summary>
public interface IHttpTransport
{
    Task<TransportResponse> GetAsync(Uri url, CancellationToken ct = default);
}

/// <summary>Fetches /robots.txt for an origin. Same shape as a page fetch.</summary>
public interface IRobotsFetcher
{
    Task<TransportResponse> FetchAsync(Uri robotsUrl, CancellationToken ct = default);
}

/// <summary>
/// Answers the only question the crawl loop asks about a URL before spending a
/// request on it.
/// </summary>
public interface IRobotsPolicySource
{
    Task<RobotsRuleSet> GetAsync(Uri siteUri, CancellationToken ct = default);
}

public readonly record struct RobotsCacheEntry(
    int StatusCode,
    string? Body,
    DateTimeOffset StoredAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// robots.txt bodies live in the database rather than in memory so that a run
/// that restarts after a crash does not re-fetch, and so the "we only asked once
/// a day" claim is auditable after the fact.
/// </summary>
public interface IRobotsCache
{
    Task<RobotsCacheEntry?> LoadAsync(Uri robotsUrl, DateTimeOffset now, CancellationToken ct = default);
    Task SaveAsync(
        Uri robotsUrl,
        TransportResponse response,
        DateTimeOffset now,
        TimeSpan ttl,
        CancellationToken ct = default);
}

/// <summary>
/// The work queue. Persisted, ordered by (available_at, depth, id), and aware of
/// which URLs it has already ever seen — that pair of properties is what makes a
/// crawl resumable and loop-free.
/// </summary>
public interface IFrontier
{
    /// <summary>False when the URL has been queued before, in any state.</summary>
    Task<bool> EnqueueAsync(Uri url, int depth, DateTimeOffset now, CancellationToken ct = default);

    /// <summary>The next URL whose available_at has passed, or null when nothing is due.</summary>
    Task<QueueEntry?> DequeueAsync(DateTimeOffset now, CancellationToken ct = default);

    /// <summary>
    /// Record a URL as already handled without queueing a fetch for it. This is how
    /// a redirect target stops being re-fetched: we have its body in hand, so the
    /// only thing left is to make sure the frontier never offers it up again.
    /// </summary>
    Task MarkSeenAsync(Uri url, int depth, CancellationToken ct = default);

    /// <summary>Push a row back to Pending with a new available_at: politeness, retry, or redirect.</summary>
    Task PostponeAsync(long id, DateTimeOffset availableAt, int attempt, CancellationToken ct = default);

    /// <summary>
    /// Put rows abandoned by a killed process back in the queue and return how many.
    /// A row can sit in <c>inflight</c> for only one reason: somebody took it and did not
    /// finish. Without this call a crawler advertises "resumable" and quietly loses the
    /// page it died on, which is the one page a crash is most likely to land on.
    /// </summary>
    Task<int> RecoverInFlightAsync(DateTimeOffset now, CancellationToken ct = default);

    Task MarkAsync(long id, FrontierState state, PageOutcome outcome, CancellationToken ct = default);

    Task<int> CountAsync(FrontierState? state = null, CancellationToken ct = default);

    Task<IReadOnlyList<Uri>> PeekAsync(int take, CancellationToken ct = default);

    /// <summary>
    /// When the earliest pending row becomes due, or null when the queue is empty.
    /// Without this the loop polls for work and either spins on the database or
    /// sleeps a fixed second — with it, it waits for exactly as long as politeness
    /// requires and no longer.
    /// </summary>
    Task<DateTimeOffset?> NextDueAsync(CancellationToken ct = default);
}

/// <summary>Where extracted rows go.</summary>
public interface IItemStore
{
    /// <summary>
    /// Insert, or update only when the content hash moved. Returning whether the
    /// row is new or changed is the whole point: it is how "this listing dropped
    /// in price" becomes a query instead of a diff somebody runs by hand.
    /// </summary>
    Task<ItemWrite> UpsertAsync(ExtractedItem item, CancellationToken ct = default);

    Task<int> CountAsync(CancellationToken ct = default);
}

public readonly record struct ItemWrite(bool IsNew, bool Changed);

/// <summary>
/// Page → rows, plus the URLs found on the page that are worth a request. They
/// travel together because both need the parsed document, and a crawler that parses
/// a page twice has doubled the one cost a scrape can't avoid.
/// </summary>
public readonly record struct ExtractResult(
    IReadOnlyList<ExtractedItem> Items,
    IReadOnlyList<Urls.DiscoveredLink> Links,
    string? Diagnostic = null);

/// <summary>The seam an AngleSharp-backed implementation sits behind.</summary>
public interface IExtractor
{
    Task<ExtractResult> ExtractAsync(FetchedPage page, CancellationToken ct = default);
}

/// <summary>
/// One line per URL the engine touched, including the ones it refused to fetch.
/// The refused rows are the interesting ones: they are the evidence that robots
/// and the follow rules were applied before a request was spent, not after.
/// </summary>
public readonly record struct PageLogEntry(
    Uri Url,
    int Depth,
    FrontierState State,
    PageOutcome Outcome,
    int StatusCode,
    int Attempt,
    int ItemsFound,
    TimeSpan Elapsed,
    string? ContentHash,
    string? Note,
    DateTimeOffset At);

/// <summary>The audit trail. Optional on the engine, so tests can pass null.</summary>
public interface IPageLog
{
    Task RecordAsync(PageLogEntry entry, CancellationToken ct = default);
}


namespace ScrapePipeline.Core;

/// <summary>
/// Everything time-dependent goes through this. The politeness gate, the robots
/// cache TTL and the backoff schedule are all pure functions of "now", which is
/// what makes them testable without sleeping for eleven seconds.
/// </summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>
/// The two header names the pipeline reads. Declared once because the transport
/// writes them into a dictionary and the loop reads them back out of it, and a
/// typo in either place is a policy silently not applied.
/// </summary>
public static class HttpHeaderNames
{
    public const string RetryAfter = "Retry-After";
    public const string ContentType = "Content-Type";
}

public enum PageOutcome
{
    /// <summary>Fetched, extracted, stored.</summary>
    Stored,
    /// <summary>Fetched fine but the extractor found no rows. Common and worth logging.</summary>
    Empty,
    /// <summary>robots.txt said no. The URL is never sent to the server.</summary>
    BlockedByRobots,
    /// <summary>Off-site, too deep, or excluded by the follow rules.</summary>
    SkippedByRules,
    /// <summary>The server moved it; the target is queued in its place.</summary>
    Redirected,
    NotFound,
    ServerError,
    /// <summary>Retries exhausted, or the body could not be read.</summary>
    Failed,
}

public enum FrontierState
{
    Pending,
    InFlight,
    Done,
    Failed,
    Skipped,
}

/// <summary>
/// One row waiting in the frontier. The id is returned so the engine can mark it
/// done or postpone it without re-deriving the URL — that is what makes an
/// interrupted run resumable instead of wasteful.
/// </summary>
public readonly record struct QueueEntry(long Id, Uri Url, int Depth, int Attempt);

/// <summary>What a transport gave back, with no HttpClient types in sight.</summary>
public sealed record TransportResponse(
    int StatusCode,
    string? ContentType,
    string? Body,
    Uri? RedirectTarget,
    IReadOnlyDictionary<string, string> Headers)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
    public bool IsRedirect => StatusCode is >= 300 and < 400;
    public bool IsRetryable => StatusCode is 408 or 429 or 500 or 502 or 503 or 504;

    public string? Header(string name) =>
        Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A page the pipeline is allowed to keep working on.</summary>
public sealed record FetchedPage(
    Uri Url,
    int StatusCode,
    string? ContentType,
    string Body,
    int Depth,
    string ContentHash,
    DateTimeOffset FetchedAt,
    TimeSpan Elapsed);

/// <summary>One named value pulled out of a page. Null is a real answer.</summary>
public readonly record struct ExtractedValue(string Name, string? Value, string? Raw);

/// <summary>
/// A row destined for the database. <see cref="StableId"/> is derived from the
/// content, not from the URL, because the same product appears at three URLs on
/// most real sites and the client wants one row that changes price.
/// </summary>
public sealed record ExtractedItem(
    string StableId,
    Uri SourceUrl,
    int Depth,
    IReadOnlyList<ExtractedValue> Values,
    string ContentHash,
    DateTimeOffset ExtractedAt)
{
    public string? Get(string name) =>
        Values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)).Value;
}

/// <summary>Per-run counters. The numbers a client actually asks about.</summary>
public sealed class RunReport
{
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset FinishedAt { get; set; }
    public int PagesFetched { get; set; }
    public int ItemsStored { get; set; }
    public int ItemsChanged { get; set; }
    public int RequestsSent { get; set; }
    public int Retries { get; set; }
    public int BlockedByRobots { get; set; }
    public int SkippedByRules { get; set; }
    public int Failed { get; set; }
    public bool Completed { get; set; }

    /// <summary>Why the loop stopped: "budget", "drained", "deadline", "cancelled". Exit-code material.</summary>
    public string StopReason { get; set; } = "not started";

    public List<string> Notes { get; } = [];

    public Dictionary<PageOutcome, int> Outcomes { get; } = new();

    public void Count(PageOutcome outcome)
    {
        Outcomes[outcome] = Outcomes.TryGetValue(outcome, out var n) ? n + 1 : 1;
    }

    public override string ToString() =>
        $"pages={PagesFetched} items={ItemsStored} changed={ItemsChanged} retries={Retries} " +
        $"blocked={BlockedByRobots} failed={Failed} completed={Completed}";
}

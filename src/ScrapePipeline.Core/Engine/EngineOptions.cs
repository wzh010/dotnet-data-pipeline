namespace ScrapePipeline.Core.Engine;

/// <summary>
/// What one run is allowed to do. Every number here is a budget that, if it were
/// missing, turned a bug into a bill: an unbounded crawl of a site with generated
/// URLs will fetch ten thousand pages happily and never notice.
/// </summary>
public sealed class EngineOptions
{
    /// <summary>Pages whose body was parsed and stored. The number a client recognises.</summary>
    public int MaxPages { get; init; } = 200;

    /// <summary>
    /// Every request, including robots.txt and retries. Strictly larger than
    /// <see cref="MaxPages"/>, and the one that stops a retry storm.
    /// </summary>
    public int MaxRequests { get; init; } = 400;

    /// <summary>Wall-clock ceiling. A polite crawl of 200 pages at 0.5 rps is already seven minutes.</summary>
    public TimeSpan MaxRuntime { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Ceiling on the frontier. A listing page that yields 3,000 links is usually a
    /// mistake, and the queue should fill slowly and visibly rather than all at once.
    /// </summary>
    public int MaxQueuedUrls { get; init; } = 5_000;

    /// <summary>Longest the loop will sleep between attempts, whatever the server asked for.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Refuse robots.txt entirely. Off by default and loud when on.</summary>
    public bool IgnoreRobots { get; init; }
}

namespace ScrapePipeline.Core.Robots;

/// <summary>
/// One robots.txt fetch per origin per TTL window, with the status-code rules from
/// RFC 9309 §3.3 applied in one place:
///
///   200                parse it and obey it
///   401 / 403          treat the whole site as disallowed — they answered
///   anything else      treat it as unrestricted, but retry soon
///
/// The cache is injected rather than a Dictionary so that a run which crashes and
/// restarts does not ask the same origin twice, and so "we only fetched this once
/// a day" is provable from the database afterwards.
/// </summary>
public sealed class CachedRobotsPolicySource : IRobotsPolicySource
{
    /// <summary>RFC 9309 recommends caching for a day; a transient error gets far less.</summary>
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromHours(24);

    public static readonly TimeSpan ErrorTtl = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, RobotsRuleSet> _perRun = new(StringComparer.Ordinal);
    private readonly IRobotsCache _cache;
    private readonly IClock _clock;
    private readonly TimeSpan _ttl;
    private readonly string _userAgent;
    private readonly IRobotsFetcher _fetcher;

    public CachedRobotsPolicySource(
        IRobotsFetcher fetcher,
        IRobotsCache cache,
        IClock clock,
        string userAgent,
        TimeSpan? ttl = null)
    {
        _fetcher = fetcher;
        _cache = cache;
        _clock = clock;
        _userAgent = userAgent;
        _ttl = ttl ?? DefaultTtl;
    }

    public static Uri RobotsUrlFor(Uri siteUri) =>
        new(siteUri.GetLeftPart(UriPartial.Authority) + "/robots.txt", UriKind.Absolute);

    public async Task<RobotsRuleSet> GetAsync(Uri siteUri, CancellationToken ct = default)
    {
        var robotsUrl = RobotsUrlFor(siteUri);

        if (_perRun.TryGetValue(robotsUrl.AbsoluteUri, out var inMemory))
            return inMemory;

        var now = _clock.UtcNow;
        var rules = await ResolveAsync(robotsUrl, now, ct);

        _perRun[robotsUrl.AbsoluteUri] = rules;
        return rules;
    }

    private async Task<RobotsRuleSet> ResolveAsync(Uri robotsUrl, DateTimeOffset now, CancellationToken ct)
    {
        var cached = await _cache.LoadAsync(robotsUrl, now, ct);
        if (cached is not null)
            return FromCache(cached.Value, robotsUrl);

        TransportResponse? response = null;

        try
        {
            response = await _fetcher.FetchAsync(robotsUrl, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // No answer at all: unrestricted, and worth trying again soon.
            await _cache.SaveAsync(robotsUrl, Missing(), now, ErrorTtl, ct);
            return RobotsRuleSet.AllowAll;
        }

        var ttl = response.StatusCode switch
        {
            200 => _ttl,
            401 or 403 => _ttl,
            _ => ErrorTtl,
        };

        await _cache.SaveAsync(robotsUrl, response, now, ttl, ct);
        return Interpret(response, robotsUrl);
    }

    // The status code is the answer for 401/403, and a cached row has no body: reading
    // "no body" as "no rules" would turn a site that refused us into a free-for-all on
    // the next process start.
    private RobotsRuleSet FromCache(RobotsCacheEntry entry, Uri robotsUrl) =>
        Interpret(new TransportResponse(entry.StatusCode, "text/plain", entry.Body, null, NoHeaders), robotsUrl);

    private RobotsRuleSet Interpret(TransportResponse response, Uri robotsUrl)
    {
        if (response.StatusCode == 401 || response.StatusCode == 403)
            return RobotsRuleSet.DisallowAll;

        if (response.StatusCode != 200 || response.Body is null)
            return RobotsRuleSet.AllowAll;

        return RobotsParser.Parse(
            response.Body,
            _userAgent,
            robotsUrl.GetLeftPart(UriPartial.Authority));
    }

    private static TransportResponse Missing() =>
        new(0, null, null, null, NoHeaders);

    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

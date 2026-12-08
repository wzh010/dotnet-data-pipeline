using ScrapePipeline.Core;
using ScrapePipeline.Core.Engine;
using ScrapePipeline.Core.Robots;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Tests;

/// <summary>Time as a dial rather than a wall clock, so a 429 wait is a field read.</summary>
internal sealed class FixedClock : IClock
{
    public FixedClock(DateTimeOffset? start = null) => UtcNow = start ?? new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    public DateTimeOffset UtcNow { get; set; }

    public void Advance(TimeSpan by) => UtcNow += by;
}

internal static class Responses
{
    public static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static TransportResponse Html(string body, int status = 200, Uri? movedTo = null) =>
        new(status, "text/html", body, movedTo, NoHeaders);

    public static TransportResponse Status(int status, IReadOnlyDictionary<string, string>? headers = null) =>
        new(status, "text/html", null, null, headers ?? NoHeaders);

    public static TransportResponse WithHeader(string name, string value, int status = 200) =>
        new(status, "text/html", null, null,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [name] = value });
}

internal sealed class FakeTransport : IHttpTransport, IRobotsFetcher
{
    private readonly Dictionary<string, TransportResponse> _byUrl = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Queue<TransportResponse>> _scripted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TransportResponse> _robots = new(StringComparer.OrdinalIgnoreCase);

    public List<Uri> PageRequests { get; } = [];
    public List<Uri> RobotsRequests { get; } = [];
    public TransportResponse? Fallback { get; set; }

    public FakeTransport Respond(string url, TransportResponse response)
    {
        _byUrl[url] = response;
        return this;
    }

    public FakeTransport RespondHtml(string url, string html) => Respond(url, Responses.Html(html));

    /// <summary>
    /// Answer the same URL differently on each visit. A retry test is about the
    /// sequence "429 then 200", and a single canned response can only express
    /// permanent failure or immediate success — neither of which is the bug.
    /// </summary>
    public FakeTransport RespondSequence(string url, params TransportResponse[] responses)
    {
        _scripted[url] = new Queue<TransportResponse>(responses);
        return this;
    }

    public FakeTransport RespondRobots(string url, TransportResponse response)
    {
        _robots[url] = response;
        return this;
    }

    public Task<TransportResponse> GetAsync(Uri url, CancellationToken ct = default)
    {
        PageRequests.Add(url);

        if (_scripted.TryGetValue(url.AbsoluteUri, out var script) && script.Count > 0)
            return Task.FromResult(script.Dequeue());

        return Task.FromResult(_byUrl.TryGetValue(url.AbsoluteUri, out var found)
            ? found
            : Fallback ?? new TransportResponse(404, null, null, null, Responses.NoHeaders));
    }

    public Task<TransportResponse> FetchAsync(Uri robotsUrl, CancellationToken ct = default)
    {
        RobotsRequests.Add(robotsUrl);
        return Task.FromResult(_robots.TryGetValue(robotsUrl.AbsoluteUri, out var found)
            ? found
            : new TransportResponse(404, null, null, null, Responses.NoHeaders));
    }
}

/// <summary>
/// The frontier as a list. Deliberately the same ordering and dedup rules as the SQL
/// version, because the engine tests are about the engine's decisions, and a fake that
/// hands work out in a different order would be testing the fake.
/// </summary>
internal sealed class InMemoryFrontier : IFrontier
{
    private sealed record Row(Uri Url, int Depth, string State, int Attempt, DateTimeOffset Due, string? Outcome);

    private readonly List<Row> _rows = [];

    public IReadOnlyList<(Uri Url, string State, string? Outcome)> Rows =>
        _rows.Select(r => (r.Url, r.State, r.Outcome)).ToList();

    public int SeenUrls => _rows.Count;

    public Task<bool> EnqueueAsync(Uri url, int depth, DateTimeOffset now, CancellationToken ct = default)
    {
        if (_rows.Any(r => r.Url.AbsoluteUri == url.AbsoluteUri))
            return Task.FromResult(false);

        _rows.Add(new Row(url, depth, "pending", 0, now, null));
        return Task.FromResult(true);
    }

    public Task<QueueEntry?> DequeueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var due = _rows
            .Where(r => r.State == "pending" && r.Due <= now)
            .OrderBy(r => r.Due)
            .ThenBy(r => r.Depth)
            .FirstOrDefault();

        if (due is null)
            return Task.FromResult<QueueEntry?>(null);

        Replace(due with { State = "inflight" });
        return Task.FromResult<QueueEntry?>(new QueueEntry(Index(due), due.Url, due.Depth, due.Attempt));
    }

    public Task MarkSeenAsync(Uri url, int depth, CancellationToken ct = default)
    {
        var existing = _rows.FirstOrDefault(r => r.Url.AbsoluteUri == url.AbsoluteUri);
        if (existing is null)
            _rows.Add(new Row(url, depth, "done", 0, DateTimeOffset.MinValue, "redirected"));
        else
            Replace(existing with { State = "done", Outcome = "redirected" });

        return Task.CompletedTask;
    }

    public Task PostponeAsync(long id, DateTimeOffset availableAt, int attempt, CancellationToken ct = default)
    {
        var row = Require(id);
        Replace(row with { State = "pending", Due = availableAt, Attempt = attempt });
        return Task.CompletedTask;
    }

    public Task<int> RecoverInFlightAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var stranded = _rows.Where(r => r.State == "inflight").ToList();
        foreach (var row in stranded)
            Replace(row with { State = "pending", Due = now });

        return Task.FromResult(stranded.Count);
    }

    public Task MarkAsync(long id, FrontierState state, PageOutcome outcome, CancellationToken ct = default)
    {
        var row = Require(id);
        Replace(row with { State = state.ToString().ToLowerInvariant(), Outcome = outcome.ToString().ToLowerInvariant() });
        return Task.CompletedTask;
    }

    public Task<int> CountAsync(FrontierState? state = null, CancellationToken ct = default)
    {
        var wanted = state?.ToString().ToLowerInvariant();
        return Task.FromResult(wanted is null ? _rows.Count : _rows.Count(r => r.State == wanted));
    }

    public Task<IReadOnlyList<Uri>> PeekAsync(int take, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Uri>>(_rows.Where(r => r.State == "pending").Select(r => r.Url).Take(take).ToList());

    public Task<DateTimeOffset?> NextDueAsync(CancellationToken ct = default) =>
        _rows.Where(r => r.State == "pending")
            .Select(r => (DateTimeOffset?)r.Due)
            .OrderBy(d => d)
            .FirstOrDefault() is { } next
            ? Task.FromResult<DateTimeOffset?>(next)
            : Task.FromResult<DateTimeOffset?>(null);

    private Row Require(long id)
    {
        var at = (int)id;
        if (at < 0 || at >= _rows.Count)
            throw new InvalidOperationException($"no frontier row with id {id}");

        return _rows[at];
    }

    private void Replace(Row row)
    {
        var at = _rows.FindIndex(r => ReferenceEquals(r, row) || SameUrl(r, row));
        if (at >= 0)
            _rows[at] = row;
        else
            _rows.Add(row);
    }

    private static bool SameUrl(Row a, Row b) => a.Url.AbsoluteUri == b.Url.AbsoluteUri;

    // Matched by URL as well as by reference: Replace swaps a row for a new instance,
    // so the caller's copy is no longer the object sitting in the list.
    private long Index(Row row)
    {
        var at = _rows.FindIndex(r => ReferenceEquals(r, row) || SameUrl(r, row));
        return at >= 0
            ? at
            : throw new InvalidOperationException($"row {row.Url} is not in the frontier");
    }
}

internal sealed class InMemoryItems : IItemStore
{
    private readonly Dictionary<string, (string Hash, int Times)> _rows = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, (string Hash, int Times)> Rows => _rows;
    public List<ExtractedItem> Written { get; } = [];

    public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(_rows.Count);

    public Task<ItemWrite> UpsertAsync(ExtractedItem item, CancellationToken ct = default)
    {
        Written.Add(item);

        if (!_rows.TryGetValue(item.StableId, out var existing))
        {
            _rows[item.StableId] = (item.ContentHash, 1);
            return Task.FromResult(new ItemWrite(true, false));
        }

        var changed = existing.Hash != item.ContentHash;
        _rows[item.StableId] = (changed ? item.ContentHash : existing.Hash, existing.Times + 1);
        return Task.FromResult(new ItemWrite(false, changed));
    }
}

internal sealed class RecordingPageLog : IPageLog
{
    public List<PageLogEntry> Entries { get; } = [];

    public Task RecordAsync(PageLogEntry entry, CancellationToken ct = default)
    {
        Entries.Add(entry);
        return Task.CompletedTask;
    }
}

internal sealed class CollectingObserver : CrawlObserver
{
    public List<PageEvent> Pages { get; } = [];
    public List<string> Notes { get; } = [];

    public override void Page(PageEvent page) => Pages.Add(page);

    public override void Note(string message) => Notes.Add(message);
}

/// <summary>
/// The robots cache as a dictionary, with the same expiry rule the SQL version uses:
/// an expired row is a miss, not a stale answer.
/// </summary>
internal sealed class InMemoryRobotsCache : IRobotsCache
{
    private readonly Dictionary<string, RobotsCacheEntry> _rows = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Url, int Status, TimeSpan Ttl)> Saves { get; } = [];
    public IReadOnlyDictionary<string, RobotsCacheEntry> Rows => _rows;

    public Task<RobotsCacheEntry?> LoadAsync(Uri robotsUrl, DateTimeOffset now, CancellationToken ct = default)
    {
        if (!_rows.TryGetValue(robotsUrl.AbsoluteUri, out var entry) || entry.ExpiresAt <= now)
            return Task.FromResult<RobotsCacheEntry?>(null);

        return Task.FromResult<RobotsCacheEntry?>(entry);
    }

    public Task SaveAsync(
        Uri robotsUrl,
        TransportResponse response,
        DateTimeOffset now,
        TimeSpan ttl,
        CancellationToken ct = default)
    {
        _rows[robotsUrl.AbsoluteUri] = new RobotsCacheEntry(
            response.StatusCode, response.Body, now, now + ttl);
        Saves.Add((robotsUrl.AbsoluteUri, response.StatusCode, ttl));
        return Task.CompletedTask;
    }
}

/// <summary>Robots as a fixed answer: the policy layer has its own tests.</summary>
internal sealed class AlwaysAllows : IRobotsPolicySource
{
    public Task<RobotsRuleSet> GetAsync(Uri siteUri, CancellationToken ct = default) =>
        Task.FromResult(RobotsRuleSet.AllowAll);
}

internal sealed class BlockPath(string prefix) : IRobotsPolicySource
{
    public Task<RobotsRuleSet> GetAsync(Uri siteUri, CancellationToken ct = default) =>
        Task.FromResult(RobotsParser.Parse($"User-agent: *\nDisallow: {prefix}", "test-bot"));
}

internal static class UriExt
{
    public static Uri U(this string raw) => new(raw, UriKind.Absolute);

    public static Uri U(this string raw, string baseUri) =>
        UrlNormalizer.TryNormalize(raw, new Uri(baseUri, UriKind.Absolute), out var resolved)
            ? resolved!
            : throw new InvalidOperationException($"cannot resolve {raw} against {baseUri}");
}

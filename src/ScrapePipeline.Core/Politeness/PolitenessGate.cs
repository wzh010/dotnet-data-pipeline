using System.Collections.Concurrent;

namespace ScrapePipeline.Core.Politeness;

public sealed class PolitenessRules
{
    /// <summary>Per host. 0.5 means one request every two seconds, which is a sane default for a small site.</summary>
    public double RequestsPerSecond { get; init; } = 0.5;

    /// <summary>A hard floor between two hits on the same host, independent of the rate.</summary>
    public TimeSpan MinInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How many requests may be issued back-to-back before the rate starts biting.</summary>
    public double BurstCapacity { get; init; } = 1;

    /// <summary>A server can ask for an hour; a pipeline should not disappear for one.</summary>
    public TimeSpan MaxPenalty { get; init; } = TimeSpan.FromMinutes(10);

    public static PolitenessRules Default { get; } = new();
}

public readonly record struct HostTiming(
    double Tokens,
    DateTimeOffset LastFetchAt,
    DateTimeOffset BlockedUntil);

/// <summary>
/// Per-host token bucket plus a minimum spacing, expressed as a pure function of
/// "now" so the whole policy is testable without sleeping.
///
/// Per *host*, not per process: a site that has asked us to slow down must not be
/// able to hold up every other site in the same run, and one slow origin must not
/// be able to starve the crawl.
/// </summary>
public sealed class PolitenessGate
{
    private readonly ConcurrentDictionary<string, HostState> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly IClock _clock;
    private readonly double _capacity;
    private readonly PolitenessRules _rules;

    public PolitenessGate(PolitenessRules rules, IClock clock)
    {
        _rules = rules;
        _clock = clock;
        _capacity = Math.Max(1, rules.BurstCapacity);
    }

    public TimeSpan DelayFor(string host, DateTimeOffset now)
    {
        var state = _hosts.GetOrAdd(host, static _ => new HostState());

        lock (state)
        {
            var tokens = Refill(state, now);
            return ComputeDelay(state, tokens, now);
        }
    }

    /// <summary>Call this when a request is actually issued, not when it is planned.</summary>
    public void RecordFetch(string host, DateTimeOffset now)
    {
        var state = _hosts.GetOrAdd(host, static _ => new HostState());

        lock (state)
        {
            var tokens = Refill(state, now);
            state.Tokens = Math.Max(0, tokens - 1);
            state.RefilledAt = now;
            state.LastFetchAt = now;
        }
    }

    /// <summary>
    /// A 429 or a Retry-After. This only affects the host that sent it; other
    /// origins keep running, which is what makes a long crawl finish on schedule.
    /// </summary>
    public void Penalize(string host, TimeSpan penalty, DateTimeOffset now)
    {
        var state = _hosts.GetOrAdd(host, static _ => new HostState());
        var capped = penalty > _rules.MaxPenalty ? _rules.MaxPenalty : penalty;
        if (capped < TimeSpan.Zero)
            capped = TimeSpan.Zero;

        lock (state)
        {
            var until = now + capped;
            if (until > state.BlockedUntil)
                state.BlockedUntil = until;
        }
    }

    public HostTiming Snapshot(string host)
    {
        var state = _hosts.GetOrAdd(host, static _ => new HostState());
        var now = _clock.UtcNow;

        lock (state)
        {
            return new HostTiming(Refill(state, now), state.LastFetchAt, state.BlockedUntil);
        }
    }

    /// <summary>Every host touched, for the run report.</summary>
    public IReadOnlyCollection<string> Hosts => (IReadOnlyCollection<string>)_hosts.Keys;

    private double Refill(HostState state, DateTimeOffset now)
    {
        var elapsed = now - state.RefilledAt;
        if (elapsed <= TimeSpan.Zero)
            return state.Tokens;

        var rate = _rules.RequestsPerSecond <= 0 ? double.PositiveInfinity : _rules.RequestsPerSecond;
        return Math.Min(_capacity, state.Tokens + elapsed.TotalSeconds * rate);
    }

    private TimeSpan ComputeDelay(HostState state, double tokens, DateTimeOffset now)
    {
        var delay = TimeSpan.Zero;

        if (state.BlockedUntil > now)
            delay = Larger(delay, state.BlockedUntil - now);

        // DateTimeOffset.MinValue means "never", and spacing from it is nonsense.
        if (state.LastFetchAt != DateTimeOffset.MinValue)
            delay = Larger(delay, state.LastFetchAt + _rules.MinInterval - now);

        if (tokens < 1)
        {
            var rate = _rules.RequestsPerSecond <= 0 ? 1 : _rules.RequestsPerSecond;
            delay = Larger(delay, TimeSpan.FromSeconds((1 - tokens) / rate));
        }

        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private static TimeSpan Larger(TimeSpan a, TimeSpan b) => a >= b ? a : b;

    private sealed class HostState
    {
        public double Tokens = 1;
        public DateTimeOffset RefilledAt = DateTimeOffset.MinValue;
        public DateTimeOffset LastFetchAt = DateTimeOffset.MinValue;
        public DateTimeOffset BlockedUntil = DateTimeOffset.MinValue;
    }
}

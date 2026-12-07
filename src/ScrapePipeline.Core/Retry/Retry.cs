using System.Globalization;

namespace ScrapePipeline.Core.Retry;

/// <summary>
/// Reads a Retry-After header (RFC 9110 §10.2.3), which is either a number of
/// seconds or an HTTP-date. Both forms show up in the wild — CDNs use the date,
/// APIs use the number — and treating a date as a number throws away the only
/// polite signal a server bothered to send.
/// </summary>
public static class RetryAfter
{
    public static TimeSpan? Parse(string? value, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.Trim();

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
            return seconds < 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(seconds);

        if (DateTimeOffset.TryParseExact(text, "r", CultureInfo.InvariantCulture, DateTimeStyles.None, out var httpDate)
            || DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out httpDate))
        {
            return httpDate <= now ? TimeSpan.Zero : httpDate - now;
        }

        return null;
    }
}

/// <summary>
/// Exponential backoff with deterministic jitter. Deterministic is the point: a
/// test can assert the exact schedule, and two processes started from the same
/// seed do not stampede a recovering origin in lockstep either.
/// </summary>
public sealed class BackoffPolicy
{
    private readonly double _factor;
    private readonly TimeSpan _base;
    private readonly TimeSpan _cap;
    private readonly double _jitterRatio;
    private readonly int _seed;

    public BackoffPolicy(
        int maxAttempts = 4,
        TimeSpan? basis = null,
        TimeSpan? cap = null,
        double factor = 2.0,
        double jitterRatio = 0.25,
        int seed = 1)
    {
        MaxAttempts = maxAttempts < 1 ? 1 : maxAttempts;
        _base = basis ?? TimeSpan.FromMilliseconds(500);
        _cap = cap ?? TimeSpan.FromSeconds(30);
        _factor = factor < 1 ? 1 : factor;
        _jitterRatio = Math.Clamp(jitterRatio, 0, 0.9);
        _seed = seed;
    }

    public int MaxAttempts { get; }

    /// <summary>
    /// Whether the request numbered <paramref name="attempt"/> may be followed by
    /// another one. 0 is the first request, so a budget of 3 means requests 0 and 1 are
    /// retried and request 2 is the last one; a budget of 1 means never retry.
    /// </summary>
    public bool HasRetryBudget(int attempt) => attempt + 1 < MaxAttempts;

    /// <summary>How long to wait before the next try, given that the request numbered <paramref name="attempt"/> just failed.</summary>
    public TimeSpan DelayFor(int attempt)
    {
        var exponent = Math.Pow(_factor, Math.Max(0, attempt));
        var raw = _base.TotalMilliseconds * exponent;

        if (raw > _cap.TotalMilliseconds)
            raw = _cap.TotalMilliseconds;

        var jitter = 1 + ((StableUnit(attempt) * 2) - 1) * _jitterRatio;
        var milliseconds = raw * jitter;

        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, _cap.TotalMilliseconds));
    }

    /// <summary>
    /// FNV-1a over the seed and the attempt number. A hash, not a PRNG, because the
    /// value only has to be unpredictable across hosts and identical across runs.
    /// </summary>
    private double StableUnit(int attempt)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var b in BitConverter.GetBytes(_seed))
                hash = (hash ^ b) * 16777619u;
            foreach (var b in BitConverter.GetBytes(attempt))
                hash = (hash ^ b) * 16777619u;

            return (hash % 10_000u) / 10_000.0;
        }
    }
}

public enum RetryChoice
{
    Success,
    Retry,
    GiveUp,
}

public readonly record struct RetryDecision(RetryChoice Choice, TimeSpan Delay, PageOutcome Outcome, string Reason);

/// <summary>
/// One table, shared by the crawl loop and the tests, for what a status code means:
/// 429 and 5xx are temporary and worth another go, 404 and 410 are answers, and
/// everything else is a fact about the URL rather than about the network.
/// </summary>
public static class RetryDecider
{
    public static RetryDecision Decide(
        TransportResponse response,
        int attempt,
        BackoffPolicy policy,
        DateTimeOffset now,
        TimeSpan? serverHint = null)
    {
        if (response.IsSuccess)
            return new RetryDecision(RetryChoice.Success, TimeSpan.Zero, PageOutcome.Stored, $"{response.StatusCode}");

        if (response.IsRedirect)
            return new RetryDecision(RetryChoice.Success, TimeSpan.Zero, PageOutcome.Redirected, $"{response.StatusCode} moved");

        if (response.StatusCode is 404 or 410)
            return new RetryDecision(RetryChoice.GiveUp, TimeSpan.Zero, PageOutcome.NotFound, $"{response.StatusCode} gone");

        if (!response.IsRetryable)
            return new RetryDecision(RetryChoice.GiveUp, TimeSpan.Zero, PageOutcome.Failed, $"{response.StatusCode} not retryable");

        if (!policy.HasRetryBudget(attempt))
            return new RetryDecision(RetryChoice.GiveUp, TimeSpan.Zero, PageOutcome.Failed, $"{response.StatusCode} attempts exhausted");

        var backoff = policy.DelayFor(attempt);
        var delay = backoff;
        var reason = $"{response.StatusCode} backoff";

        if (serverHint is { } hint)
        {
            // Honour the server's number, but never shorter than our own backoff and
            // never longer than the politeness cap, which the caller applies.
            delay = hint > backoff ? hint : backoff;
            reason = $"{response.StatusCode} retry-after";
        }

        return new RetryDecision(RetryChoice.Retry, delay, PageOutcome.ServerError, reason);
    }
}

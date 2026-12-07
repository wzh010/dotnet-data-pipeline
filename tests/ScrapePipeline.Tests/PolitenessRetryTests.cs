using System.Globalization;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Politeness;
using ScrapePipeline.Core.Retry;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// Rate limiting as a pure function of "now". Nothing here sleeps: the gate's whole job
/// is to answer "how long until this host is due?", and a test that had to wait to find
/// out would be testing the machine rather than the policy.
/// </summary>
public class PolitenessGateTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    private const string Host = "shop.example";

    private static PolitenessGate Gate(
        double requestsPerSecond = 0.5,
        int minIntervalMs = 2_000,
        double burst = 1,
        int maxPenaltySeconds = 600)
    {
        var rules = new PolitenessRules
        {
            RequestsPerSecond = requestsPerSecond,
            MinInterval = TimeSpan.FromMilliseconds(minIntervalMs),
            BurstCapacity = burst,
            MaxPenalty = TimeSpan.FromSeconds(maxPenaltySeconds),
        };

        return new PolitenessGate(rules, new FixedClock { UtcNow = Now });
    }

    [Fact]
    public void A_host_we_have_never_touched_is_due_right_now() =>
        Assert.Equal(TimeSpan.Zero, Gate().DelayFor(Host, Now));

    [Fact]
    public void The_minimum_spacing_bites_from_the_second_a_request_goes_out()
    {
        var gate = Gate(minIntervalMs: 2_000);
        gate.RecordFetch(Host, Now);

        Assert.Equal(TimeSpan.FromSeconds(2), gate.DelayFor(Host, Now));
        Assert.Equal(TimeSpan.FromMilliseconds(500), gate.DelayFor(Host, Now + TimeSpan.FromSeconds(1.5)));
        Assert.Equal(TimeSpan.Zero, gate.DelayFor(Host, Now + TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void The_bucket_measures_the_request_rate_not_the_wall_clock()
    {
        // 0.5 rps with no minimum spacing: one token spent, two seconds to earn it back.
        var gate = Gate(requestsPerSecond: 0.5, minIntervalMs: 0);
        gate.RecordFetch(Host, Now);

        Assert.Equal(TimeSpan.FromSeconds(2), gate.DelayFor(Host, Now));

        // Halfway back, half the wait left.
        var at = gate.DelayFor(Host, Now + TimeSpan.FromSeconds(1));
        Assert.Equal(1, Math.Round(at.TotalSeconds));
    }

    [Fact]
    public void A_burst_allows_the_configured_number_of_requests_before_the_rate_bites()
    {
        var gate = Gate(requestsPerSecond: 1, minIntervalMs: 0, burst: 3);

        gate.RecordFetch(Host, Now);
        Assert.Equal(TimeSpan.Zero, gate.DelayFor(Host, Now));

        gate.RecordFetch(Host, Now);
        Assert.Equal(TimeSpan.Zero, gate.DelayFor(Host, Now));

        // Third token gone: the fourth has to wait for the refill.
        gate.RecordFetch(Host, Now);
        Assert.Equal(TimeSpan.FromSeconds(1), gate.DelayFor(Host, Now));
    }

    [Fact]
    public void Once_the_interval_has_passed_the_answer_is_zero_not_a_negative_number()
    {
        var gate = Gate(minIntervalMs: 2_000);
        gate.RecordFetch(Host, Now);

        // A host idle for half an hour must not report "you may go back thirty seconds".
        Assert.Equal(TimeSpan.Zero, gate.DelayFor(Host, Now + TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public void A_penalty_holds_one_host_and_leaves_every_other_host_running()
    {
        var gate = Gate();
        gate.Penalize("slow.example", TimeSpan.FromSeconds(30), Now);

        Assert.Equal(TimeSpan.FromSeconds(30), gate.DelayFor("slow.example", Now));
        Assert.Equal(TimeSpan.Zero, gate.DelayFor("fast.example", Now));
    }

    [Fact]
    public void A_server_asking_for_an_hour_is_refused_beyond_the_politeness_cap()
    {
        // "Retry-After: 3600" from one endpoint cannot turn a run into a multi-hour nap.
        var gate = Gate(maxPenaltySeconds: 600);
        gate.Penalize(Host, TimeSpan.FromHours(1), Now);

        Assert.Equal(TimeSpan.FromMinutes(10), gate.DelayFor(Host, Now));
    }

    [Fact]
    public void A_penalty_never_shortens_one_already_in_force()
    {
        var gate = Gate();
        gate.Penalize(Host, TimeSpan.FromSeconds(30), Now);
        gate.Penalize(Host, TimeSpan.FromSeconds(5), Now + TimeSpan.FromSeconds(1));

        Assert.Equal(TimeSpan.FromSeconds(29), gate.DelayFor(Host, Now + TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void A_negative_penalty_is_treated_as_no_penalty()
    {
        var gate = Gate();
        gate.Penalize(Host, TimeSpan.FromSeconds(-10), Now);

        Assert.Equal(TimeSpan.Zero, gate.DelayFor(Host, Now));
    }

    [Fact]
    public void The_snapshot_reports_what_the_next_run_needs_to_know()
    {
        var gate = Gate(minIntervalMs: 2_000);
        gate.RecordFetch(Host, Now);
        gate.Penalize(Host, TimeSpan.FromSeconds(9), Now);

        var timing = gate.Snapshot(Host);

        Assert.Equal(Now, timing.LastFetchAt);
        Assert.Equal(Now + TimeSpan.FromSeconds(9), timing.BlockedUntil);
        Assert.True(timing.Tokens < 1);
    }

    [Fact]
    public void Every_host_touched_appears_in_the_report()
    {
        var gate = Gate();
        gate.RecordFetch("a.example", Now);
        gate.RecordFetch("b.example", Now);

        Assert.Equal(new[] { "a.example", "b.example" }, gate.Hosts.OrderBy(h => h, StringComparer.Ordinal).ToArray());
    }
}

/// <summary>Backoff timing: deterministic per seed, spread across seeds, capped, and finite.</summary>
public class BackoffPolicyTests
{
    private static BackoffPolicy Policy(int maxAttempts = 4, int seed = 1) =>
        new(maxAttempts, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), seed: seed);

    [Fact]
    public void The_same_seed_produces_the_same_schedule_in_every_process()
    {
        var a = Policy();
        var b = Policy();

        for (var attempt = 0; attempt < 6; attempt++)
            Assert.Equal(a.DelayFor(attempt), b.DelayFor(attempt));
    }

    [Fact]
    public void A_different_seed_shifts_the_schedule_so_two_workers_do_not_retry_in_lockstep()
    {
        var first = Policy(seed: 1);
        var second = Policy(seed: 2);

        Assert.Contains(Enumerable.Range(0, 8), attempt => first.DelayFor(attempt) != second.DelayFor(attempt));
    }

    [Fact]
    public void The_jitter_stays_inside_the_band_it_promised()
    {
        var policy = Policy();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var ideal = Math.Pow(2, attempt) * 1_000;
            if (ideal > 30_000)
                continue;

            var actual = policy.DelayFor(attempt).TotalMilliseconds;

            // ±25% of the un-jittered value, and never past the cap.
            Assert.InRange(actual, ideal * 0.75, ideal * 1.25);
        }
    }

    [Fact]
    public void The_exponential_growth_survives_the_jitter()
    {
        var policy = Policy();

        Assert.True(policy.DelayFor(3) > policy.DelayFor(0));
        Assert.True(policy.DelayFor(4) > policy.DelayFor(2));
    }

    [Fact]
    public void The_cap_holds_no_matter_how_many_attempts_have_already_failed()
    {
        var policy = Policy(maxAttempts: 20, seed: 7);

        Assert.True(policy.DelayFor(15) <= TimeSpan.FromSeconds(30));
        Assert.True(policy.DelayFor(50) <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void The_budget_counts_requests_not_retries()
    {
        var policy = Policy(maxAttempts: 3);

        // Three requests total: attempts 0 and 1 may be followed by another, 2 is the last.
        Assert.True(policy.HasRetryBudget(0));
        Assert.True(policy.HasRetryBudget(1));
        Assert.False(policy.HasRetryBudget(2));
    }

    [Fact]
    public void A_budget_of_one_means_no_retries_at_all() =>
        Assert.False(new BackoffPolicy(1, TimeSpan.FromMilliseconds(10)).HasRetryBudget(0));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_nonsensical_budget_is_clamped_rather_than_inverted(int maxAttempts) =>
        Assert.Equal(1, new BackoffPolicy(maxAttempts).MaxAttempts);

    [Fact]
    public void A_zero_wait_is_still_a_valid_first_delay() =>
        Assert.True(new BackoffPolicy(3, TimeSpan.Zero).DelayFor(0) >= TimeSpan.Zero);

    [Fact]
    public void A_factor_below_one_is_treated_as_a_constant_wait()
    {
        var policy = new BackoffPolicy(4, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), factor: 0.5, jitterRatio: 0);

        Assert.Equal(TimeSpan.FromSeconds(1), policy.DelayFor(0));
        Assert.Equal(TimeSpan.FromSeconds(1), policy.DelayFor(1));
    }

    [Fact]
    public void A_jitter_ratio_cannot_be_asked_to_swamp_the_schedule()
    {
        // 0.9 is the ceiling; the request for 5 is a policy that ignores its own backoff.
        var policy = new BackoffPolicy(4, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), factor: 1, jitterRatio: 5);
        var delay = policy.DelayFor(0).TotalSeconds;

        // The ratio is clamped to 0.9, so the wait stays within a tenth to 1.9 times the
        // configured second rather than being cancelled by a nonsense request.
        Assert.InRange(delay, 0.05, 1.95);
    }
}

/// <summary>The Retry-After header in both of its legal forms, and the ones that are neither.</summary>
public class RetryAfterTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_number_of_seconds_is_a_number_of_seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(17), RetryAfter.Parse("17", Now));

    [Fact]
    public void Surrounding_whitespace_and_a_bad_number_are_not_a_deadline()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), RetryAfter.Parse("  3  ", Now));
        Assert.Null(RetryAfter.Parse("soon", Now));
        Assert.Null(RetryAfter.Parse(null, Now));
        Assert.Null(RetryAfter.Parse("   ", Now));
    }

    [Fact]
    public void A_negative_delay_does_not_become_a_time_machine() =>
        Assert.Equal(TimeSpan.Zero, RetryAfter.Parse("-30", Now));

    [Fact]
    public void An_http_date_is_measured_from_now_not_from_midnight()
    {
        var later = Now.AddMinutes(4).ToString("r", CultureInfo.InvariantCulture);

        var delay = RetryAfter.Parse(later, Now);

        Assert.NotNull(delay);
        Assert.InRange(delay!.Value.TotalSeconds, 239, 241);
    }

    [Fact]
    public void A_deadline_already_past_means_try_now_rather_than_negative()
    {
        var past = Now.AddMinutes(-30).ToString("r", CultureInfo.InvariantCulture);

        Assert.Equal(TimeSpan.Zero, RetryAfter.Parse(past, Now));
    }

    [Fact]
    public void A_date_the_producer_cannot_parse_is_ignored_rather_than_guessed()
    {
        // Both legal forms are refused before anything is guessed: a made-up deadline is
        // worse than no deadline, because it looks like the server said something.
        Assert.Null(RetryAfter.Parse("not a date at all", Now));
        Assert.Null(RetryAfter.Parse("12 minutes ago", Now));
    }
}

/// <summary>What a status code means, in one table the loop and the tests both read.</summary>
public class RetryDeciderTests
{
    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly BackoffPolicy Policy = new(3, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), jitterRatio: 0);

    private static RetryDecision Decide(TransportResponse response, int attempt = 0, TimeSpan? hint = null) =>
        RetryDecider.Decide(response, attempt, Policy, Now, hint);

    [Fact]
    public void A_200_is_a_result_not_a_retry()
    {
        var decision = Decide(Responses.Html("<html>ok</html>"));

        Assert.Equal(RetryChoice.Success, decision.Choice);
        Assert.Equal(PageOutcome.Stored, decision.Outcome);
        Assert.Equal(TimeSpan.Zero, decision.Delay);
    }

    [Fact]
    public void A_redirect_is_an_answer_about_the_page_not_a_transport_problem()
    {
        var decision = Decide(new TransportResponse(301, null, null, null, Responses.NoHeaders));

        Assert.Equal(RetryChoice.Success, decision.Choice);
        Assert.Equal(PageOutcome.Redirected, decision.Outcome);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public void A_gone_page_is_finished_rather_than_failed(int status)
    {
        var decision = Decide(Responses.Status(status));

        Assert.Equal(RetryChoice.GiveUp, decision.Choice);
        Assert.Equal(PageOutcome.NotFound, decision.Outcome);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(405)]
    [InlineData(451)]
    public void A_refusal_is_a_fact_about_the_url_so_retrying_it_is_noise(int status)
    {
        var decision = Decide(Responses.Status(status));

        Assert.Equal(RetryChoice.GiveUp, decision.Choice);
        Assert.Equal(PageOutcome.Failed, decision.Outcome);
        Assert.Contains("not retryable", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public void A_temporary_failure_is_worth_another_go(int status)
    {
        var decision = Decide(Responses.Status(status));

        Assert.Equal(RetryChoice.Retry, decision.Choice);
        Assert.Equal(TimeSpan.FromSeconds(2), decision.Delay);
    }

    [Fact]
    public void The_last_allowed_attempt_is_the_last_allowed_attempt()
    {
        var decision = Decide(Responses.Status(503), attempt: 2);

        Assert.Equal(RetryChoice.GiveUp, decision.Choice);
        Assert.Contains("exhausted", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_hint_is_honoured_when_it_is_politer_than_our_schedule()
    {
        var decision = Decide(Responses.Status(429), hint: TimeSpan.FromSeconds(30));

        Assert.Equal(RetryChoice.Retry, decision.Choice);
        Assert.Equal(TimeSpan.FromSeconds(30), decision.Delay);
        Assert.Contains("retry-after", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_hint_never_becomes_permission_to_hammer()
    {
        // "Retry-After: 0" from a confused CDN cannot cancel our own backoff.
        var decision = Decide(Responses.Status(429), hint: TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromSeconds(2), decision.Delay);
    }

    [Fact]
    public void A_timeout_from_the_transport_is_retryable_like_a_5xx() =>
        Assert.Equal(RetryChoice.Retry, Decide(Responses.Status(408)).Choice);
}

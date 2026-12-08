using ScrapePipeline.Core;
using ScrapePipeline.Core.Robots;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// robots.txt as the crawler actually obeys it. The parser cases are the ones real files
/// use; the fetching cases are the ones that decide whether a restart is polite.
/// </summary>
public class RobotsPolicyTests
{
    private const string Bot = "scrapepipeline";

    private static RobotsRuleSet Parse(string text) => RobotsParser.Parse(text, Bot);

    /// <summary>Whether the parsed file lets us have this path.</summary>
    private static bool Allowed(string robots, string path) =>
        Parse(robots).CanFetch(new Uri("https://shop.example" + path));

    [Fact]
    public void An_empty_file_restricts_nothing()
    {
        var rules = Parse(string.Empty);

        Assert.Equal(0, rules.RuleCount);
        Assert.True(rules.CanFetch(new Uri("https://shop.example/anything")));
    }

    [Fact]
    public void An_empty_Disallow_means_everything_is_fine()
    {
        // The most common robots.txt on the web says "go ahead" by saying nothing.
        Assert.True(Allowed("User-agent: *\nDisallow:", "/catalogue/book"));
    }

    [Fact]
    public void A_disallow_prefix_blocks_what_hangs_below_it()
    {
        var robots = "User-agent: *\nDisallow: /admin";

        Assert.False(Allowed(robots, "/admin/users"));
        Assert.False(Allowed(robots, "/admin"));
        Assert.True(Allowed(robots, "/public"));
    }

    [Fact]
    public void The_longest_matching_rule_wins_not_the_first_line()
    {
        var robots = """
            User-agent: *
            Disallow: /catalogue
            Allow: /catalogue/open-book
            """;

        Assert.True(Allowed(robots, "/catalogue/open-book"));
        Assert.False(Allowed(robots, "/catalogue/locked-book"));
    }

    [Fact]
    public void Equal_length_allow_and_disallow_resolve_toward_allow() =>
        Assert.True(Allowed("User-agent: *\nDisallow: /x\nAllow: /x", "/x/y"));

    [Theory]
    [InlineData("/a/*/c", "/a/b/c", false)]
    [InlineData("/a/*/c", "/a/b/d", true)]
    [InlineData("/tag/*", "/tag/php", false)]
    [InlineData("*.pdf$", "/docs/manual.pdf", false)]
    [InlineData("*.pdf$", "/docs/manual.pdf?v=2", true)]
    [InlineData("/exact$", "/exact", false)]
    [InlineData("/exact$", "/exactly-not", true)]
    [InlineData("/a+b/c*d", "/a+b/cddd", false)]
    public void Star_and_end_anchor_behave_the_way_the_rfc_says(string rule, string path, bool expected)
    {
        // The last row is the one a substring implementation gets wrong: "+" and the
        // literal "*" in a path are data, not operators.
        Assert.Equal(expected, Allowed($"User-agent: *\nDisallow: {rule}", path));
    }

    [Fact]
    public void The_most_specific_user_agent_group_wins_and_a_wildcard_does_not_outvote_it()
    {
        var robots = """
            User-agent: *
            Disallow: /general-only

            User-agent: scrapepipeline
            Disallow: /mine
            """;

        Assert.True(Allowed(robots, "/general-only"));
        Assert.False(Allowed(robots, "/mine"));
    }

    [Fact]
    public void Consecutive_agent_lines_share_one_rule_block()
    {
        var robots = """
            User-agent: Googlebot
            User-agent: scrapepipeline-demo
            Disallow: /both
            """;

        Assert.False(Allowed(robots, "/both"));
    }

    [Fact]
    public void An_unrelated_user_agent_group_does_not_apply_to_us() =>
        Assert.True(Allowed("User-agent: SomeOtherBot\nDisallow: /", "/anything"));

    [Fact]
    public void Comments_and_blank_lines_are_ignored() =>
        Assert.False(Allowed("User-agent: *  # everyone\n\n  \nDisallow: /private  # please\n", "/private/x"));

    [Fact]
    public void Sitemaps_are_collected_without_becoming_rules()
    {
        var rules = Parse("""
            User-agent: *
            Disallow: /admin
            Sitemap: https://shop.example/sitemap.xml
            Sitemap: not-a-url
            """);

        Assert.Equal("https://shop.example/sitemap.xml", Assert.Single(rules.Sitemaps).AbsoluteUri);
        Assert.Equal(1, rules.RuleCount);
    }

    [Fact]
    public void A_group_with_no_rules_restricts_nothing_even_when_it_names_us() =>
        Assert.True(Allowed("User-agent: scrapepipeline-demo\n", "/anything"));

    [Fact]
    public void A_path_that_only_differs_by_query_is_still_matched_against_the_rule() =>
        Assert.False(Allowed("User-agent: *\nDisallow: /search", "/search?q=secret"));
}

/// <summary>
/// The status-code policy from RFC 9309 §3.3, plus the caching that makes "we ask each
/// origin once a day" a claim an auditor can check in the database.
/// </summary>
public class RobotsFetchingTests
{
    private const string Site = "https://shop.example/";
    private const string Robots = Site + "robots.txt";
    private const string Other = "https://other.example/";

    private readonly FixedClock _clock = new();
    private readonly FakeTransport _transport = new();
    private readonly InMemoryRobotsCache _cache = new();

    private void Answer(string robotsUrl, TransportResponse response) => _transport.RespondRobots(robotsUrl, response);

    private static TransportResponse RobotsText(string body) =>
        new(200, "text/plain", body, null, Responses.NoHeaders);

    private Task<RobotsRuleSet> Ask(string site) => Source().GetAsync(new Uri(site));

    private CachedRobotsPolicySource Source() =>
        new(_transport, _cache, _clock, "demo-bot");

    [Fact]
    public async Task One_run_never_asks_the_same_origin_twice()
    {
        Answer(Robots, RobotsText("User-agent: *\nDisallow: /admin"));
        var source = Source();

        Assert.False((await source.GetAsync(new Uri(Site))).CanFetch(new Uri(Site + "admin/x")));
        Assert.False((await source.GetAsync(new Uri(Site + "other"))).CanFetch(new Uri(Site + "admin/x")));
        Assert.False((await source.GetAsync(new Uri(Site + "third"))).CanFetch(new Uri(Site + "admin/x")));

        Assert.Single(_transport.RobotsRequests);
    }

    [Fact]
    public async Task A_run_that_restarts_does_not_re_ask_a_site_it_already_read()
    {
        // Same database, new process: a crawl that crashed at page 4,000 must not spend a
        // fresh request per host, and must obey the same answer it started with.
        Answer(Robots, RobotsText("User-agent: *\nDisallow: /admin"));
        Assert.False((await Ask(Site)).CanFetch(new Uri(Site + "admin/x")));

        var before = _transport.RobotsRequests.Count;
        var rules = await Ask(Site);

        Assert.Equal(before, _transport.RobotsRequests.Count);
        Assert.False(rules.CanFetch(new Uri(Site + "admin/x")));
    }

    [Fact]
    public async Task A_forbidden_answer_stays_forbidden_after_a_restart()
    {
        // The cached row has no body, so a restart that reads "no body" as "no rules"
        // turns a site that refused us into a free-for-all on the next process start.
        Answer(Robots, Responses.Status(403));
        Assert.True((await Ask(Site)).DenyEverything);

        var restarted = await Ask(Site);

        Assert.True(restarted.DenyEverything);
        Assert.Single(_transport.RobotsRequests);
    }

    [Fact]
    public async Task A_cached_answer_survives_the_process_but_expires_on_schedule()
    {
        Answer(Robots, RobotsText("User-agent: *\nDisallow: /admin"));
        await Ask(Site);

        _clock.Advance(TimeSpan.FromHours(23));
        await Ask(Site);
        Assert.Single(_transport.RobotsRequests);

        _clock.Advance(TimeSpan.FromHours(2));
        await Ask(Site);
        Assert.Equal(2, _transport.RobotsRequests.Count);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_forbidden_robots_txt_means_the_whole_site_is_off_limits(int status)
    {
        // They answered, and the answer was no. Reading that as "no rules" is how a
        // crawler turns an access control into a free-for-all.
        Answer(Robots, Responses.Status(status));
        var rules = await Ask(Site);

        Assert.True(rules.DenyEverything);
        Assert.False(rules.CanFetch(new Uri(Site + "anything")));
        Assert.Equal(CachedRobotsPolicySource.DefaultTtl, _cache.Saves.Single().Ttl);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(500)]
    public async Task A_missing_or_broken_robots_txt_restricts_nothing_and_is_retried_soon(int status)
    {
        Answer(Robots, Responses.Status(status));
        var rules = await Ask(Site);

        Assert.True(rules.CanFetch(new Uri(Site + "anything")));

        // A transient 500 must not freeze the policy for a day, and a site with no
        // robots.txt must not be re-probed on every page either.
        var ttl = _cache.Saves.Single().Ttl;
        Assert.Equal(CachedRobotsPolicySource.ErrorTtl, ttl);
        Assert.True(ttl < CachedRobotsPolicySource.DefaultTtl);

        _clock.Advance(ttl + TimeSpan.FromSeconds(1));
        await Ask(Site);
        Assert.Equal(2, _transport.RobotsRequests.Count);
    }

    [Fact]
    public async Task A_transport_that_throws_does_not_stop_the_crawl()
    {
        var source = new CachedRobotsPolicySource(new ThrowingFetcher(), _cache, _clock, "demo");
        var rules = await source.GetAsync(new Uri(Site));

        Assert.True(rules.CanFetch(new Uri(Site + "anything")));
        Assert.Equal(CachedRobotsPolicySource.ErrorTtl, _cache.Saves.Single().Ttl);
    }

    [Fact]
    public async Task A_cancellation_is_not_swallowed_as_a_missing_file()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new CachedRobotsPolicySource(new CancelledFetcher(), _cache, _clock, "demo")
                .GetAsync(new Uri(Site), cts.Token));

        Assert.Empty(_cache.Saves);
    }

    [Fact]
    public async Task Each_origin_gets_its_own_row_and_its_own_rules()
    {
        Answer(Robots, RobotsText("User-agent: *\nDisallow: /admin"));
        Answer(Other + "robots.txt", RobotsText("User-agent: *\nDisallow: /"));

        Assert.False((await Ask(Site)).CanFetch(new Uri(Site + "admin")));
        Assert.False((await Ask(Other)).CanFetch(new Uri(Other + "anything")));
        Assert.Equal(2, _transport.RobotsRequests.Count);
        Assert.Equal(2, _cache.Rows.Count);
    }

    [Fact]
    public async Task Robots_is_asked_for_the_scheme_and_host_only()
    {
        Answer(Robots, RobotsText("User-agent: *"));
        await Ask(Site + "catalogue/page?x=1");

        Assert.Equal(Robots, Assert.Single(_transport.RobotsRequests).AbsoluteUri);
    }

    private sealed class ThrowingFetcher : IRobotsFetcher
    {
        public Task<TransportResponse> FetchAsync(Uri robotsUrl, CancellationToken ct = default) =>
            throw new HttpRequestException("connection refused");
    }

    private sealed class CancelledFetcher : IRobotsFetcher
    {
        public Task<TransportResponse> FetchAsync(Uri robotsUrl, CancellationToken ct = default) =>
            ct.IsCancellationRequested
                ? Task.FromCanceled<TransportResponse>(ct)
                : Task.FromResult(RobotsText(string.Empty));
    }
}

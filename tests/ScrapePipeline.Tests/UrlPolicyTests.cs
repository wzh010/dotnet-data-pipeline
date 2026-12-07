using ScrapePipeline.Core.Urls;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// URL identity: which two spellings are one page. Every assertion here is a claim that
/// a duplicated fetch is wasted money, or that a "cleaned" URL is a page nobody serves.
/// </summary>
public class UrlPolicyTests
{
    private const string Page = "https://shop.example/catalogue/list?page=2";

    private static string Normalized(string href, string? basis = Page)
    {
        Assert.True(UrlNormalizer.TryNormalize(href, basis is null ? null : new Uri(basis), out var uri),
            $"expected \"{href}\" to be usable");
        return uri!.AbsoluteUri;
    }

    [Theory]
    [InlineData("book/dune/", "https://shop.example/catalogue/book/dune/")]
    [InlineData("/book/dune", "https://shop.example/book/dune")]
    [InlineData("../book/dune", "https://shop.example/book/dune")]
    [InlineData("./dune", "https://shop.example/catalogue/dune")]
    [InlineData("/a/../b", "https://shop.example/b")]
    [InlineData("?page=3", "https://shop.example/catalogue/list?page=3")]
    [InlineData("https://shop.example/book?x=1#top", "https://shop.example/book?x=1")]
    public void Relative_spelling_becomes_the_absolute_page_the_browser_would_fetch(string href, string expected) =>
        Assert.Equal(expected, Normalized(href));

    [Fact]
    public void A_literal_space_is_escaped_instead_of_mangling_the_path()
    {
        // "My Page.html" is a real filename on a real CMS. Turning the space into a bare
        // percent would ask the server for "%page.html" and blame the site for the 404.
        Assert.Equal("https://shop.example/catalogue/My%20Page.html", Normalized("/catalogue/My Page.html"));
    }

    [Fact]
    public void A_fragment_is_not_a_different_page()
    {
        Assert.Equal(Normalized("https://shop.example/a"), Normalized("https://shop.example/a#section-3"));
    }

    [Fact]
    public void A_default_port_is_not_part_of_the_url()
    {
        Assert.True(UrlNormalizer.TryNormalize("http://shop.example:80/a", null, out var explicitDefault));
        Assert.Equal("http://shop.example/a", explicitDefault!.AbsoluteUri);
    }

    [Fact]
    public void An_explicit_port_survives_because_it_is_a_different_site()
    {
        Assert.Equal("http://shop.example:8080/a", Normalized("http://shop.example:8080/a", basis: null));
        Assert.NotEqual(Normalized("http://shop.example:8080/a", basis: null), Normalized("http://shop.example/a", basis: null));
    }

    [Fact]
    public void Unreserved_escapes_are_decoded_and_reserved_ones_are_not()
    {
        // RFC 3986 §6.2.2.2: %7E and ~ are the same character. %2F and / are not: the
        // first is a literal slash inside one path segment.
        Assert.Equal("https://shop.example/~user", Normalized("https://shop.example/%7Euser", basis: null));
        Assert.Equal("https://shop.example/a%2Fb", Normalized("https://shop.example/a%2Fb", basis: null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mailto:someone@example.com")]
    [InlineData("javascript:void(0)")]
    [InlineData("ftp://files.example/pub/readme.txt")]
    [InlineData("data:text/html,<p>hi</p>")]
    [InlineData("https://user:secret@shop.example/admin")]
    public void Anything_that_is_not_a_fetchable_page_is_refused(string href)
    {
        Assert.False(UrlNormalizer.TryNormalize(href, new Uri(Page), out var uri));
        Assert.Null(uri);
    }

    [Fact]
    public void Credentials_in_a_url_are_refused_not_redacted()
    {
        // The password would otherwise end up in the queue, the page log, the CSV export
        // and whoever's screenshot of them.
        Assert.False(UrlNormalizer.TryNormalize("https://admin:p@ss@shop.example/x", new Uri(Page), out _));
    }

    [Fact]
    public void A_query_is_data_so_it_is_neither_reordered_nor_dropped()
    {
        Assert.NotEqual(Normalized("https://x/list?b=1&a=2", basis: null), Normalized("https://x/list?a=2&b=1", basis: null));
        Assert.NotEqual(Normalized("https://x/list?page=1", basis: null), Normalized("https://x/list", basis: null));
    }

    [Fact]
    public void A_bare_question_mark_is_the_same_page_as_no_query_at_all() =>
        Assert.Equal(Normalized("https://x/list", basis: null), Normalized("https://x/list?", basis: null));

    [Fact]
    public void Path_case_and_trailing_slash_are_kept_because_servers_distinguish_them()
    {
        Assert.NotEqual(Normalized("https://x/Blog", basis: null), Normalized("https://x/blog", basis: null));
        Assert.NotEqual(Normalized("https://x/blog", basis: null), Normalized("https://x/blog/", basis: null));
    }

    [Fact]
    public void The_host_is_case_insensitive_and_a_trailing_dot_is_nothing() =>
        Assert.Equal(Normalized("https://shop.example/a", basis: null), Normalized("https://SHOP.Example./a", basis: null));

    [Fact]
    public void Two_spellings_of_one_page_share_a_dedup_key_and_it_is_indexable()
    {
        Assert.True(UrlNormalizer.TryNormalize("https://shop.example/a/b/../c#x", null, out var one));
        Assert.True(UrlNormalizer.TryNormalize("https://shop.example/a/c", null, out var two));

        Assert.Equal(UrlNormalizer.DedupKey(one!), UrlNormalizer.DedupKey(two!));
        Assert.Matches("^[0-9a-f]{64}$", UrlNormalizer.DedupKey(one!));
    }

    [Theory]
    [InlineData("https://shop.example/a", "https://shop.example/b", false, true)]
    [InlineData("https://shop.example/a", "http://shop.example/b", false, false)]
    [InlineData("https://shop.example/a", "https://www.shop.example/b", false, false)]
    [InlineData("https://shop.example/a", "https://www.shop.example/b", true, true)]
    [InlineData("https://shop.example:8443/a", "https://shop.example/b", false, false)]
    [InlineData("https://shop.example/a", "https://other.example/b", false, false)]
    public void Origin_identity_follows_scheme_host_and_port(string a, string b, bool wwwAsSame, bool expected) =>
        Assert.Equal(expected, UrlNormalizer.IsSameOrigin(new Uri(a), new Uri(b), wwwAsSame));
}

/// <summary>The follow rules, and the glob they are expressed with.</summary>
public class LinkScoutTests
{
    private const string Page = "https://shop.example/catalogue/list";

    private static IReadOnlyList<DiscoveredLink> Discover(params string[] hrefs) =>
        LinkScout.Discover(new Uri(Page), 0, hrefs, new FollowRules { MaxDepth = 2 });

    [Fact]
    public void An_off_site_link_is_dropped_before_it_costs_a_request()
    {
        var links = Discover("https://cdn.example/logo.png", "https://shop.example/on-site");

        Assert.Equal("https://shop.example/on-site", Assert.Single(links).Url.AbsoluteUri);
    }

    [Fact]
    public void A_file_is_not_a_page()
    {
        var kept = Discover("/a/report.pdf", "/a/photo.jpg", "/a/script.js", "/a/page/", "/a/no-extension");

        Assert.Equal(
            new[] { "https://shop.example/a/page/", "https://shop.example/a/no-extension" },
            kept.Select(l => l.Url.AbsoluteUri).ToArray());
    }

    [Fact]
    public void A_deny_pattern_and_an_allow_prefix_both_narrow_the_crawl()
    {
        var rules = new FollowRules { MaxDepth = 3, DenyPathPatterns = ["/cart/*", "*/print"] };

        Assert.Empty(LinkScout.Discover(new Uri(Page), 0, ["/cart/checkout", "/book/1/print"], rules));

        var prefixed = new FollowRules { MaxDepth = 3, AllowPathPrefixes = ["/catalogue"] };
        var found = LinkScout.Discover(new Uri(Page), 0, ["/catalogue/book", "/account/orders"], prefixed);

        Assert.Equal("https://shop.example/catalogue/book", Assert.Single(found).Url.AbsoluteUri);
    }

    [Fact]
    public void Depth_is_measured_from_the_seed_and_stops_at_the_ceiling()
    {
        var links = LinkScout.Discover(new Uri(Page), 2, ["/next"], new FollowRules { MaxDepth = 2 });

        // MaxDepth 2 means depth 2 is the last page we read, so nothing below it is queued.
        Assert.Empty(links);
        Assert.Single(LinkScout.Discover(new Uri(Page), 1, ["/next"], new FollowRules { MaxDepth = 2 }));
    }

    [Fact]
    public void A_queued_link_is_recorded_one_level_below_the_page_that_had_it()
    {
        var link = Assert.Single(Discover("/deep/nested"));
        Assert.Equal(1, link.Depth);
    }

    [Fact]
    public void The_same_href_twice_on_one_page_is_one_url() =>
        Assert.Single(Discover("/book/dune", "/book/dune", "https://shop.example/book/dune"));

    [Fact]
    public void A_page_with_thousands_of_links_is_cut_off_rather_than_queued_wholesale()
    {
        var hrefs = Enumerable.Range(0, 500).Select(i => $"/p/{i}").ToArray();
        var links = LinkScout.Discover(new Uri(Page), 0, hrefs, new FollowRules { MaxDepth = 2, MaxLinksPerPage = 20 });

        Assert.Equal(20, links.Count);
    }

    [Fact]
    public void A_seed_with_no_parent_is_judged_against_itself_so_config_seeds_still_work()
    {
        var seed = new Uri("https://shop.example/");
        Assert.True(LinkScout.Allows(seed, seed, 0, new FollowRules()));
        Assert.False(LinkScout.Allows(new Uri("https://shop.example/x.zip"), seed, 0, new FollowRules()));
        Assert.False(LinkScout.Allows(new Uri("https://shop.example/x"), seed, 5, new FollowRules { MaxDepth = 2 }));
    }

    [Theory]
    [InlineData("/cart/*", "/cart/checkout", true)]
    [InlineData("/cart/*", "/wishlist", false)]
    [InlineData("*/print", "/a/b/print", true)]
    [InlineData("/exact", "/prefix/exact", true)]
    [InlineData("/exact", "/other", false)]
    [InlineData("/a?c", "/abc", true)]
    [InlineData("/a?c", "/abbc", false)]
    [InlineData("*", "/anything", true)]
    [InlineData("/CART/*", "/cart/x", true)]
    [InlineData("", "/anything", false)]
    public void Glob_is_a_substring_test_without_wildcards_and_a_bounded_one_with_them(string pattern, string path, bool expected) =>
        Assert.Equal(expected, Glob.IsMatch(pattern, path));
}

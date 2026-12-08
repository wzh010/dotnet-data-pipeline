using ScrapePipeline.Core;
using ScrapePipeline.Web;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// Recipe → rows, against inline HTML. Every fact here is a thing a real listing page
/// does to a value: formats it for a human, wraps it in a tag, writes the price with a
/// currency sign and a newline inside it, and links the next page as "?page=2".
/// </summary>
public class SelectorExtractorTests
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 5, 1, 9, 30, 0, TimeSpan.Zero);

    private const string PageUrl = "https://shop.example/catalogue/page-1.html";

    private const string Listing = """
        <html><body>
          <article class="product_pod">
            <h3><a href="detail/scotts-herostage.html" title="Scott's Heroic Age">Scott's <em>Heroic</em> Age</a></h3>
            <p class="price_color">£
              19.99</p>
            <p class="star-rating Three"></p>
            <p class="in-stock">  In stock
            </p>
            <img class="thumbnail" src="../media/books/94/948550743744.jpg">
            <span class="tag">science</span><span class="tag">fiction</span>
          </article>
          <article class="product_pod">
            <h3><a href="detail/torab.html" title="Torab">Torab</a></h3>
            <p class="price_color">£5.00</p>
            <a href="?page=2">next</a>
          </article>
        </body></html>
        """;

    private static FetchedPage Page(string html, string url = PageUrl, int depth = 1) =>
        new(new Uri(url), 200, "text/html", html, depth, Hashing.Sha256Hex(html), FetchedAt, TimeSpan.FromMilliseconds(40));

    private static FieldRule Field(
        string name,
        string selector = "",
        string? attribute = null,
        string? regex = null,
        int group = 0,
        FieldKind kind = FieldKind.Text,
        bool many = false,
        bool required = false,
        string? dateFormat = null) =>
        new()
        {
            Name = name,
            Selector = selector,
            Attribute = attribute,
            Regex = regex,
            Group = group,
            Kind = kind,
            Many = many,
            Required = required,
            DateFormat = dateFormat,
        };

    private static ScrapeProfile Profile(
        string itemSelector,
        string? keyField = null,
        IReadOnlyList<string>? extractPrefixes = null,
        params FieldRule[] fields) =>
        new()
        {
            Name = "shop",
            SeedUrls = ["https://shop.example/"],
            ExtractPathPrefixes = extractPrefixes ?? Array.Empty<string>(),
            Extract = new ExtractSection
            {
                ItemSelector = itemSelector,
                KeyField = keyField,
                Fields = fields,
            },
        };

    private static Task<ExtractResult> ExtractAsync(ScrapeProfile profile, string html = Listing, string url = PageUrl) =>
        new SelectorExtractor(profile).ExtractAsync(Page(html, url));

    [Fact]
    public async Task One_row_per_matched_card()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null, Field("title", "h3 a", "title")));

        Assert.Equal(2, result.Items.Count);
        Assert.Null(result.Diagnostic);
    }

    [Fact]
    public async Task An_attribute_is_read_instead_of_text_when_the_recipe_says_so()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("title", "h3 a", "title"),
            Field("heading", "h3")));

        var first = result.Items[0];

        // The title attribute is the clean name. Here they agree; on a card with a nested
        // span or a badge in the heading, only the attribute does.
        Assert.Equal("Scott's Heroic Age", first.Get("title"));
        Assert.Equal("Scott's Heroic Age", first.Get("heading"));
    }

    [Fact]
    public async Task A_price_wrapped_in_a_newline_still_matches_the_recipe_regex()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("price", "p.price_color", regex: "([0-9]+[.,][0-9]{2})", kind: FieldKind.Price)));

        // "£\n              19.99" is collapsed before the regex runs, which is the only
        // reason the pattern reaches the first card at all.
        Assert.Equal("19.99", result.Items[0].Get("price"));
        Assert.Equal("5.00", result.Items[1].Get("price"));
    }

    [Fact]
    public async Task The_currency_is_its_own_column_and_the_number_stays_numeric()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("price", "p.price_color", kind: FieldKind.Price),
            Field("currency", "p.price_color", kind: FieldKind.Currency)));

        Assert.Equal("19.99", result.Items[0].Get("price"));
        Assert.Equal("£", result.Items[0].Get("currency"));
        Assert.Equal("5.00", result.Items[1].Get("price"));
        Assert.Equal("£", result.Items[1].Get("currency"));
    }

    [Fact]
    public async Task A_many_field_becomes_one_column_joined_with_a_pipe()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("title", "h3 a", "title"),
            Field("tags", "span.tag", many: true)));

        Assert.Equal("science|fiction", result.Items[0].Get("tags"));
        Assert.Equal("science | fiction", result.Items[0].Values.First(v => v.Name == "tags").Raw);

        // The second card has no tags: null rather than an empty string, so a client can
        // tell "not tagged" from "tagged with nothing".
        Assert.Null(result.Items[1].Get("tags"));
    }

    [Fact]
    public async Task A_second_capture_group_is_selectable_and_the_first_is_the_default()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("rating", "p.star-rating", "class", regex: "star-rating\\s+(\\w+)"),
            Field("ratingExplicit", "p.star-rating", "class", regex: "(star-rating)\\s+(\\w+)", group: 2)));

        Assert.Equal("Three", result.Items[0].Get("rating"));
        Assert.Equal("Three", result.Items[0].Get("ratingExplicit"));
    }

    [Fact]
    public async Task A_url_field_is_resolved_against_the_page_that_carried_it()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("detailUrl", "h3 a", "href", kind: FieldKind.Url),
            Field("imageUrl", "img.thumbnail", "src", kind: FieldKind.Url),
            Field("next", "a[href^=\"?\"]", "href", kind: FieldKind.Url)));

        var first = result.Items[0];

        Assert.Equal("https://shop.example/catalogue/detail/scotts-herostage.html", first.Get("detailUrl"));
        Assert.Equal("https://shop.example/media/books/94/948550743744.jpg", first.Get("imageUrl"));

        // "?page=2" resolves against catalogue/page-1.html, not the site root. That is the
        // whole reason kind=url exists and raw hrefs are never stored.
        Assert.Equal("https://shop.example/catalogue/page-1.html?page=2", result.Items[1].Get("next"));
    }

    [Fact]
    public async Task A_missing_optional_field_is_null_with_no_raw_either()
    {
        // The title keeps the second card a row at all: a card whose every field is null
        // is not a row, which is a different rule with its own test below.
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("title", "h3 a", "title"),
            Field("availability", "p.in-stock")));

        var second = result.Items[1].Values.First(v => v.Name == "availability");

        Assert.Null(second.Value);
        Assert.Null(second.Raw);
    }

    [Fact]
    public async Task Text_padded_with_whitespace_is_collapsed_before_it_is_stored()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null, Field("availability", "p.in-stock")));

        Assert.Equal("In stock", result.Items[0].Get("availability"));
    }

    [Fact]
    public async Task A_regex_that_does_not_match_loses_the_value_but_keeps_the_raw()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("price", "p.price_color", regex: "^(USD) ([0-9.]+)$"),
            Field("title", "h3 a", "title")));

        var first = result.Items[0];

        Assert.Null(first.Get("price"));

        // The raw text is what tells the operator their regex was written for another
        // site's markup. Dropping it makes a broken recipe undiagnosable.
        Assert.Contains("19.99", first.Values.First(v => v.Name == "price").Raw, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_row_missing_a_required_field_is_dropped_not_stored_blank()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null,
            Field("availability", "p.in-stock", required: true),
            Field("title", "h3 a", "title")));

        // Only the first card has stock text. The second is a row whose shape changed, and
        // a table full of those looks like a table of products with no stock info.
        var item = Assert.Single(result.Items);
        Assert.Equal("Scott's Heroic Age", item.Get("title"));
    }

    [Fact]
    public async Task A_card_that_yields_no_values_at_all_is_not_a_row()
    {
        var result = await ExtractAsync(Profile("article.product_pod", null, null, Field("missing", "p.nope")));

        Assert.Empty(result.Items);
        Assert.NotEmpty(result.Links);
    }

    [Fact]
    public async Task An_empty_item_selector_means_the_page_is_one_row()
    {
        var result = await ExtractAsync(Profile("", null, null, Field("title", "h3 a", "title")));

        // A detail-page recipe: the document is the item and the field selectors run
        // against <html>, so the first match wins.
        var item = Assert.Single(result.Items);
        Assert.Equal("Scott's Heroic Age", item.Get("title"));
    }

    [Fact]
    public async Task Links_are_harvested_even_from_a_page_that_is_out_of_extract_scope()
    {
        var result = await ExtractAsync(
            Profile("article.product_pod", null, ["/product"], Field("title", "h3 a", "title")),
            url: "https://shop.example/authors/J-Scott-Bailey/page-1.html");

        Assert.Empty(result.Items);
        Assert.Equal("out of extract scope", result.Diagnostic);

        // The road system still gets walked. Refusing to follow links from a page that has
        // no rows ends the crawl on page one.
        Assert.Contains(result.Links, l => l.Url.AbsoluteUri.EndsWith("scotts-herostage.html", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_key_field_merges_one_book_seen_from_two_pages()
    {
        var keyed = Profile("article.product_pod", "title", null, Field("title", "h3 a", "title"));
        var unkeyed = Profile("article.product_pod", null, null, Field("title", "h3 a", "title"));

        const string other = "https://shop.example/guide/science.html";

        Assert.Equal(
            (await ExtractAsync(keyed)).Items[0].StableId,
            (await ExtractAsync(keyed, url: other)).Items[0].StableId);

        // Without keyField the identity falls back to "this page, this position", so the
        // same book discovered twice becomes two rows that never merge.
        Assert.NotEqual(
            (await ExtractAsync(unkeyed)).Items[0].StableId,
            (await ExtractAsync(unkeyed, url: other)).Items[0].StableId);
    }

    [Fact]
    public async Task A_date_is_normalised_and_an_unparseable_one_is_passed_through()
    {
        var result = await ExtractAsync(
            Profile("article.product_pod", null, null, Field("seen", "p.in-stock", kind: FieldKind.Date)),
            """
            <article class="product_pod"><p class="in-stock">May 3, 2026</p></article>
            <article class="product_pod"><p class="in-stock">coming soon</p></article>
            """);

        Assert.StartsWith("2026-05-03T00:00:00", result.Items[0].Get("seen"), StringComparison.Ordinal);

        // "coming soon" survives as text rather than becoming null: a date column that
        // silently drops the odd value hides that the recipe's format hint is wrong.
        Assert.Equal("coming soon", result.Items[1].Get("seen"));
    }

    [Fact]
    public async Task A_recipe_regex_that_blowed_up_costs_a_column_not_the_run()
    {
        // 2^40 backtracks against one second of match budget. Without the timeout the
        // crawl hangs on this page forever; with it, one column is null and the run moves
        // on, which is the difference between a bad field and a dead job.
        var html = $"""
            <article class="product_pod">
              <h1>{new string('a', 40)}b</h1>
              <h3><a href="x.html" title="Real title">Real title</a></h3>
            </article>
            """;

        var result = await ExtractAsync(
            Profile("article.product_pod", null, null,
                Field("code", "h1", regex: "(a+)+$"),
                Field("title", "h3 a", "title")),
            html);

        var item = Assert.Single(result.Items);
        Assert.Null(item.Get("code"));
        Assert.Equal("Real title", item.Get("title"));
    }

    [Fact]
    public async Task A_page_the_parser_cannot_read_is_repaired_not_fatal()
    {
        var result = await ExtractAsync(
            Profile("article.product_pod", null, null, Field("title", "h3 a", "title")),
            "<article class=\"product_pod\"><h3><a title=\"Unclosed\">");

        var item = Assert.Single(result.Items);
        Assert.Equal("Unclosed", item.Get("title"));
    }

    [Fact]
    public async Task A_selector_that_matches_nothing_says_so_in_the_diagnostic()
    {
        var result = await ExtractAsync(Profile("div.does_not_exist", null, null, Field("title", "h3")));

        Assert.Empty(result.Items);
        Assert.Contains("div.does_not_exist", result.Diagnostic, StringComparison.Ordinal);
    }
}

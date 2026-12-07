using ScrapePipeline.Core;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Web;

/// <summary>
/// A site recipe: what to fetch, and which parts of a page become which columns.
/// It is data rather than code so that the second and fifth and twentieth site a
/// client asks for is a JSON file, not a pull request.
/// <para>
/// Politeness is deliberately absent. Requests-per-second, retry budgets and the
/// database path are operator decisions — the same site must not be crawled at
/// 5 rps just because somebody edited the recipe. Those live in appsettings.json.
/// </para>
/// </summary>
public sealed class ScrapeProfile
{
    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>Where the crawl starts. Seeds are obeyed even if robots later blocks them.</summary>
    public IReadOnlyList<string> SeedUrls { get; init; } = [];

    public FollowRules Follow { get; init; } = new();

    public ExtractSection Extract { get; init; } = new();

    /// <summary>
    /// Only pages whose URL matches one of these prefixes are parsed for rows.
    /// Without it, a crawl of a listing site extracts the footer from every page it
    /// touches and the client's table fills with nulls that look like real data.
    /// </summary>
    public IReadOnlyList<string> ExtractPathPrefixes { get; init; } = [];

    public bool ShouldExtract(Uri url)
    {
        if (ExtractPathPrefixes.Count == 0)
            return true;

        foreach (var prefix in ExtractPathPrefixes)
        {
            if (url.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

public sealed class ExtractSection
{
    /// <summary>
    /// The repeating unit. One item per matched element: a product card, a job
    /// posting, a row. Empty means "the whole document is one item", which is what
    /// a detail page needs.
    /// </summary>
    public string ItemSelector { get; init; } = string.Empty;

    /// <summary>
    /// Field whose value identifies the row across runs. Null means the row is
    /// identified by its content, so a price change creates a second product — the
    /// classic way a first scrape "works" and then lies.
    /// </summary>
    public string? KeyField { get; init; }

    public IReadOnlyList<FieldRule> Fields { get; init; } = [];
}

public enum FieldKind
{
    /// <summary>Kept as collapsed text.</summary>
    Text,

    /// <summary>Run through <see cref="Core.PriceParser"/>; the column is numeric.</summary>
    Price,

    /// <summary>Normalised to ISO-8601 UTC when it parses, kept raw otherwise.</summary>
    Date,

    /// <summary>Digits only, for "12,345 in stock".</summary>
    Number,

    /// <summary>The currency symbol or code the price text carried, without the number.</summary>
    Currency,

    /// <summary>Resolved against the page URL; never a bare relative path.</summary>
    Url,
}

/// <summary>
/// One column. The order of operations is fixed and documented because it is the
/// thing people get wrong: select, read, trim, regex, coerce, validate.
/// </summary>
public sealed class FieldRule
{
    /// <summary>Column name in the output.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// CSS selector evaluated against the item element. Empty means the item
    /// element itself, which is how you read a class off the card you are on.
    /// </summary>
    public string Selector { get; init; } = string.Empty;

    /// <summary>
    /// Attribute to read instead of text. Two pseudo-attributes are supported
    /// because they are where the real data usually is: <c>text</c> (default) and
    /// any attribute name. AngleSharp's <c>GetAttribute</c> handles entities.
    /// </summary>
    public string? Attribute { get; init; }

    /// <summary>
    /// Applied to the trimmed raw value. Use the first capture group when there is
    /// one, so "£19.99" and "Price: £19.99 (incl. tax)" both yield "19.99".
    /// </summary>
    public string? Regex { get; init; }

    /// <summary>1-based capture group; 0 (the default) means "first group, else whole match".</summary>
    public int Group { get; init; }

    public FieldKind Kind { get; init; } = FieldKind.Text;

    /// <summary>Explicit <c>yyyy-MM-dd</c> style hint for dates too odd to guess.</summary>
    public string? DateFormat { get; init; }

    /// <summary>
    /// Match every element the selector finds and join the values with a pipe, for
    /// tags, categories and photos. Left false, one value per item.
    /// </summary>
    public bool Many { get; init; }

    /// <summary>
    /// A row missing this field is dropped rather than stored with a null, because a
    /// "product" with no title is a selector that broke, and a table full of those
    /// looks like a table full of products with no titles.
    /// </summary>
    public bool Required { get; init; }
}

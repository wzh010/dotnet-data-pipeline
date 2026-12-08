using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Text;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Web;

/// <summary>
/// Turns a page into rows and into the next URLs worth asking for, in one parse.
/// <para>
/// Link discovery happens even when the page is out of the extraction scope. That
/// asymmetry is the point: on a real site the category pages, the tag pages and the
/// "next" links are the road system, and refusing to walk the road because a page
/// has no products on it ends the crawl on page one.
/// </para>
/// </summary>
public sealed class SelectorExtractor : IExtractor
{
    private readonly ScrapeProfile _profile;
    private readonly HtmlParser _parser;
    private readonly Dictionary<string, Regex?> _patterns = new(StringComparer.Ordinal);

    public SelectorExtractor(ScrapeProfile profile)
    {
        _profile = profile;
        _parser = new HtmlParser();

        foreach (var field in profile.Extract.Fields)
        {
            _patterns[field.Name] = field.Regex is null
                ? null
                : new Regex(field.Regex, RegexOptions.CultureInvariant | RegexOptions.Compiled,
                    TimeSpan.FromSeconds(1));
        }
    }

    public async Task<ExtractResult> ExtractAsync(FetchedPage page, CancellationToken ct = default)
    {
        IHtmlDocument document;

        try
        {
            document = await _parser.ParseDocumentAsync(page.Body, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A page AngleSharp cannot read is data, not a crash: the run continues,
            // and the diagnostic says which URL was unreadable.
            return new ExtractResult([], [], $"parse failed: {ex.GetType().Name}: {ex.Message}");
        }

        var links = HarvestLinks(document, page);

        if (!_profile.ShouldExtract(page.Url))
            return new ExtractResult([], links, "out of extract scope");

        var items = ExtractItems(document, page);

        return new ExtractResult(
            items,
            links,
            items.Count == 0 ? $"no element matched \"{_profile.Extract.ItemSelector}\"" : null);
    }

    private IReadOnlyList<ExtractedItem> ExtractItems(IHtmlDocument document, FetchedPage page)
    {
        var roots = SelectRoots(document);
        var items = new List<ExtractedItem>(roots.Count);

        foreach (var root in roots)
        {
            var values = new List<ExtractedValue>(_profile.Extract.Fields.Count);
            var complete = true;

            foreach (var field in _profile.Extract.Fields)
            {
                var value = ValueReader.Read(root, field, page.Url, _patterns[field.Name]);
                values.Add(value);

                if (field.Required && string.IsNullOrWhiteSpace(value.Value))
                {
                    // Not a row with a hole in it: a row from a page whose shape
                    // changed. Keeping it is how a table ends up with 4,000 blank
                    // titles the client only notices on the third run.
                    complete = false;
                    break;
                }
            }

            if (!complete)
                continue;

            if (values.All(v => v.Value is null))
                continue;

            var key = _profile.Extract.KeyField is { Length: > 0 } keyName
                ? values.FirstOrDefault(v => v.Name == keyName).Value
                : null;

            var stable = Hashing.StableId(key, page.Url.AbsoluteUri + "|" + items.Count);
            var content = Hashing.ContentHash(values);

            items.Add(new ExtractedItem(stable, page.Url, page.Depth, values, content, page.FetchedAt));
        }

        return items;
    }

    private List<IElement> SelectRoots(IHtmlDocument document)
    {
        if (string.IsNullOrEmpty(_profile.Extract.ItemSelector))
        {
            // A detail page is one item: the whole document is the row.
            return document.DocumentElement is { } html
                ? [html]
                : [];
        }

        return document.QuerySelectorAll(_profile.Extract.ItemSelector).ToList();
    }

    private IReadOnlyList<DiscoveredLink> HarvestLinks(IHtmlDocument document, FetchedPage page)
    {
        var hrefs = new List<string>();

        foreach (var anchor in document.QuerySelectorAll("a[href]"))
        {
            var href = anchor.GetAttribute("href");
            if (!string.IsNullOrWhiteSpace(href))
                hrefs.Add(href);
        }

        // Depth, not page.Depth + 1: LinkScout owns that arithmetic so the rule and
        // the counter live in one place.
        return LinkScout.Discover(page.Url, page.Depth, hrefs, _profile.Follow);
    }
}

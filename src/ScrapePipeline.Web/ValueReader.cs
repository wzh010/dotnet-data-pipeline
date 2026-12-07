using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Text;
using ScrapePipeline.Core.Urls;

namespace ScrapePipeline.Web;

/// <summary>
/// One field, read from one element. The pipeline is: select, read, collapse, match,
/// coerce, blank-to-null. In that order, always — because each step exists to undo a
/// specific thing real HTML does to a value.
/// </summary>
internal static class ValueReader
{
    public const string ManySeparator = "|";

    public static ExtractedValue Read(IElement root, FieldRule field, Uri pageUrl, Regex? pattern)
    {
        if (!field.Many)
        {
            var node = string.IsNullOrEmpty(field.Selector)
                ? root
                : root.QuerySelector(field.Selector);

            return node is null
                ? new ExtractedValue(field.Name, null, null)
                : ReadOne(node, field, pageUrl, pattern);
        }

        // A product with three categories, a job with eight tags, a listing with six
        // photos: the plural case is most of the web. Flattening it into one column
        // with a separator keeps the schema flat, which is what the CSV export and a
        // client's spreadsheet both need.
        var values = new List<string>();
        string? raw = null;

        foreach (var node in Nodes(root, field))
        {
            var one = ReadOne(node, field, pageUrl, pattern);

            if (one.Value is { } value)
                values.Add(value);

            if (one.Raw is { } found)
                raw = raw is null ? found : raw + " " + ManySeparator + " " + found;
        }

        return values.Count == 0
            ? new ExtractedValue(field.Name, null, raw)
            : new ExtractedValue(field.Name, string.Join(ManySeparator, values), raw);
    }

    private static IEnumerable<IElement> Nodes(IElement root, FieldRule field) =>
        string.IsNullOrEmpty(field.Selector)
            ? [root]
            : root.QuerySelectorAll(field.Selector);

    private static ExtractedValue ReadOne(IElement node, FieldRule field, Uri pageUrl, Regex? pattern)
    {
        var raw = ReadRaw(node, field);
        if (raw is null)
            return new ExtractedValue(field.Name, null, null);

        // Collapse before the regex: "£\n        19.99" does not match "([0-9.]+)"
        // with whitespace still in it, and every site formats price text for a human
        // reading a page rather than a program reading a column.
        var collapsed = TextCleaner.Collapse(raw);
        var matched = collapsed;

        if (pattern is not null)
            matched = TryMatch(collapsed, pattern, field.Group);

        return new ExtractedValue(field.Name, Coerce(matched, field, pageUrl), raw);
    }

    private static string? ReadRaw(IElement node, FieldRule field)
    {
        if (field.Attribute is null || field.Attribute.Equals("text", StringComparison.OrdinalIgnoreCase))
            return node.TextContent;

        return node.GetAttribute(field.Attribute);
    }

    /// <summary>
    /// A recipe's regex runs against somebody else's text, which is the textbook
    /// setting for a quadratic blow-up. The Regex is built with a one-second match
    /// timeout, and a timeout is a null for that field rather than a dead crawl: one
    /// bad "(a+)+$" on page 3,412 should cost a column, not the run.
    /// </summary>
    private static string? TryMatch(string input, Regex pattern, int group)
    {
        try
        {
            var m = pattern.Match(input);
            return m.Success ? Group(m, group) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Group 0 is the whole match. When no group number was configured, take the first
    /// capture group if the pattern has one, so "£([0-9.,]+)" behaves the way whoever
    /// wrote it meant.
    /// </summary>
    private static string? Group(Match match, int configured)
    {
        if (configured > 0)
            return configured < match.Groups.Count ? match.Groups[configured].Value : null;

        return match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
    }

    private static string? Coerce(string? value, FieldRule field, Uri pageUrl) => value switch
    {
        null => null,
        _ => field.Kind switch
        {
            FieldKind.Price => Price(value),
            FieldKind.Number => Number(value),
            FieldKind.Currency => TextCleaner.NullIfBlank(PriceParser.DetectCurrency(value)),
            FieldKind.Date => Date(value, field.DateFormat),
            FieldKind.Url => Absolute(value, pageUrl),
            _ => TextCleaner.NullIfBlank(value),
        },
    };

    private static string? Price(string value)
    {
        // The parser infers the decimal convention from which separator comes last,
        // so "1.234,56" and "1,234.56" both land on the right number.
        var amount = PriceParser.Parse(value, PriceFormat.Auto);
        return amount is { } d ? d.ToString("0.00############", CultureInfo.InvariantCulture) : null;
    }

    private static string? Number(string value)
    {
        var builder = new StringBuilder(value.Length);
        var seenDot = false;

        foreach (var c in value)
        {
            if (char.IsDigit(c))
                builder.Append(c);
            else if (c is '.' or ',' && !seenDot && builder.Length > 0)
            {
                // "1,234" is a thousands separator and "1.234" may be either; taking
                // the first non-digit as the decimal point is the reading that
                // survives being wrong least badly for a count.
                builder.Append(c);
                seenDot = true;
            }
            else if (c == '-' && builder.Length == 0)
                builder.Append(c);
        }

        var text = builder.ToString().TrimEnd('.', ',').Replace(',', '.');

        return text.Length > 0
            && decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
            ? parsed.ToString("0.############", CultureInfo.InvariantCulture)
            : null;
    }

    private static string? Date(string value, string? format)
    {
        // Normalised when it parses; passed through when it does not. A date column
        // that silently drops anything unusual is worse than one that shows the
        // operator which pages their format hint is wrong about.
        return DateNormalizer.ToIso8601Utc(value, format) ?? TextCleaner.NullIfBlank(value);
    }

    private static string? Absolute(string href, Uri pageUrl)
    {
        // A link written as "?page=2" resolves against the page it was found on, which
        // is the whole point of kind=url and the reason raw hrefs are never stored.
        return UrlNormalizer.TryNormalize(href, pageUrl, out var absolute) && absolute is not null
            ? absolute.AbsoluteUri
            : null;
    }
}

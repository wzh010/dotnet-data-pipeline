using System.Globalization;
using System.Text;

namespace ScrapePipeline.Core.Text;

/// <summary>
/// Whitespace handling for values scraped out of HTML, where the source is always
/// formatted for a human reading the page and never for a program reading a column.
/// </summary>
public static class TextCleaner
{
    // Listed as escapes because half of them are invisible in a diff.
    private const char NoBreakSpace = '\u00A0';
    private const char EnSpace = '\u2002';
    private const char ThinSpace = '\u2009';
    private const char NarrowNoBreakSpace = '\u202F';

    /// Zero-width space: char.IsWhiteSpace reports false for it, and sites emit it.
    private const char ZeroWidthSpace = '\u200B';

    /// <summary>
    /// Invisible markers that carry no gap at all. A store writing "Book​Name" means
    /// "BookName"; turning the marker into a space would put a word break in a title
    /// that the reader never sees.
    /// </summary>
    private static bool IsInvisible(char c) =>
        c is ZeroWidthSpace or '\u200C' or '\u200D' or '\u2060' or '\uFEFF';

    public static bool IsScrapeSpace(char c) =>
        char.IsWhiteSpace(c)
        || c is NoBreakSpace or EnSpace or ThinSpace or NarrowNoBreakSpace or ZeroWidthSpace;

    public static string Collapse(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;

        var builder = new StringBuilder(raw.Length);
        var pendingSpace = false;

        foreach (var c in raw)
        {
            if (IsInvisible(c))
                continue;

            if (IsScrapeSpace(c))
            {
                // Leading whitespace is dropped, interior runs become one space.
                pendingSpace = pendingSpace || builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    public static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}

public enum PriceFormat
{
    /// <summary>
    /// Guess from the separator positions: one or two digits after the mark is a
    /// decimal, three is a thousands group. That makes "1.500" read as 1500, which is
    /// right almost everywhere except a site listing a weight — set the mode there.
    /// </summary>
    Auto,
    /// <summary>1,234.56</summary>
    DotIsDecimal,
    /// <summary>1.234,56</summary>
    CommaIsDecimal,
}

/// <summary>
/// "€ 1.299,00 " and "$1,299.00" both have to become 1299.00, and the difference
/// between them is one character. Guessing wrong here is how a price-monitoring job
/// reports that everything got a hundred times cheaper, so the mode is configurable
/// and the heuristic is covered by its own test.
/// </summary>
public static class PriceParser
{
    public static decimal? Parse(string? text, PriceFormat format = PriceFormat.Auto)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var kept = new StringBuilder(text.Length);
        var separators = 0;

        foreach (var c in text)
        {
            if (char.IsAsciiDigit(c))
            {
                kept.Append(c);
                continue;
            }

            if (c is '.' or ',')
            {
                separators++;
                kept.Append(c);
                continue;
            }

            // A slash is a date separator or a ratio, not price punctuation: tolerating it
            // turns "12/06/2026" into twelve million. A parenthesis is an accounting
            // negative, which is a sign this parser does not model.
            if (TextCleaner.IsScrapeSpace(c) || c is '€' or '$' or '£' or '¥' or '₩' or '₹')
                continue;

            // A letter means "from", "TBD" or "Call for price": not a number to store.
            return null;
        }

        if (kept.Length == 0)
            return null;

        var normalized = Normalize(kept.ToString(), separators, format);
        if (normalized is null)
            return null;

        return decimal.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>The symbol that was in the string, so the export can label its column.</summary>
    public static string? DetectCurrency(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        foreach (var c in text)
        {
            if (c is '€' or '$' or '£' or '¥' or '₩' or '₹')
                return c.ToString();
        }

        return null;
    }

    private static string? Normalize(string raw, int separators, PriceFormat format)
    {
        if (separators == 0)
            return raw;

        var cut = raw.LastIndexOfAny(['.', ',']);

        if (format != PriceFormat.Auto)
        {
            var groupMark = format == PriceFormat.DotIsDecimal ? "," : ".";
            var decimalMark = format == PriceFormat.DotIsDecimal ? "." : ",";

            // "1.234,56" under DotIsDecimal is a contradiction: a group mark sits after the
            // decimal mark, so one of the two is not what the recipe says it is. Returning
            // 1.23456 anyway is how a price monitor invents a discount out of a format flag.
            var lastGroup = raw.LastIndexOf(groupMark);
            var lastDecimal = raw.LastIndexOf(decimalMark);

            if (lastGroup >= 0 && lastDecimal >= 0 && lastGroup > lastDecimal)
                return null;

            return raw.Replace(groupMark, string.Empty).Replace(decimalMark, ".");
        }

        if (separators > 1)
        {
            // "1,234,567.89" and "1.234.567,89": everything before the last mark grouped.
            return raw[..cut].Replace(".", string.Empty).Replace(",", string.Empty)
                + "." + raw[(cut + 1)..];
        }

        var integerPart = raw[..cut];
        var fractionPart = raw[(cut + 1)..];

        // The tell is how many digits follow the mark: one or two is a decimal, three is
        // a thousands group. "1,5" is a price and "1,234" is a count; reading the second
        // as 1.234 is how a monitor reports that everything got a thousand times cheaper.
        return fractionPart.Length <= 2
            ? integerPart + "." + fractionPart
            : integerPart + fractionPart;
    }
}

/// <summary>
/// Every date the pipeline stores is UTC ISO 8601, because "2026-05-01",
/// "01.05.2026" and "May 1, 2026" all have to land in one sortable column.
/// </summary>
public static class DateNormalizer
{
    private static readonly string[] Formats =
    [
        "yyyy-MM-dd",
        "yyyy-MM-ddTHH:mm",
        "yyyy-MM-ddTHH:mm:ss",
        "yyyy-MM-ddTHH:mm:sszzz",
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd HH:mm:ss",
        "dd.MM.yyyy",
        "dd.MM.yyyy HH:mm",
        "dd.MM.yyyy HH:mm:ss",
        "dd/MM/yyyy",
        "dd/MM/yyyy HH:mm",
        "dd/MM/yyyy HH:mm:ss",
        "MM/dd/yyyy",
        "MM/dd/yyyy HH:mm",
        "MM/dd/yyyy HH:mm:ss",
        "yyyy/MM/dd",
        "d MMM yyyy",
        "MMM d, yyyy",
        "MMMM d, yyyy",
    ];

    public static DateTimeOffset? Parse(string? text, string? format = null)
    {
        var cleaned = TextCleaner.Collapse(text);
        if (cleaned.Length == 0)
            return null;

        if (format is not null
            && DateTimeOffset.TryParseExact(
                cleaned, format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var exact))
        {
            return exact.ToUniversalTime();
        }

        foreach (var candidate in Formats)
        {
            if (DateTimeOffset.TryParseExact(
                cleaned, candidate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return parsed.ToUniversalTime();
            }
        }

        // Only after the known shapes, so "01.02.2026" is not quietly read as
        // January 2nd by whatever culture the machine happens to be in.
        return DateTimeOffset.TryParse(
            cleaned, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var loose)
            ? loose.ToUniversalTime()
            : null;
    }

    /// <summary>Stored form: round-trippable, culture-free, sortable as text.</summary>
    public static string? ToIso8601Utc(string? text, string? format = null) =>
        Parse(text, format)?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}

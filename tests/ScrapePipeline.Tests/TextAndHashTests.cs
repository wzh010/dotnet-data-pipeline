using System.Globalization;
using ScrapePipeline.Core;
using ScrapePipeline.Core.Text;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// The whitespace rules of HTML. Every case here is something a real page does to a
/// value between the tag and the column.
/// </summary>
public class TextCleanerTests
{
    [Theory]
    [InlineData("£\n        19.99", "£ 19.99")]
    [InlineData("  hello   world  ", "hello world")]
    [InlineData("a\t\n  b", "a b")]
    [InlineData("Book\u200BName", "BookName")]
    [InlineData("a\u00A0b", "a b")]
    [InlineData("a\u2002\u2009b", "a b")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    public void Whitespace_runs_become_one_space_and_edges_become_none(string raw, string expected) =>
        Assert.Equal(expected, TextCleaner.Collapse(raw));

    [Fact]
    public void A_missing_value_collapses_to_empty_rather_than_throwing()
    {
        Assert.Equal(string.Empty, TextCleaner.Collapse(null!));
        Assert.Null(TextCleaner.NullIfBlank("   "));
        Assert.Null(TextCleaner.NullIfBlank(null!));
        Assert.Equal("x", TextCleaner.NullIfBlank("x"));
    }

    [Fact]
    public void A_non_breaking_space_is_whitespace_even_though_html_written_it_as_an_entity()
    {
        // &nbsp; is how a site writes "two columns inside one cell"; a title kept with it
        // intact compares unequal to the same title typed by a human.
        Assert.True(TextCleaner.IsScrapeSpace('\u00A0'));
        Assert.Equal("Add to basket", TextCleaner.Collapse("Add\u00A0to\u00A0basket"));
    }
}

/// <summary>
/// Price parsing, which is where a scraper quietly lies: "1.234,56" and "1,234.56" differ
/// by one character and by a factor of a thousand in the wrong reading.
/// </summary>
public class PriceParserTests
{
    private static decimal? Parse(string text) => PriceParser.Parse(text);

    [Theory]
    [InlineData("£1,234.56", "1234.56")]
    [InlineData("€ 1.299,00", "1299.00")]
    [InlineData("$19.99", "19.99")]
    [InlineData("19.99", "19.99")]
    [InlineData("1,234", "1234")]
    [InlineData("12,99", "12.99")]
    [InlineData("0,5", "0.5")]
    [InlineData("1 299", "1299")]
    [InlineData("£19.99 / month", null)]
    [InlineData("Call for price", null)]
    [InlineData("2026-05-01", null)]
    [InlineData("(£12.00)", null)]
    [InlineData("", null)]
    [InlineData("£", null)]
    public void A_price_becomes_a_number_or_becomes_nothing(string text, string? expected)
    {
        var parsed = Parse(text);

        if (expected is null)
        {
            Assert.Null(parsed);
            return;
        }

        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), parsed!.Value);
    }

    [Fact]
    public void Three_digits_after_a_separator_is_a_group_not_a_fraction()
    {
        // The failure mode this prevents is a monitor reporting that everything got a
        // thousand times cheaper because "1,234" was read as 1.234.
        Assert.Equal(1234m, Parse("1,234"));
        Assert.Equal(1234m, Parse("1.234"));
        Assert.Equal(1.23m, Parse("1,23"));
    }

    [Fact]
    public void Text_that_is_not_a_price_is_refused_rather_than_invented()
    {
        // A hyphen is either a minus or a date separator; neither is safe to read as a
        // number, and an empty cell is honest where -20260501 would not be.
        Assert.Null(Parse("-19.99"));
        Assert.Null(Parse("12/06/2026"));
        Assert.Null(Parse("NaN"));
    }

    [Theory]
    [InlineData("1.234,56", PriceFormat.CommaIsDecimal, "1234.56")]
    [InlineData("1,234.56", PriceFormat.DotIsDecimal, "1234.56")]
    [InlineData("1.234,56", PriceFormat.DotIsDecimal, null)]
    public void A_recipe_can_overrule_the_guess_when_the_site_is_ambiguous(string text, PriceFormat format, string? expected)
    {
        var parsed = PriceParser.Parse(text, format);

        // The explicit mode is not a hint: a wrong one produces nothing rather than a
        // number that looks right and is off by a thousand.
        Assert.Equal(expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture), parsed);
    }

    [Theory]
    [InlineData("£19.99", "£")]
    [InlineData("€ 1.299,00", "€")]
    [InlineData("19.99 USD", null)]
    [InlineData("Free", null)]
    [InlineData("¥1,000", "¥")]
    public void The_symbol_is_kept_so_the_column_can_be_labelled(string text, string? expected) =>
        Assert.Equal(expected, PriceParser.DetectCurrency(text));
}

/// <summary>Dates: one column, one format, and the ambiguity resolved by the recipe.</summary>
public class DateNormalizerTests
{
    [Theory]
    [InlineData("2026-05-01", 2026, 5, 1, 0)]
    [InlineData("01.05.2026", 2026, 5, 1, 0)]
    [InlineData("01/05/2026", 2026, 5, 1, 0)]
    [InlineData("1 May 2026", 2026, 5, 1, 0)]
    [InlineData("May 1, 2026", 2026, 5, 1, 0)]
    [InlineData("2026-05-01 14:30:00", 2026, 5, 1, 14)]
    [InlineData("  2026-05-01\n ", 2026, 5, 1, 0)]
    public void A_date_in_a_known_shape_lands_on_the_right_day(string text, int year, int month, int day, int hour)
    {
        var parsed = DateNormalizer.Parse(text);

        Assert.NotNull(parsed);
        Assert.Equal(year, parsed!.Value.Year);
        Assert.Equal(month, parsed.Value.Month);
        Assert.Equal(day, parsed.Value.Day);
        Assert.Equal(hour, parsed.Value.Hour);
        Assert.Equal(TimeSpan.Zero, parsed.Value.Offset);
    }

    [Fact]
    public void An_offset_in_the_source_is_carried_into_the_stored_utc()
    {
        var parsed = DateNormalizer.Parse("2026-05-01T14:30:00+02:00");

        // 14:30 in Berlin is 12:30 in the column. Losing the offset is how a "newest
        // first" sort starts showing yesterday's listings on top.
        Assert.Equal(12, parsed!.Value.Hour);
        Assert.Equal(TimeSpan.Zero, parsed.Value.Offset);
    }

    [Fact]
    public void An_explicit_format_outrules_the_ambiguous_default()
    {
        var asAmerican = DateNormalizer.Parse("01/05/2026", "MM/dd/yyyy");

        Assert.Equal(1, asAmerican!.Value.Month);
        Assert.Equal(5, asAmerican.Value.Day);
    }

    [Theory]
    [InlineData("not a date")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("2026-13-45")]
    public void A_date_that_is_not_a_date_stays_null(string text) =>
        Assert.Null(DateNormalizer.Parse(text));

    [Fact]
    public void The_stored_form_sorts_as_text_in_chronological_order()
    {
        var older = DateNormalizer.ToIso8601Utc("2026-05-01T23:00:00")!;
        var newer = DateNormalizer.ToIso8601Utc("02.05.2026 01:00:00")!;

        Assert.EndsWith("+00:00", older);
        Assert.StartsWith("2026-05-01T23:00:00", older);
        Assert.StartsWith("2026-05-02T01:00:00", newer);

        // This is the property the SQLite index depends on: ORDER BY on the text column
        // is ORDER BY on the time, with no date parsing in the query.
        Assert.True(string.CompareOrdinal(older, newer) < 0);
    }
}

/// <summary>The two identities a row has: which thing is it, and is this the same state.</summary>
public class HashingTests
{
    private static ExtractedValue Value(string name, string? value) => new(name, value, value);

    [Fact]
    public void The_same_values_always_hash_the_same_way()
    {
        var a = Hashing.ContentHash([Value("title", "Dune"), Value("price", "9.99")]);
        var b = Hashing.ContentHash([Value("title", "Dune"), Value("price", "9.99")]);

        Assert.Equal(a, b);
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void One_character_in_one_field_is_a_different_state() =>
        Assert.NotEqual(
            Hashing.ContentHash([Value("price", "9.99")]),
            Hashing.ContentHash([Value("price", "9.98")]));

    [Fact]
    public void Field_names_are_part_of_the_hash_so_a_repointed_selector_is_a_change()
    {
        // Selector moved from price to review count and the value happens to be "9": a
        // hash over values alone would call that unchanged and the row would rot quietly.
        Assert.NotEqual(
            Hashing.ContentHash([Value("price", "9")]),
            Hashing.ContentHash([Value("reviews", "9")]));
    }

    [Fact]
    public void An_absent_field_and_an_empty_one_are_not_the_same_state() =>
        Assert.NotEqual(
            Hashing.ContentHash([Value("price", null)]),
            Hashing.ContentHash([Value("price", "")]));

    [Fact]
    public void A_key_is_case_and_spacing_insensitive_so_one_product_is_one_row()
    {
        var expected = Hashing.StableId("the book", "https://x/1");

        Assert.Equal(expected, Hashing.StableId("  The Book ", "https://x/2"));
        Assert.Equal(expected, Hashing.StableId("The\n\tBook", "https://x/3"));

        // Five spaces and two spaces are the same title; a two-pass replace would have
        // left a double space in the longer one and split the product in two.
        Assert.Equal(expected, Hashing.StableId("The     Book", "https://x/4"));
    }

    [Fact]
    public void A_different_title_is_a_different_row() =>
        Assert.NotEqual(Hashing.StableId("Dune", "u"), Hashing.StableId("Dune 2", "u"));

    [Fact]
    public void With_no_key_the_identity_falls_back_to_the_page_not_the_product() =>
        Assert.Equal(Hashing.Sha256Hex("https://x/1"), Hashing.StableId(null, "https://x/1"));

    [Fact]
    public void The_body_hash_has_a_known_value_for_an_empty_body() =>
        // SHA-256 of the empty string: pinned so a change in hashing is visible rather
        // than a frontier that silently re-fetches every page after an upgrade.
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Hashing.Sha256Hex(null));
}

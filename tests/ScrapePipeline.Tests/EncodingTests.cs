using System.Text;
using ScrapePipeline.Http;
using Xunit;

namespace ScrapePipeline.Tests;

/// <summary>
/// Byte → string, in the order a browser uses. This is the least glamorous code in the
/// pipeline and the one most likely to silently put "Ã©" in a client's spreadsheet.
/// </summary>
public class EncodingDetectionTests
{
    private const string Cafe = "café";

    private static readonly byte[] Utf8 = Encoding.UTF8.GetBytes(Cafe);
    private static readonly byte[] Latin1 = [0x63, 0x61, 0x66, 0xE9];

    [Fact]
    public void A_declared_charset_is_used_even_when_the_bytes_are_not_utf8() =>
        Assert.Equal(Cafe, EncodingDetection.Decode(Latin1, "iso-8859-1"));

    [Fact]
    public void A_byte_order_mark_beats_a_header_that_disagrees_with_it()
    {
        var withBom = new byte[3 + Utf8.Length];
        Encoding.UTF8.GetPreamble().CopyTo(withBom, 0);
        Utf8.CopyTo(withBom, 3);

        // The server said Latin-1 and the file says UTF-8. The mark is in the bytes, so
        // it wins — and reading it as Latin-1 would have produced "cafã©" forever.
        var text = EncodingDetection.Decode(withBom, "iso-8859-1");

        Assert.Equal(Cafe, text);
        Assert.DoesNotContain("ï", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_header_beats_a_meta_tag_that_disagrees_with_it()
    {
        var html = Encoding.Latin1.GetBytes("<meta charset=\"utf-8\">" + Cafe);

        Assert.Equal("<meta charset=\"utf-8\">" + Cafe, EncodingDetection.Decode(html, "iso-8859-1"));
    }

    [Fact]
    public void With_nothing_in_the_header_the_meta_tag_is_asked()
    {
        var html = Encoding.Latin1.GetBytes("<html><head><meta charset=\"iso-8859-1\"></head><body>" + Cafe);

        Assert.Contains(Cafe, EncodingDetection.Decode(html, null), StringComparison.Ordinal);
    }

    [Fact]
    public void Undeclared_valid_utf8_is_read_as_utf8() =>
        Assert.Equal(Cafe, EncodingDetection.Decode(Utf8, null));

    [Fact]
    public void Undeclared_invalid_utf8_becomes_latin1_so_the_damage_is_visible()
    {
        var text = EncodingDetection.Decode(Latin1, null);

        // "cafÃ©" style wrong is deliberate: a replacement character per odd byte reads as
        // missing data, and the operator stops trusting the column instead of the recipe.
        Assert.DoesNotContain("\uFFFD", text, StringComparison.Ordinal);
        Assert.Equal(4, text.Length);
    }

    [Fact]
    public void A_mislabelled_page_costs_a_character_not_the_run()
    {
        // Declared UTF-8, delivered Latin-1. The decoder uses the replacement fallback, so
        // the crawl stores one odd glyph instead of throwing on a live site.
        var text = EncodingDetection.Decode(Latin1, "utf-8");

        Assert.StartsWith("caf", text, StringComparison.Ordinal);
        Assert.Contains("\uFFFD", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Utf16_is_recognised_from_its_mark()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(Cafe)).ToArray();

        Assert.Equal(Cafe, EncodingDetection.Decode(bytes, null));
        Assert.Equal(Encoding.Unicode, EncodingDetection.FromByteOrderMark(bytes));
    }

    [Fact]
    public void No_bytes_is_no_text_rather_than_an_exception() =>
        Assert.Equal(string.Empty, EncodingDetection.Decode([], null));

    [Theory]
    [InlineData("utf-8")]
    [InlineData(" UTF-8 ")]
    [InlineData("\"utf-8\"")]
    [InlineData("iso-8859-1")]
    public void A_charset_name_the_runtime_knows_is_accepted(string name) =>
        Assert.NotNull(EncodingDetection.FromContentTypeCharset(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("utf-9")]
    [InlineData("x-sjis")]
    [InlineData("unknown-8bit")]
    public void A_charset_name_that_is_missing_or_unbacked_is_no_declaration(string? name) =>
        Assert.Null(EncodingDetection.FromContentTypeCharset(name));

    [Theory]
    [InlineData("<meta charset=\"utf-8\">")]
    [InlineData("<meta charset='utf-8'>")]
    [InlineData("<meta charset=utf-8>")]
    [InlineData("<meta CHARSET=\"utf-8\">")]
    [InlineData("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\">")]
    public void Every_way_a_page_declares_its_charset_is_understood(string html) =>
        Assert.NotNull(EncodingDetection.FromMetaCharset(Encoding.ASCII.GetBytes(html)));

    [Theory]
    [InlineData("<html><head><title>nothing</title>")]
    [InlineData("<meta charset>")]
    [InlineData("<meta charset=>")]
    [InlineData("<meta charset \"utf-8\">")]
    public void A_page_that_does_not_declare_is_answered_with_null(string html) =>
        Assert.Null(EncodingDetection.FromMetaCharset(Encoding.ASCII.GetBytes(html)));

    [Fact]
    public void A_charset_declared_past_the_first_two_kilobytes_is_not_found()
    {
        // Browsers stop looking early and so does this; a document with a huge inline blob
        // before the tag is treated as undeclared, which is the same answer a browser gives.
        var html = new string('a', 4000) + "<meta charset=\"utf-8\">";

        Assert.Null(EncodingDetection.FromMetaCharset(Encoding.ASCII.GetBytes(html)));
    }
}

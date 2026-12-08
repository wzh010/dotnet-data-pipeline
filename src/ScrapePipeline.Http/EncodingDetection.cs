using System.Text;

namespace ScrapePipeline.Http;

/// <summary>
/// Turning response bytes into a string, which is the least glamorous thing that
/// breaks a scrape. Real pages lie about their encoding in three different ways,
/// so the answer is sought in the same order a browser seeks it: the HTTP header,
/// then a byte-order mark, then the meta tag, then a strict-UTF-8 guess, then
/// Latin-1, which never throws because every byte sequence is legal in it.
/// </summary>
public static class EncodingDetection
{
    /// <summary>How far into a document a browser will look for a meta charset.</summary>
    private const int MetaSearchBytes = 2048;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static Encoding? FromContentTypeCharset(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset))
            return null;

        var name = charset.Trim().TrimStart('"').TrimEnd('"').Trim();
        if (name.Length == 0)
            return null;

        try
        {
            // The replacement fallbacks matter: a decoder that throws turns a
            // mislabelled page into a failed crawl instead of one odd character. The
            // decoder's replacement is spelled out because the default is '?', which is
            // indistinguishable from a question mark the page really contained.
            return Encoding.GetEncoding(
                name,
                EncoderFallback.ReplacementFallback,
                new DecoderReplacementFallback("\uFFFD"));
        }
        catch (ArgumentException)
        {
            // A name this runtime has no encoding for: "x-sjis", "unknown-8bit", anything a
            // CMS invented. Answering null is the polite failure — the caller falls through
            // to the BOM, the meta tag, and a strict UTF-8 test instead.
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public static Encoding? FromByteOrderMark(ReadOnlySpan<byte> bytes)
    {
        if (StartsWith(bytes, [0xEF, 0xBB, 0xBF]))
            return Encoding.UTF8;
        if (StartsWith(bytes, [0xFF, 0xFE]))
            return Encoding.Unicode;
        if (StartsWith(bytes, [0xFE, 0xFF]))
            return Encoding.BigEndianUnicode;
        return null;
    }

    /// <summary>
    /// Finds <c>&lt;meta charset="x"&gt;</c> or <c>&lt;meta http-equiv="Content-Type" content="text/html; charset=x"&gt;</c>
    /// by scanning the leading bytes as ASCII. At this point the document might not
    /// be UTF-8, which is exactly why a non-ASCII byte ends the search instead of
    /// being decoded and guessed at.
    /// </summary>
    public static Encoding? FromMetaCharset(ReadOnlySpan<byte> bytes)
    {
        var limit = Math.Min(bytes.Length, MetaSearchBytes);
        var window = bytes[..limit];

        var at = IndexOfAscii(window, "charset");
        if (at < 0)
            return null;

        // Walk past "charset", optional whitespace, "=" and the opening quote.
        var i = at + "charset".Length;
        while (i < window.Length && (window[i] is (byte)' ' or (byte)'\t'))
            i++;

        if (i >= window.Length || window[i] != (byte)'=')
            return null;

        i++;
        while (i < window.Length && (window[i] is (byte)' ' or (byte)'\t'))
            i++;

        var quote = (byte)0;
        if (i < window.Length && (window[i] == (byte)'"' || window[i] == (byte)'\''))
        {
            quote = window[i];
            i++;
        }

        var start = i;
        while (i < window.Length)
        {
            var c = window[i];
            var terminator = quote == 0
                ? c is (byte)'"' or (byte)'\'' or (byte)'>' or (byte)';' or (byte)' ' or (byte)'\t'
                : c == quote;

            if (terminator)
                break;

            i++;
        }

        if (i == start)
            return null;

        return FromContentTypeCharset(Encoding.ASCII.GetString(window[start..i]));
    }

    /// <summary>
    /// The ordered answer. <paramref name="contentTypeCharset"/> is the charset
    /// parameter from the HTTP header, if the server sent one.
    /// </summary>
    public static string Decode(byte[] bytes, string? contentTypeCharset)
    {
        if (bytes.Length == 0)
            return string.Empty;

        // A declared charset loses to a BOM only when they disagree, which browsers
        // resolve in favour of the BOM; the ordering here follows them.
        var declared = FromContentTypeCharset(contentTypeCharset);
        var bom = FromByteOrderMark(bytes);

        if (bom is not null)
            return DecodeWithoutPreamble(bom, bytes);

        if (declared is not null)
            return declared.GetString(bytes);

        if (FromMetaCharset(bytes) is { } meta)
            return meta.GetString(bytes);

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8 and nothing claimed otherwise. Latin-1 reads the bytes as
            // they are: "Ã©" instead of "é", which is visibly wrong rather than
            // silently replaced with U+FFFD everywhere.
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>
    /// GetString decodes the mark along with the text, so a decoder that trusted the
    /// mark has to step over it — otherwise every scraped title starts with U+FEFF.
    /// </summary>
    private static string DecodeWithoutPreamble(Encoding bom, byte[] bytes)
    {
        var skip = bom.GetPreamble().Length;
        return bom.GetString(bytes, skip, bytes.Length - skip);
    }

    private static bool StartsWith(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> prefix) =>
        bytes.Length >= prefix.Length && bytes[..prefix.Length].SequenceEqual(prefix);

    private static int IndexOfAscii(ReadOnlySpan<byte> bytes, string needle)
    {
        Span<byte> pattern = stackalloc byte[needle.Length];
        for (var i = 0; i < needle.Length; i++)
            pattern[i] = (byte)char.ToLowerInvariant(needle[i]);

        for (var i = 0; i <= bytes.Length - pattern.Length; i++)
        {
            var hit = true;
            for (var j = 0; j < pattern.Length; j++)
            {
                var c = bytes[i + j];
                if (c >= (byte)'A' && c <= (byte)'Z')
                    c += 32;

                if (c != pattern[j])
                {
                    hit = false;
                    break;
                }
            }

            if (hit)
                return i;
        }

        return -1;
    }
}

using System.Security.Cryptography;
using System.Text;

namespace ScrapePipeline.Core;

/// <summary>
/// The two hashes the pipeline stores. Both are SHA-256 hex, both are cheap, and
/// neither is a security claim: they exist so "have I seen this" and "did this row
/// change" are single-column comparisons instead of a diff somebody runs by hand.
/// </summary>
public static class Hashing
{
    public static string Sha256Hex(string? text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Hash of the extracted values in declaration order, with the field names
    /// included. Names go in so that repointing a selector from the price to the
    /// review count is a change to the row rather than a row that looks identical.
    /// Nulls are written as a marker rather than skipped, because "the field was
    /// absent" and "the field was empty" arriving at the same hash hides a broken
    /// selector.
    /// </summary>
    public static string ContentHash(IReadOnlyList<ExtractedValue> values)
    {
        var builder = new StringBuilder(values.Count * 24);

        foreach (var value in values)
        {
            builder.Append(value.Name).Append('=');

            if (value.Value is null)
                builder.Append("<null>");
            else
                builder.Append(value.Value);

            builder.Append('\n');
        }

        return Sha256Hex(builder.ToString());
    }

    /// <summary>
    /// The identity of a row. Given a key value (a title, an SKU, a permalink) it is
    /// normalised so that trailing whitespace and a stray capital letter do not
    /// create a second product; with no key it falls back to the content hash, which
    /// means "this exact page state", and duplicates are then possible by design.
    /// </summary>
    public static string StableId(string? key, string fallbackSource)
    {
        if (string.IsNullOrWhiteSpace(key))
            return Sha256Hex(fallbackSource);

        var builder = new StringBuilder(key.Length);
        foreach (var c in key.Trim())
        {
            if (char.IsWhiteSpace(c))
                builder.Append(' ');
            else
                builder.Append(char.ToLowerInvariant(c));
        }

        // Collapse the runs of spaces that newlines and tabs leave behind, then hash:
        // a fixed-length id keeps the schema and the CSV boring in the good way.
        // Collapse every run of spaces before hashing: a title ending in "\n   " and one
        // ending in a bare space are the same product, and a stable id that notices the
        // difference is two rows for one item.
        var normalized = builder.ToString();
        while (normalized.Contains("  ", StringComparison.Ordinal))
            normalized = normalized.Replace("  ", " ");

        return Sha256Hex(normalized.Trim());
    }
}

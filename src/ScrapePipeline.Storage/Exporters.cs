using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScrapePipeline.Storage;

/// <summary>
/// The part a client actually opens. Both writers stream: the run that produced
/// 300,000 rows should not need 300,000 rows in memory to hand over a file.
/// </summary>
public static class Exporters
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<int> WriteCsvAsync(string path, SqliteItemStore store, CancellationToken ct = default)
    {
        var fields = await store.FieldNamesAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        // BOM on purpose: scraped text is full of £ and é, and a BOM-less UTF-8 CSV
        // opened by double-click in Excel arrives as mojibake every single time.
        await using var file = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var header = new List<string>(fields.Count + 6);
        header.AddRange(fields);
        header.AddRange(["_source_url", "_depth", "_first_seen_utc", "_last_seen_utc", "_changed_utc", "_times_seen"]);

        await file.WriteAsync(BuildLine(header));

        var rows = 0;
        await foreach (var row in store.ReadAllAsync(ct))
        {
            var values = ReadValues(row.ValuesJson, fields);
            var line = new List<string>(header.Count);
            line.AddRange(values);
            line.Add(row.SourceUrl);
            line.Add(row.Depth.ToString(CultureInfo.InvariantCulture));
            line.Add(row.FirstSeenAt);
            line.Add(row.LastSeenAt);
            line.Add(row.ChangedAt ?? string.Empty);
            line.Add(row.TimesSeen.ToString(CultureInfo.InvariantCulture));

            await file.WriteAsync(BuildLine(line));
            rows++;
        }

        return rows;
    }

    public static async Task<int> WriteJsonAsync(string path, SqliteItemStore store, CancellationToken ct = default)
    {
        var fields = await store.FieldNamesAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        await using var file = new StreamWriter(path, append: false, new UTF8Encoding(false));
        await file.WriteAsync("[");

        var rows = 0;
        await foreach (var row in store.ReadAllAsync(ct))
        {
            if (rows > 0)
                await file.WriteAsync(",");

            var record = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, value) in fields.Zip(ReadValues(row.ValuesJson, fields)))
                record[name] = EmptyToNull(value);

            record["_source_url"] = row.SourceUrl;
            record["_stable_id"] = row.StableId;
            record["_first_seen_utc"] = row.FirstSeenAt;
            record["_last_seen_utc"] = row.LastSeenAt;
            record["_changed_utc"] = row.ChangedAt;
            record["_times_seen"] = row.TimesSeen.ToString(CultureInfo.InvariantCulture);

            // A blank is an absent value, and the JSON contract is that an absent value is
            // absent: `"price": null` makes every consumer handle two empty shapes.
            foreach (var blank in record.Where(pair => pair.Value is null).Select(pair => pair.Key).ToList())
                record.Remove(blank);

            await file.WriteAsync(JsonSerializer.Serialize(record, Pretty));
            rows++;
        }

        await file.WriteAsync("]");
        return rows;
    }

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static List<string> ReadValues(string valuesJson, IReadOnlyList<string> fields)
    {
        var byName = new Dictionary<string, string?>(StringComparer.Ordinal);

        try
        {
            using var doc = JsonDocument.Parse(valuesJson);
            foreach (var value in doc.RootElement.EnumerateArray())
            {
                var name = value.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (name is null)
                    continue;

                byName[name] = value.TryGetProperty("value", out var v) && v.ValueKind != JsonValueKind.Null
                    ? v.GetString()
                    : null;
            }
        }
        catch (JsonException)
        {
            // A row written by an older run, or truncated by an interrupted write.
            // Export the metadata columns and leave the values blank rather than
            // refusing to produce a file at all.
        }

        return fields.Select(f => byName.TryGetValue(f, out var v) ? v ?? string.Empty : string.Empty).ToList();
    }

    /// <summary>
    /// RFC 4180 quoting plus the guard that matters when the cells came off the
    /// internet: a value beginning with =, +, @ or a tab is a formula to Excel, so a
    /// page that says "=HYPERLINK(...)" in a product name becomes a click-away when
    /// the client opens the CSV. Prefixing with an apostrophe keeps it as text.
    /// </summary>
    private static string BuildLine(IEnumerable<string?> cells)
    {
        var builder = new StringBuilder();
        var first = true;

        foreach (var cell in cells)
        {
            if (!first)
                builder.Append(',');

            first = false;
            builder.Append(Escape(cell));
        }

        builder.Append("\r\n");
        return builder.ToString();
    }

    private static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var text = Sanitize(value);
        if (text.Length == 0)
            return string.Empty;

        var needsQuotes = text.Contains(',') || text.Contains('"') || text.Contains('\r') || text.Contains('\n')
            || text[0] == ' '
            || text[^1] == ' ';

        if (text[0] is '=' or '+' or '-' or '@')
        {
            // Only when it is genuinely unquoted-looking; a formula guard on a quoted
            // numeric column would just be a wrong number.
            needsQuotes = true;
            text = "'" + text;
        }

        if (!needsQuotes)
            return text;

        return '"' + text.Replace("\"", "\"\"") + '"';
    }

    /// <summary>Control characters in the middle of a cell break every CSV reader downstream.</summary>
    private static string Sanitize(string value)
    {
        var any = false;
        foreach (var c in value)
        {
            if (char.IsControl(c) && c is not '\r' and not '\n')
            {
                any = true;
                break;
            }
        }

        if (!any)
            return value.Replace("\r\n", "\n");

        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (c is '\r' or '\n')
            {
                if (builder.Length == 0 || builder[^1] != '\n')
                    builder.Append('\n');

                continue;
            }

            builder.Append(char.IsControl(c) ? ' ' : c);
        }

        return builder.ToString();
    }
}

using System.Text.Json;
using Dapper;
using ScrapePipeline.Core;

namespace ScrapePipeline.Storage;

/// <summary>
/// Rows in, with the answer to the only question that makes a repeated scrape
/// useful: was this row new, or did it change?
/// <para>
/// Identity is <c>stable_id</c> (unique), and change is <c>content_hash</c>. So a
/// product that moved to a new URL keeps its row, and a product whose price moved
/// gets one row with <c>changed_at</c> set plus an <c>item_change</c> history line
/// holding the value that was replaced — the one the item row no longer has.
/// The alternative — one row per URL per run — is the table that grows forever and
/// answers nothing.
/// </para>
/// </summary>
public sealed class SqliteItemStore : IItemStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly SqliteDatabase _db;

    public SqliteItemStore(SqliteDatabase db) => _db = db;

    public async Task<ItemWrite> UpsertAsync(ExtractedItem item, CancellationToken ct = default)
    {
        var values = JsonSerializer.Serialize(item.Values, Json);
        var seen = Schema.Timestamp(item.ExtractedAt);

        var existing = await _db.Connection.QueryFirstOrDefaultAsync<ExistingRow>(new CommandDefinition(
            "SELECT content_hash AS ContentHash, values_json AS ValuesJson FROM item WHERE stable_id = $id",
            new { id = item.StableId },
            cancellationToken: ct));

        if (existing is null)
        {
            await _db.Connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO item (stable_id, source_url, depth, content_hash, values_json,
                                  first_seen_at, last_seen_at, changed_at, times_seen)
                VALUES ($id, $url, $depth, $hash, $values, $seen, $seen, NULL, 1)
                """,
                new
                {
                    id = item.StableId,
                    url = item.SourceUrl.AbsoluteUri,
                    depth = item.Depth,
                    hash = item.ContentHash,
                    values,
                    seen,
                },
                cancellationToken: ct));

            return new ItemWrite(IsNew: true, Changed: false);
        }

        var changed = !string.Equals(existing.ContentHash, item.ContentHash, StringComparison.Ordinal);

        if (changed)
        {
            // The history row carries the value being superseded, not the one arriving:
            // the item row already holds the new one. Logging the new value would make
            // "what did this cost last week" unanswerable for the most recent change,
            // which is the only change anybody asks about.
            await _db.Connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO item_change (stable_id, values_json, changed_at)
                VALUES ($id, $previous, $seen)
                """,
                new { id = item.StableId, previous = existing.ValuesJson, seen },
                cancellationToken: ct));

            await _db.Connection.ExecuteAsync(new CommandDefinition("""
                UPDATE item
                   SET content_hash = $hash,
                       values_json = $values,
                       source_url = $url,
                       last_seen_at = $seen,
                       changed_at = $seen,
                       times_seen = times_seen + 1
                 WHERE stable_id = $id
                """,
                new
                {
                    id = item.StableId,
                    url = item.SourceUrl.AbsoluteUri,
                    hash = item.ContentHash,
                    values,
                    seen,
                },
                cancellationToken: ct));
        }
        else
        {
            // The URL still moves even when nothing else did: a product that changed
            // address keeps its row, and that row has to point at where it is now.
            await _db.Connection.ExecuteAsync(new CommandDefinition("""
                UPDATE item
                   SET source_url = $url,
                       last_seen_at = $seen,
                       times_seen = times_seen + 1
                 WHERE stable_id = $id
                """,
                new { id = item.StableId, url = item.SourceUrl.AbsoluteUri, seen },
                cancellationToken: ct));
        }

        return new ItemWrite(IsNew: false, Changed: changed);
    }

    public async Task<int> CountAsync(CancellationToken ct = default) =>
        await _db.Connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM item", cancellationToken: ct));

    /// <summary>Field names in declaration order, taken from the stored JSON: what a CSV header should be.</summary>
    public async Task<IReadOnlyList<string>> FieldNamesAsync(CancellationToken ct = default)
    {
        var json = await _db.Connection.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT values_json FROM item ORDER BY id LIMIT 1", cancellationToken: ct));

        if (json is null)
            return [];

        try
        {
            return JsonDocument.Parse(json).RootElement.EnumerateArray()
                .Select(v => v.GetProperty("name").GetString() ?? string.Empty)
                .Where(n => n.Length > 0)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Everything, for export. Streaming a million rows into a List is how a 512 MB container dies.</summary>
    public async IAsyncEnumerable<ExportRow> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var cmd = _db.Connection.CreateCommand();
        cmd.CommandText = "SELECT stable_id, source_url, depth, content_hash, values_json, first_seen_at, last_seen_at, changed_at, times_seen FROM item ORDER BY id";

        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct);
        while (await reader.ReadAsync(ct))
        {
            yield return new ExportRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetInt32(8));
        }
    }

    private sealed class ExistingRow
    {
        public string ContentHash { get; set; } = string.Empty;
        public string ValuesJson { get; set; } = string.Empty;
    }
}

public readonly record struct ExportRow(
    string StableId,
    string SourceUrl,
    int Depth,
    string ContentHash,
    string ValuesJson,
    string FirstSeenAt,
    string LastSeenAt,
    string? ChangedAt,
    int TimesSeen);

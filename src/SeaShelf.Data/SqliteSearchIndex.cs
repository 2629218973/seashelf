using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class SqliteSearchIndex(IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate) : ISearchIndex
{
    private const int LikeLimit = 200;

    public async Task<SearchPage> QueryAsync(string keyword, ItemTypeMask types, int limit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(keyword);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        ct.ThrowIfCancellationRequested();
        var term = keyword.Trim();
        types &= ItemTypeMask.All;
        if (term.Length == 0 || types == ItemTypeMask.None)
            return new SearchPage([], 0);

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        if (term.EnumerateRunes().Take(3).Count() >= 3 && await SearchStorage.IsReadyAsync(db, ct).ConfigureAwait(false))
        {
            try
            {
                return await QueryCoreAsync(db, term, types, limit, useFts: true, ct).ConfigureAwait(false);
            }
            catch (SqliteException exception) when (SearchStorage.IsUnavailable(exception))
            {
                return await QueryCoreAsync(db, term, types, Math.Min(limit, LikeLimit), useFts: false, ct).ConfigureAwait(false);
            }
        }

        return await QueryCoreAsync(db, term, types, Math.Min(limit, LikeLimit), useFts: false, ct).ConfigureAwait(false);
    }

    public async Task RebuildAsync(CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await SearchStorage.EnsureAsync(db, ct, rebuild: true).ConfigureAwait(false);
    }

    internal static string LikePattern(string term) => "%" + term.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static async Task<SearchPage> QueryCoreAsync(SeaShelfDbContext db, string term, ItemTypeMask types,
        int limit, bool useFts, CancellationToken ct)
    {
        var itemTypes = Enum.GetValues<ItemType>().Where(type => (((int)types >> (int)type) & 1) == 1).ToArray();
        var parameters = string.Join(", ", itemTypes.Select((_, i) => $"$type{i}"));
        var source = useFts ? "items_fts CROSS JOIN items ON items.id = items_fts.rowid" : "items";
        var predicate = useFts ? "items_fts MATCH $term" : """
            (items.title LIKE $term ESCAPE '\' OR items.original_title LIKE $term ESCAPE '\'
             OR items.artist LIKE $term ESCAPE '\')
            """;
        const string score = """
            CASE WHEN items.title = $exact COLLATE NOCASE THEN 0
                 WHEN items.original_title = $exact COLLATE NOCASE OR items.artist = $exact COLLATE NOCASE THEN 1
                 ELSE 2 END
            """;
        await using var command = db.CreateCommand($"""
            WITH matches AS MATERIALIZED (
              SELECT items.id, items.type, {score} AS score
              FROM {source}
              WHERE items.type IN ({parameters}) AND {predicate}
            ), page AS (SELECT * FROM matches ORDER BY score, id LIMIT $limit),
            totals AS (SELECT COUNT(*) AS total FROM matches)
            SELECT totals.total, page.id, page.type FROM totals LEFT JOIN page ON 1=1 ORDER BY page.score, page.id;
            """);
        for (var i = 0; i < itemTypes.Length; i++)
            command.Parameters.AddWithValue($"$type{i}", itemTypes[i].ToString().ToLowerInvariant());

        command.Parameters.AddWithValue("$term", useFts ? "\"" + term.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : LikePattern(term));
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$exact", term);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var total = 0;
        var hits = new List<SearchHit>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            total = reader.GetInt32(0);
            if (!reader.IsDBNull(1))
                hits.Add(new SearchHit(reader.GetInt64(1), Enum.Parse<ItemType>(reader.GetString(2), ignoreCase: true)));
        }

        return new SearchPage(hits, total);
    }
}

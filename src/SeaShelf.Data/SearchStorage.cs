using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace SeaShelf.Data;

internal static class SearchStorage
{
    private const string DropTriggers = """
        DROP TRIGGER IF EXISTS items_ai;
        DROP TRIGGER IF EXISTS items_ad;
        DROP TRIGGER IF EXISTS items_au;
        """;

    private const string CreateIndex = """
        CREATE VIRTUAL TABLE IF NOT EXISTS items_fts USING fts5(
            title, original_title, artist, content='items', content_rowid='id', tokenize='trigram'
        );
        CREATE TRIGGER items_ai AFTER INSERT ON items BEGIN
          INSERT INTO items_fts(rowid, title, original_title, artist)
          VALUES (new.id, new.title, new.original_title, new.artist);
        END;
        CREATE TRIGGER items_ad AFTER DELETE ON items BEGIN
          INSERT INTO items_fts(items_fts, rowid, title, original_title, artist)
          VALUES ('delete', old.id, old.title, old.original_title, old.artist);
        END;
        CREATE TRIGGER items_au AFTER UPDATE OF title, original_title, artist ON items
        WHEN old.title IS NOT new.title OR old.original_title IS NOT new.original_title OR old.artist IS NOT new.artist
        BEGIN
          INSERT INTO items_fts(items_fts, rowid, title, original_title, artist)
          VALUES ('delete', old.id, old.title, old.original_title, old.artist);
          INSERT INTO items_fts(rowid, title, original_title, artist)
          VALUES (new.id, new.title, new.original_title, new.artist);
        END;
        """;

    internal const string Rebuild = "INSERT INTO items_fts(items_fts) VALUES ('rebuild');";

    internal static async Task<bool> EnsureAsync(SeaShelfDbContext db, CancellationToken ct, bool rebuild = false)
    {
        var available = await HasTrigramAsync(db, ct).ConfigureAwait(false);
        if (available && await IsReadyAsync(db, ct).ConfigureAwait(false))
        {
            if (rebuild)
                await db.ExecuteAsync(Rebuild, ct).ConfigureAwait(false);

            return true;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await db.ExecuteAsync(DropTriggers, ct).ConfigureAwait(false);
        if (available)
        {
            await db.ExecuteAsync(CreateIndex, ct).ConfigureAwait(false);
            await db.ExecuteAsync(Rebuild, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return available;
    }

    internal static async Task<bool> IsReadyAsync(SeaShelfDbContext db, CancellationToken ct) =>
        Convert.ToInt32(await db.ScalarAsync("""
            SELECT COUNT(*) FROM sqlite_schema
            WHERE (type = 'table' AND name = 'items_fts')
               OR (type = 'trigger' AND name IN ('items_ai', 'items_ad', 'items_au'));
            """, ct).ConfigureAwait(false)) == 4;

    internal static bool IsUnavailable(SqliteException exception) => exception.SqliteErrorCode == 1 &&
        (exception.Message.Contains("no such module: fts5", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("no such tokenizer: trigram", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("no such table: items_fts", StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> HasTrigramAsync(SeaShelfDbContext db, CancellationToken ct)
    {
        if (Convert.ToInt32(await db.ScalarAsync("SELECT sqlite_compileoption_used('ENABLE_FTS5');", ct)
            .ConfigureAwait(false)) == 0)
            return false;

        try
        {
            await db.ExecuteAsync("""
                CREATE VIRTUAL TABLE temp.seashelf_fts_probe USING fts5(value, tokenize='trigram');
                DROP TABLE temp.seashelf_fts_probe;
                """, ct).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException exception) when (IsUnavailable(exception))
        {
            return false;
        }
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace SeaShelf.Data;

internal static class SqliteCommands
{
    internal static SqliteCommand CreateCommand(this SeaShelfDbContext db, string sql)
    {
        var command = ((SqliteConnection)db.Database.GetDbConnection()).CreateCommand();
        command.Transaction = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = sql;
        return command;
    }

    internal static async Task<object?> ScalarAsync(this SeaShelfDbContext db, string sql, CancellationToken ct)
    {
        await using var command = db.CreateCommand(sql);
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    internal static async Task ExecuteAsync(this SeaShelfDbContext db, string sql, CancellationToken ct)
    {
        await using var command = db.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

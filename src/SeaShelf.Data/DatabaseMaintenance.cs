using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Data;

public sealed class DatabaseMaintenance(
    IDbContextFactory<SeaShelfDbContext> factory,
    IDbWriteGate gate,
    string backupsDirectory,
    IAppLogger? logger = null) : IDatabaseMaintenance
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var databasePath = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var existing = File.Exists(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);

        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var mode = await db.ScalarAsync("PRAGMA journal_mode=WAL;", ct).ConfigureAwait(false);
        if (!string.Equals(mode as string, "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SQLite could not enable WAL mode.");

        var migrations = db.Database.GetMigrations().ToArray();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct).ConfigureAwait(false)).ToArray();
        var version = Convert.ToInt32(await db.ScalarAsync("PRAGMA user_version;", ct).ConfigureAwait(false));
        if (version != applied.Length || !applied.SequenceEqual(migrations.Take(applied.Length)))
            throw new InvalidOperationException("The database schema version does not match its migration history.");

        if (applied.Length < migrations.Length)
        {
            if (existing)
            {
                var destination = Path.Combine(backupsDirectory, $"pre-migrate-{version}.db");
                while (File.Exists(destination))
                    destination = Path.Combine(backupsDirectory, $"pre-migrate-{version}-{Guid.NewGuid():N}.db");

                await VacuumAsync(db, destination, ct).ConfigureAwait(false);
            }

            await db.Database.MigrateAsync(ct).ConfigureAwait(false);
        }

        if (!await SearchStorage.EnsureAsync(db, ct).ConfigureAwait(false))
            logger?.Warn("SQLite FTS5 trigram is unavailable. Search will use LIKE.");
    }

    public async Task<DatabaseSnapshot> CreateSnapshotAsync(string destinationPath, CancellationToken ct = default)
    {
        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await VacuumAsync(db, destinationPath, ct).ConfigureAwait(false);

        await using var snapshot = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(destinationPath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        await snapshot.OpenAsync(ct).ConfigureAwait(false);
        await using var command = snapshot.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        command.CommandText = "SELECT COUNT(*) FROM items;";
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
        return new DatabaseSnapshot(version, count);
    }

    private static async Task VacuumAsync(SeaShelfDbContext db, string destinationPath, CancellationToken ct)
    {
        var path = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }

        try
        {
            await using var command = db.CreateCommand("VACUUM INTO $path;");
            command.Parameters.AddWithValue("$path", path);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }
}

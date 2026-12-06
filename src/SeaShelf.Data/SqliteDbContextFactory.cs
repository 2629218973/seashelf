using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace SeaShelf.Data;

public sealed class SqliteDbContextFactory : IDbContextFactory<SeaShelfDbContext>
{
    private readonly DbContextOptions<SeaShelfDbContext> options;

    public SqliteDbContextFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            DefaultTimeout = 5,
            ForeignKeys = true,
            Pooling = false
        };
        options = new DbContextOptionsBuilder<SeaShelfDbContext>()
            .UseSqlite(connectionString.ToString())
            .AddInterceptors(SqliteConnectionSettings.Instance)
            .Options;
    }

    public SeaShelfDbContext CreateDbContext() => new(options);

    private sealed class SqliteConnectionSettings : DbConnectionInterceptor
    {
        internal static readonly SqliteConnectionSettings Instance = new();
        private const string Settings = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL;";

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var command = connection.CreateCommand();
            command.CommandText = Settings;
            command.ExecuteNonQuery();
        }

        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = Settings;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

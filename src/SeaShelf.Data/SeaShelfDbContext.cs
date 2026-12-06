using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class SeaShelfDbContext(DbContextOptions<SeaShelfDbContext> options) : DbContext(options)
{
    internal DbSet<LibraryRow> Libraries => Set<LibraryRow>();
    internal DbSet<ItemRow> Items => Set<ItemRow>();
    internal DbSet<FileRow> Files => Set<FileRow>();
    internal DbSet<ProgressRow> Progress => Set<ProgressRow>();
    internal DbSet<GameRow> Games => Set<GameRow>();
    internal DbSet<ScrapeRow> Queue => Set<ScrapeRow>();
    internal DbSet<BindingRow> Bindings => Set<BindingRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcTextConverter>();
        configurationBuilder.Properties<LibraryType>().HaveConversion<LowerCaseEnumConverter<LibraryType>>();
        configurationBuilder.Properties<ItemType>().HaveConversion<LowerCaseEnumConverter<ItemType>>();
        configurationBuilder.Properties<GameSource>().HaveConversion<LowerCaseEnumConverter<GameSource>>();
        configurationBuilder.Properties<MatchState>().HaveConversion<LowerCaseEnumConverter<MatchState>>();
        configurationBuilder.Properties<ScrapeEntryState>().HaveConversion<LowerCaseEnumConverter<ScrapeEntryState>>();
        configurationBuilder.Properties<BindingSource>().HaveConversion<LowerCaseEnumConverter<BindingSource>>();
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        var libraries = model.Entity<LibraryRow>();
        libraries.ToTable("libraries", table => table.HasCheckConstraint("ck_libraries_type", "type IN ('video','music','game')"));
        libraries.HasIndex(x => new { x.Type, x.RootPath }).IsUnique().HasDatabaseName("ux_libraries_type_root");
        libraries.Property(x => x.RootPath).UseCollation("NOCASE");
        libraries.Property(x => x.Enabled).HasDefaultValue(true);

        var items = model.Entity<ItemRow>();
        items.ToTable("items", table => table.HasCheckConstraint("ck_items_type",
            "type IN ('movie','series','season','episode','album','track','game')"));
        items.HasOne(x => x.Library).WithMany().HasForeignKey(x => x.LibraryId).OnDelete(DeleteBehavior.Cascade);
        items.HasOne(x => x.Parent).WithMany(x => x.Children).HasForeignKey(x => x.ParentId).OnDelete(DeleteBehavior.Cascade);
        items.Property(x => x.MatchState).HasDefaultValue(MatchState.Unmatched);
        items.Property(x => x.UpdatedAt).IsConcurrencyToken();
        items.Property(x => x.RecognitionDismissed).HasDefaultValue(false);
        items.Property(x => x.PosterLocked).HasDefaultValue(false);
        items.HasIndex(x => x.Type).HasDatabaseName("ix_items_type");
        items.HasIndex(x => x.ParentId).HasDatabaseName("ix_items_parent");
        items.HasIndex(x => x.MatchState).HasDatabaseName("ix_items_match_state");
        items.HasIndex(x => x.LibraryId).HasDatabaseName("ix_items_library");
        items.HasIndex(x => x.CreatedAt).IsDescending().HasDatabaseName("ix_items_created");
        items.HasIndex(x => new { x.LibraryId, x.Type, x.Provider, x.ProviderId }).HasDatabaseName("ix_items_provider");
        items.HasIndex(x => new { x.LibraryId, x.Type, x.GroupingKey }).HasDatabaseName("ix_items_grouping");
        items.HasIndex(x => new { x.LibraryId, x.Type, x.Year, x.SortTitle }).HasDatabaseName("ix_items_recognition");

        var files = model.Entity<FileRow>();
        files.ToTable("files");
        files.HasOne(x => x.Item).WithMany(x => x.Files).HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        files.Property(x => x.Missing).HasDefaultValue(false);
        files.HasIndex(x => x.ItemId).HasDatabaseName("ix_files_item");
        files.HasIndex(x => x.MtimeUtc).HasDatabaseName("ix_files_mtime");
        files.HasIndex(x => x.PathKey).IsUnique().HasDatabaseName("ux_files_path_key");

        var progress = model.Entity<ProgressRow>();
        progress.ToTable("progress");
        progress.HasKey(x => x.ItemId);
        progress.HasOne(x => x.Item).WithOne(x => x.Progress).HasForeignKey<ProgressRow>(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        progress.HasOne(x => x.LastFile).WithMany().HasForeignKey(x => x.LastFileId).OnDelete(DeleteBehavior.SetNull);
        progress.Property(x => x.PositionMs).HasDefaultValue(0L);
        progress.Property(x => x.PlayCount).HasDefaultValue(0);
        progress.Property(x => x.Completed).HasDefaultValue(false);
        progress.HasIndex(x => x.UpdatedAt).IsDescending().HasDatabaseName("ix_progress_updated");
        progress.HasIndex(x => x.LastFileId).HasDatabaseName("ix_progress_last_file");

        var games = model.Entity<GameRow>();
        games.ToTable("games", table => table.HasCheckConstraint("ck_games_source", "source IN ('steam','manual')"));
        games.HasKey(x => x.ItemId);
        games.HasOne(x => x.Item).WithOne().HasForeignKey<GameRow>(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        games.Property(x => x.SteamAppId).HasColumnName("steam_appid");
        games.Property(x => x.PlaytimeSeconds).HasDefaultValue(0L);
        games.HasIndex(x => x.LastPlayedAt).IsDescending().HasDatabaseName("ix_games_last_played");

        var queue = model.Entity<ScrapeRow>();
        queue.ToTable("scrape_queue");
        queue.HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        queue.Property(x => x.State).HasDefaultValue(ScrapeEntryState.Pending);
        queue.Property(x => x.Priority).HasDefaultValue(100);
        queue.Property(x => x.Attempts).HasDefaultValue(0);
        queue.Property(x => x.Generation).HasDefaultValue(0L);
        queue.Property(x => x.RerunRequested).HasDefaultValue(false);
        queue.HasIndex(x => new { x.State, x.NextAttemptAt }).HasDatabaseName("ix_scrape_state_next");
        queue.HasIndex(x => new { x.ItemId, x.Provider }).IsUnique().HasDatabaseName("ux_scrape_item");

        var bindings = model.Entity<BindingRow>();
        bindings.ToTable("match_bindings", table => table.HasCheckConstraint("ck_bindings_source", "bound_by IN ('auto','manual')"));
        bindings.HasOne(x => x.Library).WithMany().HasForeignKey(x => x.LibraryId).OnDelete(DeleteBehavior.Cascade);
        bindings.HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
        bindings.HasIndex(x => x.ItemId).HasDatabaseName("ix_bindings_item");
        bindings.HasIndex(x => new { x.LibraryId, x.RelativePath, x.SizeBytes }).IsUnique().HasDatabaseName("ux_bindings_path_size");

        foreach (var property in model.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties()))
        {
            if (property.Name != nameof(GameRow.SteamAppId))
                property.SetColumnName(Regex.Replace(property.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
        }
    }
}

internal sealed class UtcTextConverter() : ValueConverter<DateTimeOffset, string>(
    value => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
    value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal));

internal sealed class LowerCaseEnumConverter<T>() : ValueConverter<T, string>(
    value => value.ToString().ToLowerInvariant(), value => Enum.Parse<T>(value, true)) where T : struct, Enum;

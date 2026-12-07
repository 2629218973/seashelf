using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using Xunit.Abstractions;

namespace SeaShelf.Data.Tests;

public sealed class SqliteDataTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private const string InitialMigration = "20261206000100_InitialSchema";

    [Fact]
    public async Task StartupAppliesBothMigrationsAndConfiguresEveryConnection()
    {
        using var store = await Store.CreateAsync();
        Assert.False(Directory.Exists(store.Backups));
        Assert.Equal(3L, await store.ScalarAsync("PRAGMA user_version;"));
        Assert.Equal("wal", await store.ScalarAsync("PRAGMA journal_mode;"));
        Assert.Equal(1L, await store.ScalarAsync("PRAGMA synchronous;"));
        Assert.Equal(5000L, await store.ScalarAsync("PRAGMA busy_timeout;"));
        Assert.Equal(1L, await store.ScalarAsync("PRAGMA foreign_keys;"));
        Assert.Equal(3L, await store.ScalarAsync("SELECT COUNT(*) FROM __EFMigrationsHistory;"));
        Assert.Equal(1L, await store.ScalarAsync("SELECT [unique] FROM pragma_index_list('scrape_queue') WHERE name='ux_scrape_item';"));
        Assert.Equal(1L, await store.ScalarAsync("SELECT [desc] FROM pragma_index_xinfo('ix_items_created') WHERE name='created_at';"));
        Assert.Equal("SET NULL", await store.ScalarAsync("SELECT on_delete FROM pragma_foreign_key_list('progress') WHERE [from]='last_file_id';"));

        var error = await Assert.ThrowsAsync<SqliteException>(() => store.ExecuteAsync("INSERT INTO items " +
            "(library_id,type,title,created_at,updated_at) VALUES (999,'movie','Invalid','2000','2000');"));
        Assert.Equal(787, error.SqliteExtendedErrorCode);
        await store.Maintenance.InitializeAsync();
        Assert.False(Directory.Exists(store.Backups));
    }

    [Fact]
    public async Task MigrationFailureLeavesUniqueReadableSnapshotAndRollsBackSchema()
    {
        using var store = new Store();
        await using (var db = store.Factory.CreateDbContext())
            await db.GetService<IMigrator>().MigrateAsync(InitialMigration);

        await store.ExecuteAsync("""
            INSERT INTO libraries (id,type,root_path,created_at) VALUES (1,'video','X:','2000');
            INSERT INTO items (library_id,type,title,created_at,updated_at) VALUES (1,'movie','旧电影','2000','2000');
            ALTER TABLE items ADD COLUMN poster_locked INTEGER DEFAULT 0;
            """);
        Directory.CreateDirectory(store.Backups);
        var existing = Path.Combine(store.Backups, "pre-migrate-1.db");
        await File.WriteAllTextAsync(existing, "keep this file");

        await Assert.ThrowsAsync<SqliteException>(() => store.Maintenance.InitializeAsync());
        Assert.Equal("keep this file", await File.ReadAllTextAsync(existing));
        Assert.Equal(1L, await store.ScalarAsync("PRAGMA user_version;"));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM pragma_table_info('files') WHERE name='missing';"));
        var snapshot = Assert.Single(Directory.EnumerateFiles(store.Backups), x => x != existing);
        await using (var copy = new SqliteConnection($"Data Source={snapshot};Mode=ReadOnly;Pooling=False"))
        {
            await copy.OpenAsync();
            await using var command = copy.CreateCommand();
            command.CommandText = "SELECT title FROM items;";
            Assert.Equal("旧电影", await command.ExecuteScalarAsync());
        }

        await store.ExecuteAsync("ALTER TABLE items DROP COLUMN poster_locked;");
        await store.Maintenance.InitializeAsync();
        Assert.Equal(3L, await store.ScalarAsync("PRAGMA user_version;"));
        Assert.Equal(3, Directory.EnumerateFiles(store.Backups).Count());
    }

    [Fact]
    public async Task SnapshotIncludesCommittedWalDataAndCannotOverwrite()
    {
        using var store = await Store.CreateAsync();
        var video = await store.AddLibraryAsync();
        await store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, "影片", 2024, null, null);
        var target = Path.Combine(store.Backups, "manual.db");
        Assert.Equal(new DatabaseSnapshot(3, 1), await store.Maintenance.CreateSnapshotAsync(target));
        await Assert.ThrowsAsync<IOException>(() => store.Maintenance.CreateSnapshotAsync(target));
        Assert.NotEqual(0, new FileInfo(target).Length);
    }

    [Fact]
    public async Task GateSerializesWritesAndWaitingCallsCanCancel()
    {
        using var store = await Store.CreateAsync();
        var video = await store.AddLibraryAsync();
        using var held = await store.Gate.EnterAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelled = store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, "Cancelled", null, null, null, cancellation.Token);
        var pending = store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, "Committed", null, null, null);
        Assert.False(cancelled.IsCompleted);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Empty((await store.Items.QueryItemsAsync(new ItemQuery([]))).Items);
        held.Dispose();
        Assert.NotEqual(0, await pending);

        var rootPath = Path.Combine(store.Root, "Shared");
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
            store.Libraries.AddLibraryAsync(LibraryType.Video, rootPath))));
        Assert.Single(duplicates.Select(x => x.Id).Distinct());
    }

    [Fact]
    public async Task ScanCommitIsAtomicAndEnforcesTheBatchBoundary()
    {
        using var store = await Store.CreateAsync();
        var video = await store.AddLibraryAsync();
        await store.ExecuteAsync("""
            CREATE TRIGGER test_bad_file BEFORE INSERT ON files WHEN new.path LIKE '%bad.mkv'
            BEGIN SELECT RAISE(ABORT, 'test insert failure'); END;
            """);
        var plan = new RecognitionPlan(null, ItemType.Movie, "电影", 2024, "tmdb", "3", 1,
            MatchState.AutoMatched, SaveBinding: true, EnqueueScrape: true);
        var first = Write(video, "good.mkv", plan);
        var second = Write(video, "bad.mkv", plan);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.Scan.CommitAsync(video.Id, [first, second]));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM items;"));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM files;"));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM match_bindings;"));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM scrape_queue;"));

        var batch = Enumerable.Range(0, 500).Select(i => Write(video, $"test-{i}.mkv", plan)).ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = store.Scan.CommitAsync(video.Id, [.. batch, first]); });
        Assert.Equal(500, (await store.Scan.CommitAsync(video.Id, batch)).Count);
        Assert.Equal(1L, await store.ScalarAsync("SELECT COUNT(*) FROM items;"));
        Assert.Equal(1L, await store.ScalarAsync("SELECT COUNT(*) FROM scrape_queue;"));
        Assert.Equal(500L, await store.ScalarAsync("SELECT COUNT(*) FROM match_bindings;"));

        var again = Assert.Single(await store.Scan.CommitAsync(video.Id, [batch[0]]));
        Assert.False(again.WasAdded);
        Assert.Equal(again.ItemId, (await store.Recognition.FindBindingAsync(video.Id, "TEST-0.MKV", 123))?.ItemId);
        Assert.Equal(500L, await store.ScalarAsync("SELECT COUNT(*) FROM match_bindings;"));
        var bindingError = await Assert.ThrowsAsync<SqliteException>(() => store.ExecuteAsync("""
            INSERT INTO match_bindings(library_id, relative_path, size_bytes, item_id, confidence, bound_by, created_at)
            SELECT library_id, relative_path, size_bytes, item_id, confidence, bound_by, created_at FROM match_bindings LIMIT 1;
            """));
        Assert.Equal(2067, bindingError.SqliteExtendedErrorCode);
    }

    [Fact]
    public async Task MissingFilesOnlyChangeInCoveredDirectoriesAndRecoverByStamp()
    {
        using var store = await Store.CreateAsync();
        var video = await store.AddLibraryAsync();
        var plan = new RecognitionPlan(null, ItemType.Movie, "电影", 2024, "tmdb", "3", 1, MatchState.AutoMatched);
        var root = Write(video, "root.mkv", plan);
        var covered = Write(video, Path.Combine("Available", "lost.mkv"), plan);
        var inaccessible = Write(video, Path.Combine("Restricted", "offline.mkv"), plan);
        await store.Scan.CommitAsync(video.Id, [root, covered, inaccessible]);

        Assert.Equal(0, await store.Scan.MarkMissingAsync(video.Id, new ScanCoverage(["Available"], [])));
        Assert.Equal(1, await store.Scan.MarkMissingAsync(video.Id, new ScanCoverage([".", "Available"], ["ROOT.MKV"])));
        Assert.False((await store.Scan.FindAsync(video.Id, root.File.Path))!.Missing);
        Assert.False((await store.Scan.FindAsync(video.Id, inaccessible.File.Path))!.Missing);
        Assert.True((await store.Scan.FindAsync(video.Id, covered.File.Path))!.Missing);
        Assert.False(await store.Scan.RestoreUnchangedFileAsync(video.Id, covered.File with { SizeBytes = 2 }));
        Assert.True(await store.Scan.RestoreUnchangedFileAsync(video.Id, covered.File));
        Assert.False((await store.Scan.FindAsync(video.Id, covered.File.Path))!.Missing);
    }

    [Fact]
    public async Task ScanCreatesSeriesAndDistinctEpisodesAndClaimsSeriesMetadataFirst()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var series = new RecognitionPlan(null, ItemType.Series, "剧集", 2023, "tmdb", "series", 1,
            MatchState.AutoMatched, EnqueueScrape: true);
        var season = new RecognitionPlan(null, ItemType.Season, "第一季", 2023, "tmdb", "series", 1,
            MatchState.AutoMatched, SeasonNumber: 1, Parent: series);
        RecognitionPlan Episode(int number) => new(null, ItemType.Episode, $"第{number}集", 2023, "tmdb", "series", 1,
            MatchState.AutoMatched, SeasonNumber: 1, EpisodeNumber: number, Parent: season, EnqueueScrape: true);
        var episodes = await store.Scan.CommitAsync(library.Id,
            [Write(library, "series-1.mkv", Episode(1)), Write(library, "series-2.mkv", Episode(2))]);
        Assert.NotEqual(episodes[0].ItemId, episodes[1].ItemId);
        var seriesSummary = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var seasonInfo = Assert.Single(await store.Items.GetSeasonsAsync(seriesSummary.Id));
        Assert.Equal(2, seasonInfo.EpisodeCount);
        Assert.Equal(new[] { 1, 2 }, (await store.Items.GetEpisodesAsync(seasonInfo.Id)).Select(x => x.Number));

        var first = (await store.Scrape.ClaimNextAsync(Now))!;
        Assert.Equal(seriesSummary.Id, first.ItemId);
        Assert.Null(await store.Scrape.ClaimNextAsync(Now));
        await store.Scrape.SetOutcomeAsync(first.QueueId, first.Generation, ScrapeEntryState.Done, 0, null, null, Now);
        Assert.Equal(episodes[0].ItemId, (await store.Scrape.ClaimNextAsync(Now))?.ItemId);
        Assert.Equal("series", (await store.Scrape.GetItemAsync(episodes[0].ItemId))?.SeriesProviderId);

        await store.Progress.SaveAsync(new PlaybackProgress(episodes[0].ItemId, 20_000, 60_000, 1, false, Now, episodes[0].FileId));
        await store.Progress.SaveAsync(new PlaybackProgress(episodes[1].ItemId, 30_000, 60_000, 1, false, Now.AddSeconds(1), episodes[1].FileId));
        var continued = Assert.Single(await store.Home.GetContinueWatchingAsync(12));
        Assert.Equal("剧集", continued.SeriesTitle);
        Assert.Equal(episodes[1].ItemId, continued.Item.Id);
    }

    [Fact]
    public async Task ReadingSeasonsDistinguishesUnknownNumberFromSpecials()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var series = new RecognitionPlan(null, ItemType.Series, "剧集", 2023, null, null, 0, MatchState.Unmatched);
        var unknown = new RecognitionPlan(null, ItemType.Season, "未知季", null, null, null, 0,
            MatchState.Unmatched, Parent: series);
        var specials = unknown with { Title = "特别篇", SeasonNumber = 0 };
        var episode = new RecognitionPlan(null, ItemType.Episode, "第 1 集", null, null, null, 0,
            MatchState.Unmatched, EpisodeNumber: 1, Parent: unknown);
        await store.Scan.CommitAsync(library.Id, [Write(library, "unknown.mkv", episode),
            Write(library, "special.mkv", episode with { SeasonNumber = 0, Parent = specials })]);

        var item = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var seasons = await store.Items.GetSeasonsAsync(item.Id);
        Assert.Collection(seasons,
            known => { Assert.Equal(0, known.Number); Assert.Equal(1, known.EpisodeCount); },
            pending => { Assert.Null(pending.Number); Assert.Equal(1, pending.EpisodeCount); });
    }

    [Fact]
    public async Task ManualEpisodeRecognitionCreatesAndUpdatesTheFullChainAtomically()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var unresolved = new RecognitionPlan(null, ItemType.Episode, "本地单集", null, null, null, 0,
            MatchState.Unmatched, SeasonNumber: 1, EpisodeNumber: 2);
        var episode = Assert.Single(await store.Scan.CommitAsync(library.Id, [Write(library, "episode.mkv", unresolved)]));
        var series = new RecognitionPlan(null, ItemType.Series, "本地剧名", 2023, "tmdb", "10", 1,
            MatchState.ManualMatched, EnqueueScrape: true);
        var season = new RecognitionPlan(null, ItemType.Season, "第一季", null, null, null, 1,
            MatchState.ManualMatched, SeasonNumber: 1, Parent: series);
        var confirmed = unresolved with
        {
            ExistingItemId = episode.ItemId,
            Provider = "tmdb",
            ProviderId = "10:1:2",
            MatchState = MatchState.ManualMatched,
            Parent = season,
            SaveBinding = true,
            EnqueueScrape = true
        };

        await store.ExecuteAsync("""
            CREATE TRIGGER test_bad_binding BEFORE INSERT ON match_bindings
            BEGIN SELECT RAISE(ABORT, 'test binding write failure'); END;
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.Recognition.ApplyRecognitionAsync(episode.ItemId, confirmed));
        var original = (await store.Recognition.GetRecognitionInfoAsync(episode.ItemId))!;
        Assert.Equal(MatchState.Unmatched, original.State);
        Assert.Null(original.ParentId);
        Assert.Equal(1L, await store.ScalarAsync("SELECT COUNT(*) FROM items;"));
        Assert.Equal(0L, await store.ScalarAsync("SELECT COUNT(*) FROM scrape_queue;"));

        await store.ExecuteAsync("DROP TRIGGER test_bad_binding;");
        Assert.True(await store.Recognition.ApplyRecognitionAsync(episode.ItemId, confirmed));
        var updatedEpisode = (await store.Recognition.GetRecognitionInfoAsync(episode.ItemId))!;
        var savedSeason = (await store.Recognition.GetRecognitionInfoAsync(updatedEpisode.ParentId!.Value))!;
        var savedSeries = (await store.Recognition.GetRecognitionInfoAsync(savedSeason.ParentId!.Value))!;
        Assert.Equal(ItemType.Series, savedSeries.Type);
        Assert.Equal("10", savedSeries.ProviderId);
        Assert.Equal(episode.ItemId, (await store.Recognition.FindBindingAsync(library.Id, "episode.mkv", 123))?.ItemId);

        var revised = confirmed with
        {
            ProviderId = "20:1:2",
            Parent = season with
            {
                ExistingItemId = savedSeason.ItemId,
                Parent = series with { ExistingItemId = savedSeries.ItemId, Title = "改名剧集", ProviderId = "20" }
            }
        };
        Assert.True(await store.Recognition.ApplyRecognitionAsync(episode.ItemId, revised));
        Assert.Equal("改名剧集", (await store.Recognition.GetRecognitionInfoAsync(savedSeries.ItemId))!.Title);
        Assert.Equal("20", (await store.Scrape.GetItemAsync(episode.ItemId))!.SeriesProviderId);
        Assert.Equal(3L, await store.ScalarAsync("SELECT COUNT(*) FROM items;"));
        Assert.Equal(2, (await store.Scrape.GetCountsAsync()).Pending);
    }

    [Fact]
    public async Task ScanRollsBackNewSeriesAndSeasonWhenEpisodeWriteFails()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var series = new RecognitionPlan(null, ItemType.Series, "剧集", 2023, "tmdb", "10", 1,
            MatchState.AutoMatched, EnqueueScrape: true);
        var season = new RecognitionPlan(null, ItemType.Season, "第一季", null, null, null, 1,
            MatchState.AutoMatched, SeasonNumber: 1, Parent: series);
        var episode = new RecognitionPlan(null, ItemType.Episode, "单集", null, "tmdb", "10:1:2", 1,
            MatchState.AutoMatched, SeasonNumber: 1, EpisodeNumber: 2, Parent: season, SaveBinding: true, EnqueueScrape: true);
        await store.ExecuteAsync("""
            CREATE TRIGGER test_bad_episode BEFORE INSERT ON items WHEN new.type = 'episode'
            BEGIN SELECT RAISE(ABORT, 'test episode write failure'); END;
            """);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.Scan.CommitAsync(library.Id, [Write(library, "episode.mkv", episode)]));
        foreach (var table in new[] { "items", "files", "match_bindings", "scrape_queue" })
            Assert.Equal(0L, await store.ScalarAsync($"SELECT COUNT(*) FROM {table};"));
        Assert.Equal(0, (await store.Search.QueryAsync("第一季", ItemTypeMask.All, 8)).Total);
    }

    [Fact]
    public async Task OverlappingLibrariesCannotClaimTheSamePhysicalFile()
    {
        using var store = await Store.CreateAsync();
        var outer = await store.AddLibraryAsync();
        var inner = await store.Libraries.AddLibraryAsync(LibraryType.Video, Path.Combine(outer.RootPath, "Nested"));
        var plan = new RecognitionPlan(null, ItemType.Movie, "电影", 2023, null, null, 0, MatchState.Unmatched);
        var original = Assert.Single(await store.Scan.CommitAsync(outer.Id, [Write(outer, Path.Combine("Nested", "film.mkv"), plan)]));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.Scan.CommitAsync(inner.Id, [Write(inner, "another.mkv", plan), Write(inner, "film.mkv", plan)]));
        Assert.Null(await store.Scan.FindAsync(inner.Id, Path.Combine(inner.RootPath, "film.mkv")));
        Assert.Null(await store.Scan.FindAsync(inner.Id, Path.Combine(inner.RootPath, "another.mkv")));
        Assert.Equal(original.FileId, (await store.Scan.FindAsync(outer.Id, Path.Combine(inner.RootPath, "film.mkv")))?.FileId);
    }

    [Fact]
    public async Task ProgressAndCascadesAreScopedToItemsAndLibraries()
    {
        using var store = await Store.CreateAsync();
        var first = await store.AddLibraryAsync();
        var second = await store.AddLibraryAsync(name: "Other");
        var plan = new RecognitionPlan(null, ItemType.Movie, "版本", 2024, "tmdb", "3", 1, MatchState.AutoMatched,
            SaveBinding: true, EnqueueScrape: true);
        var write = Write(first, "same.mkv", plan);
        Directory.CreateDirectory(first.RootPath);
        await File.WriteAllTextAsync(write.File.Path, "original");
        var one = Assert.Single(await store.Scan.CommitAsync(first.Id, [write]));
        var two = Assert.Single(await store.Scan.CommitAsync(second.Id, [Write(second, "same.mkv", plan)]));
        Assert.NotEqual(one.ItemId, two.ItemId);
        var progress = new PlaybackProgress(one.ItemId, 13_000, 90_000, 1, false, Now, one.FileId);
        await store.Progress.SaveAsync(progress);
        await store.Progress.SaveAsync(progress with { PositionMs = 5_000, UpdatedAtUtc = Now.AddSeconds(-1) });
        Assert.Equal(progress, await store.Progress.GetAsync(one.ItemId));
        Assert.Equal(one.ItemId, Assert.Single(await store.Home.GetContinueWatchingAsync(12)).Item.Id);

        await using (var db = store.Factory.CreateDbContext())
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM files WHERE id = {one.FileId};");

        Assert.Null((await store.Progress.GetAsync(one.ItemId))!.LastFileId);
        Assert.True(await store.Libraries.RemoveLibraryAsync(first.Id));
        Assert.Null(await store.Progress.GetAsync(one.ItemId));
        Assert.Null(await store.Recognition.FindBindingAsync(first.Id, "same.mkv", 123));
        Assert.NotNull(await store.Items.GetItemAsync(two.ItemId));
        Assert.Equal(1, (await store.Scrape.GetCountsAsync()).Pending);
        Assert.Equal("original", await File.ReadAllTextAsync(write.File.Path));
    }

    [Fact]
    public async Task QueueAndMetadataUpdatesHandleRetriesAndRecognitionConflicts()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var plan = new RecognitionPlan(null, ItemType.Movie, "电影", 2024, "tmdb", "old", 1, MatchState.AutoMatched,
            SaveBinding: true, EnqueueScrape: true);
        var itemId = Assert.Single(await store.Scan.CommitAsync(library.Id, [Write(library, "movie.mkv", plan)])).ItemId;
        var earlier = (await store.Scrape.GetItemAsync(itemId))!;
        var claimed = (await store.Scrape.ClaimNextAsync(Now))!;
        Assert.Equal(ScrapeEntryState.Running, claimed.State);
        Assert.Null(await store.Scrape.ClaimNextAsync(Now));
        await store.Scrape.RecoverRunningAsync(Now);
        var recovered = (await store.Scrape.ClaimNextAsync(Now))!;
        Assert.Equal(claimed.QueueId, recovered.QueueId);
        await store.Scrape.SetOutcomeAsync(recovered.QueueId, recovered.Generation, ScrapeEntryState.Pending, 1, Now.AddMinutes(1), "network", Now);
        Assert.Equal("network", (await store.Scrape.GetCountsAsync()).LastError);
        Assert.Null(await store.Scrape.ClaimNextAsync(Now.AddSeconds(59)));
        var retried = (await store.Scrape.ClaimNextAsync(Now.AddMinutes(1)))!;
        await store.Scrape.SetOutcomeAsync(retried.QueueId, retried.Generation, ScrapeEntryState.Failed, 5, null, "failed", Now.AddMinutes(1));
        await store.Scrape.RequeueFailedAsync(Now.AddMinutes(2));
        Assert.Equal(0, (await store.Scrape.ClaimNextAsync(Now.AddMinutes(2)))!.Attempts);

        Assert.True(await store.Recognition.ApplyRecognitionAsync(itemId, plan with
        {
            ProviderId = "new",
            MatchState = MatchState.ManualMatched
        }));
        var update = new ScrapeMetadataUpdate("Original", 2024, "Overview", "Genre", "poster.jpg", null);
        Assert.False(await store.Scrape.TryApplyMetadataAsync(itemId, "tmdb", "old", earlier.UpdatedAtUtc, update, Now));
        var current = (await store.Scrape.GetItemAsync(itemId))!;
        Assert.False(await store.Scrape.TryApplyMetadataAsync(itemId, "tmdb", "new", earlier.UpdatedAtUtc, update, Now));
        Assert.True(await store.Scrape.TryApplyMetadataAsync(itemId, "tmdb", "new", current.UpdatedAtUtc, update, Now));
        Assert.Equal("Overview", (await store.Items.GetItemAsync(itemId))!.Overview);
    }

    [Fact]
    public async Task EnqueueDuringRunningSurvivesOldOutcomeAndDuplicateWorkerCompletion()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var item = await store.Recognition.CreateItemAsync(library.Id, ItemType.Movie, "电影", null, null, null);
        await store.Scrape.EnqueueAsync([item], "tmdb", 100, Now);
        var old = (await store.Scrape.ClaimNextAsync(Now))!;
        await store.Scrape.EnqueueAsync([item, item], "tmdb", 0, Now);
        Assert.Null(await store.Scrape.ClaimNextAsync(Now));
        await store.Scrape.SetOutcomeAsync(old.QueueId, old.Generation, ScrapeEntryState.Failed, 5, Now.AddHours(1), "stale", Now);

        var current = (await store.Scrape.ClaimNextAsync(Now))!;
        Assert.Equal(old.QueueId, current.QueueId);
        Assert.True(current.Generation > old.Generation);
        Assert.Equal(0, current.Priority);
        Assert.Equal(0, current.Attempts);
        Assert.Null(current.LastError);
        Assert.Null(current.NextAttemptAt);
        await store.Scrape.SetOutcomeAsync(old.QueueId, old.Generation, ScrapeEntryState.Done, 0, null, null, Now);
        Assert.Equal(new ScrapeCounts(0, 1, 0, 0, null), await store.Scrape.GetCountsAsync());
        await store.Scrape.SetOutcomeAsync(current.QueueId, current.Generation, ScrapeEntryState.Done, 0, null, null, Now);
        Assert.Equal(new ScrapeCounts(0, 0, 1, 0, null), await store.Scrape.GetCountsAsync());
    }

    [Fact]
    public async Task RemoteTitlesAndManualCoverLocksAreAppliedToTheAppropriateFields()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var plan = new RecognitionPlan(null, ItemType.Movie, "扫描片名", 2024, "tmdb", "10", 1, MatchState.AutoMatched);
        var item = Assert.Single(await store.Scan.CommitAsync(library.Id, [Write(library, "film.mkv", plan)])).ItemId;
        var earlier = (await store.Scrape.GetItemAsync(item))!;
        Assert.False(await store.Scrape.SetManualCoverAsync(-1, "manual.jpg", Now));
        Assert.True(await store.Scrape.SetManualCoverAsync(item, "manual.jpg", Now));
        var update = new ScrapeMetadataUpdate(null, null, null, null, "remote.jpg", null, "远程片名");
        Assert.False(await store.Scrape.TryApplyMetadataAsync(item, "tmdb", "10", earlier.UpdatedAtUtc, update, Now));
        var locked = (await store.Scrape.GetItemAsync(item))!;
        Assert.True(await store.Scrape.TryApplyMetadataAsync(item, "tmdb", "10", locked.UpdatedAtUtc, update, Now));
        var autoMatched = (await store.Items.GetItemAsync(item))!;
        Assert.Equal("远程片名", autoMatched.Title);
        Assert.Equal("manual.jpg", autoMatched.PosterPath);
        Assert.True(autoMatched.PosterLocked);
        Assert.Equal(item, Assert.Single(await store.Recognition.FindCandidatesAsync(library.Id, ItemType.Movie,
            "远程片名", 2024, null, null)).ItemId);
        Assert.Equal(item, Assert.Single((await store.Search.QueryAsync("远程片", ItemTypeMask.Movie, 8)).Hits).ItemId);

        Assert.True(await store.Recognition.ApplyRecognitionAsync(item, plan with { Title = "手工标题", MatchState = MatchState.ManualMatched }));
        Assert.True(await store.Scrape.RestoreAutomaticCoverAsync(item, "tmdb", Now));
        var restored = (await store.Scrape.GetItemAsync(item))!;
        Assert.Equal("manual.jpg", restored.PosterPath);
        Assert.False(restored.PosterLocked);
        Assert.True(await store.Scrape.TryApplyMetadataAsync(item, "tmdb", "10", restored.UpdatedAtUtc, update, Now));
        var manuallyMatched = (await store.Items.GetItemAsync(item))!;
        Assert.Equal("手工标题", manuallyMatched.Title);
        Assert.Equal("remote.jpg", manuallyMatched.PosterPath);
    }

    [Fact]
    public async Task GameHeartbeatAndCompletionApplyOnlyToActiveSession()
    {
        using var store = await Store.CreateAsync();
        var games = await store.AddLibraryAsync(LibraryType.Game);
        var registration = new GameRegistration(games.Id, "游戏", GameSource.Steam, "steam://rungameid/42", null, games.RootPath, "42");
        var game = await store.Games.UpsertAsync(registration);
        Assert.Equal(game.ItemId, (await store.Games.UpsertAsync(registration with { Title = "测试游戏" })).ItemId);
        Assert.Equal(game.ItemId, (await store.Games.FindSteamAsync(games.Id, "42"))?.ItemId);
        var other = await store.AddLibraryAsync(LibraryType.Game, "Other games");
        Assert.Null(await store.Games.FindSteamAsync(other.Id, "42"));
        Assert.Null(await store.Games.FindSteamAsync(games.Id, "43"));
        await store.Games.SetCoverAsync(game.ItemId, "manual.png", true);
        await store.Games.SetCoverAsync(game.ItemId, "automatic.png", false);
        Assert.Equal("manual.png", (await store.Games.GetAsync(game.ItemId))!.CoverPath);

        Assert.True(await store.Games.TryStartSessionAsync(game.ItemId, Now));
        Assert.False(await store.Games.TryStartSessionAsync(game.ItemId, Now.AddSeconds(1)));
        Assert.True(await store.Games.SetHeartbeatAsync(game.ItemId, Now, Now.AddSeconds(18)));
        Assert.False(await store.Games.SetHeartbeatAsync(game.ItemId, Now, Now.AddSeconds(12)));
        Assert.Equal(Now.AddSeconds(18), Assert.Single(await store.Games.GetUnfinishedSessionsAsync()).SessionHeartbeatUtc);
        Assert.True(await store.Games.CompleteSessionAsync(game.ItemId, Now, 18, Now.AddSeconds(18)));
        Assert.False(await store.Games.CompleteSessionAsync(game.ItemId, Now, 18, Now.AddSeconds(18)));
        Assert.Equal(18, Assert.Single(await store.Home.GetRecentGamesAsync(8)).PlaytimeSeconds);
        Assert.Single(await store.Games.QueryAsync("测试", 1, 6));
    }

    [Fact]
    public async Task MusicKeepsTracksDistinctAndOrdersByDiscAndTrack()
    {
        using var store = await Store.CreateAsync();
        var music = await store.AddLibraryAsync(LibraryType.Music);
        var album = new RecognitionPlan(null, ItemType.Album, "专辑", null, null, null, 1,
            MatchState.AutoMatched, Artist: "歌手", GroupingKey: "album-artist");
        RecognitionPlan Track(int? disc, int? number) => new(null, ItemType.Track, "曲目", null, null, null, 1,
            MatchState.AutoMatched, Parent: album, Artist: "歌手", DiscNumber: disc, TrackNumber: number);
        var tracks = await store.Scan.CommitAsync(music.Id, [Write(music, "a.flac", Track(null, null)),
            Write(music, "b.flac", Track(2, 1)), Write(music, "c.flac", Track(1, 2))]);
        Assert.Equal(3, tracks.Select(x => x.ItemId).Distinct().Count());
        var albumId = (await store.Recognition.GetRecognitionInfoAsync(tracks[0].ItemId))!.ParentId!.Value;
        Assert.Equal(new[] { tracks[2].ItemId, tracks[1].ItemId, tracks[0].ItemId },
            (await store.Items.GetAlbumTracksAsync(albumId)).Select(x => x.ItemId));
        Assert.Equal(albumId, Assert.Single((await store.Search.QueryAsync("歌手", ItemTypeMask.Album, 5)).Hits).ItemId);
        await store.Progress.SaveAsync(new PlaybackProgress(tracks[0].ItemId, 500, 180_000, 1, false, Now, tracks[0].FileId));
        Assert.Equal(albumId, Assert.Single(await store.Home.GetRecentMusicAsync(8)).Id);
    }

    [Fact]
    public async Task SearchFindsChineseAndEscapedLiteralsAndTracksUpdatesDeletesAndRebuild()
    {
        using var store = await Store.CreateAsync();
        var video = await store.AddLibraryAsync();
        var movie = await store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, "电影长城进行曲", 2022, "A 100%_ Film", null);
        var other = await store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, "电影长城传说", 2023, "A 100xx Film", null);
        var quotation = await store.Recognition.CreateItemAsync(video.Id, ItemType.Movie, """abc"d say""", null, @"A\B", null);
        Assert.Equal(2, (await store.Search.QueryAsync("电影长", ItemTypeMask.Movie, 1)).Total);
        Assert.Single((await store.Search.QueryAsync("电影长", ItemTypeMask.Movie, 1)).Hits);
        Assert.Equal(2, (await store.Search.QueryAsync("长城", ItemTypeMask.Movie, 0)).Total);
        Assert.Equal(movie, Assert.Single((await store.Search.QueryAsync("%_", ItemTypeMask.Movie, 8)).Hits).ItemId);
        Assert.Equal(quotation, Assert.Single((await store.Search.QueryAsync(@"\B", ItemTypeMask.Movie, 8)).Hits).ItemId);
        Assert.Equal(quotation, Assert.Single((await store.Search.QueryAsync("""c"d""", ItemTypeMask.Movie, 8)).Hits).ItemId);
        Assert.Equal(0, (await store.Search.QueryAsync("电影长", ItemTypeMask.Album, 8)).Total);
        var update = new RecognitionPlan(movie, ItemType.Movie, "改名无关", 2022, null, null, 1, MatchState.ManualMatched);
        Assert.True(await store.Recognition.ApplyRecognitionAsync(movie, update));
        Assert.Equal(other, Assert.Single((await store.Search.QueryAsync("电影长", ItemTypeMask.Movie, 8)).Hits).ItemId);
        Assert.Equal(movie, Assert.Single((await store.Search.QueryAsync("改名无", ItemTypeMask.Movie, 8)).Hits).ItemId);
        await store.Search.RebuildAsync();
        await store.Search.RebuildAsync();
        Assert.Equal(1, (await store.Search.QueryAsync("改名无", ItemTypeMask.Movie, 8)).Total);

        Assert.True(await store.Libraries.RemoveLibraryAsync(video.Id));
        Assert.Equal(0, (await store.Search.QueryAsync("改名无", ItemTypeMask.All, 8)).Total);
    }

    [Fact]
    public async Task SearchFallsBackWithoutIndexAndCountsBeyondTheLikeLimit()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        await store.ExecuteAsync("DROP TRIGGER items_ai; DROP TRIGGER items_ad; DROP TRIGGER items_au; DROP TABLE items_fts;");
        await store.SeedAsync(library.Id, 250);
        var shortWord = await store.Search.QueryAsync("词", ItemTypeMask.Movie, 300);
        var absentTrigram = await store.Search.QueryAsync("共同词", ItemTypeMask.Movie, 300);
        Assert.Equal(250, shortWord.Total);
        Assert.Equal(200, shortWord.Hits.Count);
        Assert.Equal(250, absentTrigram.Total);
        Assert.Equal(200, absentTrigram.Hits.Count);
        await store.Maintenance.InitializeAsync();
        Assert.Equal(250, (await store.Search.QueryAsync("共同词", ItemTypeMask.Movie, 300)).Hits.Count);
    }

    [Fact]
    public async Task ItemQueryFiltersAnimationBeforeCountingAndPaging()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        var animation = await store.Recognition.CreateItemAsync(library.Id, ItemType.Movie, "动画电影", 2024, null, null);
        var anime = await store.Recognition.CreateItemAsync(library.Id, ItemType.Series, "Anime Series", 2023, null, null);
        var drama = await store.Recognition.CreateItemAsync(library.Id, ItemType.Movie, "剧情电影", 2022, null, null);
        await store.ExecuteAsync($"UPDATE items SET genres='动画,奇幻' WHERE id={animation}; " +
            $"UPDATE items SET genres='Anime, Drama' WHERE id={anime}; " +
            $"UPDATE items SET genres='剧情' WHERE id={drama};");

        var animated = await store.Items.QueryItemsAsync(new ItemQuery([], IsAnimation: true));
        var liveAction = await store.Items.QueryItemsAsync(new ItemQuery([], IsAnimation: false));

        Assert.Equal(2, animated.Total);
        Assert.Equal(new[] { animation, anime }.Order(), animated.Items.Select(x => x.Id).Order());
        Assert.Equal(drama, Assert.Single(liveAction.Items).Id);
    }

    [Fact]
    public async Task TenThousandItemsReturnStablePagesAndCountMatchesWithinBudget()
    {
        using var store = await Store.CreateAsync();
        var library = await store.AddLibraryAsync();
        await store.SeedAsync(library.Id, 10_000);
        var timer = Stopwatch.StartNew();
        await store.Maintenance.InitializeAsync();
        var startup = timer.Elapsed;
        var pageQuery = new ItemQuery([ItemType.Movie], PageSize: 60);
        await store.Items.QueryItemsAsync(pageQuery);
        await store.Search.QueryAsync("共同词", ItemTypeMask.Movie, 8);
        await store.Search.QueryAsync("词", ItemTypeMask.Movie, 8);
        timer.Restart();
        var first = await store.Items.QueryItemsAsync(pageQuery);
        var second = await store.Items.QueryItemsAsync(pageQuery with { Page = 2 });
        var pageTime = timer.Elapsed;
        var fts = await store.Search.QueryAsync("共同词", ItemTypeMask.Movie, 8);
        var shortWord = await store.Search.QueryAsync("词", ItemTypeMask.Movie, 8);
        output.WriteLine($"10,000 SQLite items, {Environment.OSVersion}, EF startup {startup.TotalMilliseconds:F0} ms, " +
            $"two warm pages {pageTime.TotalMilliseconds:F0} ms, two warm searches {(timer.Elapsed - pageTime).TotalMilliseconds:F0} ms.");
        Assert.Equal(10_000, first.Total);
        Assert.Equal(10_000, second.Total);
        Assert.Equal(60, first.Items.Count);
        Assert.Equal(60, second.Items.Count);
        Assert.Empty(first.Items.Select(x => x.Id).Intersect(second.Items.Select(x => x.Id)));
        Assert.Equal(10_000, fts.Total);
        Assert.Equal(10_000, shortWord.Total);
        Assert.Equal(8, fts.Hits.Count);
        Assert.Equal(8, shortWord.Hits.Count);
        Assert.True(startup < TimeSpan.FromSeconds(3));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3));
    }

    private static ScanWrite Write(Library library, string relativePath, RecognitionPlan plan) =>
        new(new FileObservation(Path.Combine(library.RootPath, relativePath), relativePath, 123, Now), plan);

    private sealed class Store : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SeaShelf.Data.Tests", Guid.NewGuid().ToString("N"));
        public string Backups => Path.Combine(Root, "backups");
        public SqliteDbContextFactory Factory { get; }
        public DbWriteGate Gate { get; } = new();
        public DatabaseMaintenance Maintenance { get; }
        public LibraryRepository Libraries { get; }
        public ItemRepository Items { get; }
        public RecognitionRepository Recognition { get; }
        public ScanRepository Scan { get; }
        public ProgressRepository Progress { get; }
        public ScrapeRepository Scrape { get; }
        public GameRepository Games { get; }
        public HomeQueries Home { get; }
        public SqliteSearchIndex Search { get; }

        public Store()
        {
            Directory.CreateDirectory(Root);
            Factory = new SqliteDbContextFactory(Path.Combine(Root, "seashelf.db"));
            Maintenance = new DatabaseMaintenance(Factory, Gate, Backups);
            var clock = new FixedClock();
            Libraries = new LibraryRepository(Factory, Gate, clock);
            Items = new ItemRepository(Factory);
            Recognition = new RecognitionRepository(Factory, Gate, clock);
            Scan = new ScanRepository(Factory, Gate, clock);
            Progress = new ProgressRepository(Factory, Gate);
            Scrape = new ScrapeRepository(Factory, Gate);
            Games = new GameRepository(Factory, Gate, clock);
            Home = new HomeQueries(Factory);
            Search = new SqliteSearchIndex(Factory, Gate);
        }

        public static async Task<Store> CreateAsync()
        {
            var store = new Store();
            try
            {
                await store.Maintenance.InitializeAsync();
                return store;
            }
            catch
            {
                store.Dispose();
                throw;
            }
        }

        public Task<Library> AddLibraryAsync(LibraryType type = LibraryType.Video, string name = "Files") =>
            Libraries.AddLibraryAsync(type, Path.Combine(Root, name));

        public async Task<object?> ScalarAsync(string sql)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.OpenConnectionAsync();
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        public async Task SeedAsync(long libraryId, int count)
        {
            await using var db = Factory.CreateDbContext();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i < {count})
                INSERT INTO items(library_id, type, title, created_at, updated_at)
                SELECT {libraryId}, 'movie', '电影共同词-' || i, '2026-12-07T12:00:00.0000000+00:00', '2026-12-07T12:00:00.0000000+00:00' FROM seq;
                """);
        }

        public void Dispose()
        {
            Gate.Dispose();
            Directory.Delete(Root, recursive: true);
        }

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}

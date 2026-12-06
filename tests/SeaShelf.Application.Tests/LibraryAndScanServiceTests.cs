using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class LibraryAndScanServiceTests
{
    [Fact]
    public async Task LibraryValidatesAbsoluteRootAndPublishesOnlyCommittedChanges()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var repository = new MemoryLibraries();
        var service = store.LibraryService(repository);
        var folder = store.Root("video");
        store.FileSystem.AddDirectory(folder);
        var messages = new List<LibraryChangedMessage>();
        service.Changed += (_, args) => messages.Add(args.Message);

        await Assert.ThrowsAsync<ArgumentException>(() => service.AddLibraryAsync(LibraryType.Video, "relative"));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => service.AddLibraryAsync(LibraryType.Video, store.Root("missing")));
        repository.Failed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AddLibraryAsync(LibraryType.Video, folder));
        Assert.Empty(messages);

        repository.Failed = false;
        var library = await service.AddLibraryAsync(LibraryType.Video, Path.Combine(folder, "alias", ".."));
        Assert.Equal(folder, library.RootPath);
        Assert.Equal(library, Assert.Single(await service.GetLibrariesAsync()));
        Assert.Equal(new LibraryChangedMessage(LibraryChangeKind.Added, null, library.Id), Assert.Single(messages));
        repository.Failed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveLibraryAsync(library.Id));
        Assert.Single(messages);
        repository.Failed = false;
        await service.RemoveLibraryAsync(library.Id);
        await service.RemoveLibraryAsync(library.Id);
        Assert.Equal(new LibraryChangedMessage(LibraryChangeKind.Removed, null, library.Id), messages.Last());
        Assert.Equal(2, messages.Count);
        Assert.Empty(await service.GetLibrariesAsync());
    }

    [Fact]
    public async Task LibraryReadsStablePagesAndDeletesOnlyTheRequestedLibraryAndItsAssociations()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var one = await store.AddLibraryAsync("one");
        var two = await store.AddLibraryAsync("two");
        var first = Path.Combine(one.RootPath, "A.2024.mkv");
        var second = Path.Combine(two.RootPath, "A.2024.mkv");
        store.FileSystem.AddFile(first);
        store.FileSystem.AddFile(second);
        store.Nfo.Files[first] = new NfoMetadata("同名影片", 2024, "tmdb", "20");
        store.Nfo.Files[second] = store.Nfo.Files[first];
        Assert.Equal(2, (await store.ScanService().ScanAsync(new ScanScope())).Added);
        var service = store.LibraryService();
        var page = new ItemQuery([ItemType.Movie], PageSize: 1, Sort: ItemSort.Title);
        var itemOne = Assert.Single((await service.QueryItemsAsync(page)).Items);
        var itemTwo = Assert.Single((await service.QueryItemsAsync(page with { Page = 2 })).Items);
        Assert.True(itemOne.Id < itemTwo.Id);
        Assert.Equal(first, Assert.Single(await service.GetFilesAsync(itemOne.Id)).Path);
        Assert.Equal(second, Assert.Single(await service.GetFilesAsync(itemTwo.Id)).Path);
        await store.Progress.SaveAsync(new PlaybackProgress(itemOne.Id, 1000, 60_000, 1, false, store.Clock.GetUtcNow(),
            Assert.Single(await service.GetFilesAsync(itemOne.Id)).Id));
        await store.Progress.SaveAsync(new PlaybackProgress(itemTwo.Id, 2000, 60_000, 1, false, store.Clock.GetUtcNow(),
            Assert.Single(await service.GetFilesAsync(itemTwo.Id)).Id));

        await store.SqlAsync("""
            CREATE TRIGGER reject_library_removal BEFORE DELETE ON libraries WHEN old.id = 1
            BEGIN SELECT RAISE(ABORT, 'test abort'); END;
            """);
        store.Changes.Clear();
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => service.RemoveLibraryAsync(one.Id));
        Assert.Empty(store.Changes);
        Assert.NotNull(await service.GetItemAsync(itemOne.Id));
        Assert.Equal(2, (await store.Scrapes.GetCountsAsync()).Pending);

        await store.SqlAsync("DROP TRIGGER reject_library_removal;");
        await service.RemoveLibraryAsync(one.Id);
        Assert.Null(await service.GetItemAsync(itemOne.Id));
        Assert.Null(await store.Progress.GetAsync(itemOne.Id));
        Assert.Null(await store.Recognition.FindBindingAsync(one.Id, Path.GetFileName(first), 100));
        Assert.Equal(second, Assert.Single(await service.GetFilesAsync(itemTwo.Id)).Path);
        Assert.Equal(2000, (await store.Progress.GetAsync(itemTwo.Id))?.PositionMs);
        Assert.NotNull(await store.Recognition.FindBindingAsync(two.Id, Path.GetFileName(second), 100));
        Assert.Equal(1, (await store.Scrapes.GetCountsAsync()).Pending);
        Assert.True(store.FileSystem.FileExists(first));
        Assert.True(store.FileSystem.FileExists(second));
        var traversals = store.FileSystem.EnumerationCount;
        Assert.Empty(await service.GetFilesAsync(itemOne.Id));
        Assert.Empty(await service.GetSeasonsAsync(itemOne.Id));
        Assert.Empty(await service.GetEpisodesAsync(itemOne.Id));
        Assert.Empty(await service.GetAlbumTracksAsync(itemOne.Id));
        Assert.Empty(await service.GetPendingItemsAsync());
        Assert.Equal(itemTwo.Id, Assert.Single(await service.GetRecentlyAddedAsync(2)).Id);
        Assert.Equal(traversals, store.FileSystem.EnumerationCount);
    }

    [Fact]
    public async Task ScanSkipsUnchangedAndUnsupportedFilesAndReprobesFullAndChangedFiles()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var video = await store.AddLibraryAsync("video");
        var other = await store.AddLibraryAsync("other");
        var file = Path.Combine(video.RootPath, "影片(2024).MKV");
        store.FileSystem.AddFile(file);
        store.FileSystem.AddFile(Path.Combine(video.RootPath, "extra.srt"));
        store.FileSystem.AddFile(Path.Combine(other.RootPath, "excluded.mkv"));
        store.Nfo.Files[file] = new NfoMetadata("影片", 2024, "tmdb", "1");
        var scanner = store.ScanService();
        var summaries = new List<ScanSummary>();
        scanner.Completed += (_, args) => summaries.Add(args.Message.Summary);
        var progress = new List<ScanProgress>();
        var scope = new ScanScope([video.Id]);

        var added = await scanner.ScanAsync(scope, new CoreTestProgress<ScanProgress>(progress.Add));
        Assert.Equal(1, added.Added);
        Assert.Equal(new ScanProgress(1, 1, 1, 0, 0, file), Assert.Single(progress));
        Assert.Equal(1, (await scanner.ScanAsync(scope)).Skipped);
        Assert.Single(store.Probe.Observations);
        Assert.Equal(1, (await scanner.ScanAsync(scope with { Full = true })).Updated);
        store.FileSystem.AddFile(file, 101, DateTimeOffset.UnixEpoch.AddDays(1));
        Assert.Equal(1, (await scanner.ScanAsync(scope)).Updated);
        Assert.Equal(Enumerable.Repeat(file, 3), store.Probe.Observations);
        Assert.Equal(4, summaries.Count);
        Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Movie]))).Items);
    }

    [Fact]
    public async Task OnlyCompleteDirectoryCoverageMarksMissingAndReappearanceKeepsVersionAndProgress()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var child = Path.Combine(library.RootPath, "private");
        store.FileSystem.AddDirectory(child);
        var atRoot = Path.Combine(library.RootPath, "Root.2024.mkv");
        var nested = Path.Combine(child, "Nested.2024.mkv");
        store.FileSystem.AddFile(atRoot);
        store.FileSystem.AddFile(nested);
        var scanner = store.ScanService();
        await scanner.ScanAsync(new ScanScope());
        var old = await store.Scans.FindAsync(library.Id, atRoot) ?? throw new InvalidOperationException();
        await store.Progress.SaveAsync(new PlaybackProgress(old.ItemId, 20_000, 60_000, 1, false,
            store.Clock.GetUtcNow(), old.FileId));
        store.FileSystem.RemoveObservedFile(atRoot);
        store.FileSystem.RemoveObservedFile(nested);
        store.FileSystem.Denied.Add(library.RootPath);
        Assert.Equal(1, (await scanner.ScanAsync(new ScanScope())).Failed);
        Assert.False((await store.Scans.FindAsync(library.Id, atRoot))?.Missing);
        store.FileSystem.Denied.Remove(library.RootPath);
        store.FileSystem.Denied.Add(child);
        Assert.Equal(1, (await scanner.ScanAsync(new ScanScope())).Failed);
        Assert.True((await store.Scans.FindAsync(library.Id, atRoot))?.Missing);
        Assert.False((await store.Scans.FindAsync(library.Id, nested))?.Missing);

        store.FileSystem.Denied.Remove(child);
        store.FileSystem.AddFile(atRoot);
        Assert.Equal(1, (await scanner.ScanAsync(new ScanScope())).Skipped);
        Assert.Equal(old, await store.Scans.FindAsync(library.Id, atRoot));
        Assert.True((await store.Scans.FindAsync(library.Id, nested))?.Missing);
        Assert.Equal(old.FileId, (await store.Progress.GetAsync(old.ItemId))?.LastFileId);
        Assert.Equal(2, store.Probe.Observations.Count);
    }

    [Fact]
    public async Task CancellationRetainsCommittedBatchAndLeavesUnseenFilesUntouched()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var removed = Path.Combine(library.RootPath, "removed.mkv");
        store.FileSystem.AddFile(removed);
        var scanner = store.ScanService();
        await scanner.ScanAsync(new ScanScope());
        store.FileSystem.RemoveObservedFile(removed);
        var pending = Path.Combine(library.RootPath, "later");
        store.FileSystem.AddDirectory(pending);
        for (var index = 0; index < 64; index++)
            store.FileSystem.AddFile(Path.Combine(library.RootPath, $"new{index}.mkv"));
        using var cancellation = new CancellationTokenSource();
        store.FileSystem.OnEnumerate = path =>
        {
            if (path == pending)
                cancellation.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanAsync(new ScanScope(), ct: cancellation.Token));
        Assert.False(scanner.IsRunning);
        Assert.False((await store.Scans.FindAsync(library.Id, removed))?.Missing);
        Assert.Equal(65L, await store.SqlAsync("SELECT count(*) FROM files;"));
    }

    [Fact]
    public async Task OverlappingScanIsRejectedAndStoppingCancelsTheRunningProbe()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        store.FileSystem.AddFile(Path.Combine(library.RootPath, "blocked.mkv"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Probe.OnProbe = (_, ct) =>
        {
            entered.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };
        var scanner = store.ScanService();
        var task = scanner.ScanAsync(new ScanScope([library.Id]));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(scanner.IsRunning);
        Assert.Throws<InvalidOperationException>(() => { _ = scanner.ScanAsync(new ScanScope([library.Id])); });
        await scanner.StopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(scanner.IsRunning);
        Assert.Equal(0L, await store.SqlAsync("SELECT count(*) FROM files;"));
    }

    [Fact]
    public async Task FailedFileRollsBackItemBindingAndQueueWhileOtherFilesCommit()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var good = Path.Combine(library.RootPath, "good.mkv");
        var bad = Path.Combine(library.RootPath, "bad.mkv");
        var broken = Path.Combine(library.RootPath, "broken.mkv");
        foreach (var path in new[] { good, bad, broken })
            store.FileSystem.AddFile(path);
        store.Nfo.Files[good] = new NfoMetadata("good", 2024, "tmdb", "1");
        store.Nfo.Files[bad] = new NfoMetadata("bad", 2024, "tmdb", "2");
        store.FileSystem.UnreadableFiles.Add(broken);
        await store.SqlAsync("""
            CREATE TRIGGER reject_bad_file BEFORE INSERT ON files WHEN new.path LIKE '%bad.mkv'
            BEGIN SELECT RAISE(ABORT, 'test abort'); END;
            """);

        var summary = await store.ScanService().ScanAsync(new ScanScope());
        Assert.Equal(1, summary.Added);
        Assert.Equal(2, summary.Failed);
        Assert.Equal(1L, await store.SqlAsync("SELECT count(*) FROM items;"));
        Assert.Equal(1L, await store.SqlAsync("SELECT count(*) FROM files;"));
        Assert.Equal(1L, await store.SqlAsync("SELECT count(*) FROM match_bindings;"));
        Assert.Equal(1, (await store.Scrapes.GetCountsAsync()).Pending);
        Assert.NotNull(await store.Scans.FindAsync(library.Id, good));
        Assert.Null(await store.Scans.FindAsync(library.Id, bad));
    }

    private sealed class MemoryLibraries : ILibraryRepository
    {
        private Library? library;
        public bool Failed { get; set; }

        public Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Library>>(library == null ? [] : [library]);

        public Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default) => Failed
            ? throw new InvalidOperationException() : Task.FromResult(library = new Library(1, type, rootPath, true));

        public Task<bool> RemoveLibraryAsync(long libraryId, CancellationToken ct = default)
        {
            if (Failed)
                throw new InvalidOperationException();
            if (library?.Id != libraryId)
                return Task.FromResult(false);
            library = null;
            return Task.FromResult(true);
        }
    }
}

using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application.Tests;

internal sealed class CoreAppTestStore : IDisposable
{
    private readonly DbWriteGate gate = new();
    private readonly string root = Directory.CreateTempSubdirectory("seashelf-app-test-").FullName;

    private CoreAppTestStore()
    {
        var factory = new SqliteDbContextFactory(DatabasePath);
        Paths = new AppPaths(new Directories(root), FileSystem);
        Maintenance = new DatabaseMaintenance(factory, gate, Paths.BackupsDirectory);
        Libraries = new LibraryRepository(factory, gate, Clock);
        Items = new ItemRepository(factory);
        Scans = new ScanRepository(factory, gate, Clock);
        Recognition = new RecognitionRepository(factory, gate, Clock);
        Scrapes = new ScrapeRepository(factory, gate);
        Progress = new ProgressRepository(factory, gate);
        Messenger.Subscribe<CoreAppTestStore, LibraryChangedMessage>(this,
            static (self, message) => self.Changes.Enqueue(message));
    }

    public string DatabasePath => Path.Combine(root, "library.db");
    public IAppPaths Paths { get; }
    public AppMessenger Messenger { get; } = new();
    public ConcurrentQueue<LibraryChangedMessage> Changes { get; } = new();
    public CoreTestClock Clock { get; } = new();
    public CoreTestFileSystem FileSystem { get; } = new();
    public CoreTestProbe Probe { get; } = new();
    public CoreTestSettings Settings { get; } = new();
    public CoreTestNetwork Network { get; } = new();
    public CoreTestProvider Provider { get; } = new();
    public CoreTestArtwork Artwork { get; } = new();
    public CoreTestMusicTags MusicTags { get; } = new();
    public CoreTestNfo Nfo { get; } = new();
    public DatabaseMaintenance Maintenance { get; }
    public LibraryRepository Libraries { get; }
    public ItemRepository Items { get; }
    public ScanRepository Scans { get; }
    public RecognitionRepository Recognition { get; }
    public ScrapeRepository Scrapes { get; }
    public ProgressRepository Progress { get; }

    public static async Task<CoreAppTestStore> CreateAsync()
    {
        var store = new CoreAppTestStore();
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

    public string Root(string name) => Path.Combine(root, name);

    public LibraryService LibraryService(ILibraryRepository? repository = null, IItemReader? reader = null) =>
        new(repository ?? Libraries, reader ?? Items, FileSystem, Messenger);

    public ScanService ScanService(IRecognitionPlanner? recognition = null) =>
        new(Libraries, FileSystem, Probe, recognition ?? RecognitionService(), Scans, Scans, Settings,
            Messenger, CoreTestLogger.Instance, Clock);

    public RecognitionService RecognitionService() => new(Recognition, Recognition, Libraries, Items, Nfo,
        Provider, Network, Settings, FileSystem, MusicTags, Paths, new RecognitionAlgorithm(), Messenger);

    public ScrapeService ScrapeService(IScrapeRepository? repository = null) =>
        new(repository ?? Scrapes, Provider, Artwork, Network, Settings, Messenger, CoreTestLogger.Instance, Clock,
            FileSystem, Paths);

    public async Task<Library> AddLibraryAsync(string folder, LibraryType type = LibraryType.Video)
    {
        var path = Root(folder);
        FileSystem.AddDirectory(path);
        return await LibraryService().AddLibraryAsync(type, path);
    }

    public async Task<long> CreateMatchedAsync(Library library, string id, string title = "电影", ItemType type = ItemType.Movie)
    {
        var item = await Recognition.CreateItemAsync(library.Id, type, title, 2024, null, null);
        var plan = new RecognitionPlan(item, type, title, 2024, Provider.Name, id, 1, MatchState.AutoMatched);
        Assert.True(await Recognition.ApplyRecognitionAsync(item, plan));
        return item;
    }

    public async Task<object?> SqlAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    public void Dispose()
    {
        gate.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private sealed record Directories(string Root) : ISystemDirectories
    {
        public string LocalApplicationData => Root;
        public string InstallDirectory => Root;
    }
}

internal sealed class CoreTestClock : TimeProvider
{
    private long elapsedTicks;
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Start.AddTicks(Interlocked.Read(ref elapsedTicks));
    public void Advance(TimeSpan elapsed) => Interlocked.Add(ref elapsedTicks, elapsed.Ticks);
}

internal sealed class CoreTestFileSystem : IFileSystem
{
    private readonly HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileStamp> files = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Denied { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> UnreadableFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int EnumerationCount { get; private set; }
    public Action<string>? OnEnumerate { get; set; }

    public void AddDirectory(string path) => directories.Add(path);
    public void AddFile(string path, long size = 100, DateTimeOffset? modified = null) =>
        files[path] = new FileStamp(size, modified ?? DateTimeOffset.UnixEpoch);
    public void RemoveObservedFile(string path) => files.Remove(path);
    public bool FileExists(string path) => files.ContainsKey(path);
    public bool DirectoryExists(string path) => directories.Contains(path);

    public IEnumerable<FileSystemEntry> EnumerateEntries(string directory)
    {
        EnumerationCount++;
        OnEnumerate?.Invoke(directory);
        if (Denied.Contains(directory))
            throw new UnauthorizedAccessException(directory);
        if (!DirectoryExists(directory))
            throw new DirectoryNotFoundException(directory);
        return directories.Where(path => Path.GetDirectoryName(path) == directory)
            .Select(path => new FileSystemEntry(path, true, false))
            .Concat(files.Keys.Where(path => Path.GetDirectoryName(path) == directory)
                .Select(path => new FileSystemEntry(path, false, false)));
    }

    public FileStamp GetFileStamp(string path) => UnreadableFiles.Contains(path)
        ? throw new IOException(path) : files[path];

    public Stream OpenRead(string path) => throw new NotSupportedException();
    public Stream CreateFile(string path) => throw new NotSupportedException();
    public void CreateDirectory(string path) => throw new NotSupportedException();
    public void MoveFile(string source, string destination, bool overwrite = false) => throw new NotSupportedException();
    public void ReplaceFile(string source, string destination, string? backupPath) => throw new NotSupportedException();
    public void DeleteFile(string path) => throw new NotSupportedException();
    public void DeleteDirectory(string directory, bool recursive = false) => throw new NotSupportedException();
}

internal sealed class CoreTestSettings : ISettingsService
{
    public AppSettings Current { get; private set; } = new() { Metadata = new MetadataSettings { TmdbApiKey = "test-key" } };
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Current = settings;
        Changed?.Invoke(this, new SettingsChangedEventArgs(new SettingsChangedMessage(settings)));
        return Task.CompletedTask;
    }

    public Task ReloadAsync(CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class CoreTestNetwork : INetworkMonitor
{
    private bool online = true;
    public bool IsOnline => Volatile.Read(ref online);
    public event EventHandler<bool>? OnlineChanged;
    public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;

    public void SetOnline(bool value)
    {
        Volatile.Write(ref online, value);
        OnlineChanged?.Invoke(this, value);
    }
}

internal sealed class CoreTestProvider : IMetadataProvider
{
    public string Name => "tmdb";
    public bool RequiresNetwork => true;
    public ConcurrentQueue<(ItemType Type, string Query, int? Year, string Language)> Searches { get; } = new();
    public ConcurrentQueue<(ItemType Type, string Id, string Language)> DetailRequests { get; } = new();
    public Func<ItemType, string, int?, string, OperationResult<IReadOnlyList<MetadataCandidate>>>? Search { get; set; }
    public Func<string, CancellationToken, Task<OperationResult<MovieMetadata>>>? Movie { get; set; }
    public Func<string, CancellationToken, Task<OperationResult<SeriesMetadata>>>? Series { get; set; }
    public Func<string, int, int, CancellationToken, Task<OperationResult<EpisodeMetadata>>>? Episode { get; set; }

    public Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchMovieAsync(string title, int? year,
        string language, CancellationToken ct = default) => SearchAsync(ItemType.Movie, title, year, language, ct);

    public Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchSeriesAsync(string title, int? year,
        string language, CancellationToken ct = default) => SearchAsync(ItemType.Series, title, year, language, ct);

    private Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchAsync(ItemType type, string title, int? year,
        string language, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Searches.Enqueue((type, title, year, language));
        return Task.FromResult(Search?.Invoke(type, title, year, language) ?? new(OperationStatus.NotFound, null));
    }

    public Task<OperationResult<MovieMetadata>> GetMovieAsync(string providerId, string language, CancellationToken ct = default)
    {
        DetailRequests.Enqueue((ItemType.Movie, providerId, language));
        return Movie?.Invoke(providerId, ct) ?? Task.FromResult(MovieResult(providerId));
    }

    public Task<OperationResult<SeriesMetadata>> GetSeriesAsync(string providerId, string language, CancellationToken ct = default)
    {
        DetailRequests.Enqueue((ItemType.Series, providerId, language));
        return Series?.Invoke(providerId, ct) ?? Task.FromResult(new OperationResult<SeriesMetadata>(OperationStatus.Success,
            new SeriesMetadata(providerId, "剧集详情", null, 2024, "剧集简介", "剧情", "/series.jpg", null)));
    }

    public Task<OperationResult<EpisodeMetadata>> GetEpisodeAsync(string providerId, int season, int episode,
        string language, CancellationToken ct = default)
    {
        DetailRequests.Enqueue((ItemType.Episode, providerId, language));
        return Episode?.Invoke(providerId, season, episode, ct) ?? Task.FromResult(new OperationResult<EpisodeMetadata>(
            OperationStatus.Success, new EpisodeMetadata(season, episode, "分集详情", "分集简介", null)));
    }

    public static OperationResult<MovieMetadata> MovieResult(string id) => new(OperationStatus.Success,
        new MovieMetadata(id, "电影详情", "Movie", 2024, "电影简介", "剧情", "/poster.jpg", "/backdrop.jpg"));
}

internal sealed class CoreTestNfo : INfoReader
{
    public ConcurrentDictionary<string, NfoMetadata> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Task<NfoMetadata?> TryReadAsync(string mediaFilePath, CancellationToken ct = default) =>
        Task.FromResult(Files.GetValueOrDefault(mediaFilePath));
}

internal sealed class CoreTestMusicTags : IMusicTagReader
{
    public ConcurrentDictionary<string, MusicTag> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Task<MusicTag?> ReadAsync(string filePath, CancellationToken ct = default) =>
        Task.FromResult(Files.GetValueOrDefault(filePath));
}

internal sealed class CoreTestProbe : IMediaProbe
{
    public ConcurrentQueue<string> Observations { get; } = new();
    public Func<string, CancellationToken, Task>? OnProbe { get; set; }

    public async Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        Observations.Enqueue(filePath);
        if (OnProbe != null)
            await OnProbe(filePath, ct);
        ct.ThrowIfCancellationRequested();
        return new MediaProbeResult(60_000, 1920, 1080, "mkv", "h264", "aac", ["aac"], []);
    }
}

internal sealed class CoreTestArtwork : IArtworkCache
{
    public ConcurrentQueue<(string Path, ArtworkKind Kind)> Downloads { get; } = new();
    public Func<string, ArtworkKind, CancellationToken, Task<string?>>? OnDownload { get; set; }

    public Task<string?> DownloadAsync(string remotePath, ArtworkKind kind, CancellationToken ct = default)
    {
        Downloads.Enqueue((remotePath, kind));
        return OnDownload?.Invoke(remotePath, kind, ct) ?? Task.FromResult<string?>("cache" + remotePath);
    }

    public string? ResolveLocal(string relativePath) => relativePath;
}

internal sealed class CoreTestLogger : IAppLogger
{
    public static CoreTestLogger Instance { get; } = new();
    public void Info(string template, params object?[] args) { }
    public void Warn(string template, params object?[] args) { }
    public void Error(Exception ex, string template, params object?[] args) { }
}

internal sealed class CoreTestProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

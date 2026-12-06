using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Application;

public sealed class LibraryService : ILibraryService
{
    private readonly ILibraryRepository libraries;
    private readonly IItemReader items;
    private readonly IFileSystem fileSystem;
    private readonly IAppMessenger messenger;

    public LibraryService(ILibraryRepository libraries, IItemReader items, IFileSystem fileSystem, IAppMessenger messenger)
    {
        this.libraries = libraries;
        this.items = items;
        this.fileSystem = fileSystem;
        this.messenger = messenger;
        messenger.Subscribe<LibraryService, LibraryChangedMessage>(this,
            static (self, message) => self.Changed?.Invoke(self, new LibraryChangedEventArgs(message)));
    }

    public event EventHandler<LibraryChangedEventArgs>? Changed;

    public Task<IReadOnlyList<Library>> GetLibrariesAsync(CancellationToken ct = default) =>
        libraries.GetLibrariesAsync(ct);

    public async Task<Library> AddLibraryAsync(LibraryType type, string rootPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        if (!Enum.IsDefined(type))
            throw new ArgumentOutOfRangeException(nameof(type));
        if (!Path.IsPathFullyQualified(rootPath))
            throw new ArgumentException("媒体库需要绝对路径。", nameof(rootPath));

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (!fileSystem.DirectoryExists(root))
            throw new DirectoryNotFoundException("媒体库目录不存在或无法访问。");

        var library = await libraries.AddLibraryAsync(type, root, ct).ConfigureAwait(false);
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Added, null, library.Id));
        return library;
    }

    public async Task RemoveLibraryAsync(long libraryId, CancellationToken ct = default)
    {
        if (await libraries.RemoveLibraryAsync(libraryId, ct).ConfigureAwait(false))
            messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Removed, null, libraryId));
    }

    public Task<PagedResult<MediaItemSummary>> QueryItemsAsync(ItemQuery query, CancellationToken ct = default) =>
        items.QueryItemsAsync(query, ct);

    public Task<MediaItemDetail?> GetItemAsync(long itemId, CancellationToken ct = default) =>
        items.GetItemAsync(itemId, ct);

    public Task<IReadOnlyList<MediaFileInfo>> GetFilesAsync(long itemId, CancellationToken ct = default) =>
        items.GetFilesAsync(itemId, ct);

    public Task<IReadOnlyList<SeasonInfo>> GetSeasonsAsync(long seriesId, CancellationToken ct = default) =>
        items.GetSeasonsAsync(seriesId, ct);

    public Task<IReadOnlyList<EpisodeInfo>> GetEpisodesAsync(long seasonId, CancellationToken ct = default) =>
        items.GetEpisodesAsync(seasonId, ct);

    public Task<IReadOnlyList<AlbumTrack>> GetAlbumTracksAsync(long albumId, CancellationToken ct = default) =>
        items.GetAlbumTracksAsync(albumId, ct);

    public Task<IReadOnlyList<MediaItemSummary>> GetPendingItemsAsync(CancellationToken ct = default) =>
        items.GetPendingItemsAsync(ct);

    public Task<IReadOnlyList<MediaItemSummary>> GetRecentlyAddedAsync(int limit, CancellationToken ct = default) =>
        items.GetRecentlyAddedAsync(limit, ct);
}

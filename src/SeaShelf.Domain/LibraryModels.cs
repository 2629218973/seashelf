using System.Collections.ObjectModel;

namespace SeaShelf.Domain;

public enum LibraryType { Video, Music, Game }

public enum ItemType { Movie, Series, Season, Episode, Album, Track, Game }

public enum MatchState { Unmatched, Suggested, AutoMatched, ManualMatched, Failed }

public enum GameSource { Steam, Manual }

public enum ItemSort { Title, Year, AddedAt, LastPlayed, Artist }

public enum PlaybackChannel { Video, Audio }

public sealed record Library(long Id, LibraryType Type, string RootPath, bool Enabled);

public sealed record MediaItemSummary(
    long Id, ItemType Type, string Title, string? OriginalTitle,
    int? Year, string? PosterPath, MatchState MatchState,
    bool IsMissing = false);

public sealed record MediaItemDetail(
    long Id, ItemType Type, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath,
    int? SeasonNumber, int? EpisodeNumber, string? Artist,
    MatchState MatchState, IReadOnlyList<MediaFileInfo> Files,
    IReadOnlyList<SeasonInfo> Seasons,
    bool RecognitionDismissed = false, bool PosterLocked = false, long? ParentId = null)
{
    public IReadOnlyList<MediaFileInfo> Files { get; } = Array.AsReadOnly(Files.ToArray());

    public IReadOnlyList<SeasonInfo> Seasons { get; } = Array.AsReadOnly(Seasons.ToArray());
}

public sealed record MediaFileInfo(
    long Id, string Path, long SizeBytes, long? DurationMs,
    int? Width, int? Height, string? VideoCodec, bool Missing = false);

public sealed record SeasonInfo(long Id, int? Number, string? Title, int EpisodeCount);

public sealed record EpisodeInfo(
    long Id, int Number, string Title, long DurationMs,
    bool Watched, string? ThumbnailPath, long PositionMs, bool IsMissing = false);

public sealed record AlbumTrack(
    long ItemId, MediaFileInfo File, string Title, string? Artist, int? DiscNumber, int? TrackNumber);

public sealed record ContinueWatchingItem(
    MediaItemSummary Item, long PositionMs, long DurationMs,
    string? SeriesTitle = null, int? SeasonNumber = null, int? EpisodeNumber = null);

public sealed record ItemQuery(
    IReadOnlyList<ItemType> Types,
    string? Keyword = null,
    int Page = 1,
    int PageSize = 60,
    ItemSort Sort = ItemSort.AddedAt,
    bool Descending = true,
    bool? IsAnimation = null)
{
    public IReadOnlyList<ItemType> Types { get; } = Array.AsReadOnly(Types.ToArray());
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize)
{
    public IReadOnlyList<T> Items { get; } = Array.AsReadOnly(Items.ToArray());
}

public sealed record HomeDashboard(
    IReadOnlyList<ContinueWatchingItem> ContinueWatching,
    IReadOnlyList<MediaItemSummary> RecentMusic,
    IReadOnlyList<GameCard> RecentGames,
    IReadOnlyDictionary<LibraryType, int> Counts,
    IReadOnlyList<MediaItemSummary> RecentlyAdded)
{
    public IReadOnlyList<ContinueWatchingItem> ContinueWatching { get; } = Array.AsReadOnly(ContinueWatching.ToArray());

    public IReadOnlyList<MediaItemSummary> RecentMusic { get; } = Array.AsReadOnly(RecentMusic.ToArray());

    public IReadOnlyList<GameCard> RecentGames { get; } = Array.AsReadOnly(RecentGames.ToArray());

    public IReadOnlyDictionary<LibraryType, int> Counts { get; } =
        new ReadOnlyDictionary<LibraryType, int>(new Dictionary<LibraryType, int>(Counts));

    public IReadOnlyList<MediaItemSummary> RecentlyAdded { get; } = Array.AsReadOnly(RecentlyAdded.ToArray());
}

public sealed record PlaybackSnapshot(
    PlaybackChannel Channel, long? ItemId, string? Title,
    bool IsPlaying, long PositionMs, long DurationMs, int Volume, double Rate,
    string? SubtitleTrackId, string? AudioTrackId);

public sealed record GameCard(
    long Id, string Title, string? CoverPath, GameSource Source,
    long PlaytimeSeconds, DateTimeOffset? LastPlayedAt, bool IsRunning);

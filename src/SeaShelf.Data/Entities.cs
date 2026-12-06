using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

internal sealed class LibraryRow
{
    public long Id { get; set; }
    public LibraryType Type { get; set; }
    public string RootPath { get; set; } = null!;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }

    public Library ToModel() => new(Id, Type, RootPath, Enabled);
}

internal sealed class ItemRow
{
    public long Id { get; set; }
    public ItemType Type { get; set; }
    public long LibraryId { get; set; }
    public LibraryRow Library { get; set; } = null!;
    public long? ParentId { get; set; }
    public ItemRow? Parent { get; set; }
    public string Title { get; set; } = null!;
    public string? OriginalTitle { get; set; }
    public string? SortTitle { get; set; }
    public string? Artist { get; set; }
    public int? Year { get; set; }
    public string? Overview { get; set; }
    public string? Genres { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public MatchState MatchState { get; set; }
    public double? MatchConfidence { get; set; }
    public string? Provider { get; set; }
    public string? ProviderId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool RecognitionDismissed { get; set; }
    public bool PosterLocked { get; set; }
    public int? DiscNumber { get; set; }
    public int? TrackNumber { get; set; }
    public string? GroupingKey { get; set; }
    public List<FileRow> Files { get; } = [];
    public List<ItemRow> Children { get; } = [];
    public ProgressRow? Progress { get; set; }

    public ItemRecognitionInfo RecognitionInfo() => new(Id, LibraryId, Type, Title, OriginalTitle, Year,
        Provider, ProviderId, MatchState, MatchConfidence, ParentId, SeasonNumber, EpisodeNumber);
}

internal sealed class FileRow
{
    public long Id { get; set; }
    public long ItemId { get; set; }
    public ItemRow Item { get; set; } = null!;
    public string Path { get; set; } = null!;
    public string PathKey { get; set; } = null!;
    public long SizeBytes { get; set; }
    public DateTimeOffset MtimeUtc { get; set; }
    public long? DurationMs { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public string? Container { get; set; }
    public string? AudioTracks { get; set; }
    public string? SubtitleTracks { get; set; }
    public DateTimeOffset? LastProbedAt { get; set; }
    public bool Missing { get; set; }

    public MediaFileInfo ToModel() => new(Id, Path, SizeBytes, DurationMs, Width, Height, VideoCodec, Missing);

    public StoredFile ToStoredFile() => new(Id, ItemId, Path, SizeBytes, MtimeUtc, Missing);
}

internal sealed class ProgressRow
{
    public long ItemId { get; set; }
    public ItemRow Item { get; set; } = null!;
    public long PositionMs { get; set; }
    public long? DurationMs { get; set; }
    public int PlayCount { get; set; }
    public bool Completed { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long? LastFileId { get; set; }
    public FileRow? LastFile { get; set; }

    public PlaybackProgress ToModel() => new(ItemId, PositionMs, DurationMs, PlayCount, Completed, UpdatedAt, LastFileId);
}

internal sealed class GameRow
{
    public long ItemId { get; set; }
    public ItemRow Item { get; set; } = null!;
    public GameSource Source { get; set; }
    public string? SteamAppId { get; set; }
    public string LaunchTarget { get; set; } = null!;
    public string? WorkingDir { get; set; }
    public string? CoverRemote { get; set; }
    public long PlaytimeSeconds { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
    public DateTimeOffset? RunningSinceUtc { get; set; }
    public string? InstalledDir { get; set; }
    public DateTimeOffset? SessionHeartbeatUtc { get; set; }

    public StoredGame ToModel() => new(ItemId, Item.Title, Source, LaunchTarget, WorkingDir, InstalledDir,
        SteamAppId, PlaytimeSeconds, LastPlayedAt, RunningSinceUtc, SessionHeartbeatUtc, Item.PosterPath, Item.PosterLocked);

}

internal sealed class ScrapeRow
{
    public long Id { get; set; }
    public long ItemId { get; set; }
    public ItemRow Item { get; set; } = null!;
    public string Provider { get; set; } = null!;
    public ScrapeEntryState State { get; set; }
    public int Priority { get; set; } = 100;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public long Generation { get; set; }
    public bool RerunRequested { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ScrapeWorkItem ToModel() => new(Id, ItemId, Provider, State, Priority, Attempts, NextAttemptAt, LastError, Generation);
}

internal enum BindingSource { Auto, Manual }

internal sealed class BindingRow
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public LibraryRow Library { get; set; } = null!;
    public string RelativePath { get; set; } = null!;
    public long SizeBytes { get; set; }
    public long ItemId { get; set; }
    public ItemRow Item { get; set; } = null!;
    public double Confidence { get; set; }
    public BindingSource BoundBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

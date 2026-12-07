using SeaShelf.Domain;

namespace SeaShelf.Data.Abstractions;

public sealed record FileProbe(
    long? DurationMs, int? Width, int? Height, string? Container, string? VideoCodec, string? AudioCodec,
    IReadOnlyList<string> AudioTracks, IReadOnlyList<string> SubtitleTracks)
{
    public IReadOnlyList<string> AudioTracks { get; } = Array.AsReadOnly(AudioTracks.ToArray());

    public IReadOnlyList<string> SubtitleTracks { get; } = Array.AsReadOnly(SubtitleTracks.ToArray());
}

public sealed record FileObservation(
    string Path, string RelativePath, long SizeBytes, DateTimeOffset ModifiedAtUtc, FileProbe? Probe = null,
    bool FullScan = false);

public sealed record RecognitionPlan(
    long? ExistingItemId, ItemType Type, string Title, int? Year, string? Provider,
    string? ProviderId, double Confidence, MatchState MatchState,
    string? OriginalTitle = null, int? SeasonNumber = null, int? EpisodeNumber = null,
    RecognitionPlan? Parent = null, bool SaveBinding = false, bool EnqueueScrape = false,
    string? Artist = null, int? DiscNumber = null, int? TrackNumber = null, string? PosterPath = null,
    string? GroupingKey = null);

public sealed record ScanWrite(FileObservation File, RecognitionPlan Recognition);

public sealed record ScanCommitResult(string RelativePath, long ItemId, long FileId, bool WasAdded);

public sealed record StoredFile(
    long FileId, long ItemId, string Path, long SizeBytes, DateTimeOffset ModifiedAtUtc, bool Missing);

public sealed record ScanCoverage(
    IReadOnlyList<string> CompletedRelativeDirectories,
    IReadOnlyList<string> SeenRelativePaths)
{
    public IReadOnlyList<string> CompletedRelativeDirectories { get; } =
        Array.AsReadOnly(CompletedRelativeDirectories.ToArray());

    public IReadOnlyList<string> SeenRelativePaths { get; } = Array.AsReadOnly(SeenRelativePaths.ToArray());
}

public interface IScanFileReader
{
    Task<StoredFile?> FindAsync(long libraryId, string path, CancellationToken ct = default);
}

public interface IScanUnitOfWork
{
    /// <summary>Commits a batch of file, item, binding and queue changes together and returns their stored IDs.</summary>
    Task<IReadOnlyList<ScanCommitResult>> CommitAsync(
        long libraryId, IReadOnlyList<ScanWrite> writes, CancellationToken ct = default);

    /// <summary>Clears the missing flag on an observed unchanged file if its size and modification time still match.</summary>
    Task<bool> RestoreUnchangedFileAsync(long libraryId, FileObservation file, CancellationToken ct = default);

    /// <summary>Processes missing files only after a successful traversal, within the covered directories.</summary>
    Task<int> MarkMissingAsync(long libraryId, ScanCoverage coverage, CancellationToken ct = default);
}

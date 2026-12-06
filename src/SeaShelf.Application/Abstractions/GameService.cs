using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;

namespace SeaShelf.Application.Abstractions;

public sealed record GameQuery(string? Keyword = null, int Page = 1, int PageSize = 60);

public sealed record GameDetail(
    long ItemId, string Title, GameSource Source, string LaunchTarget, string? InstalledDirectory,
    long PlaytimeSeconds, DateTimeOffset? LastPlayedAt, bool IsRunning, string? CoverPath);

public sealed record SteamImportSummary(
    int Added, int Updated, int Failed, OperationStatus Status = OperationStatus.Success, string? Error = null);

public sealed record GameDirectoryCandidate(string Directory, IReadOnlyList<string> Executables)
{
    public IReadOnlyList<string> Executables { get; } = Array.AsReadOnly(Executables.ToArray());
}

public interface IGameService
{
    Task<IReadOnlyList<GameCard>> GetGamesAsync(GameQuery query, CancellationToken ct = default);
    Task<GameDetail?> GetGameAsync(long itemId, CancellationToken ct = default);
    Task<SteamImportSummary> ImportFromSteamAsync(CancellationToken ct = default);
    Task<OperationResult<GameDetail>> AddManualGameAsync(string exePath, string? displayName, CancellationToken ct = default);
    Task<LaunchResult> LaunchAsync(long itemId, CancellationToken ct = default);
    Task<GameSession?> GetRunningSessionAsync(long itemId);
    Task SetPlaytimeAsync(long itemId, TimeSpan total, CancellationToken ct = default);
    Task SetCoverAsync(long itemId, string? localImagePath, CancellationToken ct = default);
    Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchCoversAsync(long itemId, CancellationToken ct = default);
    Task<OperationResult<string>> SetRemoteCoverAsync(
        long itemId, CoverCandidate candidate, CancellationToken ct = default);
    Task<IReadOnlyList<GameDirectoryCandidate>> FindDirectoryCandidatesAsync(
        long libraryId, CancellationToken ct = default);

    event EventHandler<GameSessionEndedEventArgs>? SessionEnded;
}

public interface IGameLibraryScanner
{
    Task<IReadOnlyList<GameDirectoryCandidate>> ScanLibraryAsync(Library library, CancellationToken ct = default);
}

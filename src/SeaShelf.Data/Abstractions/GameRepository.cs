using SeaShelf.Domain;

namespace SeaShelf.Data.Abstractions;

public sealed record StoredGame(
    long ItemId, string Title, GameSource Source, string LaunchTarget, string? WorkingDirectory,
    string? InstalledDirectory, string? SteamAppId, long PlaytimeSeconds, DateTimeOffset? LastPlayedAt,
    DateTimeOffset? RunningSinceUtc, DateTimeOffset? SessionHeartbeatUtc, string? CoverPath, bool PosterLocked);

public sealed record GameRegistration(
    long LibraryId, string Title, GameSource Source, string LaunchTarget,
    string? WorkingDirectory, string? InstalledDirectory, string? SteamAppId);

public interface IGameRepository
{
    Task<IReadOnlyList<GameCard>> QueryAsync(
        string? keyword, int page, int pageSize, CancellationToken ct = default);
    Task<StoredGame?> GetAsync(long itemId, CancellationToken ct = default);
    Task<StoredGame?> FindSteamAsync(long libraryId, string appId, CancellationToken ct = default);
    Task<StoredGame> UpsertAsync(GameRegistration game, CancellationToken ct = default);
    Task SetCoverAsync(
        long itemId, string? relativePath, bool locked, CancellationToken ct = default);
    Task SetPlaytimeAsync(long itemId, long totalSeconds, CancellationToken ct = default);
    Task<IReadOnlyList<StoredGame>> GetUnfinishedSessionsAsync(CancellationToken ct = default);
    Task<bool> TryStartSessionAsync(long itemId, DateTimeOffset startedAtUtc, CancellationToken ct = default);
    Task<bool> SetHeartbeatAsync(
        long itemId, DateTimeOffset startedAtUtc, DateTimeOffset heartbeatUtc, CancellationToken ct = default);
    Task<bool> CompleteSessionAsync(
        long itemId, DateTimeOffset startedAtUtc, long elapsedSeconds,
        DateTimeOffset? lastPlayedAtUtc, CancellationToken ct = default);
}

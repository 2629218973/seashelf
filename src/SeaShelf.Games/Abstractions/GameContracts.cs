using SeaShelf.Domain;

namespace SeaShelf.Games.Abstractions;

public sealed record LaunchResult(bool Started, string? Error);

public sealed record GameSession(long ItemId, DateTimeOffset StartedAtUtc);

public sealed record GameSessionResult(TimeSpan Duration, bool Matched, string? Error);

public sealed record GameLaunchHandle(long ItemId, string InstallDirectory, DateTimeOffset LaunchedAtUtc);

public sealed record SteamApp(string AppId, string Name, string InstallDirectory);

public sealed record CoverCandidate(string Id, string PreviewUrl, string ImageUrl);

public sealed record GameSessionObservation(DateTimeOffset StartedAtUtc, DateTimeOffset LastMatchedAtUtc);

public interface ISteamLibraryReader
{
    Task<string?> DetectSteamRootAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SteamApp>> ReadInstalledAppsAsync(string steamRoot, CancellationToken ct = default);
}

public interface IExeScanner
{
    Task<IReadOnlyList<string>> FindExecutablesAsync(string directory, CancellationToken ct = default);
}

public interface IGameLauncher
{
    Task<LaunchResult> LaunchAsync(
        GameSource source, string launchTarget, string? workingDirectory, CancellationToken ct = default);
}

public interface IGameProcessTracker
{
    Task<GameSessionResult> TrackAsync(
        GameLaunchHandle handle, TimeSpan pollInterval, CancellationToken ct = default);
    Task<GameSessionResult> TrackAsync(
        GameLaunchHandle handle, TimeSpan pollInterval, IGameSessionObserver observer,
        CancellationToken ct = default);
}

public interface IGameSessionObserver
{
    Task OnObservedAsync(long itemId, GameSessionObservation observation, CancellationToken ct = default);
}

public interface ICoverProvider
{
    Task<OperationResult<IReadOnlyList<CoverCandidate>>> SearchAsync(string gameName, CancellationToken ct = default);
}

public interface ISteamCoverProvider
{
    Task<OperationResult<string>> DownloadAsync(string appId, CancellationToken ct = default);
}

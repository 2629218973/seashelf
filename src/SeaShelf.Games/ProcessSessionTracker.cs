using System.Collections.Concurrent;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Games;

public sealed class ProcessSessionTracker(IProcessReader processes, TimeProvider clock) : IGameProcessTracker
{
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(60);
    private static readonly HashSet<string> SteamHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "steamservice", "steamwebhelper", "steamerrorreporter", "steamerrorreporter64",
        "gameoverlayui", "gameoverlayui64", "steamclient", "steamclient64"
    };
    private readonly ConcurrentDictionary<long, byte> activeSessions = new();

    public Task<GameSessionResult> TrackAsync(GameLaunchHandle handle, TimeSpan pollInterval,
        CancellationToken ct = default) => TrackCoreAsync(handle, pollInterval, null, ct);

    public Task<GameSessionResult> TrackAsync(GameLaunchHandle handle, TimeSpan pollInterval,
        IGameSessionObserver observer, CancellationToken ct = default) => TrackCoreAsync(handle, pollInterval, observer, ct);

    private async Task<GameSessionResult> TrackCoreAsync(GameLaunchHandle handle, TimeSpan pollInterval,
        IGameSessionObserver? observer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));
        if (string.IsNullOrWhiteSpace(handle.InstallDirectory))
            return new GameSessionResult(TimeSpan.Zero, false, "游戏安装目录不可用。");
        if (!activeSessions.TryAdd(handle.ItemId, 0))
            return new GameSessionResult(TimeSpan.Zero, false, "该游戏已有运行会话。");

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(handle.InstallDirectory));
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            var now = clock.GetUtcNow();
            var launchElapsed = now > handle.LaunchedAtUtc ? now - handle.LaunchedAtUtc : TimeSpan.Zero;
            var initialTick = clock.GetTimestamp();
            DateTimeOffset? startedAt = null;
            DateTimeOffset? lastMatchedAt = null;
            var emptyPolls = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var elapsed = clock.GetElapsedTime(initialTick);
                if (startedAt is null && launchElapsed + elapsed > DiscoveryTimeout)
                    break;
                var observed = now + elapsed;
                var matching = processes.GetProcesses().Where(process => IsMatch(process, prefix))
                    .Select(process => process.Id).ToHashSet();
                if (matching.Count > 0)
                {
                    startedAt ??= observed;
                    lastMatchedAt = observed;
                    emptyPolls = 0;
                    if (observer is not null)
                    {
                        var observation = new GameSessionObservation(startedAt.Value, observed);
                        await observer.OnObservedAsync(handle.ItemId, observation, ct).ConfigureAwait(false);
                    }
                }
                else if (startedAt is not null && ++emptyPolls >= 2)
                {
                    break;
                }

                var remaining = DiscoveryTimeout - launchElapsed - clock.GetElapsedTime(initialTick);
                if (startedAt is null && remaining <= TimeSpan.Zero)
                    break;
                var delay = startedAt is null && remaining < pollInterval ? remaining : pollInterval;
                await Task.Delay(delay, clock, ct).ConfigureAwait(false);
            }

            return startedAt is { } start && lastMatchedAt is { } last
                ? new GameSessionResult(last - start, true, null)
                : new GameSessionResult(TimeSpan.Zero, false, "60 秒内未检测到游戏进程。");
        }
        finally
        {
            activeSessions.TryRemove(handle.ItemId, out _);
        }
    }

    private static bool IsMatch(RunningProcess process, string prefix)
    {
        if (string.IsNullOrWhiteSpace(process.ExecutablePath) || !Path.IsPathFullyQualified(process.ExecutablePath)
            || SteamHelpers.Contains(Path.GetFileNameWithoutExtension(process.Name))
            || SteamHelpers.Contains(Path.GetFileNameWithoutExtension(process.ExecutablePath)))
            return false;
        try
        {
            return Path.GetFullPath(process.ExecutablePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
    }
}

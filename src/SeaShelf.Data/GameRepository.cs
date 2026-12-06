using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class GameRepository(
    IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate, TimeProvider? clock = null) : IGameRepository
{
    private readonly RepositoryWrites writes = new(factory, gate);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    internal static readonly Expression<Func<GameRow, GameCard>> Card = x => new GameCard(x.ItemId, x.Item.Title,
        x.Item.PosterPath, x.Source, x.PlaytimeSeconds, x.LastPlayedAt, x.RunningSinceUtc != null);

    public async Task<IReadOnlyList<GameCard>> QueryAsync(string? keyword, int page, int pageSize, CancellationToken ct = default)
    {
        var offset = ItemValues.PageOffset(page, pageSize);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var items = ItemValues.FilterKeyword(db.Items.AsNoTracking(), keyword);
        return await db.Games.AsNoTracking().Where(x => items.Any(item => item.Id == x.ItemId))
            .OrderByDescending(x => x.LastPlayedAt).ThenBy(x => x.Item.Title).ThenBy(x => x.ItemId)
            .Skip(offset).Take(pageSize).Select(Card).ToArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<StoredGame?> GetAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Games.AsNoTracking().Include(x => x.Item)
            .SingleOrDefaultAsync(x => x.ItemId == itemId, ct).ConfigureAwait(false);
        return row?.ToModel();
    }

    public async Task<StoredGame?> FindSteamAsync(long libraryId, string appId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appId);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Games.AsNoTracking().Include(x => x.Item)
            .SingleOrDefaultAsync(x => x.Item.LibraryId == libraryId && x.Source == GameSource.Steam
                && x.SteamAppId == appId, ct).ConfigureAwait(false);
        return row?.ToModel();
    }

    public Task<StoredGame> UpsertAsync(GameRegistration game, CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        if (!await db.Libraries.AnyAsync(x => x.Id == game.LibraryId && x.Type == LibraryType.Game, ct).ConfigureAwait(false))
            throw new InvalidOperationException("The game library does not exist.");

        var candidates = db.Games.Include(x => x.Item).Where(x => x.Item.LibraryId == game.LibraryId && x.Source == game.Source);
        GameRow? row;
        var launchTarget = game.LaunchTarget;
        if (game.Source == GameSource.Steam)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(game.SteamAppId);
            row = await candidates.FirstOrDefaultAsync(x => x.SteamAppId == game.SteamAppId, ct).ConfigureAwait(false);
        }
        else
        {
            launchTarget = ItemValues.FullPath(launchTarget);
            var key = ItemValues.PathKey(launchTarget);
            var existing = await candidates.ToArrayAsync(ct).ConfigureAwait(false);
            row = existing.FirstOrDefault(x => ItemValues.PathKey(x.LaunchTarget) == key);
        }

        var now = time.GetUtcNow();
        if (row == null)
        {
            row = new GameRow { Source = game.Source, Item = ItemValues.NewItem(game.LibraryId, ItemType.Game, game.Title, now) };
            db.Games.Add(row);
        }

        row.Item.Title = game.Title;
        row.Item.SortTitle = ItemValues.TitleKey(game.Title);
        row.Item.MatchState = MatchState.ManualMatched;
        ItemValues.Touch(row.Item, now);
        row.LaunchTarget = launchTarget;
        row.InstalledDir = game.InstalledDirectory;
        row.WorkingDir = game.WorkingDirectory;
        row.SteamAppId = game.SteamAppId;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return row.ToModel();
    }, ct);

    public Task SetCoverAsync(long itemId, string? relativePath, bool locked, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var item = await db.Items.SingleOrDefaultAsync(x => x.Id == itemId && x.Type == ItemType.Game, ct)
                .ConfigureAwait(false);
            if (item == null || (item.PosterLocked && !locked))
                return false;

            item.PosterPath = relativePath;
            item.PosterLocked = locked;
            ItemValues.Touch(item, time.GetUtcNow());
            return true;
        }, ct);

    public Task SetPlaytimeAsync(long itemId, long totalSeconds, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(totalSeconds);
        return writes.RunAsync(db => db.Games.Where(x => x.ItemId == itemId)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.PlaytimeSeconds, totalSeconds), ct), ct);
    }

    public async Task<IReadOnlyList<StoredGame>> GetUnfinishedSessionsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Games.AsNoTracking().Include(x => x.Item).Where(x => x.RunningSinceUtc != null)
            .OrderBy(x => x.ItemId).ToArrayAsync(ct).ConfigureAwait(false);
        return rows.Select(x => x.ToModel()).ToArray();
    }

    public Task<bool> TryStartSessionAsync(long itemId, DateTimeOffset startedAtUtc, CancellationToken ct = default) =>
        writes.RunAsync(async db => await db.Games.Where(x => x.ItemId == itemId && x.RunningSinceUtc == null)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.RunningSinceUtc, startedAtUtc)
                .SetProperty(row => row.SessionHeartbeatUtc, (DateTimeOffset?)null), ct).ConfigureAwait(false) != 0, ct);

    public Task<bool> SetHeartbeatAsync(long itemId, DateTimeOffset startedAtUtc,
        DateTimeOffset heartbeatUtc, CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        if (heartbeatUtc < startedAtUtc)
            return false;

        return await db.Games.Where(x => x.ItemId == itemId && x.RunningSinceUtc == startedAtUtc
                && (x.SessionHeartbeatUtc == null || x.SessionHeartbeatUtc <= heartbeatUtc))
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.SessionHeartbeatUtc, heartbeatUtc), ct).ConfigureAwait(false) != 0;
    }, ct);

    public Task<bool> CompleteSessionAsync(long itemId, DateTimeOffset startedAtUtc, long elapsedSeconds,
        DateTimeOffset? lastPlayedAtUtc, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(elapsedSeconds);
        return writes.RunAsync(async db =>
        {
            var row = await db.Games.SingleOrDefaultAsync(x => x.ItemId == itemId && x.RunningSinceUtc == startedAtUtc, ct)
                .ConfigureAwait(false);
            if (row == null)
                return false;

            row.PlaytimeSeconds = checked(row.PlaytimeSeconds + elapsedSeconds);
            if (lastPlayedAtUtc != null && (row.LastPlayedAt == null || lastPlayedAtUtc > row.LastPlayedAt))
                row.LastPlayedAt = lastPlayedAtUtc;

            row.RunningSinceUtc = null;
            row.SessionHeartbeatUtc = null;
            return true;
        }, ct);
    }
}

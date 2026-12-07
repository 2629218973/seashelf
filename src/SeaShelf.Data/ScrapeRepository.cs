using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class ScrapeRepository(IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate) : IScrapeRepository
{
    private readonly RepositoryWrites writes = new(factory, gate);

    public Task EnqueueAsync(IReadOnlyCollection<long> itemIds, string provider, int priority,
        DateTimeOffset now, CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        var ids = itemIds.Distinct().ToArray();
        var found = await db.Items.Where(x => ids.Contains(x.Id)).ToArrayAsync(ct).ConfigureAwait(false);
        foreach (var item in found)
            await EnqueueItemAsync(db, item, provider, priority, now, ct, resetCompleted: true).ConfigureAwait(false);

        return true;
    }, ct);

    public async Task<ScrapeCounts> GetCountsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var groups = await db.Queue.AsNoTracking().GroupBy(x => x.State)
            .Select(x => new { State = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.State, x => x.Count, ct).ConfigureAwait(false);
        var lastError = await db.Queue.AsNoTracking().Where(x => x.LastError != null)
            .OrderByDescending(x => x.UpdatedAt).ThenByDescending(x => x.Id)
            .Select(x => x.LastError).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return new ScrapeCounts(groups.GetValueOrDefault(ScrapeEntryState.Pending), groups.GetValueOrDefault(ScrapeEntryState.Running),
            groups.GetValueOrDefault(ScrapeEntryState.Done), groups.GetValueOrDefault(ScrapeEntryState.Failed), lastError);
    }

    public Task<ScrapeWorkItem?> ClaimNextAsync(DateTimeOffset now, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var pending = await db.Queue.Where(x => x.State == ScrapeEntryState.Pending
                    && (x.NextAttemptAt == null || x.NextAttemptAt <= now))
                .Where(x => !db.Queue.Any(parent => parent.Provider == x.Provider
                    && (parent.State == ScrapeEntryState.Pending || parent.State == ScrapeEntryState.Running)
                    && (parent.ItemId == x.Item.ParentId || (x.Item.Parent != null && parent.ItemId == x.Item.Parent.ParentId))))
                .OrderBy(x => x.Priority).ThenBy(x => x.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (pending == null)
                return null;

            pending.State = ScrapeEntryState.Running;
            pending.Generation = checked(pending.Generation + 1);
            pending.UpdatedAt = now;
            return pending.ToModel();
        }, ct);

    public async Task<ScrapeItem?> GetItemAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await db.Items.AsNoTracking().Where(x => x.Id == itemId)
            .Select(x => new ScrapeItem(x.Id, x.Type, x.Title, x.Provider, x.ProviderId, x.PosterLocked,
                x.UpdatedAt, x.PosterPath, x.SeasonNumber, x.EpisodeNumber, x.ParentId,
                x.Parent == null ? null : (x.Parent.Parent == null ? x.Parent.ProviderId : x.Parent.Parent.ProviderId)))
            .SingleOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> TryApplyMetadataAsync(long itemId, string provider, string providerId,
        DateTimeOffset expectedUpdatedAtUtc, ScrapeMetadataUpdate update, DateTimeOffset now, CancellationToken ct = default)
    {
        try
        {
            return await writes.RunAsync(async db =>
            {
                var item = await db.Items.SingleOrDefaultAsync(x => x.Id == itemId, ct).ConfigureAwait(false);
                if (item == null || item.Provider != provider || item.ProviderId != providerId || item.UpdatedAt != expectedUpdatedAtUtc)
                    return false;

                if (item.MatchState != MatchState.ManualMatched && !string.IsNullOrWhiteSpace(update.Title))
                {
                    item.Title = update.Title;
                    item.SortTitle = ItemValues.TitleKey(update.Title);
                }

                item.OriginalTitle = update.OriginalTitle ?? item.OriginalTitle;
                item.Year = update.Year ?? item.Year;
                item.Overview = update.Overview ?? item.Overview;
                item.Genres = update.Genres ?? item.Genres;
                if (!item.PosterLocked && update.PosterPath != null)
                    item.PosterPath = update.PosterPath;

                item.BackdropPath = update.BackdropPath ?? item.BackdropPath;
                ItemValues.Touch(item, now);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public Task SetOutcomeAsync(long queueId, long generation, ScrapeEntryState state, int attempts, DateTimeOffset? nextAttemptAt,
        string? error, DateTimeOffset now, CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        var entry = await db.Queue.SingleOrDefaultAsync(
            x => x.Id == queueId && x.Generation == generation && x.State == ScrapeEntryState.Running, ct).ConfigureAwait(false);
        if (entry == null)
            return false;

        entry.State = entry.RerunRequested ? ScrapeEntryState.Pending : state;
        entry.Attempts = entry.RerunRequested ? 0 : attempts;
        entry.NextAttemptAt = entry.RerunRequested ? null : nextAttemptAt;
        entry.LastError = entry.RerunRequested ? null : error;
        entry.RerunRequested = false;
        entry.UpdatedAt = now;
        return true;
    }, ct);

    public Task RecoverRunningAsync(DateTimeOffset now, CancellationToken ct = default) =>
        writes.RunAsync(db => db.Queue.Where(x => x.State == ScrapeEntryState.Running)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.State, ScrapeEntryState.Pending)
                .SetProperty(row => row.Attempts, row => row.RerunRequested ? 0 : row.Attempts)
                .SetProperty(row => row.LastError, row => row.RerunRequested ? null : row.LastError)
                .SetProperty(row => row.RerunRequested, false)
                .SetProperty(row => row.NextAttemptAt, now).SetProperty(row => row.UpdatedAt, now), ct), ct);

    public Task RequeueFailedAsync(DateTimeOffset now, CancellationToken ct = default) =>
        writes.RunAsync(db => db.Queue.Where(x => x.State == ScrapeEntryState.Failed)
            .ExecuteUpdateAsync(x => x.SetProperty(row => row.State, ScrapeEntryState.Pending)
                .SetProperty(row => row.Attempts, 0).SetProperty(row => row.NextAttemptAt, now)
                .SetProperty(row => row.LastError, (string?)null).SetProperty(row => row.UpdatedAt, now), ct), ct);

    public Task<bool> SetManualCoverAsync(long itemId, string localPosterPath, DateTimeOffset now,
        CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localPosterPath);
        var item = await db.Items.SingleOrDefaultAsync(x => x.Id == itemId, ct).ConfigureAwait(false);
        if (item == null)
            return false;

        item.PosterPath = localPosterPath;
        item.PosterLocked = true;
        ItemValues.Touch(item, now);
        return true;
    }, ct);

    public Task<bool> RestoreAutomaticCoverAsync(long itemId, string provider, DateTimeOffset now, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var item = await db.Items.SingleOrDefaultAsync(x => x.Id == itemId && x.Provider == provider, ct)
                .ConfigureAwait(false);
            if (item == null || item.ProviderId == null)
                return false;

            item.PosterLocked = false;
            ItemValues.Touch(item, now);
            await EnqueueItemAsync(db, item, provider, 100, now, ct, resetCompleted: true).ConfigureAwait(false);
            return true;
        }, ct);

    internal static async Task EnqueueItemAsync(SeaShelfDbContext db, ItemRow item, string provider, int priority,
        DateTimeOffset now, CancellationToken ct, bool resetCompleted = false)
    {
        var queued = db.Queue.Local.FirstOrDefault(x => (x.Item == item || (item.Id != 0 && x.ItemId == item.Id))
            && x.Provider == provider);
        if (queued == null && item.Id != 0)
            queued = await db.Queue.SingleOrDefaultAsync(x => x.ItemId == item.Id && x.Provider == provider, ct).ConfigureAwait(false);

        if (queued == null)
        {
            db.Queue.Add(new ScrapeRow
            {
                Item = item,
                Provider = provider,
                Priority = priority,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        else if (resetCompleted && queued.State == ScrapeEntryState.Running)
        {
            queued.RerunRequested = true;
            queued.Priority = Math.Min(queued.Priority, priority);
            queued.UpdatedAt = now;
        }
        else if (resetCompleted && (queued.State != ScrapeEntryState.Pending || queued.Attempts != 0 ||
            queued.NextAttemptAt != null || queued.LastError != null))
        {
            queued.Priority = queued.State == ScrapeEntryState.Pending ? Math.Min(queued.Priority, priority) : priority;
            queued.State = ScrapeEntryState.Pending;
            queued.NextAttemptAt = null;
            queued.Attempts = 0;
            queued.LastError = null;
            queued.UpdatedAt = now;
        }
        else if (queued.State == ScrapeEntryState.Pending && priority < queued.Priority)
        {
            queued.Priority = priority;
            queued.UpdatedAt = now;
        }
    }
}

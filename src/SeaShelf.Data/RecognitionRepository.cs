using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class RecognitionRepository(
    IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate, TimeProvider? clock = null)
    : IRecognitionReader, IRecognitionWriter
{
    private readonly RepositoryWrites writes = new(factory, gate);
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public async Task<ItemRecognitionInfo?> GetRecognitionInfoAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(x => x.Id == itemId, ct).ConfigureAwait(false);
        return item?.RecognitionInfo();
    }

    public async Task<ItemRecognitionInfo?> FindBindingAsync(
        long libraryId, string relativePath, long sizeBytes, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var key = ItemValues.RelativePathKey(relativePath);
        var item = await db.Bindings.AsNoTracking()
            .Where(x => x.LibraryId == libraryId && x.RelativePath == key && x.SizeBytes == sizeBytes)
            .Select(x => x.Item).SingleOrDefaultAsync(ct).ConfigureAwait(false);
        return item?.RecognitionInfo();
    }

    public async Task<IReadOnlyList<ItemRecognitionInfo>> FindCandidatesAsync(long libraryId, ItemType type,
        string normalizedTitle, int? year, string? provider, string? providerId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var items = db.Items.AsNoTracking().Where(x => x.LibraryId == libraryId && x.Type == type);
        if (provider != null && providerId != null)
        {
            var exact = await items.Where(x => x.Provider == provider && x.ProviderId == providerId)
                .OrderBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
            if (exact.Length > 0)
                return exact.Select(x => x.RecognitionInfo()).ToArray();
        }

        if (year == null || string.IsNullOrWhiteSpace(normalizedTitle))
            return [];

        var key = ItemValues.TitleKey(normalizedTitle);
        var sameYear = await items.Where(x => x.Year == year &&
                (provider == null || providerId == null || x.Provider == null || x.ProviderId == null))
            .OrderBy(x => x.Id).ToArrayAsync(ct).ConfigureAwait(false);
        return sameYear.Where(x => x.SortTitle == key || ItemValues.TitleKey(x.Title) == key ||
                (x.OriginalTitle != null && ItemValues.TitleKey(x.OriginalTitle) == key))
            .Select(x => x.RecognitionInfo()).ToArray();
    }

    public Task<long> CreateItemAsync(long libraryId, ItemType type, string title, int? year,
        string? originalTitle, long? parentId, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            if (parentId != null && !await db.Items.AnyAsync(x => x.Id == parentId && x.LibraryId == libraryId, ct)
                .ConfigureAwait(false))
                throw new InvalidOperationException("The parent item does not belong to the library.");

            var item = ItemValues.NewItem(libraryId, type, title, time.GetUtcNow());
            item.OriginalTitle = originalTitle;
            item.Year = year;
            item.ParentId = parentId;
            item.MatchState = MatchState.ManualMatched;
            db.Items.Add(item);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            return item.Id;
        }, ct);

    public Task<bool> ApplyRecognitionAsync(long itemId, RecognitionPlan plan, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var item = await db.Items.Include(x => x.Library).SingleOrDefaultAsync(x => x.Id == itemId, ct)
                .ConfigureAwait(false);
            if (item == null || item.Type != plan.Type || (plan.ExistingItemId != null && plan.ExistingItemId != itemId))
                return false;

            var now = time.GetUtcNow();
            await ApplyPlanAsync(db, item.LibraryId, plan with { ExistingItemId = itemId }, null, now, isScan: false, ct)
                .ConfigureAwait(false);
            if (plan.SaveBinding)
            {
                var files = await db.Files.Where(x => x.ItemId == itemId).ToArrayAsync(ct).ConfigureAwait(false);
                foreach (var file in files)
                {
                    await SaveBindingAsync(db, item, Path.GetRelativePath(item.Library.RootPath, file.Path),
                        file.SizeBytes, plan, now, ct).ConfigureAwait(false);
                }
            }

            return true;
        }, ct);

    public Task SetSeasonNumberAsync(long itemId, int seasonNumber, CancellationToken ct = default) =>
        writes.RunAsync(db => SeasonCorrection.ApplyAsync(db, itemId, seasonNumber, time.GetUtcNow(), ct), ct);

    public Task<bool> SetDismissedAsync(long itemId, bool dismissed, CancellationToken ct = default) =>
        writes.RunAsync(async db =>
        {
            var item = await db.Items.SingleOrDefaultAsync(x => x.Id == itemId, ct).ConfigureAwait(false);
            if (item == null)
                return false;

            item.RecognitionDismissed = dismissed;
            ItemValues.Touch(item, time.GetUtcNow());
            return true;
        }, ct);

    internal static async Task SaveBindingAsync(SeaShelfDbContext db, ItemRow item, string relativePath,
        long size, RecognitionPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        var key = ItemValues.RelativePathKey(relativePath);
        var source = plan.MatchState == MatchState.ManualMatched ? BindingSource.Manual : BindingSource.Auto;
        var binding = db.Bindings.Local.FirstOrDefault(
            x => x.LibraryId == item.LibraryId && x.RelativePath == key && x.SizeBytes == size)
            ?? await db.Bindings.SingleOrDefaultAsync(
                x => x.LibraryId == item.LibraryId && x.RelativePath == key && x.SizeBytes == size, ct).ConfigureAwait(false);
        if (binding != null && binding.BoundBy == BindingSource.Manual && source != BindingSource.Manual)
            return;

        if (binding == null)
        {
            binding = new BindingRow { LibraryId = item.LibraryId, RelativePath = key, SizeBytes = size, CreatedAt = now };
            db.Bindings.Add(binding);
        }

        binding.Item = item;
        binding.Confidence = plan.Confidence;
        binding.BoundBy = source;
    }

    internal static async Task<ItemRow> ApplyPlanAsync(SeaShelfDbContext db, long libraryId, RecognitionPlan plan,
        ItemRow? fallback, DateTimeOffset now, bool isScan, CancellationToken ct)
    {
        ItemRow? item = null;
        if (plan.ExistingItemId is { } existingId)
        {
            item = await db.Items.FindAsync([existingId], ct).ConfigureAwait(false);
            if (item == null || item.LibraryId != libraryId || item.Type != plan.Type)
                throw new InvalidOperationException("The recognition plan references an item outside the library or type.");
        }

        ItemRow? parent = null;
        if (plan.Parent != null)
        {
            var allowedParent = plan.Type switch
            {
                ItemType.Season => ItemType.Series,
                ItemType.Episode => ItemType.Season,
                ItemType.Track => ItemType.Album,
                _ => (ItemType?)null
            };
            if (plan.Parent.Type != allowedParent)
                throw new InvalidOperationException("The recognition plan has an invalid parent type.");

            parent = await ApplyPlanAsync(db, libraryId, plan.Parent, null, now, isScan, ct).ConfigureAwait(false);
        }

        if (item is { Type: ItemType.Season, SeasonNumber: { } storedNumber } && plan.SeasonNumber != storedNumber)
            plan = plan with { SeasonNumber = storedNumber, Title = item.Title };

        if (plan.Type == ItemType.Episode && parent?.SeasonNumber is { } seasonNumber && plan.SeasonNumber != seasonNumber)
        {
            plan = plan with { SeasonNumber = seasonNumber };
            if (plan.EpisodeNumber is { } episodeNumber && parent.Parent is { Provider: { } providerName, ProviderId: { } seriesId } series)
                plan = plan with
                {
                    Provider = providerName,
                    ProviderId = ItemValues.EpisodeProviderId(seriesId, seasonNumber, episodeNumber),
                    MatchState = series.MatchState,
                    Confidence = series.MatchConfidence ?? 0,
                    EnqueueScrape = true
                };
        }
        else if (item is { Type: ItemType.Episode, SeasonNumber: { } storedSeason } && parent == null && plan.SeasonNumber != storedSeason)
        {
            plan = plan with { SeasonNumber = storedSeason, Provider = item.Provider, ProviderId = item.ProviderId };
        }

        item ??= await FindSharedItemAsync(db, libraryId, plan, parent, ct).ConfigureAwait(false);
        item ??= fallback;
        if (item == null)
        {
            item = ItemValues.NewItem(libraryId, plan.Type, plan.Title, now);
            db.Items.Add(item);
        }

        var identity = (item.Provider, item.ProviderId);
        if (parent != null)
            item.Parent = parent;

        ItemValues.Apply(item, plan, now, isScan);
        if (plan.EnqueueScrape && item.Provider is { } provider)
        {
            var refresh = !isScan || identity != (item.Provider, item.ProviderId);
            await ScrapeRepository.EnqueueItemAsync(db, item, provider, 100, now, ct, resetCompleted: refresh)
                .ConfigureAwait(false);
            if (refresh && item is { Type: ItemType.Series, Id: > 0, ProviderId: not null })
                await QueueSeriesEpisodesAsync(db, item, identity, now, ct).ConfigureAwait(false);
        }

        return item;
    }

    private static async Task QueueSeriesEpisodesAsync(SeaShelfDbContext db, ItemRow series,
        (string? Provider, string? ProviderId) previous, DateTimeOffset now, CancellationToken ct)
    {
        var seasons = await db.Items.Where(x => x.LibraryId == series.LibraryId && x.Type == ItemType.Season
            && x.ParentId == series.Id).ToDictionaryAsync(x => x.Id, ct).ConfigureAwait(false);
        if (seasons.Count == 0)
            return;

        var seasonIds = seasons.Keys.ToArray();
        var episodes = await db.Items.Where(x => x.LibraryId == series.LibraryId && x.Type == ItemType.Episode
            && x.ParentId != null && seasonIds.Contains(x.ParentId.Value) && x.EpisodeNumber != null)
            .ToArrayAsync(ct).ConfigureAwait(false);
        var provider = series.Provider!;
        foreach (var season in seasons.Values)
        {
            if (season.MatchState == MatchState.ManualMatched)
                continue;

            season.MatchState = series.MatchState;
            season.MatchConfidence = series.MatchConfidence;
            ItemValues.Touch(season, now);
        }

        foreach (var episode in episodes)
        {
            if (seasons[episode.ParentId!.Value].SeasonNumber is not { } seasonNumber || episode.EpisodeNumber is not { } number)
                continue;

            var id = ItemValues.EpisodeProviderId(series.ProviderId!, seasonNumber, number);
            var oldId = previous.ProviderId is null ? null : ItemValues.EpisodeProviderId(previous.ProviderId, seasonNumber, number);
            var changed = (episode.Provider, episode.ProviderId) != (provider, id);
            if (episode.MatchState == MatchState.ManualMatched && episode.ProviderId != null && changed
                && (oldId == null || (episode.Provider, episode.ProviderId) != (previous.Provider, oldId)))
                continue;

            var state = episode.MatchState == MatchState.ManualMatched ? MatchState.ManualMatched : series.MatchState;
            if (changed || episode.MatchState != state)
            {
                episode.Provider = provider;
                episode.ProviderId = id;
                episode.MatchState = state;
                episode.MatchConfidence = series.MatchConfidence;
                ItemValues.Touch(episode, now);
            }

            await ScrapeRepository.EnqueueItemAsync(db, episode, provider, 100, now, ct, resetCompleted: changed)
                .ConfigureAwait(false);
            var files = await db.Files.Where(x => x.ItemId == episode.Id).ToArrayAsync(ct).ConfigureAwait(false);
            var plan = new RecognitionPlan(episode.Id, episode.Type, episode.Title, episode.Year, provider, id,
                episode.MatchConfidence ?? 0, state);
            foreach (var file in files)
            {
                var library = await db.Libraries.FindAsync([series.LibraryId], ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The matched series has no library.");
                await SaveBindingAsync(db, episode, Path.GetRelativePath(library.RootPath, file.Path),
                    file.SizeBytes, plan, now, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<ItemRow?> FindSharedItemAsync(SeaShelfDbContext db, long libraryId, RecognitionPlan plan,
        ItemRow? parent, CancellationToken ct)
    {
        if (plan.Type == ItemType.Track)
            return null;

        var items = db.Items.Where(x => x.LibraryId == libraryId && x.Type == plan.Type);
        var local = db.Items.Local.Where(x => x.LibraryId == libraryId && x.Type == plan.Type);
        if (plan.Type is ItemType.Season or ItemType.Episode && parent != null)
        {
            if (plan.Type == ItemType.Episode && plan.EpisodeNumber == null)
                return null;

            if (plan.Type == ItemType.Season && plan.GroupingKey != null)
                return local.FirstOrDefault(x => x.Parent == parent && x.GroupingKey == plan.GroupingKey)
                    ?? (parent.Id == 0 ? null : await items.FirstOrDefaultAsync(x => x.ParentId == parent.Id
                        && x.GroupingKey == plan.GroupingKey, ct).ConfigureAwait(false));

            var sibling = local.FirstOrDefault(x => x.Parent == parent && x.SeasonNumber == plan.SeasonNumber
                && x.EpisodeNumber == plan.EpisodeNumber);
            if (sibling != null || parent.Id == 0)
                return sibling;

            return await items.FirstOrDefaultAsync(x => x.ParentId == parent.Id && x.SeasonNumber == plan.SeasonNumber
                && x.EpisodeNumber == plan.EpisodeNumber, ct).ConfigureAwait(false);
        }

        var byProvider = plan.Provider != null && plan.ProviderId != null;
        if (byProvider)
        {
            var exact = local.FirstOrDefault(x => x.Provider == plan.Provider && x.ProviderId == plan.ProviderId)
                ?? await items.Where(x => x.Provider == plan.Provider && x.ProviderId == plan.ProviderId)
                    .OrderBy(x => x.Id).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (exact != null)
                return exact;
        }

        if (plan.GroupingKey != null)
        {
            var grouped = local.FirstOrDefault(x => x.GroupingKey == plan.GroupingKey
                && (!byProvider || x.Provider == null || x.ProviderId == null))
                ?? await items.FirstOrDefaultAsync(x => x.GroupingKey == plan.GroupingKey
                    && (!byProvider || x.Provider == null || x.ProviderId == null), ct).ConfigureAwait(false);
            if (grouped != null || !byProvider)
                return grouped;
        }

        if (plan.Year == null || plan.Type is not (ItemType.Movie or ItemType.Series))
            return null;

        var title = ItemValues.TitleKey(plan.Title);
        if (title.Length == 0)
            return null;

        var persisted = await items.Where(x => x.Year == plan.Year && x.SortTitle == title
                && (!byProvider || x.Provider == null || x.ProviderId == null))
            .Take(2).ToArrayAsync(ct).ConfigureAwait(false);
        var candidates = persisted.Concat(local).Distinct().Where(x => x.Year == plan.Year && x.SortTitle == title
                && (!byProvider || x.Provider == null || x.ProviderId == null))
            .Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }
}

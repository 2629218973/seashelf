using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class ScanRepository(
    IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate, TimeProvider? clock = null)
    : IScanUnitOfWork, IScanFileReader
{
    private readonly RepositoryWrites transactions = new(factory, gate);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private const int MaxBatchSize = 500;

    public async Task<StoredFile?> FindAsync(long libraryId, string path, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var key = ItemValues.PathKey(path);
        var file = await db.Files.AsNoTracking().SingleOrDefaultAsync(
            x => x.Item.LibraryId == libraryId && x.PathKey == key, ct).ConfigureAwait(false);
        return file?.ToStoredFile();
    }

    public Task<IReadOnlyList<ScanCommitResult>> CommitAsync(
        long libraryId, IReadOnlyList<ScanWrite> writes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(writes.Count, MaxBatchSize);
        ct.ThrowIfCancellationRequested();
        if (writes.Count == 0)
            return Task.FromResult<IReadOnlyList<ScanCommitResult>>([]);

        return transactions.RunAsync<IReadOnlyList<ScanCommitResult>>(async db =>
        {
            var library = await db.Libraries.SingleAsync(x => x.Id == libraryId, ct).ConfigureAwait(false);
            var observations = writes.Select(write =>
            {
                var relativePath = Path.GetRelativePath(library.RootPath, ItemValues.FullPath(write.File.Path));
                var key = ItemValues.RelativePathKey(relativePath);
                if (Path.IsPathRooted(relativePath) || key is "" or ".." || key.StartsWith("../", StringComparison.Ordinal)
                    || key != ItemValues.RelativePathKey(write.File.RelativePath))
                    throw new ArgumentException("The observation path does not match its library-relative path.", nameof(writes));

                return (Write: write, Key: ItemValues.PathKey(write.File.Path));
            }).ToArray();
            var keys = observations.Select(x => x.Key).ToArray();
            var files = await db.Files.Include(x => x.Item).Where(x => keys.Contains(x.PathKey))
                .ToDictionaryAsync(x => x.PathKey, ct).ConfigureAwait(false);
            var results = new List<(string RelativePath, FileRow File, bool Added)>(writes.Count);
            var reclassifications = new List<MovieReclassification>();
            var now = time.GetUtcNow();
            db.ChangeTracker.AutoDetectChangesEnabled = false;

            foreach (var (write, key) in observations)
            {
                ct.ThrowIfCancellationRequested();
                files.TryGetValue(key, out var existing);
                if (existing != null && existing.Item.LibraryId != libraryId)
                    throw new InvalidOperationException("The file path belongs to another library.");

                var plan = write.Recognition;
                var previousItem = existing?.Item;
                var preserveMovie = previousItem is { Type: ItemType.Movie } &&
                    (previousItem.MatchState == MatchState.ManualMatched ||
                        plan is { Type: ItemType.Episode, EpisodeNumber: null });
                var preserveEpisode = previousItem is { Type: ItemType.Episode } &&
                    (plan.ExistingItemId != previousItem.Id || plan.SeasonNumber != previousItem.SeasonNumber ||
                        plan.ProviderId != previousItem.ProviderId || plan.Title != previousItem.Title) &&
                    await HasManualBindingAsync(db, previousItem, write.File, ct).ConfigureAwait(false);
                var preserveItem = preserveMovie || preserveEpisode;
                var fallback = previousItem?.Type == plan.Type ? previousItem : null;
                var item = preserveItem ? previousItem!
                    : await RecognitionRepository.ApplyPlanAsync(db, libraryId, plan, fallback, now, isScan: true, ct)
                        .ConfigureAwait(false);
                var file = existing ?? new FileRow { PathKey = key };
                file.Item = item;
                UpdateFile(file, write.File, now);

                if (existing == null)
                {
                    db.Files.Add(file);
                    files.Add(key, file);
                }

                var confirmedSeason = item.Type == ItemType.Episode &&
                    item.Parent is { MatchState: MatchState.ManualMatched, SeasonNumber: not null };
                if (!preserveItem && (plan.SaveBinding || confirmedSeason))
                {
                    var binding = confirmedSeason ? plan with { MatchState = MatchState.ManualMatched } : plan;
                    await RecognitionRepository.SaveBindingAsync(db, item, write.File.RelativePath,
                        write.File.SizeBytes, binding, now, ct).ConfigureAwait(false);
                }

                if (previousItem is { Type: ItemType.Movie } && item.Type == ItemType.Episode)
                    reclassifications.Add(new MovieReclassification(previousItem, item, file, write.File.RelativePath));

                results.Add((write.File.RelativePath, file, existing == null));
            }

            db.ChangeTracker.AutoDetectChangesEnabled = true;
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            if (reclassifications.Count != 0)
                await MovieReclassification.ReconcileAsync(db, reclassifications, now, ct).ConfigureAwait(false);

            return results.Select(x => new ScanCommitResult(x.RelativePath, x.File.ItemId, x.File.Id, x.Added)).ToArray();
        }, ct);
    }

    public Task<bool> RestoreUnchangedFileAsync(long libraryId, FileObservation file, CancellationToken ct = default) =>
        transactions.RunAsync(async db =>
        {
            var key = ItemValues.PathKey(file.Path);
            return await db.Files.Where(x => x.Item.LibraryId == libraryId && x.PathKey == key && x.Missing
                    && x.SizeBytes == file.SizeBytes && x.MtimeUtc == file.ModifiedAtUtc)
                .ExecuteUpdateAsync(x => x.SetProperty(row => row.Missing, false), ct).ConfigureAwait(false) != 0;
        }, ct);

    public Task<int> MarkMissingAsync(long libraryId, ScanCoverage coverage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ct.ThrowIfCancellationRequested();
        var completed = coverage.CompletedRelativeDirectories.Select(ItemValues.RelativePathKey).ToHashSet();
        if (!completed.Contains(""))
            return Task.FromResult(0);

        var seen = coverage.SeenRelativePaths.Select(ItemValues.RelativePathKey).ToHashSet();
        return transactions.RunAsync(async db =>
        {
            var root = await db.Libraries.Where(x => x.Id == libraryId).Select(x => x.RootPath)
                .SingleAsync(ct).ConfigureAwait(false);
            var active = await db.Files.Where(x => x.Item.LibraryId == libraryId && !x.Missing)
                .Select(x => new { x.Id, x.Path }).ToArrayAsync(ct).ConfigureAwait(false);
            var missing = active.Where(file =>
            {
                var relative = Path.GetRelativePath(root, file.Path);
                var directory = Path.GetDirectoryName(relative) ?? "";
                return completed.Contains(ItemValues.RelativePathKey(directory)) && !seen.Contains(ItemValues.RelativePathKey(relative));
            }).Select(file => file.Id);
            var changed = 0;
            foreach (var batch in missing.Chunk(MaxBatchSize))
            {
                changed += await db.Files.Where(x => batch.Contains(x.Id))
                    .ExecuteUpdateAsync(x => x.SetProperty(row => row.Missing, true), ct).ConfigureAwait(false);
            }

            return changed;
        }, ct);
    }

    private static Task<bool> HasManualBindingAsync(SeaShelfDbContext db, ItemRow item, FileObservation file, CancellationToken ct)
    {
        var key = ItemValues.RelativePathKey(file.RelativePath);
        return db.Bindings.AnyAsync(x => x.LibraryId == item.LibraryId && x.ItemId == item.Id &&
            x.RelativePath == key && x.SizeBytes == file.SizeBytes && x.BoundBy == BindingSource.Manual, ct);
    }

    private static void UpdateFile(FileRow file, FileObservation observation, DateTimeOffset now)
    {
        file.Path = ItemValues.FullPath(observation.Path);
        file.SizeBytes = observation.SizeBytes;
        file.MtimeUtc = observation.ModifiedAtUtc;
        file.Missing = false;
        if (observation.Probe is not { } probe)
            return;

        file.DurationMs = probe.DurationMs;
        file.Width = probe.Width;
        file.Height = probe.Height;
        file.Container = probe.Container;
        file.VideoCodec = probe.VideoCodec;
        file.AudioCodec = probe.AudioCodec;
        file.AudioTracks = JsonSerializer.Serialize(probe.AudioTracks);
        file.SubtitleTracks = JsonSerializer.Serialize(probe.SubtitleTracks);
        file.LastProbedAt = now;
    }
}

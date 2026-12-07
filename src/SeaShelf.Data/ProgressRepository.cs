using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

public sealed class ProgressRepository(IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate) : IProgressRepository
{
    private readonly RepositoryWrites writes = new(factory, gate);

    public async Task<PlaybackProgress?> GetAsync(long itemId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.Progress.AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == itemId, ct).ConfigureAwait(false);
        return row?.ToModel();
    }

    public Task SaveAsync(PlaybackProgress progress, CancellationToken ct = default) => writes.RunAsync(async db =>
    {
        var itemId = progress.ItemId;
        var lastFileId = progress.LastFileId;
        if (lastFileId is { } fileId)
        {
            var fileOwner = await db.Files.Where(x => x.Id == fileId)
                .Select(x => new { x.ItemId, x.Item.Type, x.Item.LibraryId }).SingleOrDefaultAsync(ct).ConfigureAwait(false);
            if (fileOwner?.ItemId != itemId)
            {
                // A playing file can move from a movie to an episode during a full scan.
                if (fileOwner is { Type: ItemType.Episode } && !await db.Items.AnyAsync(x => x.Id == itemId
                    && (x.Type != ItemType.Movie || x.LibraryId != fileOwner.LibraryId), ct).ConfigureAwait(false))
                    itemId = fileOwner.ItemId;
                else
                    lastFileId = null;
            }
        }

        var row = await db.Progress.SingleOrDefaultAsync(x => x.ItemId == itemId, ct).ConfigureAwait(false);
        if (row != null && row.UpdatedAt > progress.UpdatedAtUtc)
            return false;

        if (row == null)
        {
            row = new ProgressRow { ItemId = itemId };
            db.Progress.Add(row);
        }

        row.PositionMs = progress.PositionMs;
        row.DurationMs = progress.DurationMs;
        row.PlayCount = itemId == progress.ItemId ? progress.PlayCount : Math.Max(row.PlayCount, progress.PlayCount);
        row.Completed = progress.Completed;
        row.UpdatedAt = progress.UpdatedAtUtc;
        row.LastFileId = lastFileId;
        return true;
    }, ct);
}

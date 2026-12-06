using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;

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
        var row = await db.Progress.SingleOrDefaultAsync(x => x.ItemId == progress.ItemId, ct).ConfigureAwait(false);
        if (row != null && row.UpdatedAt > progress.UpdatedAtUtc)
            return false;

        if (row == null)
        {
            row = new ProgressRow { ItemId = progress.ItemId };
            db.Progress.Add(row);
        }

        var lastFileId = progress.LastFileId;
        if (lastFileId != null && !await db.Files.AnyAsync(x => x.Id == lastFileId && x.ItemId == progress.ItemId, ct)
            .ConfigureAwait(false))
            lastFileId = null;

        row.PositionMs = progress.PositionMs;
        row.DurationMs = progress.DurationMs;
        row.PlayCount = progress.PlayCount;
        row.Completed = progress.Completed;
        row.UpdatedAt = progress.UpdatedAtUtc;
        row.LastFileId = lastFileId;
        return true;
    }, ct);
}

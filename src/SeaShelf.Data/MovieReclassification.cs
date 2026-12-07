using Microsoft.EntityFrameworkCore;

namespace SeaShelf.Data;

internal sealed record MovieReclassification(ItemRow Movie, ItemRow Episode, FileRow File, string RelativePath)
{
    internal static async Task ReconcileAsync(SeaShelfDbContext db, IEnumerable<MovieReclassification> moves,
        DateTimeOffset now, CancellationToken ct)
    {
        foreach (var group in moves.GroupBy(move => move.Movie))
        {
            var source = group.Key;
            var paths = group.Select(move => ItemValues.RelativePathKey(move.RelativePath)).Distinct().ToArray();
            await db.Bindings.Where(x => x.ItemId == source.Id && x.BoundBy == BindingSource.Auto && paths.Contains(x.RelativePath))
                .ExecuteDeleteAsync(ct).ConfigureAwait(false);

            var empty = !await db.Files.AnyAsync(x => x.ItemId == source.Id, ct).ConfigureAwait(false);
            var episodes = group.Select(move => move.Episode).Distinct().ToArray();
            var target = empty && episodes.Length == 1 ? episodes[0] : null;
            var progress = await db.Progress.SingleOrDefaultAsync(x => x.ItemId == source.Id, ct).ConfigureAwait(false);
            var progressMoved = progress == null || await TransferProgressAsync(db, progress, group, target, ct).ConfigureAwait(false);
            foreach (var episode in episodes)
            {
                if (source.RecognitionDismissed && !episode.RecognitionDismissed)
                {
                    episode.RecognitionDismissed = true;
                    ItemValues.Touch(episode, now);
                }
            }

            if (!empty)
                continue;

            var coverMoved = !source.PosterLocked || TransferCover(source, target, now);
            if (progressMoved && coverMoved && !await db.Items.AnyAsync(x => x.ParentId == source.Id, ct).ConfigureAwait(false)
                && !await db.Bindings.AnyAsync(x => x.ItemId == source.Id && x.BoundBy == BindingSource.Manual, ct).ConfigureAwait(false))
                db.Items.Remove(source);
            else
                await db.Queue.Where(x => x.ItemId == source.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        }
    }

    private static bool TransferCover(ItemRow source, ItemRow? episode, DateTimeOffset now)
    {
        if (episode == null || (episode.PosterLocked && episode.PosterPath != source.PosterPath))
            return false;

        episode.PosterLocked = true;
        episode.PosterPath = source.PosterPath;
        ItemValues.Touch(episode, now);
        return true;
    }

    private static async Task<bool> TransferProgressAsync(SeaShelfDbContext db, ProgressRow previous,
        IEnumerable<MovieReclassification> moves, ItemRow? soleEpisode, CancellationToken ct)
    {
        var file = moves.FirstOrDefault(move => move.File.Id == previous.LastFileId);
        var episode = file?.Episode ?? soleEpisode;
        if (episode == null)
            return false;

        var progress = db.Progress.Local.FirstOrDefault(x => x.ItemId == episode.Id)
            ?? await db.Progress.SingleOrDefaultAsync(x => x.ItemId == episode.Id, ct).ConfigureAwait(false);
        if (progress == null)
        {
            progress = new ProgressRow { ItemId = episode.Id };
            db.Progress.Add(progress);
        }

        if (progress.UpdatedAt <= previous.UpdatedAt)
        {
            progress.PositionMs = previous.PositionMs;
            progress.DurationMs = previous.DurationMs;
            progress.Completed = previous.Completed;
            progress.UpdatedAt = previous.UpdatedAt;
            progress.LastFileId = file?.File.Id;
        }

        progress.PlayCount = (int)Math.Min((long)progress.PlayCount + previous.PlayCount, int.MaxValue);
        db.Progress.Remove(previous);
        return true;
    }
}

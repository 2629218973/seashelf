using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data;

internal sealed class RepositoryWrites(IDbContextFactory<SeaShelfDbContext> factory, IDbWriteGate gate)
{
    internal async Task<T> RunAsync<T>(Func<SeaShelfDbContext, Task<T>> write, CancellationToken ct)
    {
        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await write(db).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }
}

internal static class ItemValues
{
    internal static string EpisodeProviderId(string seriesId, int seasonNumber, int episodeNumber) =>
        string.Create(CultureInfo.InvariantCulture, $"{seriesId}:{seasonNumber}:{episodeNumber}");

    internal static string FullPath(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    internal static string PathKey(string path) => FullPath(path).ToUpperInvariant();
    internal static string RelativePathKey(string path)
    {
        var key = path.Replace('\\', '/').TrimEnd('/').ToUpperInvariant();
        return key == "." ? "" : key;
    }

    internal static string TitleKey(string title)
    {
        var builder = new StringBuilder();
        foreach (var rune in title.Normalize(NormalizationForm.FormKC).EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
                builder.Append(Rune.ToUpperInvariant(rune));
        }

        return builder.ToString();
    }

    internal static ItemRow NewItem(long libraryId, ItemType type, string title, DateTimeOffset now) =>
        new()
        {
            LibraryId = libraryId,
            Type = type,
            Title = title,
            SortTitle = TitleKey(title),
            CreatedAt = now,
            UpdatedAt = now
        };

    internal static void Touch(ItemRow item, DateTimeOffset now) =>
        item.UpdatedAt = now > item.UpdatedAt ? now : item.UpdatedAt.AddTicks(1);

    internal static void Apply(ItemRow item, RecognitionPlan plan, DateTimeOffset now, bool isScan)
    {
        if (isScan && (item.MatchState == MatchState.ManualMatched ||
            (item.MatchState == MatchState.AutoMatched && plan.MatchState is MatchState.Unmatched or MatchState.Suggested)))
            return;

        item.Title = plan.Title;
        item.SortTitle = TitleKey(plan.Title);
        item.OriginalTitle = plan.OriginalTitle ?? item.OriginalTitle;
        item.Year = plan.Year ?? item.Year;
        item.Provider = plan.Provider ?? item.Provider;
        item.ProviderId = plan.ProviderId ?? item.ProviderId;
        item.MatchState = plan.MatchState;
        item.MatchConfidence = plan.Confidence;
        item.SeasonNumber = plan.SeasonNumber ?? item.SeasonNumber;
        item.EpisodeNumber = plan.EpisodeNumber ?? item.EpisodeNumber;
        item.Artist = plan.Artist ?? item.Artist;
        item.DiscNumber = plan.DiscNumber ?? item.DiscNumber;
        item.TrackNumber = plan.TrackNumber ?? item.TrackNumber;
        item.GroupingKey = plan.GroupingKey ?? item.GroupingKey;
        if (!item.PosterLocked && plan.PosterPath != null)
            item.PosterPath = plan.PosterPath;

        if (!isScan)
            item.RecognitionDismissed = false;

        Touch(item, now);
    }

    internal static IQueryable<ItemRow> FilterKeyword(IQueryable<ItemRow> query, string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return query;

        var pattern = SqliteSearchIndex.LikePattern(keyword.Trim());
        const string escape = "\\";
        return query.Where(x => EF.Functions.Like(x.Title, pattern, escape) ||
            (x.OriginalTitle != null && EF.Functions.Like(x.OriginalTitle, pattern, escape)) ||
            (x.Artist != null && EF.Functions.Like(x.Artist, pattern, escape)));
    }

    internal static int PageOffset(int page, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        return (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue);
    }
}

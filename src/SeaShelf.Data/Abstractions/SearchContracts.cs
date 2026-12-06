using SeaShelf.Domain;

namespace SeaShelf.Data.Abstractions;

[Flags]
public enum ItemTypeMask
{
    None = 0,
    Movie = 1,
    Series = 2,
    Season = 4,
    Episode = 8,
    Album = 16,
    Track = 32,
    Game = 64,
    All = 127
}

public sealed record SearchHit(long ItemId, ItemType Type);

/// <summary>Hits are limited by the query. Total counts every match.</summary>
public sealed record SearchPage(IReadOnlyList<SearchHit> Hits, int Total)
{
    public IReadOnlyList<SearchHit> Hits { get; } = Array.AsReadOnly(Hits.ToArray());
}

public interface ISearchIndex
{
    Task<SearchPage> QueryAsync(string keyword, ItemTypeMask types, int limit, CancellationToken ct = default);
    Task RebuildAsync(CancellationToken ct = default);
}

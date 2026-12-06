using SeaShelf.Domain;

namespace SeaShelf.Metadata.Abstractions;

public sealed record MetadataCandidate(
    string ProviderId, string Title, string? OriginalTitle, int? Year, string? PosterPath);

public sealed record MovieMetadata(
    string ProviderId, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath);

public sealed record SeriesMetadata(
    string ProviderId, string Title, string? OriginalTitle,
    int? Year, string? Overview, string? Genres, string? PosterPath, string? BackdropPath);

public sealed record EpisodeMetadata(int Season, int Episode, string Title, string? Overview, string? StillPath);

public sealed record NfoMetadata(string? Title, int? Year, string? Provider, string? ProviderId);

public enum ArtworkKind { Poster, Backdrop, Still, AlbumCover, GameCover }

public interface IMetadataProvider
{
    string Name { get; }
    bool RequiresNetwork { get; }

    Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchMovieAsync(
        string title, int? year, string language, CancellationToken ct = default);

    Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchSeriesAsync(
        string title, int? year, string language, CancellationToken ct = default);

    Task<OperationResult<MovieMetadata>> GetMovieAsync(
        string providerId, string language, CancellationToken ct = default);

    Task<OperationResult<SeriesMetadata>> GetSeriesAsync(
        string providerId, string language, CancellationToken ct = default);

    Task<OperationResult<EpisodeMetadata>> GetEpisodeAsync(
        string providerId, int season, int episode, string language, CancellationToken ct = default);
}

public interface IArtworkCache
{
    Task<string?> DownloadAsync(string remotePath, ArtworkKind kind, CancellationToken ct = default);
    string? ResolveLocal(string relativePath);
}

public interface INfoReader
{
    Task<NfoMetadata?> TryReadAsync(string mediaFilePath, CancellationToken ct = default);
}

public interface IProviderHttp
{
    Task<OperationResult<HttpResponseMessage>> SendAsync(
        Func<HttpRequestMessage> createRequest, CancellationToken ct = default);
}

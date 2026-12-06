using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media;

public sealed class TagReader(IFileSystem fileSystem) : IMusicTagReader
{
    public Task<MusicTag?> ReadAsync(string filePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var file = TagLib.File.Create(new ReadOnlyMediaFile(fileSystem, filePath));
            var tag = file.Tag;
            var picture = tag.Pictures.FirstOrDefault(pic => pic.Type == TagLib.PictureType.FrontCover)
                ?? tag.Pictures.FirstOrDefault();
            var duration = file.Properties?.Duration;
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<MusicTag?>(new MusicTag(Clean(tag.Title), Clean(tag.JoinedPerformers),
                Clean(tag.Album), Clean(tag.JoinedAlbumArtists), Positive(tag.Year), Positive(tag.Disc),
                Positive(tag.Track), duration is { Ticks: > 0 } length ? (long)length.TotalMilliseconds : null,
                picture?.Data.Data, Clean(tag.Lyrics)));
        }
        catch (TagLib.CorruptFileException) { return Task.FromResult<MusicTag?>(null); }
        catch (TagLib.UnsupportedFormatException) { return Task.FromResult<MusicTag?>(null); }
        catch (IOException) { return Task.FromResult<MusicTag?>(null); }
        catch (UnauthorizedAccessException) { return Task.FromResult<MusicTag?>(null); }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? Positive(uint value) => value > 0 && value <= int.MaxValue ? (int)value : null;

    private sealed class ReadOnlyMediaFile(IFileSystem fileSystem, string path) : TagLib.File.IFileAbstraction
    {
        public string Name => path;
        public Stream ReadStream => fileSystem.OpenRead(path);
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) => stream.Dispose();
    }
}

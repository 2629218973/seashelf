using SeaShelf.Media.Abstractions;

namespace SeaShelf.Media.Tests;

public sealed class MediaContractTests
{
    [Fact]
    public void MusicTagProtectsTheEmbeddedCoverFromArrayMutation()
    {
        byte[] source = [11, 22];
        var tag = new MusicTag(null, null, null, null, null, null, null, null, source, null);

        source[0] = 5;
        byte[] exported = Assert.IsType<byte[]>(tag.EmbeddedCover);
        exported[1] = 10;

        Assert.Equal<byte>([11, 22], tag.EmbeddedCover!);
    }
}

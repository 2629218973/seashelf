using System.Text.Json;
using SeaShelf.Domain;

namespace SeaShelf.Domain.Tests;

public sealed class DomainContractTests
{
    [Theory]
    [InlineData(OperationStatus.Success, true)]
    [InlineData(OperationStatus.Offline, false)]
    [InlineData(OperationStatus.NotConfigured, false)]
    [InlineData(OperationStatus.NotFound, false)]
    [InlineData(OperationStatus.Failed, false)]
    public void OperationResultReportsOnlySuccessAsSuccessful(OperationStatus status, bool expected)
    {
        var result = new OperationResult<string>(status, null);

        Assert.Equal(expected, result.IsSuccess);
        Assert.Equal(status, result.Status);
    }

    [Fact]
    public void SettingsKeepProviderKeysOutOfDefaultSerializationAndDisplay()
    {
        var settings = new AppSettings
        {
            Metadata = new MetadataSettings { TmdbApiKey = "test-tmdb-key" },
            Games = new GameSettings { SteamGridDbKey = "test-steam-key" }
        };

        string serialized = JsonSerializer.Serialize(settings);
        string displayed = settings.ToString();

        Assert.DoesNotContain("test-tmdb-key", serialized);
        Assert.DoesNotContain("test-steam-key", serialized);
        Assert.DoesNotContain("test-tmdb-key", displayed);
        Assert.DoesNotContain("test-steam-key", displayed);
        Assert.Equal("test-tmdb-key", settings.Metadata.TmdbApiKey);
        Assert.Equal("test-steam-key", settings.Games.SteamGridDbKey);
    }

    [Fact]
    public void QueryAndSettingsSnapshotCallerOwnedCollections()
    {
        var itemTypes = new List<ItemType> { ItemType.Movie };
        var extensions = new List<string> { ".mkv" };

        var query = new ItemQuery(itemTypes);
        var settings = new ScanSettings { VideoExtensions = extensions };

        itemTypes[0] = ItemType.Game;
        extensions[0] = ".mp4";

        Assert.Equal(ItemType.Movie, Assert.Single(query.Types));
        Assert.Equal(".mkv", Assert.Single(settings.VideoExtensions));
    }
}

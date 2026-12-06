using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.Data.Tests;

public sealed class ScanAndSearchContractTests
{
    [Fact]
    public void SearchPagePreservesTotalWhenHitsAreTruncated()
    {
        var hits = new List<SearchHit> { new(1, ItemType.Movie) };

        var result = new SearchPage(hits, Total: 56);
        hits.Clear();

        Assert.Equal(1, Assert.Single(result.Hits).ItemId);
        Assert.Equal(56, result.Total);
    }

    [Fact]
    public void ScanSnapshotsPreserveTraversalAndProbeEvidence()
    {
        var seenFiles = new List<string> { "Movies/a.mkv" };
        var completedDirectories = new List<string> { "", "Movies" };
        var audioTracks = new List<string> { "zh" };
        var observedAt = new DateTimeOffset(2026, 12, 6, 1, 0, 0, TimeSpan.Zero);
        var probe = new FileProbe(3000, 1920, 1080, "matroska", "hevc", "aac", audioTracks, []);
        var observation = new FileObservation("D:/Library/Movies/a.mkv", seenFiles[0], 20, observedAt, probe);
        var coverage = new ScanCoverage(completedDirectories, seenFiles);

        seenFiles.Clear();
        completedDirectories.Clear();
        audioTracks.Clear();

        Assert.Equal(observation.RelativePath, Assert.Single(coverage.SeenRelativePaths));
        Assert.Contains("Movies", coverage.CompletedRelativeDirectories);
        Assert.Equal(observedAt, observation.ModifiedAtUtc);
        Assert.Equal("zh", Assert.Single(probe.AudioTracks));
    }
}

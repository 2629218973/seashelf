using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Media.Abstractions;
using SeaShelf.Metadata.Abstractions;
using Xunit.Abstractions;

namespace SeaShelf.Application.Tests;

public sealed class RecognitionServiceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("[VCB-Studio] 葬送的芙莉莲 - 07v2 [1080p][简繁]", "葬送的芙莉莲", null, null, 7)]
    [InlineData("神探夏洛克.第十二季.第十话.1080p", "神探夏洛克", null, 12, 10)]
    [InlineData("Shōgun.2024.S01E03.2160p.WEB-DL.DDP5.1.H.265-NTb", "Shōgun", 2024, 1, 3)]
    [InlineData("碟中谍(１９９６) 4K HDR10+", "碟中谍", 1996, null, null)]
    [InlineData("2001.A.Space.Odyssey.1968.1080p.BluRay", "2001 A Space Odyssey", 1968, null, null)]
    [InlineData("Blade.Runner.2049.2017.2160p.REMUX", "Blade Runner 2049", 2017, null, null)]
    [InlineData("1917.2160p.BluRay", "1917", null, null, null)]
    [InlineData("The.1980.Election.Documentary.1080p", "The 1980 Election Documentary", null, null, null)]
    [InlineData("Friends.S01E03-E04.720p", "Friends S01E03 E04", null, null, null)]
    public void ParsesReleaseNamesAndKeepsRawEvidence(string input, string title, int? year, int? season, int? episode)
    {
        var actual = new RecognitionAlgorithm().Analyze(input);
        Assert.Equal(input, actual.RawTitle);
        Assert.Equal(title, actual.Title);
        Assert.Equal(year, actual.Year);
        Assert.Equal(season, actual.Season);
        Assert.Equal(episode, actual.Episode);
    }

    [Theory]
    [InlineData(0.5999, MatchState.Unmatched)]
    [InlineData(0.6, MatchState.Suggested)]
    [InlineData(0.8499, MatchState.Suggested)]
    [InlineData(0.85, MatchState.AutoMatched)]
    public void AppliesBothThresholdsInclusively(double score, MatchState desired) =>
        Assert.Equal(desired, RecognitionAlgorithm.Classify(score));

    [Fact]
    public void ScoresExactYearNearYearFuzzyOriginalAndLocalEvidence()
    {
        var algorithm = new RecognitionAlgorithm();
        Assert.Equal(0.95, algorithm.Score("Silo", 2023, "羊毛战记", "Silo", 2023, false, false));
        Assert.Equal(0.85, algorithm.Score("Silo", 2023, "Silo", null, 2024, false, false));
        Assert.Equal(0.75, algorithm.Score("Interstllar", 2014, "Interstellar", null, 2014, false, false));
        Assert.Equal(1, algorithm.Score("Silo", 2023, "Silo", null, 2023, true, true));
        Assert.Equal(0.02, algorithm.Score("未知", null, "Silo", null, null, false, true));
    }

    [Fact]
    public async Task SearchKeepsOfflineUnconfiguredNoMatchAndFailureDistinct()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var service = store.RecognitionService();
        var file = Observation(library, "万物.2024.mkv");
        store.Network.SetOnline(false);
        Assert.Equal(OperationStatus.Offline, (await service.SearchWithStatusAsync(ItemType.Movie, "万物", null)).Status);
        Assert.Equal(MatchState.Unmatched, (await service.PlanAsync(library, file)).MatchState);
        Assert.Empty(store.Provider.Searches);

        store.Network.SetOnline(true);
        foreach (var status in new[] { OperationStatus.NotConfigured, OperationStatus.NotFound, OperationStatus.Failed })
        {
            store.Provider.Search = (_, _, _, _) => new(status, null, "状态测试");
            Assert.Equal(status, (await service.SearchWithStatusAsync(ItemType.Movie, "万物", null)).Status);
            var plan = await service.PlanAsync(library, file);
            Assert.Equal(status == OperationStatus.Failed ? MatchState.Failed : MatchState.Unmatched, plan.MatchState);
            Assert.False(plan.EnqueueScrape);
        }
    }

    [Fact]
    public async Task TiedExactCandidatesAndFuzzyResultsRequireConfirmation()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var service = store.RecognitionService();
        store.Provider.Search = (_, _, _, _) => new(OperationStatus.Success,
            [new("1", "Dune", null, 2021, null), new("2", "Dune", null, 2021, null)]);
        var tied = await service.PlanAsync(library, Observation(library, "Dune.2021.mkv"));
        Assert.Equal(MatchState.Suggested, tied.MatchState);
        Assert.Null(tied.ProviderId);
        Assert.False(tied.EnqueueScrape);

        store.Provider.Search = (_, _, _, language) => language == "zh-CN" ? new(OperationStatus.NotFound, null)
            : new(OperationStatus.Success, [new("3", "Interstellar", null, 2014, null)]);
        var fuzzy = await service.PlanAsync(library, Observation(library, "Interstllar.2014.mkv"));
        Assert.Equal(MatchState.Suggested, fuzzy.MatchState);
        Assert.Equal(0.75, fuzzy.Confidence);
        Assert.Equal("en-US", store.Provider.Searches.Last().Language);
    }

    [Fact]
    public async Task NfoWorksOfflineAndMovieVersionsShareOnlyUniqueYearOrProviderIdentityWithinLibrary()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var one = await store.AddLibraryAsync("one");
        var two = await store.AddLibraryAsync("two");
        store.Network.SetOnline(false);
        var originals = new[] { "Dune.2021.1080p.mkv", "Dune.2021.2160p.mkv", "Heat.1995.720p.mkv", "Heat.1995.4K.mkv",
            "No.Year.720p.mkv", "No.Year.1080p.mkv", "Duplicate.2024.4K.mkv" };
        foreach (var name in originals)
            store.FileSystem.AddFile(Path.Combine(one.RootPath, name));
        var service = store.RecognitionService();
        var firstDuplicate = await service.CreateManualItemAsync(new ManualItemInput(one.Id, ItemType.Movie, "Duplicate", 2024, null, null));
        var secondDuplicate = await service.CreateManualItemAsync(new ManualItemInput(one.Id, ItemType.Movie, "Duplicate", 2024, null, null));
        var another = Path.Combine(two.RootPath, originals[0]);
        store.FileSystem.AddFile(another);
        foreach (var file in new[] { Path.Combine(one.RootPath, originals[0]), Path.Combine(one.RootPath, originals[1]), another })
            store.Nfo.Files[file] = new NfoMetadata("沙丘", 2021, "tmdb", "438631");

        Assert.Equal(8, (await store.ScanService().ScanAsync(new ScanScope())).Added);
        var ids = new List<long>();
        foreach (var input in originals)
            ids.Add((await store.Scans.FindAsync(one.Id, Path.Combine(one.RootPath, input)))!.ItemId);
        Assert.Equal(ids[0], ids[1]);
        Assert.Equal(ids[2], ids[3]);
        Assert.NotEqual(ids[4], ids[5]);
        Assert.NotEqual(ids[6], firstDuplicate);
        Assert.NotEqual(ids[6], secondDuplicate);
        Assert.NotEqual(ids[0], (await store.Scans.FindAsync(two.Id, another))!.ItemId);
        Assert.Equal(2, (await store.Scrapes.GetCountsAsync()).Pending);
        Assert.Empty(store.Provider.Searches);
    }

    [Fact]
    public async Task ConfirmCandidateCommitsBindingAndQueueAndFullRescanKeepsDismissalAndManualChoice()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var file = Observation(library, "杂乱文件.mkv");
        store.FileSystem.AddFile(file.Path);
        var scanner = store.ScanService();
        var service = store.RecognitionService();
        Assert.Equal(1, (await scanner.ScanAsync(new ScanScope())).Pending);
        var item = Assert.Single(await store.Items.GetPendingItemsAsync());
        await service.DismissPendingAsync(item.Id);
        Assert.Empty(await store.Items.GetPendingItemsAsync());
        await scanner.ScanAsync(new ScanScope(Full: true));
        Assert.True((await store.Items.GetItemAsync(item.Id))?.RecognitionDismissed);
        await service.RecheckAsync(item.Id);
        Assert.Equal(item.Id, Assert.Single(await store.Items.GetPendingItemsAsync()).Id);

        var candidate = new RecognitionCandidate("tmdb", "417", "用户确认的影片", "Film", 2022, 0.7, null);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AcceptCandidateAsync(item.Id, candidate with { ProviderId = "fake" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.AcceptCandidateAsync(99999, candidate));
        await store.SqlAsync("""
            CREATE TRIGGER reject_recognition_queue BEFORE INSERT ON scrape_queue
            BEGIN SELECT RAISE(ABORT, 'test abort'); END;
            """);
        store.Changes.Clear();
        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.DbUpdateException>(() => service.AcceptCandidateAsync(item.Id, candidate));
        Assert.Empty(store.Changes);
        Assert.Equal(MatchState.Unmatched, (await store.Recognition.GetRecognitionInfoAsync(item.Id))?.State);
        Assert.Null(await store.Recognition.FindBindingAsync(library.Id, file.RelativePath, file.SizeBytes));
        await store.SqlAsync("DROP TRIGGER reject_recognition_queue;");
        await service.AcceptCandidateAsync(item.Id, candidate);
        Assert.Equal(new LibraryChangedMessage(LibraryChangeKind.RecognitionChanged, item.Id, library.Id), Assert.Single(store.Changes));
        var binding = await store.Recognition.FindBindingAsync(library.Id, file.RelativePath, file.SizeBytes);
        Assert.Equal("417", binding?.ProviderId);
        Assert.Equal(MatchState.ManualMatched, binding?.State);
        Assert.Equal(1, (await store.Scrapes.GetCountsAsync()).Pending);
        store.Provider.Searches.Clear();
        store.Network.SetOnline(false);
        var reused = await service.PlanAsync(library, file);
        Assert.Equal(item.Id, reused.ExistingItemId);
        Assert.Empty(store.Provider.Searches);
        await service.RecheckAsync(item.Id);
        Assert.Equal("417", (await store.Recognition.GetRecognitionInfoAsync(item.Id))?.ProviderId);
    }

    [Fact]
    public async Task SeasonAndSpecialsUseSeriesEvidenceAndKeepUnsafeEpisodeRangePending()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var folder = Path.Combine(library.RootPath, "三体 (2023)");
        var season = Path.Combine(folder, "第一季");
        var specials = Path.Combine(folder, "Specials");
        store.FileSystem.AddDirectory(folder);
        store.FileSystem.AddDirectory(season);
        store.FileSystem.AddDirectory(specials);
        store.FileSystem.AddFile(Path.Combine(folder, "tvshow.nfo"));
        store.Nfo.Files[Path.Combine(folder, "tvshow.mkv")] = new NfoMetadata("三体", 2023, "tmdb", "51");
        store.FileSystem.AddFile(Path.Combine(season, "第２集 1080p.mkv"));
        store.FileSystem.AddFile(Path.Combine(specials, "03 - 花絮.mkv"));
        store.FileSystem.AddFile(Path.Combine(specials, "S00E01-E02.mkv"));
        store.Network.SetOnline(false);

        var summary = await store.ScanService().ScanAsync(new ScanScope());
        Assert.Equal(3, summary.Added);
        Assert.Equal(1, summary.Pending);
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var seasons = await store.Items.GetSeasonsAsync(series.Id);
        Assert.Equal(new int?[] { 0, 1 }, seasons.Select(value => value.Number));
        var regular = Assert.Single(await store.Items.GetEpisodesAsync(seasons[1].Id));
        Assert.Equal(2, regular.Number);
        var special = await store.Items.GetEpisodesAsync(seasons[0].Id);
        Assert.Equal(2, special.Count);
        Assert.Contains(special, value => value.Number == 3);
        var uncertain = Assert.Single(await store.Items.GetPendingItemsAsync());
        Assert.Equal(ItemType.Episode, uncertain.Type);
        Assert.Contains("S00E01-E02", uncertain.OriginalTitle);
        Assert.Equal(3, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NumberedVideosInSeriesFolderScanIntoOneSeasonWithoutNetwork(bool seriesFolderIsLibraryRoot)
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync(seriesFolderIsLibraryRoot ? "剑来" : "视频");
        var folder = seriesFolderIsLibraryRoot ? library.RootPath : Path.Combine(library.RootPath, "剑来");
        store.FileSystem.AddDirectory(folder);
        for (var number = 1; number <= 27; number++)
        {
            var fileName = (seriesFolderIsLibraryRoot, number) switch
            {
                (true, 1) => "01.mp4",
                (true, 2) => "[字幕组] [02] [4K] [HEVC].mp4",
                (true, 3) => "０３ [国配] 4K.mp4",
                _ => FormattableString.Invariant($"{number:00} 4K.mp4")
            };
            store.FileSystem.AddFile(Path.Combine(folder, fileName));
        }

        store.Network.SetOnline(false);
        var summary = await store.ScanService().ScanAsync(new ScanScope());

        Assert.Equal(27, summary.Added);
        Assert.Empty((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Movie]))).Items);
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        Assert.Equal("剑来", series.Title);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        Assert.Equal("未知季", season.Title);
        Assert.Null(season.Number);
        Assert.Null((await store.Recognition.GetRecognitionInfoAsync(season.Id))?.SeasonNumber);
        var episodes = await store.Items.GetEpisodesAsync(season.Id);
        Assert.Equal(Enumerable.Range(1, 27), episodes.Select(episode => episode.Number));
        Assert.Empty(store.Provider.Searches);
    }

    [Fact]
    public async Task ConfirmingSeriesWithoutSeasonEvidenceLeavesEpisodesUnboundUntilSeasonAssignment()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("视频");
        var directory = Path.Combine(library.RootPath, "剑来");
        store.FileSystem.AddDirectory(directory);
        foreach (var name in new[] { "01 4K.mp4", "02 4K.mp4", "03 4K.mp4" })
            store.FileSystem.AddFile(Path.Combine(directory, name));
        store.Network.SetOnline(false);
        await store.ScanService().ScanAsync(new ScanScope());
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        var episodes = await store.Items.GetEpisodesAsync(season.Id);
        var service = store.RecognitionService();

        await service.AcceptCandidateAsync(episodes[0].Id,
            new RecognitionCandidate("tmdb", "2100", "剑来", null, 2024, 1, null));

        Assert.Equal("2100", (await store.Recognition.GetRecognitionInfoAsync(series.Id))?.ProviderId);
        Assert.Equal(1, (await store.Scrapes.GetCountsAsync()).Pending);
        foreach (var episode in episodes)
        {
            var info = await store.Recognition.GetRecognitionInfoAsync(episode.Id);
            Assert.Null(info?.SeasonNumber);
            Assert.Null(info?.ProviderId);
            Assert.Single(await store.Items.GetFilesAsync(episode.Id));
        }

        store.Changes.Clear();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.SetSeasonNumberAsync(episodes[0].Id, -1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSeasonNumberAsync(series.Id, 2));
        Assert.Empty(store.Changes);

        await service.SetSeasonNumberAsync(episodes[0].Id, 2);
        Assert.Equal(new LibraryChangedMessage(LibraryChangeKind.RecognitionChanged, episodes[0].Id, library.Id),
            Assert.Single(store.Changes));

        store.Provider.Search = (_, _, _, _) => new(OperationStatus.Success, [new("2100", "剑来", null, 2024, null)]);
        store.Network.SetOnline(true);
        await service.RecheckAsync(episodes[0].Id);

        var corrected = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        Assert.Equal((season.Id, 2, "第 2 季"), (corrected.Id, corrected.Number, corrected.Title));
        foreach (var episode in episodes)
        {
            var info = await store.Recognition.GetRecognitionInfoAsync(episode.Id);
            Assert.Equal(2, info?.SeasonNumber);
            Assert.Equal($"2100:2:{episode.Number}", info?.ProviderId);
        }
        Assert.Equal(4, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    [Fact]
    public async Task AssigningSpecialsBeforeSeriesConfirmationQueuesOnlyAfterTheSeriesIsConfirmed()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("示例剧");
        foreach (var name in new[] { "01 4K.mp4", "02 4K.mp4", "03 4K.mp4" })
            store.FileSystem.AddFile(Path.Combine(library.RootPath, name));
        store.Network.SetOnline(false);
        await store.ScanService().ScanAsync(new ScanScope());
        var series = Assert.Single((await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Series]))).Items);
        var season = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        var service = store.RecognitionService();

        await service.SetSeasonNumberAsync(season.Id, 0);

        Assert.Equal(0, (await store.Recognition.GetRecognitionInfoAsync(season.Id))?.SeasonNumber);
        Assert.Equal(0, (await store.Scrapes.GetCountsAsync()).Pending);

        await service.AcceptCandidateAsync(series.Id, new RecognitionCandidate("tmdb", "42", "示例剧", null, 2024, 1, null));

        var corrected = Assert.Single(await store.Items.GetSeasonsAsync(series.Id));
        Assert.Equal((season.Id, "特别篇"), (corrected.Id, corrected.Title));
        Assert.Equal(0, corrected.Number);
        var episodes = await store.Items.GetEpisodesAsync(season.Id);
        Assert.Equal(3, episodes.Count);
        foreach (var episode in episodes)
        {
            var info = await store.Recognition.GetRecognitionInfoAsync(episode.Id);
            Assert.Equal(0, info?.SeasonNumber);
            Assert.Equal($"42:0:{episode.Number}", info?.ProviderId);
        }
        Assert.Equal(4, (await store.Scrapes.GetCountsAsync()).Pending);
    }

    [Fact]
    public async Task FlatMovieLibraryDoesNotTreatNumericTitlesOrNumberedTitlesAsEpisodes()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("电影");
        var folder = Path.Combine(library.RootPath, "合集");
        store.FileSystem.AddDirectory(folder);
        foreach (var name in new[] { "12.Angry.Men.1957.mkv", "1917.2019.4K.mkv", "300 (2006) 1080p.mkv",
            "13 4K.mkv", "27.mkv", "31 [1080p].mkv", "14.srt", "15.nfo" })
            store.FileSystem.AddFile(Path.Combine(folder, name));

        store.Network.SetOnline(false);
        await store.ScanService().ScanAsync(new ScanScope());

        var all = (await store.Items.QueryItemsAsync(new ItemQuery([]))).Items;
        Assert.Equal(6, all.Count);
        Assert.All(all, item => Assert.Equal(ItemType.Movie, item.Type));
        Assert.Contains(all, item => item.Title == "1917" && item.Year == 2019);
        Assert.Contains(all, item => item.Title == "300" && item.Year == 2006);
    }

    [Fact]
    public async Task MusicGroupsByAlbumArtistOrDirectoryAndReadsFolderCoverWithoutNetwork()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("music", LibraryType.Music);
        var one = Path.Combine(library.RootPath, "one");
        var two = Path.Combine(library.RootPath, "two");
        store.FileSystem.AddDirectory(one);
        store.FileSystem.AddDirectory(two);
        var paths = new[] { Path.Combine(one, "01.flac"), Path.Combine(one, "02.flac"),
            Path.Combine(one, "fallback.flac"), Path.Combine(two, "fallback.flac") };
        foreach (var path in paths)
            store.FileSystem.AddFile(path);
        var cover = Path.Combine(one, "cover.jpg");
        store.FileSystem.AddFile(cover);
        store.MusicTags.Files[paths[0]] = new MusicTag("第一首", "歌手一", "合辑", "群星", 2021, 1, 1, null, null, null);
        store.MusicTags.Files[paths[1]] = new MusicTag("第二首", "歌手二", "合辑", "群星", 2021, null, null, null, null, null);
        Assert.Equal(4, (await store.ScanService().ScanAsync(new ScanScope())).Added);
        var albums = (await store.Items.QueryItemsAsync(new ItemQuery([ItemType.Album]))).Items;
        Assert.Equal(3, albums.Count);
        var album = Assert.Single(albums, value => value.Title == "合辑");
        Assert.Equal(cover, album.PosterPath);
        var tracks = await store.Items.GetAlbumTracksAsync(album.Id);
        Assert.Equal(new[] { "第一首", "第二首" }, tracks.Select(track => track.Title));
        Assert.Equal(new[] { "歌手一", "歌手二" }, tracks.Select(track => track.Artist));
        Assert.Equal(2, albums.Count(value => value.Title == "未知专辑"));
        Assert.Empty(store.Provider.Searches);
    }

    [Fact]
    public async Task RealisticNameCorpusSeparatelyMeasuresAutomaticRecognitionWithFixedCandidateCatalog()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var service = store.RecognitionService();
        var samples = RecognitionCorpus.Samples;
        Assert.True(samples.Length >= 100);
        Assert.Equal(samples.Length, samples.Select(sample => sample.Path).Distinct().Count());
        var catalog = samples.Where(sample => sample.ExpectedId != null).DistinctBy(sample => (sample.Type, sample.ExpectedId))
            .GroupBy(sample => sample.Type)
            .ToDictionary(group => group.Key, group => group.Select(sample => new MetadataCandidate(sample.ExpectedId!,
                sample.CatalogTitle, null, sample.CatalogYear, null)).ToArray());
        store.Provider.Search = (type, query, year, _) =>
        {
            var key = RecognitionAlgorithm.NormalizeTitle(query);
            var matches = catalog[type].Where(candidate => RecognitionAlgorithm.NormalizeTitle(candidate.Title) == key &&
                (year == null || candidate.Year == year)).ToArray();
            return matches.Length == 0 ? new(OperationStatus.NotFound, null) : new(OperationStatus.Success, matches);
        };
        var correct = 0;
        var wrong = new List<string>();
        var pending = new List<string>();
        foreach (var sample in samples)
        {
            var plan = await service.PlanAsync(library, Observation(library, sample.Path));
            if (plan.MatchState != MatchState.AutoMatched)
                pending.Add(sample.Path);
            else if (sample.ExpectedId != null && (plan.Type == ItemType.Episode ? plan.Parent?.Parent?.ProviderId : plan.ProviderId) == sample.ExpectedId
                && plan.EpisodeNumber == sample.Episode)
                correct++;
            else
                wrong.Add(sample.Path);
        }

        output.WriteLine($"Correctly automatic {correct}/{samples.Length}; pending {pending.Count}; incorrect automatic {wrong.Count}.");
        output.WriteLine(string.Join(Environment.NewLine, pending));
        Assert.Empty(wrong);
        Assert.True(correct >= Math.Ceiling(samples.Length * 0.9), $"{correct}/{samples.Length} recognized: {string.Join(", ", pending)}");
        Assert.All(samples.Where(sample => sample.ExpectedId == null), sample => Assert.Contains(sample.Path, pending));
    }

    [Fact]
    public async Task ManualCorrectionUpdatesExistingPendingItemAndPreservesItsFile()
    {
        using var store = await CoreAppTestStore.CreateAsync();
        var library = await store.AddLibraryAsync("video");
        var path = Path.Combine(library.RootPath, "无法识别的影片.mkv");
        store.FileSystem.AddFile(path);
        await store.ScanService().ScanAsync(new ScanScope());
        var pending = Assert.Single(await store.Items.GetPendingItemsAsync());

        await store.RecognitionService().UpdateManualItemAsync(pending.Id,
            new ManualItemInput(0, ItemType.Movie, "手动片名", 2020, "Manual Title", null));

        var updated = await store.Items.GetItemAsync(pending.Id);
        Assert.NotNull(updated);
        Assert.Equal("手动片名", updated.Title);
        Assert.Equal("Manual Title", updated.OriginalTitle);
        Assert.Equal(2020, updated.Year);
        Assert.Equal(MatchState.ManualMatched, updated.MatchState);
        Assert.Equal(path, Assert.Single(updated.Files).Path);
        Assert.Empty(await store.Items.GetPendingItemsAsync());
    }

    private static FileObservation Observation(Library library, string relative) => new(
        Path.Combine(library.RootPath, relative.Replace('/', Path.DirectorySeparatorChar)), relative, 100, DateTimeOffset.UnixEpoch);
}

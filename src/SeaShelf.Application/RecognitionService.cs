using System.Globalization;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application;

public sealed class RecognitionService(
    IRecognitionReader recognition, IRecognitionWriter writer, ILibraryRepository libraries, IItemReader items,
    INfoReader nfo, IMetadataProvider provider, INetworkMonitor network, ISettingsService settings,
    IFileSystem fileSystem, IMusicTagReader tags, IAppPaths paths, RecognitionAlgorithm algorithm,
    IAppMessenger messenger) : IRecognitionService, IRecognitionPlanner, IRecognitionCandidateSearch
{
    public async Task<RecognitionPlan> PlanAsync(Library library, FileObservation file, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var binding = await recognition.FindBindingAsync(library.Id, file.RelativePath, file.SizeBytes, ct)
            .ConfigureAwait(false);
        if (binding != null)
        {
            if (!file.FullScan || library.Type != LibraryType.Video || binding.Type != ItemType.Movie
                || binding.State == MatchState.ManualMatched)
                return ToPlan(binding);

            return await PlanVideoAsync(file, ct, ToPlan(binding)).ConfigureAwait(false);
        }

        return library.Type switch
        {
            LibraryType.Video => await PlanVideoAsync(file, ct).ConfigureAwait(false),
            LibraryType.Music => await PlanMusicAsync(file, ct).ConfigureAwait(false),
            _ => throw new ArgumentException("游戏由游戏库扫描器识别。", nameof(library))
        };
    }

    public async Task<IReadOnlyList<RecognitionCandidate>> SearchCandidatesAsync(
        ItemType type, string query, int? year, CancellationToken ct = default)
    {
        var result = await SearchWithStatusAsync(type, query, year, ct).ConfigureAwait(false);
        return result.Value ?? [];
    }

    public Task<OperationResult<IReadOnlyList<RecognitionCandidate>>> SearchWithStatusAsync(
        ItemType type, string query, int? year, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return SearchCoreAsync(type, query.Trim(), year, false, false, ct);
    }

    public async Task AcceptCandidateAsync(long itemId, RecognitionCandidate candidate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!IsProviderId(candidate.Provider, candidate.ProviderId) || string.IsNullOrWhiteSpace(candidate.Title) ||
            candidate.Year is < 1900 or > 2100 || !double.IsFinite(candidate.Confidence) ||
            candidate.Confidence is < 0 or > 1)
            throw new ArgumentException("元数据候选无效。", nameof(candidate));

        var item = await RequireItemAsync(itemId, ct).ConfigureAwait(false);
        RecognitionPlan plan;
        var confirmed = candidate with { Provider = provider.Name };
        if (item.Type == ItemType.Movie)
            plan = Match(ItemType.Movie, confirmed, MatchState.ManualMatched) with { ExistingItemId = item.ItemId };
        else
        {
            var series = await FindSeriesAsync(item, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("此条目没有可识别的剧集。");
            var identified = Match(ItemType.Series, confirmed, MatchState.ManualMatched) with { ExistingItemId = series.ItemId };
            plan = await RetainTreeAsync(item, identified, ct).ConfigureAwait(false);
        }

        await ApplyAsync(item, plan, ct).ConfigureAwait(false);
    }

    public async Task<long> CreateManualItemAsync(ManualItemInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Title);
        if (input.Year is < 1900 or > 2100)
            throw new ArgumentOutOfRangeException(nameof(input), "年份必须在 1900 至 2100 之间。");
        var library = (await libraries.GetLibrariesAsync(ct).ConfigureAwait(false)).FirstOrDefault(x => x.Id == input.LibraryId)
            ?? throw new InvalidOperationException("媒体库不存在。");
        if (!IsLibraryItemType(library.Type, input.Type))
            throw new ArgumentException("条目类型与媒体库类型不一致。", nameof(input));
        var expectedParent = input.Type switch
        {
            ItemType.Season => ItemType.Series,
            ItemType.Episode => ItemType.Season,
            ItemType.Track => ItemType.Album,
            _ => (ItemType?)null
        };
        if (input.ParentId != null || expectedParent != null)
        {
            var parent = input.ParentId is { } id ? await recognition.GetRecognitionInfoAsync(id, ct).ConfigureAwait(false) : null;
            if (parent == null || expectedParent != parent.Type || parent.LibraryId != library.Id)
                throw new ArgumentException("父条目必须属于同一媒体库并匹配条目类型。", nameof(input));
        }

        var itemId = await writer.CreateItemAsync(library.Id, input.Type, input.Title.Trim(), input.Year,
            NonEmpty(input.OriginalTitle), input.ParentId, ct).ConfigureAwait(false);
        Publish(itemId, library.Id);
        return itemId;
    }

    public async Task UpdateManualItemAsync(long itemId, ManualItemInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Title);
        if (input.Year is < 1900 or > 2100)
            throw new ArgumentOutOfRangeException(nameof(input), "年份必须在 1900 至 2100 之间。");

        var item = await RequireItemAsync(itemId, ct).ConfigureAwait(false);
        if (input.LibraryId != 0 && input.LibraryId != item.LibraryId)
            throw new ArgumentException("条目不属于指定的媒体库。", nameof(input));
        if (input.Type != item.Type)
            throw new ArgumentException("不能通过手动修正改变条目类型。", nameof(input));
        if (input.ParentId is { } parentId && parentId != item.ParentId)
            throw new ArgumentException("不能通过手动修正改变条目的父级。", nameof(input));

        var hasProvider = item.Provider != null && item.ProviderId != null && IsProviderId(item.Provider, item.ProviderId);
        var plan = new RecognitionPlan(item.ItemId, item.Type, input.Title.Trim(), input.Year,
            hasProvider ? item.Provider : null, hasProvider ? item.ProviderId : null, 1, MatchState.ManualMatched,
            NonEmpty(input.OriginalTitle), item.SeasonNumber, item.EpisodeNumber,
            SaveBinding: hasProvider, EnqueueScrape: false);
        await ApplyAsync(item, plan, ct).ConfigureAwait(false);
    }

    public async Task DismissPendingAsync(long itemId, CancellationToken ct = default)
    {
        var item = await RequireItemAsync(itemId, ct).ConfigureAwait(false);
        if (await writer.SetDismissedAsync(itemId, true, ct).ConfigureAwait(false))
            Publish(itemId, item.LibraryId);
    }

    public async Task SetSeasonNumberAsync(long itemId, int seasonNumber, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seasonNumber);
        var item = await RequireItemAsync(itemId, ct).ConfigureAwait(false);
        if (item.Type is not (ItemType.Season or ItemType.Episode))
            throw new InvalidOperationException("请选择本地季或该季中的一集。");

        await writer.SetSeasonNumberAsync(itemId, seasonNumber, ct).ConfigureAwait(false);
        Publish(itemId, item.LibraryId);
    }

    public async Task RecheckAsync(long itemId, CancellationToken ct = default)
    {
        var item = await RequireItemAsync(itemId, ct).ConfigureAwait(false);
        var file = (await items.GetFilesAsync(itemId, ct).ConfigureAwait(false)).FirstOrDefault(x => !x.Missing);
        var series = await FindSeriesAsync(item, ct).ConfigureAwait(false);
        var target = series ?? item;
        RecognitionPlan? plan = null;
        if (item.Type == ItemType.Movie && file != null)
            plan = await PlanVideoAsync(new FileObservation(file.Path, string.Empty, file.SizeBytes, default), ct)
                .ConfigureAwait(false);
        else if (target.Type is ItemType.Movie or ItemType.Series)
            plan = await MatchVideoAsync(target.Type, target.Title, target.Year, target.OriginalTitle ?? target.Title,
                null, false, false, ct).ConfigureAwait(false);

        if (plan?.Type == target.Type && (plan.MatchState == MatchState.AutoMatched ||
            target.State is not (MatchState.AutoMatched or MatchState.ManualMatched)))
        {
            plan = plan with { ExistingItemId = target.ItemId };
            if (series != null)
                plan = await RetainTreeAsync(item, plan, ct).ConfigureAwait(false);
            await ApplyAsync(item, plan, ct).ConfigureAwait(false);
        }
        else if (await writer.SetDismissedAsync(itemId, false, ct).ConfigureAwait(false))
            Publish(itemId, item.LibraryId);
    }

    private async Task<RecognitionPlan> PlanVideoAsync(FileObservation file, CancellationToken ct,
        RecognitionPlan? existingMovie = null)
    {
        var name = Path.GetFileNameWithoutExtension(file.Path);
        var directory = Path.GetDirectoryName(file.Path)!;
        var directorySeason = algorithm.DirectorySeason(Path.GetFileName(directory));
        var evidence = algorithm.Analyze(name, directorySeason.HasValue);
        var seriesDirectory = directorySeason.HasValue ? Path.GetDirectoryName(directory) ?? directory : directory;
        var folder = Path.GetFileName(seriesDirectory);
        var folderEvidence = folder.Length == 0 ? null : algorithm.Analyze(folder);
        var seriesNfoPath = Path.Combine(seriesDirectory, "tvshow.nfo");
        var numberedEpisode = false;
        if (!directorySeason.HasValue && algorithm.BareEpisodeNumber(name) is { } number)
        {
            numberedEpisode = folderEvidence?.Title.Any(char.IsLetter) == true &&
                (fileSystem.FileExists(seriesNfoPath) || HasNumberedNeighbors(directory, number, ct));
            evidence = evidence with { Episode = numberedEpisode ? number : null };
        }

        var isEpisode = evidence.Episode.HasValue || directorySeason.HasValue || evidence.Season.HasValue || evidence.AmbiguousEpisode;
        if (existingMovie is not null && !evidence.Episode.HasValue)
            return existingMovie;

        var type = isEpisode ? ItemType.Series : ItemType.Movie;
        NfoMetadata? local = null;
        if (!isEpisode)
            local = await nfo.TryReadAsync(file.Path, ct).ConfigureAwait(false);
        else if (fileSystem.FileExists(seriesNfoPath))
            local = await nfo.TryReadAsync(Path.Combine(seriesDirectory, "tvshow.mkv"), ct).ConfigureAwait(false);

        var useFolder = (directorySeason.HasValue || numberedEpisode) && folderEvidence is { Title.Length: > 0 };
        var title = NonEmpty(local?.Title) ?? (useFolder ? folderEvidence!.Title : NonEmpty(evidence.Title)) ?? name;
        var year = local?.Year ?? evidence.Year ?? (useFolder ? folderEvidence!.Year : null);
        var artwork = new[] { "poster.jpg", "folder.jpg", "fanart.jpg" }
            .Any(fileName => fileSystem.FileExists(Path.Combine(directory, fileName)) ||
                (isEpisode && fileSystem.FileExists(Path.Combine(seriesDirectory, fileName))));
        var matched = await MatchVideoAsync(type, title, year, evidence.RawTitle, local,
            directorySeason.HasValue && evidence.Episode.HasValue, artwork, ct).ConfigureAwait(false);
        if (!isEpisode)
            return matched;

        if (useFolder)
            matched = matched with { GroupingKey = "directory:" + seriesDirectory.ToUpperInvariant() };
        var season = directorySeason ?? evidence.Season;
        var episode = new RecognitionPlan(null, ItemType.Episode, EpisodeTitle(evidence, title), null,
            null, null, matched.Confidence, matched.MatchState, evidence.RawTitle, season, evidence.Episode);
        var seasonGroupingKey = season == null ? "directory:" + directory.ToUpperInvariant() : null;
        return ApplySeriesIdentity(episode, matched, season, evidence.Episode, seasonGroupingKey: seasonGroupingKey);
    }

    private bool HasNumberedNeighbors(string directory, int episodeNumber, CancellationToken ct)
    {
        try
        {
            if (fileSystem.FileExists(Path.Combine(directory, "movie.nfo")))
                return false;

            var extensions = settings.Current.Scan.VideoExtensions;
            var episodes = new HashSet<int> { episodeNumber };
            foreach (var entry in fileSystem.EnumerateEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsDirectory || entry.IsReparsePoint)
                    continue;

                var extension = Path.GetExtension(entry.Path).TrimStart('.');
                if (extensions.Any(configured => string.Equals(configured.TrimStart('.'), extension, StringComparison.OrdinalIgnoreCase)) &&
                    algorithm.BareEpisodeNumber(Path.GetFileNameWithoutExtension(entry.Path)) is { } number)
                {
                    episodes.Add(number);
                    if ((episodes.Contains(episodeNumber - 1) && episodes.Contains(episodeNumber - 2)) ||
                        (episodes.Contains(episodeNumber - 1) && episodes.Contains(episodeNumber + 1)) ||
                        (episodes.Contains(episodeNumber + 1) && episodes.Contains(episodeNumber + 2)))
                        return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }

    private async Task<RecognitionPlan> MatchVideoAsync(ItemType type, string title, int? year, string original,
        NfoMetadata? local, bool completeSeriesDirectory, bool artwork, CancellationToken ct)
    {
        if (local?.Provider is { } localProvider && local.ProviderId is { } providerId && IsProviderId(localProvider, providerId))
            return Match(type, new RecognitionCandidate(provider.Name, providerId, title, original, year, 0.99, null),
                MatchState.AutoMatched);

        var found = await SearchCoreAsync(type, title, year, completeSeriesDirectory, artwork, ct).ConfigureAwait(false);
        var candidates = found.Value ?? [];
        if (candidates.FirstOrDefault() is { } candidate)
        {
            var state = RecognitionAlgorithm.Classify(candidate.Confidence);
            var tied = candidates.Skip(1).Any(other => other.Confidence == candidate.Confidence);
            if (state == MatchState.AutoMatched && !tied)
                return Match(type, candidate with { OriginalTitle = candidate.OriginalTitle ?? original, Year = candidate.Year ?? year }, state);

            var confidence = tied && state == MatchState.AutoMatched ? Math.BitDecrement(RecognitionAlgorithm.AutomaticThreshold)
                : candidate.Confidence;
            return new RecognitionPlan(null, type, title, year, null, null, confidence,
                RecognitionAlgorithm.Classify(confidence), original);
        }

        return new RecognitionPlan(null, type, title, year, null, null, 0,
            found.Status == OperationStatus.Failed ? MatchState.Failed : MatchState.Unmatched, original);
    }

    private async Task<OperationResult<IReadOnlyList<RecognitionCandidate>>> SearchCoreAsync(ItemType type, string title,
        int? year, bool directory, bool artwork, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (type is not (ItemType.Movie or ItemType.Series or ItemType.Season or ItemType.Episode))
            return new(OperationStatus.NotFound, null);
        if (provider.RequiresNetwork && !network.IsOnline)
            return new(OperationStatus.Offline, null, "网络离线，在线候选暂不可用。");

        var options = settings.Current.Metadata;
        Func<string, int?, string, CancellationToken, Task<OperationResult<IReadOnlyList<MetadataCandidate>>>> search =
            type == ItemType.Movie ? provider.SearchMovieAsync : provider.SearchSeriesAsync;
        var result = await SearchLanguagesAsync(year).ConfigureAwait(false);
        if (year.HasValue && Empty(result))
            result = await SearchLanguagesAsync(null).ConfigureAwait(false);
        if (!result.IsSuccess)
            return new(result.Status, null, result.Error);

        var ranked = (result.Value ?? []).Where(candidate => IsProviderId(provider.Name, candidate.ProviderId) &&
                !string.IsNullOrWhiteSpace(candidate.Title))
            .Select(candidate => new RecognitionCandidate(provider.Name, candidate.ProviderId, candidate.Title,
                candidate.OriginalTitle, candidate.Year, algorithm.Score(title, year, candidate.Title,
                    candidate.OriginalTitle, candidate.Year, directory, artwork), candidate.PosterPath))
            .OrderByDescending(candidate => candidate.Confidence)
            .ThenBy(candidate => candidate.ProviderId, StringComparer.Ordinal)
            .DistinctBy(candidate => candidate.ProviderId).ToArray();
        return new(ranked.Length > 0 ? OperationStatus.Success : OperationStatus.NotFound, ranked);

        async Task<OperationResult<IReadOnlyList<MetadataCandidate>>> SearchLanguagesAsync(int? requestedYear)
        {
            var response = await search(title, requestedYear, options.Language, ct).ConfigureAwait(false);
            if (Empty(response) && !string.Equals(options.Language, options.FallbackLanguage, StringComparison.OrdinalIgnoreCase))
                response = await search(title, requestedYear, options.FallbackLanguage, ct).ConfigureAwait(false);
            return response;
        }

        static bool Empty(OperationResult<IReadOnlyList<MetadataCandidate>> response) =>
            response.Status == OperationStatus.NotFound || (response.IsSuccess && response.Value is not { Count: > 0 });
    }

    private async Task<RecognitionPlan> PlanMusicAsync(FileObservation file, CancellationToken ct)
    {
        var tag = await tags.ReadAsync(file.Path, ct).ConfigureAwait(false);
        var artist = NonEmpty(tag?.Artist) ?? "未知艺术家";
        var albumArtist = NonEmpty(tag?.AlbumArtist) ?? artist;
        var albumName = NonEmpty(tag?.Album);
        var directory = Path.GetDirectoryName(file.Path)!;
        var groupingKey = albumName == null ? "directory:" + directory.ToUpperInvariant() :
            "album:" + RecognitionAlgorithm.NormalizeTitle(albumName) + ":" + RecognitionAlgorithm.NormalizeTitle(albumArtist);
        var cover = new[] { "cover.jpg", "folder.jpg" }.Select(name => Path.Combine(directory, name))
            .FirstOrDefault(fileSystem.FileExists);
        if (cover == null && tag?.EmbeddedCover is { } embedded)
            cover = await LocalArtwork.CacheAsync(fileSystem, paths.ArtworkDirectory, "album", embedded, ct).ConfigureAwait(false);

        var album = new RecognitionPlan(null, ItemType.Album, albumName ?? "未知专辑", tag?.Year, null, null, 1,
            MatchState.AutoMatched, Artist: albumArtist, PosterPath: cover, GroupingKey: groupingKey);
        return new RecognitionPlan(null, ItemType.Track, NonEmpty(tag?.Title) ?? Path.GetFileNameWithoutExtension(file.Path),
            tag?.Year, null, null, 1, MatchState.AutoMatched, Parent: album, Artist: artist,
            DiscNumber: tag?.Disc, TrackNumber: tag?.Track);
    }

    private async Task<RecognitionPlan> RetainTreeAsync(ItemRecognitionInfo item, RecognitionPlan series, CancellationToken ct)
    {
        if (item.Type == ItemType.Series)
            return series;
        var episode = ToPlan(item);
        var season = item.Type == ItemType.Episode && item.ParentId is { } parentId
            ? await recognition.GetRecognitionInfoAsync(parentId, ct).ConfigureAwait(false)
            : item;
        var seasonNumber = season?.SeasonNumber ?? item.SeasonNumber;
        return ApplySeriesIdentity(episode, series, seasonNumber, item.EpisodeNumber, season?.ItemId);
    }

    private static RecognitionPlan ApplySeriesIdentity(RecognitionPlan item, RecognitionPlan series,
        int? seasonNumber, int? episodeNumber, long? seasonId = null, string? seasonGroupingKey = null)
    {
        var knownEpisode = series.ProviderId != null && seasonNumber != null && episodeNumber != null;
        var season = new RecognitionPlan(seasonId, ItemType.Season, seasonNumber == 0 ? "特别篇" :
            seasonNumber is { } number ? $"第 {number} 季" : "未知季", null, null, null, series.Confidence, series.MatchState,
            SeasonNumber: seasonNumber, Parent: series, GroupingKey: seasonGroupingKey);
        if (item.Type == ItemType.Season)
            return season;

        return item with
        {
            Provider = knownEpisode ? series.Provider : null,
            ProviderId = knownEpisode ? string.Create(CultureInfo.InvariantCulture,
                $"{series.ProviderId}:{seasonNumber}:{episodeNumber}") : null,
            Parent = season,
            Confidence = series.Confidence,
            MatchState = !knownEpisode && series.MatchState is MatchState.AutoMatched or MatchState.ManualMatched
                ? MatchState.Suggested : series.MatchState,
            SaveBinding = knownEpisode,
            EnqueueScrape = knownEpisode
        };
    }

    private async Task<ItemRecognitionInfo?> FindSeriesAsync(ItemRecognitionInfo item, CancellationToken ct)
    {
        var current = item;
        for (var level = 0; level < 2 && current.Type is ItemType.Episode or ItemType.Season; level++)
        {
            if (current.ParentId is not { } parentId ||
                await recognition.GetRecognitionInfoAsync(parentId, ct).ConfigureAwait(false) is not { } parent ||
                parent.LibraryId != item.LibraryId)
                return null;
            current = parent;
        }

        return current.Type == ItemType.Series ? current : null;
    }

    private async Task<ItemRecognitionInfo> RequireItemAsync(long itemId, CancellationToken ct) =>
        await recognition.GetRecognitionInfoAsync(itemId, ct).ConfigureAwait(false)
        ?? throw new InvalidOperationException("条目不存在。");

    private async Task ApplyAsync(ItemRecognitionInfo item, RecognitionPlan plan, CancellationToken ct)
    {
        if (!await writer.ApplyRecognitionAsync(item.ItemId, plan, ct).ConfigureAwait(false))
            throw new InvalidOperationException("条目已变更，无法保存识别结果。");
        Publish(item.ItemId, item.LibraryId);
    }

    private void Publish(long itemId, long libraryId) =>
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.RecognitionChanged, itemId, libraryId));

    private bool IsProviderId(string name, string id) => string.Equals(name, provider.Name, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(id) && (!string.Equals(name, "tmdb", StringComparison.OrdinalIgnoreCase) ||
            (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric) && numeric > 0));

    private static RecognitionPlan Match(ItemType type, RecognitionCandidate candidate, MatchState state) =>
        new(null, type, candidate.Title.Trim(), candidate.Year, candidate.Provider, candidate.ProviderId,
            state == MatchState.ManualMatched ? 1 : candidate.Confidence, state, candidate.OriginalTitle,
            SaveBinding: true, EnqueueScrape: true);

    private static RecognitionPlan ToPlan(ItemRecognitionInfo item) => new(item.ItemId, item.Type, item.Title, item.Year,
        item.Provider, item.ProviderId, item.Confidence ?? 0, item.State, item.OriginalTitle, item.SeasonNumber, item.EpisodeNumber);

    private static string EpisodeTitle(NameEvidence evidence, string seriesTitle) => evidence.Episode is { } episode
        ? $"第 {episode} 集" : NonEmpty(evidence.Title) ?? NonEmpty(evidence.RawTitle) ?? seriesTitle;

    private static bool IsLibraryItemType(LibraryType library, ItemType item) => library switch
    {
        LibraryType.Video => item is ItemType.Movie or ItemType.Series or ItemType.Season or ItemType.Episode,
        LibraryType.Music => item is ItemType.Album or ItemType.Track,
        _ => false
    };

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

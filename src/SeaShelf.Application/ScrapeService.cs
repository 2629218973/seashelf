using System.Threading.Channels;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.Application;

public sealed class ScrapeService : IScrapeService, ILifecycleParticipant, IAsyncDisposable
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);
    private const int MaximumAttempts = 5;
    private const int MaximumMetadataWrites = 3;
    private readonly IScrapeRepository queue;
    private readonly IMetadataProvider provider;
    private readonly IArtworkCache artwork;
    private readonly INetworkMonitor network;
    private readonly ISettingsService settings;
    private readonly IAppMessenger messenger;
    private readonly IAppLogger logger;
    private readonly IFileSystem files;
    private readonly IAppPaths paths;
    private readonly TimeProvider time;
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    private readonly SemaphoreSlim schedule = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly object lifecycleGate = new();
    private Task? background;
    private bool recovered;
    private bool paused;
    private ScrapeQueueStatus? publishedStatus;

    public ScrapeService(IScrapeRepository queue, IMetadataProvider provider, IArtworkCache artwork,
        INetworkMonitor network, ISettingsService settings, IAppMessenger messenger, IAppLogger logger, TimeProvider time,
        IFileSystem files, IAppPaths paths)
    {
        this.queue = queue;
        this.provider = provider;
        this.artwork = artwork;
        this.network = network;
        this.settings = settings;
        this.messenger = messenger;
        this.logger = logger;
        this.time = time;
        this.files = files;
        this.paths = paths;
        network.OnlineChanged += NetworkChanged;
        messenger.Subscribe<ScrapeService, ScrapeProgressMessage>(this,
            static (self, message) => self.ProgressChanged?.Invoke(self, new ScrapeProgressEventArgs(message)));
        messenger.Subscribe<ScrapeService, SettingsChangedMessage>(this, static (self, _) => self.Wake());
        messenger.Subscribe<ScrapeService, LibraryChangedMessage>(this, static (self, message) =>
        {
            if (message.Kind is LibraryChangeKind.RecognitionChanged or LibraryChangeKind.Updated or LibraryChangeKind.Removed)
                self.Wake();
        });
    }

    public event EventHandler<ScrapeProgressEventArgs>? ProgressChanged;

    public async Task EnqueueAsync(IReadOnlyCollection<long> itemIds, ScrapeReason reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        var priority = reason switch
        {
            ScrapeReason.Manual => 0,
            ScrapeReason.Recheck => 50,
            ScrapeReason.NewItem => 100,
            ScrapeReason.Retry => 200,
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        await queue.EnqueueAsync(itemIds, provider.Name, priority, time.GetUtcNow(), ct).ConfigureAwait(false);
        Wake();
        await PublishStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task<ScrapeQueueStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var counts = await queue.GetCountsAsync(ct).ConfigureAwait(false);
        return new ScrapeQueueStatus(counts.Pending, counts.Running, counts.Done, counts.Failed,
            Volatile.Read(ref paused), network.IsOnline, counts.LastError);
    }

    public void Start()
    {
        lock (lifecycleGate)
        {
            shutdown.Token.ThrowIfCancellationRequested();
            background ??= Task.Run(() => ScheduleAsync(shutdown.Token));
        }
    }

    public async Task<ScrapeRunSummary> RunNowAsync(CancellationToken ct = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        var token = cancellation.Token;
        await schedule.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!recovered)
            {
                await queue.RecoverRunningAsync(time.GetUtcNow(), token).ConfigureAwait(false);
                recovered = true;
            }

            var succeeded = 0;
            var failed = 0;
            var offline = Offline;
            while (CanRun)
            {
                var concurrency = Math.Max(1, settings.Current.Metadata.Concurrency);
                var claimed = await ClaimBatchAsync(concurrency, token).ConfigureAwait(false);
                if (claimed.Count == 0)
                    break;

                var outcomes = await Task.WhenAll(claimed.Select(work => ProcessAsync(work, token))).ConfigureAwait(false);
                succeeded += outcomes.Count(outcome => outcome == WorkOutcome.Success);
                failed += outcomes.Count(outcome => outcome == WorkOutcome.Failure);
                offline |= outcomes.Contains(WorkOutcome.Offline) || Offline;
                await PublishStatusAsync(token).ConfigureAwait(false);
                if (outcomes.Any(outcome => outcome is WorkOutcome.Offline or WorkOutcome.Deferred))
                    break;
            }

            var status = await PublishStatusAsync(token).ConfigureAwait(false);
            return new ScrapeRunSummary(succeeded, failed, status.Pending, offline || Offline);
        }
        finally
        {
            schedule.Release();
        }
    }

    public void Pause()
    {
        Volatile.Write(ref paused, true);
        Wake();
    }

    public void Resume()
    {
        Volatile.Write(ref paused, false);
        Wake();
    }

    public async Task RetryFailedAsync(CancellationToken ct = default)
    {
        await queue.RequeueFailedAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
        Wake();
        await PublishStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task SetManualCoverAsync(long itemId, string localImagePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(localImagePath);
        if (!files.FileExists(localImagePath))
            throw new FileNotFoundException("找不到所选封面图片。", localImagePath);

        await using var source = files.OpenRead(localImagePath);
        if (source.CanSeek && source.Length > LocalArtwork.MaximumBytes)
            throw new InvalidDataException("封面图片不能超过 24 MB。");
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        while (buffer.Length <= LocalArtwork.MaximumBytes)
        {
            var read = await source.ReadAsync(block, ct).ConfigureAwait(false);
            if (read == 0)
                break;
            await buffer.WriteAsync(block.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        if (buffer.Length > LocalArtwork.MaximumBytes)
            throw new InvalidDataException("封面图片不能超过 24 MB。");

        var cached = await LocalArtwork.CacheAsync(files, paths.ArtworkDirectory, $"poster-{itemId}", buffer.ToArray(), ct)
            .ConfigureAwait(false) ?? throw new InvalidDataException("仅支持有效的 JPG、PNG、WebP、BMP 或 GIF 图片。");
        if (!await queue.SetManualCoverAsync(itemId, cached, time.GetUtcNow(), ct).ConfigureAwait(false))
            throw new InvalidOperationException("条目不存在，无法设置封面。");
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.MetadataChanged, itemId));
    }

    public async Task RestoreAutomaticCoverAsync(long itemId, CancellationToken ct = default)
    {
        if (!await queue.RestoreAutomaticCoverAsync(itemId, provider.Name, time.GetUtcNow(), ct).ConfigureAwait(false))
            throw new InvalidOperationException("条目没有可用的在线封面来源。");
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.MetadataChanged, itemId));
        Wake();
        await PublishStatusAsync(ct).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Task? loop;
        lock (lifecycleGate)
        {
            shutdown.Cancel();
            loop = background;
        }

        if (loop != null)
            await loop.WaitAsync(ct).ConfigureAwait(false);

        await schedule.WaitAsync(ct).ConfigureAwait(false);
        schedule.Release();
    }

    private bool Offline => provider.RequiresNetwork && !network.IsOnline;

    private bool CanRun => !Volatile.Read(ref paused) && !Offline &&
        (!string.Equals(provider.Name, "tmdb", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(settings.Current.Metadata.TmdbApiKey));

    private void NetworkChanged(object? sender, bool online) => Wake();

    private void Wake() => wake.Writer.TryWrite(true);

    private async Task ScheduleAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await RunNowAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.Error(ex, "刮削队列运行失败");
            }

            try
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var signal = wake.Reader.ReadAsync(wait.Token).AsTask();
                var poll = Task.Delay(CheckInterval, time, wait.Token);
                await await Task.WhenAny(signal, poll).ConfigureAwait(false);
                await wait.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task<IReadOnlyList<ScrapeWorkItem>> ClaimBatchAsync(int concurrency, CancellationToken ct)
    {
        var claimed = new List<ScrapeWorkItem>();
        try
        {
            while (claimed.Count < concurrency && CanRun)
            {
                var next = await queue.ClaimNextAsync(time.GetUtcNow(), ct).ConfigureAwait(false);
                if (next == null)
                    break;
                claimed.Add(next);
            }

            return claimed;
        }
        catch
        {
            foreach (var work in claimed)
                await ReturnPendingAsync(work).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<WorkOutcome> ProcessAsync(ScrapeWorkItem work, CancellationToken ct)
    {
        try
        {
            if (!CanRun)
                return await DeferAsync(work, Offline ? WorkOutcome.Offline : WorkOutcome.Deferred).ConfigureAwait(false);

            var item = await queue.GetItemAsync(work.ItemId, ct).ConfigureAwait(false);
            if (item?.ProviderId == null || item.Provider != work.Provider || work.Provider != provider.Name)
                return await CompleteAsync(work, WorkOutcome.Skipped, ct).ConfigureAwait(false);

            var options = settings.Current.Metadata;
            var details = await FetchAsync(item, options.Language, ct).ConfigureAwait(false);
            if (details.Status == OperationStatus.NotFound &&
                !string.Equals(options.Language, options.FallbackLanguage, StringComparison.OrdinalIgnoreCase))
                details = await FetchAsync(item, options.FallbackLanguage, ct).ConfigureAwait(false);
            if (details.Status == OperationStatus.Offline)
            {
                if (network is IConnectivityFailureReporter reporter)
                    await reporter.ReportConnectivityFailureAsync(ct).ConfigureAwait(false);
                return await DeferAsync(work, WorkOutcome.Offline).ConfigureAwait(false);
            }
            if (details.Status == OperationStatus.NotConfigured)
                return await DeferAsync(work, WorkOutcome.Deferred).ConfigureAwait(false);
            if (!details.IsSuccess || details.Value == null)
                return await FailOrDeferAsync(work, details.Error ?? "无法获取条目元数据。", ct).ConfigureAwait(false);

            var remote = details.Value;
            var poster = item.PosterLocked ? null : await DownloadArtworkAsync(remote.Poster,
                item.Type == ItemType.Episode ? ArtworkKind.Still : ArtworkKind.Poster, ct).ConfigureAwait(false);
            if (poster == null && !item.PosterLocked && item.Type == ItemType.Episode)
                poster = await GetSeriesPosterAsync(item, ct).ConfigureAwait(false);
            var backdrop = await DownloadArtworkAsync(remote.Backdrop, ArtworkKind.Backdrop, ct).ConfigureAwait(false);
            var update = new ScrapeMetadataUpdate(remote.OriginalTitle, remote.Year, remote.Overview, remote.Genres, poster, backdrop, remote.Title);
            var result = await ApplyMetadataAsync(item, update, ct).ConfigureAwait(false);
            if (result == WorkOutcome.Deferred)
                return await FailOrDeferAsync(work, "条目正在更新，元数据稍后重试。", ct).ConfigureAwait(false);
            return await CompleteAsync(work, result, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await ReturnPendingAsync(work).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "处理刮削任务失败 {ItemId}", work.ItemId);
            return await FailOrDeferAsync(work, "刮削任务执行失败。", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task<WorkOutcome> ApplyMetadataAsync(ScrapeItem item, ScrapeMetadataUpdate update, CancellationToken ct)
    {
        var current = item;
        for (var attempt = 0; attempt < MaximumMetadataWrites; attempt++)
        {
            var protectedUpdate = current.PosterLocked ? update with { PosterPath = null } : update;
            if (await queue.TryApplyMetadataAsync(item.ItemId, item.Provider!, item.ProviderId!, current.UpdatedAtUtc,
                    protectedUpdate, time.GetUtcNow(), ct).ConfigureAwait(false))
            {
                messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.MetadataChanged, item.ItemId));
                return WorkOutcome.Success;
            }

            var latest = await queue.GetItemAsync(item.ItemId, ct).ConfigureAwait(false);
            if (latest == null || latest.ProviderId != item.ProviderId || latest.Provider != item.Provider ||
                latest.SeriesProviderId != item.SeriesProviderId)
                return WorkOutcome.Skipped;

            current = latest;
        }

        return WorkOutcome.Deferred;
    }

    private async Task<OperationResult<RemoteMetadata>> FetchAsync(ScrapeItem item, string language, CancellationToken ct)
    {
        switch (item.Type)
        {
            case ItemType.Movie:
                var movie = await provider.GetMovieAsync(item.ProviderId!, language, ct).ConfigureAwait(false);
                return new(movie.Status, movie.Value is { } m && m.ProviderId == item.ProviderId
                    ? new RemoteMetadata(m.Title, m.OriginalTitle, m.Year, m.Overview, m.Genres, m.PosterPath, m.BackdropPath)
                    : null, movie.Error);
            case ItemType.Series:
                var series = await provider.GetSeriesAsync(item.ProviderId!, language, ct).ConfigureAwait(false);
                return new(series.Status, series.Value is { } s && s.ProviderId == item.ProviderId
                    ? new RemoteMetadata(s.Title, s.OriginalTitle, s.Year, s.Overview, s.Genres, s.PosterPath, s.BackdropPath)
                    : null, series.Error);
            case ItemType.Episode when item.SeriesProviderId is { } seriesId &&
                item.SeasonNumber is { } season && item.EpisodeNumber is { } episode:
                var detail = await provider.GetEpisodeAsync(seriesId, season, episode, language, ct).ConfigureAwait(false);
                return new(detail.Status, detail.Value is { } e && e.Season == season && e.Episode == episode
                    ? new RemoteMetadata(e.Title, null, null, e.Overview, null, e.StillPath, null)
                    : null, detail.Error);
            default:
                return new(OperationStatus.NotFound, null, "条目缺少可以刮削的标识。");
        }
    }

    private async Task<string?> GetSeriesPosterAsync(ScrapeItem episode, CancellationToken ct)
    {
        if (episode.ParentId is not { } seasonId ||
            await queue.GetItemAsync(seasonId, ct).ConfigureAwait(false) is not { ParentId: { } seriesId })
            return null;
        return (await queue.GetItemAsync(seriesId, ct).ConfigureAwait(false))?.PosterPath;
    }

    private async Task<string?> DownloadArtworkAsync(string? path, ArtworkKind kind, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return await artwork.DownloadAsync(path, kind, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Error(ex, "缓存图片失败 {ArtworkKind}", kind);
            return null;
        }
    }

    private async Task<WorkOutcome> CompleteAsync(ScrapeWorkItem work, WorkOutcome outcome, CancellationToken ct)
    {
        await queue.SetOutcomeAsync(work.QueueId, work.Generation, ScrapeEntryState.Done, work.Attempts, null, null,
            time.GetUtcNow(), ct).ConfigureAwait(false);
        return outcome;
    }

    private async Task<WorkOutcome> FailOrDeferAsync(ScrapeWorkItem work, string error, CancellationToken ct)
    {
        if (!CanRun)
            return await DeferAsync(work, Offline ? WorkOutcome.Offline : WorkOutcome.Deferred).ConfigureAwait(false);
        var attempts = work.Attempts + 1;
        var now = time.GetUtcNow();
        var exhausted = attempts >= MaximumAttempts;
        var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempts) * 30, TimeSpan.FromHours(6).TotalSeconds));
        await queue.SetOutcomeAsync(work.QueueId, work.Generation, exhausted ? ScrapeEntryState.Failed : ScrapeEntryState.Pending,
            attempts, exhausted ? null : now + delay, error, now, ct).ConfigureAwait(false);
        return WorkOutcome.Failure;
    }

    private async Task<WorkOutcome> DeferAsync(ScrapeWorkItem work, WorkOutcome reason)
    {
        await ReturnPendingAsync(work).ConfigureAwait(false);
        return reason;
    }

    private Task ReturnPendingAsync(ScrapeWorkItem work) =>
        queue.SetOutcomeAsync(work.QueueId, work.Generation, ScrapeEntryState.Pending, work.Attempts, null,
            work.LastError, time.GetUtcNow(), CancellationToken.None);

    private async Task<ScrapeQueueStatus> PublishStatusAsync(CancellationToken ct)
    {
        var status = await GetStatusAsync(ct).ConfigureAwait(false);
        if (Interlocked.Exchange(ref publishedStatus, status) != status)
            messenger.Publish(new ScrapeProgressMessage(status));
        return status;
    }

    public async ValueTask DisposeAsync()
    {
        network.OnlineChanged -= NetworkChanged;
        messenger.Unsubscribe<ScrapeProgressMessage>(this);
        messenger.Unsubscribe<SettingsChangedMessage>(this);
        messenger.Unsubscribe<LibraryChangedMessage>(this);
        await StopAsync().ConfigureAwait(false);
        wake.Writer.TryComplete();
        shutdown.Dispose();
        schedule.Dispose();
    }

    private enum WorkOutcome { Success, Failure, Skipped, Offline, Deferred }

    private sealed record RemoteMetadata(string Title, string? OriginalTitle, int? Year, string? Overview,
        string? Genres, string? Poster, string? Backdrop);
}

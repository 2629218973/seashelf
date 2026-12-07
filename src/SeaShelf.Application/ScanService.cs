using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.Application;

public sealed class ScanService : IScanService, ILifecycleParticipant
{
    private const int BatchSize = 64;
    private readonly ILibraryRepository libraries;
    private readonly IFileSystem fileSystem;
    private readonly IMediaProbe mediaProbe;
    private readonly IRecognitionPlanner recognition;
    private readonly IScanFileReader files;
    private readonly IScanUnitOfWork work;
    private readonly ISettingsService settings;
    private readonly IAppMessenger messenger;
    private readonly IAppLogger logger;
    private readonly TimeProvider time;
    private readonly IGameLibraryScanner? gameScanner;
    private readonly object gate = new();
    private CancellationTokenSource? scanCancellation;
    private Task<ScanSummary>? active;
    private bool stopped;

    public ScanService(ILibraryRepository libraries, IFileSystem fileSystem, IMediaProbe mediaProbe,
        IRecognitionPlanner recognition, IScanFileReader files, IScanUnitOfWork work, ISettingsService settings,
        IAppMessenger messenger, IAppLogger logger, TimeProvider time, IGameLibraryScanner? gameScanner = null)
    {
        this.libraries = libraries;
        this.fileSystem = fileSystem;
        this.mediaProbe = mediaProbe;
        this.recognition = recognition;
        this.files = files;
        this.work = work;
        this.settings = settings;
        this.messenger = messenger;
        this.logger = logger;
        this.time = time;
        this.gameScanner = gameScanner;
        messenger.Subscribe<ScanService, ScanCompletedMessage>(this,
            static (self, message) => self.Completed?.Invoke(self, new ScanCompletedEventArgs(message)));
    }

    public bool IsRunning
    {
        get
        {
            lock (gate)
                return active is { IsCompleted: false };
        }
    }

    public event EventHandler<ScanCompletedEventArgs>? Completed;

    public Task<ScanSummary> ScanAsync(ScanScope scope, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (stopped)
                throw new InvalidOperationException("扫描服务已停止。");
            if (active is { IsCompleted: false })
                throw new InvalidOperationException("已有扫描正在运行。");

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scanCancellation = cancellation;
            active = Task.Run(async () =>
            {
                try
                {
                    return await RunAsync(scope, progress, cancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (gate)
                    {
                        scanCancellation = null;
                        cancellation.Dispose();
                    }
                }
            });
            return active;
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        Task? running;
        lock (gate)
        {
            stopped = true;
            scanCancellation?.Cancel();
            running = active;
        }

        if (running is null)
            return;

        try { await running.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private async Task<ScanSummary> RunAsync(ScanScope scope, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var start = time.GetTimestamp();
        var totals = new ScanTotals(messenger, progress);
        var selected = scope.LibraryIds?.ToHashSet();
        var enabled = (await libraries.GetLibrariesAsync(ct).ConfigureAwait(false))
            .Where(library => library.Enabled && (selected == null || selected.Contains(library.Id)));
        var scanSettings = settings.Current.Scan;
        foreach (var library in enabled)
        {
            ct.ThrowIfCancellationRequested();
            if (library.Type == LibraryType.Game)
                await ScanGamesAsync(library, totals, ct).ConfigureAwait(false);
            else
                await ScanFilesAsync(library, scanSettings, scope.Full, totals, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        var summary = new ScanSummary(totals.Added, totals.Updated, totals.Skipped, totals.Pending,
            totals.Failed, time.GetElapsedTime(start));
        messenger.Publish(new ScanCompletedMessage(summary));
        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.ScanCompleted, null));
        return summary;
    }

    private async Task ScanGamesAsync(Library library, ScanTotals totals, CancellationToken ct)
    {
        if (gameScanner == null)
            return;
        try
        {
            var candidates = await gameScanner.ScanLibraryAsync(library, ct).ConfigureAwait(false);
            foreach (var candidate in candidates)
            {
                totals.Discovered++;
                totals.Parsed++;
                if (candidate.Executables.Count == 1)
                    totals.Matched++;
                else
                    totals.Pending++;
                totals.Report(candidate.Directory);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogFailure(library.RootPath, ex, totals);
        }
    }

    private async Task ScanFilesAsync(Library library, ScanSettings options, bool full, ScanTotals totals, CancellationToken ct)
    {
        var configured = library.Type == LibraryType.Video ? options.VideoExtensions : options.AudioExtensions;
        var extensions = configured.Select(ext => ext.StartsWith('.') ? ext : "." + ext)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var completed = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Stack<string>();
        directories.Push(library.RootPath);
        var batch = new List<FileObservation>(BatchSize);
        while (directories.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            FileSystemEntry[] entries;
            try
            {
                entries = fileSystem.EnumerateEntries(directory).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogFailure(directory, ex, totals);
                continue;
            }

            completed.Add(Path.GetRelativePath(library.RootPath, directory));
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.IsReparsePoint)
                    continue;

                var path = Path.GetFullPath(entry.Path);
                if (entry.IsDirectory)
                {
                    directories.Push(path);
                    continue;
                }

                var relative = Path.GetRelativePath(library.RootPath, path);
                if (!seen.Add(relative) || !extensions.Contains(Path.GetExtension(path)))
                    continue;

                totals.Discovered++;
                try
                {
                    var stamp = fileSystem.GetFileStamp(path);
                    batch.Add(new FileObservation(path, relative, stamp.SizeBytes, stamp.ModifiedAtUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogFailure(path, ex, totals);
                }

                if (batch.Count == BatchSize)
                    await FlushAsync().ConfigureAwait(false);
            }
        }

        await FlushAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (completed.Count != 0 && await work.MarkMissingAsync(library.Id, new ScanCoverage(completed, seen.ToArray()), ct)
                .ConfigureAwait(false) != 0)
            messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Updated, null, library.Id));

        async Task FlushAsync()
        {
            if (batch.Count == 0)
                return;

            var prepared = new PreparedFile[batch.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, options.ProbeConcurrency),
                CancellationToken = ct
            }, async (index, token) => prepared[index] = await PrepareAsync(library, batch[index], full, token)
                .ConfigureAwait(false)).ConfigureAwait(false);

            var writes = new List<ScanWrite>(batch.Count);
            for (var index = 0; index < prepared.Length; index++)
            {
                var path = batch[index].Path;
                var result = prepared[index];
                if (result.Write != null)
                {
                    totals.Parsed++;
                    writes.Add(result.Write);
                }
                else if (result.Error != null)
                    LogFailure(path, result.Error, totals);
                else
                {
                    totals.Skipped++;
                    if (result.Restored)
                        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Updated, null, library.Id));
                    totals.Report(path);
                }
            }

            await CommitAsync(library.Id, writes, totals, ct).ConfigureAwait(false);
            batch.Clear();
        }
    }

    private async Task<PreparedFile> PrepareAsync(Library library, FileObservation file, bool full, CancellationToken ct)
    {
        try
        {
            var stored = await files.FindAsync(library.Id, file.Path, ct).ConfigureAwait(false);
            if (stored != null && stored.SizeBytes == file.SizeBytes && stored.ModifiedAtUtc == file.ModifiedAtUtc)
            {
                if (!full && stored.Missing &&
                    await work.RestoreUnchangedFileAsync(library.Id, file, ct).ConfigureAwait(false))
                    return new PreparedFile(Restored: true);
                if (!stored.Missing && !full)
                    return new PreparedFile();
            }

            var probe = await mediaProbe.ProbeAsync(file.Path, ct).ConfigureAwait(false);
            file = file with
            {
                Probe = new FileProbe(probe.DurationMs, probe.Width, probe.Height, probe.Container, probe.VideoCodec,
                    probe.AudioCodec, probe.AudioTracks, probe.SubtitleTracks),
                FullScan = full
            };
            var plan = await recognition.PlanAsync(library, file, ct).ConfigureAwait(false);
            return new PreparedFile(new ScanWrite(file, plan));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PreparedFile(Error: ex);
        }
    }

    private async Task CommitAsync(long libraryId, IReadOnlyList<ScanWrite> writes, ScanTotals totals, CancellationToken ct)
    {
        if (writes.Count == 0)
            return;
        IReadOnlyList<ScanCommitResult> committed;
        try
        {
            committed = await work.CommitAsync(libraryId, writes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (writes.Count == 1)
            {
                LogFailure(writes[0].File.Path, ex, totals);
                return;
            }

            var midpoint = writes.Count / 2;
            await CommitAsync(libraryId, writes.Take(midpoint).ToArray(), totals, ct).ConfigureAwait(false);
            await CommitAsync(libraryId, writes.Skip(midpoint).ToArray(), totals, ct).ConfigureAwait(false);
            return;
        }

        messenger.Publish(new LibraryChangedMessage(LibraryChangeKind.Updated, null, libraryId));
        for (var index = 0; index < committed.Count; index++)
        {
            if (committed[index].WasAdded)
                totals.Added++;
            else
                totals.Updated++;
            var write = writes[index];
            if (write.Recognition.MatchState is MatchState.AutoMatched or MatchState.ManualMatched)
                totals.Matched++;
            else
                totals.Pending++;
            totals.Report(write.File.Path);
        }
    }

    private void LogFailure(string path, Exception error, ScanTotals totals)
    {
        logger.Error(error, "扫描失败 {Path}", path);
        totals.Failed++;
        totals.Report(path);
    }

    private readonly record struct PreparedFile(ScanWrite? Write = null, Exception? Error = null, bool Restored = false);

    private sealed class ScanTotals(IAppMessenger messenger, IProgress<ScanProgress>? listener)
    {
        public int Added { get; set; }
        public int Updated { get; set; }
        public int Skipped { get; set; }
        public int Discovered { get; set; }
        public int Parsed { get; set; }
        public int Matched { get; set; }
        public int Pending { get; set; }
        public int Failed { get; set; }

        public void Report(string path)
        {
            var snapshot = new ScanProgress(Discovered, Parsed, Matched, Pending, Failed, path);
            if (listener != null)
                listener.Report(snapshot);
            else
                messenger.Publish(new ScanProgressMessage(snapshot));
        }
    }
}

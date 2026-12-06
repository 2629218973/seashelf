using System.Reflection;
using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.App.ViewModels;

public sealed record LibraryChoice(LibraryType Type, string Label);

public sealed class SettingsViewModel : PageViewModel
{
    private readonly ISettingsService settings;
    private readonly ILibraryService library;
    private readonly IScanService scan;
    private readonly IScrapeService scrape;
    private readonly IBackupService backup;
    private readonly ILogExporter logs;
    private readonly IDialogService dialogs;
    private SettingsDraft draft;
    private IReadOnlyList<Library> libraries = [];
    private LibraryChoice? selectedLibraryType;
    private ScrapeQueueStatus? queue;
    private ScanProgress? progress;
    private BackupResult? backupResult;
    private string? notice;
    private bool isScanning;
    private bool isScraping;
    private bool includeArtwork = true;
    private CancellationTokenSource? scanCancellation;

    public SettingsViewModel(ISettingsService settings, ILibraryService library, IScanService scan, IScrapeService scrape,
        IBackupService backup, ILogExporter logs, IDialogService dialogs, IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.settings = settings;
        this.library = library;
        this.scan = scan;
        this.scrape = scrape;
        this.backup = backup;
        this.logs = logs;
        this.dialogs = dialogs;
        draft = new SettingsDraft(settings.Current);

        Save = Command(SaveAsync);
        AddLibrary = Command(AddLibraryAsync);
        RemoveLibrary = Command<Library>(RemoveLibraryAsync);
        ScanNow = Command(() => ScanAsync(false));
        FullScan = Command(() => ScanAsync(true));
        CancelScan = Command(() => scanCancellation?.Cancel());
        ScrapeNow = Command(ScrapeNowAsync);
        ToggleScrape = Command(ToggleScrapeAsync);
        RetryScrape = Command(() => RunAsync(async () =>
        {
            await scrape.RetryFailedAsync();
            Queue = await scrape.GetStatusAsync();
        }));
        CreateBackup = Command(CreateBackupAsync);
        RestoreBackup = Command(RestoreBackupAsync);
        ExportLogs = Command(ExportLogsAsync);

        messenger.Subscribe<SettingsViewModel, ScrapeProgressMessage>(this, (self, message) =>
            OnUi(dispatcher, () => self.ApplyQueueAsync(message.Status)));
        messenger.Subscribe<SettingsViewModel, ScanProgressMessage>(this, (self, message) =>
            OnUi(dispatcher, () => self.ApplyScanAsync(message.Progress)));
        messenger.Subscribe<SettingsViewModel, ScanCompletedMessage>(this, (self, message) =>
            OnUi(dispatcher, () => self.ApplyScanSummaryAsync(message.Summary)));
        messenger.Subscribe<SettingsViewModel, LibraryChangedMessage>(this, (self, message) =>
        {
            if (message.Kind is LibraryChangeKind.Added or LibraryChangeKind.Removed)
                OnUi(dispatcher, () => self.IsActive ? self.RefreshAsync() : Task.CompletedTask);
        });
    }

    public SettingsDraft Draft { get => draft; private set => Set(ref draft, value); }
    public IReadOnlyList<Library> Libraries { get => libraries; private set => Set(ref libraries, value); }
    public IReadOnlyList<LibraryChoice> LibraryOptions { get; } = Enum.GetValues<LibraryType>()
        .Select(type => new LibraryChoice(type, LibraryLabel(type))).ToArray();
    public LibraryChoice SelectedLibraryType { get => selectedLibraryType ?? LibraryOptions[0]; set => Set(ref selectedLibraryType, value); }
    public ScrapeQueueStatus? Queue
    {
        get => queue;
        private set
        {
            if (Set(ref queue, value))
                Changed(nameof(ScrapeToggleLabel));
        }
    }
    public string ScrapeToggleLabel => Queue?.IsPaused == true ? "恢复队列" : "暂停队列";
    public ScanProgress? Progress { get => progress; private set => Set(ref progress, value); }
    public BackupResult? BackupResult { get => backupResult; private set => Set(ref backupResult, value); }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public bool IsScanning { get => isScanning; private set => Set(ref isScanning, value); }
    public bool IsScraping { get => isScraping; private set => Set(ref isScraping, value); }
    public bool IncludeArtwork { get => includeArtwork; set => Set(ref includeArtwork, value); }
    public string Version => typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    public ICommand Save { get; }
    public ICommand AddLibrary { get; }
    public ICommand RemoveLibrary { get; }
    public ICommand ScanNow { get; }
    public ICommand FullScan { get; }
    public ICommand CancelScan { get; }
    public ICommand ScrapeNow { get; }
    public ICommand ToggleScrape { get; }
    public ICommand RetryScrape { get; }
    public ICommand CreateBackup { get; }
    public ICommand RestoreBackup { get; }
    public ICommand ExportLogs { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        Draft = new SettingsDraft(settings.Current);
        return RefreshAsync();
    }

    public Task SaveAsync() => RunAsync(async () =>
    {
        Notice = null;
        await settings.SaveAsync(Draft.ToSettings());
        Draft = new SettingsDraft(settings.Current);
        Notice = "设置已保存。";
    });

    public Task RemoveLibraryAsync(Library item) => RunAsync(async () =>
    {
        var message = $"移除 {item.RootPath} 将清除该库中的条目、播放进度、识别绑定和刮削队列。磁盘上的源文件会保留。";
        if (await dialogs.ConfirmAsync("移除媒体库", message))
        {
            await library.RemoveLibraryAsync(item.Id);
            await RefreshAsync();
        }
    });

    public Task CreateBackupAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFolderAsync() is not { } directory)
            return;
        var result = await backup.CreateAsync(directory, IncludeArtwork);
        BackupResult = result;
        Notice = result.Success ? $"备份已保存到 {result.Path}" : null;
        Error = result.Success ? null : result.Error ?? "创建备份失败。";
    });

    public Task RestoreBackupAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFileAsync("SeaShelf 备份|*.zip") is not { } archive)
            return;
        if (!await dialogs.ConfirmAsync("恢复备份", "下次启动将用备份替换当前数据库、配置和备份所含的图片缓存。媒体源文件会保留。"))
            return;
        var result = await backup.RestoreAsync(archive);
        BackupResult = new(result.IsSuccess, result.Value, result.Error);
        Notice = result.IsSuccess ? "备份已排定恢复，将在下次启动时应用。" : null;
        Error = result.IsSuccess ? null : result.Error ?? "无法安排恢复。";
    });

    private Task RefreshAsync() => LoadAsync(async ct =>
    {
        var libraryTask = library.GetLibrariesAsync(ct);
        var queueTask = scrape.GetStatusAsync(ct);
        await Task.WhenAll(libraryTask, queueTask);
        ct.ThrowIfCancellationRequested();
        Libraries = await libraryTask;
        Queue = await queueTask;
    });

    private Task AddLibraryAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFolderAsync() is { } directory)
        {
            await library.AddLibraryAsync(SelectedLibraryType.Type, directory);
            await RefreshAsync();
        }
    });

    private Task ScanAsync(bool full) => RunAsync(async () =>
    {
        if (scan.IsRunning || IsScanning)
        {
            Notice = "已有扫描任务正在运行。";
            return;
        }

        using var ct = new CancellationTokenSource();
        scanCancellation = ct;
        IsScanning = true;
        Notice = null;
        Progress = null;
        try
        {
            var result = await scan.ScanAsync(new ScanScope(Full: full), ct: ct.Token);
            await ApplyScanSummaryAsync(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Notice = "扫描已取消，已完成的入库记录已保留。";
        }
        finally
        {
            scanCancellation = null;
            IsScanning = false;
        }
    });

    private Task ScrapeNowAsync() => RunAsync(async () =>
    {
        IsScraping = true;
        try
        {
            var result = await scrape.RunNowAsync();
            Queue = await scrape.GetStatusAsync();
            Notice = result.StoppedOffline ? "当前离线，待处理条目将保留在队列中。"
                : $"刮削完成。成功 {result.Succeeded}，失败 {result.Failed}，待处理 {result.Pending}。";
        }
        finally
        {
            IsScraping = false;
        }
    });

    private Task ToggleScrapeAsync() => RunAsync(async () =>
    {
        if (Queue?.IsPaused == true)
            scrape.Resume();
        else
            scrape.Pause();
        Queue = await scrape.GetStatusAsync();
    });

    private Task ExportLogsAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFolderAsync() is not { } directory)
            return;
        var result = await logs.ExportAsync(directory, hideUserName: true);
        Notice = result.IsSuccess ? $"日志已导出到 {result.Value}" : null;
        Error = result.IsSuccess ? null : result.Error ?? "无法导出日志。";
    });

    private Task ApplyQueueAsync(ScrapeQueueStatus status)
    {
        if (IsActive)
            Queue = status;
        return Task.CompletedTask;
    }

    private Task ApplyScanAsync(ScanProgress value)
    {
        if (IsActive)
            Progress = value;
        return Task.CompletedTask;
    }

    private Task ApplyScanSummaryAsync(ScanSummary value)
    {
        if (IsActive)
            Notice = $"扫描完成。新增 {value.Added}，更新 {value.Updated}，待识别 {value.Pending}，失败 {value.Failed}。";
        return Task.CompletedTask;
    }
}

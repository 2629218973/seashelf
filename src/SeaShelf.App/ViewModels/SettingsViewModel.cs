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
    private readonly INetworkMonitor network;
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
    private string? scrapeNotice;
    private bool isScanning;
    private bool isScraping;
    private bool isCheckingConnection;
    private bool includeArtwork = true;
    private CancellationTokenSource? scanCancellation;

    public SettingsViewModel(ISettingsService settings, ILibraryService library, IScanService scan, IScrapeService scrape,
        IBackupService backup, ILogExporter logs, INetworkMonitor network, IDialogService dialogs,
        IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.settings = settings;
        this.library = library;
        this.scan = scan;
        this.scrape = scrape;
        this.network = network;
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
        CheckConnection = Command(CheckConnectionAsync);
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
            {
                Changed(nameof(ScrapeToggleLabel));
                Changed(nameof(ConnectionStatus));
            }
        }
    }
    public string ScrapeToggleLabel => Queue?.IsPaused == true ? "恢复队列" : "暂停队列";
    public string ConnectionStatus => Queue?.IsOnline switch
    {
        true => "最近一次检测可连接 TMDB 域名。",
        false => "当前未确认可连接 TMDB 域名。",
        null => "正在读取 TMDB 连接状态…"
    };
    public string ProxyStatus => settings.Current.Metadata.Proxy.Enabled
        ? "代理已启用，刮削使用已保存的代理设置。"
        : "代理未启用，刮削使用直连。";
    public string ApiKeyStatus => HasApiKey ? "TMDB API 密钥已保存，连接检测只检查域名可达性。"
        : "尚未保存 TMDB API 密钥。";
    public ScanProgress? Progress { get => progress; private set => Set(ref progress, value); }
    public BackupResult? BackupResult { get => backupResult; private set => Set(ref backupResult, value); }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public string? ScrapeNotice { get => scrapeNotice; private set => Set(ref scrapeNotice, value); }
    public bool IsScanning { get => isScanning; private set => Set(ref isScanning, value); }
    public bool IsScraping { get => isScraping; private set => Set(ref isScraping, value); }
    public bool IsCheckingConnection { get => isCheckingConnection; private set => Set(ref isCheckingConnection, value); }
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
    public ICommand CheckConnection { get; }
    public ICommand ToggleScrape { get; }
    public ICommand RetryScrape { get; }
    public ICommand CreateBackup { get; }
    public ICommand RestoreBackup { get; }
    public ICommand ExportLogs { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        Draft = new SettingsDraft(settings.Current);
        Changed(nameof(ProxyStatus));
        Changed(nameof(ApiKeyStatus));
        return RefreshAsync();
    }

    public Task SaveAsync() => RunAsync(async () =>
    {
        Notice = null;
        await settings.SaveAsync(Draft.ToSettings());
        Draft = new SettingsDraft(settings.Current);
        Changed(nameof(ProxyStatus));
        Changed(nameof(ApiKeyStatus));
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

    public Task ScrapeNowAsync() => RunAsync(async () =>
    {
        ScrapeNotice = null;
        var current = await scrape.GetStatusAsync();
        Queue = current;
        if (current.Pending == 0)
        {
            ScrapeNotice = current.Running > 0 ? "队列已有任务正在执行。" : "当前无待处理任务。";
            return;
        }
        if (current.IsPaused)
        {
            ScrapeNotice = "刮削队列已暂停。恢复队列后继续处理。";
            return;
        }
        if (!HasApiKey)
        {
            ScrapeNotice = "请先填写并保存 TMDB API 密钥。待处理任务仍在队列中。";
            return;
        }
        if (!current.IsOnline)
        {
            ScrapeNotice = "当前无法连接 TMDB。待处理任务仍在队列中，可先检测连接。";
            return;
        }

        IsScraping = true;
        try
        {
            var result = await scrape.RunNowAsync();
            Queue = await scrape.GetStatusAsync();
            ScrapeNotice = result switch
            {
                { StoppedOffline: true } => "刮削期间 TMDB 连接不可用，剩余任务会保留在队列中。",
                { Succeeded: 0, Failed: 0, Pending: > 0 } => $"本次未处理任务。队列仍有 {result.Pending} 个待处理。",
                { Succeeded: 0, Failed: 0, Pending: 0 } => "当前无待处理任务。",
                _ => $"本次刮削成功 {result.Succeeded}，失败 {result.Failed}，待处理 {result.Pending}。"
            };
        }
        finally
        {
            IsScraping = false;
        }
    });

    public Task CheckConnectionAsync() => RunAsync(async () =>
    {
        ScrapeNotice = null;
        IsCheckingConnection = true;
        try
        {
            await network.RefreshAsync();
            Queue = await scrape.GetStatusAsync();
            ScrapeNotice = network.IsOnline ? "TMDB 域名可达。" : settings.Current.Metadata.Proxy.Enabled
                ? "无法连接 TMDB。请检查代理服务是否运行，以及代理地址和端口。"
                : "直连 TMDB 失败。若使用代理，请启用并保存代理设置后重新检测。";
        }
        finally
        {
            IsCheckingConnection = false;
        }
    });

    private bool HasApiKey => !string.IsNullOrWhiteSpace(settings.Current.Metadata.TmdbApiKey);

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

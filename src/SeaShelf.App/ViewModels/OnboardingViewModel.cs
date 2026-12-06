using System.IO;
using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class OnboardingViewModel : PageViewModel
{
    private readonly ILibraryService libraries;
    private readonly IScanService scan;
    private readonly IScrapeService scrape;
    private readonly ISettingsService settings;
    private readonly IDialogService dialogs;
    private readonly INavigationService navigation;
    private CancellationTokenSource? scanCancellation;
    private string? videoPath;
    private string? musicPath;
    private string? gamePath;
    private ScanProgress? progress;
    private ScanSummary? summary;
    private string? notice;
    private bool isOnline;
    private bool isScanning;
    private bool isScraping;
    private bool isReview;

    public OnboardingViewModel(ILibraryService libraries, IScanService scan, IScrapeService scrape,
        ISettingsService settings, IDialogService dialogs, INavigationService navigation,
        IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.libraries = libraries;
        this.scan = scan;
        this.scrape = scrape;
        this.settings = settings;
        this.dialogs = dialogs;
        this.navigation = navigation;
        PickVideo = Command(() => PickAsync(LibraryType.Video));
        PickMusic = Command(() => PickAsync(LibraryType.Music));
        PickGames = Command(() => PickAsync(LibraryType.Game));
        ClearVideo = Command(() => VideoPath = null);
        ClearMusic = Command(() => MusicPath = null);
        ClearGames = Command(() => GamePath = null);
        StartScan = Command(StartScanAsync);
        CancelScan = Command(() => scanCancellation?.Cancel());
        DownloadMetadata = Command(DownloadMetadataAsync);
        Finish = Command(FinishAsync);

        messenger.Subscribe<OnboardingViewModel, ScrapeProgressMessage>(this, (self, message) =>
            OnUi(dispatcher, () =>
            {
                if (self.IsActive)
                    self.IsOnline = message.Status.IsOnline;
                return Task.CompletedTask;
            }));
    }

    public string? VideoPath { get => videoPath; private set => Set(ref videoPath, value); }
    public string? MusicPath { get => musicPath; private set => Set(ref musicPath, value); }
    public string? GamePath { get => gamePath; private set => Set(ref gamePath, value); }
    public ScanProgress? Progress { get => progress; private set => Set(ref progress, value); }
    public ScanSummary? Summary { get => summary; private set => Set(ref summary, value); }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public bool IsReview
    {
        get => isReview;
        private set
        {
            if (Set(ref isReview, value))
                Changed(nameof(CanDownload));
        }
    }
    public bool IsOnline
    {
        get => isOnline;
        private set
        {
            if (Set(ref isOnline, value))
            {
                Changed(nameof(Connectivity));
                Changed(nameof(CanDownload));
            }
        }
    }
    public bool IsScanning { get => isScanning; private set => Set(ref isScanning, value); }
    public bool IsScraping { get => isScraping; private set => Set(ref isScraping, value); }
    public bool CanDownload => IsReview && IsOnline;
    public string Connectivity => IsOnline ? "联网后可补全海报、简介和季集资料。" : "当前离线。媒体可本地浏览和播放，联网后可在设置中继续刮削。";
    public ICommand PickVideo { get; }
    public ICommand PickMusic { get; }
    public ICommand PickGames { get; }
    public ICommand ClearVideo { get; }
    public ICommand ClearMusic { get; }
    public ICommand ClearGames { get; }
    public ICommand StartScan { get; }
    public ICommand CancelScan { get; }
    public ICommand DownloadMetadata { get; }
    public ICommand Finish { get; }

    protected override Task OnActivateAsync(object? parameter) => LoadAsync(async ct =>
    {
        if (!IsScanning)
        {
            VideoPath = null;
            MusicPath = null;
            GamePath = null;
            Progress = null;
            Summary = null;
            Notice = null;
            IsReview = false;
        }
        var status = await scrape.GetStatusAsync(ct);
        ct.ThrowIfCancellationRequested();
        IsOnline = status.IsOnline;
    });

    public Task StartScanAsync() => RunAsync(async () =>
    {
        if (IsScanning || scan.IsRunning)
        {
            Notice = "已有扫描任务正在运行。";
            return;
        }

        var selected = new (LibraryType Type, string? Path)[]
        {
            (LibraryType.Video, VideoPath), (LibraryType.Music, MusicPath), (LibraryType.Game, GamePath)
        };
        var paths = selected.Where(choice => choice.Path != null).ToArray();
        if (paths.Length == 0)
        {
            Notice = "请选择至少一个目录，或稍后添加。";
            return;
        }

        var listing = string.Join(Environment.NewLine, paths.Select(choice => $"{LibraryLabel(choice.Type)} · {choice.Path}"));
        if (!await dialogs.ConfirmAsync("创建媒体库并扫描", $"将扫描以下目录并建立本地索引。现有媒体文件将保留。{Environment.NewLine}{Environment.NewLine}{listing}"))
            return;

        using var cancellation = new CancellationTokenSource();
        scanCancellation = cancellation;
        IsScanning = true;
        IsReview = false;
        Summary = null;
        Progress = null;
        Notice = null;
        try
        {
            var token = cancellation.Token;
            var existing = await libraries.GetLibrariesAsync(token);
            var ids = new List<long>();
            foreach (var choice in paths)
            {
                var root = Path.TrimEndingDirectorySeparator(choice.Path!);
                var added = existing.FirstOrDefault(item => item.Type == choice.Type &&
                    string.Equals(item.RootPath, root, StringComparison.OrdinalIgnoreCase))
                    ?? await libraries.AddLibraryAsync(choice.Type, root, token);
                ids.Add(added.Id);
            }

            var report = new Progress<ScanProgress>(value =>
            {
                if (scanCancellation == cancellation)
                    Progress = value;
            });
            Summary = await scan.ScanAsync(new ScanScope(ids), report, token);
            IsReview = true;
            IsOnline = (await scrape.GetStatusAsync(token)).IsOnline;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Notice = "扫描已取消。可以重新扫描或稍后在设置中继续。";
        }
        finally
        {
            scanCancellation = null;
            IsScanning = false;
        }
    });

    public Task FinishAsync() => RunAsync(async () =>
    {
        if (IsScanning || IsScraping)
            return;
        var current = settings.Current;
        if (!current.Ui.OnboardingCompleted)
            await settings.SaveAsync(current with { Ui = current.Ui with { OnboardingCompleted = true } });
        navigation.NavigateTo(PageKey.Home);
    });

    private Task DownloadMetadataAsync() => RunAsync(async () =>
    {
        if (!CanDownload)
            return;
        IsScraping = true;
        try
        {
            var result = await scrape.RunNowAsync();
            Notice = result.StoppedOffline ? "网络离线，队列已保留。"
                : $"刮削完成。成功 {result.Succeeded}，失败 {result.Failed}，待处理 {result.Pending}。";
        }
        finally
        {
            IsScraping = false;
        }
    });

    private Task PickAsync(LibraryType type) => RunAsync(async () =>
    {
        if (await dialogs.PickFolderAsync() is not { } path)
            return;
        switch (type)
        {
            case LibraryType.Video:
                VideoPath = path;
                break;
            case LibraryType.Music:
                MusicPath = path;
                break;
            case LibraryType.Game:
                GamePath = path;
                break;
        }
        Notice = null;
    });
}

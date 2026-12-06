using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Games.Abstractions;

namespace SeaShelf.App.ViewModels;

public sealed class GameDetailsViewModel : PageViewModel
{
    private readonly IGameService games;
    private readonly IDialogService dialogs;
    private long itemId;
    private GameDetail? game;
    private GameSession? session;
    private bool waitingForSession;
    private string? notice;
    private IReadOnlyList<CoverCandidate> covers = [];

    public GameDetailsViewModel(IGameService games, IDialogService dialogs, INavigationService navigation,
        IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.games = games;
        this.dialogs = dialogs;
        Back = Command(navigation.GoBack);
        Launch = Command(LaunchAsync);
        ChooseCover = Command(ChooseCoverAsync);
        SearchCovers = Command(SearchCoversAsync);
        UseCover = Command<CoverCandidate>(UseCoverAsync);

        messenger.Subscribe<GameDetailsViewModel, GameSessionEndedMessage>(this, (self, message) =>
            OnUi(dispatcher, () => self.OnSessionEndedAsync(message)));
        messenger.Subscribe<GameDetailsViewModel, LibraryChangedMessage>(this, (self, message) =>
        {
            if (message.Kind == LibraryChangeKind.GameChanged)
                OnUi(dispatcher, () => self.IsActive && self.itemId == message.ItemId ? self.RefreshAsync() : Task.CompletedTask);
        });
    }

    public GameDetail? Game
    {
        get => game;
        private set
        {
            if (!Set(ref game, value))
                return;
            Changed(nameof(Playtime));
            Changed(nameof(CanLaunch));
            Changed(nameof(SessionText));
        }
    }

    public GameSession? Session { get => session; private set => Set(ref session, value); }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public IReadOnlyList<CoverCandidate> Covers { get => covers; private set => Set(ref covers, value); }
    public string Playtime => Game is { } value ? $"{value.PlaytimeSeconds / 3600} 小时 {value.PlaytimeSeconds / 60 % 60} 分钟" : "";
    public string SessionText => Game?.IsRunning == true ? "运行中" : waitingForSession ? "已启动，正在等待游戏进程" : "";
    public bool CanLaunch => Game is { IsRunning: false } && !waitingForSession;

    public ICommand Back { get; }
    public ICommand Launch { get; }
    public ICommand ChooseCover { get; }
    public ICommand SearchCovers { get; }
    public ICommand UseCover { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        var id = parameter is long value ? value : 0;
        if (id != itemId)
        {
            Game = null;
            Session = null;
            Notice = null;
            Covers = [];
            SetWaiting(false);
        }
        itemId = id;
        return RefreshAsync();
    }

    public Task LaunchAsync() => RunAsync(async () =>
    {
        if (!CanLaunch)
            return;
        Notice = null;
        var id = itemId;
        SetWaiting(true);
        try
        {
            var result = await games.LaunchAsync(id);
            if (itemId != id)
                return;
            if (!result.Started)
            {
                SetWaiting(false);
                Error = result.Error ?? "无法启动游戏。";
                return;
            }
            Notice = result.Error;
            if (result.Error != null)
                SetWaiting(false);
            await RefreshAsync();
        }
        catch
        {
            if (itemId == id)
                SetWaiting(false);
            throw;
        }
    });

    public Task SearchCoversAsync() => RunAsync(async () =>
    {
        var id = itemId;
        var result = await games.SearchCoversAsync(id);
        if (id != itemId)
            return;
        Covers = result.Value ?? [];
        Notice = result.Status switch
        {
            Domain.OperationStatus.Success => null,
            Domain.OperationStatus.Offline => "当前离线，可以选择本地封面。",
            Domain.OperationStatus.NotConfigured => "请在设置中填写 SteamGridDB 密钥。",
            _ => result.Error ?? "未找到在线封面。"
        };
    });

    public Task UseCoverAsync(CoverCandidate cover) => RunAsync(async () =>
    {
        var result = await games.SetRemoteCoverAsync(itemId, cover);
        if (!result.IsSuccess)
            Error = result.Error ?? "无法保存封面。";
        else
        {
            Notice = $"已应用 SteamGridDB 封面 {cover.Id}。";
            await RefreshAsync();
        }
    });

    private Task ChooseCoverAsync() => RunAsync(async () =>
    {
        var id = itemId;
        if (await dialogs.PickFileAsync("图片|*.jpg;*.jpeg;*.png;*.webp;*.bmp") is { } path)
        {
            await games.SetCoverAsync(id, path);
            if (id == itemId)
            {
                Notice = "已应用本地封面。";
                await RefreshAsync();
            }
        }
    });

    private Task RefreshAsync() => LoadAsync(async ct =>
    {
        var id = itemId;
        var result = await games.GetGameAsync(id, ct);
        var running = result?.IsRunning == true ? await games.GetRunningSessionAsync(id) : null;
        ct.ThrowIfCancellationRequested();
        Game = result;
        Session = running;
        if (running != null)
            SetWaiting(false);
        if (Game == null)
            Error = "找不到此游戏。";
    });

    private async Task OnSessionEndedAsync(GameSessionEndedMessage message)
    {
        if (message.ItemId != itemId)
            return;
        SetWaiting(false);
        Notice = message.Error is { } error ? $"游戏已启动。时长跟踪提示：{error}" : null;
        if (IsActive)
            await RefreshAsync();
    }

    private void SetWaiting(bool value)
    {
        if (Set(ref waitingForSession, value, nameof(SessionText)))
            Changed(nameof(CanLaunch));
    }
}

using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using SeaShelf.App.Navigation;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed record ExecutableChoice(string Directory, string Path)
{
    public string Label => System.IO.Path.GetFileName(Path);
}

public sealed class GameViewModel : PageViewModel
{
    private const int PageSize = 36;
    private readonly IGameService games;
    private readonly ILibraryService libraries;
    private readonly IDialogService dialogs;
    private readonly INavigationService navigation;
    private string keyword = "";
    private string displayName = "";
    private string? executablePath;
    private string? notice;
    private SteamImportSummary? importSummary;
    private IReadOnlyList<ExecutableChoice> candidates = [];
    private bool showWizard;
    private bool sortByName;
    private int page;
    private bool hasMore;

    public GameViewModel(IGameService games, ILibraryService libraries, IDialogService dialogs,
        INavigationService navigation, IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.games = games;
        this.libraries = libraries;
        this.dialogs = dialogs;
        this.navigation = navigation;
        Refresh = Command(RefreshAsync);
        LoadMore = Command(() => HasMore && !IsLoading ? GetPageAsync(page + 1) : Task.CompletedTask);
        Import = Command(ImportAsync);
        BrowseExecutable = Command(BrowseExecutableAsync);
        ScanFolder = Command(ScanFolderAsync);
        ChooseCandidate = Command<ExecutableChoice>(candidate =>
        {
            ExecutablePath = candidate.Path;
            return Task.CompletedTask;
        });
        AddGame = Command(AddGameAsync);
        ToggleWizard = Command(() => ShowWizard = !ShowWizard);
        OpenGame = Command<GameCard>(game =>
        {
            navigation.NavigateTo(PageKey.GameDetails, game.Id);
            return Task.CompletedTask;
        });

        messenger.Subscribe<GameViewModel, GameSessionEndedMessage>(this, (self, _) =>
            OnUi(dispatcher, () => self.IsActive ? self.RefreshAsync() : Task.CompletedTask));
        messenger.Subscribe<GameViewModel, LibraryChangedMessage>(this, (self, message) =>
        {
            if (message.Kind is LibraryChangeKind.GameChanged or LibraryChangeKind.ScanCompleted or LibraryChangeKind.Removed)
                OnUi(dispatcher, () => self.IsActive ? self.RefreshAsync() : Task.CompletedTask);
        });
    }

    public ObservableCollection<GameCard> Games { get; } = [];
    public bool IsEmpty => Games.Count == 0;
    public bool HasMore { get => hasMore; private set => Set(ref hasMore, value); }
    public bool ShowWizard { get => showWizard; private set => Set(ref showWizard, value); }
    public SteamImportSummary? ImportSummary { get => importSummary; private set => Set(ref importSummary, value); }
    public IReadOnlyList<ExecutableChoice> Candidates { get => candidates; private set => Set(ref candidates, value); }
    public string DisplayName { get => displayName; set => Set(ref displayName, value); }
    public string? ExecutablePath { get => executablePath; private set => Set(ref executablePath, value); }
    public string? Notice { get => notice; private set => Set(ref notice, value); }
    public bool SortByName
    {
        get => sortByName;
        set
        {
            if (Set(ref sortByName, value))
                OrderGames();
        }
    }

    public string Keyword
    {
        get => keyword;
        set
        {
            if (Set(ref keyword, value) && IsActive)
                _ = RefreshAsync();
        }
    }

    public ICommand Refresh { get; }
    public ICommand LoadMore { get; }
    public ICommand Import { get; }
    public ICommand BrowseExecutable { get; }
    public ICommand ScanFolder { get; }
    public ICommand ChooseCandidate { get; }
    public ICommand AddGame { get; }
    public ICommand ToggleWizard { get; }
    public ICommand OpenGame { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        Set(ref keyword, (parameter as SearchNavigation)?.Keyword ?? "", nameof(Keyword));
        return RefreshAsync();
    }

    public Task ImportAsync() => RunAsync(async () =>
    {
        var result = await games.ImportFromSteamAsync();
        ImportSummary = result;
        Notice = result.Status == OperationStatus.Success
            ? $"Steam 导入完成。新增 {result.Added}，更新 {result.Updated}，失败 {result.Failed}。"
            : result.Error ?? "未检测到 Steam，可在设置中指定 Steam 路径。";
        if (result.Status == OperationStatus.Success)
            await RefreshAsync();
    });

    public Task ScanFolderAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFolderAsync() is not { } path)
            return;
        var existing = (await libraries.GetLibrariesAsync()).FirstOrDefault(library => library.Type == LibraryType.Game &&
            string.Equals(library.RootPath, Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase));
        if (existing == null && !await dialogs.ConfirmAsync("添加游戏目录", $"将 {path} 添加到游戏库，并查找可执行文件。"))
            return;
        var library = existing ?? await libraries.AddLibraryAsync(LibraryType.Game, path);
        var found = await games.FindDirectoryCandidatesAsync(library.Id);
        Candidates = found.SelectMany(candidate => candidate.Executables.Select(exe => new ExecutableChoice(candidate.Directory, exe))).ToArray();
        Notice = Candidates.Count == 0 ? "此目录中没有发现游戏可执行文件。" : "请选择用于启动游戏的可执行文件。";
    });

    public Task AddGameAsync() => RunAsync(async () =>
    {
        if (ExecutablePath is not { } path)
        {
            Error = "请选择游戏可执行文件。";
            return;
        }
        var result = await games.AddManualGameAsync(path, DisplayName);
        if (!result.IsSuccess || result.Value == null)
        {
            Error = result.Error ?? "无法添加游戏。";
            return;
        }
        DisplayName = "";
        ExecutablePath = null;
        Candidates = [];
        ShowWizard = false;
        navigation.NavigateTo(PageKey.GameDetails, result.Value.ItemId);
    });

    private Task BrowseExecutableAsync() => RunAsync(async () =>
    {
        if (await dialogs.PickFileAsync("Windows 可执行文件|*.exe") is { } path)
            ExecutablePath = path;
    });

    private Task RefreshAsync()
    {
        page = 0;
        HasMore = false;
        Games.Clear();
        Changed(nameof(IsEmpty));
        return GetPageAsync(1);
    }

    private Task GetPageAsync(int requestedPage) => LoadAsync(async ct =>
    {
        var result = await games.GetGamesAsync(new GameQuery(Keyword, requestedPage, PageSize), ct);
        ct.ThrowIfCancellationRequested();
        foreach (var game in result)
            Games.Add(game);
        OrderGames();
        page = requestedPage;
        HasMore = result.Count == PageSize;
        Changed(nameof(IsEmpty));
    });

    private void OrderGames()
    {
        var sorted = (SortByName ? Games.OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            : Games.OrderByDescending(game => game.LastPlayedAt)).ToArray();
        for (var index = 0; index < sorted.Length; index++)
        {
            var current = Games.IndexOf(sorted[index]);
            if (current != index)
                Games.Move(current, index);
        }
    }
}

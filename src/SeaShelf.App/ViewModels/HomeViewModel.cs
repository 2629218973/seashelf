using System.Windows.Input;
using SeaShelf.Application;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed record HomeCategory(string Name, int Count, PageKey Page);
public sealed record ContinueCard(ContinueWatchingItem Entry)
{
    public string Title => Entry.SeriesTitle ?? Entry.Item.Title;
    public string? Subtitle => Entry.SeasonNumber is { } season && Entry.EpisodeNumber is { } episode
        ? $"第 {season} 季 · 第 {episode} 集" : Entry.Item.OriginalTitle;
    public double Progress => Entry.DurationMs > 0 ? Math.Clamp((double)Entry.PositionMs / Entry.DurationMs, 0, 1) : 0;
}

public sealed class HomeViewModel : PageViewModel
{
    private readonly IHomeService home;
    private readonly IPlaybackService playback;
    private readonly INavigationService navigation;
    private HomeDashboard? dashboard;

    public HomeViewModel(IHomeService home, IPlaybackService playback, INavigationService navigation,
        IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.home = home;
        this.playback = playback;
        this.navigation = navigation;

        OpenCategory = Command<HomeCategory>(category => Navigate(category.Page));
        OpenItem = Command<MediaItemSummary>(OpenItemAsync);
        OpenGame = Command<GameCard>(game => Navigate(PageKey.GameDetails, game.Id));
        Continue = Command<ContinueCard>(card => PlayAsync(card.Entry.Item));
        AddLibraries = Command(() => navigation.NavigateTo(PageKey.Onboarding));
        Refresh = Command(RefreshAsync);

        messenger.Subscribe<HomeViewModel, LibraryChangedMessage>(this, (self, _) => self.RefreshIfActive(dispatcher));
        messenger.Subscribe<HomeViewModel, PlaybackStateChangedMessage>(this, (self, _) => self.RefreshIfActive(dispatcher));
        messenger.Subscribe<HomeViewModel, PlaybackProgressSavedMessage>(this, (self, _) => self.RefreshIfActive(dispatcher));
        messenger.Subscribe<HomeViewModel, GameSessionEndedMessage>(this, (self, _) => self.RefreshIfActive(dispatcher));
    }

    public HomeDashboard? Dashboard => dashboard;
    public IReadOnlyList<ContinueCard> ContinueWatching => dashboard?.ContinueWatching.Select(item => new ContinueCard(item)).ToArray() ?? [];
    public bool IsEmpty => dashboard is { RecentlyAdded.Count: 0 } && dashboard.Counts.Values.All(count => count == 0);
    public IReadOnlyList<HomeCategory> Categories =>
    [
        Category(LibraryType.Video, PageKey.Videos),
        Category(LibraryType.Music, PageKey.Music),
        Category(LibraryType.Game, PageKey.Games)
    ];

    public ICommand OpenCategory { get; }
    public ICommand OpenItem { get; }
    public ICommand OpenGame { get; }
    public ICommand Continue { get; }
    public ICommand AddLibraries { get; }
    public ICommand Refresh { get; }

    protected override Task OnActivateAsync(object? parameter) => RefreshAsync();

    public Task RefreshAsync() => LoadAsync(async ct =>
    {
        var result = await home.GetDashboardAsync(ct);
        ct.ThrowIfCancellationRequested();
        dashboard = result;
        Changed(nameof(Dashboard));
        Changed(nameof(ContinueWatching));
        Changed(nameof(Categories));
        Changed(nameof(IsEmpty));
    });

    private void RefreshIfActive(IUiDispatcher dispatcher) => OnUi(dispatcher, () =>
        IsActive ? RefreshAsync() : Task.CompletedTask);

    private HomeCategory Category(LibraryType type, PageKey page) =>
        new(LibraryLabel(type), dashboard?.Counts.GetValueOrDefault(type) ?? 0, page);

    private Task OpenItemAsync(MediaItemSummary item) => item.Type switch
    {
        ItemType.Album => Navigate(PageKey.AlbumDetails, item.Id),
        ItemType.Game => Navigate(PageKey.GameDetails, item.Id),
        ItemType.Track => PlayAsync(item),
        _ => Navigate(PageKey.VideoDetails, item.Id)
    };

    private Task PlayAsync(MediaItemSummary item) => item.IsMissing ? Task.CompletedTask : RunAsync(() =>
        item.Type == ItemType.Track ? playback.PlayTrackAsync(item.Id) : playback.PlayVideoAsync(item.Id));

    private Task Navigate(PageKey page, object? parameter = null)
    {
        navigation.NavigateTo(page, parameter);
        return Task.CompletedTask;
    }
}

using System.ComponentModel;
using System.Windows.Input;
using SeaShelf.App.Navigation;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed record SearchGroup(string Title, PageKey Page, ItemTypeMask Types, IReadOnlyList<MediaItemSummary> Items, int Total);

public sealed class SearchViewModel : PageViewModel
{
    private const int GroupLimit = 8;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);
    private readonly ISearchService search;
    private readonly ILibraryService library;
    private readonly IPlaybackService playback;
    private readonly INavigationService navigation;
    private readonly SearchInputState input;
    private readonly TimeProvider time;
    private SearchResult? result;
    private string? resultKeyword;
    private bool hasPending;

    public SearchViewModel(ISearchService search, ILibraryService library, IPlaybackService playback,
        INavigationService navigation, SearchInputState input, TimeProvider time)
    {
        this.search = search;
        this.library = library;
        this.playback = playback;
        this.navigation = navigation;
        this.input = input;
        this.time = time;

        OpenItem = Command<MediaItemSummary>(OpenAsync);
        ViewAll = Command<SearchGroup>(group =>
        {
            if (resultKeyword is { } keyword)
                navigation.NavigateTo(group.Page, new SearchNavigation(keyword, group.Types));
            return Task.CompletedTask;
        });
        OpenPending = Command(() => navigation.NavigateTo(PageKey.PendingRecognition));
        input.PropertyChanged += InputChanged;
    }

    public string Keyword { get => input.Text; set => input.Text = value; }
    public SearchResult? Result => result;
    public bool IsEmpty => result is { VideoTotal: 0, MusicTotal: 0, GameTotal: 0 };
    public bool ShowPending => IsEmpty && hasPending;
    public IReadOnlyList<SearchGroup> Groups => result is { } found ?
        [
            new("影视", PageKey.Videos, ItemTypeMask.Movie | ItemTypeMask.Series, found.Video, found.VideoTotal),
            new("音乐", PageKey.Music, ItemTypeMask.Album | ItemTypeMask.Track, found.Music, found.MusicTotal),
            new("游戏", PageKey.Games, ItemTypeMask.Game, found.Games, found.GameTotal)
        ] : [];

    public ICommand OpenItem { get; }
    public ICommand ViewAll { get; }
    public ICommand OpenPending { get; }

    protected override Task OnActivateAsync(object? parameter)
    {
        if (parameter is string keyword)
            return SetKeywordAsync(keyword);
        return QueryAsync(Keyword);
    }

    private Task SetKeywordAsync(string keyword)
    {
        input.PropertyChanged -= InputChanged;
        input.Text = keyword;
        input.PropertyChanged += InputChanged;
        Changed(nameof(Keyword));
        return QueryAsync(keyword);
    }

    private void InputChanged(object? sender, PropertyChangedEventArgs e)
    {
        Changed(nameof(Keyword));
        if (IsActive)
            _ = QueryAsync(Keyword);
    }

    private Task QueryAsync(string keyword) => LoadAsync(async ct =>
    {
        UpdateResult(null, null, false);
        if (string.IsNullOrWhiteSpace(keyword))
            return;

        await Task.Delay(Debounce, time, ct);
        var found = await search.SearchAsync(keyword, GroupLimit, ct);
        ct.ThrowIfCancellationRequested();

        var pending = found is { VideoTotal: 0, MusicTotal: 0, GameTotal: 0 } &&
            (await library.GetPendingItemsAsync(ct)).Count > 0;
        ct.ThrowIfCancellationRequested();
        var limited = new SearchResult(found.Video.Take(GroupLimit).ToArray(), found.Music.Take(GroupLimit).ToArray(),
            found.Games.Take(GroupLimit).ToArray(), found.VideoTotal, found.MusicTotal, found.GameTotal);
        UpdateResult(limited, keyword, pending);
    });

    private void UpdateResult(SearchResult? value, string? keyword, bool pending)
    {
        result = value;
        resultKeyword = keyword;
        hasPending = pending;
        Changed(nameof(Result));
        Changed(nameof(Groups));
        Changed(nameof(IsEmpty));
        Changed(nameof(ShowPending));
    }

    private Task OpenAsync(MediaItemSummary item)
    {
        switch (item.Type)
        {
            case ItemType.Track:
                return item.IsMissing ? Task.CompletedTask : RunAsync(() => playback.PlayTrackAsync(item.Id));
            case ItemType.Album:
                navigation.NavigateTo(PageKey.AlbumDetails, item.Id);
                break;
            case ItemType.Game:
                navigation.NavigateTo(PageKey.GameDetails, item.Id);
                break;
            default:
                navigation.NavigateTo(PageKey.VideoDetails, item.Id);
                break;
        }

        return Task.CompletedTask;
    }
}

using System.Windows.Input;
using SeaShelf.App.Navigation;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed class MusicViewModel : MediaBrowseViewModel
{
    private bool includeTracks;

    public MusicViewModel(ILibraryService library, IPlaybackService playback, INavigationService navigation,
        IAppMessenger messenger, IUiDispatcher dispatcher) : base(library, messenger, dispatcher)
    {
        OpenItem = Command<MediaItemSummary>(item =>
        {
            if (item.Type == ItemType.Track)
                return item.IsMissing ? Task.CompletedTask : RunAsync(() => playback.PlayTrackAsync(item.Id));
            navigation.NavigateTo(PageKey.AlbumDetails, item.Id);
            return Task.CompletedTask;
        });
    }

    public override IReadOnlyList<SortOption> SortOptions { get; } =
    [
        new("专辑名称", ItemSort.Title, false),
        new("歌手", ItemSort.Artist, false),
        new("最近入库", ItemSort.AddedAt, true)
    ];

    public ICommand OpenItem { get; }
    protected override IReadOnlyList<ItemType> Types => includeTracks ? [ItemType.Album, ItemType.Track] : [ItemType.Album];

    protected override Task OnActivateAsync(object? parameter)
    {
        includeTracks = parameter is SearchNavigation;
        return base.OnActivateAsync(parameter);
    }
}

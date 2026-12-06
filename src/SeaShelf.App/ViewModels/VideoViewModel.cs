using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed record VideoFilter(string Label, IReadOnlyList<ItemType> Types, bool? Animation = null);

public sealed class VideoViewModel : MediaBrowseViewModel
{
    private VideoFilter? selectedFilter;

    public VideoViewModel(ILibraryService library, INavigationService navigation, IAppMessenger messenger,
        IUiDispatcher dispatcher) : base(library, messenger, dispatcher)
    {
        OpenItem = Command<MediaItemSummary>(item =>
        {
            navigation.NavigateTo(PageKey.VideoDetails, item.Id);
            return Task.CompletedTask;
        });
        OpenPending = Command(() => navigation.NavigateTo(PageKey.PendingRecognition));
    }

    public IReadOnlyList<VideoFilter> Filters { get; } =
    [
        new("全部影视", [ItemType.Movie, ItemType.Series]),
        new("电影", [ItemType.Movie], false),
        new("剧集", [ItemType.Series], false),
        new("动漫", [ItemType.Movie, ItemType.Series], true)
    ];

    public override IReadOnlyList<SortOption> SortOptions { get; } =
    [
        new("最近入库", ItemSort.AddedAt, true),
        new("标题", ItemSort.Title, false),
        new("发行年份", ItemSort.Year, true)
    ];

    public VideoFilter SelectedFilter
    {
        get => selectedFilter ?? Filters[0];
        set
        {
            if (value != null && Set(ref selectedFilter, value) && IsActive)
                _ = RefreshAsync();
        }
    }

    public ICommand OpenItem { get; }
    public ICommand OpenPending { get; }
    protected override IReadOnlyList<ItemType> Types => SelectedFilter.Types;
    protected override bool? IsAnimation => SelectedFilter.Animation;

    protected override Task OnActivateAsync(object? parameter)
    {
        Set(ref selectedFilter, Filters[0], nameof(SelectedFilter));
        return base.OnActivateAsync(parameter);
    }
}

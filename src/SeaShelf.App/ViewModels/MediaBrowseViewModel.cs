using System.Collections.ObjectModel;
using System.Windows.Input;
using SeaShelf.App.Navigation;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public sealed record SortOption(string Label, ItemSort Sort, bool Descending);

public abstract class MediaBrowseViewModel : PageViewModel
{
    private const int PageSize = 36;
    private readonly ILibraryService library;
    private string keyword = "";
    private SortOption? selectedSort;
    private int page;
    private bool hasMore;

    protected MediaBrowseViewModel(ILibraryService library, IAppMessenger messenger, IUiDispatcher dispatcher)
    {
        this.library = library;
        LoadMore = Command(LoadMoreAsync);
        Refresh = Command(RefreshAsync);
        messenger.Subscribe<MediaBrowseViewModel, LibraryChangedMessage>(this, (self, _) =>
            OnUi(dispatcher, () => self.IsActive ? self.RefreshAsync() : Task.CompletedTask));
    }

    public ObservableCollection<MediaItemSummary> Items { get; } = [];
    public abstract IReadOnlyList<SortOption> SortOptions { get; }
    public ICommand LoadMore { get; }
    public ICommand Refresh { get; }
    public bool HasMore { get => hasMore; private set => Set(ref hasMore, value); }
    public bool IsEmpty => Items.Count == 0;

    public string Keyword
    {
        get => keyword;
        set
        {
            if (Set(ref keyword, value) && IsActive)
                _ = RefreshAsync();
        }
    }

    public SortOption SelectedSort
    {
        get => selectedSort ?? SortOptions[0];
        set
        {
            if (value != null && Set(ref selectedSort, value) && IsActive)
                _ = RefreshAsync();
        }
    }

    protected abstract IReadOnlyList<ItemType> Types { get; }
    protected virtual bool? IsAnimation => null;

    protected override Task OnActivateAsync(object? parameter)
    {
        Set(ref keyword, (parameter as SearchNavigation)?.Keyword ?? "", nameof(Keyword));
        return RefreshAsync();
    }

    public Task RefreshAsync()
    {
        page = 0;
        HasMore = false;
        Items.Clear();
        Changed(nameof(IsEmpty));
        return ReadPageAsync(1);
    }

    public Task LoadMoreAsync() => HasMore && !IsLoading ? ReadPageAsync(page + 1) : Task.CompletedTask;

    private Task ReadPageAsync(int startingPage) => LoadAsync(async ct =>
    {
        var sort = SelectedSort;
        var query = new ItemQuery(Types, Keyword, startingPage, PageSize, sort.Sort, sort.Descending, IsAnimation);
        var result = await library.QueryItemsAsync(query, ct);
        ct.ThrowIfCancellationRequested();
        foreach (var item in result.Items)
            Items.Add(item);
        page = result.Page;
        HasMore = result.Page * result.PageSize < result.Total;
        Changed(nameof(IsEmpty));
    });
}

using SeaShelf.Application.Abstractions;
using SeaShelf.Data.Abstractions;

namespace SeaShelf.App.Navigation;

public sealed record NavigationEntry(PageKey Key, object? Parameter = null);

public sealed record SearchNavigation(string Keyword, ItemTypeMask Types);

public sealed class NavigationService(PageKey initialPage = PageKey.Home) : INavigationService
{
    private readonly Stack<NavigationEntry> backStack = new();

    public NavigationEntry Current { get; private set; } = new(initialPage);
    public bool CanGoBack => backStack.Count > 0;

    public event EventHandler<NavigationEntry>? Changed;

    public void NavigateTo(PageKey key, object? parameter = null)
    {
        var valid = key switch
        {
            PageKey.VideoDetails or PageKey.AlbumDetails or PageKey.GameDetails => parameter is long and > 0,
            PageKey.Search => parameter is null or string,
            PageKey.Videos or PageKey.Music or PageKey.Games => parameter is null or SearchNavigation,
            _ => parameter is null
        };
        if (!valid)
            throw new ArgumentException("页面参数无效。", nameof(parameter));

        var next = new NavigationEntry(key, parameter);
        if (next == Current)
            return;

        if (key == PageKey.Onboarding)
            backStack.Clear();
        else if (Current.Key != PageKey.Onboarding)
            backStack.Push(Current);
        SetCurrent(next);
    }

    public void GoBack()
    {
        if (backStack.TryPop(out var previous))
            SetCurrent(previous);
    }

    private void SetCurrent(NavigationEntry entry)
    {
        Current = entry;
        Changed?.Invoke(this, entry);
    }
}

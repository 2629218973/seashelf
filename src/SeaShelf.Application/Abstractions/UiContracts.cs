namespace SeaShelf.Application.Abstractions;

public enum PageKey
{
    Home,
    Videos,
    VideoDetails,
    PendingRecognition,
    Music,
    AlbumDetails,
    Games,
    GameDetails,
    Search,
    Settings,
    Onboarding,
    StartupError
}

public interface INavigationService
{
    void NavigateTo(PageKey key, object? parameter = null);
    void GoBack();
    bool CanGoBack { get; }
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message);
    Task<string?> PickFileAsync(string filter);
    Task<string?> PickFolderAsync();
    Task ShowErrorAsync(string title, string message);
}

public interface IUiDispatcher
{
    Task InvokeAsync(Action action, CancellationToken ct = default);
}

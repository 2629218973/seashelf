using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SeaShelf.App.Navigation;
using SeaShelf.App.Player;
using SeaShelf.Application.Abstractions;

namespace SeaShelf.App.Shell;

public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly NavigationService navigation;
    private readonly ISettingsService settings;
    private readonly IUiDispatcher dispatcher;
    private readonly IDialogService dialogs;

    [ObservableProperty]
    private object? pageContent;

    [ObservableProperty]
    private bool sidebarCollapsed;

    [ObservableProperty]
    private string theme;

    public ShellViewModel(NavigationService navigation, AudioPlayerViewModel audio, VideoPlayerViewModel video,
        ISettingsService settings, IUiDispatcher dispatcher, IDialogService dialogs, SearchInputState search)
    {
        this.navigation = navigation;
        this.settings = settings;
        this.dispatcher = dispatcher;
        this.dialogs = dialogs;
        Audio = audio;
        Video = video;
        Search = search;
        sidebarCollapsed = settings.Current.Ui.SidebarCollapsed;
        theme = settings.Current.Ui.Theme;
        navigation.Changed += NavigationChanged;
        settings.Changed += SettingsChanged;
        search.PropertyChanged += SearchChanged;
    }

    public AudioPlayerViewModel Audio { get; }
    public VideoPlayerViewModel Video { get; }
    public SearchInputState Search { get; }
    public NavigationEntry Current => navigation.Current;
    public bool CanGoBack => navigation.CanGoBack;
    public bool ShowNavigation => Current.Key != PageKey.Onboarding;

    public event EventHandler? SearchFocusRequested;

    [RelayCommand]
    public void RequestSearchFocus()
    {
        if (ShowNavigation && !Video.IsFullScreen)
            SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void OpenPage(PageKey key) => navigation.NavigateTo(key);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private void GoBack() => navigation.GoBack();

    [RelayCommand]
    private async Task ToggleSidebarAsync()
    {
        var previous = settings.Current;
        try
        {
            await settings.SaveAsync(previous with { Ui = previous.Ui with { SidebarCollapsed = !SidebarCollapsed } });
        }
        catch (Exception error)
        {
            await dialogs.ShowErrorAsync("无法保存侧栏设置", error.Message);
        }
    }

    private void NavigationChanged(object? sender, NavigationEntry entry)
    {
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(ShowNavigation));
        GoBackCommand.NotifyCanExecuteChanged();
    }

    private void SearchChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SearchInputState.Text) && ShowNavigation && Current.Key != PageKey.Search
            && !string.IsNullOrWhiteSpace(Search.Text))
            navigation.NavigateTo(PageKey.Search);
    }

    private async void SettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        await dispatcher.InvokeAsync(() =>
        {
            SidebarCollapsed = e.Message.Settings.Ui.SidebarCollapsed;
            Theme = e.Message.Settings.Ui.Theme;
        });
    }

    public void Dispose()
    {
        navigation.Changed -= NavigationChanged;
        settings.Changed -= SettingsChanged;
        Search.PropertyChanged -= SearchChanged;
    }
}

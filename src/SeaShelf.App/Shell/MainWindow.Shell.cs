using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SeaShelf.App.Controls;
using SeaShelf.App.Navigation;
using SeaShelf.App.Pages;
using SeaShelf.App.Shell;
using SeaShelf.App.ViewModels;
using SeaShelf.Application.Abstractions;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;

namespace SeaShelf.App;

public partial class MainWindow
{
    partial void InitializeShell(IServiceProvider services)
    {
        var navigation = services.GetRequiredService<NavigationService>();
        var shell = services.GetRequiredService<ShellViewModel>();
        var video = services.GetRequiredService<IVideoSession>();
        var view = new ShellView { DataContext = shell };
        ArtworkView.SetCacheRoot(view, services.GetRequiredService<IAppPaths>().CacheDirectory);
        IPageViewModel? page = null;
        var lifetime = new CancellationTokenSource();
        var dialogs = services.GetRequiredService<IDialogService>();
        var logger = services.GetRequiredService<IAppLogger>();
        Content = view;
        view.VideoWindowHandleChanged += BindVideo;
        navigation.Changed += Navigate;
        Loaded += Start;
        Closed += (_, _) =>
        {
            page?.Deactivate();
            lifetime.Cancel();
            lifetime.Dispose();
            navigation.Changed -= Navigate;
            view.VideoWindowHandleChanged -= BindVideo;
            view.DataContext = null;
        };

        void BindVideo(object? sender, EventArgs e) => video.SetRenderWindow(view.VideoWindowHandle);

        async void Start(object sender, RoutedEventArgs e)
        {
            Loaded -= Start;
            var token = lifetime.Token;
            try
            {
                await Task.WhenAll(shell.Audio.InitializeAsync(), shell.Video.InitializeAsync());
                var settings = services.GetRequiredService<ISettingsService>();
                if (navigation.Current.Key == PageKey.Home && !settings.Current.Ui.OnboardingCompleted
                    && (await services.GetRequiredService<ILibraryService>().GetLibrariesAsync(token)).Count == 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (navigation.Current.Key == PageKey.Home)
                        navigation.NavigateTo(PageKey.Onboarding);
                }
                if (page is null && !token.IsCancellationRequested)
                    Navigate(navigation, navigation.Current);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                logger.Error(error, "加载界面失败。");
                if (!token.IsCancellationRequested)
                {
                    if (page is null)
                        Navigate(navigation, navigation.Current);
                    await dialogs.ShowErrorAsync("加载界面失败", error.Message);
                }
            }
        }

        async void Navigate(object? sender, NavigationEntry entry)
        {
            var token = lifetime.Token;
            IPageViewModel? target = null;
            try
            {
                page?.Deactivate();
                var (visual, model) = CreatePage(services, entry.Key);
                target = model;
                page = model;
                visual.DataContext = model;
                shell.PageContent = visual;
                await model.ActivateAsync(entry.Parameter);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                logger.Error(error, "打开页面失败。");
                if (!token.IsCancellationRequested && (target is null || ReferenceEquals(target, page)))
                    await dialogs.ShowErrorAsync("打开页面失败", error.Message);
            }
        }
    }

    private static (FrameworkElement Visual, IPageViewModel Model) CreatePage(IServiceProvider services, PageKey key) =>
        key switch
        {
            PageKey.Home => (new HomeView(), services.GetRequiredService<HomeViewModel>()),
            PageKey.Videos => (new VideoView(), services.GetRequiredService<VideoViewModel>()),
            PageKey.VideoDetails => (new VideoDetailsView(), services.GetRequiredService<VideoDetailsViewModel>()),
            PageKey.PendingRecognition => (new PendingRecognitionView(), services.GetRequiredService<PendingRecognitionViewModel>()),
            PageKey.Music => (new MusicView(), services.GetRequiredService<MusicViewModel>()),
            PageKey.AlbumDetails => (new AlbumDetailsView(), services.GetRequiredService<AlbumDetailsViewModel>()),
            PageKey.Games => (new GameView(), services.GetRequiredService<GameViewModel>()),
            PageKey.GameDetails => (new GameDetailsView(), services.GetRequiredService<GameDetailsViewModel>()),
            PageKey.Search => (new SearchView(), services.GetRequiredService<SearchViewModel>()),
            PageKey.Settings => (new SettingsView(), services.GetRequiredService<SettingsViewModel>()),
            PageKey.Onboarding => (new OnboardingView(), services.GetRequiredService<OnboardingViewModel>()),
            _ => throw new ArgumentOutOfRangeException(nameof(key))
        };
}

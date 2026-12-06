using Microsoft.Extensions.DependencyInjection;
using SeaShelf.App.Controls;
using SeaShelf.App.Navigation;
using SeaShelf.App.Player;
using SeaShelf.App.Shell;
using SeaShelf.App.ViewModels;
using SeaShelf.Application.Abstractions;

namespace SeaShelf.App.Bootstrap;

internal static partial class ServiceRegistration
{
    static partial void AddShellServices(IServiceCollection services)
    {
        services.AddSingleton<NavigationService>(_ => new NavigationService());
        services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<NavigationService>());
        services.AddSingleton<SearchInputState>();
        services.AddSingleton<IUiDispatcher, WpfUiDispatcher>();
        services.AddSingleton<IDialogService, WpfDialogService>();
        services.AddSingleton<AudioPlayerViewModel>();
        services.AddSingleton<VideoPlayerViewModel>();
        services.AddSingleton<ShellViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<VideoViewModel>();
        services.AddTransient<VideoDetailsViewModel>();
        services.AddTransient<PendingRecognitionViewModel>();
        services.AddTransient<MusicViewModel>();
        services.AddTransient<AlbumDetailsViewModel>();
        services.AddTransient<GameViewModel>();
        services.AddTransient<GameDetailsViewModel>();
        services.AddTransient<SearchViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<OnboardingViewModel>();
    }
}

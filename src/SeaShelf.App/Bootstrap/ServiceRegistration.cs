using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SeaShelf.Application;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media;
using SeaShelf.Media.Abstractions;
using SeaShelf.Metadata;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.App.Bootstrap;

internal static partial class ServiceRegistration
{
    internal static IServiceCollection Create(IAppPaths paths, IFileSystem fileSystem, IAppLogger logger,
        LogRedactor redactor)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(fileSystem);
        services.AddSingleton(logger);
        services.AddSingleton(redactor);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        services.AddSingleton<ConfigStore>();
        services.AddSingleton<IConfigStore>(sp => sp.GetRequiredService<ConfigStore>());
        services.AddSingleton<IConfigRecovery>(sp => sp.GetRequiredService<ConfigStore>());
        services.AddSingleton<ILogExporter, LogExporter>();
        services.AddSingleton<INetworkProbe, TmdbConnectivityProbe>();
        services.AddSingleton<NetworkMonitor>(sp => new(sp.GetRequiredService<INetworkProbe>(),
            () => sp.GetRequiredService<ISettingsService>().Current.Metadata.Proxy, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<INetworkMonitor>(sp => sp.GetRequiredService<NetworkMonitor>());
        services.AddSingleton<IConnectivityFailureReporter>(sp => sp.GetRequiredService<NetworkMonitor>());
        services.AddSingleton<IProcessExecutor, WindowsProcessExecutor>();
        services.AddSingleton<IProcessLauncher, WindowsProcessLauncher>();
        services.AddSingleton<IProcessReader, WindowsProcessReader>();
        services.AddSingleton<ISteamInstallLocator, WindowsSteamInstallLocator>();
        AddData(services, paths);
        AddEngines(services, paths);
        AddApplication(services);
        AddShellServices(services);
        return services;
    }

    static partial void AddShellServices(IServiceCollection services);

    private static void AddData(IServiceCollection services, IAppPaths paths)
    {
        services.AddSingleton<IDbContextFactory<SeaShelfDbContext>>(_ => new SqliteDbContextFactory(paths.DatabasePath));
        services.AddSingleton<IDbWriteGate, DbWriteGate>();
        services.AddSingleton<IDatabaseMaintenance>(sp => new DatabaseMaintenance(
            sp.GetRequiredService<IDbContextFactory<SeaShelfDbContext>>(),
            sp.GetRequiredService<IDbWriteGate>(), paths.BackupsDirectory, sp.GetRequiredService<IAppLogger>()));
        services.AddSingleton<ILibraryRepository, LibraryRepository>();
        services.AddSingleton<IItemReader, ItemRepository>();
        services.AddSingleton<ScanRepository>();
        services.AddSingleton<IScanFileReader>(sp => sp.GetRequiredService<ScanRepository>());
        services.AddSingleton<IScanUnitOfWork>(sp => sp.GetRequiredService<ScanRepository>());
        services.AddSingleton<RecognitionRepository>();
        services.AddSingleton<IRecognitionReader>(sp => sp.GetRequiredService<RecognitionRepository>());
        services.AddSingleton<IRecognitionWriter>(sp => sp.GetRequiredService<RecognitionRepository>());
        services.AddSingleton<IProgressRepository, ProgressRepository>();
        services.AddSingleton<IScrapeRepository, ScrapeRepository>();
        services.AddSingleton<IGameRepository, GameRepository>();
        services.AddSingleton<IHomeQueries, HomeQueries>();
        services.AddSingleton<ISearchIndex, SqliteSearchIndex>();
    }

    private static void AddEngines(IServiceCollection services, IAppPaths paths)
    {
        var ffmpegDirectory = Environment.GetEnvironmentVariable("SEASHELF_FFMPEG_DIR");
        if (string.IsNullOrWhiteSpace(ffmpegDirectory))
            ffmpegDirectory = Path.Combine(paths.InstallDirectory, "ffmpeg");
        ffmpegDirectory = Path.GetFullPath(ffmpegDirectory);
        var vlcDirectory = Path.Combine(paths.InstallDirectory, "libvlc", RuntimeInformation.RuntimeIdentifier);

        services.AddSingleton<IVlcFactory, LibVlcFactory>();
        services.AddSingleton<IMediaEngine>(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsService>().Current;
            return new VlcHost(sp.GetRequiredService<IVlcFactory>(), vlcDirectory, settings.Playback, settings.Logging,
                sp.GetRequiredService<IAppLogger>());
        });
        services.AddSingleton<IVideoSession>(sp => sp.GetRequiredService<IMediaEngine>().Video);
        services.AddSingleton<IAudioSession>(sp => sp.GetRequiredService<IMediaEngine>().Audio);
        services.AddSingleton<IMediaProbe>(sp => new MediaProbe(sp.GetRequiredService<IProcessExecutor>(),
            Path.Combine(ffmpegDirectory, "ffprobe.exe")));
        services.AddSingleton<IThumbnailExtractor>(sp => new ThumbnailExtractor(sp.GetRequiredService<IProcessExecutor>(),
            sp.GetRequiredService<IFileSystem>(), Path.Combine(ffmpegDirectory, "ffmpeg.exe"), paths.ThumbnailsDirectory));
        services.AddSingleton<IMediaTextEncoding, MediaTextEncoding>();
        services.AddSingleton<IMusicTagReader, TagReader>();
        services.AddSingleton<ILyricsParser, LyricsParser>();
        services.AddSingleton<ISubtitleLoader>(sp => new SubtitleLoader(sp.GetRequiredService<IFileSystem>(),
            sp.GetRequiredService<IMediaTextEncoding>(), paths.SubtitleCacheDirectory));

        services.AddSingleton<IProviderHttpClientFactory, SettingsHttpClientFactory>();
        services.AddSingleton<IProviderHttp>(sp => new ProviderHttp(sp.GetRequiredService<IProviderHttpClientFactory>(),
            sp.GetRequiredService<ISettingsService>().Current.Metadata.Proxy, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IMetadataProvider>(sp => new TmdbProvider(sp.GetRequiredService<IProviderHttp>(),
            sp.GetRequiredService<INetworkMonitor>(), () => sp.GetRequiredService<ISettingsService>().Current.Metadata.TmdbApiKey));
        services.AddSingleton<INfoReader, NfoReader>();
        services.AddSingleton<IArtworkCache>(sp => new ArtworkCache(sp.GetRequiredService<IProviderHttp>(),
            sp.GetRequiredService<IFileSystem>(), paths.CacheDirectory));
        services.AddSingleton<HttpClient>(sp => sp.GetRequiredService<IProviderHttpClientFactory>()
            .CreateClient(sp.GetRequiredService<ISettingsService>().Current.Metadata.Proxy));
        services.AddSingleton<ISteamLibraryReader, SteamLibraryReader>();
        services.AddSingleton<IExeScanner, ExeScanner>();
        services.AddSingleton<IGameLauncher, GameLauncher>();
        services.AddSingleton<IGameProcessTracker, ProcessSessionTracker>();
        services.AddSingleton<ISteamCoverProvider>(sp => new SteamCoverProvider(sp.GetRequiredService<HttpClient>(),
            sp.GetRequiredService<IFileSystem>(), paths.CacheDirectory, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<ICoverProvider>(sp => new SteamGridDbProvider(sp.GetRequiredService<HttpClient>(),
            () => sp.GetRequiredService<ISettingsService>().Current.Games.SteamGridDbKey, sp.GetRequiredService<TimeProvider>()));
    }

    private static void AddApplication(IServiceCollection services)
    {
        services.AddSingleton<IAppMessenger, AppMessenger>();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<IBackupService>(sp => sp.GetRequiredService<BackupService>());
        services.AddSingleton<IBackupStartup>(sp => sp.GetRequiredService<BackupService>());
        services.AddSingleton<ILibraryService, LibraryService>();
        services.AddSingleton<IHomeService, HomeService>();
        services.AddSingleton<ISearchService, SearchService>();
        services.AddSingleton<RecognitionAlgorithm>();
        services.AddSingleton<RecognitionService>();
        services.AddSingleton<IRecognitionService>(sp => sp.GetRequiredService<RecognitionService>());
        services.AddSingleton<IRecognitionPlanner>(sp => sp.GetRequiredService<RecognitionService>());
        services.AddSingleton<IRecognitionCandidateSearch>(sp => sp.GetRequiredService<RecognitionService>());
        services.AddSingleton<IScrapeService, ScrapeService>();
        services.AddSingleton<IPlaybackService, PlaybackService>();
        services.AddSingleton<IGameService, GameService>();
        services.AddSingleton<IScanService>(sp => new ScanService(sp.GetRequiredService<ILibraryRepository>(),
            sp.GetRequiredService<IFileSystem>(), sp.GetRequiredService<IMediaProbe>(),
            sp.GetRequiredService<IRecognitionPlanner>(), sp.GetRequiredService<IScanFileReader>(),
            sp.GetRequiredService<IScanUnitOfWork>(), sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<IAppMessenger>(), sp.GetRequiredService<IAppLogger>(), sp.GetRequiredService<TimeProvider>(),
            (IGameLibraryScanner)sp.GetRequiredService<IGameService>()));
        services.AddSingleton<AppLifecycle>(sp => new(sp.GetRequiredService<IAppLogger>(),
        [
            (ILifecycleParticipant)sp.GetRequiredService<IScanService>(),
            (ILifecycleParticipant)sp.GetRequiredService<IScrapeService>(),
            (ILifecycleParticipant)sp.GetRequiredService<IGameService>(),
            (ILifecycleParticipant)sp.GetRequiredService<IPlaybackService>()
        ]));
    }
}

internal sealed class SettingsHttpClientFactory(ISettingsService settings) : IProviderHttpClientFactory
{
    public HttpClient CreateClient(ProxySettings proxy) => new(new SocketsHttpHandler
    {
        Proxy = new SettingsWebProxy(settings),
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    private sealed class SettingsWebProxy(ISettingsService settings) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri GetProxy(Uri destination)
        {
            var proxy = settings.Current.Metadata.Proxy;
            return proxy.Enabled ? new Uri(proxy.Url, UriKind.Absolute) : destination;
        }

        public bool IsBypassed(Uri host) => !settings.Current.Metadata.Proxy.Enabled;
    }
}

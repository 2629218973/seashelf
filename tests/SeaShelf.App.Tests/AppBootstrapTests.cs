using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SeaShelf.App.Bootstrap;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Games.Abstractions;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;
using SeaShelf.Media.Abstractions;
using SeaShelf.Metadata.Abstractions;

namespace SeaShelf.App.Tests;

public sealed class AppBootstrapTests
{
    [Fact]
    public async Task MigratesAndResolvesRealServicesBeforeShowingWindowAndStartingBackground()
    {
        using var directories = new TestDirectories();
        var probe = new Probe();
        var backup = new StartupBackup(probe);
        await using var host = new AppBootstrap(directories, services =>
        {
            services.AddSingleton<INetworkProbe>(probe);
            services.AddSingleton<IBackupStartup>(backup);
        });
        await host.StartAsync(services =>
        {
            var paths = services.GetRequiredService<IAppPaths>();
            Assert.True(File.Exists(paths.SettingsPath));
            Assert.True(File.Exists(paths.DatabasePath));
            Assert.True(backup.Restored);
            Assert.False(probe.Started.Task.IsCompleted);
            Assert.False(backup.AutomaticStarted.Task.IsCompleted);

            var factory = services.GetRequiredService<IDbContextFactory<SeaShelfDbContext>>();
            using var first = factory.CreateDbContext();
            using var second = factory.CreateDbContext();
            Assert.NotSame(first, second);
            Assert.NotEmpty(first.Database.GetMigrations());
            Assert.Empty(first.Database.GetPendingMigrations());

            Assert.IsAssignableFrom<ILibraryService>(services.GetRequiredService<ILibraryService>());
            Assert.IsAssignableFrom<IHomeService>(services.GetRequiredService<IHomeService>());
            Assert.IsAssignableFrom<ISearchService>(services.GetRequiredService<ISearchService>());
            Assert.IsAssignableFrom<IRecognitionService>(services.GetRequiredService<IRecognitionService>());
            Assert.IsAssignableFrom<IScanService>(services.GetRequiredService<IScanService>());
            Assert.IsAssignableFrom<IScrapeService>(services.GetRequiredService<IScrapeService>());
            Assert.IsAssignableFrom<IPlaybackService>(services.GetRequiredService<IPlaybackService>());
            Assert.IsAssignableFrom<IGameService>(services.GetRequiredService<IGameService>());
            Assert.IsAssignableFrom<IBackupService>(services.GetRequiredService<IBackupService>());
            Assert.IsAssignableFrom<ISteamLibraryReader>(services.GetRequiredService<ISteamLibraryReader>());
            Assert.IsAssignableFrom<IMetadataProvider>(services.GetRequiredService<IMetadataProvider>());
            Assert.IsAssignableFrom<IThumbnailExtractor>(services.GetRequiredService<IThumbnailExtractor>());
            Assert.Same(services.GetRequiredService<IMediaEngine>().Video, services.GetRequiredService<IVideoSession>());
            Assert.Same(services.GetRequiredService<IMediaEngine>().Audio, services.GetRequiredService<IAudioSession>());
        });

        Assert.Equal(StartupStage.Ready, host.Stage);
        await Task.WhenAll(probe.Started.Task, backup.AutomaticStarted.Task)
            .WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync();
    }

    [Theory]
    [InlineData("restore")]
    [InlineData("migration")]
    [InlineData("window")]
    public async Task ReleasesConstructedServicesAndKeepsBackgroundStoppedOnStartupFailure(string failAt)
    {
        using var directories = new TestDirectories();
        var probe = new Probe();
        var backup = new StartupBackup(probe, paths =>
        {
            Assert.False(File.Exists(paths.DatabasePath));
            Assert.False(File.Exists(paths.SettingsPath));
            if (failAt == "restore")
                throw new IOException("test restore failure");
        });
        TestDatabase? database = null;
        await using var host = new AppBootstrap(directories, services =>
        {
            services.AddSingleton<INetworkProbe>(probe);
            services.AddSingleton<IBackupStartup>(sp =>
            {
                backup.Paths = sp.GetRequiredService<IAppPaths>();
                return backup;
            });
            services.AddSingleton<IDatabaseMaintenance>(sp =>
            {
                var maintenance = new DatabaseMaintenance(sp.GetRequiredService<IDbContextFactory<SeaShelfDbContext>>(),
                    sp.GetRequiredService<IDbWriteGate>(), sp.GetRequiredService<IAppPaths>().BackupsDirectory);
                database = new TestDatabase(maintenance, failAt == "migration");
                return database;
            });
        });

        var shown = false;
        await Assert.ThrowsAsync<IOException>(() => host.StartAsync(services =>
        {
            shown = true;
            Assert.NotNull(services.GetRequiredService<ISettingsService>().Current);
            throw new IOException("test window failure");
        }));

        Assert.Equal(failAt == "window", shown);
        if (failAt == "restore")
            Assert.Null(database);
        else
            Assert.True(Assert.IsType<TestDatabase>(database).Disposed);
        Assert.False(probe.Started.Task.IsCompleted);
        Assert.False(backup.AutomaticStarted.Task.IsCompleted);
    }

    private sealed class StartupBackup(Probe probe, Action<IAppPaths>? apply = null) : IBackupStartup
    {
        public IAppPaths? Paths { get; set; }
        public bool Restored { get; private set; }
        public TaskCompletionSource AutomaticStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ApplyPendingRestoreAsync(CancellationToken ct = default)
        {
            Assert.False(probe.Started.Task.IsCompleted);
            if (apply is not null)
                apply(Assert.IsAssignableFrom<IAppPaths>(Paths));
            Restored = true;
            return Task.CompletedTask;
        }

        public Task<BackupResult?> RunAutomaticBackupAsync(CancellationToken ct = default)
        {
            AutomaticStarted.TrySetResult();
            return Task.FromResult<BackupResult?>(null);
        }
    }

    private sealed class Probe : INetworkProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ProbeAsync(ProxySettings proxy, CancellationToken ct)
        {
            Started.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class TestDatabase(IDatabaseMaintenance maintenance, bool failMigration) : IDatabaseMaintenance, IDisposable
    {
        public bool Disposed { get; private set; }

        public Task InitializeAsync(CancellationToken ct = default)
        {
            if (failMigration)
                throw new IOException("test migration failure");

            return maintenance.InitializeAsync(ct);
        }

        public Task<DatabaseSnapshot> CreateSnapshotAsync(string destinationPath, CancellationToken ct = default) =>
            throw new InvalidOperationException("Unexpected snapshot during startup failure.");

        public void Dispose() => Disposed = true;
    }

    private sealed class TestDirectories : ISystemDirectories, IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("SeaShelf-Bootstrap-");
        public string LocalApplicationData => directory.FullName;
        public string InstallDirectory => AppContext.BaseDirectory;

        public void Dispose() => directory.Delete(recursive: true);
    }
}

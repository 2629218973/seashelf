using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SeaShelf.Application;
using SeaShelf.Application.Abstractions;
using SeaShelf.Data;
using SeaShelf.Data.Abstractions;
using SeaShelf.Domain;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.App.Bootstrap;

internal sealed class AppBootstrap(ISystemDirectories directories, Action<IServiceCollection>? configure = null)
    : IAsyncDisposable
{
    private readonly IFileSystem fileSystem = new PhysicalFileSystem();
    private readonly LogRedactor redactor = new();
    private readonly StartupLogger logger = new();
    private ServiceProvider? services;
    private AppLifecycle? lifecycle;
    private CancellationTokenSource? shutdown;
    private Task[] background = [];
    private IAppPaths? paths;

    public string? LogsDirectory => paths?.LogsDirectory;
    public StartupStage Stage { get; private set; }

    public async Task StartAsync(Action<IServiceProvider> showWindow, CancellationToken ct = default)
    {
        if (services is not null)
            throw new InvalidOperationException("SeaShelf 已启动。");

        try
        {
            Stage = StartupStage.Storage;
            paths = new AppPaths(directories, fileSystem);
            var registrations = ServiceRegistration.Create(paths, fileSystem, logger, redactor);
            configure?.Invoke(registrations);
            services = registrations.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            Stage = StartupStage.Restore;
            var backup = services.GetRequiredService<IBackupStartup>();
            await backup.ApplyPendingRestoreAsync(ct);
            Stage = StartupStage.Storage;
            paths.EnsureDirectories();
            logger.Configure(paths, new LoggingSettings(), redactor);
            Stage = StartupStage.Configuration;
            var settings = services.GetRequiredService<ISettingsService>();
            await settings.ReloadAsync(ct);
            if (settings.Current.Logging != new LoggingSettings())
                logger.Configure(paths, settings.Current.Logging, redactor);

            Stage = StartupStage.Database;
            await Task.Run(() => services.GetRequiredService<IDatabaseMaintenance>().InitializeAsync(ct), ct);

            Stage = StartupStage.Services;
            var scan = services.GetRequiredService<IScanService>();
            var scrape = (ScrapeService)services.GetRequiredService<IScrapeService>();
            var game = (GameService)services.GetRequiredService<IGameService>();
            var network = services.GetRequiredService<NetworkMonitor>();
            var libraries = services.GetRequiredService<ILibraryService>();
            lifecycle = services.GetRequiredService<AppLifecycle>();
            lifecycle.ObserveUnhandledExceptions();
            await Task.Run(() => game.RecoverSessionsAsync(ct), ct);

            Stage = StartupStage.Window;
            ct.ThrowIfCancellationRequested();
            showWindow(services);

            shutdown = new CancellationTokenSource();
            var token = shutdown.Token;
            scrape.Start();
            background =
            [
                StartBackgroundAsync(network.RunAsync, "网络检测", token),
                StartBackgroundAsync(async runToken =>
                {
                    if (settings.Current.Scan.AutoIncrementalOnStartup &&
                        (await libraries.GetLibrariesAsync(runToken).ConfigureAwait(false)).Any(library => library.Enabled))
                        await scan.ScanAsync(new ScanScope(), ct: runToken).ConfigureAwait(false);
                }, "启动增量扫描", token),
                StartBackgroundAsync(async runToken =>
                {
                    var result = await backup.RunAutomaticBackupAsync(runToken).ConfigureAwait(false);
                    if (result is { Success: false })
                        logger.Warn("自动备份失败，请查看日志");
                }, "自动备份", token)
            ];
            Stage = StartupStage.Ready;
            logger.Info("SeaShelf 启动完成");
        }
        catch (Exception ex)
        {
            if (paths is not null)
                TryOpenErrorLog(paths);
            logger.Error(ex, "SeaShelf 启动失败 {Stage}", Stage);
            try { await StopAsync(); }
            catch (Exception stopError) { logger.Error(stopError, "清理启动资源失败"); }
            throw;
        }
    }

    public void LogError(Exception exception, string source) =>
        logger.Error(exception, "捕获异常 {ExceptionSource}", source);

    public async Task RestoreAsync(string fileName)
    {
        var currentPaths = paths ?? throw new InvalidOperationException("数据目录不可用。");
        if (Path.GetExtension(fileName).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            var config = new ConfigStore(currentPaths, fileSystem, new DpapiSecretProtector(), logger, redactor);
            config.RestoreFrom(fileName);
            return;
        }

        using var gate = new DbWriteGate();
        var db = new DatabaseMaintenance(new SqliteDbContextFactory(currentPaths.DatabasePath), gate,
            currentPaths.BackupsDirectory, logger);
        var backup = new BackupService(db, currentPaths, fileSystem, TimeProvider.System, logger);
        var result = await backup.RestoreAsync(fileName);
        if (!result.IsSuccess)
            throw new IOException(result.Error ?? "备份无法恢复。");
    }

    public void ResetConfig()
    {
        var currentPaths = paths ?? throw new InvalidOperationException("配置目录不可用。");
        var config = new ConfigStore(currentPaths, fileSystem, new DpapiSecretProtector(), logger, redactor);
        config.Reset();
    }

    public async Task StopAsync()
    {
        var provider = services;
        if (provider is null)
            return;

        try
        {
            // Block new scan/playback work before disposing the shared engines and connection factories.
            if (shutdown is not null)
                await shutdown.CancelAsync().ConfigureAwait(false);
            if (lifecycle is not null)
                await lifecycle.StopAsync().ConfigureAwait(false);
            await Task.WhenAll(background).ConfigureAwait(false);
        }
        finally
        {
            try { await provider.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                logger.Error(ex, "释放应用服务失败");
                throw;
            }
            finally
            {
                services = null;
                lifecycle = null;
                shutdown?.Dispose();
                shutdown = null;
                background = [];
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync().ConfigureAwait(false); }
        finally { logger.Dispose(); }
    }

    private Task StartBackgroundAsync(Func<CancellationToken, Task> action, string name, CancellationToken ct) =>
        Task.Run(async () =>
        {
            try { await action(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { logger.Error(ex, "后台任务 {TaskName} 失败", name); }
        });

    private void TryOpenErrorLog(IAppPaths currentPaths)
    {
        if (logger.HasFile)
            return;

        try
        {
            fileSystem.CreateDirectory(currentPaths.LogsDirectory);
            logger.Configure(currentPaths, new LoggingSettings(), redactor);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("SeaShelf 日志目录不可用 ({0})", ex.GetType().Name);
        }
    }

    private sealed class StartupLogger : IAppLogger, IDisposable
    {
        private readonly object gate = new();
        private SerilogAppLogger? file;

        public bool HasFile
        {
            get { lock (gate) return file is not null; }
        }

        public void Configure(IAppPaths currentPaths, LoggingSettings settings, LogRedactor redactor)
        {
            var configured = SerilogAppLogger.CreateFileLogger(currentPaths, settings, redactor);
            lock (gate)
            {
                file?.Dispose();
                file = configured;
            }
        }

        public void Info(string template, params object?[] args)
        {
            lock (gate) file?.Info(template, args);
        }

        public void Warn(string template, params object?[] args)
        {
            lock (gate) file?.Warn(template, args);
        }

        public void Error(Exception ex, string template, params object?[] args)
        {
            lock (gate)
            {
                if (file is { } output)
                    output.Error(ex, template, args);
                else
                    Trace.TraceError("SeaShelf ({0})", ex.GetType().Name);
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                file?.Dispose();
                file = null;
            }
        }
    }
}

internal enum StartupStage
{
    Storage,
    Restore,
    Configuration,
    Database,
    Services,
    Window,
    Ready
}

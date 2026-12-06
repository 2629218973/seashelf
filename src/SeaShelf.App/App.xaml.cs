using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using SeaShelf.App.Bootstrap;
using SeaShelf.Infrastructure;
using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.App;

public partial class App : System.Windows.Application
{
    private ISingleInstance? instance;
    private AppBootstrap? bootstrap;
    private bool stopping;
    private bool readyToClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new SingleInstance(new NamedInstanceMutex(), new WindowsWindowActivator());
        try
        {
            if (!instance.TryAcquire())
            {
                try { instance.ActivateExistingWindow(); }
                catch (Exception ex)
                {
                    Trace.TraceWarning("SeaShelf 窗口激活失败 ({0})", ex.GetType().Name);
                }

                Shutdown();
                return;
            }

            var host = new AppBootstrap(new SystemDirectories());
            bootstrap = host;
            DispatcherUnhandledException += OnDispatcherException;
            while (true)
            {
                try
                {
                    await host.StartAsync(ShowMainWindow);
                    return;
                }
                catch
                {
                    if (MainWindow is { } failedWindow)
                    {
                        failedWindow.Closing -= OnMainWindowClosing;
                        failedWindow.Close();
                        MainWindow = null;
                    }

                    if (new StartupFailureWindow(host).ShowDialog() != true)
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            bootstrap?.LogError(ex, nameof(OnStartup));
            MessageBox.Show("无法打开海上书架。请查看应用日志。", "海上书架", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await ShutdownAsync(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherException;
        if (!stopping && bootstrap is { } host)
        {
            try { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex) { Trace.TraceError("SeaShelf 关闭失败 ({0})", ex.GetType().Name); }
        }

        instance?.Dispose();
        base.OnExit(e);
    }

    private void ShowMainWindow(IServiceProvider services)
    {
        var window = new MainWindow(services);
        window.Closing += OnMainWindowClosing;
        MainWindow = window;
        window.Show();
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (readyToClose)
            return;

        e.Cancel = true;
        if (stopping)
            return;

        // Leave the Closing event before WPF is asked to close the window again.
        await Dispatcher.Yield(DispatcherPriority.Normal);
        await ShutdownAsync();
    }

    private async void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        bootstrap?.LogError(e.Exception, nameof(DispatcherUnhandledException));
        if (stopping)
            return;

        MessageBox.Show("海上书架遇到异常，将保存当前播放进度并退出。请查看应用日志。", "海上书架",
            MessageBoxButton.OK, MessageBoxImage.Error);
        await ShutdownAsync(1);
    }

    private async Task ShutdownAsync(int exitCode = 0)
    {
        if (stopping)
            return;

        stopping = true;
        try
        {
            if (MainWindow is { } window)
                window.IsEnabled = false;
            if (bootstrap is { } host)
                await host.DisposeAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceError("SeaShelf 关闭失败 ({0})", ex.GetType().Name);
            exitCode = 1;
        }
        finally
        {
            readyToClose = true;
            Shutdown(exitCode);
        }
    }
}

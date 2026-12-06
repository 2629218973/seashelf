using SeaShelf.Infrastructure.Abstractions;

namespace SeaShelf.Infrastructure;

public sealed class AppLifecycle : IDisposable
{
    private readonly IAppLogger logger;
    private readonly ILifecycleParticipant[] participants;
    private readonly SemaphoreSlim stopGate = new(1, 1);
    private int nextParticipant;
    private bool observing;

    public AppLifecycle(IAppLogger logger, IEnumerable<ILifecycleParticipant> participants)
    {
        this.logger = logger;
        this.participants = participants.ToArray();
    }

    public bool TryStart(ISingleInstance singleInstance)
    {
        if (singleInstance.TryAcquire())
        {
            return true;
        }

        try
        {
            singleInstance.ActivateExistingWindow();
        }
        catch (Exception ex)
        {
            logger.Error(ex, "激活已运行的 SeaShelf 窗口失败");
        }

        return false;
    }

    public void ObserveUnhandledExceptions()
    {
        if (observing)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        observing = true;
    }

    public void RecordUnhandledException(Exception exception, string source) =>
        logger.Error(exception, "捕获未处理的异常 {ExceptionSource}", source);

    public async Task StopAsync(CancellationToken ct = default)
    {
        await stopGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (nextParticipant < participants.Length)
            {
                ct.ThrowIfCancellationRequested();
                var participant = participants[nextParticipant];
                try
                {
                    await participant.StopAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.Error(ex, "停止参与者 {Participant} 失败", participant.GetType().Name);
                }

                nextParticipant++;
            }
        }
        finally
        {
            stopGate.Release();
        }
    }

    public void Dispose()
    {
        if (observing)
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            observing = false;
        }

        stopGate.Dispose();
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            RecordUnhandledException(exception, nameof(AppDomain.UnhandledException));
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        RecordUnhandledException(e.Exception, nameof(TaskScheduler.UnobservedTaskException));
        e.SetObserved();
    }
}

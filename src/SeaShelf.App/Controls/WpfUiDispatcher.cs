using System.Windows;
using System.Windows.Threading;
using SeaShelf.Application.Abstractions;

namespace SeaShelf.App.Controls;

public sealed class WpfUiDispatcher : IUiDispatcher
{
    private readonly Dispatcher dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    public Task InvokeAsync(Action action, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);
        if (!dispatcher.CheckAccess())
            return dispatcher.InvokeAsync(action, DispatcherPriority.DataBind, ct).Task;

        action();
        return Task.CompletedTask;
    }
}

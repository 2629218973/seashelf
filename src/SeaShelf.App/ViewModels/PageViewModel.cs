using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SeaShelf.Application.Abstractions;
using SeaShelf.Domain;

namespace SeaShelf.App.ViewModels;

public interface IPageViewModel
{
    Task ActivateAsync(object? parameter);
    void Deactivate();
}

public abstract class PageViewModel : IPageViewModel, INotifyPropertyChanged
{
    private string? error;
    private bool isLoading;
    private CancellationTokenSource? request;

    public string? Error { get => error; protected set => Set(ref error, value); }
    public bool IsLoading { get => isLoading; protected set => Set(ref isLoading, value); }
    protected bool IsActive { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public Task ActivateAsync(object? parameter)
    {
        IsActive = true;
        return OnActivateAsync(parameter);
    }

    public virtual void Deactivate()
    {
        IsActive = false;
        request?.Cancel();
        IsLoading = false;
    }

    protected abstract Task OnActivateAsync(object? parameter);

    protected async Task LoadAsync(Func<CancellationToken, Task> load)
    {
        request?.Cancel();
        using var current = new CancellationTokenSource();
        request = current;
        IsLoading = true;
        Error = null;
        try
        {
            await load(current.Token);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (!current.IsCancellationRequested)
        {
            Error = ex.Message;
        }
        catch (Exception) when (current.IsCancellationRequested)
        {
        }
        finally
        {
            if (request == current)
            {
                request = null;
                IsLoading = false;
            }
        }
    }

    protected async Task RunAsync(Func<Task> action)
    {
        Error = null;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Changed(property);
        return true;
    }

    protected void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    protected static ICommand Command<T>(Func<T, Task> execute) => new PageCommand<T>(execute);

    protected static ICommand Command(Func<Task> execute) => new PageCommand<object?>(_ => execute());

    protected static ICommand Command(Action execute) => Command(() =>
    {
        execute();
        return Task.CompletedTask;
    });

    protected static string LibraryLabel(LibraryType type) => type switch
    {
        LibraryType.Video => "影视",
        LibraryType.Music => "音乐",
        LibraryType.Game => "游戏",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    protected static int ParseSeasonNumber(string text)
    {
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
                out var number) && number is >= 0 and <= 999)
            return number;
        throw new ArgumentException("请输入 0 至 999 的季号。0 表示特别篇。");
    }

    protected static void OnUi(IUiDispatcher dispatcher, Func<Task> callback) =>
        _ = dispatcher.InvokeAsync(() => _ = callback());

    private sealed class PageCommand<T>(Func<T, Task> execute) : ICommand
    {
        private bool running;

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => !running && (parameter is T || (parameter == null && default(T) == null));

        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter))
                return;
            running = true;
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                await execute((T)parameter!);
            }
            finally
            {
                running = false;
                CanExecuteChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}

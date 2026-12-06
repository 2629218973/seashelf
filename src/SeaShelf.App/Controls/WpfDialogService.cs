using System.Windows;
using Microsoft.Win32;
using SeaShelf.Application.Abstractions;

namespace SeaShelf.App.Controls;

public sealed class WpfDialogService : IDialogService
{
    public Task<bool> ConfirmAsync(string title, string message) => OnUiAsync(() =>
        ShowDialog(title, message, true));

    public Task ShowErrorAsync(string title, string message) => OnUiAsync(() =>
        ShowDialog(title, message, false));

    public Task<string?> PickFileAsync(string filter) => OnUiAsync(() =>
    {
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        return ShowFileDialog(dialog) ? dialog.FileName : null;
    });

    public Task<string?> PickFolderAsync() => OnUiAsync(() =>
    {
        var dialog = new OpenFolderDialog { Multiselect = false, Title = "选择文件夹" };
        return ShowFileDialog(dialog) ? dialog.FolderName : null;
    });

    private static Window? ActiveWindow =>
        System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
        ?? System.Windows.Application.Current?.MainWindow;

    private static bool ShowDialog(string title, string message, bool confirmation)
    {
        var dialog = new MessageDialog(title, message, confirmation);
        if (ActiveWindow is { IsVisible: true } owner)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() is true;
    }

    private static bool ShowFileDialog(CommonDialog dialog) => ActiveWindow is { IsVisible: true } owner
        ? dialog.ShowDialog(owner) is true
        : dialog.ShowDialog() is true;

    private static Task<T> OnUiAsync<T>(Func<T> action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        return dispatcher is null || dispatcher.CheckAccess() ? Task.FromResult(action()) : dispatcher.InvokeAsync(action).Task;
    }
}

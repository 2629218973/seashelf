using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace SeaShelf.App.Player;

public partial class VideoPlayerView : UserControl
{
    private readonly DispatcherTimer mouseTimer;
    private ScreenPoint? previousCursor;

    public VideoPlayerView()
    {
        InitializeComponent();
        mouseTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Input,
            (_, _) => CheckPointer(), Dispatcher);
        mouseTimer.Stop();
        Surface.WindowHandleChanged += (_, _) => WindowHandleChanged?.Invoke(this, EventArgs.Empty);
        Loaded += (_, _) => UpdateTimer();
        Unloaded += (_, _) => mouseTimer.Stop();
        IsVisibleChanged += (_, _) => UpdateTimer();
        PreviewMouseMove += (_, _) => Model?.ShowControls();
        PreviewKeyDown += (_, _) => Model?.ShowControls();
    }

    private VideoPlayerViewModel? Model => DataContext as VideoPlayerViewModel;
    public nint WindowHandle => Surface.WindowHandle;
    public event EventHandler? WindowHandleChanged;

    private void UpdateTimer()
    {
        if (IsLoaded && IsVisible)
        {
            previousCursor = null;
            mouseTimer.Start();
        }
        else
        {
            mouseTimer.Stop();
        }
    }

    private void CheckPointer()
    {
        // VLC child HWNDs can receive pointer motion before WPF sees any input.
        if (!GetCursorPos(out var cursor))
            return;

        var changed = previousCursor != cursor;
        previousCursor = cursor;
        if (!changed && !PositionSlider.IsEditing && !VolumeSlider.IsEditing)
            return;

        var local = PointFromScreen(new Point(cursor.X, cursor.Y));
        if (new Rect(RenderSize).Contains(local) || PositionSlider.IsEditing || VolumeSlider.IsEditing)
            Model?.ShowControls();
    }

    private async void PositionCommitted(object? sender, double value)
    {
        if (Model is { } model)
            await model.SeekAsync(value);
    }

    private async void VolumeCommitted(object? sender, double value)
    {
        if (Model is { } model)
            await model.ChangeVolumeAsync(value);
    }

    private async void RateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Model is { } model && ((ComboBox)sender).SelectedItem is double value && value != model.Rate)
            await model.ChangeRateAsync(value);
    }

    private void TrackPopupOpened(object? sender, EventArgs e) =>
        TrackPopup.Child.PreviewKeyDown += HandlePopupKeys;

    private void TrackPopupClosed(object? sender, EventArgs e)
    {
        TrackPopup.Child.PreviewKeyDown -= HandlePopupKeys;
        if (Model?.HasTrackMenu is true)
            Model.CloseMenu();
    }

    private void HandlePopupKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Model?.CloseMenu();
            Focus();
            e.Handled = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ScreenPoint(int X, int Y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ScreenPoint point);
}

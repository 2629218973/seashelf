using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SeaShelf.App.Player;

namespace SeaShelf.App.Shell;

public partial class ShellView : UserControl
{
    private readonly KeyBinding searchShortcut = new() { Key = Key.K, Modifiers = ModifierKeys.Control };
    private ShellViewModel? model;
    private ResourceDictionary? palette;
    private WindowPresentation? presentation;

    public ShellView()
    {
        InitializeComponent();
        InputBindings.Add(searchShortcut);
        DataContextChanged += ReplaceModel;
        PreviewKeyDown += HandleKeys;
        PlayerVideo.WindowHandleChanged += (_, _) => VideoWindowHandleChanged?.Invoke(this, EventArgs.Empty);
    }

    public nint VideoWindowHandle => PlayerVideo.WindowHandle;
    public event EventHandler? VideoWindowHandleChanged;

    private void ReplaceModel(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (model is not null)
        {
            model.PropertyChanged -= ShellChanged;
            model.SearchFocusRequested -= FocusSearch;
            model.Video.PropertyChanged -= VideoChanged;
        }
        model = e.NewValue as ShellViewModel;
        searchShortcut.Command = model?.RequestSearchFocusCommand;
        if (model is not null)
        {
            model.PropertyChanged += ShellChanged;
            model.SearchFocusRequested += FocusSearch;
            model.Video.PropertyChanged += VideoChanged;
        }
        ApplyTheme();
    }

    private void ShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Theme))
            ApplyTheme();
    }

    private void ApplyTheme()
    {
        var dictionaries = Resources.MergedDictionaries;
        if (palette is not null)
        {
            dictionaries.Remove(palette);
            palette = null;
        }

        if (string.Equals(model?.Theme, "light", StringComparison.OrdinalIgnoreCase))
        {
            palette = new ResourceDictionary { Source = new Uri("/SeaShelf;component/Themes/Light.xaml", UriKind.Relative) };
            dictionaries.Add(palette);
        }
    }

    private void FocusSearch(object? sender, EventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void VideoChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (model is null)
            return;

        if (e.PropertyName == nameof(VideoPlayerViewModel.IsFullScreen))
            SetWindowFullScreen(model.Video.IsFullScreen);
        else if (e.PropertyName == nameof(VideoPlayerViewModel.HasMedia) && model.Video.HasMedia && !PlayerVideo.IsKeyboardFocusWithin)
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (PlayerVideo.IsVisible)
                    PlayerVideo.Focus();
            }, DispatcherPriority.Input);
    }

    private void SetWindowFullScreen(bool fullScreen)
    {
        if (Window.GetWindow(this) is not { } window)
            return;

        if (fullScreen && presentation is null)
        {
            presentation = new WindowPresentation(window.WindowStyle, window.ResizeMode, window.WindowState);
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.None;
            window.ResizeMode = ResizeMode.NoResize;
            window.WindowState = WindowState.Maximized;
        }
        else if (!fullScreen && presentation is { } previous)
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = previous.Style;
            window.ResizeMode = previous.Resize;
            window.WindowState = previous.State;
            presentation = null;
        }
    }

    private async void HandleKeys(object sender, KeyEventArgs e)
    {
        if (model is null)
            return;

        if (!model.Video.HasMedia || Keyboard.Modifiers != ModifierKeys.None
            || (!model.Video.IsFullScreen && !PlayerVideo.IsKeyboardFocusWithin))
            return;

        model.Video.ShowControls();
        if (e.OriginalSource is TextBoxBase or Slider or ComboBox
            || (e.OriginalSource is ButtonBase && e.Key == Key.Space))
            return;

        var shortcut = e.Key switch
        {
            Key.Space => PlayerShortcut.PlayPause,
            Key.Left => PlayerShortcut.SeekBackward,
            Key.Right => PlayerShortcut.SeekForward,
            Key.F => PlayerShortcut.FullScreen,
            Key.S => PlayerShortcut.Subtitle,
            Key.A => PlayerShortcut.Audio,
            Key.Escape => PlayerShortcut.Escape,
            _ => (PlayerShortcut?)null
        };
        if (shortcut is { } value)
        {
            e.Handled = true;
            if (!e.IsRepeat || value is PlayerShortcut.SeekBackward or PlayerShortcut.SeekForward)
                await model.Video.HandleShortcutAsync(value);
        }
    }

    private sealed record WindowPresentation(WindowStyle Style, ResizeMode Resize, WindowState State);
}

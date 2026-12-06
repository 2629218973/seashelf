using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using SeaShelf.App.Controls;
using SeaShelf.App.Shell;

namespace SeaShelf.App.Tests;

public sealed class ShellControlsTests
{
    [Fact]
    public async Task ShellBindsCtrlKAndPosterHandlesFocusAndRecyclesVisibleContainers()
    {
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                VerifyControls();
                complete.SetResult();
            }
            catch (Exception error)
            {
                complete.SetException(error);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void VerifyControls()
    {
        var app = new App();
        app.InitializeComponent();
        using var fixture = new ShellFixture();
        var shell = new ShellView { DataContext = fixture.Shell };
        var requestCount = 0;
        fixture.Shell.SearchFocusRequested += (_, _) => requestCount++;
        var gesture = Assert.Single(shell.InputBindings.OfType<KeyBinding>());
        Assert.Equal(Key.K, gesture.Key);
        Assert.Equal(ModifierKeys.Control, gesture.Modifiers);
        gesture.Command.Execute(null);
        Assert.Equal(1, requestCount);

        var activation = new RelayCommand(() => { });
        var poster = new PosterCard { Title = "可打开的海报", Command = activation, Width = 92 };
        var items = new ObservableCollection<int>(Enumerable.Range(0, 1000));
        var list = new ListBox { ItemsSource = items, Width = 320, Height = 205 };
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        var factory = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
        factory.SetValue(VirtualizingWrapPanel.ItemWidthProperty, 100d);
        factory.SetValue(VirtualizingWrapPanel.ItemHeightProperty, 100d);
        list.ItemsPanel = new ItemsPanelTemplate(factory);
        var layout = new StackPanel();
        layout.Children.Add(poster);
        layout.Children.Add(list);
        var window = new Window
        {
            Content = layout,
            Width = 480,
            Height = 460,
            Opacity = 0,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None
        };
        try
        {
            window.Show();
            layout.UpdateLayout();
            var primary = Assert.IsType<Button>(poster.Template.FindName("Open", poster));
            Assert.Same(activation, primary.Command);
            Assert.True(primary.Focusable);
            var artwork = Assert.IsType<ArtworkView>(poster.Template.FindName("Cover", poster));
            Assert.Null(artwork.ImageSource);
            Assert.Equal(Visibility.Visible, Assert.IsType<System.Windows.Shapes.Path>(
                artwork.Template.FindName("Placeholder", artwork)).Visibility);

            var wrap = Assert.IsType<VirtualizingWrapPanel>(Find<VirtualizingWrapPanel>(list));
            Assert.InRange(VisualTreeHelper.GetChildrenCount(wrap), 3, 9);
            var oldChildren = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(wrap))
                .Select(index => VisualTreeHelper.GetChild(wrap, index)).ToHashSet();
            Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(0));
            Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(300));

            ((IScrollInfo)wrap).SetVerticalOffset(10_000);
            list.UpdateLayout();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                System.Windows.Threading.DispatcherPriority.Render, () => { });
            Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(0));
            var visibleIndex = Enumerable.Range(1, items.Count - 1)
                .First(index => list.ItemContainerGenerator.ContainerFromIndex(index) is not null);
            Assert.True(visibleIndex >= 100);
            Assert.Contains(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(wrap))
                .Select(index => VisualTreeHelper.GetChild(wrap, index)), oldChildren.Contains);
            items.RemoveAt(visibleIndex);
            items[visibleIndex] = -1;
            layout.UpdateLayout();
            Assert.Equal(-1, Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(visibleIndex)).Content);
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
    }

    private static T? Find<T>(DependencyObject visual) where T : DependencyObject
    {
        if (visual is T match)
            return match;

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            if (Find<T>(VisualTreeHelper.GetChild(visual, index)) is { } child)
                return child;
        }
        return null;
    }
}

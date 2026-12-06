using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace SeaShelf.App.Player;

public partial class LyricsView : UserControl
{
    public LyricsView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => QueueCenterCurrentLine();
    }

    private void CenterCurrentLine(object sender, SelectionChangedEventArgs e) => QueueCenterCurrentLine();

    private void QueueCenterCurrentLine()
    {
        if (IsVisible && Lines.SelectedItem is not null)
            _ = Dispatcher.InvokeAsync(ScrollToCurrentLine, DispatcherPriority.Loaded);
    }

    private void ScrollToCurrentLine()
    {
        if (!IsVisible || Lines.SelectedItem is not { } current)
            return;

        Lines.ScrollIntoView(current);
        Lines.UpdateLayout();
        if (Lines.ItemContainerGenerator.ContainerFromIndex(Lines.SelectedIndex) is not FrameworkElement row)
            return;

        DependencyObject? parent = VisualTreeHelper.GetParent(row);
        while (parent is not null && parent is not ScrollViewer)
            parent = VisualTreeHelper.GetParent(parent);
        if (parent is ScrollViewer scroll)
        {
            var y = row.TranslatePoint(new Point(), scroll).Y;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + y - (scroll.ViewportHeight - row.ActualHeight) / 2);
        }
    }
}

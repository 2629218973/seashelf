using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using SeaShelf.App.Controls;
using SeaShelf.Domain;
using ButtonControl = System.Windows.Controls.Button;

namespace SeaShelf.App.Pages;

internal static class PageLayout
{
    private static readonly BooleanToVisibilityConverter VisibilityConverter = new();

    public static TextBlock Heading(string text, double size = 28) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = FontWeights.SemiBold,
        Margin = new(0, 0, 0, 12)
    };

    public static TextBlock Text(string text, bool muted = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 4) };
        if (muted)
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedForegroundBrush");
        return label;
    }

    public static TextBlock BoundText(string path, string? format = null)
    {
        var label = Text("");
        label.SetBinding(TextBlock.TextProperty, new Binding(path) { StringFormat = format });
        return label;
    }

    public static TextBlock BoundHeading(string path)
    {
        var title = Heading("");
        title.SetBinding(TextBlock.TextProperty, path);
        return title;
    }

    public static ButtonControl Button(string text, string command)
    {
        var button = new ButtonControl { Content = text, Margin = new(0, 4, 8, 4), HorizontalAlignment = HorizontalAlignment.Left };
        button.SetBinding(ButtonControl.CommandProperty, command);
        return button;
    }

    public static ButtonControl BoundButton(string textPath, string command)
    {
        var button = Button("", command);
        button.SetBinding(ContentControl.ContentProperty, textPath);
        return button;
    }

    public static TextBox Input(string path, string name, double minWidth = 180)
    {
        var box = new TextBox { MinWidth = minWidth, Margin = new(0, 4, 8, 4) };
        box.SetValue(AutomationProperties.NameProperty, name);
        box.SetBinding(TextBox.TextProperty, new Binding(path) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        return box;
    }

    public static CheckBox Check(string label, string path)
    {
        var box = new CheckBox { Content = label, Margin = new(0, 6, 12, 6), VerticalContentAlignment = VerticalAlignment.Center };
        box.SetBinding(ToggleButton.IsCheckedProperty, new Binding(path) { Mode = BindingMode.TwoWay });
        box.SetResourceReference(Control.ForegroundProperty, "ForegroundBrush");
        return box;
    }

    public static ComboBox Choice(string items, string selected, string display, string name)
    {
        var combo = new ComboBox { MinWidth = 110, DisplayMemberPath = display, Margin = new(0, 4, 8, 4), Padding = new(7, 4, 10, 4) };
        combo.SetValue(AutomationProperties.NameProperty, name);
        combo.SetBinding(ItemsControl.ItemsSourceProperty, items);
        combo.SetBinding(Selector.SelectedItemProperty, new Binding(selected) { Mode = BindingMode.TwoWay });
        return combo;
    }

    public static ComboBox SeasonNumberChoice()
    {
        var combo = new ComboBox
        {
            IsEditable = true,
            IsTextSearchEnabled = false,
            MinWidth = 96,
            Margin = new Thickness(0, 4, 8, 4),
            ItemsSource = Enumerable.Range(0, 11).Select(number => number.ToString(CultureInfo.InvariantCulture)).ToArray()
        };
        combo.SetValue(AutomationProperties.NameProperty, "季号（0 表示特别篇）");
        combo.SetBinding(ComboBox.TextProperty, new Binding("SeasonNumber")
        {
            Mode = BindingMode.TwoWay,
            UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        return combo;
    }

    public static ComboBox LocalSeasonChoice(string items, string selected, string name)
    {
        var combo = Choice(items, selected, "", name);
        var label = TemplateLabel("Number");
        label.SetBinding(TextBlock.TextProperty, new Binding("Number")
        {
            Converter = new PageValueConverter(value => value switch
            {
                0 => "特别篇",
                int number => $"第 {number} 季",
                _ => "季号未知"
            })
        });
        combo.ItemTemplate = new DataTemplate { VisualTree = label };
        return combo;
    }

    public static WrapPanel Toolbar(params UIElement[] controls)
    {
        var row = new WrapPanel { Margin = new(0, 0, 0, 12) };
        foreach (var control in controls)
            row.Children.Add(control);
        return row;
    }

    public static StackPanel Stack(params UIElement[] controls)
    {
        var stack = new StackPanel();
        foreach (var control in controls)
            stack.Children.Add(control);
        return stack;
    }

    public static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    public static Border Frame(UIElement content)
    {
        var frame = new Border { Padding = new(24, 18, 22, 16), Child = content };
        frame.SetResourceReference(Border.BackgroundProperty, "PageBackgroundBrush");
        TextElementSettings(frame);
        return frame;
    }

    public static Border Surface(UIElement content)
    {
        var box = new Border { Padding = new(14), Margin = new(0, 3, 0, 12), CornerRadius = new(9), Child = content };
        box.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        return box;
    }

    public static void VisibleWhen(FrameworkElement element, string path) => element.SetBinding(UIElement.VisibilityProperty,
        new Binding(path) { Converter = VisibilityConverter });

    public static void EnabledWhen(FrameworkElement element, string path) => element.SetBinding(UIElement.IsEnabledProperty, path);

    public static TextBlock Loading(string path = "IsLoading", string text = "正在加载…")
    {
        var label = Text(text, true);
        VisibleWhen(label, path);
        return label;
    }

    public static TextBlock Error()
    {
        var message = BoundText("Error");
        message.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        return message;
    }

    public static TextBlock Empty(string text)
    {
        var label = Text(text, true);
        var visibility = new MultiBinding { Converter = PageValueConverter.Empty };
        visibility.Bindings.Add(new Binding("IsEmpty"));
        visibility.Bindings.Add(new Binding("IsLoading"));
        visibility.Bindings.Add(new Binding("Error"));
        label.SetBinding(UIElement.VisibilityProperty, visibility);
        return label;
    }

    public static ArtworkView Artwork(string path, double width, double ratio)
    {
        var art = new ArtworkView { Width = width, AspectRatio = ratio, VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
        art.SetBinding(ArtworkView.PathProperty, path);
        return art;
    }

    public static DockPanel Hero(ArtworkView artwork, UIElement content)
    {
        artwork.Margin = new(0, 0, 20, 12);
        DockPanel.SetDock(artwork, Dock.Left);
        return new DockPanel { Children = { artwork, content } };
    }

    public static ListBox Wall(string items, DataTemplate template, double width, double height)
    {
        var panel = new FrameworkElementFactory(typeof(VirtualizingWrapPanel));
        panel.SetValue(VirtualizingWrapPanel.ItemWidthProperty, width);
        panel.SetValue(VirtualizingWrapPanel.ItemHeightProperty, height);
        var list = List(items, template);
        list.ItemsPanel = new ItemsPanelTemplate(panel);
        return list;
    }

    public static ListBox List(string items, DataTemplate template)
    {
        var container = new Style(typeof(ListBoxItem));
        container.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        container.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        var list = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new(0),
            Padding = new(0),
            ItemTemplate = template,
            ItemContainerStyle = container
        };
        list.SetResourceReference(Control.ForegroundProperty, "ForegroundBrush");
        list.SetBinding(ItemsControl.ItemsSourceProperty, items);
        ScrollViewer.SetCanContentScroll(list, true);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        return list;
    }

    public static ItemsControl Strip(string items, DataTemplate template)
    {
        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        var strip = new ItemsControl { ItemTemplate = template, ItemsPanel = new ItemsPanelTemplate(panel) };
        strip.SetBinding(ItemsControl.ItemsSourceProperty, items);
        return strip;
    }

    public static ScrollViewer HorizontalStrip(string items, DataTemplate template) => new()
    {
        Content = Strip(items, template),
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Margin = new(0, 0, 0, 17)
    };

    public static DataTemplate Poster(string title, string artwork, string command, double width, double ratio,
        string? subtitle = null, string? missing = null, string? progress = null)
    {
        var factory = new FrameworkElementFactory(typeof(PosterCard));
        factory.SetValue(FrameworkElement.WidthProperty, width - 12);
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 12, 6));
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Top);
        factory.SetValue(PosterCard.ImageAspectRatioProperty, ratio);
        factory.SetBinding(PosterCard.TitleProperty, new Binding(title));
        factory.SetBinding(PosterCard.ImagePathProperty, new Binding(artwork));
        factory.SetBinding(PosterCard.CommandProperty, PageBinding(command));
        factory.SetBinding(PosterCard.CommandParameterProperty, new Binding());
        if (subtitle != null)
            factory.SetBinding(PosterCard.SubtitleProperty, new Binding(subtitle));
        if (missing != null)
            factory.SetBinding(UIElement.OpacityProperty, new Binding(missing) { Converter = PageValueConverter.MissingOpacity });
        if (progress != null)
            factory.SetBinding(PosterCard.ProgressProperty, new Binding(progress));
        return new DataTemplate { VisualTree = factory };
    }

    public static Binding PageBinding(string command) => new($"DataContext.{command}")
    {
        RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(UserControl), 1)
    };

    public static FrameworkElementFactory TemplateLabel(string path, string? format = null, bool wrap = false)
    {
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(path) { StringFormat = format });
        label.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        if (wrap)
            label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        return label;
    }

    public static FrameworkElementFactory TemplateButton(string content, string command)
    {
        var button = new FrameworkElementFactory(typeof(ButtonControl));
        button.SetValue(ContentControl.ContentProperty, content);
        button.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 3, 8, 3));
        button.SetBinding(ButtonControl.CommandProperty, PageBinding(command));
        button.SetBinding(ButtonControl.CommandParameterProperty, new Binding());
        return button;
    }

    public static DataTemplate Row(params FrameworkElementFactory[] contents)
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(5, 5, 5, 5));
        foreach (var child in contents)
            row.AppendChild(child);
        return new DataTemplate { VisualTree = row };
    }

    public static void TextElementSettings(DependencyObject target) =>
        ((FrameworkElement)target).SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "ForegroundBrush");
}

internal sealed class PageValueConverter(Func<object?, object> convert) : IValueConverter, IMultiValueConverter
{
    public static PageValueConverter MissingOpacity { get; } = new(value => value is true ? 0.42 : 1.0);
    public static PageValueConverter NotMissing { get; } = new(value => value is not true);
    public static PageValueConverter Empty { get; } = new(value => value is object[] values && values[0] is true &&
        values[1] is false && string.IsNullOrEmpty(values[2] as string) ? Visibility.Visible : Visibility.Collapsed);
    public static PageValueConverter InverseBoolean { get; } = new(value => value is false);
    public static PageValueConverter ItemTypeLabel { get; } = new(value => value switch
    {
        ItemType.Movie => "电影",
        ItemType.Series => "剧集",
        ItemType.Episode => "单集",
        ItemType.Album => "专辑",
        ItemType.Track => "曲目",
        ItemType.Game => "游戏",
        _ => ""
    });
    public static PageValueConverter LibraryTypeLabel { get; } = new(value => value switch
    {
        LibraryType.Video => "影视",
        LibraryType.Music => "音乐",
        LibraryType.Game => "游戏",
        _ => ""
    });

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => convert(value);
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) => convert(values);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        targetTypes.Select(_ => Binding.DoNothing).ToArray();
}

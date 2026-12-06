using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class HomeView : UserControl
{
    public HomeView()
    {
        var start = Surface(Stack(Heading("添加媒体库", 20), Text("选择影视、音乐或游戏目录，开始建立本地媒体库。", true),
            Button("选择媒体目录", "AddLibraries")));
        VisibleWhen(start, "IsEmpty");

        var category = TemplateButton("", "OpenCategory");
        category.SetValue(FrameworkElement.MinWidthProperty, 132d);
        category.SetValue(Control.PaddingProperty, new Thickness(18, 13, 18, 13));
        var label = new MultiBinding { StringFormat = "{}{0}   {1}" };
        label.Bindings.Add(new Binding("Name"));
        label.Bindings.Add(new Binding("Count"));
        category.SetBinding(ContentControl.ContentProperty, label);
        var categories = HorizontalStrip("Categories", new DataTemplate { VisualTree = category });

        Content = Frame(Scroll(Stack(Heading("首页"), Loading(), Error(), start, categories,
            Section("继续观看", "ContinueWatching", Poster("Title", "Entry.Item.PosterPath", "Continue", 198, 16d / 9,
                "Subtitle", "Entry.Item.IsMissing", "Progress")),
            Section("最近播放的音乐", "Dashboard.RecentMusic", Poster("Title", "PosterPath", "OpenItem", 138, 1, "Year", "IsMissing")),
            Section("最近游玩的游戏", "Dashboard.RecentGames", Poster("Title", "CoverPath", "OpenGame", 138, 2d / 3, "Source")),
            Section("最近入库", "Dashboard.RecentlyAdded", Poster("Title", "PosterPath", "OpenItem", 138, 2d / 3, "Year", "IsMissing")))));
    }

    private static StackPanel Section(string title, string items, DataTemplate template)
    {
        var block = Stack(Heading(title, 19), HorizontalStrip(items, template));
        var style = new Style(typeof(StackPanel));
        style.Setters.Add(new Setter(VisibilityProperty, Visibility.Visible));
        var empty = new DataTrigger { Binding = new Binding($"{items}.Count"), Value = 0 };
        empty.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        var loading = new DataTrigger { Binding = new Binding(items) { FallbackValue = null }, Value = null };
        loading.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        style.Triggers.Add(empty);
        style.Triggers.Add(loading);
        block.Style = style;
        return block;
    }
}

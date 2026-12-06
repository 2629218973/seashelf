using System.Windows;
using System.Windows.Controls;
using SeaShelf.App.ViewModels;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class VideoView : UserControl
{
    public VideoView()
    {
        var toolbar = Toolbar(Input("Keyword", "搜索影视"), Choice("Filters", "SelectedFilter", "Label", "影视类型"),
            Choice("SortOptions", "SelectedSort", "Label", "影视排序"), Button("待识别", "OpenPending"), Button("刷新", "Refresh"));
        var card = Poster("Title", "PosterPath", "OpenItem", 154, 2d / 3, "Year", "IsMissing");
        Content = BrowseLayout.Create("影视库", "没有符合条件的影视。", toolbar, Wall("Items", card, 154, 268));
    }
}

public sealed class MusicView : UserControl
{
    public MusicView()
    {
        var toolbar = Toolbar(Input("Keyword", "搜索专辑或歌手"), Choice("SortOptions", "SelectedSort", "Label", "音乐排序"),
            Button("刷新", "Refresh"));
        var card = Poster("Title", "PosterPath", "OpenItem", 164, 1, "Year", "IsMissing");
        Content = BrowseLayout.Create("音乐库", "没有符合条件的专辑或曲目。", toolbar, Wall("Items", card, 164, 207));
    }
}

public sealed class GameView : UserControl
{
    public GameView()
    {
        var toolbar = Toolbar(Input("Keyword", "搜索游戏"), Check("按名称排序", "SortByName"),
            Button("导入 Steam", "Import"), Button("添加独立游戏", "ToggleWizard"), Button("刷新", "Refresh"));
        var candidates = new ItemsControl
        {
            ItemTemplate = Row(TemplateLabel("Directory"), TemplateLabel("Label"), TemplateButton("选择此程序", "ChooseCandidate"))
        };
        candidates.SetBinding(ItemsControl.ItemsSourceProperty, "Candidates");
        var candidateScroll = Scroll(candidates);
        candidateScroll.MaxHeight = 183;
        var wizard = Surface(Stack(Heading("添加独立游戏", 19),
            Toolbar(Button("选择 EXE", "BrowseExecutable"), Button("扫描文件夹", "ScanFolder")),
            candidateScroll, BoundText("ExecutablePath"), Text("显示名称（可选）", true),
            Input("DisplayName", "游戏显示名称"), Button("添加游戏", "AddGame")));
        VisibleWhen(wizard, "ShowWizard");
        var card = Poster("Title", "CoverPath", "OpenGame", 154, 2d / 3, "Source");
        var header = Stack(toolbar, BoundText("Notice"), wizard);
        Content = BrowseLayout.Create("游戏库", "未找到游戏，可导入 Steam 或添加独立游戏。", header,
            Wall("Games", card, 154, 268));
    }
}

internal static class BrowseLayout
{
    public static Border Create(string title, string empty, FrameworkElement tools, ListBox wall)
    {
        var header = Stack(Heading(title), tools, Loading(), Error(), Empty(empty));
        var more = Button("加载更多", "LoadMore");
        VisibleWhen(more, "HasMore");
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(more, Dock.Bottom);
        return Frame(new DockPanel { Children = { header, more, wall } });
    }
}

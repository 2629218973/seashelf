using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class SearchView : UserControl
{
    public SearchView()
    {
        var groups = new ItemsControl { ItemTemplate = GroupTemplate() };
        groups.SetBinding(ItemsControl.ItemsSourceProperty, "Groups");
        var pending = Button("查看待识别影视", "OpenPending");
        VisibleWhen(pending, "ShowPending");
        Content = Frame(Scroll(Stack(Heading("全局搜索"), Input("Keyword", "全局搜索关键词"),
            Loading(text: "正在搜索…"), Error(), Empty("没有匹配的影视、音乐或游戏。"), pending, groups)));
    }

    private static DataTemplate GroupTemplate()
    {
        var name = TemplateLabel("Title");
        name.SetValue(TextBlock.FontSizeProperty, 19d);
        name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        var all = TemplateButton("查看全部", "ViewAll");
        all.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);

        var entries = new FrameworkElementFactory(typeof(ItemsControl));
        entries.SetBinding(ItemsControl.ItemsSourceProperty, new Binding("Items"));
        entries.SetValue(ItemsControl.ItemTemplateProperty, Poster("Title", "PosterPath", "OpenItem", 142, 2d / 3,
            "Year", "IsMissing"));
        var wrap = new FrameworkElementFactory(typeof(WrapPanel));
        entries.SetValue(ItemsControl.ItemsPanelProperty, new ItemsPanelTemplate(wrap));
        var body = Row(name, TemplateLabel("Total", "{0} 条结果"), entries, all);
        body.Triggers.Add(new DataTrigger
        {
            Binding = new Binding("Total"),
            Value = 0,
            Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) }
        });
        return body;
    }
}

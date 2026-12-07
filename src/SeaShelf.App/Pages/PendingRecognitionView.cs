using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class PendingRecognitionView : UserControl
{
    public PendingRecognitionView()
    {
        var pending = List("Items", Row(TemplateLabel("Title"), TemplateLabel("OriginalTitle"), TemplateLabel("Year")));
        pending.MaxHeight = 405;
        pending.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedItem") { Mode = BindingMode.TwoWay });
        var candidates = List("Candidates", Row(TemplateLabel("Title"), TemplateLabel("OriginalTitle"),
            TemplateLabel("Year"), TemplateLabel("Confidence", "匹配度 {0:P0}"), TemplateButton("确认此候选", "AcceptCandidate")));
        candidates.MaxHeight = 260;
        var seriesCandidate = Text("TMDB 候选对应整部系列。本地季号用于匹配该季的单集资料。", true);
        VisibleWhen(seriesCandidate, "IsSeriesCandidate");
        var localSeason = Stack(Text("要调整的本地季"),
            Toolbar(LocalSeasonChoice("SeriesSeasons", "SelectedLocalSeason", "要调整的本地季")));
        VisibleWhen(localSeason, "ShowSeriesSeasonChoice");
        var season = Stack(Text("本地季号（0 表示特别篇）"), Toolbar(SeasonNumberChoice()));
        VisibleWhen(season, "CanChooseSeason");

        var edit = Surface(Stack(BoundHeading("SelectedItem.Title"), Text("标题"), Input("Title", "条目标题"),
            Text("原名（可选）"), Input("OriginalTitle", "条目原名"), Text("年份（可选）"), Input("Year", "发行年份"),
            Toolbar(Button("搜索 TMDB", "SearchCandidates"), Button("保存手工信息", "SaveManual"), Button("忽略", "Ignore"),
                Button("重新识别", "Recheck"), Button("查看详情", "OpenDetails")), seriesCandidate, localSeason, season, candidates));
        VisibleWhen(edit, "HasSelection");

        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new System.Windows.GridLength(2, System.Windows.GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new System.Windows.GridLength(3, System.Windows.GridUnitType.Star) });
        pending.Margin = new System.Windows.Thickness(0, 0, 14, 0);
        split.Children.Add(pending);
        Grid.SetColumn(edit, 1);
        split.Children.Add(edit);
        Content = Frame(Scroll(Stack(Heading("待识别"), Toolbar(Button("返回", "Back"), Button("刷新", "Refresh")),
            Loading(), Error(), BoundText("Notice"), Empty("没有等待识别的影视。"), split)));
    }
}

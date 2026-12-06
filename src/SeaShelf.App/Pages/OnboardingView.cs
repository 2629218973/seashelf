using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class OnboardingView : UserControl
{
    public OnboardingView()
    {
        var selection = Surface(Stack(Heading("选择目录", 20),
            DirectoryRow("影视", "VideoPath", "PickVideo", "ClearVideo"),
            DirectoryRow("音乐", "MusicPath", "PickMusic", "ClearMusic"),
            DirectoryRow("游戏", "GamePath", "PickGames", "ClearGames"), Button("确认并扫描", "StartScan")));
        selection.SetBinding(IsEnabledProperty, new Binding("IsScanning") { Converter = PageValueConverter.InverseBoolean });
        var scanning = Surface(Stack(Heading("扫描媒体", 20), new ProgressBar { IsIndeterminate = true, Margin = new(0, 4, 0, 12) },
            Toolbar(BoundText("Progress.Discovered", "文件 {0}"), BoundText("Progress.Matched", "已识别 {0}"),
                BoundText("Progress.Pending", "待识别 {0}"), BoundText("Progress.Failed", "失败 {0}")),
            BoundText("Progress.CurrentPath"), Button("取消扫描", "CancelScan")));
        VisibleWhen(scanning, "IsScanning");

        var scrape = Button("开始刮削", "DownloadMetadata");
        EnabledWhen(scrape, "CanDownload");
        var review = Surface(Stack(Heading("扫描完成", 20), Toolbar(BoundText("Summary.Added", "新增 {0}"),
                BoundText("Summary.Updated", "更新 {0}"), BoundText("Summary.Pending", "待识别 {0}"), BoundText("Summary.Failed", "失败 {0}")),
            BoundText("Connectivity"), scrape, Loading("IsScraping", "正在刮削…")));
        VisibleWhen(review, "IsReview");

        var finish = Button("稍后添加，进入首页", "Finish");
        var finishStyle = new Style(typeof(Button));
        var finished = new DataTrigger { Binding = new Binding("IsReview"), Value = true };
        finished.Setters.Add(new Setter(ContentControl.ContentProperty, "进入首页"));
        finish.ClearValue(ContentControl.ContentProperty);
        finishStyle.Setters.Add(new Setter(ContentControl.ContentProperty, "稍后添加，进入首页"));
        finishStyle.Triggers.Add(finished);
        finish.Style = finishStyle;
        finish.SetBinding(IsEnabledProperty, new Binding("IsScanning") { Converter = PageValueConverter.InverseBoolean });
        var page = Stack(Heading("欢迎使用 SeaShelf"), Text("添加本地目录，在同一个媒体库里浏览和播放内容。", true),
            Loading(), Error(), selection, scanning, review, BoundText("Notice"), finish);
        page.MaxWidth = 790;
        page.HorizontalAlignment = HorizontalAlignment.Left;
        Content = Frame(Scroll(page));
    }

    private static StackPanel DirectoryRow(string name, string path, string pick, string clear)
    {
        var location = BoundText(path);
        location.SetBinding(TextBlock.TextProperty, new Binding(path) { TargetNullValue = "尚未选择" });
        return Stack(Heading(name, 16), location, Toolbar(Button("选择目录", pick), Button("清除选择", clear)));
    }
}

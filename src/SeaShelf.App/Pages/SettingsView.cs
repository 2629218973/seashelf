using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using SeaShelf.App.Controls;
using SeaShelf.App.ViewModels;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class SettingsView : UserControl
{
    public SettingsView()
    {
        var libraryKind = TemplateLabel("Type");
        libraryKind.SetBinding(TextBlock.TextProperty, new Binding("Type") { Converter = PageValueConverter.LibraryTypeLabel });
        var libraryRows = new ItemsControl
        {
            ItemTemplate = Row(libraryKind, TemplateLabel("RootPath", wrap: true),
            TemplateButton("移除媒体库", "RemoveLibrary"))
        };
        libraryRows.SetBinding(ItemsControl.ItemsSourceProperty, "Libraries");
        var cancel = Button("取消扫描", "CancelScan");
        VisibleWhen(cancel, "IsScanning");
        var libraries = Surface(Stack(Heading("媒体库与扫描", 20),
            Toolbar(Choice("LibraryOptions", "SelectedLibraryType", "Label", "媒体库类型"), Button("添加目录", "AddLibrary"),
                Button("增量扫描", "ScanNow"), Button("全量扫描", "FullScan"), cancel), libraryRows,
            Toolbar(BoundText("Progress.Discovered", "文件 {0}"), BoundText("Progress.Matched", "已识别 {0}"),
                BoundText("Progress.Pending", "待识别 {0}"), BoundText("Progress.Failed", "失败 {0}")),
            BoundText("Progress.CurrentPath"), Check("启动后自动增量扫描", "Draft.AutoScan"),
            Field("探测并发数", "Draft.ProbeConcurrency")));

        var connection = BoundText("Queue.IsOnline");
        connection.SetBinding(TextBlock.TextProperty, new Binding("Queue.IsOnline")
        {
            Converter = new PageValueConverter(value => value is true ? "网络可用" : "离线")
        });
        var scrape = Surface(Stack(Heading("刮削", 20), connection,
            Toolbar(BoundText("Queue.Pending", "待处理 {0}"), BoundText("Queue.Running", "执行中 {0}"),
                BoundText("Queue.Done", "已完成 {0}"), BoundText("Queue.Failed", "失败 {0}")),
            BoundText("Queue.LastError"), Toolbar(Button("立即刮削", "ScrapeNow"), BoundButton("ScrapeToggleLabel", "ToggleScrape"),
                Button("重试失败任务", "RetryScrape")), Loading("IsScraping", "正在刮削…"),
            Secret("TMDB API 密钥", draft => draft.TmdbApiKey, (draft, value) => draft.TmdbApiKey = value),
            Toolbar(Field("首选语言", "Draft.MetadataLanguage"), Field("备用语言", "Draft.FallbackLanguage"),
                Field("刮削并发数", "Draft.MetadataConcurrency")),
            Check("对刮削启用 HTTP / SOCKS 代理", "Draft.ProxyEnabled"), Field("代理地址", "Draft.ProxyUrl")));

        var playback = Surface(Stack(Heading("播放", 20), Toolbar(Field("默认音量", "Draft.DefaultVolume"),
            Field("字幕字号", "Draft.SubtitleSize"), Field("字幕颜色", "Draft.SubtitleColor"),
            Field("首选字幕语言", "Draft.SubtitleLanguage")), Toolbar(Check("自动续播", "Draft.AutoResume"),
            Check("硬件解码", "Draft.HardwareDecoding"))));
        var games = Surface(Stack(Heading("游戏", 20), Field("Steam 路径（留空自动检测）", "Draft.SteamRoot"),
            Secret("SteamGridDB 密钥", draft => draft.SteamGridDbKey, (draft, value) => draft.SteamGridDbKey = value),
            Field("进程轮询秒数", "Draft.GamePollInterval")));
        var backup = Surface(Stack(Heading("备份与恢复", 20), Check("手动备份包含图片缓存", "IncludeArtwork"),
            Toolbar(Button("创建备份", "CreateBackup"), Button("从备份恢复", "RestoreBackup"))));
        var about = Surface(Stack(Heading("关于 SeaShelf", 20), BoundText("Version", "版本 {0}"),
            Text("第三方许可证随安装包附在 notices 目录。", true), Attribution(), Button("导出脱敏日志", "ExportLogs")));
        var toolbar = Stack(Heading("设置"), Button("保存设置", "Save"), Loading(), Error(), BoundText("Notice"));
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = Frame(new DockPanel { Children = { toolbar, Scroll(Stack(libraries, scrape, playback, games, backup, about)) } });
    }

    private static StackPanel Field(string label, string path) => Stack(Text(label, true), Input(path, label, 112));

    private static StackPanel Secret(string label, Func<SettingsDraft, string> get, Action<SettingsDraft, string> set)
    {
        var password = new PasswordBox
        {
            Margin = new(0, 4, 0, 4),
            Padding = new(9, 5, 9, 5),
            MaxWidth = 480,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        password.SetResourceReference(Control.BackgroundProperty, "PageBackgroundBrush");
        password.SetResourceReference(Control.ForegroundProperty, "ForegroundBrush");
        password.SetResourceReference(Control.BorderBrushProperty, "BorderBrush");
        password.SetValue(AutomationProperties.NameProperty, label);
        password.SetBinding(FrameworkElement.TagProperty, new Binding("Draft") { NotifyOnTargetUpdated = true });
        password.TargetUpdated += (_, e) =>
        {
            if (e.Property == FrameworkElement.TagProperty)
                password.Password = password.Tag is SettingsDraft draft ? get(draft) : "";
        };
        password.PasswordChanged += (_, _) =>
        {
            if (password.Tag is SettingsDraft draft)
                set(draft, password.Password);
        };
        return Stack(Text(label, true), password);
    }

    private static StackPanel Attribution()
    {
        var group = Stack(Text("This product uses the TMDB API but is not endorsed or certified by TMDB.", true));
        var logo = Path.Combine(AppContext.BaseDirectory, "notices", "TMDB-LOGO.png");
        if (File.Exists(logo))
        {
            group.Children.Insert(0, new ArtworkView
            {
                Width = 122,
                AspectRatio = 5,
                Path = logo,
                HorizontalAlignment = HorizontalAlignment.Left
            });
        }
        return group;
    }
}

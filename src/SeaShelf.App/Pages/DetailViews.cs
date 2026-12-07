using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SeaShelf.App.Controls;
using static SeaShelf.App.Pages.PageLayout;

namespace SeaShelf.App.Pages;

public sealed class VideoDetailsView : UserControl
{
    public VideoDetailsView()
    {
        var play = BoundButton("PlayLabel", "Play");
        EnabledWhen(play, "CanPlay");
        var recheck = Button("重新识别", "Recheck");
        EnabledWhen(recheck, "CanRecheck");
        var recognitionStatus = BoundText("RecognitionNotice");
        recognitionStatus.SetValue(AutomationProperties.LiveSettingProperty, AutomationLiveSetting.Polite);
        var versionRows = Row(TemplateLabel("Path", wrap: true), TemplateLabel("Height", "{0}p"), TemplateLabel("VideoCodec"));
        versionRows.VisualTree.SetBinding(UIElement.OpacityProperty, new Binding("Missing") { Converter = PageValueConverter.MissingOpacity });
        var versions = List("Files", versionRows);
        versions.MaxHeight = 210;
        versions.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedFile") { Mode = BindingMode.TwoWay });
        var versionsSection = Stack(Heading("文件版本", 18), Text("未指定版本时自动选择可用文件。", true), versions);
        VisibleWhen(versionsSection, "HasVersions");

        var episodes = List("Episodes", EpisodeTemplate());
        episodes.MaxHeight = 360;
        episodes.SetBinding(Selector.SelectedItemProperty, new Binding("SelectedEpisode") { Mode = BindingMode.TwoWay });
        var series = Stack(Heading("季和剧集", 19), LocalSeasonChoice("Detail.Seasons", "SelectedSeason", "选择季"));
        VisibleWhen(series, "IsSeries");
        VisibleWhen(episodes, "IsSeries");
        var saveSeason = Button("保存季号", "SaveSeason");
        EnabledWhen(saveSeason, "CanSaveSeason");
        var seasonEditor = Stack(Text("调整当前条目的本地季号（0 表示特别篇）"), Toolbar(SeasonNumberChoice(), saveSeason));
        VisibleWhen(seasonEditor, "ShowSeasonEditor");

        var backdrop = new ArtworkView { AspectRatio = 4, MaxHeight = 200, Margin = new(0, 0, 0, 14) };
        backdrop.SetBinding(ArtworkView.PathProperty, "Detail.BackdropPath");
        var backdropStyle = new Style(typeof(ArtworkView));
        var noBackdrop = new DataTrigger { Binding = new Binding("Detail.BackdropPath") { FallbackValue = null }, Value = null };
        noBackdrop.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        backdropStyle.Triggers.Add(noBackdrop);
        backdrop.Style = backdropStyle;

        var detail = Hero(Artwork("Detail.PosterPath", 155, 2d / 3), Stack(BoundHeading("Detail.Title"),
            BoundText("Detail.OriginalTitle"), Toolbar(BoundText("Detail.Year"), BoundText("Detail.Genres"), BoundText("Duration")),
            BoundText("Detail.Overview"), BoundText("FileNotice"), Toolbar(play, recheck,
                Button("换本地封面", "ChooseCover"), Button("恢复自动封面", "RestoreCover")), recognitionStatus));
        Content = Frame(Scroll(Stack(Button("返回", "Back"), Loading(), Error(), backdrop, detail, series, seasonEditor,
            BoundText("SeasonNotice"), episodes, versionsSection)));
    }

    private static DataTemplate EpisodeTemplate()
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(4));
        row.SetBinding(UIElement.OpacityProperty, new Binding("IsMissing") { Converter = PageValueConverter.MissingOpacity });
        var still = new FrameworkElementFactory(typeof(ArtworkView));
        still.SetValue(FrameworkElement.WidthProperty, 84d);
        still.SetValue(ArtworkView.AspectRatioProperty, 16d / 9);
        still.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 12, 0));
        still.SetBinding(ArtworkView.PathProperty, new Binding("ThumbnailPath"));
        row.AppendChild(still);
        var captions = new FrameworkElementFactory(typeof(StackPanel));
        captions.AppendChild(TemplateLabel("Number", "第 {0} 集"));
        captions.AppendChild(TemplateLabel("Title"));
        var watched = TemplateLabel("Watched");
        watched.SetBinding(TextBlock.TextProperty, new Binding("Watched") { Converter = new PageValueConverter(value => value is true ? "已看" : "") });
        captions.AppendChild(watched);
        row.AppendChild(captions);
        return new DataTemplate { VisualTree = row };
    }
}

public sealed class AlbumDetailsView : UserControl
{
    public AlbumDetailsView()
    {
        var playAll = Button("播放专辑", "PlayAll");
        EnabledWhen(playAll, "CanPlay");
        var volume = new Slider
        {
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
            Width = 150,
            Margin = new(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        volume.SetBinding(RangeBase.ValueProperty, new Binding("Volume") { Mode = BindingMode.TwoWay });
        var trackButton = TemplateButton("播放", "PlayTrack");
        trackButton.SetBinding(UIElement.IsEnabledProperty, new Binding("File.Missing") { Converter = PageValueConverter.NotMissing });
        var track = Row(TemplateLabel("TrackNumber", "曲目 {0}"), TemplateLabel("Title"), TemplateLabel("Artist"), trackButton);
        track.VisualTree.SetBinding(UIElement.OpacityProperty, new Binding("File.Missing") { Converter = PageValueConverter.MissingOpacity });
        var tracks = List("Tracks", track);
        tracks.MaxHeight = 390;
        var lyrics = List("Lyrics", Row(TemplateLabel("Text", wrap: true)));
        lyrics.MaxHeight = 380;
        lyrics.SetBinding(Selector.SelectedIndexProperty, new Binding("LyricsIndex") { Mode = BindingMode.OneWay });
        lyrics.SelectionChanged += (_, _) =>
        {
            if (lyrics.SelectedItem is { } line)
                lyrics.ScrollIntoView(line);
        };
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        body.Children.Add(Stack(Heading("曲目", 19), tracks));
        var lyricPanel = Stack(Heading("歌词", 19), BoundText("LyricsNotice"), lyrics);
        lyricPanel.Margin = new(14, 0, 0, 0);
        Grid.SetColumn(lyricPanel, 1);
        body.Children.Add(lyricPanel);
        Content = Frame(Scroll(Stack(Button("返回", "Back"), Loading(), Error(),
            Hero(Artwork("Album.PosterPath", 152, 1), Stack(BoundHeading("Album.Title"), BoundText("Album.Artist"),
                Toolbar(BoundText("Album.Year"), BoundText("TotalDuration", "总时长 {0}")), playAll)),
            Surface(Stack(BoundText("Audio.Snapshot.Title"), Toolbar(Button("上一首", "Previous"),
                BoundButton("PlaybackLabel", "TogglePlay"), Button("下一首", "Next"), Text("音量", true), volume))), body)));
    }
}

public sealed class GameDetailsView : UserControl
{
    public GameDetailsView()
    {
        var launch = Button("启动游戏", "Launch");
        EnabledWhen(launch, "CanLaunch");
        var candidates = List("Covers", Row(TemplateLabel("Id", "SteamGridDB 封面 {0}"), TemplateButton("应用此封面", "UseCover")));
        candidates.MaxHeight = 285;
        var source = BoundText("Game.Source");
        source.SetBinding(TextBlock.TextProperty, new Binding("Game.Source")
        {
            Converter = new PageValueConverter(value => value switch
        {
            Domain.GameSource.Steam => "Steam",
            Domain.GameSource.Manual => "独立游戏",
            _ => ""
        })
        });
        Content = Frame(Scroll(Stack(Button("返回", "Back"), Loading(), Error(),
            Hero(Artwork("Game.CoverPath", 170, 2d / 3), Stack(BoundHeading("Game.Title"), source,
                BoundText("Playtime", "总游玩时长 · {0}"), BoundText("Game.LastPlayedAt", "最近游玩 · {0:yyyy-MM-dd HH:mm}"),
                BoundText("SessionText"), BoundText("Notice"), Toolbar(launch, Button("换本地封面", "ChooseCover"),
                    Button("搜索在线封面", "SearchCovers")))), candidates)));
    }
}

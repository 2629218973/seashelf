using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SeaShelf.App.Controls;

public sealed class PosterCard : Control
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PosterCard));

    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(PosterCard));

    public static readonly DependencyProperty ImagePathProperty =
        DependencyProperty.Register(nameof(ImagePath), typeof(string), typeof(PosterCard));

    public static readonly DependencyProperty CommandProperty =
        DependencyProperty.Register(nameof(Command), typeof(ICommand), typeof(PosterCard));

    public static readonly DependencyProperty CommandParameterProperty =
        DependencyProperty.Register(nameof(CommandParameter), typeof(object), typeof(PosterCard));

    public static readonly DependencyProperty PlayCommandProperty =
        DependencyProperty.Register(nameof(PlayCommand), typeof(ICommand), typeof(PosterCard));

    public static readonly DependencyProperty PlayCommandParameterProperty =
        DependencyProperty.Register(nameof(PlayCommandParameter), typeof(object), typeof(PosterCard));

    public static readonly DependencyProperty PlayLabelProperty =
        DependencyProperty.Register(nameof(PlayLabel), typeof(string), typeof(PosterCard), new PropertyMetadata("播放"));

    public static readonly DependencyProperty ProgressProperty =
        DependencyProperty.Register(nameof(Progress), typeof(double), typeof(PosterCard), new PropertyMetadata(0d));

    public static readonly DependencyProperty ImageAspectRatioProperty =
        DependencyProperty.Register(nameof(ImageAspectRatio), typeof(double), typeof(PosterCard),
            new PropertyMetadata(2d / 3), value => value is double ratio && double.IsFinite(ratio) && ratio > 0);

    public string? Title { get => (string?)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public string? Subtitle { get => (string?)GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
    public string? ImagePath { get => (string?)GetValue(ImagePathProperty); set => SetValue(ImagePathProperty, value); }
    public ICommand? Command { get => (ICommand?)GetValue(CommandProperty); set => SetValue(CommandProperty, value); }
    public object? CommandParameter { get => GetValue(CommandParameterProperty); set => SetValue(CommandParameterProperty, value); }
    public ICommand? PlayCommand { get => (ICommand?)GetValue(PlayCommandProperty); set => SetValue(PlayCommandProperty, value); }
    public object? PlayCommandParameter { get => GetValue(PlayCommandParameterProperty); set => SetValue(PlayCommandParameterProperty, value); }
    public string PlayLabel { get => (string)GetValue(PlayLabelProperty); set => SetValue(PlayLabelProperty, value); }
    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
    public double ImageAspectRatio { get => (double)GetValue(ImageAspectRatioProperty); set => SetValue(ImageAspectRatioProperty, value); }
}

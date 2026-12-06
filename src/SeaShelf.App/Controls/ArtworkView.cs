using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SeaShelf.App.Controls;

public sealed class ArtworkView : Control
{
    public static readonly DependencyProperty CacheRootProperty =
        DependencyProperty.RegisterAttached("CacheRoot", typeof(string), typeof(ArtworkView),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits,
                (target, _) => (target as ArtworkView)?.Refresh()));

    public static readonly DependencyProperty PathProperty =
        DependencyProperty.Register(nameof(Path), typeof(string), typeof(ArtworkView),
            new PropertyMetadata(null, (target, _) => ((ArtworkView)target).Refresh()));

    public static readonly DependencyProperty AspectRatioProperty =
        DependencyProperty.Register(nameof(AspectRatio), typeof(double), typeof(ArtworkView),
            new FrameworkPropertyMetadata(1d, FrameworkPropertyMetadataOptions.AffectsMeasure),
            value => value is double ratio && double.IsFinite(ratio) && ratio > 0);

    private static readonly DependencyPropertyKey ImageSourcePropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(ImageSource), typeof(ImageSource), typeof(ArtworkView),
            new PropertyMetadata(null));

    public static readonly DependencyProperty ImageSourceProperty = ImageSourcePropertyKey.DependencyProperty;

    private static readonly SemaphoreSlim DecodeSlots = new(4);
    private CancellationTokenSource? pending;
    private (string Path, int Width)? request;

    public ArtworkView()
    {
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => Refresh();
        SizeChanged += (_, _) => Refresh();
    }

    public string? Path { get => (string?)GetValue(PathProperty); set => SetValue(PathProperty, value); }
    public double AspectRatio { get => (double)GetValue(AspectRatioProperty); set => SetValue(AspectRatioProperty, value); }
    public ImageSource? ImageSource => (ImageSource?)GetValue(ImageSourceProperty);

    public static string? GetCacheRoot(DependencyObject target) => (string?)target.GetValue(CacheRootProperty);

    public static void SetCacheRoot(DependencyObject target, string root) => target.SetValue(CacheRootProperty, root);

    protected override Size MeasureOverride(Size constraint)
    {
        var width = double.IsFinite(constraint.Width) ? constraint.Width : 144;
        var height = double.IsNaN(Height) ? Math.Min(width / AspectRatio, constraint.Height) : Height;
        base.MeasureOverride(new Size(width, height));
        return new Size(width, height);
    }

    private void Refresh()
    {
        var next = IsLoaded && IsVisible && ActualWidth > 0 && ResolvePath() is { } path
            ? ((string Path, int Width)?)(path, (int)Math.Ceiling(ActualWidth * 2))
            : null;
        if (next == request)
            return;

        pending?.Cancel();
        request = next;
        SetValue(ImageSourcePropertyKey, null);
        if (next is { } image)
        {
            pending = new CancellationTokenSource();
            _ = DecodeAsync(image.Path, image.Width, pending);
        }
    }

    private string? ResolvePath()
    {
        if (string.IsNullOrWhiteSpace(Path))
            return null;
        if (System.IO.Path.IsPathFullyQualified(Path))
            return Path;

        return GetCacheRoot(this) is { } root ? System.IO.Path.Combine(root, Path) : null;
    }

    private async Task DecodeAsync(string path, int width, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            await DecodeSlots.WaitAsync(token);
            try
            {
                var bitmap = await Task.Run(() => ReadBitmap(path, width), token);
                if (!token.IsCancellationRequested)
                    SetValue(ImageSourcePropertyKey, bitmap);
            }
            finally
            {
                DecodeSlots.Release();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or FormatException or OperationCanceledException)
        {
            // Missing or unsupported artwork leaves the template placeholder visible.
        }
        finally
        {
            if (ReferenceEquals(pending, source))
                pending = null;
            source.Dispose();
        }
    }

    internal static BitmapImage ReadBitmap(string path, int width)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = width;
        image.StreamSource = file;
        image.EndInit();
        image.Freeze();
        return image;
    }
}

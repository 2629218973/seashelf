using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace SeaShelf.App.Controls;

public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty =
        DependencyProperty.Register(nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(160d, FrameworkPropertyMetadataOptions.AffectsMeasure), IsPositive);

    public static readonly DependencyProperty ItemHeightProperty =
        DependencyProperty.Register(nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel),
            new FrameworkPropertyMetadata(252d, FrameworkPropertyMetadataOptions.AffectsMeasure), IsPositive);

    private const double LineDistance = 32;
    private int columns = 1;

    public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size available)
    {
        if (ItemsControl.GetItemsOwner(this) is not { } items)
            return new Size();

        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        var count = items.Items.Count;
        ViewportWidth = double.IsFinite(available.Width) ? available.Width : ItemWidth;
        columns = Math.Max(1, (int)(ViewportWidth / ItemWidth));
        ExtentHeight = Math.Ceiling((double)count / columns) * ItemHeight;
        ViewportHeight = Math.Min(available.Height, ExtentHeight);
        VerticalOffset = ClampOffset(VerticalOffset);
        ScrollOwner?.InvalidateScrollInfo();

        var first = Math.Min(count, (int)(VerticalOffset / ItemHeight) * columns);
        var afterLast = Math.Min(count, (int)Math.Ceiling((VerticalOffset + ViewportHeight) / ItemHeight) * columns);
        RemoveOffscreen(generator, first, afterLast, GetVirtualizationMode(items) == VirtualizationMode.Recycling);

        if (first < afterLast)
        {
            var start = generator.GeneratorPositionFromIndex(first);
            var visualIndex = start.Offset == 0 ? start.Index : start.Index + 1;
            using var generation = generator.StartAt(start, GeneratorDirection.Forward, true);
            for (var i = first; i < afterLast; i++, visualIndex++)
            {
                var child = (UIElement)generator.GenerateNext(out _);
                if (visualIndex >= children.Count || !ReferenceEquals(children[visualIndex], child))
                {
                    InsertInternalChild(visualIndex, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(Math.Min(ItemWidth, ViewportWidth), ItemHeight));
            }
        }

        return new Size(ViewportWidth, ViewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var generator = ItemContainerGenerator;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = generator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            InternalChildren[i].Arrange(new Rect(index % columns * ItemWidth,
                index / columns * ItemHeight - VerticalOffset, Math.Min(ItemWidth, finalSize.Width), ItemHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.ItemUICount > 0)
        {
            switch (args.Action)
            {
                case NotifyCollectionChangedAction.Remove:
                case NotifyCollectionChangedAction.Move:
                    var position = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position;
                    RemoveInternalChildRange(position.Index + (position.Offset > 0 ? 1 : 0), args.ItemUICount);
                    break;
                case NotifyCollectionChangedAction.Replace:
                    ReplaceContainers(args);
                    break;
            }
        }
        InvalidateMeasure();
    }

    private void ReplaceContainers(ItemsChangedEventArgs args)
    {
        var generator = ItemContainerGenerator;
        using var generation = generator.StartAt(args.Position, GeneratorDirection.Forward, true);
        for (var i = 0; i < args.ItemUICount; i++)
        {
            var index = args.Position.Index + i;
            var child = (UIElement)generator.GenerateNext(out _);
            if (!ReferenceEquals(InternalChildren[index], child))
            {
                RemoveInternalChildRange(index, 1);
                InsertInternalChild(index, child);
            }
            generator.PrepareItemContainer(child);
        }
    }

    private void RemoveOffscreen(IItemContainerGenerator generator, int first, int afterLast, bool recycle)
    {
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(position);
            if ((index >= first && index < afterLast) || InternalChildren[i].IsKeyboardFocusWithin)
                continue;

            if (recycle && generator is IRecyclingItemContainerGenerator recycling)
                recycling.Recycle(position, 1);
            else
                generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    protected override void BringIndexIntoView(int index)
    {
        if (ItemsControl.GetItemsOwner(this) is not { } items || index < 0 || index >= items.Items.Count)
            return;

        var top = index / columns * ItemHeight;
        if (top < VerticalOffset)
            SetVerticalOffset(top);
        else if (top + ItemHeight > VerticalOffset + ViewportHeight)
            SetVerticalOffset(Math.Min(top, top + ItemHeight - ViewportHeight));
        UpdateLayout();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual) || rectangle.IsEmpty)
            return Rect.Empty;

        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        var originalOffset = VerticalOffset;
        if (bounds.Top < 0)
            SetVerticalOffset(originalOffset + bounds.Top);
        else if (bounds.Bottom > ViewportHeight)
            SetVerticalOffset(originalOffset + Math.Min(bounds.Top, bounds.Bottom - ViewportHeight));
        bounds.Offset(0, originalOffset - VerticalOffset);
        bounds.Intersect(new Rect(0, 0, ViewportWidth, ViewportHeight));
        return bounds;
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - LineDistance);
    public void LineDown() => SetVerticalOffset(VerticalOffset + LineDistance);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - WheelDistance);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + WheelDistance);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void SetHorizontalOffset(double offset) { }

    public void SetVerticalOffset(double offset)
    {
        var next = ClampOffset(offset);
        if (next == VerticalOffset)
            return;
        VerticalOffset = next;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    private double WheelDistance => SystemParameters.WheelScrollLines < 0
        ? ViewportHeight
        : LineDistance * SystemParameters.WheelScrollLines;

    private double ClampOffset(double value) => Math.Clamp(double.IsNaN(value) ? 0 : value,
        0, Math.Max(0, ExtentHeight - ViewportHeight));

    private static bool IsPositive(object value) => value is double number && double.IsFinite(number) && number > 0;
}

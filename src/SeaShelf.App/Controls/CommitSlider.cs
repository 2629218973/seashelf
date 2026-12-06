using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SeaShelf.App.Controls;

public sealed class CommitSlider : Slider
{
    public static readonly DependencyProperty DisplayValueProperty =
        DependencyProperty.Register(nameof(DisplayValue), typeof(double), typeof(CommitSlider),
            new PropertyMetadata(0d, (target, e) => ((CommitSlider)target).UpdateDisplay((double)e.NewValue)));

    private bool editing;

    public CommitSlider()
    {
        IsMoveToPointEnabled = true;
        LostKeyboardFocus += (_, _) => Commit();
        LostMouseCapture += (_, _) => Commit();
    }

    public double DisplayValue { get => (double)GetValue(DisplayValueProperty); set => SetValue(DisplayValueProperty, value); }
    public event EventHandler<double>? ValueCommitted;
    public bool IsEditing => editing;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        editing = true;
        base.OnPreviewMouseLeftButtonDown(e);
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        Commit();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (IsValueKey(e.Key))
            editing = true;
        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (IsValueKey(e.Key))
            Commit();
    }

    private void UpdateDisplay(double value)
    {
        if (!editing)
            SetCurrentValue(ValueProperty, value);
    }

    private void Commit()
    {
        if (!editing)
            return;
        editing = false;
        if (Value != DisplayValue)
            ValueCommitted?.Invoke(this, Value);
    }

    private static bool IsValueKey(Key key) =>
        key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;
}

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace HfsReader.Views;

/// <summary>Small attached properties used by the control styles.</summary>
public static class Ui
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(Geometry), typeof(Ui));
    public static Geometry? GetIcon(DependencyObject o) => (Geometry?)o.GetValue(IconProperty); public static void SetIcon(DependencyObject o, Geometry? v) => o.SetValue(IconProperty, v);
    public static readonly DependencyProperty HintProperty = DependencyProperty.RegisterAttached("Hint", typeof(string), typeof(Ui));
    public static string? GetHint(DependencyObject o) => (string?)o.GetValue(HintProperty); public static void SetHint(DependencyObject o, string? v) => o.SetValue(HintProperty, v);
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached("IsActive", typeof(bool), typeof(Ui));
    public static bool GetIsActive(DependencyObject o) => (bool)o.GetValue(IsActiveProperty); public static void SetIsActive(DependencyObject o, bool v) => o.SetValue(IsActiveProperty, v);
}
/// <summary>True, a non-null object or non-empty text hides the element.</summary>
public sealed class HideConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is null or false or "" ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
/// <summary>Shows an element only while it has text.</summary>
public sealed class ShowTextConverter : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => v is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}
/// <summary>Turns a resource key into the resource.</summary>
public sealed class ResourceConverter : IValueConverter
{
    public object? Convert(object? v, Type t, object? p, CultureInfo c) => v is string k ? Application.Current.TryFindResource(k) : null;
    public object ConvertBack(object v, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Wrapping grid that creates only visible tiles, so folders with thousands of photos stay smooth.</summary>
public sealed class TilePanel : VirtualizingPanel, IScrollInfo
{
    public double TileWidth { get; set; } = 156; public double TileHeight { get; set; } = 168;
    private Size _extent, _view; private double _top; private int _columns = 1;
    private int Count => ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0;
    private double Cell => Math.Max(TileWidth, _view.Width / _columns);

    protected override Size MeasureOverride(Size s)
    {
        if (double.IsInfinity(s.Width)) s.Width = 800; if (double.IsInfinity(s.Height)) s.Height = 600;
        _columns = Math.Max(1, (int)(s.Width / TileWidth)); int count = Count, rows = (count + _columns - 1) / _columns;
        var extent = new Size(s.Width, rows * TileHeight);
        if (extent != _extent || s != _view) { _extent = extent; _view = s; ScrollOwner?.InvalidateScrollInfo(); }
        _top = Math.Clamp(_top, 0, Math.Max(0, _extent.Height - _view.Height));
        int first = Math.Max(0, (int)(_top / TileHeight) - 1) * _columns, last = Math.Min(count - 1, ((int)((_top + _view.Height) / TileHeight) + 2) * _columns - 1);
        var kids = InternalChildren; var gen = (IRecyclingItemContainerGenerator)ItemContainerGenerator;
        for (int i = kids.Count - 1; i >= 0; i--)
        {
            int index = gen.IndexFromGeneratorPosition(new(i, 0));
            if ((index < first || index > last) && !kids[i].IsKeyboardFocusWithin) { gen.Recycle(new(i, 0), 1); RemoveInternalChildRange(i, 1); }
        }
        if (last >= first && count > 0)
        {
            var pos = gen.GeneratorPositionFromIndex(first); int child = pos.Offset == 0 ? pos.Index : pos.Index + 1;
            using (gen.StartAt(pos, GeneratorDirection.Forward, true))
                for (int i = first; i <= last; i++, child++)
                {
                    var c = (UIElement)gen.GenerateNext(out bool fresh);
                    if (fresh || child >= kids.Count || kids[child] != c) { if (child >= kids.Count) AddInternalChild(c); else InsertInternalChild(child, c); }
                    gen.PrepareItemContainer(c);
                }
        }
        foreach (UIElement c in kids) c.Measure(new(Cell, TileHeight));
        return s;
    }
    protected override Size ArrangeOverride(Size s)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int n = ItemContainerGenerator.IndexFromGeneratorPosition(new(i, 0)); if (n < 0) continue;
            InternalChildren[i].Arrange(new(n % _columns * Cell, n / _columns * TileHeight - _top, Cell, TileHeight));
        }
        return s;
    }
    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs e)
    {
        if (e.Action is System.Collections.Specialized.NotifyCollectionChangedAction.Remove or System.Collections.Specialized.NotifyCollectionChangedAction.Replace) RemoveInternalChildRange(e.Position.Index, e.ItemUICount);
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) _top = 0;
        base.OnItemsChanged(sender, e);
    }
    protected override void BringIndexIntoView(int i) { double y = i / _columns * TileHeight; if (y < _top) SetVerticalOffset(y); else if (y + TileHeight > _top + _view.Height) SetVerticalOffset(y + TileHeight - _view.Height); UpdateLayout(); }
    public Rect MakeVisible(Visual v, Rect r)
    {
        for (int i = 0; i < InternalChildren.Count; i++)
            if (InternalChildren[i] == v || InternalChildren[i].IsAncestorOf(v)) { int n = ItemContainerGenerator.IndexFromGeneratorPosition(new(i, 0)); double y = n / _columns * TileHeight; if (y < _top) SetVerticalOffset(y); else if (y + TileHeight > _top + _view.Height) SetVerticalOffset(y + TileHeight - _view.Height); break; }
        return r;
    }
    public int Columns => _columns;
    public bool CanVerticallyScroll { get; set; } public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _extent.Width; public double ExtentHeight => _extent.Height; public double ViewportWidth => _view.Width; public double ViewportHeight => _view.Height;
    public double HorizontalOffset => 0; public double VerticalOffset => _top; public ScrollViewer? ScrollOwner { get; set; }
    public void SetVerticalOffset(double o) { o = Math.Clamp(o, 0, Math.Max(0, _extent.Height - _view.Height)); if (o == _top) return; _top = o; ScrollOwner?.InvalidateScrollInfo(); InvalidateMeasure(); }
    public void SetHorizontalOffset(double o) { }
    public void LineUp() => SetVerticalOffset(_top - 40); public void LineDown() => SetVerticalOffset(_top + 40); public void PageUp() => SetVerticalOffset(_top - _view.Height); public void PageDown() => SetVerticalOffset(_top + _view.Height);
    public void MouseWheelUp() => SetVerticalOffset(_top - 96); public void MouseWheelDown() => SetVerticalOffset(_top + 96);
    public void LineLeft() { } public void LineRight() { } public void PageLeft() { } public void PageRight() { } public void MouseWheelLeft() { } public void MouseWheelRight() { }
}

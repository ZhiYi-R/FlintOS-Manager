using Avalonia;
using Avalonia.Controls;

namespace FlintOS.Manager.App.Controls;

public sealed class ProportionalBarPanel : Panel
{
    public static readonly AttachedProperty<double> WeightProperty =
        AvaloniaProperty.RegisterAttached<ProportionalBarPanel, Control, double>("Weight", 1.0);

    public static double GetWeight(Control element) => element.GetValue(WeightProperty);
    public static void SetWeight(Control element, double value) => element.SetValue(WeightProperty, value);

    public double Spacing { get; set; } = 2.0;

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = double.IsInfinity(availableSize.Height) ? 10.0 : availableSize.Height;
        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, height));
        }
        double width = double.IsInfinity(availableSize.Width) ? 200.0 : availableSize.Width;
        return new Size(width, height);
    }

    private static double ResolveWeight(Control child)
    {
        double direct = GetWeight(child);
        if (Math.Abs(direct - 1.0) > 0.0001) return Math.Max(0.5, direct);
        if (child is Avalonia.Controls.Presenters.ContentPresenter cp && cp.Child is Control inner)
        {
            return Math.Max(0.5, GetWeight(inner));
        }
        return Math.Max(0.5, direct);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        if (count == 0) return finalSize;

        double totalWeight = 0;
        for (int i = 0; i < count; i++)
        {
            totalWeight += ResolveWeight(Children[i]);
        }

        double totalGap = Spacing * Math.Max(0, count - 1);
        double usableWidth = Math.Max(0, finalSize.Width - totalGap);
        double x = 0;

        for (int i = 0; i < count; i++)
        {
            double w = ResolveWeight(Children[i]);
            double segW = i == count - 1
                ? Math.Max(0, finalSize.Width - x)
                : usableWidth * (w / totalWeight);
            Children[i].Arrange(new Rect(x, 0, segW, finalSize.Height));
            x += segW + Spacing;
        }

        return finalSize;
    }
}

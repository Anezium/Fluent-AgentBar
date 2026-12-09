using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace FluentAgentBar;

// Equal-width columns that fill the available width, wrapping after
// MaxColumns. Replaces ItemsRepeater + UniformGridLayout(ItemsStretch=Fill):
// that virtualizing layout re-estimates its extent from the effective
// viewport, which oscillated inside the auto-sized flyout and crashed WinUI
// with a LayoutCycleException. This panel lays out every child
// deterministically from the width alone, so one measure pass settles.
public sealed class UniformColumnsPanel : Panel
{
    public int MaxColumns { get; set; } = 7;

    public double ColumnSpacing { get; set; } = 6;

    public double RowSpacing { get; set; }

    public double MinItemWidth { get; set; } = 28;

    protected override Size MeasureOverride(Size availableSize)
    {
        int count = Children.Count;
        if (count == 0)
        {
            return new Size(0, 0);
        }

        (int columns, double itemWidth) = ComputeColumns(availableSize.Width);
        double rowHeight = 0;
        double totalHeight = 0;
        int rows = 0;

        for (int i = 0; i < count; i++)
        {
            UIElement child = Children[i];
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);

            if ((i + 1) % columns == 0 || i == count - 1)
            {
                totalHeight += rowHeight;
                rows++;
                rowHeight = 0;
            }
        }

        totalHeight += RowSpacing * Math.Max(0, rows - 1);
        double width = (columns * itemWidth) + (ColumnSpacing * (columns - 1));
        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int count = Children.Count;
        if (count == 0)
        {
            return finalSize;
        }

        (int columns, double itemWidth) = ComputeColumns(finalSize.Width);
        double y = 0;

        for (int rowStart = 0; rowStart < count; rowStart += columns)
        {
            int rowEnd = Math.Min(rowStart + columns, count);
            double rowHeight = 0;
            for (int i = rowStart; i < rowEnd; i++)
            {
                rowHeight = Math.Max(rowHeight, Children[i].DesiredSize.Height);
            }

            for (int i = rowStart; i < rowEnd; i++)
            {
                double x = (i - rowStart) * (itemWidth + ColumnSpacing);
                Children[i].Arrange(new Rect(x, y, itemWidth, rowHeight));
            }

            y += rowHeight + RowSpacing;
        }

        return finalSize;
    }

    private (int Columns, double ItemWidth) ComputeColumns(double width)
    {
        int maxColumns = Math.Max(1, MaxColumns);
        if (double.IsInfinity(width) || double.IsNaN(width))
        {
            return (maxColumns, MinItemWidth);
        }

        int fit = (int)Math.Floor((width + ColumnSpacing) / (MinItemWidth + ColumnSpacing));
        int columns = Math.Clamp(fit, 1, maxColumns);
        double itemWidth = Math.Max(0, (width - (ColumnSpacing * (columns - 1))) / columns);
        return (columns, Math.Floor(itemWidth));
    }
}

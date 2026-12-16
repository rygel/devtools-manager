using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace DevTools.Desktop;

public readonly record struct TreemapRect(int Index, double X, double Y, double Width, double Height);

/// <summary>
/// Squarified treemap layout (Bruls et al.): heavier weights get larger rectangles while keeping
/// rectangles close to square. Only positive finite weights are laid out, and each result carries
/// the index of its weight in the input list so callers can pair rectangles with their tiles.
/// </summary>
public static class TreemapLayout
{
    public static IReadOnlyList<TreemapRect> Squarify(IReadOnlyList<double> weights, double width, double height)
    {
        var result = new List<TreemapRect>();
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0) return result;

        var positive = new List<(int Index, double Weight)>();
        var total = 0.0;
        for (var index = 0; index < weights.Count; index++)
        {
            var weight = weights[index];
            if (!double.IsFinite(weight) || weight <= 0) continue;
            positive.Add((index, weight));
            total += weight;
        }
        if (total <= 0) return result;

        var remaining = positive
            .OrderByDescending(item => item.Weight)
            .ThenBy(item => item.Index)
            .Select(item => (item.Index, Area: item.Weight / total * width * height))
            .ToList();

        var x = 0.0;
        var y = 0.0;
        var remainingWidth = width;
        var remainingHeight = height;
        var start = 0;
        while (start < remaining.Count)
        {
            var vertical = remainingWidth >= remainingHeight;
            var shortSide = Math.Min(remainingWidth, remainingHeight);
            var rowArea = 0.0;
            var maxArea = 0.0;
            var minArea = double.PositiveInfinity;
            var worst = double.PositiveInfinity;
            var count = 0;

            for (var index = start; index < remaining.Count; index++)
            {
                var area = remaining[index].Area;
                var nextArea = rowArea + area;
                var nextMax = Math.Max(maxArea, area);
                var nextMin = Math.Min(minArea, area);
                var nextWorst = WorstAspect(nextArea, shortSide, nextMax, nextMin);
                if (count > 0 && nextWorst > worst) break;
                rowArea = nextArea;
                maxArea = nextMax;
                minArea = nextMin;
                worst = nextWorst;
                count++;
            }
            if (count == 0) count = 1;

            if (vertical)
            {
                var stripWidth = remainingHeight <= 0 ? 0 : rowArea / remainingHeight;
                var cursor = y;
                for (var index = start; index < start + count; index++)
                {
                    var itemHeight = stripWidth <= 0 ? 0 : remaining[index].Area / stripWidth;
                    result.Add(new TreemapRect(remaining[index].Index, x, cursor, stripWidth, itemHeight));
                    cursor += itemHeight;
                }
                x += stripWidth;
                remainingWidth -= stripWidth;
            }
            else
            {
                var stripHeight = remainingWidth <= 0 ? 0 : rowArea / remainingWidth;
                var cursor = x;
                for (var index = start; index < start + count; index++)
                {
                    var itemWidth = stripHeight <= 0 ? 0 : remaining[index].Area / stripHeight;
                    result.Add(new TreemapRect(remaining[index].Index, cursor, y, itemWidth, stripHeight));
                    cursor += itemWidth;
                }
                y += stripHeight;
                remainingHeight -= stripHeight;
            }
            start += count;
        }
        return result;
    }

    private static double WorstAspect(double rowArea, double side, double maxArea, double minArea)
    {
        if (rowArea <= 0 || side <= 0 || minArea <= 0) return double.PositiveInfinity;
        var sideSquared = side * side;
        var areaSquared = rowArea * rowArea;
        return Math.Max(sideSquared * maxArea / areaSquared, areaSquared / (sideSquared * minArea));
    }
}

/// <summary>One rectangle in a treemap. Carries a tooltip and accessible name; labels hide when the tile is too small.</summary>
public sealed class TreemapTile : Border
{
    private readonly TextBlock? _primary;
    private readonly TextBlock? _secondary;

    public TreemapTile(string name, double weight, string plain, string primary, string? secondary, string tooltip,
        IBrush background, IBrush borderBrush)
    {
        Name = name;
        Weight = weight;
        Plain = plain;
        Background = background;
        BorderBrush = borderBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(4);
        ClipToBounds = true;
        Padding = new Thickness(6, 4);

        var stack = new StackPanel { Spacing = 1 };
        _primary = Ui.Text(primary, 11, bold: true, wrap: false);
        _primary.TextTrimming = TextTrimming.CharacterEllipsis;
        stack.Children.Add(_primary);
        if (!string.IsNullOrEmpty(secondary))
        {
            _secondary = Ui.Dim(secondary, 10, wrap: false);
            _secondary.TextTrimming = TextTrimming.CharacterEllipsis;
            stack.Children.Add(_secondary);
        }
        Child = stack;
        ToolTip.SetTip(this, tooltip);
        AutomationProperties.SetName(this, plain);
    }

    public double Weight { get; }

    public string Plain { get; }

    /// <summary>Shows only as much text as the arranged rectangle can hold readably; the tooltip always has the details.</summary>
    public void Fit(Rect bounds)
    {
        var showPrimary = bounds.Width >= 44 && bounds.Height >= 22;
        if (_primary is not null) _primary.IsVisible = showPrimary;
        if (_secondary is not null) _secondary.IsVisible = showPrimary && bounds.Width >= 72 && bounds.Height >= 38;
    }
}

/// <summary>Panel that arranges <see cref="TreemapTile"/> children as a proportional treemap.</summary>
public sealed class TreemapPanel : Panel
{
    public double Gap { get; set; } = 2;

    public void SetTiles(IEnumerable<TreemapTile> tiles)
    {
        Children.Clear();
        foreach (var tile in tiles) Children.Add(tile);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width) ? Math.Max(0, availableSize.Width) : 0;
        var height = double.IsFinite(availableSize.Height) ? Math.Max(0, availableSize.Height) : 0;
        if (height == 0 && double.IsFinite(Height)) height = Height;
        if (width == 0 && double.IsFinite(Width)) width = Width;
        foreach (var (tile, rect) in BuildRects(Tiles(), width, height)) tile.Measure(rect.Size);
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var (tile, rect) in BuildRects(Tiles(), finalSize.Width, finalSize.Height))
        {
            tile.Fit(rect);
            tile.Arrange(rect);
        }
        return finalSize;
    }

    private List<TreemapTile> Tiles() => Children.OfType<TreemapTile>().ToList();

    private List<(TreemapTile Tile, Rect Rect)> BuildRects(List<TreemapTile> tiles, double width, double height)
    {
        var result = new List<(TreemapTile, Rect)>();
        if (tiles.Count == 0 || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return result;
        var rects = TreemapLayout.Squarify(tiles.Select(tile => tile.Weight).ToArray(), width, height);
        foreach (var item in rects)
        {
            if (item.Index < 0 || item.Index >= tiles.Count) continue;
            var x = item.X + Gap / 2;
            var y = item.Y + Gap / 2;
            var w = Math.Max(0, item.Width - Gap);
            var h = Math.Max(0, item.Height - Gap);
            result.Add((tiles[item.Index], new Rect(x, y, w, h)));
        }
        return result;
    }
}

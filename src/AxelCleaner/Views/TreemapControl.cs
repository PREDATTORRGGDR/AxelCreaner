using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AxelCleaner.Core.Deep;

namespace AxelCleaner.Views;

/// <summary>
/// Squarified treemap. Every rectangle is one child of the current directory, sized by
/// how much of the parent it occupies, so the biggest consumers are impossible to miss.
/// Drawn straight to the drawing context — a thousand rectangles as WPF elements would crawl.
/// </summary>
public sealed class TreemapControl : FrameworkElement
{
    private readonly List<(Rect Box, FileNode Node)> _layout = new();
    private FileNode? _hover;

    public static readonly DependencyProperty RootProperty = DependencyProperty.Register(
        nameof(Root), typeof(FileNode), typeof(TreemapControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnRootChanged));

    public FileNode? Root
    {
        get => (FileNode?)GetValue(RootProperty);
        set => SetValue(RootProperty, value);
    }

    /// <summary>Raised when the user drills into a directory.</summary>
    public event Action<FileNode>? NodeActivated;

    /// <summary>Raised as the pointer moves, so the host can show a path and a size.</summary>
    public event Action<FileNode?>? NodeHovered;

    private static void OnRootChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((TreemapControl)d).InvalidateVisual();

    public TreemapControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        FileNode? found = null;

        for (var i = _layout.Count - 1; i >= 0; i--)
        {
            if (!_layout[i].Box.Contains(p)) continue;
            found = _layout[i].Node;
            break;
        }

        if (ReferenceEquals(found, _hover)) return;
        _hover = found;
        NodeHovered?.Invoke(found);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hover is null) return;
        _hover = null;
        NodeHovered?.Invoke(null);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        var p = e.GetPosition(this);
        for (var i = _layout.Count - 1; i >= 0; i--)
        {
            if (!_layout[i].Box.Contains(p)) continue;
            NodeActivated?.Invoke(_layout[i].Node);
            return;
        }
    }

    // ── palette ───────────────────────────────────────────────────

    private static readonly Color[] Palette =
    {
        Color.FromRgb(0xB4, 0xEE, 0x5B), Color.FromRgb(0x7C, 0xC4, 0x2A),
        Color.FromRgb(0xF3, 0xC6, 0x3A), Color.FromRgb(0x7F, 0xC8, 0xFF),
        Color.FromRgb(0x9B, 0xD9, 0x6E), Color.FromRgb(0xD6, 0xE8, 0x62),
        Color.FromRgb(0x5F, 0xB8, 0xA8), Color.FromRgb(0xC9, 0xA8, 0xF0),
    };

    private static readonly Typeface Face =
        new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static readonly Pen Border = MakePen(Color.FromArgb(0x66, 0x04, 0x08, 0x12), 1);
    private static readonly Pen HoverPen = MakePen(Colors.White, 2);

    private static Pen MakePen(Color c, double thickness)
    {
        var p = new Pen(new SolidColorBrush(c), thickness);
        p.Freeze();
        return p;
    }

    // ── rendering ─────────────────────────────────────────────────

    protected override void OnRender(DrawingContext dc)
    {
        _layout.Clear();

        var area = new Rect(0, 0, ActualWidth, ActualHeight);
        dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), null, area);

        var root = Root;
        if (root?.Children is null || root.Children.Count == 0 || area.Width < 8 || area.Height < 8)
        {
            DrawCentred(dc, root is null ? "Диск ещё не просканирован" : "Здесь пусто", area);
            return;
        }

        var items = root.Children.Where(c => c.TotalSize > 0).ToList();
        if (items.Count == 0) { DrawCentred(dc, "Здесь пусто", area); return; }

        Squarify(items, area, 0);

        for (var i = 0; i < _layout.Count; i++)
        {
            var (box, node) = _layout[i];
            if (box.Width < 1 || box.Height < 1) continue;

            var baseColor = Palette[Math.Abs(node.Name.GetHashCode()) % Palette.Length];
            var isHover = ReferenceEquals(node, _hover);

            var fill = new LinearGradientBrush(
                Color.FromArgb(isHover ? (byte)0xE6 : (byte)0xB0, baseColor.R, baseColor.G, baseColor.B),
                Color.FromArgb(isHover ? (byte)0xB0 : (byte)0x70, baseColor.R, baseColor.G, baseColor.B),
                new Point(0, 0), new Point(1, 1));
            fill.Freeze();

            dc.DrawRectangle(fill, isHover ? HoverPen : Border, Deflate(box, 1));

            if (box.Width > 62 && box.Height > 26)
                DrawLabel(dc, node, box);
        }
    }

    private static Rect Deflate(Rect r, double by)
    {
        var w = Math.Max(0, r.Width - by * 2);
        var h = Math.Max(0, r.Height - by * 2);
        return new Rect(r.X + by, r.Y + by, w, h);
    }

    private void DrawLabel(DrawingContext dc, FileNode node, Rect box)
    {
        var name = Text(node.Name, 12.5, Colors.White, box.Width - 14);
        var size = Text(node.SizeText, 10.5, Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF), box.Width - 14);

        dc.PushClip(new RectangleGeometry(box));
        dc.DrawText(name, new Point(box.X + 7, box.Y + 5));
        if (box.Height > 40) dc.DrawText(size, new Point(box.X + 7, box.Y + 5 + name.Height + 1));
        dc.Pop();
    }

    private FormattedText Text(string value, double size, Color color, double maxWidth)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();

        return new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Face, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxLineCount = 1,
            MaxTextWidth = Math.Max(10, maxWidth),
            Trimming = TextTrimming.CharacterEllipsis
        };
    }

    private void DrawCentred(DrawingContext dc, string message, Rect area)
    {
        var text = Text(message, 13, Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF), area.Width - 40);
        dc.DrawText(text, new Point(
            area.X + (area.Width - text.Width) / 2,
            area.Y + (area.Height - text.Height) / 2));
    }

    /// <summary>
    /// Bruls–Huizing–van Wijk squarified layout: fills the shorter edge with a row of
    /// rectangles whose aspect ratios stay as close to square as possible.
    /// </summary>
    private void Squarify(List<FileNode> items, Rect area, int depth)
    {
        if (depth > 3 || items.Count == 0 || area.Width <= 0 || area.Height <= 0) return;

        var total = items.Sum(i => (double)i.TotalSize);
        if (total <= 0) return;

        var remaining = new List<FileNode>(items);
        var rect = area;

        while (remaining.Count > 0)
        {
            if (rect.Width < 1 || rect.Height < 1) break;

            var pending = remaining.Sum(i => (double)i.TotalSize);
            if (pending <= 0) break;

            // Pixels per byte for what is left to place.
            var scale = rect.Width * rect.Height / pending;
            var vertical = rect.Width >= rect.Height;
            var side = vertical ? rect.Height : rect.Width;

            var rowAreas = new List<double>();
            double rowSum = 0;
            var best = double.MaxValue;
            var count = 0;

            foreach (var item in remaining)
            {
                var itemArea = item.TotalSize * scale;
                var ratio = WorstRatio(rowAreas, itemArea, rowSum + itemArea, side);

                // Adding this one would make the row less square than it already is.
                if (count > 0 && ratio > best) break;

                rowAreas.Add(itemArea);
                rowSum += itemArea;
                best = ratio;
                count++;
            }

            if (count == 0) break;

            var thickness = rowSum / side;
            if (thickness <= 0) break;

            double offset = 0;
            for (var i = 0; i < count; i++)
            {
                var length = rowAreas[i] / thickness;

                var box = vertical
                    ? new Rect(rect.X, rect.Y + offset, thickness, length)
                    : new Rect(rect.X + offset, rect.Y, length, thickness);

                _layout.Add((box, remaining[i]));
                offset += length;
            }

            rect = vertical
                ? new Rect(rect.X + thickness, rect.Y, Math.Max(0, rect.Width - thickness), rect.Height)
                : new Rect(rect.X, rect.Y + thickness, rect.Width, Math.Max(0, rect.Height - thickness));

            remaining.RemoveRange(0, count);
        }
    }

    /// <summary>Worst aspect ratio in a row once <paramref name="candidate"/> joins it.</summary>
    private static double WorstRatio(List<double> areas, double candidate, double rowSum, double side)
    {
        if (rowSum <= 0 || side <= 0 || candidate <= 0) return double.MaxValue;

        var min = candidate;
        var max = candidate;

        foreach (var a in areas)
        {
            if (a < min) min = a;
            if (a > max) max = a;
        }

        if (min <= 0) return double.MaxValue;

        var s2 = rowSum * rowSum;
        var w2 = side * side;

        return Math.Max(w2 * max / s2, s2 / (w2 * min));
    }
}

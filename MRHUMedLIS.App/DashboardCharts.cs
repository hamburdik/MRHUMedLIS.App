using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MRHUMedLIS.App.Models;
using Windows.Foundation;
using Windows.UI;

namespace MRHUMedLIS.App;

public enum DashboardSeriesKind
{
    Line,
    Column,
    Area
}

/// <summary>
/// A line, column or area chart drawn on a canvas that repaints whenever its own card changes size, which is what keeps
/// the dashboard readable while its cards reflow. Series colours are the hex accents the tiles wear, so a figure and its
/// chart read as one group.
/// </summary>
public sealed class DashboardSeriesChart : UserControl
{
    private readonly TextBlock _heading = new() { FontSize = 18, Foreground = Brush(0x374151), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Brush(0x667085), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _legendText = new() { FontSize = 12, Foreground = Brush(0x374151) };
    private readonly Rectangle _legendSwatch = new() { Width = 28, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _plotHost = new() { MinHeight = 224 };
    private readonly Canvas _plot = new();
    private IReadOnlyList<LaboratoryStatusSlice> _slices = [];
    private DashboardSeriesKind _kind = DashboardSeriesKind.Line;
    private string _seriesName = "Requests";
    private uint _color = 0x0075A8;

    public DashboardSeriesChart()
    {
        _plotHost.Children.Add(_plot);
        _legendSwatch.Fill = Brush(_color);
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
        legend.Children.Add(_legendSwatch);
        legend.Children.Add(_legendText);
        var body = new Grid { Padding = new Thickness(12, 8, 12, 10), RowSpacing = 6 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.Children.Add(_summary);
        Grid.SetRow(_plotHost, 1);
        body.Children.Add(_plotHost);
        Grid.SetRow(legend, 2);
        body.Children.Add(legend);
        Content = Card(_heading, body);
        _plotHost.SizeChanged += (_, _) => Redraw();
        ShowSeries([]);
    }

    public string Heading
    {
        get => _heading.Text;
        set => _heading.Text = value;
    }

    /// <summary>Raised when a plotted point, bar or its click column is chosen, so a mark opens its own records.</summary>
    public event EventHandler<LaboratoryStatusSlice>? SliceInvoked;

    /// <summary>The noun every marker tooltip, legend line and spoken name is written against.</summary>
    public string SeriesName
    {
        get => _seriesName;
        set
        {
            _seriesName = value;
            _legendText.Text = value;
        }
    }

    public DashboardSeriesKind Kind
    {
        get => _kind;
        set
        {
            _kind = value;
            _color = value switch
            {
                DashboardSeriesKind.Line => 0x0075A8,
                DashboardSeriesKind.Column => 0xAB0064,
                _ => 0x008A40
            };
            _legendSwatch.Fill = Brush(_color);
            Redraw();
        }
    }

    /// <summary>Names the count line so a desktop smoke can read the series total back without scraping pixels.</summary>
    public void NameSummary(string automationId) => AutomationProperties.SetAutomationId(_summary, automationId);

    public void ShowSeries(IReadOnlyList<LaboratoryStatusSlice> slices)
    {
        _slices = slices ?? [];
        var total = _slices.Sum(slice => slice.Count);
        var unit = _kind == DashboardSeriesKind.Column ? "category" : "day";
        _summary.Text = total == 0
            ? "No matching records yet."
            : $"{Plural(total, "record")} across {Plural(_slices.Count, unit)}";
        Redraw();
    }

    private void Redraw()
    {
        _plot.Children.Clear();
        var width = _plotHost.ActualWidth;
        var height = _plotHost.ActualHeight;
        if (width < 200 || height < 130) return;
        var left = 66d;
        var top = 12d;
        var right = width - 16;
        var bottom = height - (_kind == DashboardSeriesKind.Column ? 76 : 42);
        var peak = _slices.Count == 0 ? 0 : _slices.Max(slice => slice.Count);
        if (peak <= 0)
        {
            var panel = new Rectangle { Width = right - left, Height = Math.Max(24, bottom - top), Fill = Brush(0xF1F3F6), RadiusX = 4, RadiusY = 4 };
            Canvas.SetLeft(panel, left);
            Canvas.SetTop(panel, top);
            _plot.Children.Add(panel);
            var empty = new TextBlock
            {
                Text = "No data", Width = right - left, TextAlignment = TextAlignment.Center,
                FontSize = 18, Foreground = Brush(0x667085)
            };
            Canvas.SetLeft(empty, left);
            Canvas.SetTop(empty, (top + bottom) / 2 - 14);
            _plot.Children.Add(empty);
            return;
        }

        var ceiling = NiceCeil(peak);
        // Gridlines only read as counts when they land on whole numbers, so the row count is the widest divisor that does.
        var lines = 4;
        while (lines > 1 && ceiling % lines > 0.0001) lines--;
        for (var line = 0; line <= lines; line++)
        {
            var y = bottom - (bottom - top) * line / (double)lines;
            _plot.Children.Add(new Line
            {
                X1 = left, Y1 = y, X2 = right, Y2 = y,
                Stroke = Brush(line == 0 ? 0xC9D0DAu : 0xEEF0F3u), StrokeThickness = 1
            });
            var tick = new TextBlock
            {
                Text = ShortNumber(ceiling * line / (double)lines), Width = left - 12, FontSize = 11,
                Foreground = Brush(0x667085), TextAlignment = TextAlignment.Right
            };
            Canvas.SetLeft(tick, 2);
            Canvas.SetTop(tick, y - 8);
            _plot.Children.Add(tick);
        }

        var count = _slices.Count;
        var slot = (right - left) / count;
        double XFor(int index) => left + slot * (index + 0.5);
        double YFor(long value) => bottom - (bottom - top) * Math.Min(1d, value / ceiling);

        switch (_kind)
        {
            case DashboardSeriesKind.Column:
                for (var index = 0; index < count; index++)
                {
                    var slice = _slices[index];
                    var y = YFor(slice.Count);
                    var barWidth = Math.Min(slot * 0.62, 54);
                    var bar = new Rectangle
                    {
                        Width = barWidth, Height = Math.Max(2, bottom - y), Fill = Brush(_color),
                        RadiusX = 2, RadiusY = 2, Opacity = slice.Count == 0 ? 0.25 : 1
                    };
                    NameShape(bar, slice);
                    Canvas.SetLeft(bar, XFor(index) - barWidth / 2);
                    Canvas.SetTop(bar, y);
                    _plot.Children.Add(bar);
                }
                break;
            case DashboardSeriesKind.Area:
                // One day alone would close the ribbon into a hairline, so the lone value stands as a bar.
                if (count == 1) DrawLoneBar(XFor(0), YFor(_slices[0].Count), bottom, slot);
                else DrawRibbon(XFor, YFor, bottom, closed: true);
                break;
            default:
                DrawRibbon(XFor, YFor, bottom, closed: false);
                break;
        }
        DrawLabels(slot, XFor, bottom);
        DrawHitTargets(left, right, top, bottom, slot, XFor);
    }

    /// <summary>
    /// A dot or a hairline ribbon is far too small to aim at, so every plotted point also owns a transparent click
    /// column across its own slot. Those columns are real buttons, which is what lets a keyboard or a screen reader,
    /// and the desktop smoke, reach the same records a pointer does.
    /// </summary>
    private void DrawHitTargets(double left, double right, double top, double bottom, double slot, Func<int, double> XFor)
    {
        for (var index = 0; index < _slices.Count; index++)
        {
            var slice = _slices[index];
            var width = Math.Max(14, Math.Min(slot, right - left) - 2);
            var button = new Button
            {
                Width = width, Height = Math.Max(14, bottom - top), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0), Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
            };
            var spoken = Spoken(slice);
            AutomationProperties.SetName(button, $"{Heading}: {spoken}");
            ToolTipService.SetToolTip(button, spoken);
            button.Click += (_, _) => SliceInvoked?.Invoke(this, slice);
            Canvas.SetLeft(button, XFor(index) - width / 2);
            Canvas.SetTop(button, top);
            _plot.Children.Add(button);
        }
    }

    private string Spoken(LaboratoryStatusSlice slice) => $"{slice.Label}: {slice.Count:N0} {_seriesName}";

    private void DrawRibbon(Func<int, double> XFor, Func<long, double> YFor, double bottom, bool closed)
    {
        var count = _slices.Count;
        var figure = new PathFigure { StartPoint = new Point(XFor(0), YFor(_slices[0].Count)) };
        for (var index = 1; index < count; index++)
            figure.Segments.Add(new LineSegment { Point = new Point(XFor(index), YFor(_slices[index].Count)) });
        if (closed)
        {
            figure.Segments.Add(new LineSegment { Point = new Point(XFor(count - 1), bottom) });
            figure.Segments.Add(new LineSegment { Point = new Point(XFor(0), bottom) });
            figure.IsClosed = true;
        }
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _plot.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = geometry, Stroke = Brush(_color), StrokeThickness = 2,
            Fill = closed ? new SolidColorBrush(Color.FromArgb(64, Red(_color), Green(_color), Blue(_color))) : null
        });
        if (closed) return;
        for (var index = 0; index < count; index++)
        {
            var slice = _slices[index];
            var dot = new Ellipse { Width = 9, Height = 9, Fill = Brush(0xFFFFFF), Stroke = Brush(_color), StrokeThickness = 2 };
            NameShape(dot, slice);
            Canvas.SetLeft(dot, XFor(index) - 4.5);
            Canvas.SetTop(dot, YFor(slice.Count) - 4.5);
            _plot.Children.Add(dot);
        }
    }

    private void DrawLoneBar(double x, double y, double bottom, double slot)
    {
        var slice = _slices[0];
        var barWidth = Math.Min(slot * 0.62, 54);
        var bar = new Rectangle
        {
            Width = barWidth, Height = Math.Max(2, bottom - y), RadiusX = 2, RadiusY = 2,
            Fill = new SolidColorBrush(Color.FromArgb(64, Red(_color), Green(_color), Blue(_color))),
            Stroke = Brush(_color), StrokeThickness = 2
        };
        NameShape(bar, slice);
        Canvas.SetLeft(bar, x - barWidth / 2);
        Canvas.SetTop(bar, y);
        _plot.Children.Add(bar);
    }

    private void DrawLabels(double slot, Func<int, double> XFor, double bottom)
    {
        var isColumn = _kind == DashboardSeriesKind.Column;
        // A category name reads on two wrapped lines, so a column chart keeps a label under every bar instead of thinning
        // them out; the dates of a time series stay on one line and are thinned, and only a column slot too narrow for
        // two readable words falls back to thinning. A label never leaves its own slot, so neighbours cannot collide,
        // and the smaller type keeps most names breaking between words with the whole name left in the tooltip.
        var stride = isColumn
            ? (slot >= 40 ? 1 : Math.Max(1, (int)Math.Ceiling(84 / Math.Max(1, slot))))
            : Math.Max(1, (int)Math.Ceiling(62 / Math.Max(1, slot)));
        var labelWidth = Math.Max(isColumn ? 40 : 34, slot * stride - (isColumn ? 2 : 6));
        for (var index = 0; index < _slices.Count; index += stride)
        {
            var slice = _slices[index];
            var label = new TextBlock
            {
                FontSize = isColumn ? 10 : 11, Foreground = Brush(0x667085), TextAlignment = TextAlignment.Center,
                Width = labelWidth, Text = slice.Label
            };
            if (isColumn)
            {
                label.TextWrapping = TextWrapping.Wrap;
                label.MaxLines = 2;
            }
            label.TextTrimming = TextTrimming.CharacterEllipsis;
            ToolTipService.SetToolTip(label, slice.Label);
            Canvas.SetLeft(label, XFor(index) - label.Width / 2);
            Canvas.SetTop(label, bottom + 8);
            _plot.Children.Add(label);
        }
    }

    private void NameShape(Shape shape, LaboratoryStatusSlice slice)
    {
        // The click column drawn over the mark is the interactive element, so the artwork itself stays out of the way.
        shape.IsHitTestVisible = false;
        AutomationProperties.SetName(shape, Spoken(slice));
    }

    internal static Border Card(TextBlock heading, FrameworkElement body)
    {
        var card = new Grid();
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        card.Children.Add(new Border
        {
            Child = heading, Padding = new Thickness(12, 10, 12, 10),
            BorderBrush = Brush(0xEEF0F3), BorderThickness = new Thickness(0, 0, 0, 1)
        });
        Grid.SetRow(body, 1);
        card.Children.Add(body);
        return new Border
        {
            Background = Brush(0xFFFFFF), BorderBrush = Brush(0xCFD5DF),
            BorderThickness = new Thickness(1, 3, 1, 1), CornerRadius = new CornerRadius(3), Child = card
        };
    }

    /// <summary>Counts read better than a bare number, so "day" joins itself while "category" bends to "ies".</summary>
    internal static string Plural(long count, string noun) => count switch
    {
        1 => $"1 {noun}",
        _ when noun.EndsWith('y') && noun.Length > 1 && !"aeiou".Contains(noun[^2]) => $"{count:N0} {noun[..^1]}ies",
        _ => $"{count:N0} {noun}s"
    };

    private static double NiceCeil(long peak)
    {
        if (peak <= 4) return Math.Max(1, peak);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(peak)));
        var scaled = peak / magnitude;
        var nice = scaled <= 1 ? 1 : scaled <= 2 ? 2 : scaled <= 4 ? 4 : scaled <= 5 ? 5 : scaled <= 8 ? 8 : 10;
        return nice * magnitude;
    }

    private static string ShortNumber(double value) => value >= 100_000 ? $"{value / 1000:N0}K" : $"{value:N0}";

    private static byte Red(uint rgb) => (byte)(rgb >> 16);

    private static byte Green(uint rgb) => (byte)(rgb >> 8);

    private static byte Blue(uint rgb) => (byte)rgb;

    private static SolidColorBrush Brush(uint rgb) => new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}

/// <summary>
/// A ring chart whose legend stands beside it while both fit the card and drops below it once the card narrows.
/// </summary>
public sealed class DashboardDonutChart : UserControl
{
    private readonly TextBlock _heading = new() { FontSize = 18, Foreground = Brush(0x374151), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Brush(0x667085), TextWrapping = TextWrapping.Wrap };
    private readonly Grid _body = new() { Padding = new Thickness(12, 8, 12, 10), RowSpacing = 6, ColumnSpacing = 12 };
    private readonly Viewbox _chart = new() { Stretch = Stretch.Uniform, MaxHeight = 300 };
    private readonly Canvas _ring = new() { Width = 300, Height = 300 };
    private readonly ScrollViewer _legendScroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MinWidth = 170
    };
    private readonly StackPanel _legend = new() { Spacing = 4 };
    private static readonly uint[] Palette = [0x008A40, 0xFF4B4B, 0x0075A8, 0xAB0064, 0xFF7A00, 0xE60000, 0x00CFE8, 0xFFD6E4];

    public DashboardDonutChart()
    {
        _chart.Child = _ring;
        _legendScroll.Content = _legend;
        _body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _body.Children.Add(_summary);
        Grid.SetColumnSpan(_summary, 2);
        Grid.SetRow(_chart, 1);
        _body.Children.Add(_chart);
        Grid.SetColumn(_legendScroll, 1);
        Grid.SetRow(_legendScroll, 1);
        _body.Children.Add(_legendScroll);
        Content = DashboardSeriesChart.Card(_heading, _body);
        _body.SizeChanged += (_, _) => Arrange();
        ShowSlices([]);
    }

    public string Heading
    {
        get => _heading.Text;
        set => _heading.Text = value;
    }

    /// <summary>Raised when a ring segment or its legend row is chosen, so a share opens its own records.</summary>
    public event EventHandler<LaboratoryStatusSlice>? SliceInvoked;

    /// <summary>Names the count line so a desktop smoke can read the ring total back without scraping pixels.</summary>
    public void NameSummary(string automationId) => AutomationProperties.SetAutomationId(_summary, automationId);

    public void ShowSlices(IReadOnlyList<LaboratoryStatusSlice> slices)
    {
        _ring.Children.Clear();
        _legend.Children.Clear();
        var total = slices.Sum(slice => slice.Count);
        _summary.Text = total == 0
            ? "No matching records yet."
            : $"{DashboardSeriesChart.Plural(total, "record")} • {DashboardSeriesChart.Plural(slices.Count, "category")}";
        if (total == 0)
        {
            _ring.Children.Add(new Ellipse { Width = 300, Height = 300, Fill = Brush(0xF1F3F6) });
            var empty = new TextBlock
            {
                Text = "No data", Width = 300, TextAlignment = TextAlignment.Center, FontSize = 20, Foreground = Brush(0x667085)
            };
            Canvas.SetTop(empty, 136);
            _ring.Children.Add(empty);
            Arrange();
            return;
        }
        var angle = -Math.PI / 2;
        for (var index = 0; index < slices.Count; index++)
        {
            var slice = slices[index];
            if (slice.Count <= 0) continue;
            var color = Brush(Palette[index % Palette.Length]);
            var sweep = 2 * Math.PI * slice.Count / total;
            var mid = angle + sweep / 2;
            Shape wedge;
            if (slice.Count == total)
                wedge = new Ellipse { Width = 300, Height = 300 };
            else
            {
                var figure = new PathFigure { StartPoint = new Point(150, 150), IsClosed = true };
                figure.Segments.Add(new LineSegment { Point = Edge(angle) });
                figure.Segments.Add(new ArcSegment
                {
                    Point = Edge(angle + sweep), Size = new Size(149, 149),
                    IsLargeArc = sweep > Math.PI, SweepDirection = SweepDirection.Clockwise
                });
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                wedge = new Microsoft.UI.Xaml.Shapes.Path { Data = geometry };
            }
            angle += sweep;
            wedge.Fill = color;
            wedge.Stroke = Brush(0xFFFFFF);
            wedge.StrokeThickness = 2;
            var spoken = $"{slice.Label}: {slice.Count:N0} ({(double)slice.Count / total:P1})";
            ToolTipService.SetToolTip(wedge, spoken);
            AutomationProperties.SetName(wedge, spoken);
            wedge.PointerEntered += (_, _) => wedge.Opacity = 0.8;
            wedge.PointerExited += (_, _) => wedge.Opacity = 1;
            wedge.Tapped += (_, _) => SliceInvoked?.Invoke(this, slice);
            _ring.Children.Add(wedge);
            if (sweep >= 0.45)
            {
                var inside = new TextBlock
                {
                    Text = slice.Label, FontSize = 11, Foreground = Brush(0xFFFFFF), TextAlignment = TextAlignment.Center,
                    MaxWidth = 96, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 2,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(inside, 150 + 104 * Math.Cos(mid) - 48);
                Canvas.SetTop(inside, 150 + 104 * Math.Sin(mid) - 12);
                _ring.Children.Add(inside);
            }

            var row = new Grid { ColumnSpacing = 7 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new Rectangle { Width = 22, Height = 10, Fill = color, VerticalAlignment = VerticalAlignment.Center });
            var name = new TextBlock
            {
                Text = slice.Label, FontSize = 12, Foreground = Brush(0x374151),
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220
            };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var value = new TextBlock { Text = $"{slice.Count:N0}", FontSize = 12, Foreground = Brush(0x667085) };
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            // Legend rows are buttons rather than text, so the ring is readable, reachable and clickable at once.
            var entry = new Button
            {
                Content = row, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2), HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(entry, $"{Heading}: {spoken}");
            ToolTipService.SetToolTip(entry, spoken);
            entry.Click += (_, _) => SliceInvoked?.Invoke(this, slice);
            _legend.Children.Add(entry);
        }
        // Punching the middle out of the drawn pie is what makes it read as shares of one whole.
        var hole = new Ellipse
        {
            Width = 150, Height = 150, Fill = Brush(0xFFFFFF), Stroke = Brush(0xEEF0F3), StrokeThickness = 1
        };
        Canvas.SetLeft(hole, 75);
        Canvas.SetTop(hole, 75);
        _ring.Children.Add(hole);
        Arrange();
    }

    /// <summary>The legend keeps company with the ring while the card is wide and takes its own row once it is not.</summary>
    private void Arrange()
    {
        var side = _body.ActualWidth >= 470;
        Grid.SetRow(_chart, 1);
        Grid.SetColumn(_chart, 0);
        Grid.SetRow(_legendScroll, side ? 1 : 2);
        Grid.SetColumn(_legendScroll, side ? 1 : 0);
        _legendScroll.MaxWidth = side ? 260 : Math.Max(200, _body.ActualWidth - 24);
    }

    private static Point Edge(double angle) => new(150 + 149 * Math.Cos(angle), 150 + 149 * Math.Sin(angle));

    private static SolidColorBrush Brush(uint rgb) => new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
}

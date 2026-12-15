using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MRHUMedLIS.App.Models;
using Windows.Foundation;
using Windows.UI;

namespace MRHUMedLIS.App;

public sealed class LaboratoryStatusPieChart : UserControl
{
    private readonly TextBlock _heading = new() { FontSize = 18, Foreground = Brush(0x374151), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _summary = new() { FontSize = 12, Foreground = Brush(0x667085), TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _legend = new() { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly Canvas _pie = new() { Width = 320, Height = 320 };
    private readonly List<Button> _legendButtons = [];
    private readonly ScrollViewer _legendScroll;
    private static readonly uint[] Palette = [0x008A40, 0xFF4B4B, 0x0075A8, 0xAB0064, 0xFF7A00, 0xE60000, 0x00CFE8, 0xFFD6E4];

    public LaboratoryStatusPieChart()
    {
        var body = new Grid { Padding = new Thickness(12), RowSpacing = 10 };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(_summary);
        _legendScroll = new ScrollViewer
        {
            // Legend entries carry a specimen line as well, so the strip needs room for two wrapped rows.
            Content = _legend, MaxHeight = 150,
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(_legendScroll, 1);
        body.Children.Add(_legendScroll);
        var chart = new Viewbox { Child = _pie, Stretch = Stretch.Uniform, MaxHeight = 280, Margin = new Thickness(4, 0, 4, 0) };
        Grid.SetRow(chart, 2);
        body.Children.Add(chart);
        var card = new Grid { MinHeight = 420 };
        card.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        card.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        card.Children.Add(new Border
        {
            Child = _heading, Padding = new Thickness(12, 10, 12, 10),
            BorderBrush = Brush(0xEEF0F3), BorderThickness = new Thickness(0, 0, 0, 1)
        });
        Grid.SetRow(body, 1);
        card.Children.Add(body);
        Content = new Border
        {
            Background = Brush(0xFFFFFF), BorderBrush = Brush(0xCFD5DF),
            BorderThickness = new Thickness(1, 3, 1, 1), CornerRadius = new CornerRadius(3), Child = card
        };
        _legendScroll.SizeChanged += (_, _) => ArrangeLegend();
        ShowSlices([]);
    }

    public string Heading { get => _heading.Text; set => _heading.Text = value; }

    public event EventHandler<LaboratoryStatusSlice>? SliceInvoked;

    public void ShowSlices(IReadOnlyList<LaboratoryStatusSlice> slices)
    {
        _pie.Children.Clear();
        _legend.Children.Clear();
        _legendButtons.Clear();
        var total = slices.Sum(slice => slice.Count);
        _summary.Text = total == 0 ? "No matching records yet." : $"{total:N0} records • select a color or legend to view only its records";
        if (total == 0)
        {
            _pie.Children.Add(new Ellipse { Width = 320, Height = 320, Fill = Brush(0xF1F3F6) });
            var empty = new TextBlock { Text = "No data", Width = 320, TextAlignment = TextAlignment.Center, FontSize = 20, Foreground = Brush(0x667085) };
            Canvas.SetTop(empty, 145);
            _pie.Children.Add(empty);
            return;
        }
        var angle = -Math.PI / 2;
        for (var index = 0; index < slices.Count; index++)
        {
            var slice = slices[index];
            if (slice.Count <= 0) continue;
            var color = SliceBrush(index);
            var sweep = 2 * Math.PI * slice.Count / total;
            Shape wedge;
            if (slice.Count == total)
                wedge = new Ellipse { Width = 320, Height = 320 };
            else
            {
                var figure = new PathFigure { StartPoint = new Point(160, 160), IsClosed = true };
                figure.Segments.Add(new LineSegment { Point = Edge(angle) });
                figure.Segments.Add(new ArcSegment
                {
                    Point = Edge(angle + sweep), Size = new Size(159, 159),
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
            var label = $"{slice.Label} ({slice.Count:N0})";
            ToolTipService.SetToolTip(wedge, $"{label} — {(double)slice.Count / total:P1}");
            AutomationProperties.SetName(wedge, label);
            wedge.PointerEntered += (_, _) => wedge.Opacity = 0.8;
            wedge.PointerExited += (_, _) => wedge.Opacity = 1;
            wedge.Tapped += (_, _) => SliceInvoked?.Invoke(this, slice);
            _pie.Children.Add(wedge);

            var content = new Grid { ColumnSpacing = 7 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(new Rectangle { Width = 28, Height = 10, Fill = color, VerticalAlignment = VerticalAlignment.Center });
            var lines = new StackPanel { Spacing = 1 };
            lines.Children.Add(new TextBlock { Text = label, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var specimens = SpecimenSummary(slice);
            if (specimens.Length > 0)
                lines.Children.Add(new TextBlock
                {
                    Text = specimens, FontSize = 11, Foreground = Brush(0x667085), TextWrapping = TextWrapping.Wrap,
                    MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
                });
            Grid.SetColumn(lines, 1);
            content.Children.Add(lines);
            var button = new Button
            {
                Content = content, Background = new SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 4, 5, 4), HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            var spoken = specimens.Length > 0 ? $"{label}. Specimens: {specimens}" : label;
            AutomationProperties.SetName(button, $"{Heading}: {spoken}");
            ToolTipService.SetToolTip(button, spoken);
            button.Click += (_, _) => SliceInvoked?.Invoke(this, slice);
            _legendButtons.Add(button);
        }
        ArrangeLegend();
    }

    private void ArrangeLegend()
    {
        foreach (var row in _legend.Children.OfType<StackPanel>()) row.Children.Clear();
        _legend.Children.Clear();
        var width = Math.Max(100, _legendScroll.ActualWidth - 16);
        StackPanel? current = null;
        var used = 0d;
        foreach (var button in _legendButtons)
        {
            button.MaxWidth = width;
            button.Measure(new Size(width, double.PositiveInfinity));
            var required = button.DesiredSize.Width;
            if (current is null || used + required > width)
            {
                current = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                _legend.Children.Add(current);
                used = 0;
            }
            current.Children.Add(button);
            used += required;
        }
    }

    private static Point Edge(double angle) => new(160 + 159 * Math.Cos(angle), 160 + 159 * Math.Sin(angle));

    // The specimen types counted inside one laboratory-type slice, e.g. "Urine 12 • Blood 8".
    private static string SpecimenSummary(LaboratoryStatusSlice slice) =>
        string.Join(" • ", slice.Specimens.Select(specimen => $"{specimen.Label} {specimen.Count:N0}"));

    private static SolidColorBrush Brush(uint rgb) => new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private static SolidColorBrush SliceBrush(int index)
    {
        if (index < Palette.Length) return Brush(Palette[index]);
        var hue = index * 137.508 % 360 / 60;
        var x = 0.65 * (1 - Math.Abs(hue % 2 - 1));
        var (r, g, b) = (int)hue switch
        {
            0 => (0.65, x, 0d), 1 => (x, 0.65, 0d), 2 => (0d, 0.65, x),
            3 => (0d, x, 0.65), 4 => (x, 0d, 0.65), _ => (0.65, 0d, x)
        };
        return new SolidColorBrush(Color.FromArgb(255, (byte)((r + 0.2) * 255), (byte)((g + 0.2) * 255), (byte)((b + 0.2) * 255)));
    }
}

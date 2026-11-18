using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace NetSwitch.App;

public sealed class TrafficGraph : FrameworkElement
{
    private IReadOnlyList<TrafficPoint> _points = [];
    public void ShowPoints(IReadOnlyList<TrafficPoint> points) { _points = points; InvalidateVisual(); }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 80 || height < 60) return;
        var area = new Rect(62, 14, width - 76, height - 46);
        var grid = new Pen(new SolidColorBrush(Color.FromRgb(42, 66, 94)), 1);
        drawing.DrawRectangle(new SolidColorBrush(Color.FromRgb(11, 20, 35)), null, new Rect(0, 0, width, height));
        double maximum = Math.Max(1024, _points.Count == 0 ? 0 : _points.Max(p => Math.Max(p.ReceivedBytesPerSecond, p.SentBytesPerSecond)) * 1.12);
        for (int i = 0; i <= 4; i++)
        {
            double y = area.Top + area.Height * i / 4;
            drawing.DrawLine(grid, new(area.Left, y), new(area.Right, y));
            double value = maximum * (4 - i) / 4;
            string label = value >= 1024 * 1024 ? $"{value / (1024 * 1024):0.#} MB/s" : $"{value / 1024:0.#} KB/s";
            DrawText(drawing, label, new(2, y - 7));
        }
        if (_points.Count == 0) return;
        double first = _points[0].Seconds;
        double span = Math.Max(5, _points[^1].Seconds - first);
        DrawLine(drawing, area, maximum, first, span, true, Color.FromRgb(119, 215, 199));
        DrawLine(drawing, area, maximum, first, span, false, Color.FromRgb(130, 172, 255));
        DrawText(drawing, $"−{span:0} s", new(area.Left, area.Bottom + 8));
        DrawText(drawing, "0 s", new(area.Right - 22, area.Bottom + 8));
    }

    private void DrawLine(DrawingContext drawing, Rect area, double maximum, double first, double span, bool received, Color color)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            for (int index = 0; index < _points.Count; index++)
            {
                var sample = _points[index];
                double value = received ? sample.ReceivedBytesPerSecond : sample.SentBytesPerSecond;
                var point = new Point(area.Left + (sample.Seconds - first) / span * area.Width, area.Bottom - value / maximum * area.Height);
                if (index == 0) path.BeginFigure(point, false, false); else path.LineTo(point, true, false);
                if (_points.Count == 1) drawing.DrawEllipse(new SolidColorBrush(color), null, point, 3, 3);
            }
        }
        geometry.Freeze();
        drawing.DrawGeometry(null, new Pen(new SolidColorBrush(color), 2), geometry);
    }

    private void DrawText(DrawingContext drawing, string text, Point location) => drawing.DrawText(
        new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 10,
            new SolidColorBrush(Color.FromRgb(145, 168, 196)), VisualTreeHelper.GetDpi(this).PixelsPerDip), location);
}

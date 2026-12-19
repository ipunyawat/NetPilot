using System.Windows;
using System.Windows.Media;

namespace NetPilot.UI;

/// <summary>Live speed curve of the running phase, scaled to its own peak; the x axis is the full length of a phase.</summary>
public sealed class SpeedGraph : FrameworkElement
{
    private const int FullLength = 35; // 7 s at one point per 200 ms

    public static readonly DependencyProperty PointsProperty = DependencyProperty.Register(nameof(Points),
        typeof(IReadOnlyList<double>), typeof(SpeedGraph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke),
        typeof(Brush), typeof(SpeedGraph), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<double>? Points { get => (IReadOnlyList<double>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Points is not { Count: > 1 } p || ActualWidth <= 0) return;
        var peak = Math.Max(1, p.Max());
        var step = ActualWidth / (Math.Max(FullLength, p.Count) - 1);
        var line = p.Select((v, i) => new Point(i * step, 2 + (ActualHeight - 2) * (1 - v / peak))).ToList();

        Geometry Build(bool fill)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(fill ? new Point(0, ActualHeight) : line[0], fill, fill);
                c.PolyLineTo(line, !fill, true);
                if (fill) c.LineTo(new Point(line[^1].X, ActualHeight), false, false);
            }
            g.Freeze();
            return g;
        }

        dc.PushOpacity(0.2);
        dc.DrawGeometry(Stroke, null, Build(true));
        dc.Pop();
        dc.DrawGeometry(null, new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round }, Build(false));
    }
}

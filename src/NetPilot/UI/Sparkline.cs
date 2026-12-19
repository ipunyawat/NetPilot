using System.Windows;
using System.Windows.Media;
using NetPilot.Core;

namespace NetPilot.UI;

/// <summary>Last 60 seconds of RSSI on a fixed -90..-40 dBm scale, so cards are comparable at a glance.</summary>
public sealed class Sparkline : FrameworkElement
{
    private const double Min = -90, Max = -40, WindowSeconds = 60;

    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(nameof(Samples),
        typeof(IReadOnlyList<Sample>), typeof(Sparkline), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke),
        typeof(Brush), typeof(Sparkline), new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<Sample>? Samples { get => (IReadOnlyList<Sample>?)GetValue(SamplesProperty); set => SetValue(SamplesProperty, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Samples is not { Count: > 1 } s || ActualWidth <= 0) return;
        var end = s[^1].Time;
        Point At(Sample p) => new(
            ActualWidth * (1 - (end - p.Time).TotalSeconds / WindowSeconds),
            2 + (ActualHeight - 4) * (1 - (Math.Clamp(p.Value, Min, Max) - Min) / (Max - Min)));
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(At(s[0]), false, false);
            c.PolyLineTo([.. s.Skip(1).Select(At)], true, true);
        }
        g.Freeze();
        dc.DrawGeometry(null, new Pen(Stroke, 1.5) { LineJoin = PenLineJoin.Round }, g);
    }
}

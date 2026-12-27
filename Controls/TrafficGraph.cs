using System.Windows;
using System.Windows.Media;

namespace TorControl.Controls;

public readonly record struct TrafficSample(long Download, long Upload);

public sealed class TrafficGraph : FrameworkElement
{
    public const int Capacity = 60;
    private const double MinPeak = 16 * 1024;

    private static readonly Brush DownloadFill = Freeze(new LinearGradientBrush(
        Color.FromArgb(52, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90));
    private static readonly Pen DownloadPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)), 1.4)
    {
        LineJoin = PenLineJoin.Round
    });
    private static readonly Pen UploadPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(215, 125, 220, 140)), 1.2)
    {
        LineJoin = PenLineJoin.Round
    });
    private static readonly Pen BaselinePen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), 1));

    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<TrafficSample>), typeof(TrafficGraph),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<TrafficSample>? Samples
    {
        get => (IReadOnlyList<TrafficSample>?)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var baseline = height - 0.5;
        dc.DrawLine(BaselinePen, new Point(0, baseline), new Point(width, baseline));

        var samples = Samples;
        if (samples == null || samples.Count < 2) return;

        var peak = Math.Max(MinPeak, samples.Max(s => Math.Max(s.Download, s.Upload)) * 1.15);
        var step = width / (Capacity - 1);
        var offset = width - (samples.Count - 1) * step;

        Point At(int index, long value) =>
            new(offset + index * step, baseline - value / peak * (height - 2));

        var download = samples.Select((s, i) => At(i, s.Download)).ToList();
        var upload = samples.Select((s, i) => At(i, s.Upload)).ToList();

        var area = new StreamGeometry();
        using (var context = area.Open())
        {
            context.BeginFigure(new Point(download[0].X, baseline), true, true);
            context.PolyLineTo(download, false, false);
            context.LineTo(new Point(download[^1].X, baseline), false, false);
        }
        area.Freeze();
        dc.DrawGeometry(DownloadFill, null, area);
        dc.DrawGeometry(null, DownloadPen, Line(download));
        dc.DrawGeometry(null, UploadPen, Line(upload));
    }

    private static Geometry Line(List<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], false, false);
            context.PolyLineTo(points.Skip(1).ToList(), true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}

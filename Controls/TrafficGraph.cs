using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TorControl.Controls;

public readonly record struct TrafficSample(long Download, long Upload);

public sealed class TrafficGraph : Control
{
    public const int Capacity = 60;
    private const double MinPeak = 16 * 1024;

    private static readonly IBrush DownloadFill = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(52, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
        }
    }.ToImmutable();
    private static readonly IPen DownloadPen = new Pen(
        new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)).ToImmutable(), 1.4, lineJoin: PenLineJoin.Round).ToImmutable();
    private static readonly IPen UploadPen = new Pen(
        new SolidColorBrush(Color.FromArgb(215, 125, 220, 140)).ToImmutable(), 1.2, lineJoin: PenLineJoin.Round).ToImmutable();
    private static readonly IPen BaselinePen = new Pen(
        new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)).ToImmutable(), 1).ToImmutable();

    public static readonly StyledProperty<IReadOnlyList<TrafficSample>?> SamplesProperty =
        AvaloniaProperty.Register<TrafficGraph, IReadOnlyList<TrafficSample>?>(nameof(Samples));

    static TrafficGraph()
    {
        AffectsRender<TrafficGraph>(SamplesProperty);
    }

    public IReadOnlyList<TrafficSample>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var baseline = height - 0.5;
        context.DrawLine(BaselinePen, new Point(0, baseline), new Point(width, baseline));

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
        using (var geometry = area.Open())
        {
            geometry.BeginFigure(new Point(download[0].X, baseline), true);
            foreach (var point in download) geometry.LineTo(point);
            geometry.LineTo(new Point(download[^1].X, baseline));
            geometry.EndFigure(true);
        }
        context.DrawGeometry(DownloadFill, null, area);
        context.DrawGeometry(null, DownloadPen, Line(download));
        context.DrawGeometry(null, UploadPen, Line(upload));
    }

    private static Geometry Line(List<Point> points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], false);
            for (var i = 1; i < points.Count; i++) context.LineTo(points[i]);
            context.EndFigure(false);
        }
        return geometry;
    }
}

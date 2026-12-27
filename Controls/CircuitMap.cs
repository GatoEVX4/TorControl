using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TorControl.Services;

namespace TorControl.Controls;

public sealed record MapNode(string CountryCode, string Key);

public sealed class CircuitMap : FrameworkElement
{
    private const double MinSpan = 46;
    private const double Padding = 1.7;
    private const int ArcSegments = 28;
    private const double MinNodeGap = 17;

    private static readonly Brush LandBrush = Freeze(new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)));
    private static readonly Brush BorderBrush = Freeze(new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)));
    private static readonly Brush HighlightBrush = Freeze(new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)));
    private static readonly Brush NodeBrush = Freeze(new SolidColorBrush(Color.FromRgb(125, 220, 140)));
    private static readonly Brush HaloBrush = Freeze(new SolidColorBrush(Color.FromArgb(60, 125, 220, 140)));
    private static readonly Pen ArcPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)), 1.5)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    });
    private static readonly Pen ArcGlowPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)), 5)
    {
        StartLineCap = PenLineCap.Round,
        EndLineCap = PenLineCap.Round,
        LineJoin = PenLineJoin.Round
    });

    public static readonly DependencyProperty NodesProperty = DependencyProperty.Register(
        nameof(Nodes), typeof(IReadOnlyList<MapNode>), typeof(CircuitMap),
        new FrameworkPropertyMetadata(null, (d, _) => ((CircuitMap)d).OnNodesChanged()));

    public static readonly DependencyProperty ViewProperty = DependencyProperty.Register(
        nameof(View), typeof(Rect), typeof(CircuitMap),
        new FrameworkPropertyMetadata(Rect.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(CircuitMap),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private List<(Point Location, string Code)> _points = new();
    private string _signature = string.Empty;

    public CircuitMap()
    {
        ClipToBounds = true;
        SizeChanged += (_, _) => MoveView(false);
        IsVisibleChanged += (_, _) => { if (IsVisible) MoveView(false); };
    }

    public IReadOnlyList<MapNode>? Nodes
    {
        get => (IReadOnlyList<MapNode>?)GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    public Rect View
    {
        get => (Rect)GetValue(ViewProperty);
        set => SetValue(ViewProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    private void OnNodesChanged()
    {
        var nodes = Nodes ?? Array.Empty<MapNode>();
        var signature = string.Join('|', nodes.Select(n => n.Key));
        if (signature == _signature) return;
        _signature = signature;

        _points = new List<(Point, string)>();
        foreach (var node in nodes)
        {
            if (WorldMap.TryGetLocation(node.CountryCode, out var location))
                _points.Add((location, node.CountryCode));
        }

        var animate = IsVisible && ActualWidth > 0;
        MoveView(animate);

        var arcs = Math.Max(_points.Count - 1, 0);
        if (animate && arcs > 0)
        {
            var draw = new DoubleAnimation(0, arcs, new Duration(TimeSpan.FromMilliseconds(420 * arcs)))
            {
                BeginTime = TimeSpan.FromMilliseconds(350),
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            Progress = 0;
            BeginAnimation(ProgressProperty, draw);
        }
        else
        {
            BeginAnimation(ProgressProperty, null);
            Progress = arcs;
        }
    }

    private void MoveView(bool animate)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var target = FitView();
        if (animate && !View.IsEmpty)
        {
            var move = new RectAnimation(target, new Duration(TimeSpan.FromMilliseconds(750)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            };
            BeginAnimation(ViewProperty, move, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            BeginAnimation(ViewProperty, null);
            View = target;
        }
    }

    private Rect FitView()
    {
        var aspect = ActualWidth / ActualHeight;
        Rect box;
        if (_points.Count == 0)
        {
            box = WorldMap.Bounds;
        }
        else
        {
            box = new Rect(_points[0].Location, _points[0].Location);
            foreach (var point in _points) box.Union(point.Location);
            var width = Math.Max(box.Width * Padding, MinSpan);
            var height = Math.Max(box.Height * Padding, MinSpan / aspect);
            var center = new Point(box.X + box.Width / 2, box.Y + box.Height / 2);
            box = new Rect(center.X - width / 2, center.Y - height / 2, width, height);
        }

        var fitted = box;
        if (box.Width / box.Height < aspect)
        {
            var width = box.Height * aspect;
            fitted = new Rect(box.X - (width - box.Width) / 2, box.Y, width, box.Height);
        }
        else
        {
            var height = box.Width / aspect;
            fitted = new Rect(box.X, box.Y - (height - box.Height) / 2, box.Width, height);
        }
        return fitted;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var view = View;
        if (view.IsEmpty || view.Width <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;

        var scale = Math.Min(ActualWidth / view.Width, ActualHeight / view.Height);
        var matrix = Matrix.Identity;
        matrix.Translate(-(view.X + view.Width / 2), -(view.Y + view.Height / 2));
        matrix.Scale(scale, scale);
        matrix.Translate(ActualWidth / 2, ActualHeight / 2);

        dc.PushTransform(new MatrixTransform(matrix));
        dc.DrawGeometry(LandBrush, new Pen(BorderBrush, 0.7 / scale), WorldMap.Land);
        foreach (var code in _points.Select(p => p.Code).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (WorldMap.GetCountry(code) is { } country) dc.DrawGeometry(HighlightBrush, null, country);
        }
        dc.Pop();

        if (_points.Count == 0) return;

        var screen = Spread(_points.Select(p => matrix.Transform(p.Location)).ToList());
        var progress = Progress;

        for (var i = 0; i < screen.Count - 1; i++)
        {
            var amount = Math.Clamp(progress - i, 0, 1);
            if (amount <= 0) break;
            var arc = BuildArc(screen[i], screen[i + 1], amount);
            dc.DrawGeometry(null, ArcGlowPen, arc);
            dc.DrawGeometry(null, ArcPen, arc);
        }

        for (var i = 0; i < screen.Count; i++)
        {
            var shown = i == 0 ? 1 : Math.Clamp((progress - (i - 1) - 0.8) / 0.2, 0, 1);
            if (shown <= 0) continue;
            dc.DrawEllipse(HaloBrush, null, screen[i], 7.5 * shown, 7.5 * shown);
            dc.DrawEllipse(NodeBrush, null, screen[i], 3.5 * shown, 3.5 * shown);
        }
    }

    private static List<Point> Spread(List<Point> points)
    {
        var result = new List<Point>(points);
        for (var i = 0; i < points.Count; i++)
        {
            var group = Enumerable.Range(0, points.Count)
                .Where(j => (points[j] - points[i]).Length < MinNodeGap)
                .ToList();
            if (group.Count < 2) continue;

            var center = new Point(group.Average(j => points[j].X), group.Average(j => points[j].Y));
            var index = group.IndexOf(i);
            var axis = points[group[1]] - points[group[0]];
            if (group.Count == 2 && axis.Length > 0.5)
            {
                axis.Normalize();
                result[i] = center + axis * (index == 0 ? -MinNodeGap / 2 : MinNodeGap / 2);
                continue;
            }

            var angle = 2 * Math.PI * index / group.Count - Math.PI / 2;
            result[i] = center + new Vector(Math.Cos(angle), Math.Sin(angle)) * (MinNodeGap * 0.6);
        }
        return result;
    }

    private static Geometry BuildArc(Point from, Point to, double amount)
    {
        var delta = to - from;
        var middle = from + delta / 2;
        var normal = new Vector(delta.Y, -delta.X);
        if (normal.Y > 0) normal = -normal;
        var control = middle + normal * 0.28;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(from, false, false);
            var steps = Math.Max(1, (int)Math.Ceiling(ArcSegments * amount));
            for (var s = 1; s <= steps; s++)
            {
                var t = Math.Min(amount, (double)s / ArcSegments);
                var inverse = 1 - t;
                var x = inverse * inverse * from.X + 2 * inverse * t * control.X + t * t * to.X;
                var y = inverse * inverse * from.Y + 2 * inverse * t * control.Y + t * t * to.Y;
                context.LineTo(new Point(x, y), true, true);
            }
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

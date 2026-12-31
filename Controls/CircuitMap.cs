using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using TorControl.Services;

namespace TorControl.Controls;

public sealed record MapNode(string CountryCode, string Key);

public sealed class CircuitMap : Control
{
    private const double MinSpan = 46;
    private const double Padding = 1.7;
    private const int ArcSegments = 28;
    private const double MinNodeGap = 17;
    private const double ViewMilliseconds = 750;
    private const double ArcDelayMilliseconds = 350;
    private const double ArcMilliseconds = 420;

    private static readonly IBrush LandBrush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255)).ToImmutable();
    private static readonly IBrush BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)).ToImmutable();
    private static readonly IBrush HighlightBrush = new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)).ToImmutable();
    private static readonly IBrush NodeBrush = new SolidColorBrush(Color.FromRgb(125, 220, 140)).ToImmutable();
    private static readonly IBrush HaloBrush = new SolidColorBrush(Color.FromArgb(60, 125, 220, 140)).ToImmutable();
    private static readonly IPen ArcPen = new Pen(new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)).ToImmutable(), 1.5,
        lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round).ToImmutable();
    private static readonly IPen ArcGlowPen = new Pen(new SolidColorBrush(Color.FromArgb(34, 255, 255, 255)).ToImmutable(), 5,
        lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round).ToImmutable();

    public static readonly StyledProperty<IReadOnlyList<MapNode>?> NodesProperty =
        AvaloniaProperty.Register<CircuitMap, IReadOnlyList<MapNode>?>(nameof(Nodes));

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private List<(Point Location, string Code)> _points = new();
    private string _signature = string.Empty;
    private Rect _view;
    private Rect _viewFrom;
    private Rect _viewTo;
    private double _viewStart = double.NaN;
    private double _progress;
    private double _progressStart = double.NaN;
    private bool _frameRequested;

    public CircuitMap()
    {
        ClipToBounds = true;
    }

    public IReadOnlyList<MapNode>? Nodes
    {
        get => GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == NodesProperty)
            OnNodesChanged();
        else if (change.Property == BoundsProperty || change.Property == IsVisibleProperty)
            MoveView(false);
    }

    private bool CanAnimate => IsEffectivelyVisible && Bounds.Width > 0 && TopLevel.GetTopLevel(this) != null;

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

        var animate = CanAnimate;
        MoveView(animate);

        var arcs = Math.Max(_points.Count - 1, 0);
        if (animate && arcs > 0)
        {
            _progress = 0;
            _progressStart = _clock.Elapsed.TotalMilliseconds;
            RequestFrame();
        }
        else
        {
            _progressStart = double.NaN;
            _progress = arcs;
        }
        InvalidateVisual();
    }

    private void MoveView(bool animate)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var target = FitView();
        if (animate && _view.Width > 0)
        {
            _viewFrom = _view;
            _viewTo = target;
            _viewStart = _clock.Elapsed.TotalMilliseconds;
            RequestFrame();
        }
        else
        {
            _viewStart = double.NaN;
            _view = target;
        }
        InvalidateVisual();
    }

    private void RequestFrame()
    {
        if (_frameRequested) return;
        var top = TopLevel.GetTopLevel(this);
        if (top == null)
        {
            Finish();
            return;
        }
        _frameRequested = true;
        top.RequestAnimationFrame(_ =>
        {
            _frameRequested = false;
            Advance();
        });
    }

    private void Finish()
    {
        if (!double.IsNaN(_viewStart)) _view = _viewTo;
        _viewStart = double.NaN;
        _progressStart = double.NaN;
        _progress = Math.Max(_points.Count - 1, 0);
        InvalidateVisual();
    }

    private void Advance()
    {
        if (!CanAnimate)
        {
            Finish();
            return;
        }

        var now = _clock.Elapsed.TotalMilliseconds;
        var running = false;

        if (!double.IsNaN(_viewStart))
        {
            var t = Math.Clamp((now - _viewStart) / ViewMilliseconds, 0, 1);
            var eased = t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
            _view = new Rect(
                Lerp(_viewFrom.X, _viewTo.X, eased), Lerp(_viewFrom.Y, _viewTo.Y, eased),
                Lerp(_viewFrom.Width, _viewTo.Width, eased), Lerp(_viewFrom.Height, _viewTo.Height, eased));
            if (t >= 1) _viewStart = double.NaN;
            else running = true;
        }

        if (!double.IsNaN(_progressStart))
        {
            var arcs = Math.Max(_points.Count - 1, 0);
            var t = arcs == 0 ? 1 : Math.Clamp((now - _progressStart - ArcDelayMilliseconds) / (ArcMilliseconds * arcs), 0, 1);
            _progress = arcs * (-(Math.Cos(Math.PI * t) - 1) / 2);
            if (t >= 1) _progressStart = double.NaN;
            else running = true;
        }

        InvalidateVisual();
        if (running) RequestFrame();
    }

    private static double Lerp(double from, double to, double amount) => from + (to - from) * amount;

    private Rect FitView()
    {
        var aspect = Bounds.Width / Bounds.Height;
        Rect box;
        if (_points.Count == 0)
        {
            box = WorldMap.Bounds;
        }
        else
        {
            double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
            foreach (var (location, _) in _points)
            {
                left = Math.Min(left, location.X);
                right = Math.Max(right, location.X);
                top = Math.Min(top, location.Y);
                bottom = Math.Max(bottom, location.Y);
            }
            var width = Math.Max((right - left) * Padding, MinSpan);
            var height = Math.Max((bottom - top) * Padding, MinSpan / aspect);
            box = new Rect((left + right) / 2 - width / 2, (top + bottom) / 2 - height / 2, width, height);
        }

        if (box.Width / box.Height < aspect)
        {
            var width = box.Height * aspect;
            return new Rect(box.X - (width - box.Width) / 2, box.Y, width, box.Height);
        }
        var fittedHeight = box.Width / aspect;
        return new Rect(box.X, box.Y - (fittedHeight - box.Height) / 2, box.Width, fittedHeight);
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (_view.Width <= 0 || width <= 0 || height <= 0) return;

        var scale = Math.Min(width / _view.Width, height / _view.Height);
        var matrix = Matrix.CreateTranslation(-(_view.X + _view.Width / 2), -(_view.Y + _view.Height / 2))
            * Matrix.CreateScale(scale, scale)
            * Matrix.CreateTranslation(width / 2, height / 2);

        using (context.PushTransform(matrix))
        {
            context.DrawGeometry(LandBrush, new Pen(BorderBrush, 0.7 / scale), WorldMap.Land);
            foreach (var code in _points.Select(p => p.Code).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (WorldMap.GetCountry(code) is { } country) context.DrawGeometry(HighlightBrush, null, country);
            }
        }

        if (_points.Count == 0) return;

        var screen = Spread(_points.Select(p => p.Location.Transform(matrix)).ToList());
        var progress = _progress;

        for (var i = 0; i < screen.Count - 1; i++)
        {
            var amount = Math.Clamp(progress - i, 0, 1);
            if (amount <= 0) break;
            var arc = BuildArc(screen[i], screen[i + 1], amount);
            context.DrawGeometry(null, ArcGlowPen, arc);
            context.DrawGeometry(null, ArcPen, arc);
        }

        for (var i = 0; i < screen.Count; i++)
        {
            var shown = i == 0 ? 1 : Math.Clamp((progress - (i - 1) - 0.8) / 0.2, 0, 1);
            if (shown <= 0) continue;
            context.DrawEllipse(HaloBrush, null, screen[i], 7.5 * shown, 7.5 * shown);
            context.DrawEllipse(NodeBrush, null, screen[i], 3.5 * shown, 3.5 * shown);
        }
    }

    private static List<Point> Spread(List<Point> points)
    {
        var result = new List<Point>(points);
        for (var i = 0; i < points.Count; i++)
        {
            var group = Enumerable.Range(0, points.Count)
                .Where(j => Distance(points[j], points[i]) < MinNodeGap)
                .ToList();
            if (group.Count < 2) continue;

            var center = new Point(group.Average(j => points[j].X), group.Average(j => points[j].Y));
            var index = group.IndexOf(i);
            var axis = points[group[1]] - points[group[0]];
            var length = Math.Sqrt(axis.X * axis.X + axis.Y * axis.Y);
            if (group.Count == 2 && length > 0.5)
            {
                var direction = index == 0 ? -MinNodeGap / 2 : MinNodeGap / 2;
                result[i] = new Point(center.X + axis.X / length * direction, center.Y + axis.Y / length * direction);
                continue;
            }

            var angle = 2 * Math.PI * index / group.Count - Math.PI / 2;
            result[i] = new Point(center.X + Math.Cos(angle) * MinNodeGap * 0.6, center.Y + Math.Sin(angle) * MinNodeGap * 0.6);
        }
        return result;
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Geometry BuildArc(Point from, Point to, double amount)
    {
        var dx = to.X - from.X;
        var dy = to.Y - from.Y;
        var normalX = dy;
        var normalY = -dx;
        if (normalY > 0)
        {
            normalX = -normalX;
            normalY = -normalY;
        }
        var controlX = from.X + dx / 2 + normalX * 0.28;
        var controlY = from.Y + dy / 2 + normalY * 0.28;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(from, false);
            var steps = Math.Max(1, (int)Math.Ceiling(ArcSegments * amount));
            for (var s = 1; s <= steps; s++)
            {
                var t = Math.Min(amount, (double)s / ArcSegments);
                var inverse = 1 - t;
                var x = inverse * inverse * from.X + 2 * inverse * t * controlX + t * t * to.X;
                var y = inverse * inverse * from.Y + 2 * inverse * t * controlY + t * t * to.Y;
                context.LineTo(new Point(x, y));
            }
            context.EndFigure(false);
        }
        return geometry;
    }
}

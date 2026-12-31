using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Media;

namespace TorControl.Services;

public static class WorldMap
{
    private const double MaxLatitude = 80;
    private const double MinLatitude = -58;

    private static readonly Lazy<Data> Loaded = new(Load);

    public static Geometry Land => Loaded.Value.Land;

    public static Rect Bounds { get; } = new(
        new Point(-180, Project(0, MaxLatitude).Y),
        new Point(180, Project(0, MinLatitude).Y));

    public static Geometry? GetCountry(string code) =>
        Loaded.Value.Countries.TryGetValue(code, out var geometry) ? geometry : null;

    public static bool TryGetLocation(string code, out Point location) =>
        Loaded.Value.Centroids.TryGetValue(code, out location);

    public static Point Project(double longitude, double latitude)
    {
        var radians = Math.Clamp(latitude, -85, 85) * Math.PI / 180;
        var y = Math.Log(Math.Tan(Math.PI / 4 + radians / 2)) * 180 / Math.PI;
        return new Point(longitude, -y);
    }

    private static Data Load()
    {
        var centroids = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        var rings = new Dictionary<string, List<Point[]>>(StringComparer.OrdinalIgnoreCase);

        using var stream = typeof(WorldMap).Assembly.GetManifestResourceStream("world.dat");
        if (stream != null)
        {
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) continue;

                if (parts[0].StartsWith('@'))
                {
                    centroids[parts[0][1..]] = Project(Parse(parts[1]), Parse(parts[2]));
                    continue;
                }

                var ring = new Point[parts.Length - 1];
                for (var i = 1; i < parts.Length; i++)
                {
                    var comma = parts[i].IndexOf(',');
                    ring[i - 1] = Project(Parse(parts[i][..comma]), Parse(parts[i][(comma + 1)..]));
                }
                if (!rings.TryGetValue(parts[0], out var list)) rings[parts[0]] = list = new List<Point[]>();
                list.Add(ring);
            }
        }

        var countries = rings.ToDictionary(p => p.Key, p => Build(p.Value), StringComparer.OrdinalIgnoreCase);
        return new Data(Build(rings.Values.SelectMany(r => r)), countries, centroids);
    }

    private static double Parse(string value) => int.Parse(value, CultureInfo.InvariantCulture) / 100.0;

    private static Geometry Build(IEnumerable<Point[]> rings)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.SetFillRule(FillRule.NonZero);
            foreach (var ring in rings)
            {
                context.BeginFigure(ring[0], true);
                for (var i = 1; i < ring.Length; i++) context.LineTo(ring[i]);
                context.EndFigure(true);
            }
        }
        return geometry;
    }

    private sealed record Data(Geometry Land, Dictionary<string, Geometry> Countries, Dictionary<string, Point> Centroids);
}

using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TorControl.Services;

public static partial class BridgeConfig
{
    public const string None = "none";
    public const string Obfs4 = "obfs4";
    public const string Snowflake = "snowflake";
    public const string Custom = "custom";

    private const string PluginFolder = "pluggable_transports";
    private static readonly string ExeSuffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;

    private static readonly string[] DefaultPlugins =
    {
        "ClientTransportPlugin meek_lite,obfs2,obfs3,obfs4,scramblesuit,webtunnel exec ${pt_path}lyrebird" + ExeSuffix,
        "ClientTransportPlugin snowflake exec ${pt_path}lyrebird" + ExeSuffix
    };

    private static readonly HashSet<string> Transports = new(StringComparer.OrdinalIgnoreCase)
    {
        "meek_lite", "obfs2", "obfs3", "obfs4", "scramblesuit", "webtunnel", "snowflake"
    };

    [GeneratedRegex(@"^(?:(?<transport>[A-Za-z][A-Za-z0-9_]*)\s+)?(?:\[[0-9A-Fa-f:]+\]|\d{1,3}(?:\.\d{1,3}){3}):\d{1,5}(?:\s+[\x21-\x7E]+)*$")]
    private static partial Regex BridgeLineRegex();

    public static bool IsEnabled(string mode) => Normalize(mode) != None;

    public static string Normalize(string? mode) => mode switch
    {
        Obfs4 or Snowflake or Custom => mode,
        _ => None
    };

    public static IReadOnlyList<string> ParseCustom(string? text)
    {
        var lines = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Bridge ", StringComparison.OrdinalIgnoreCase)) line = line[7..].Trim();
            if (line.Length == 0) continue;

            var match = BridgeLineRegex().Match(line);
            if (!match.Success)
                throw new InvalidOperationException($"This is not a valid bridge line: {Shorten(line)}");
            var transport = match.Groups["transport"].Value;
            if (transport.Length > 0 && !Transports.Contains(transport))
                throw new InvalidOperationException($"The \"{transport}\" transport is not supported.");
            lines.Add(line);
        }
        if (lines.Count == 0) throw new InvalidOperationException("Enter at least one bridge line.");
        return lines;
    }

    public static string BuildTorrc(string mode, string? customBridges, string torExe)
    {
        mode = Normalize(mode);
        if (mode == None) return string.Empty;

        var pluginDir = Path.Combine(Path.GetDirectoryName(torExe)!, PluginFolder);
        if (!File.Exists(Path.Combine(pluginDir, OperatingSystem.IsWindows() ? "lyrebird.exe" : "lyrebird")))
            throw new InvalidOperationException("This Tor bundle does not include the bridge transports.");

        JsonElement? config = null;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(pluginDir, "pt_config.json")));
            config = document.RootElement.Clone();
        }
        catch (Exception ex)
        {
            AppLog.Write("Could not read pt_config.json: " + ex.Message);
        }

        var plugins = new List<string>();
        if (config is { } root && root.TryGetProperty("pluggableTransports", out var transports))
        {
            foreach (var name in new[] { "lyrebird", "snowflake" })
            {
                if (transports.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } line)
                    plugins.Add(line);
            }
        }
        if (plugins.Count == 0) plugins.AddRange(DefaultPlugins);

        IReadOnlyList<string> bridges;
        if (mode == Custom)
        {
            bridges = ParseCustom(customBridges);
        }
        else
        {
            var builtIn = new List<string>();
            if (config is { } loaded && loaded.TryGetProperty("bridges", out var all) && all.TryGetProperty(mode, out var list))
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (item.GetString() is { Length: > 0 } line && BridgeLineRegex().IsMatch(line)) builtIn.Add(line);
                }
            }
            if (builtIn.Count == 0)
                throw new InvalidOperationException($"This Tor bundle has no built-in {mode} bridges.");
            bridges = builtIn;
        }

        var sb = new StringBuilder();
        sb.AppendLine("UseBridges 1");
        foreach (var plugin in plugins)
            sb.AppendLine(plugin.Replace("${pt_path}", PluginFolder + Path.DirectorySeparatorChar).ReplaceLineEndings(" "));
        foreach (var bridge in bridges)
            sb.AppendLine("Bridge " + bridge);
        return sb.ToString();
    }

    private static string Shorten(string line) => line.Length > 48 ? line[..48] + "…" : line;
}

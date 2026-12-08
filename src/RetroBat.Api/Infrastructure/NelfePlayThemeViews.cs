using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Infrastructure;

internal sealed record ThemeRegion(double X, double Y, double W, double H)
{
    public RectangleF Map(RectangleF bounds) => new(
        bounds.Left + (float)X * bounds.Width, bounds.Top + (float)Y * bounds.Height,
        (float)W * bounds.Width, (float)H * bounds.Height);
}

/// <summary>A partial view in the current ES theme. Each renderer supplies its own built-in defaults.</summary>
internal sealed class NelfePlayViewStyle
{
    public static NelfePlayViewStyle Empty { get; } = new(default);
    private readonly JsonElement _data;
    private readonly IReadOnlyDictionary<string, string>? _palette;
    internal NelfePlayViewStyle(JsonElement data, IReadOnlyDictionary<string, string>? palette = null) => (_data, _palette) = (data, palette);

    private JsonElement Member(string group, string key)
    {
        if (_data.ValueKind == JsonValueKind.Object && _data.TryGetProperty(group, out var bag) &&
            bag.ValueKind == JsonValueKind.Object && bag.TryGetProperty(key, out var member)) return member;
        return default;
    }

    public string Color(string role, string fallback)
    {
        var item = Member("colors", role);
        var value = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
        if (value is { Length: > 3 } && value.StartsWith("${", StringComparison.Ordinal) && value.EndsWith('}'))
            value = _palette?.GetValueOrDefault(value[2..^1]);
        if (value is not { Length: 6 or 8 } || !value.All(char.IsAsciiHexDigit)) return fallback;
        return (value.Length == 6 ? value + "FF" : value).ToUpperInvariant();
    }

    public Color DrawingColor(string role, Color fallback)
    {
        var hex = Color(role, "");
        if (hex.Length != 8) return fallback;
        var rgba = uint.Parse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return System.Drawing.Color.FromArgb((int)(rgba & 255), (int)(rgba >> 24),
            (int)((rgba >> 16) & 255), (int)((rgba >> 8) & 255));
    }

    public double Number(string role, double fallback, double min, double max)
    {
        var item = Member("numbers", role);
        return item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var n) &&
            double.IsFinite(n) && n >= min && n <= max ? n : fallback;
    }

    public bool Flag(string role, bool fallback) => Member("flags", role).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => fallback
    };

    public ThemeRegion? Region(string role)
    {
        var r = Member("regions", role);
        if (r.ValueKind != JsonValueKind.Object) return null;
        bool Fraction(string key, out double n)
        {
            n = 0;
            return r.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.Number &&
                item.TryGetDouble(out n) && n is >= 0 and <= 1;
        }
        return Fraction("x", out var x) && Fraction("y", out var y) &&
            Fraction("w", out var w) && Fraction("h", out var h) && w > 0 && h > 0 &&
            x + w <= 1.000000001 && y + h <= 1.000000001 ? new(x, y, w, h) : null;
    }
}

internal static class NelfePlayThemeViews
{
    private static readonly NelfePlayThemeCatalog Active = new(RetroBatPaths.EmulationStationThemesRoot,
        RetroBatPaths.EmulationStationSettingsPath, TimeProvider.System);

    public static NelfePlayViewStyle Get(string viewId) => Active.Get(viewId);

    internal static bool ValidView(string id) => id is { Length: > 0 and <= 64 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static NelfePlayViewStyle Load(string themeDirectory, string viewId)
        => Load(themeDirectory, viewId, ReadPalette(themeDirectory, ""));

    internal static IReadOnlyDictionary<string, string>? ReadPalette(string directory, string colorSet)
    {
        // Carbon defines its default in theme.xml and its selectable palettes as local includes.
        // A theme without this convention keeps each renderer’s built-in accent.
        try
        {
            var theme = XDocument.Load(Path.Combine(directory, "theme.xml")).Root;
            if (theme is null) return null;
            var palette = new Dictionary<string, string>(StringComparer.Ordinal);
            void AddVariables(XElement? xml)
            {
                foreach (var entry in xml?.Elements("variables").Elements() ?? Enumerable.Empty<XElement>())
                {
                    var value = entry.Value.Trim();
                    if (value is { Length: 6 or 8 } && value.All(char.IsAsciiHexDigit)) palette[entry.Name.LocalName] = value;
                }
            }
            AddVariables(theme);
            var subset = theme.Descendants("subset").FirstOrDefault(e => (string?)e.Attribute("name") == "colorset");
            var element = string.IsNullOrEmpty(colorSet) ? subset?.Elements("include").FirstOrDefault()
                : subset?.Elements("include").FirstOrDefault(e => (string?)e.Attribute("name") == colorSet);
            if (element is null) return palette;
            var relative = element.Value.Trim();
            var full = Path.GetFullPath(Path.Combine(directory, relative));
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(relative) ||
                !Path.GetExtension(full).Equals(".xml", StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                return palette;
            AddVariables(XDocument.Load(full).Root);
            return palette;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException or ArgumentException or NotSupportedException) { return null; }
    }

    internal static NelfePlayViewStyle Load(string themeDirectory, string viewId, IReadOnlyDictionary<string, string>? palette)
    {
        if (!ValidView(viewId)) return NelfePlayViewStyle.Empty;
        var path = Path.Combine(themeDirectory, "nelfeplay", viewId + ".json");
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 65536) return NelfePlayViewStyle.Empty;
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var n) && n == 1
                ? new(root.Clone(), palette) : NelfePlayViewStyle.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return NelfePlayViewStyle.Empty;
        }
    }
}

/// <summary>Poll metadata at most once per second, including when a surface repaints at 60 Hz.</summary>
internal sealed class NelfePlayThemeCatalog(string themesRoot, string settingsFile, TimeProvider clock)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly object _sync = new();
    private string _set = "";
    private string _colorSet = "";
    private IReadOnlyDictionary<string,string>? _palette;
    private (long, long) _settingsStamp = (-1, -1);
    private long? _checkedSettings;
    private sealed record Cached(long Checked, (long, long) Stamp, NelfePlayViewStyle Style);
    private readonly Dictionary<string, Cached> _views = new(StringComparer.Ordinal);

    internal NelfePlayViewStyle Get(string id)
    {
        if (!NelfePlayThemeViews.ValidView(id)) return NelfePlayViewStyle.Empty;
        lock (_sync)
        {
            var now = clock.GetTimestamp();
            if (_checkedSettings is null || clock.GetElapsedTime(_checkedSettings.Value, now) >= Interval)
            {
                _checkedSettings = now;
                var stamp = Stamp(settingsFile);
                if (stamp != _settingsStamp)
                {
                    var (set, colors) = ReadSelection();
                    if (set != _set || colors != _colorSet)
                    {
                        (_set, _colorSet) = (set, colors);
                        _views.Clear();
                        _palette = set.Length == 0 ? null : NelfePlayThemeViews.ReadPalette(Path.Combine(themesRoot, set), colors);
                    }
                    _settingsStamp = stamp;
                }
            }

            if (_set.Length == 0) return NelfePlayViewStyle.Empty;
            _views.TryGetValue(id, out var cached);
            if (cached is not null && clock.GetElapsedTime(cached.Checked, now) < Interval) return cached.Style;
            var directory = Path.Combine(themesRoot, _set);
            var fileStamp = Stamp(Path.Combine(directory, "nelfeplay", id + ".json"));
            var style = cached is not null && cached.Stamp == fileStamp ? cached.Style :
                fileStamp == default ? NelfePlayViewStyle.Empty : NelfePlayThemeViews.Load(directory, id, _palette);
            _views[id] = new(now, fileStamp, style);
            return style;
        }
    }

    private static (long, long) Stamp(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists ? (info.LastWriteTimeUtc.Ticks, info.Length) : default;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    private (string Set, string Palette) ReadSelection()
    {
        string set = "es-theme-carbon", colors = "";
        try
        {
            using var stream = File.Open(settingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var xml = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                ConformanceLevel = ConformanceLevel.Fragment });
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element) continue;
                var key = xml.GetAttribute("name");
                if (key == "ThemeColorSet") colors = xml.GetAttribute("value")?.Trim() ?? "";
                else if (key == "ThemeSet")
                {
                    var name = xml.GetAttribute("value")?.Trim();
                    if (!string.IsNullOrEmpty(name))
                        set = name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                            !name.Contains('/') && !name.Contains('\\') ? name : "";
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException) { return ("", ""); }
        return (set, colors);
    }
}

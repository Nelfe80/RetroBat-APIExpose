using System.Drawing;
using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class NelfePlayThemeCatalogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private sealed class ManualClock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }
    private string WriteView(string theme, string json)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, theme, "nelfeplay")).FullName;
        var path = Path.Combine(dir, "reacts.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void Reacts_follows_the_active_theme_and_refreshes_after_a_local_edit_or_removal()
    {
        const string carbon = """{"version":1,"colors":{"foreground":"A01020"}}""";
        const string custom = """{"version":1,"colors":{"foreground":"DE8A0080"}}""";
        WriteView("es-theme-carbon", carbon);
        var customView = WriteView("Arcade", custom);
        var settings = Path.Combine(_root, "es_settings.cfg");
        var clock = new ManualClock();
        var catalog = new NelfePlayThemeCatalog(_root, settings, clock);
        Assert.Equal("A01020FF", catalog.Get("reacts").Color("foreground", ""));
        File.WriteAllText(settings, "<config><string name='ThemeSet' value='Arcade' /></config>");
        clock.Seconds++;
        Assert.Equal(Color.FromArgb(128, 222, 138, 0), catalog.Get("reacts").DrawingColor("foreground", Color.Empty));
        File.WriteAllText(customView, carbon);
        clock.Seconds++;
        Assert.Equal("A01020FF", catalog.Get("reacts").Color("foreground", ""));
        File.Delete(customView);
        clock.Seconds++;
        Assert.Same(NelfePlayViewStyle.Empty, catalog.Get("reacts"));
    }

    [Fact]
    public void Each_incorrect_property_preserves_the_original_rendering()
    {
        WriteView("a", """{"version":1,"colors":{"text":"bad","accent":"aabbccff"},"flags":{"enabled":true},"numbers":{"width":1001},"regions":{"good":{"x":0.5,"y":0,"w":0.5,"h":0.5},"bad":{"x":0.9,"y":0.2,"w":0.5,"h":0.5}}}""");
        var style = NelfePlayThemeViews.Load(Path.Combine(_root,"a"), "reacts");
        Assert.Equal("AABBCCFF", style.Color("accent","000000FF"));
        Assert.Equal(Color.CornflowerBlue, style.DrawingColor("text", Color.CornflowerBlue));
        Assert.Equal(48, style.Number("width", 48, 25, 75));
        Assert.True(style.Flag("enabled", false));
        Assert.Null(style.Region("bad"));
        Assert.Equal(new RectangleF(110, 20, 100, 50), style.Region("good")!.Map(new RectangleF(10,20,200,100)));
    }

    [Fact]
    public void Carbon_uses_the_first_colorset_then_follows_the_user_selected_colorset()
    {
        var file = WriteView("es-theme-carbon", """{"version":1,"colors":{"accent":"${baseColor}","group":"${groupColor}"}}""");
        var dir = Directory.GetParent(Path.GetDirectoryName(file)!)!.FullName;
        File.WriteAllText(Path.Combine(dir,"theme.xml"), """<theme><variables><groupColor>A1B2C3</groupColor></variables><subset name="colorset"><include name="blue">blue.xml</include><include name="red">red.xml</include></subset></theme>""");
        File.WriteAllText(Path.Combine(dir,"blue.xml"), "<theme><variables><baseColor>3675CA</baseColor></variables></theme>");
        File.WriteAllText(Path.Combine(dir,"red.xml"), "<theme><variables><baseColor>8B0000</baseColor></variables></theme>");
        var settings = Path.Combine(_root, "es_settings.cfg");
        var clock = new ManualClock();
        var catalog = new NelfePlayThemeCatalog(_root, settings, clock);
        Assert.Equal("3675CAFF", catalog.Get("reacts").Color("accent", ""));
        File.WriteAllText(settings, "<config><string value='red' name='ThemeColorSet'/></config>");
        clock.Seconds++;
        Assert.Equal("8B0000FF", catalog.Get("reacts").Color("accent",""));
        Assert.Equal("A1B2C3FF", catalog.Get("reacts").Color("group",""));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":2}")]
    [InlineData("[]")]
    public void Unknown_format_and_missing_modules_have_an_empty_style(string raw)
    {
        WriteView("a", raw);
        var dir = Path.Combine(_root,"a");
        Assert.Same(NelfePlayViewStyle.Empty, NelfePlayThemeViews.Load(dir,"reacts"));
        Assert.Same(NelfePlayViewStyle.Empty, NelfePlayThemeViews.Load(dir,"missing"));
    }

    public void Dispose() => Directory.Delete(_root, true);
}

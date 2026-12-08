using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class InGamePanelThemeTests
{
    [Theory]
    [InlineData(StylesDesEcrans.Combat, "versus-ingame", 2)]
    [InlineData(StylesDesEcrans.Coop, "multiplayer-ingame", 4)]
    public void Carbon_bezel_keeps_the_game_transparent_and_the_seats_in_their_rails(string type, string view, int count)
    {
        Assert.Equal(view, PanneauxEnJeu.VueDuTheme(type));
        var style = NelfePlayThemeViews.Load(CarbonFolder(), view);
        Assert.NotNull(style.Region("leftPlayer"));
        Assert.NotNull(style.Region("rightPlayer"));
        const int width = 1280, height = 720;
        var bands = PanneauxEnJeu.Calculer(width, height, MultiplayerDecor.FormatArcade)!;
        var names = new[] { "NELFE", "AKIRA", "NOVA", "MILO" };
        var players = Enumerable.Range(1, count).Select(i =>
            new PanneauxEnJeu.Joueur(i, names[i - 1], "", null, count == 2 ? "A" : "", count == 2 ? "1 842" : "",
                count == 2 ? .75 : null, 22 + i * 3, count == 2 ? 97 : null, count == 2 ? 3 : null)).ToArray();

        using var painted = PanneauxEnJeu.DessinerAvecTheme(style, width, height, bands, type, null, players);
        using var classic = PanneauxEnJeu.DessinerAvecTheme(NelfePlayViewStyle.Empty, width, height, bands, type, null, players);
        Assert.NotEqual(classic.GetPixel(1, 1), painted.GetPixel(1, 1));

        // Inspect every pixel in the game hole. The seat markers are measured away from the colored borders.
        var bits = painted.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var row = new int[width];
            var ink = new int[count];
            var seatText = style.DrawingColor("player", Color.Empty);
            Assert.Equal(Color.White.ToArgb(), seatText.ToArgb());
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), row, 0, width);
                var covered = Array.FindIndex(row, bands.Gauche, bands.Jeu, v => (v >>> 24) != 0);
                if (covered >= 0)
                    Assert.Fail($"The game viewport must stay transparent at ({covered},{y}), found ARGB {row[covered]:X8}");
                for (var i = 0; i < count; i++)
                {
                    if (count > 2 && ((y < height / 2) != (i < 2))) continue;
                    var left = i % 2 == 0 ? 8 : width - bands.Droite + 10;
                    var right = i % 2 == 0 ? bands.Gauche - 10 : width - 8;
                    for (var x = left; x < right; x++)
                        if (row[x] == seatText.ToArgb()) ink[i]++;
                }
            }
            Assert.All(ink, n => Assert.True(n >= 8, "The player's ink should be visible in the correct seat"));
        }
        finally { painted.UnlockBits(bits); }

        var directory = Path.Combine(Path.GetTempPath(), "carbon-bezel-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.True(MultiplayerDecor.Ecrire("nes", "Pair.nes", painted, bands, directory));
            var stem = Path.Combine(directory, "games", "nes", "Pair");
            Assert.True(File.Exists(stem + ".png"));
            using var info = JsonDocument.Parse(File.ReadAllText(stem + ".info"));
            Assert.Equal(bands.Gauche, info.RootElement.GetProperty("left").GetInt32());
            Assert.Equal(bands.Droite, info.RootElement.GetProperty("right").GetInt32());
            Assert.Equal(width, info.RootElement.GetProperty("width").GetInt32());
            Assert.Equal(height, info.RootElement.GetProperty("height").GetInt32());
            var evidence = Environment.GetEnvironmentVariable("NELFEPLAY_THEME_EVIDENCE");
            if (!string.IsNullOrWhiteSpace(evidence))
            {
                Directory.CreateDirectory(evidence);
                var output = count == 2 ? "ingame-versus" : "ingame-multiplayer";
                foreach (var extension in new[] { ".png", ".info" })
                    File.Copy(stem + extension, Path.Combine(evidence, output + extension), true);
            }
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void A_coop_players_name_changes_only_in_that_players_quadrant_even_with_one_ink()
    {
        const int w = 1280, h = 720;
        var bands = PanneauxEnJeu.Calculer(w, h, MultiplayerDecor.FormatArcade)!;
        var style = NelfePlayThemeViews.Load(CarbonFolder(), "multiplayer-ingame");
        var seats = Enumerable.Range(1, 4).Select(i => new PanneauxEnJeu.Joueur(i, "NOVA", "", null, "", "", null, null)).ToArray();
        using var first = PanneauxEnJeu.DessinerAvecTheme(style, w, h, bands, StylesDesEcrans.Coop, null, seats);
        for (var i = 0; i < seats.Length; i++)
        {
            var other = seats.ToArray();
            other[i] = seats[i] with { Pseudo = "MIKI" };
            using var next = PanneauxEnJeu.DessinerAvecTheme(style, w, h, bands, StylesDesEcrans.Coop, null, other);
            var selected = new Rectangle(i % 2 == 0 ? 0 : w - bands.Droite, i < 2 ? 0 : h / 2,
                i % 2 == 0 ? bands.Gauche : bands.Droite, h / 2);
            var changes = 0;
            for (int y = 0; y < h; y += 3)
            for (int x = 0; x < w; x += 3)
            {
                if (x >= bands.Gauche && x < w - bands.Droite) continue;
                if (first.GetPixel(x, y) == next.GetPixel(x, y)) continue;
                Assert.True(selected.Contains(x, y), $"P{i + 1} changed another player's card at {x},{y}");
                changes++;
            }
            Assert.True(changes > 8, $"The new P{i + 1} nickname must be visible");
        }
    }

    [Fact]
    public void Selection_and_edge_follow_the_active_palette_on_the_same_coop_rail()
    {
        const int w = 1280, h = 720;
        var bands = PanneauxEnJeu.Calculer(w, h, MultiplayerDecor.FormatArcade)!;
        var palettes = new[]
        {
            (Accent: "A4A4A4", End: "505050", Group: "FFFFFF"), // Carbon Gray
            (Accent: "3675CA", End: "00205B", Group: "5178C3")  // Carbon Blue
        };
        var samples = new List<Color>();
        foreach (var p in palettes)
        {
            var palette = new Dictionary<string, string> { ["baseColor"] = p.Accent, ["gradientEndColor"] = p.End, ["groupColor"] = p.Group };
            var view = NelfePlayThemeViews.Load(CarbonFolder(), "multiplayer-ingame", palette);
            using var bitmap = PanneauxEnJeu.DessinerAvecTheme(view, w, h, bands, StylesDesEcrans.Coop, null,
                [new(1, "ADA", "", null, "", "", null, null)]);
            Assert.Equal(TraitsDesEcrans.Hex(p.Accent).ToArgb(), bitmap.GetPixel(bands.Gauche - 2, h / 2).ToArgb());
            // Near the left of the selection, far from the centered P1 letters and outline.
            samples.Add(bitmap.GetPixel(14, 35));
        }
        Assert.True(samples[0].R == samples[0].G && samples[0].G == samples[0].B, "Gray uses neutral selection ink");
        Assert.True(samples[1].B - samples[1].R > 50, "Blue recolors the same part of the selection");
    }

    [Fact]
    public void A_theme_can_position_each_player_card_independently_without_moving_the_game()
    {
        using var json = JsonDocument.Parse("""
            {"regions":{
                "leftPlayer":{"x":0,"y":0.55,"w":1,"h":0.45},
                "rightPlayer":{"x":0,"y":0,"w":1,"h":0.45}},
             "colors":{"text":"E506B5FF"}}
            """);
        var theme = new NelfePlayViewStyle(json.RootElement);
        var bands = PanneauxEnJeu.Calculer(1280, 720, MultiplayerDecor.FormatArcade)!;
        using var image = PanneauxEnJeu.DessinerAvecTheme(theme, 1280, 720, bands, StylesDesEcrans.Combat, null,
            [new(1, "NELFE", "", null, "", "", null, null), new(2, "AKIRA", "", null, "", "", null, null)]);
        var ink = Color.FromArgb(229, 6, 181).ToArgb();
        bool HasName(int firstX, int lastX, int firstY, int lastY)
        {
            for (var y = firstY; y < lastY; y += 2)
                for (var x = firstX; x < lastX; x += 2)
                    if (image.GetPixel(x, y).ToArgb() == ink) return true;
            return false;
        }
        Assert.True(HasName(0, bands.Gauche, 396, 720));
        Assert.False(HasName(0, bands.Gauche, 0, 396));
        Assert.True(HasName(1280 - bands.Droite, 1280, 0, 324));
        Assert.False(HasName(1280 - bands.Droite, 1280, 324, 720));
    }

    private static string CarbonFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var theme = Path.Combine(dir.FullName, "theme-overlays", "es-theme-carbon");
            if (Directory.Exists(theme)) return theme;
        }
        throw new DirectoryNotFoundException("Carbon theme overlay source");
    }
}

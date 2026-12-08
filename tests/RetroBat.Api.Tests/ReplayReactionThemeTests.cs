using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Replay.Input;
using RetroBat.Api.Replay.Overlay;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class ReplayReactionThemeTests
{
    [Theory]
    [InlineData(1280, 720)]
    [InlineData(720, 1280)]
    public void Carbon_legend_is_read_and_painted_for_live_and_replay(int width, int height)
    {
        var style = NelfePlayThemeViews.Load(CarbonFolder(), "reacts");
        var legend = Assert.IsType<ThemeRegion>(style.Region("legend"));
        var charge = Assert.IsType<ThemeRegion>(style.Region("charge"));
        var reaction = Assert.IsType<ThemeRegion>(style.Region("reaction"));
        var area = new RectangleF(0, 0, width, height - 80);
        var view = new ReplayReactionView(style);
        Assert.Equal(reaction.Map(area), view.ReactionBounds(area, new Size(width, height)));

        using var frame = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var sprites = new ReplayReactionSprites(NullLogger.Instance);
        Assert.True(sprites.Ok);
        using (var g = Graphics.FromImage(frame))
        using (var word = new Font("Segoe UI Semibold", 24, FontStyle.Bold, GraphicsUnit.Pixel))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            view.DrawLegend(g, area, new ReplayReactionService.Availability(3, 5, true, 1), sprites, "fr");
            view.DrawCharge(g, area, new ReplayReactionService.ChargeSnapshot(true, "hype", 2, 0.65, false, 0), sprites, "fr", word, null);
        }
        Assert.True(CountPixels(frame, legend.Map(area), style.DrawingColor("legendBackground", Color.Empty)) > 80);
        Assert.True(CountPixels(frame, charge.Map(area), style.DrawingColor("chargeBackground", Color.Empty)) > 20);
        Assert.Equal(0, frame.GetPixel(width / 2, height - 10).A);
        var evidence = Environment.GetEnvironmentVariable("NELFEPLAY_THEME_EVIDENCE");
        if (!string.IsNullOrEmpty(evidence))
        {
            Directory.CreateDirectory(evidence);
            frame.Save(Path.Combine(evidence, width > height ? "reacts-carbon.png" : "reacts-carbon-portrait.png"), ImageFormat.Png);
        }
    }

    [Fact]
    public void The_help_bar_paints_the_selected_Carbon_gradient_including_gray()
    {
        var area = new RectangleF(0, 0, 1280, 640);
        Bitmap Paint(string color, string end)
        {
            var palette = new Dictionary<string, string> { ["baseColor"] = color, ["gradientEndColor"] = end };
            var skin = NelfePlayThemeViews.Load(CarbonFolder(), "reacts", palette);
            var output = new Bitmap(1280, 640);
            using var graphics = Graphics.FromImage(output);
            new ReplayReactionView(skin).DrawLegend(graphics, area,
                new ReplayReactionService.Availability(3, 5, true, 1), null, "fr");
            return output;
        }
        using var gray = Paint("A4A4A4", "505050");
        using var blue = Paint("3675CA", "00205B");
        // Only the strip changes. A colored reaction sprite or a dark menu background cannot pass this check.
        var largest = 0;
        for (int y = 8; y < 90; y++)
        {
            var hits = 0;
            for (int x = 40; x < 1240; x += 4)
            {
                var neutral = gray.GetPixel(x, y);
                var colored = blue.GetPixel(x, y);
                if (neutral.A == 255 && neutral.R == neutral.B && neutral.R >= 70 && colored.B - colored.R >= 50) hits++;
            }
            largest = Math.Max(largest, hits);
        }
        Assert.True(largest >= 180, "The active color set must visibly change the horizontal help selector.");
    }

    [Fact]
    public void Unskinned_HUD_keeps_the_original_reaction_and_charge()
    {
        var view = new ReplayReactionView(NelfePlayViewStyle.Empty);
        var screen = new Size(1280, 720);
        var playArea = new RectangleF(0, 0, screen.Width, 602);
        Assert.Equal(new RectangleF(192, 0, 896, 720), view.ReactionBounds(playArea, screen));
        Assert.Equal(Color.FromArgb(150, 8, 16, 28), view.ChargeBackground);
        Assert.Equal(Color.FromArgb(90, 200, 214, 235), view.Track);
    }

    private static int CountPixels(Bitmap bitmap, RectangleF box, Color color)
    {
        Assert.False(color.IsEmpty);
        var area = Rectangle.Intersect(Rectangle.Truncate(box), new Rectangle(Point.Empty, bitmap.Size));
        var count = 0;
        for (var y = area.Top; y < area.Bottom; y += 3)
            for (var x = area.Left; x < area.Right; x += 3)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.A - color.A) <= 1 && Math.Abs(pixel.R - color.R) <= 2 &&
                    Math.Abs(pixel.G - color.G) <= 2 && Math.Abs(pixel.B - color.B) <= 2) count++;
            }
        return count;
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

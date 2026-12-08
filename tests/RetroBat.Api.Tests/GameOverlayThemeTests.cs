using System.Drawing;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Media;
using RetroBat.Api.Replay.Overlay;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class GameOverlayThemeTests : IDisposable
{
    private readonly string _theme = Directory.CreateTempSubdirectory().FullName;

    private NelfePlayViewStyle View(string id, string json)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_theme, "nelfeplay")).FullName;
        File.WriteAllText(Path.Combine(dir, id + ".json"), json);
        return NelfePlayThemeViews.Load(_theme, id);
    }

    [Fact]
    public void Theme_frame_uses_the_asset_edges_and_tints_only_its_original_pixels()
    {
        using (var source = new Bitmap(12, 12))
        {
            using var g = Graphics.FromImage(source);
            g.Clear(Color.White);
            g.FillRectangle(Brushes.Black, 0, 0, 3, 3);
            source.Save(Path.Combine(_theme, "frame.png"), System.Drawing.Imaging.ImageFormat.Png);
        }
        var view = View("ingame-warning", """{"version":1,"images":{"frame":"frame.png"},"numbers":{"frameCorner":3}}""");
        using var skin = new OverlayThemeArt();
        skin.Select(view);
        using var target = new Bitmap(60, 30);
        using var canvas = Graphics.FromImage(target);
        canvas.Clear(Color.Fuchsia);
        var blue = Color.FromArgb(54, 117, 202);
        Assert.True(skin.DrawFrame(canvas, new Rectangle(5, 5, 50, 20), blue));
        Assert.Equal(Color.Fuchsia.ToArgb(), target.GetPixel(0, 0).ToArgb());
        Assert.Equal(Color.Black.ToArgb(), target.GetPixel(6, 6).ToArgb());
        Assert.Equal(blue.ToArgb(), target.GetPixel(30, 15).ToArgb());

        skin.Select(NelfePlayViewStyle.Empty);
        Assert.False(skin.DrawFrame(canvas, new Rectangle(0, 0, 60, 30), Color.Red));
    }

    [Fact]
    public void Replay_track_and_highlight_colors_can_change_without_relocating_the_reaction_HUD()
    {
        var custom = new ReplayOverlayService.ReplayBarAppearance(View("replay-playback", """
            {"version":1,"colors":{"heat":"1248A080","accent":"DEB075"},
             "numbers":{"opacity":0.72,"sidePadding":18,"trackTop":12,"trackHeight":6,"rowTop":54}}
            """));
        Assert.Equal(Color.FromArgb(128,18,72,160), custom.Heat);
        Assert.Equal(Color.FromArgb(255,222,176,117), custom.Accent);
        Assert.Equal(0.72, custom.Opacity);
        Assert.Equal(18, custom.SidePadding);
        Assert.Equal(12, custom.TrackTop);
        Assert.Equal(6, custom.TrackHeight);
        Assert.Equal(54, custom.RowTop);
        var defaults = new ReplayOverlayService.ReplayBarAppearance(NelfePlayViewStyle.Empty);
        Assert.Equal(30, defaults.SidePadding);
        Assert.Equal(0.9, defaults.Opacity);
    }

    [Fact]
    public void Contest_windows_anchor_inside_the_actual_game_viewport_on_any_monitor()
    {
        var style = View("live-contest", """
            {"version":1,"regions":{
              "corner":{"x":0,"y":0,"w":0.5,"h":0.5},
              "center":{"x":0,"y":0,"w":0.5,"h":0.5},
              "banner":{"x":0.95,"y":0.95,"w":0.05,"h":0.05}}}
            """);
        var game = new Rectangle(-800, 120, 800, 600);
        var card = new Size(200, 100);
        var fallback = new Point(-224, 596);
        Assert.Equal(new Point(-600, 320), LiveContestOverlayService.PlaceWindow(style, "corner", game, card, fallback));
        Assert.Equal(new Point(-700, 220), LiveContestOverlayService.PlaceWindow(style, "center", game, card, fallback));
        Assert.Equal(new Point(-200, 620), LiveContestOverlayService.PlaceWindow(style, "banner", game, card, fallback));
        Assert.Equal(fallback, LiveContestOverlayService.PlaceWindow(NelfePlayViewStyle.Empty, "corner", game, card, fallback));
    }

    [Fact]
    public void Challenge_score_hud_refuses_an_unreadably_small_target_and_stays_on_the_game_monitor()
    {
        var game = new Rectangle(-1200, 40, 1200, 800);
        var hud = View("challenge-hud", """
            {"version":1,"regions":{"content":{"x":0.08,"y":0.05,"w":0.25,"h":0.10}}}
            """);
        Assert.Equal(new Rectangle(-1104, 80, 300, 80), ChallengeHudService.HudBounds(game, hud));
        var tooSmall = View("challenge-hud", """
            {"version":1,"regions":{"content":{"x":0,"y":0,"w":0.005,"h":0.005}}}
            """);
        Assert.Equal(ChallengeHudService.HudBounds(game, NelfePlayViewStyle.Empty), ChallengeHudService.HudBounds(game, tooSmall));
    }

    [Fact]
    public void Challenge_check_in_and_results_resolve_different_stat_and_QR_layouts()
    {
        var display = new Rectangle(100, 20, 1000, 500);
        var original = new Rectangle(350, 160, 540, 200);
        var start = View("challenge-announce", """
            {"version":1,"regions":{"valueWithQr":{"x":0.5,"y":0.4,"w":0.4,"h":0.5}}}
            """);
        var result = View("challenge-result", """
            {"version":1,"regions":{"value":{"x":0.1,"y":0.5,"w":0.8,"h":0.4}}}
            """);
        Assert.Equal(new Rectangle(600, 220, 400, 250), ChallengeAnnounceOverlayService.ViewBounds(start, "valueWithQr", display, original));
        Assert.Equal(new Rectangle(200, 270, 800, 200), ChallengeAnnounceOverlayService.ViewBounds(result, "value", display, original));
        Assert.Equal(original, ChallengeAnnounceOverlayService.ViewBounds(result, "qr", display, original));
    }

    public void Dispose() => Directory.Delete(_theme, true);
}

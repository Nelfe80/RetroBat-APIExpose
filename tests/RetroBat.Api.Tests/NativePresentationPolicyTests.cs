using System.Text.Json;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using Xunit;

namespace RetroBat.Api.Tests;

public class NativePresentationPolicyTests
{
    [Theory]
    [InlineData("world-scoring")]
    [InlineData("multiplayer")]
    [InlineData("adventure")]
    [InlineData("challenges")]
    [InlineData("choices")]
    [InlineData("scenes")]
    [InlineData("notifications")]
    [InlineData("theme-data")]
    public void Cabinet_chooses_presentation_independently_of_game_launch(string view)
    {
        var settings = new ApiExposeOptions();
        var controller = settings.EsController;
        controller.Backend = "keyboard";
        controller.NativeMultiplayerLaunch = true;
        Assert.False(NativePresentationPolicy.Allows(settings, view));
        controller.NativeMultiplayerLaunch = false;
        controller.NativePresentation.Enabled = true;
        Assert.True(NativePresentationPolicy.Allows(settings, view));
        controller.Backend = "dry-run";
        Assert.False(NativePresentationPolicy.Allows(settings, view));
        controller.Backend = "keyboard";
        settings.TestMode.Enabled = true;
        Assert.False(NativePresentationPolicy.Allows(settings, view));
    }

    [Fact]
    public void Turning_off_a_family_does_not_hide_other_views()
    {
        var settings = new ApiExposeOptions();
        settings.EsController.Backend = "keyboard";
        settings.EsController.NativePresentation.Enabled = true;
        settings.EsController.NativePresentation.Adventure = false;
        Assert.False(NativePresentationPolicy.Allows(settings, "adventure"));
        Assert.False(NativePresentationPolicy.Allows(settings, "unknown"));
        Assert.True(NativePresentationPolicy.Allows(settings, "multiplayer"));
    }

    [Theory]
    [InlineData("game-process-exited", "17", "0", true)]
    [InlineData("game-process-exited", "18", "0", false)]
    [InlineData("game-process-starting", "17", "nes", true)]
    [InlineData("game-process-starting", "17", "snes", false)]
    [InlineData("frontend-restored", "17", "nes", true)]
    public void Wait_only_for_the_return_of_the_same_launched_game(string phase, string session, string lastArg, bool waiting)
    {
        const string path = "C:/RetroBat/roms/nes/Pair.nes";
        var state = JsonSerializer.SerializeToElement(new { lifecycle = new { @event = phase, args = new[] { session, path, lastArg } } });
        var context = new EsPresentationContext("boot", 20, state);
        var launched = new EsReturnedGame("boot", 17, "nes", path);
        Assert.Equal(waiting, LeaderboardOverlayService.WaitingForReturn(context, launched));
        Assert.False(LeaderboardOverlayService.WaitingForReturn(context, launched with { Epoch = "reboot" }));
    }

    [Theory]
    [InlineData("C:/RetroBat/roms/nes/Pair.nes", "14", true)]
    [InlineData("C:/Other/Pair.nes", "14", false)]
    [InlineData("C:/RetroBat/roms/nes/Pair.nes", "12", false)]
    public void Dock_belongs_to_the_selected_ROM_and_current_game_menu(string menuPath, string selection, bool matches)
    {
        const string path = "C:/RetroBat/roms/nes/Pair.nes";
        var state = JsonSerializer.SerializeToElement(new {
            selection = new { sequence = 14, args = new[] { "gamelist", "favorites", "favorites", "nes", path } },
            gameMenu = new { sequence = 15, args = new[] { "nes", menuPath, selection } }
        });
        var context = new EsPresentationContext("42", 15, state);
        Assert.Equal(matches, LeaderboardOverlayService.MatchesNativeGame(context, path.Replace('/', '\\')));
    }
}

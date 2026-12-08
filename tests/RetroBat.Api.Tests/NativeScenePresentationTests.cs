using System.Text.Json;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using Xunit;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Tests;

public sealed class NativeScenePresentationTests
{
    private const string Rom = "D:/RetroBat/roms/snes/match.zip";
    private static EsPresentationContext Return(string epoch = "boot", string session = "17", string rom = Rom,
        string selected = Rom, string system = "snes", string phase = "frontend-restored") =>
        new(epoch, 27, JsonSerializer.SerializeToElement(new
        {
            selection = new { sequence = 24, args = new[] { "gamelist", "favorites", "favorites", system, selected } },
            lifecycle = new { @event = phase, args = new[] { session, rom, system } }
        }));

    private static EsReturnedGame? Observation(string id, string epoch = "boot", bool reset = false)
        => EsReturnedGame.FromLaunch(JsonSerializer.SerializeToElement(new { epoch, reset, events = new[] {
            new { sequence = 17, @event = "game-launching", args = new[] { Rom, "snes", "Match", "launch-id" } }
        }}), "boot", "snes", Rom, id);

    [Fact]
    public void Seule_la_session_confirmee_du_jeu_et_de_cette_selection_peut_recevoir_le_bilan()
    {
        var proof = Assert.IsType<EsReturnedGame>(Observation("launch-id"));
        Assert.Null(Observation("old-id"));
        Assert.Null(Observation("launch-id", reset: true));
        Assert.Null(Observation("launch-id", epoch: "old"));
        Assert.True(proof.IsRestored(Return()));
        Assert.False(proof.IsRestored(Return(session: "16")));
        Assert.False(proof.IsRestored(Return(epoch: "reboot")));
        Assert.False(proof.IsRestored(Return(phase: "game-process-exited")));
        Assert.False(proof.IsRestored(Return(selected: "D:/autre.zip")));
        Assert.False(proof.IsRestored(Return(rom: "D:/autre.zip")));
        Assert.False(proof.IsRestored(Return(system: "gba")));
    }

    [Fact]
    public void Le_bilan_reutilise_les_joueurs_statistiques_et_actions_de_la_rencontre()
    {
        var proof = Assert.IsType<EsReturnedGame>(Observation("launch-id"));
        var player = new JoueurDeFin(1,"Léa","Link",null,"B","1500","+6",true,1,"MVP",
            [new("trophy","Points",1200,.4,true)]);
        var fin = new EcranDeFin("room","combat","Victoire","Match","2:30",null,[player],
            new("Dégâts",[new(1,.6),new(2,.4)]),"Bravo","CLASSIC",
            new("Fin","Vainqueur","Phrase","Maintenir","Revanche","Quitter"),"A","B")
            { EsReturn = proof, NativeAction = _ => {} };
        var content = new ContenuMultiplayer([],0,false,"","","",null,[],-1,"","",[],PleinEcran:true,Fin:fin);
        var view = Assert.IsType<NativeSceneView>(NativeSceneViews.Build(content, Return(), "result01"));
        var json = JsonSerializer.SerializeToElement(view.Definition);
        Assert.Equal("result", json.GetProperty("phase").GetString());
        Assert.Equal(17UL, json.GetProperty("session").GetUInt64());
        Assert.Equal(24UL, json.GetProperty("selectionSequence").GetUInt64());
        Assert.Equal(15, json.GetProperty("leaseSeconds").GetInt32());
        var elements = json.GetProperty("layout").GetProperty("elements").EnumerateArray().ToArray();
        Assert.Contains(elements, e => e.TryGetProperty("text", out var t) && t.GetString()!.Contains("Léa"));
        Assert.Contains(elements, e => e.TryGetProperty("text", out var t) && t.GetString()!.Contains("1200"));
        var gauge = Assert.Single(elements, e => e.GetProperty("type").GetString() == "gauge");
        Assert.True(gauge.TryGetProperty("trackColor", out _));
        Assert.Equal("dismiss", json.GetProperty("actions")[0].GetProperty("id").GetString());
        Assert.Equal("prepare-rematch", json.GetProperty("actions")[1].GetProperty("id").GetString());
        var confirm = Assert.IsType<NativeSceneView>(NativeSceneViews.Build(content with { Fin = fin with { ConfirmRematch = true } }, Return(), "result01"));
        Assert.Equal("rematch", JsonSerializer.SerializeToElement(confirm.Patch).GetProperty("actions")[1].GetProperty("id").GetString());
        Assert.Null(NativeSceneViews.Build(content, Return(session: "11"), "result01"));
        var style = new NelfePlayViewStyle(JsonSerializer.SerializeToElement(new
        {
            regions = new { content = new { x = .1, y = .1, w = .8, h = .8 } },
            colors = new { accent = "B3D7EF", shade = "14141488" }, numbers = new { fadeMs = 240 }
        }));
        var themed = JsonSerializer.SerializeToElement(NativeSceneViews.Build(content, Return(), "result01", style)!.Definition);
        Assert.Equal(17UL, themed.GetProperty("session").GetUInt64());
        var layout = themed.GetProperty("layout");
        Assert.Equal(240, layout.GetProperty("fadeMs").GetInt32());
        var title = Assert.Single(layout.GetProperty("elements").EnumerateArray(), e => e.GetProperty("id").ValueEquals("title"));
        Assert.Equal(.1 + .165 * .8, title.GetProperty("x").GetDouble(), 6);
        Assert.Equal("B3D7EFFF", title.GetProperty("color").GetString());

        var directory = Directory.CreateTempSubdirectory();
        try
        {
            // The direct projection advertises symbolic menu roles. Only the decoder loads fonts.
            File.WriteAllBytes(Path.Combine(directory.FullName, "Cabin-Bold.ttf"), [0]);
            File.WriteAllBytes(Path.Combine(directory.FullName, "Cabin-Regular.ttf"), [0]);
            var menu = new NelfePlayViewStyle(JsonSerializer.SerializeToElement(new
            {
                flags = new { menu = true }, colors = new { title = "FAFAFA", text = "969696", shade = "242424" },
                fonts = new { title = "Cabin-Bold.ttf", body = "Cabin-Regular.ttf" }
            }), directory: directory.FullName);
            var projected = JsonSerializer.SerializeToElement(NativeSceneViews.Build(content, Return(), "after", menu)!.Definition);
            var items = projected.GetProperty("layout").GetProperty("elements").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
            Assert.Equal("242424FF", items["shade"].GetProperty("color").GetString());
            Assert.Equal("FAFAFAFF", items["title"].GetProperty("color").GetString());
            Assert.Equal("title", items["title"].GetProperty("fontRole").GetString());
            Assert.Equal("body", items["game"].GetProperty("fontRole").GetString());
            Assert.Equal(.034, items["title"].GetProperty("fontSize").GetDouble(), 6);
            Assert.Equal("left", items["player0name"].GetProperty("align").GetString());
            Assert.Equal(fin.Titre.ToUpperInvariant(), items["title"].GetProperty("text").GetString());
            Assert.Equal(LeaderboardOverlayService.CarteDeBilan(fin.Joueurs[0], fin.Textes).Title.ToUpperInvariant(),
                items["player0name"].GetProperty("text").GetString());
            Assert.False(items.ContainsKey("logo"));
            Assert.Equal("rect", items["backdrop"].GetProperty("type").GetString());
        }
        finally { directory.Delete(true); }

        Assert.Equal("prepare-rematch", themed.GetProperty("actions")[1].GetProperty("id").GetString());
    }

    [Fact]
    public void Le_theme_ne_publie_que_les_comptes_du_contenu_selectionne_et_connus()
    {
        var game = new MultiplayerInstalledGame(new() { Id = "snes/match", Name = "Match" }, Rom, null, "Europe");
        var state = new MultiplayerEtat(
            [new() {Game = "snes/match", Content = "Europe"}, new() {Game = "snes/match", Content = "USA"}],
            [new() {Game = "gba/match", Content = "Europe"}], null, DateTime.UtcNow);
        var values = NelfePlayThemePresentation.Values(game, state);
        Assert.Equal("Match", values["nelfeplay.game.title"]);
        Assert.Equal(1, values["nelfeplay.game.rooms"]);
        Assert.Equal(0, values["nelfeplay.game.invitations"]);
        Assert.Empty(NelfePlayThemePresentation.Values(null, state));
        Assert.DoesNotContain("nelfeplay.game.rooms", NelfePlayThemePresentation.Values(game, state with { Erreur = "offline" }).Keys);
    }

    [Fact]
    public void Le_relachement_d_un_bouton_d_ES_ne_valide_pas_l_ecran_Windows_suivant()
    {
        var buttons = new LeaderboardInputService.NativeCabinetButtons();
        Assert.True(buttons.Consume(true, true, 1, "a"));
        Assert.False(buttons.Consume(false, true, 2, "a"));
        Assert.True(buttons.Consume(false, false, 1, "a"));
        Assert.False(buttons.Consume(false, false, 2, "a"));
        Assert.False(buttons.Consume(false, true, 1, "a"));
        Assert.False(buttons.Consume(false, false, 1, "a"));
    }

    [Fact]
    public void Une_notification_est_passive_et_un_message_se_ferme_sur_OK()
    {
        var toast = JsonSerializer.SerializeToElement(NativePresentationMessages.Notification("notice", "Invitation"));
        Assert.False(toast.TryGetProperty("actions", out _));
        Assert.Equal(8, toast.GetProperty("leaseSeconds").GetInt32());
        Assert.Equal("Invitation", toast.GetProperty("layout").GetProperty("elements")[1].GetProperty("text").GetString());
        var modal = JsonSerializer.SerializeToElement(NativePresentationMessages.MessageBox("ack","Saved"));
        Assert.Equal("Saved", modal.GetProperty("components")[0].GetProperty("value").GetString());
        Assert.Equal("ok", modal.GetProperty("components")[1].GetProperty("id").GetString());
        Assert.False(NativePresentationMessages.FrontendReady(JsonSerializer.SerializeToElement(new { availability = new { @event = "frontend-unavailable" } })));
    }

    [Fact]
    public void Modal_and_passive_toast_apply_their_geometry_without_creating_a_new_action()
    {
        var style = new NelfePlayViewStyle(JsonSerializer.SerializeToElement(new
        {
            regions = new { message = new { x = .02, y = .06, w = .4, h = .1 } },
            colors = new { text = "DEADBEEF" }, numbers = new { fontSize = .05 },
            flags = new { fullscreen = true }
        }));
        var toast = JsonSerializer.SerializeToElement(NativePresentationMessages.Notification("notice", "Invite", style));
        var message = toast.GetProperty("layout").GetProperty("elements")[1];
        Assert.Equal(.02, message.GetProperty("x").GetDouble());
        Assert.Equal(.05, message.GetProperty("fontSize").GetDouble());
        Assert.Equal("DEADBEEF", message.GetProperty("color").GetString());
        Assert.False(toast.TryGetProperty("actions", out _));
        var modal = JsonSerializer.SerializeToElement(NativePresentationMessages.MessageBox("ack", "Invite", style));
        Assert.True(modal.GetProperty("fullscreen").GetBoolean());
        Assert.Equal("ok", modal.GetProperty("components")[1].GetProperty("id").GetString());
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using Xunit;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Tests;

public sealed class NativePanelViewsTests
{
    private const string Rom = @"C:\RetroBat\roms\nes\Pair.nes";

    private static readonly Contenu Ranking = new("Pair", ["WORLD", "LIVE"], 0, [], 0, "No scores",
        false, true, [], [], "World Scoring", "Replay", "Podium", "Ranking", [],
        "Challenge", "", "Follow", "Following", false, "y", "x") { NativeRom = Rom };

    private static readonly ContenuMultiplayer Multiplayer = new(["ROOM", "INVITE"], 0, true, "",
        "Pair", "2/2", null, [], -1, "", "", []) { NativeRom = Rom, NativeRoom = "room-1", NativeHoldMs = 750 };

    private static readonly ContenuDefis Defis = new(["SPEEDRUNS", "MASS RUN"], 0, true, false, [], [],
        -1, [], null, [], Message: "No challenge") { NativeRom = Rom };

    private static JsonObject Current(NativePanelView view, int tab)
        => (JsonObject)((JsonObject)view.View)["children"]![tab]!["children"]![0]!;

    private static EsPresentationEvent Press(NativePanelView view, string button, string gesture = "press")
        => new(21, "panel-input", [view.Id, view.FocusId, button, gesture, "14"]);

    [Fact]
    public void Theme_moves_overflow_columns_into_row_details_without_changing_the_action_target()
    {
        var row = new LeaderboardClient.Ligne(1, "Alice", 1000, "Lyon", "FR", "", true, null, "", false, Poignee: "alice");
        var ranked = Ranking with { Lignes = [row] };
        var standard = NativePanelViews.Build(ranked, null, null, NelfePlayViewStyle.Empty)!;
        var compact = new NelfePlayViewStyle(JsonSerializer.SerializeToElement(new { numbers = new { visibleCells = 1, widthPercent = 59 } }));
        var themed = NativePanelViews.Build(ranked, null, null, compact)!;
        var selected = Current(themed, 0)["children"]![0]!;
        Assert.Single(selected["cells"]!.AsArray());
        Assert.Contains("FR", selected["description"]!.GetValue<string>());
        Assert.Equal(59, themed.WidthPercent);
        Assert.Equal(standard.FocusId, themed.FocusId);
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(standard, "accept"), themed));
    }

    [Fact]
    public void Ghost_and_mass_run_have_independent_views_regardless_of_tab_translation()
    {
        var speedruns = Defis with { ThemeView = "speedruns", Onglets = ["Défis"] };
        Assert.Equal("speedruns", speedruns.ActiveThemeView);
        Assert.Equal("ghosts", (speedruns with { Selecteur = new("Fantômes", [], 0) }).ActiveThemeView);
        var mass = speedruns with { MassRun = new("Waiting", false, "Room", "Players", "1", "Time", "8:30", "") };
        Assert.Equal("mass-run", mass.ActiveThemeView);
    }

    [Fact]
    public void Score_and_live_targets_follow_their_business_identity()
    {
        var score = new LeaderboardClient.Ligne(1, "Alice", 1000, "Lyon", "FR", "", true, null, "", false, Poignee: "alice");
        var bob = score with { Joueur = "Bob", Poignee = "bob", Rang = 2 };
        var first = NativePanelViews.Build(Ranking with { Lignes = [score, bob] }, null, null)!;
        var sorted = NativePanelViews.Build(Ranking with { Lignes = [bob, score with { Valeur = 1500 }], LigneCourante = 1 }, null, null)!;
        Assert.Equal(first.FocusId, sorted.FocusId);
        Assert.Equal(Rom, sorted.Rom);
        Assert.Equal("Alice", (string?)Current(sorted, 0)["children"]![1]!["label"]);
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(first, "x"), sorted));
        var other = NativePanelViews.Build(Ranking with { Lignes = [bob] }, null, null);
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(first, "x"), other));

        var live = new Evenement("LIVE", "Alice", "NES", true) { NativeKey = "live.s1" };
        var initial = NativePanelViews.Build(Ranking with { Evenements = [live], OngletCourant = 1 }, null, null)!;
        var replaced = NativePanelViews.Build(Ranking with { Evenements = [live with { NativeKey = "live.s2" }], OngletCourant = 1 }, null, null);
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(initial, "accept"), replaced));
    }

    [Fact]
    public void Room_cards_hold_threshold_and_dock_edge_match_gamepad_navigation()
    {
        var seats = new JoueurMultiplayer[] {
            new("Host", "FR", "Blue", true, true, true, 4, "Ready", Place: 1),
            new("Guest", "BE", "Red", false, false, true, 3, "Ready", Place: 2)
        };
        var room = Multiplayer with { Disposition = DispositionDesJoueurs.Colonnes, Lignes = seats };
        var view = NativePanelViews.Multiplayer(room)!;
        Assert.Equal("grid", (string?)Current(view, 0)["type"]);
        Assert.Equal("Guest", (string?)Current(view, 0)["children"]![1]!["label"]);
        Assert.Equal(view.FocusId, (string?)Current(view, 0)["children"]![2]!["id"]);
        foreach (var button in new[] { "accept", "back", "y" })
        {
            var binding = ((JsonArray)view.Actions).Single(b => (string?)b!["button"] == button && (string?)b["gesture"] == "hold");
            Assert.Equal(750, (int)binding!["holdMs"]!);
            Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(view, button, "hold"), view));
        }
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(view, "right"), view));
        var edge = NativePanelViews.Multiplayer(room with { OngletCourant = 1 })!;
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(edge, "right"), edge));
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(view, "accept"), NativePanelViews.Multiplayer(room with { NativeRoom = "room-2" })));
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(view, "x", "hold"), view));
    }

    [Fact]
    public void Adventures_with_identical_names_keep_separate_targets_and_detail()
    {
        var a = new LigneDeDefi("Quest", "Monday", "2") { NativeKey = "save-1" };
        var b = a with { NativeKey = "save-2" };
        var model = Multiplayer with { NativeFamily = "adventure", ListeDAventures = [a,b], LigneCourante = 1,
            FicheDeLAventure = [new("Chapter", "Tower")], ColonnesDeLaListe = ["Day", "Players"] };
        var view = NativePanelViews.Multiplayer(model)!;
        var swapped = NativePanelViews.Multiplayer(model with { ListeDAventures = [b,a], LigneCourante = 0 })!;
        Assert.Equal("nelfe-adventure", view.Id);
        Assert.Equal(view.FocusId, swapped.FocusId);
        Assert.Contains("Tower", (string?)Current(view, 0)["children"]![1]!["description"]);
        var activate = new EsPresentationEvent(22, "panel-action", [view.Id, view.FocusId, "14"]);
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(activate, swapped));
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(activate, NativePanelViews.Multiplayer(model with { LigneCourante = 0 })));
    }

    [Fact]
    public void Button_labels_use_semantic_roles_even_when_a_theme_supplies_custom_icon_files()
    {
        var keys = new NativePanelKeys(@"C:\Themes\arcade\west.svg", @"C:\Themes\arcade\east.svg");
        var model = Multiplayer with
        {
            NativeKeys = keys,
            Aides = [new(keys.Accept, "Ouvrir"), new(keys.Accept, "Partir") { NativeHold = true }, new(keys.Back, "Retour")]
        };
        var view = NativePanelViews.Multiplayer(model)!;
        var bindings = (JsonArray)view.Actions;
        string? Label(string button, string gesture) => (string?)bindings.Single(b =>
            (string?)b!["button"] == button && (string?)b["gesture"] == gesture)!["label"];
        Assert.Equal("Ouvrir", Label("accept", "press"));
        Assert.Equal("Partir", Label("accept", "hold"));
        Assert.Equal("Retour", Label("back", "press"));
        Assert.DoesNotContain("Themes", ((JsonObject)view.View).ToJsonString());
    }

    [Fact]
    public void Speedruns_preserve_groups_columns_and_pinned_record()
    {
        var model = Defis with { Lignes = [new("Boss", Groupe:true), new("Dragon", "01:43", "2nd") { NativeKey = "dragon.2" }],
            Colonnes = ["Time", "Place"], LigneCourante = 1, LigneEpinglee = 1, Fiche = [new("Start", "Save")] };
        var view = NativePanelViews.Challenges(model)!;
        var list = Current(view, 0);
        Assert.Equal("Place", (string?)list["cells"]![1]);
        var group = list["children"]![0]!;
        Assert.Equal("group", (string?)group["type"]);
        var row = group["children"]![0]!;
        Assert.True((bool)row["pinned"]!);
        Assert.Equal(view.FocusId, (string?)row["id"]);
        Assert.Contains("Save", (string?)row["description"]);
    }

    [Fact]
    public void Ghost_selector_owns_right_on_the_edge_mass_run_actions_belong_to_the_room()
    {
        var selector = new SelecteurAffiche("Ghosts", [new("Mode", "Off"), new("Ghost", "None", false)], 0);
        var ghost = NativePanelViews.Challenges(Defis with { OngletCourant = 1, Selecteur = selector })!;
        Assert.False((bool)Current(ghost, 1)["children"]![1]!["enabled"]!);
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(ghost, "right"), ghost));
        var room = Defis with { OngletCourant = 1, NativeContext = "mass-1",
            MassRun = new("Live", true, "Room", "Players", "12", "Time", "0:24", "Join"), Action = new("y", "Join") };
        var first = NativePanelViews.Challenges(room)!;
        Assert.Contains("12", (string?)Current(first, 1)["children"]![0]!["cells"]![0]);
        Assert.True(LeaderboardInputService.GesteDuPanneauCourant(Press(first, "y"), first));
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(first, "y"), NativePanelViews.Challenges(room with { NativeContext = "mass-2" })));
        Assert.False(LeaderboardInputService.GesteDuPanneauCourant(Press(first, "right"), first));
    }

    [Fact]
    public void Optional_rank_decoration_keeps_saved_focus_and_separates_certification_from_clear()
    {
        var first = new LeaderboardClient.Ligne(1, "Alice", 1200, "", "FR", "", true, "run", "", true, Poignee: "alice");
        var other = first with { Rang = 4, Joueur = "Sam", Poignee = "sam", Scelle = false, ReplayId = null, Clear = true, CestMoi = false };
        var scores = Ranking with { Lignes = [first,other], RangsPrecedents = new Dictionary<string,int> { [LeaderboardRankHistory.Cle(first)] = 3 } };
        var plain = NativePanelViews.Build(scores,null,null)!;
        var rich = NativePanelViews.Build(scores,null,null,richRows:true)!;
        var rows = Current(rich,0)["children"]!;
        Assert.Equal(plain.FocusId,rich.FocusId);
        Assert.Null(Current(plain,0)["children"]![0]!["visual"]);
        Assert.Equal("Podium",(string?)rows[0]!["visual"]!["section"]);
        Assert.Equal("trophy",(string?)rows[0]!["visual"]!["icon"]);
        Assert.True((bool)rows[0]!["visual"]!["verified"]!);
        Assert.Equal(1,(int)rows[0]!["visual"]!["trend"]!);
        Assert.Equal("Ranking",(string?)rows[1]!["visual"]!["section"]);
        Assert.Equal("1CC",(string?)rows[1]!["visual"]!["fields"]![0]![1]);
        Assert.Equal("FFCB05",(string?)rows[1]!["visual"]!["accent"]);
        Assert.Null(rows[1]!["visual"]!["verified"]);
        var longSection = NativePanelViews.Build(scores with { SurtitrePodium = new string('é', 90) },null,null,richRows:true)!;
        Assert.Null(Current(longSection,0)["children"]![0]!["visual"]);
        Assert.Equal(plain.FocusId,longSection.FocusId);
    }

    [Fact]
    public void Structured_identity_uses_the_measured_ping_and_preserves_unknown_latency()
    {
        var sam = new JoueurMultiplayer("Sam","CH","ABCDEF",false,false,true,3,"Prêt",Place:2) { RttMs=72 };
        var model = Multiplayer with { Lignes = [sam,sam with { Place=3, Barres=null, RttMs=null }], LigneCourante = 0 };
        var rows = Current(NativePanelViews.Multiplayer(model,richRows:true)!,0)["children"]!;
        Assert.Equal("72 ms",(string?)rows[0]!["visual"]!["value"]);
        Assert.Equal("CH",(string?)rows[0]!["visual"]!["section"]);
        Assert.True((bool)rows[0]!["visual"]!["indicator"]!);
        Assert.Equal(3,(int)rows[0]!["visual"]!["signal"]!);
        Assert.Equal("S",(string?)rows[0]!["visual"]!["monogram"]);
        Assert.Null(rows[1]!["visual"]!["signal"]);
        Assert.Null(rows[1]!["visual"]!["value"]);
    }

    [Fact]
    public void Metrics_preserve_the_clock_and_picker_retains_the_context_behind_its_choices()
    {
        var room = Defis with { MassRun = new("Open",true,"Room","Players","12","Time","01:42","Notes") };
        var metrics = Current(NativePanelViews.Challenges(room,richRows:true)!,0)["children"]![0]!["visual"]!;
        Assert.True((bool)metrics["indicator"]!);
        Assert.Equal("Notes",(string?)metrics["value"]);
        Assert.Equal("01:42",(string?)metrics["fields"]![1]![1]);
        var selection = Defis with { Lignes=[new("Trial")], LigneCourante=0, Selecteur=new("Ghosts",[new("Mode","On")],0) };
        var picker = Current(NativePanelViews.Challenges(selection,richRows:true)!,0);
        Assert.Equal("Trial",(string?)picker["visual"]!["fields"]![0]![0]);
        Assert.Equal("Mode",(string?)picker["children"]![0]!["label"]);
    }

    [Fact]
    public void Unsupported_states_and_unrepresentable_identifiers_are_declined_before_open()
    {
        Assert.Null(NativePanelViews.Multiplayer(Multiplayer with { CaptureDeLAventure = [1,2,3] }));
        Assert.Null(NativePanelViews.Multiplayer(Multiplayer with { DecompteFinUtc = DateTime.UtcNow.AddSeconds(10) }));
        Assert.Null(NativePanelViews.Build(Ranking with { Attente = "preparing" }, null, null));
        Assert.Null(NativePanelViews.Build(Ranking with { Titre = new string('é', 81) }, null, null));
        Assert.Null(NativePanelViews.Challenges(Defis with { NativeRom = "" }));
        Assert.Null(NativePanelViews.Challenges(Defis with { Lignes = [new("same"), new("same")] }));
        Assert.Null(NativePanelViews.Challenges(Defis with { Bandeau = "before\0after" }));
        var empty = NativePanelViews.Challenges(Defis)!;
        Assert.StartsWith("idle.", empty.FocusId);
        Assert.Contains("No challenge", (string?)Current(empty, 0)["children"]![0]!["label"]);
    }
}

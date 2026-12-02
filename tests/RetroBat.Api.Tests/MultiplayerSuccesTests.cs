using System.Text.Json;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// LES SUCCES RETROACHIEVEMENTS EN MULTIPLAYER (decision du user du 02/12, revise V24-24) : hardcore sans etat charge, hors hardcore
/// avec un depart pret, coupes en aventure ; le mode CLASSIC d'une salle prend le chemin du niveau Classique, sans ELO.
/// </summary>
public class MultiplayerSuccesTests
{
    private static MultiplayerGame JeuNelfePlay() => new()
    {
        Id = "arcade/sf2ce", System = "arcade", Set = "sf2ce", Players = 2, Level = MultiplayerLevels.NelfePlay, EloType = "combat",
        Start = new MultiplayerStart { State = "arcade/sf2ce.state", Sha256 = "ab" },
        End = new MultiplayerEnd { FirstTo = 2 },
        Rotation = null,
        Choices = [new MultiplayerChoice { Key = "char", Values = [new MultiplayerChoiceValue { Value = 1, Name = "Ryu" }] }],
    };

    [Fact]
    public void Un_jeu_nelfeplay_avec_depart_pret_joue_hors_hardcore()
    {
        var succes = MultiplayerLaunchPlan.SuccesDeLaPartie(aventure: false, departPret: true);
        Assert.Equal(MultiplayerSucces.HorsHardcore, succes);
        Assert.Equal(["-retroachievements.hardcore", "0"], MultiplayerLaunchPlan.ArgumentsDesSucces(succes));
        Assert.Equal("false", MultiplayerLaunchPlan.ReglagesDesSucces(succes)["cheevos_hardcore_mode_enable"]);
    }

    [Fact]
    public void Sans_depart_pret_les_succes_sont_en_hardcore()
    {
        var succes = MultiplayerLaunchPlan.SuccesDeLaPartie(aventure: false, departPret: false);
        Assert.Equal(MultiplayerSucces.Hardcore, succes);
        Assert.Equal(["-retroachievements.hardcore", "1"], MultiplayerLaunchPlan.ArgumentsDesSucces(succes));
        Assert.Equal("true", MultiplayerLaunchPlan.ReglagesDesSucces(succes)["cheevos_hardcore_mode_enable"]);
    }

    [Fact]
    public void Adventure_garde_ses_succes_coupes_quel_que_soit_le_depart()
    {
        Assert.Equal(MultiplayerSucces.Coupes, MultiplayerLaunchPlan.SuccesDeLaPartie(aventure: true, departPret: true));
        Assert.Equal(MultiplayerSucces.Coupes, MultiplayerLaunchPlan.SuccesDeLaPartie(aventure: true, departPret: false));
        Assert.Equal(["-retroachievements", "0"], MultiplayerLaunchPlan.ArgumentsDesSucces(MultiplayerSucces.Coupes));
        Assert.Empty(MultiplayerLaunchPlan.ReglagesDesSucces(MultiplayerSucces.Coupes));
    }

    [Theory]
    [InlineData(MultiplayerSucces.Coupes, "-retroachievements 0 ")]
    [InlineData(MultiplayerSucces.Hardcore, "-retroachievements.hardcore 1 ")]
    [InlineData(MultiplayerSucces.HorsHardcore, "-retroachievements.hardcore 0 ")]
    public void La_ligne_du_lanceur_porte_l_etat_des_succes(MultiplayerSucces succes, string attendu)
    {
        var jeu = JeuNelfePlay();
        var ligne = MultiplayerLaunchPlan.Arguments("", "fbneo", "fbneo", @"E:\roms\fbneo\sf2ce.zip", jeu, 1, [], 2, null, null, succes)!;
        Assert.Contains("-core fbneo " + attendu, ligne);
        // Le hardcore n'est jamais sans RetroAchievements coupe d'office : la ligne ne porte « -retroachievements 0 » que pour Coupes.
        Assert.Equal(succes == MultiplayerSucces.Coupes, ligne.Contains("-retroachievements 0 ", StringComparison.Ordinal));
    }

    [Fact]
    public void Sans_precision_la_ligne_coupe_les_succes_comme_avant()
        => Assert.Contains("-retroachievements 0", MultiplayerLaunchPlan.Arguments("", "fbneo", "fbneo", @"E:\roms\fbneo\a.zip", JeuNelfePlay(), 1, [])!);

    [Fact]
    public void Le_mode_classic_retire_depart_pret_choix_roulement_et_fin_lue()
    {
        var jeu = JeuNelfePlay();
        Assert.True(jeu.EstNelfePlay);
        Assert.True(jeu.EstClasse);

        var classic = jeu.EnClassic();
        Assert.Equal(MultiplayerLevels.Classique, classic.Level);
        Assert.False(classic.EstNelfePlay);
        Assert.Null(classic.DepartPour(2));
        Assert.Null(classic.Start);
        Assert.Null(classic.Choices);
        Assert.Null(classic.CoreStart);
        Assert.Null(classic.Rotation);
        // Sans fin lue, la rencontre n'est jamais classee : pas d'ELO (V24-31).
        Assert.False(classic.FinLue);
        Assert.False(classic.EstClasse);
        Assert.False(classic.ClassePour([1, 2]));
        // Ce que le niveau Classique garde.
        Assert.Equal(jeu.Id, classic.Id);
        Assert.Equal(jeu.Set, classic.Set);
        Assert.Equal(jeu.Players, classic.Players);
        // Le jeu d'origine n'a pas bouge.
        Assert.True(jeu.EstNelfePlay);
    }

    [Fact]
    public void Un_jeu_classique_rend_le_meme_jeu_en_classic()
    {
        var classique = new MultiplayerGame { Id = "arcade/x", System = "arcade", Players = 2 };
        Assert.Same(classique, classique.EnClassic());
    }

    [Theory]
    [InlineData(null, "nelfeplay")]
    [InlineData("", "nelfeplay")]
    [InlineData("nelfeplay", "nelfeplay")]
    [InlineData("classic", "classic")]
    [InlineData(" CLASSIC ", "classic")]
    [InlineData("n'importe quoi", "nelfeplay")]
    public void Le_mode_inconnu_ou_absent_vaut_nelfeplay(string? lu, string attendu)
        => Assert.Equal(attendu, MultiplayerModes.Normaliser(lu));

    [Fact]
    public void La_salle_lit_son_mode_et_son_niveau_effectif_et_une_salle_d_avant_vaut_nelfeplay()
    {
        var avant = JsonSerializer.Deserialize<MultiplayerRoom>("""{"room":"r","game":"arcade/sf2ce","level":"nelfeplay"}""")!;
        Assert.False(avant.EstClassic);
        Assert.Equal(MultiplayerLevels.NelfePlay, avant.NiveauEffectif);

        var classic = JsonSerializer.Deserialize<MultiplayerRoom>("""{"room":"r","game":"arcade/sf2ce","level":"nelfeplay","mode":"classic"}""")!;
        Assert.True(classic.EstClassic);
        Assert.Equal(MultiplayerLevels.Classique, classic.NiveauEffectif);
        // Le niveau du jeu, lui, reste celui que le site dit.
        Assert.Equal(MultiplayerLevels.NelfePlay, classic.Level);
    }

    [Fact]
    public void Le_jeu_d_une_salle_classic_est_le_jeu_classique_et_celui_d_une_salle_nelfeplay_ou_d_avant_ne_change_pas()
    {
        var installe = new MultiplayerInstalledGame(JeuNelfePlay(), @"E:\roms\fbneo\sf2ce.zip", new MultiplayerCore { Core = "fbneo" }, "sf2ce");
        var classic = new MultiplayerRoom { Room = "r", Game = "arcade/sf2ce", Mode = "classic" };
        var nelfeplay = new MultiplayerRoom { Room = "r", Game = "arcade/sf2ce", Mode = "nelfeplay" };
        var avant = new MultiplayerRoom { Room = "r", Game = "arcade/sf2ce" };

        var enClassic = MultiplayerSessionService.EnModeDeLaRoom(installe, classic);
        Assert.False(enClassic.Game.EstNelfePlay);
        Assert.Null(enClassic.DepartPour(2));
        Assert.Equal("sf2ce", enClassic.ContentKey);
        Assert.Same(installe, MultiplayerSessionService.EnModeDeLaRoom(installe, nelfeplay));
        Assert.Same(installe, MultiplayerSessionService.EnModeDeLaRoom(installe, avant));
        Assert.NotNull(installe.Game.DepartPour(2));
    }

    [Fact]
    public void Une_salle_d_aventure_classic_ne_change_pas_le_jeu()
    {
        var installe = new MultiplayerInstalledGame(JeuNelfePlay(), "j.zip", null, "c");
        var salle = new MultiplayerRoom { Room = "r", Game = "arcade/sf2ce", Mode = "classic", Adventure = new MultiplayerAventure { Id = "a1" } };
        Assert.Same(installe, MultiplayerSessionService.EnModeDeLaRoom(installe, salle));
    }

    [Fact]
    public void Le_corps_de_join_ne_porte_le_mode_que_pour_classic()
    {
        var nelfeplay = MultiplayerClient.CorpsDeJoin("arcade/sf2ce", "sf2ce", 30, true, null, null, null);
        Assert.False(nelfeplay.ContainsKey("mode"));
        Assert.False(MultiplayerClient.CorpsDeJoin("arcade/sf2ce", "sf2ce", 30, true, null, null, "nelfeplay").ContainsKey("mode"));

        var classic = MultiplayerClient.CorpsDeJoin("arcade/sf2ce", "sf2ce", 30, true, new Dictionary<string, int> { ["char"] = 1 }, "friends", "classic");
        Assert.Equal("classic", (string?)classic["mode"]);
        Assert.Equal("friends", (string?)classic["kind"]);
        Assert.Equal("arcade/sf2ce", (string?)classic["game"]);
        Assert.Equal(1, (int?)classic["choices"]!["char"]);
    }
}

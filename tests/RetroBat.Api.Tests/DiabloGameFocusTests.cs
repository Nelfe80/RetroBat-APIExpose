using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 12/12 : le clavier de Diablo. Le coeur DevilutionX NelfePlay demande le clavier ; sans « game focus », RetroArch retirait au jeu
/// les lettres liees a un raccourci (o coupe le son, h remet a zero...) quand le joueur tapait dans la discussion du havre. Chaque
/// lancement du coeur (havre, aventure, MULTIPLAYER) passe <c>-retroarch.input_auto_game_focus 2</c> ; les autres coeurs, rien. Seulement
/// sous un RetroArch qui garde les raccourcis de la manette en game focus (la 1.22.2 de l'amont les ferme : on ne pourrait plus quitter).
/// </summary>
public class DiabloGameFocusTests
{
    private static readonly MultiplayerGame Diablo = new() { Id = "devilutionx/diablo", System = "devilutionx", Name = "Diablo", Players = 4 };

    private static readonly MultiplayerGame Mslug3 = new() { Id = "arcade/mslug3", System = "arcade", Set = "mslug3", Players = 2 };

    [Fact]
    public void Le_havre_de_Diablo_donne_le_clavier_au_jeu()
    {
        // Les reglages du havre (HavreLanceur) : dossier des sauvegardes, sans tri.
        var reglages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["retroarch.savefile_directory"] = @"E:\RetroBat\plugins\APIExpose\state\nelfeplay\haven\saves",
            ["retroarch.sort_savefiles_enable"] = "false",
            ["retroarch.sort_savefiles_by_content_enable"] = "false",
        };

        var ligne = MultiplayerLaunchPlan.Arguments("", "devilutionx", "devilutionx_nelfeplay", @"E:\RetroBat\roms\devilutionx\diablo.game\DIABDAT.MPQ",
            Diablo, 1, [], 1, null, reglages, MultiplayerSucces.Coupes, clavierAuCoeur: true)!;

        Assert.Contains(" -retroarch.input_auto_game_focus 2 ", ligne);
        Assert.Contains(" -retroarch.savefile_directory \"E:\\RetroBat\\plugins\\APIExpose\\state\\nelfeplay\\haven\\saves\" ", ligne);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ligne, "input_auto_game_focus"));
    }

    [Fact]
    public void Une_partie_MULTIPLAYER_de_Diablo_sans_reglage_du_lanceur_donne_aussi_le_clavier_au_jeu()
    {
        var netplay = MultiplayerLaunchPlan.ArgumentsHote("NELFEPLAY_player_ab12cd34", "aaaa1111", "bbbb2222", "madrid");

        var ligne = MultiplayerLaunchPlan.Arguments("-p1index 0", "devilutionx", "devilutionx_nelfeplay", @"E:\r\diablo.game\DIABDAT.MPQ", Diablo, 2, netplay,
            clavierAuCoeur: true)!;

        Assert.Contains(" -retroarch.input_auto_game_focus 2 ", ligne);
        Assert.EndsWith("-rom \"E:\\r\\diablo.game\\DIABDAT.MPQ\"", ligne);
    }

    [Fact]
    public void Les_autres_coeurs_ne_changent_pas()
    {
        var netplay = MultiplayerLaunchPlan.ArgumentsHote("NELFEPLAY_player_ab12cd34", "aaaa1111", "bbbb2222", "madrid");

        var ligne = MultiplayerLaunchPlan.Arguments("-p1index 0", "fbneo", "fbneo", @"E:\RetroBat\roms\fbneo\mslug3.zip", Mslug3, 2, netplay,
            clavierAuCoeur: true)!;

        Assert.DoesNotContain("game_focus", ligne);
        Assert.Null(MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("fbneo", null, true));
        // le devilutionx autonome de RetroBat (exe) n'est pas notre coeur
        Assert.Null(MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx", null, true));
    }

    [Fact]
    public void Une_valeur_posee_par_l_appelant_est_gardee_et_les_reglages_recus_ne_sont_pas_modifies()
    {
        var recus = new Dictionary<string, string>(StringComparer.Ordinal) { [MultiplayerLaunchPlan.CleDuGameFocus] = "1" };

        var tous = MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx_nelfeplay", recus, true)!;

        Assert.Equal("1", tous[MultiplayerLaunchPlan.CleDuGameFocus]);
        Assert.Single(recus);
        Assert.Equal("2", MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx_nelfeplay", null, true)![MultiplayerLaunchPlan.CleDuGameFocus]);
    }

    [Fact]
    public void Sous_un_RetroArch_qui_ferme_la_manette_en_game_focus_Diablo_garde_le_clavier_de_RetroArch()
    {
        // Banc du 12/12 : sous la 1.22.2 de l'amont, en game focus, HOTKEY + START ne quitte plus le jeu. Sans le bon exe, rien ne change.
        var ligne = MultiplayerLaunchPlan.Arguments("", "devilutionx", "devilutionx_nelfeplay", @"E:\r\diablo.game\DIABDAT.MPQ", Diablo, 1, [])!;

        Assert.DoesNotContain("game_focus", ligne);
        Assert.Null(MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx_nelfeplay", null, false));
    }

    [Fact]
    public void Nelfeplay_3_garde_la_manette_en_game_focus_et_leve_les_portes_sans_le_replay_de_l_invite()
    {
        const string n3 = RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExeNelfePlay3;
        Assert.Contains(n3, RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus);
        Assert.Contains(n3, RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesConnus);
        // le replay de l'invite netplay attend l'essai du lot 3 entre deux bornes
        Assert.DoesNotContain(n3, RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiEnregistrentLeNetplay);
        // pose SOUS SA marque, l'API le garde ; sous la marque du lot 1, elle le retirerait (exe etranger a sa marque)
        var etat = new RetroBat.Api.Infrastructure.EtatNelfePlay(true, false, false, true, n3, n3, true, true, true, false);
        Assert.Equal(RetroBat.Api.Infrastructure.ActionNelfePlay.Rien, RetroBat.Api.Infrastructure.RetroArchNelfePlayService.Decider(etat));
        Assert.Equal(RetroBat.Api.Infrastructure.ActionNelfePlay.Retirer, RetroBat.Api.Infrastructure.RetroArchNelfePlayService.Decider(
            etat with { ExeDeLaMarque = RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExeNelfePlay }));
    }

    [Fact]
    public void Le_bon_RetroArch_se_reconnait_a_sa_marque_et_a_son_empreinte()
    {
        var dossier = Path.Combine(Path.GetTempPath(), "ra-focus-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(dossier, ".nelfeplay"));
        try
        {
            // la stable : aucune marque
            File.WriteAllBytes(Path.Combine(dossier, "retroarch.exe"), [1, 2, 3]);
            Assert.False(MultiplayerLaunchPlan.ClavierAuCoeurPossible(dossier));
            // une marque qui nomme l'exe d'essai, mais un autre exe en place
            File.WriteAllText(Path.Combine(dossier, ".nelfeplay", "build.txt"),
                "build=essai\nexe=" + RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus[0] + "\n");
            Assert.False(MultiplayerLaunchPlan.ClavierAuCoeurPossible(dossier));
            // les exes livres jusqu'ici (nelfeplay.1, nelfeplay.2) ferment la manette en game focus
            Assert.DoesNotContain(RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExeNelfePlay, RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus);
            Assert.DoesNotContain(RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExeNelfePlay2, RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus);
        }
        finally
        {
            try { Directory.Delete(dossier, recursive: true); } catch { }
        }
    }
}

using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 12/12 : le clavier de Diablo. Le coeur DevilutionX NelfePlay demande le clavier ; sans « game focus », RetroArch retirait au jeu
/// les lettres liees a un raccourci (o coupe le son, h remet a zero...) quand le joueur tapait dans la discussion du havre. Chaque
/// lancement du coeur (havre, aventure, MULTIPLAYER) passe <c>-retroarch.input_auto_game_focus 2</c> ; les autres coeurs, rien.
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
            Diablo, 1, [], 1, null, reglages, MultiplayerSucces.Coupes)!;

        Assert.Contains(" -retroarch.input_auto_game_focus 2 ", ligne);
        Assert.Contains(" -retroarch.savefile_directory \"E:\\RetroBat\\plugins\\APIExpose\\state\\nelfeplay\\haven\\saves\" ", ligne);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(ligne, "input_auto_game_focus"));
    }

    [Fact]
    public void Une_partie_MULTIPLAYER_de_Diablo_sans_reglage_du_lanceur_donne_aussi_le_clavier_au_jeu()
    {
        var netplay = MultiplayerLaunchPlan.ArgumentsHote("NELFEPLAY_player_ab12cd34", "aaaa1111", "bbbb2222", "madrid");

        var ligne = MultiplayerLaunchPlan.Arguments("-p1index 0", "devilutionx", "devilutionx_nelfeplay", @"E:\r\diablo.game\DIABDAT.MPQ", Diablo, 2, netplay)!;

        Assert.Contains(" -retroarch.input_auto_game_focus 2 ", ligne);
        Assert.EndsWith("-rom \"E:\\r\\diablo.game\\DIABDAT.MPQ\"", ligne);
    }

    [Fact]
    public void Les_autres_coeurs_ne_changent_pas()
    {
        var netplay = MultiplayerLaunchPlan.ArgumentsHote("NELFEPLAY_player_ab12cd34", "aaaa1111", "bbbb2222", "madrid");

        var ligne = MultiplayerLaunchPlan.Arguments("-p1index 0", "fbneo", "fbneo", @"E:\RetroBat\roms\fbneo\mslug3.zip", Mslug3, 2, netplay)!;

        Assert.DoesNotContain("game_focus", ligne);
        Assert.Null(MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("fbneo", null));
        // le devilutionx autonome de RetroBat (exe) n'est pas notre coeur
        Assert.Null(MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx", null));
    }

    [Fact]
    public void Une_valeur_posee_par_l_appelant_est_gardee_et_les_reglages_recus_ne_sont_pas_modifies()
    {
        var recus = new Dictionary<string, string>(StringComparer.Ordinal) { [MultiplayerLaunchPlan.CleDuGameFocus] = "1" };

        var tous = MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx_nelfeplay", recus)!;

        Assert.Equal("1", tous[MultiplayerLaunchPlan.CleDuGameFocus]);
        Assert.Single(recus);
        Assert.Equal("2", MultiplayerLaunchPlan.AvecLesReglagesDuCoeur("devilutionx_nelfeplay", null)![MultiplayerLaunchPlan.CleDuGameFocus]);
    }
}

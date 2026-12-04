using RetroBat.Api.Adventure;
using Xunit;

namespace RetroBat.Api.Tests;

public class AdventureGroupeMessageTests
{
    private static string Dit(bool diablo, int avant, string[]? pseudos, int apres, string? moi, int? place, string? hero)
        => AdventureGroupeMessage.Dire(AdventureGroupeMessage.Choisir(diablo, avant, pseudos, apres, moi, place, hero), (_, repli) => repli);

    [Fact]
    public void Meme_groupe_ou_premiere_partie_ne_dit_rien()
    {
        Assert.Equal("", Dit(true, 2, ["A", "B"], 2, "A", 1, null));
        Assert.Equal("", Dit(true, 0, null, 3, "A", 1, null));
    }

    [Fact]
    public void Diablo_a_un_autre_nombre_dit_monde_neuf_heros_gardes()
        => Assert.Equal("Last time: 2 players. With 3: new world, heroes kept.", Dit(true, 2, ["A", "B"], 3, "A", 1, null));

    [Fact]
    public void Cartouche_a_un_autre_nombre_dit_la_sauvegarde_du_jeu()
        => Assert.Equal("Last time: 2 players. With 3: restarts from the game save.", Dit(false, 2, ["A", "B"], 3, "C", 3, null));

    [Fact]
    public void Un_remplacant_joue_le_heros_de_l_absent()
        => Assert.Equal("You take RetroLife's place: you play his hero.", Dit(true, 2, ["A", "RetroLife"], 2, "C", 2, "h-retrolife"));

    [Fact]
    public void Le_joueur_en_plus_a_un_heros_neuf_devant_la_ligne_du_groupe_et_les_autres_non()
    {
        Assert.Equal("You join with a new level 1 hero. Last time: 2 players. With 3: new world, heroes kept.", Dit(true, 2, ["A", "B"], 3, "C", 3, null));
        Assert.Equal("Last time: 2 players. With 3: new world, heroes kept.", Dit(true, 2, ["A", "B"], 3, "A", 1, null));
    }

    [Fact]
    public void Le_coeur_se_reconnait_a_son_nom()
    {
        Assert.True(AdventureGroupeMessage.EstDiablo("devilutionx_nelfeplay"));
        Assert.False(AdventureGroupeMessage.EstDiablo("mgba_splitscreen"));
    }
}

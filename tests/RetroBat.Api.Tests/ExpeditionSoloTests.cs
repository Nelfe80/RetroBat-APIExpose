using RetroBat.Api.Adventure;
using RetroBat.Api.Adventure.Havre;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>LES EXPEDITIONS DU HAVRE EN SOLO (09/12) : un jeu a havre part a un joueur, tout autre jeu garde son minimum de deux.</summary>
public sealed class ExpeditionSoloTests
{
    [Theory]
    [InlineData(1, true, 1)]    // Diablo depuis le havre : un joueur
    [InlineData(1, false, 2)]   // les autres jeux : toujours deux au moins
    [InlineData(0, true, 2)]    // salle sans lancement lu : le minimum d'avant
    [InlineData(2, true, 2)]
    [InlineData(4, true, 4)]
    [InlineData(3, false, 3)]
    public void Le_nombre_de_joueurs_ne_descend_a_un_que_pour_un_jeu_a_havre(int lancement, bool jeuAHavre, int attendu)
        => Assert.Equal(attendu, ExpeditionSoloPur.Joueurs(lancement, jeuAHavre));

    [Theory]
    [InlineData(1, true, 0)]    // seul : personne a attendre, donc pas d'annulation « sans invite »
    [InlineData(1, false, 1)]   // un autre jeu : un invite au moins (comportement d'avant)
    [InlineData(2, true, 1)]
    [InlineData(4, true, 3)]
    [InlineData(2, false, 1)]
    public void Un_hote_seul_d_un_jeu_a_havre_n_attend_aucun_invite(int places, bool jeuAHavre, int attendu)
        => Assert.Equal(attendu, ExpeditionSoloPur.InvitesAttendus(places, jeuAHavre));

    [Fact]
    public void Le_depart_depuis_la_salle_demande_un_present_pour_une_expedition_et_deux_sinon()
    {
        Assert.Equal(1, ExpeditionSoloPur.PresentsMinimum(true));
        Assert.Equal(2, ExpeditionSoloPur.PresentsMinimum(false));
    }

    [Theory]
    [InlineData(1, "draft", true, true)]     // expedition solo : active, plus un brouillon a archiver
    [InlineData(1, null, true, true)]
    [InlineData(1, "draft", false, false)]   // un autre jeu lance seul : le brouillon reste un brouillon
    [InlineData(1, "active", true, false)]   // deja active : rien a faire
    [InlineData(0, "draft", true, false)]
    [InlineData(2, "draft", false, true)]    // inchange
    public void Une_expedition_solo_devient_une_aventure_active(int joueurs, string? etat, bool solo, bool attendu)
        => Assert.Equal(attendu, AdventureRefus.DoitEtreActivee(joueurs, etat, solo));

    [Fact]
    public void Le_portail_d_un_chef_seul_part_en_solo_et_un_membre_attend_toujours()
    {
        var p = new PortailFranchi(7, "caves", 9);
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(p, 0, estChef: false, dansUnGroupe: false, presents: 0));
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(p, 0, estChef: true, dansUnGroupe: true, presents: 1));
        Assert.Equal(SuiteDuPortail.Partir, HavrePur.DecisionDuPortail(p, 0, estChef: true, dansUnGroupe: true, presents: 2));
        Assert.Equal(SuiteDuPortail.Attendre, HavrePur.DecisionDuPortail(p, 0, estChef: false, dansUnGroupe: true, presents: 1));
        Assert.Equal(SuiteDuPortail.Rien, HavrePur.DecisionDuPortail(p, 7, estChef: true, dansUnGroupe: false, presents: 1));
    }

    [Fact]
    public void Le_corps_envoye_au_site_dit_haven_a_un_seul_joueur()
    {
        Assert.Equal("{\"players\":1,\"haven\":true}", System.Text.Json.JsonSerializer.Serialize(AdventureSiteClient.CorpsDUnNombre(1)));
        Assert.Equal("{\"players\":3}", System.Text.Json.JsonSerializer.Serialize(AdventureSiteClient.CorpsDUnNombre(3)));
    }

    [Fact]
    public void La_note_du_depart_se_prend_une_fois_et_s_oublie_apres_un_refus()
    {
        var departs = new DepartsDuHavre();
        var t = new DateTime(2026, 12, 9, 22, 0, 0, DateTimeKind.Utc);
        departs.Noter("devilutionx/diablo", "warrior", 5, t);
        departs.Oublier("devilutionx/diablo");
        Assert.Null(departs.Prendre("devilutionx/diablo", t));
        departs.Noter("devilutionx/diablo", "rogue", 9, t);
        departs.Oublier("autre/jeu");   // une autre note n'efface rien
        Assert.Equal(9, departs.Prendre("devilutionx/diablo", t)!.Niveau);
    }

    [Fact]
    public void Seule_la_salle_d_aventure_d_un_jeu_a_heros_compte_comme_un_havre()
    {
        var diablo = new MultiplayerGame { Id = "devilutionx/diablo", Heroes = new MultiplayerHeroes { Universe = "diablo" } };
        var kirby = new MultiplayerGame { Id = "gba/kirby" };
        var aventure = new MultiplayerRoom { Adventure = new MultiplayerAventure { Id = "av-1" } };
        var multi = new MultiplayerRoom();
        Assert.True(MultiplayerLaunchService.AUnHavre(aventure, diablo));
        Assert.False(MultiplayerLaunchService.AUnHavre(aventure, kirby));
        Assert.False(MultiplayerLaunchService.AUnHavre(multi, diablo));   // une salle MULTIPLAYER garde ses deux joueurs
    }

    [Fact]
    public void La_reprise_d_une_aventure_solo_ne_vaut_que_pour_un_jeu_a_havre()
    {
        var solo = new AdventureInfo { Seats = 4, Latest = new AdventureVersion { Players = 1 } };
        Assert.Equal(1, AdventureChoix.Joueurs(solo, 4, jeuAHavre: true));
        Assert.Equal(4, AdventureChoix.Joueurs(solo, 4));   // autre jeu : le minimum de deux, toutes les places
        var duo = new AdventureInfo { Seats = 4, Latest = new AdventureVersion { Players = 2 } };
        Assert.Equal(2, AdventureChoix.Joueurs(duo, 4, true));
        Assert.Equal(2, AdventureChoix.Joueurs(duo, 4));
    }
}

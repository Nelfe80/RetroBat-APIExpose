using RetroBat.Api.Multiplayer;
using Xunit;
using M = RetroBat.Api.Multiplayer.MultiplayerPanelModel;

namespace RetroBat.Api.Tests;

/// <summary>
/// La navigation du panneau MULTIPLAYER (V24-04, V24-07) : on entre par ◄ sur WAITING FOR PLAYERS…,
/// les onglets suivent le geste vers la gauche, ► sur l'onglet de droite rend la main a ES, B rend la
/// main ou ferme, B maintenu quitte la gameroom.
/// </summary>
public class MultiplayerPanelModelTests
{
    [Fact]
    public void Les_onglets_se_rangent_de_droite_a_gauche_et_restent_en_anglais()
    {
        Assert.Equal(["INVITE", "WAITING FOR FRIENDS", "FOR PLAYERS…"], M.Onglets.Select(M.Titre).ToArray());
        var m = new M();
        m.Ouvrir();
        Assert.Equal(M.Foyer.MenuEs, m.Etat);
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
    }

    [Fact]
    public void Gauche_entre_puis_avance_jusqu_au_mur()
    {
        var m = new M();
        m.Ouvrir();
        Assert.Equal(M.Effet.PrendreLeFocus, m.Gauche());
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());
        Assert.Equal(M.Onglet.WaitingForFriends, m.OngletCourant);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());
        Assert.Equal(M.Onglet.InviteFriends, m.OngletCourant);
        Assert.Equal(M.Effet.Rien, m.Gauche());   // le mur
        Assert.Equal(M.Onglet.InviteFriends, m.OngletCourant);
    }

    [Fact]
    public void Droite_revient_puis_rend_la_main_a_es_sur_la_porte()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        m.Gauche();
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
        Assert.Equal(M.Effet.Fermer, m.Droite());   // un seul geste ferme (04/12) : plus de panneau affiche sans la main
        Assert.Equal(M.Foyer.Ferme, m.Etat);
        Assert.Equal(M.Effet.Rien, m.Droite());
    }

    [Fact]
    public void Entrer_dans_le_panneau_n_active_que_l_onglet()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        m.PoserLesLignes(2);
        Assert.Equal(-1, m.Ligne);                    // WAITING FOR PLAYERS : aucun joueur surligne
        Assert.Equal(M.Effet.Rien, m.Bas());          // rien a choisir dans cet onglet
        Assert.Equal(-1, m.Ligne);
    }

    [Fact]
    public void Haut_et_bas_restent_dans_les_lignes_d_invite_friends()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        m.Gauche();
        m.Gauche();                                   // INVITE FRIENDS
        m.PoserLesLignes(2);
        Assert.Equal(-1, m.Ligne);
        Assert.Equal(M.Effet.Rien, m.Haut());
        Assert.Equal(M.Effet.ChargerLOnglet, m.Bas());
        Assert.Equal(0, m.Ligne);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Bas());
        Assert.Equal(1, m.Ligne);
        Assert.Equal(M.Effet.Rien, m.Bas());
        m.PoserLesLignes(1);
        Assert.Equal(0, m.Ligne);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Haut());
        Assert.Equal(-1, m.Ligne);                    // retour a l'onglet seul
    }

    [Fact]
    public void Seul_invite_friends_agit_sur_sa_ligne()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        m.PoserLesLignes(3);
        Assert.Equal(M.Effet.Rien, m.Valider());
        m.Gauche();
        m.Gauche();
        m.PoserLesLignes(0);
        Assert.Equal(M.Effet.Rien, m.Valider());   // personne a inviter
        m.PoserLesLignes(2);
        Assert.Equal(M.Effet.Rien, m.Valider());   // aucun ami choisi
        m.Bas();
        Assert.Equal(M.Effet.AgirSurLaLigne, m.Valider());
    }

    [Fact]
    public void Un_seul_b_ferme_le_panneau_et_rend_la_main()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        Assert.Equal(M.Foyer.Panneau, m.Etat);
        Assert.Equal(M.Effet.Fermer, m.Annuler());
        Assert.Equal(M.Foyer.Ferme, m.Etat);          // plus d'etat « affiche sans la main » apres un B
        Assert.Equal(M.Effet.Rien, m.Annuler());

        // Panneau seulement affiche (ouverture, ES a la main) : B ferme aussi.
        m.Ouvrir();
        Assert.Equal(M.Foyer.MenuEs, m.Etat);
        Assert.Equal(M.Effet.Fermer, m.Annuler());
    }

    [Fact]
    public void B_maintenu_avec_la_main_quitte_la_salle_et_ne_quitte_plus_tout_sans_la_main()
    {
        var m = new M();
        m.Ouvrir();
        m.Gauche();
        Assert.Equal(M.Effet.QuitterLaGameroom, m.AnnulerMaintenu());
        Assert.Equal(M.Foyer.Ferme, m.Etat);
        Assert.Equal(M.Effet.Rien, m.AnnulerMaintenu());

        // Sans la main : plus d'effet « tout quitter », le panneau se ferme seulement.
        m.Ouvrir();
        Assert.Equal(M.Effet.Fermer, m.AnnulerMaintenu());
        Assert.Equal(M.Foyer.Ferme, m.Etat);
        m.Ouvrir();
        m.Gauche();
        Assert.True(m.RendreLaMain());
        Assert.NotEqual(M.Effet.QuitterTouteLaSelection, m.AnnulerMaintenu());
    }

    [Fact]
    public void R_maintenu_quitte_toute_la_selection_seulement_avec_la_main()
    {
        var m = new M();
        Assert.Equal(M.Effet.Rien, m.ToutQuitterMaintenu());   // ferme
        m.Ouvrir();
        Assert.Equal(M.Effet.Rien, m.ToutQuitterMaintenu());   // affiche sans la main
        Assert.Equal(M.Foyer.MenuEs, m.Etat);
        m.Gauche();
        Assert.Equal(M.Effet.QuitterTouteLaSelection, m.ToutQuitterMaintenu());
        Assert.Equal(M.Foyer.Ferme, m.Etat);
    }

    [Fact]
    public void L_onglet_de_salle_cache_est_saute_dans_les_deux_sens()
    {
        var m = new M { OngletDeSalleCache = true };
        m.Ouvrir();
        m.Gauche();
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());
        Assert.Equal(M.Onglet.InviteFriends, m.OngletCourant);   // WAITING FOR FRIENDS (la salle) saute
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
    }

    [Fact]
    public void Une_fenetre_qui_passe_devant_rend_la_main_sans_fermer()
    {
        var m = new M();
        m.Ouvrir();
        Assert.False(m.RendreLaMain());          // ES navigue deja : rien a rendre
        m.Gauche();
        m.Gauche();
        Assert.True(m.RendreLaMain());
        Assert.Equal(M.Foyer.MenuEs, m.Etat);    // toujours ouvert : on attend un joueur
        Assert.Equal(M.Effet.PrendreLeFocus, m.Gauche());
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0, null)]
    [InlineData(25, 4)]
    [InlineData(60, 3)]
    [InlineData(120, 2)]
    [InlineData(300, 1)]
    public void La_latence_se_lit_en_quatre_barres(int? rtt, int? barres)
        => Assert.Equal(barres, MultiplayerPanelService.Barres(rtt));

    [Fact]
    public void La_couleur_d_un_joueur_ne_depend_que_de_sa_poignee()
    {
        Assert.Equal(MultiplayerPanelService.CouleurDe("aaaaaaaaaaaaaaaa"), MultiplayerPanelService.CouleurDe("aaaaaaaaaaaaaaaa"));
        Assert.Matches("^[0-9A-F]{6}$", MultiplayerPanelService.CouleurDe("bbbbbbbbbbbbbbbb"));
    }

    /// <summary>
    /// LES GAMEROOMS D'AMIS (28/10) : l'appui long d'un ami le mene dans la gameroom d'amis qui l'attend ; le panneau s'ouvre
    /// alors sur WAITING FOR FRIENDS, ES gardant la main, et ◄ ► continuent depuis cet onglet.
    /// </summary>
    [Fact]
    public void Une_gameroom_d_amis_ouvre_le_panneau_sur_waiting_for_friends()
    {
        var m = new M();
        m.Ouvrir();
        m.PlacerSurLOnglet(M.Onglet.WaitingForFriends);
        Assert.Equal((M.Foyer.MenuEs, M.Onglet.WaitingForFriends, -1), (m.Etat, m.OngletCourant, m.Ligne));
        // L'entree (◄ depuis ES, ou l'entree automatique) garde FOR FRIENDS.
        Assert.Equal(M.Effet.PrendreLeFocus, m.Gauche());
        Assert.Equal(M.Onglet.WaitingForFriends, m.OngletCourant);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());
        Assert.Equal(M.Onglet.InviteFriends, m.OngletCourant);
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);

        // Ferme depuis FOR FRIENDS (un seul B), puis rouvert : on y rentre par la porte posee par le service (la gameroom ou l'on attend).
        m.Gauche();
        Assert.Equal(M.Effet.Fermer, m.Annuler());
        m.Ouvrir();
        m.PoserLaPorte(M.Onglet.WaitingForFriends);
        m.Gauche();
        Assert.Equal(M.Onglet.WaitingForFriends, m.OngletCourant);
    }

    /// <summary>X chez l'ouvreur : un joueur de plus jusqu'au maximum du jeu, puis retour a ceux qui sont la (deux au moins).</summary>
    [Theory]
    [InlineData(2, 2, 4, 3)]
    [InlineData(3, 2, 4, 4)]
    [InlineData(4, 2, 4, 2)]
    [InlineData(4, 3, 4, 3)]   // trois deja la : jamais moins
    [InlineData(4, 1, 4, 2)]   // jamais une partie seul
    [InlineData(2, 3, 4, 3)]   // un ancien reglage sous les presents remonte a eux
    public void X_fait_tourner_le_nombre_de_joueurs_attendus(int actuelle, int presents, int maxDuJeu, int suivante)
        => Assert.Equal(suivante, M.TailleSuivante(actuelle, presents, maxDuJeu));

    // ── Defaut du 04/12 : premiere ouverture d'un jeu, gauche, droite, B : l'ecran noircit (ES a recu le B) et le panneau se ferme ──

    [Fact]
    public void Entree_automatique_ne_rejoue_pas_un_gauche_si_le_joueur_est_deja_entre()
    {
        var m = new M();
        m.Ouvrir();
        Assert.Equal(M.Effet.PrendreLeFocus, m.Gauche());   // le joueur entre lui-meme, juste avant l'API
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);

        Assert.Equal(M.Effet.Rien, m.EntrerAutomatiquement());   // avant : un gauche de plus, le panneau passait sur WAITING FOR FRIENDS
        Assert.Equal(M.Onglet.WaitingForPlayers, m.OngletCourant);
    }

    [Fact]
    public void Entree_automatique_entre_une_fois_et_ne_compte_pas_comme_navigation()
    {
        var m = new M();
        m.Ouvrir();
        Assert.Equal(M.Effet.PrendreLeFocus, m.EntrerAutomatiquement());
        Assert.Equal(M.Foyer.Panneau, m.Etat);
        Assert.False(m.ANavigue);
        Assert.Equal(M.Effet.Rien, m.EntrerAutomatiquement());   // deja entre
    }

    [Fact]
    public void Placement_tardif_ne_deplace_pas_un_joueur_qui_a_deja_navigue()
    {
        var m = new M();
        m.Ouvrir();
        m.EntrerAutomatiquement();                                   // onglet FOR PLAYERS
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());            // le joueur : WAITING FOR FRIENDS
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());            // INVITE
        Assert.False(m.PlacerSiPasNavigue(M.Onglet.WaitingForFriends));
        Assert.Equal(M.Onglet.InviteFriends, m.OngletCourant);       // il n'a pas bouge
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());            // droite : vers WAITING FOR FRIENDS, pas la main rendue a ES
        Assert.Equal(M.Onglet.WaitingForFriends, m.OngletCourant);
        Assert.Equal(M.Foyer.Panneau, m.Etat);
    }

    [Fact]
    public void Placement_tardif_place_un_joueur_qui_n_a_pas_navigue_apres_l_entree_automatique()
    {
        var m = new M();
        m.Ouvrir();
        m.EntrerAutomatiquement();
        Assert.True(m.PlacerSiPasNavigue(M.Onglet.WaitingForFriends));
        Assert.Equal(M.Onglet.WaitingForFriends, m.OngletCourant);
        Assert.False(m.ANavigue);
    }

    [Fact]
    public void Gauche_droite_B_apres_l_entree_automatique_ne_rend_la_main_qu_au_dernier_onglet_affiche()
    {
        var m = new M();
        m.Ouvrir();
        m.EntrerAutomatiquement();
        Assert.Equal(M.Effet.ChargerLOnglet, m.Gauche());   // WAITING FOR FRIENDS
        Assert.Equal(M.Effet.ChargerLOnglet, m.Droite());   // FOR PLAYERS… : on y reste, ES n'a pas la main
        Assert.Equal(M.Foyer.Panneau, m.Etat);
        Assert.Equal(M.Effet.Fermer, m.Droite());           // droite sur le dernier onglet ferme le panneau et rend la main (04/12)
        Assert.Equal(M.Foyer.Ferme, m.Etat);
    }
}

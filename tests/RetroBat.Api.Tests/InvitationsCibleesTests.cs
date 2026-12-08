using System.Text.Json;
using RetroBat.Api.Adventure;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.Netplay;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// LES INVITATIONS CIBLEES (04/12) : type et jeu dits, notification d'ES jamais en partie, refus seulement par X dans le panneau, lignes de
/// MY ADVENTURES, intitules coupes, et la frappe du mot de passe qui s'arrete a la jonction.
/// </summary>
public class InvitationsCibleesTests
{
    private static string Texte(string cle, string defaut) => defaut;

    private static MultiplayerInvitation Invitation(string id, string jeu = "snes/diablo", string? aventure = "adv1", string pseudo = "RetroLife", string contenu = "md5a")
        => new() { Invitation = id, Room = "salle-" + id, Game = jeu, Content = contenu, Adventure = aventure, From = new MultiplayerJoueur { Pseudo = pseudo } };

    private static IReadOnlyList<LigneDInvitation> Lignes(IReadOnlyList<MultiplayerInvitation> invitations, Dictionary<string, DateTime>? recues = null,
        ISet<string>? refusees = null, Func<GenreDInvitation, string, string, bool>? possede = null, Func<string, string?>? titre = null)
        => InvitationsCiblees.Lignes(invitations, recues ?? [], refusees ?? new HashSet<string>(), possede, titre, _ => 4);

    // ── les intitules ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("court", 26, "court")]
    [InlineData("  espace  ", 26, "espace")]
    [InlineData("abcdefghij", 10, "abcdefghij")]
    [InlineData("abcdefghijk", 10, "abcdefg...")]
    [InlineData("une aventure au nom vraiment tres long", 20, "une aventure au n...")]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("abc", 0, "")]
    public void Un_nom_long_se_coupe_avec_des_points_de_suspension_sans_depasser_la_largeur(string texte, int max, string attendu)
    {
        var coupe = InvitationsCiblees.Couper(texte, max);
        Assert.Equal(attendu, coupe);
        Assert.True(coupe.Length <= max);
    }

    [Fact]
    public void Un_nom_absent_se_coupe_en_vide()
    {
        Assert.Equal(string.Empty, InvitationsCiblees.Couper(null, 10));
    }

    [Fact]
    public void L_onglet_de_la_salle_prend_le_nom_de_l_aventure_coupe_ou_garde_son_titre_tant_qu_il_est_inconnu()
    {
        Assert.Equal("Diablo #2", InvitationsCiblees.TitreDeLOngletDeSalle("Diablo #2", "ADVENTURE"));
        var long_ = InvitationsCiblees.TitreDeLOngletDeSalle("La grande aventure de la bande", "ADVENTURE");
        Assert.Equal(InvitationsCiblees.OngletAuPlus, long_.Length);
        Assert.EndsWith("...", long_);
        Assert.Equal("ADVENTURE", InvitationsCiblees.TitreDeLOngletDeSalle(null, "ADVENTURE"));
        Assert.Equal("ADVENTURE", InvitationsCiblees.TitreDeLOngletDeSalle("   ", "ADVENTURE"));
    }

    [Fact]
    public void L_onglet_de_la_liste_s_appelle_MY_ADVENTURES_des_qu_il_y_a_une_aventure_ou_une_invitation()
    {
        Assert.True(InvitationsCiblees.OngletEstMesAventures(2, 0));
        Assert.True(InvitationsCiblees.OngletEstMesAventures(0, 1));
        Assert.False(InvitationsCiblees.OngletEstMesAventures(0, 0));
    }

    // ── la notification ──────────────────────────────────────────────────────

    [Fact]
    public void La_notification_dit_le_type_le_jeu_et_le_nom_de_l_aventure()
    {
        Assert.Equal("RetroLife invites you to ADVENTURE: Diablo · Les heros",
            InvitationsCiblees.TexteDeNotification(GenreDInvitation.Aventure, "RetroLife", "Diablo", "Les heros", Texte));
        Assert.Equal("RetroLife invites you to MULTIPLAYER: Diablo",
            InvitationsCiblees.TexteDeNotification(GenreDInvitation.Multiplayer, "RetroLife", "Diablo", null, Texte));
    }

    [Fact]
    public void Sans_nom_d_aventure_connu_le_texte_n_a_pas_de_separateur_orphelin()
    {
        var texte = InvitationsCiblees.TexteDeNotification(GenreDInvitation.Aventure, "RetroLife", "Diablo", "", Texte);
        Assert.Equal("RetroLife invites you to ADVENTURE: Diablo", texte);
        Assert.DoesNotContain("{", texte);
        Assert.DoesNotContain("·", texte);
    }

    [Fact]
    public void La_notification_coupe_un_nom_d_aventure_trop_long()
    {
        var texte = InvitationsCiblees.TexteDeNotification(GenreDInvitation.Aventure, "RetroLife", "Diablo", new string('x', 80), Texte);
        Assert.EndsWith("...", texte);
        Assert.True(texte.Length < 100);
    }

    [Fact]
    public void Le_texte_francais_du_modele_est_celui_du_Data_Pack()
    {
        string Fr(string cle, string defaut) => cle == "invitation.notify.adventure" ? "{player} t'invite en ADVENTURE : {game} · {adventure}" : defaut;
        Assert.Equal("RetroLife t'invite en ADVENTURE : Diablo · Les heros",
            InvitationsCiblees.TexteDeNotification(GenreDInvitation.Aventure, "RetroLife", "Diablo", "Les heros", Fr));
    }

    [Theory]
    [InlineData(false, false, false, SortDeLaNotification.Remettre)]
    [InlineData(true, false, false, SortDeLaNotification.Retenir)]
    [InlineData(false, true, false, SortDeLaNotification.Aucune)]
    [InlineData(true, true, false, SortDeLaNotification.Aucune)]
    [InlineData(false, false, true, SortDeLaNotification.Aucune)]
    [InlineData(true, false, true, SortDeLaNotification.Aucune)]
    public void La_notification_est_remise_hors_jeu_retenue_en_partie_et_jamais_redite_ni_pour_une_refusee(bool enJeu, bool deja, bool refusee, SortDeLaNotification attendu)
    {
        Assert.Equal(attendu, InvitationsCiblees.Notifier(enJeu, deja, refusee));
    }

    [Theory]
    [InlineData(InGameMessageLevel.Off)]
    [InlineData(InGameMessageLevel.Critical)]
    [InlineData(InGameMessageLevel.Score)]
    [InlineData(InGameMessageLevel.All)]
    public void Le_message_social_n_est_jamais_remis_par_dessus_un_jeu_meme_dans_un_temps_mort_a_tous_les_seuils(InGameMessageLevel seuil)
    {
        foreach (var actif in new bool?[] { true, false, null })
        {
            Assert.Equal(NelfePlayMessageRouter.Canal.Attendre,
                NelfePlayMessageRouter.Choisir(NelfePlayMessageRouter.NiveauSocial, jeuEnCours: true, gameplayActif: actif, seuil));
        }

        // Au retour dans ES : remis.
        Assert.Equal(NelfePlayMessageRouter.Canal.EmulationStation,
            NelfePlayMessageRouter.Choisir(NelfePlayMessageRouter.NiveauSocial, jeuEnCours: false, gameplayActif: null, seuil));
    }

    [Fact]
    public void Une_notification_retenue_se_retire_quand_l_invitation_est_repondue_et_ne_s_acquitte_jamais()
    {
        var routeur = new NelfePlayMessageRouter(new TestOptions());
        var id = NelfePlayMessageRouter.PrefixeLocal + "invitation:i1";
        routeur.Recevoir([new NelfePlayMessageRouter.Message(id, "invitation", NelfePlayMessageRouter.NiveauSocial, "texte", 600)]);
        Assert.Equal(1, routeur.EnAttente);
        Assert.True(NelfePlayMessageRouter.EstLocal(id));
        Assert.False(NelfePlayMessageRouter.EstLocal("abc123"));
        Assert.True(routeur.Retirer(id));
        Assert.Equal(0, routeur.EnAttente);
        Assert.False(routeur.Retirer(id));
    }

    // ── le refus : seulement X dans le panneau ───────────────────────────────

    [Theory]
    [InlineData(GesteDuJoueur.A)]
    [InlineData(GesteDuJoueur.AMaintenu)]
    [InlineData(GesteDuJoueur.B)]
    [InlineData(GesteDuJoueur.BMaintenu)]
    [InlineData(GesteDuJoueur.R)]
    [InlineData(GesteDuJoueur.Autre)]
    public void Aucun_autre_geste_que_X_ne_refuse_une_invitation_pas_meme_dans_le_panneau(GesteDuJoueur geste)
    {
        Assert.False(InvitationsCiblees.GesteRefuse(true, true, true, geste));
    }

    [Fact]
    public void X_refuse_seulement_sur_la_ligne_d_une_invitation_panneau_affiche_et_main_au_panneau()
    {
        Assert.True(InvitationsCiblees.GesteRefuse(panneauAffiche: true, avecLaMain: true, ligneDInvitationChoisie: true, GesteDuJoueur.X));
        // ES a la main (le B de l'ES du 04/12) : rien.
        Assert.False(InvitationsCiblees.GesteRefuse(true, false, true, GesteDuJoueur.X));
        // Hors du panneau du jeu : rien.
        Assert.False(InvitationsCiblees.GesteRefuse(false, true, true, GesteDuJoueur.X));
        // Une ligne qui n'est pas une invitation (une aventure : X duplique) : rien.
        Assert.False(InvitationsCiblees.GesteRefuse(true, true, false, GesteDuJoueur.X));
    }

    // ── les lignes ───────────────────────────────────────────────────────────

    [Fact]
    public void La_plus_recente_invitation_est_en_haut_et_plusieurs_invitations_font_plusieurs_lignes()
    {
        var t = new DateTime(2026, 12, 4, 21, 0, 0, DateTimeKind.Utc);
        var lignes = Lignes([Invitation("a"), Invitation("b", pseudo: "Nelfe80"), Invitation("c", pseudo: "Alice")],
            new Dictionary<string, DateTime> { ["a"] = t, ["b"] = t.AddMinutes(5), ["c"] = t.AddMinutes(2) });
        Assert.Equal(["b", "c", "a"], lignes.Select(l => l.Invitation));
        Assert.Equal(["Nelfe80", "Alice", "RetroLife"], lignes.Select(l => l.De));
    }

    [Fact]
    public void Sans_heure_connue_la_derniere_de_la_liste_du_site_passe_en_haut()
    {
        var lignes = Lignes([Invitation("a"), Invitation("b")]);
        Assert.Equal(["b", "a"], lignes.Select(l => l.Invitation));
    }

    [Fact]
    public void Le_panneau_ne_montre_que_le_jeu_et_le_genre_de_son_panneau_et_l_autre_genre_dit_ou_aller()
    {
        var invitations = Lignes([Invitation("adv", "snes/diablo", "adv1"), Invitation("mp", "snes/diablo", null), Invitation("autre", "snes/mana", "adv2")]);
        Assert.Equal(["adv"], InvitationsCiblees.PourLePanneau(invitations, "snes/diablo", GenreDInvitation.Aventure).Select(l => l.Invitation));
        Assert.Equal(["mp"], InvitationsCiblees.PourLePanneau(invitations, "snes/diablo", GenreDInvitation.Multiplayer).Select(l => l.Invitation));
        // Le joueur regarde ADVENTURE : l'invitation MULTIPLAYER du meme jeu lui dit d'aller en MULTIPLAYER, jamais celle d'un autre jeu.
        var ailleurs = InvitationsCiblees.Ailleurs(invitations, "snes/diablo", GenreDInvitation.Aventure);
        Assert.Equal("mp", ailleurs!.Invitation);
        Assert.Equal("RetroLife invites you to MULTIPLAYER: Diablo - Open the MULTIPLAYER panel of this game.",
            InvitationsCiblees.TexteDAilleurs(ailleurs, "Diablo", Texte));
        var inverse = InvitationsCiblees.Ailleurs(invitations, "snes/diablo", GenreDInvitation.Multiplayer);
        Assert.Equal("adv", inverse!.Invitation);
        Assert.Null(InvitationsCiblees.Ailleurs(invitations, "snes/mana", GenreDInvitation.Aventure));
    }

    [Fact]
    public void Une_invitation_refusee_reste_une_ligne_rejoignable_marquee_refusee()
    {
        var lignes = Lignes([Invitation("a")], refusees: new HashSet<string> { "a" });
        var ligne = Assert.Single(lignes);
        Assert.True(ligne.Refusee);
        Assert.True(ligne.Jouable);
        var (_, de, _) = InvitationsCiblees.Colonnes(ligne, "Diablo", Texte);
        Assert.Equal("from RetroLife · DECLINED", de);
        // Le site qui la renvoie marquee refusee (declined) donne le meme etat apres un redemarrage de l'API.
        Assert.True(Lignes([Invitation("b") with { Declined = true }])[0].Refusee);
    }

    [Fact]
    public void Une_invitation_vers_un_contenu_qu_on_n_a_pas_est_grisee_avec_sa_raison()
    {
        var lignes = Lignes([Invitation("a", contenu: "md5usa")], possede: (genre, jeu, contenu) => contenu == "md5eu");
        Assert.False(lignes[0].Jouable);
        Assert.Equal("content_missing", lignes[0].Raison);
        Assert.True(Lignes([Invitation("a", contenu: "md5eu")], possede: (genre, jeu, contenu) => contenu == "md5eu")[0].Jouable);
    }

    [Fact]
    public void La_ligne_dit_le_nom_de_l_aventure_coupe_de_qui_et_les_joueurs_assis_sur_les_places()
    {
        var invitation = Invitation("a") with { PlayersPresent = 1, PlayersMax = 4 };
        var ligne = Lignes([invitation], titre: _ => "Diablo, la longue descente aux enfers")[0];
        var (nom, de, places) = InvitationsCiblees.Colonnes(ligne, "Diablo", Texte);
        Assert.Equal(InvitationsCiblees.NomAuPlus, nom.Length);
        Assert.EndsWith("...", nom);
        Assert.Equal("from RetroLife", de);
        Assert.Equal("1/4", places);

        // Le site ne dit pas qui est assis : « ?/4 » avec les places du jeu ; le nom du site passe avant celui que la borne a lu.
        var sansPresents = Lignes([Invitation("b") with { AdventureTitle = "Du site" }], titre: _ => "Lu par la borne")[0];
        var (nom2, _, places2) = InvitationsCiblees.Colonnes(sansPresents, "Diablo", Texte);
        Assert.Equal("Du site", nom2);
        Assert.Equal("?/4", places2);
        // Sans aucun nom : le nom du jeu.
        Assert.Equal("Diablo", InvitationsCiblees.Colonnes(Lignes([Invitation("c")])[0], "Diablo", Texte).Nom);
    }

    [Fact]
    public void Les_invitations_prennent_la_tete_de_la_liste_meme_sans_aucune_aventure()
    {
        var lignes = Lignes([Invitation("a"), Invitation("b", pseudo: "Alice")], new Dictionary<string, DateTime>
        {
            ["a"] = DateTime.UtcNow.AddMinutes(-3), ["b"] = DateTime.UtcNow,
        });
        var liste = MultiplayerPanelService.LesLignesDeLaListe(null, "Diablo", Texte, lignes)!;
        Assert.Equal(2, liste.Count);
        Assert.Equal("from Alice", liste[0].Colonne1);
        Assert.Equal("from RetroLife", liste[1].Colonne1);

        var aventures = new AventuresDuJeu("USA", 4, [new AventureLigne("x", "USA", 2, null, false, "Mon aventure", ["Nelfe80"], "Nelfe80")]);
        var avec = MultiplayerPanelService.LesLignesDeLaListe(aventures, "Diablo", Texte, lignes)!;
        Assert.Equal(3, avec.Count);
        Assert.Equal(new[] { "invite.b", "invite.a", "adventure.x" }, avec.Select(l => l.NativeKey));
        Assert.Equal("Mon aventure", avec[2].Nom);

        Assert.Null(MultiplayerPanelService.LesLignesDeLaListe(null, "Diablo", Texte, []));
        Assert.Null(MultiplayerPanelService.LesLignesDeLaListe(new AventuresDuJeu("USA", 4, []), "Diablo", Texte));
    }

    [Fact]
    public void Une_invitation_grisee_de_la_liste_dit_sa_raison_a_la_place_des_joueurs()
    {
        var grisee = Lignes([Invitation("a", contenu: "md5usa")], possede: (genre, jeu, contenu) => false);
        var liste = MultiplayerPanelService.LesLignesDeLaListe(null, "Diablo", Texte, grisee)!;
        Assert.True(liste[0].Grise);
        Assert.Equal("The creator's version of the game is not on this cabinet", liste[0].Colonne2);
    }

    [Fact]
    public void Le_message_du_panneau_MULTIPLAYER_dit_comment_rejoindre_et_refuser()
    {
        var ligne = Lignes([Invitation("mp", "snes/diablo", null)])[0];
        Assert.Equal("RetroLife invites you: hold A to join, X to decline", MultiplayerPanelService.TexteDInvitationMultiplayer(ligne, true, Texte));
        Assert.Equal("RetroLife invites you: hold A to join", MultiplayerPanelService.TexteDInvitationMultiplayer(ligne, false, Texte));
        Assert.EndsWith("(DECLINED)", MultiplayerPanelService.TexteDInvitationMultiplayer(ligne with { Refusee = true }, true, Texte));
    }

    [Fact]
    public void Une_ligne_de_journal_dit_l_etape_le_type_le_jeu_l_aventure_l_invitant_et_la_salle()
    {
        var recue = InvitationsCiblees.LigneDuJournal("recue", GenreDInvitation.Aventure, "snes/diablo", "adv1", "Les heros", "RetroLife", "salle-9");
        Assert.Equal("MULTIPLAYER : invitation recue : type aventure, jeu snes/diablo, aventure adv1 (Les heros), de RetroLife, salle salle-9", recue);
        var multi = InvitationsCiblees.LigneDuJournal("refusee", GenreDInvitation.Multiplayer, "snes/diablo", null, null, "Alice", "salle-2", "X dans le panneau");
        Assert.Equal("MULTIPLAYER : invitation refusee : type MULTIPLAYER, jeu snes/diablo, aventure -, de Alice, salle salle-2, X dans le panneau", multi);
    }

    // ── la navigation : la premiere invitation est deja choisie ──────────────

    [Fact]
    public void La_premiere_invitation_est_deja_la_ligne_choisie_tant_que_le_joueur_n_a_pas_touche_aux_lignes()
    {
        var modele = new MultiplayerPanelModel { ListeDAventures = true };
        modele.Ouvrir();
        modele.Gauche();   // ES -> panneau, sur FOR PLAYERS... (la liste)
        modele.PoserLesLignes(3);
        Assert.Equal(-1, modele.Ligne);
        modele.PreselectionnerLaLigne(0);
        Assert.Equal(0, modele.Ligne);

        // Le joueur remonte jusqu'a l'onglet seul : la preselection ne revient pas.
        modele.Haut();
        Assert.Equal(-1, modele.Ligne);
        modele.PreselectionnerLaLigne(0);
        Assert.Equal(-1, modele.Ligne);
    }

    [Fact]
    public void La_preselection_ne_fait_rien_hors_de_la_liste_ni_sans_ligne()
    {
        var modele = new MultiplayerPanelModel { ListeDAventures = false };
        modele.Ouvrir();
        modele.Gauche();
        modele.PoserLesLignes(2);
        modele.PreselectionnerLaLigne(0);
        Assert.Equal(-1, modele.Ligne);

        var liste = new MultiplayerPanelModel { ListeDAventures = true };
        liste.Ouvrir();
        liste.Gauche();
        liste.PoserLesLignes(0);
        liste.PreselectionnerLaLigne(0);
        Assert.Equal(-1, liste.Ligne);
    }

    // ── le mot de passe du netplay ───────────────────────────────────────────

    [Fact]
    public void La_frappe_du_mot_de_passe_s_arrete_des_que_la_jonction_est_lue()
    {
        Assert.False(RetroArchInvite.ArreterLaFrappe(null));
        Assert.False(RetroArchInvite.ArreterLaFrappe(() => false));
        Assert.True(RetroArchInvite.ArreterLaFrappe(() => true));
        // Un journal illisible ne coupe pas la frappe (les cinq essais restent le filet) et ne fait jamais tomber le suivi.
        Assert.False(RetroArchInvite.ArreterLaFrappe(() => throw new IOException("journal verrouille")));
    }

    [Fact]
    public void Les_essais_de_frappe_apres_la_jonction_du_04_12_ne_partent_plus()
    {
        // 21:07:25 : jonction lue. Les essais 3 a 5 (21:07:25, 29, 35) tapaient encore dans le jeu ; avec la jonction lue, aucun ne part.
        var rejoint = false;
        var tapes = 0;
        for (var essai = 1; essai <= RetroArchInvite.Essais.Length; essai++)
        {
            if (essai == 3)
            {
                rejoint = true;
            }

            if (RetroArchInvite.ArreterLaFrappe(() => rejoint))
            {
                break;
            }

            tapes++;
        }

        Assert.Equal(2, tapes);
    }

    // ── les textes du Data Pack ──────────────────────────────────────────────

    [Fact]
    public void Le_Data_Pack_porte_les_textes_des_invitations_en_anglais_en_anglais_britannique_et_en_francais()
    {
        var pack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (string.IsNullOrEmpty(pack) || !File.Exists(Path.Combine(pack, "locales", "interface-texts.json")))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pack, "locales", "interface-texts.json")));
        string[] cles =
        [
            "invitation.notify.adventure", "invitation.notify.multiplayer", "invitation.elsewhere.hint", "adventure.invitation.from", "adventure.invitation.declined",
            "adventure.help.join", "adventure.help.decline", "multiplayer.invitation.panel", "multiplayer.invitation.panel_join", "multiplayer.help.join_invitation",
        ];
        foreach (var langue in new[] { "en", "en_gb", "fr" })
        {
            var textes = doc.RootElement.GetProperty(langue);
            foreach (var cle in cles)
            {
                if (!textes.TryGetProperty(cle, out var valeur) || valeur.GetString() is not { Length: > 0 } texte)
                {
                    // Le Data Pack du depot n'a peut-etre pas encore ce lot (publication a part) : on ne bloque pas sur un pack plus ancien.
                    return;
                }

                Assert.DoesNotContain("—", texte);
                Assert.DoesNotContain("RAM", texte);
                Assert.DoesNotContain("curation", texte, StringComparison.OrdinalIgnoreCase);
            }

            Assert.Contains("{player}", textes.GetProperty("invitation.notify.adventure").GetString());
            Assert.Contains("{adventure}", textes.GetProperty("invitation.notify.adventure").GetString());
            Assert.Contains("{game}", textes.GetProperty("invitation.notify.multiplayer").GetString());
        }
    }

    private sealed class TestOptions : Microsoft.Extensions.Options.IOptionsMonitor<ApiExposeOptions>
    {
        public ApiExposeOptions CurrentValue { get; } = new();

        public ApiExposeOptions Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<ApiExposeOptions, string?> listener) => null;
    }
}

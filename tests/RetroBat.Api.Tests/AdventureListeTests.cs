using System.Text;
using System.Text.Json;
using RetroBat.Api.Adventure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 27/11 : brouillon, activation, liste d'aventures en lignes (nom, date, joueurs), refus propres a Adventure.
/// Le contrat du site : E:\claude_travail\temp\adventure\CONTRAT.md, section 27/11.
/// </summary>
public sealed class AdventureListeTests
{
    private sealed class Bouteille(Func<HttpRequestMessage, (int Statut, string Corps)> reponse) : HttpMessageHandler
    {
        public List<string> Appels { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage requete, CancellationToken ct)
        {
            Appels.Add(requete.Method + " " + requete.RequestUri!.AbsolutePath);
            var (statut, corps) = reponse(requete);
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)statut) { Content = new StringContent(corps, Encoding.UTF8, "application/json") });
        }
    }

    private static AdventureSiteClient Client(Bouteille b) => new(() => new HttpClient(b) { BaseAddress = new Uri("https://nelfeplay.test") });

    [Fact]
    public async Task Creer_rend_un_brouillon_ou_la_raison_du_refus()
    {
        var b = new Bouteille(r => (200, """{"ok":true,"reused":true,"adventure":{"id":"av1","game":"g","content":"c","places":4,"state":"draft","draft":true}}"""));
        var (aventure, raison) = await Client(b).CreerAvecRaisonAsync("g", "c", 4, AdventureModes.Exclusive, null, null, null, CancellationToken.None);
        Assert.Null(raison);
        Assert.True(aventure!.EstUnBrouillon);

        var refuse = new Bouteille(r => (429, """{"ok":false,"reason":"rate_limited"}"""));
        Assert.Equal((null, "rate_limited"), await Client(refuse).CreerAvecRaisonAsync("g", "c", 4, AdventureModes.Exclusive, null, null, null, CancellationToken.None));
        Assert.Equal((null, "offline"), await new AdventureSiteClient(() => null).CreerAvecRaisonAsync("g", "c", 4, AdventureModes.Exclusive, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task L_activation_appelle_la_route_activate_et_rend_la_raison_du_site()
    {
        var b = new Bouteille(r => r.RequestUri!.AbsolutePath.EndsWith("/av1/activate", StringComparison.Ordinal)
            ? (200, """{"ok":true,"activated":true,"adventure":{"id":"av1"}}""")
            : (409, """{"ok":false,"reason":"not_enough_players"}"""));
        var client = Client(b);
        Assert.Equal((true, (string?)null), await client.ActiverAsync("av1", 2, CancellationToken.None));
        Assert.Equal((false, (string?)"not_enough_players"), await client.ActiverAsync("av2", 1, CancellationToken.None));
        Assert.Equal((false, (string?)"offline"), await new AdventureSiteClient(() => null).ActiverAsync("av1", 2, CancellationToken.None));
        Assert.Equal(["POST /api/v1/agent/adventure/av1/activate", "POST /api/v1/agent/adventure/av2/activate"], b.Appels);
    }

    [Fact]
    public async Task La_liste_du_site_rend_le_nom_la_date_et_les_joueurs_par_place()
    {
        var b = new Bouteille(r => (200, """{"ok":true,"adventures":[{"id":"a1","game":"g","title":"Kirby #2","places":4,"state":"active","members":2,"last_played_at":"2026-11-27T20:30:00Z","participants":["alice","bob"],"session":{"room":"r1"}}],"invitations":[]}"""));
        var mine = await Client(b).MesAventuresAsync(CancellationToken.None);
        var a = Assert.Single(mine!.Aventures);
        Assert.Equal("Kirby #2", a.Name);
        Assert.Equal(["alice", "bob"], a.Pseudos.ToArray());
        Assert.Equal(new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc), a.LastPlayedUtc);
        Assert.False(a.EstUnBrouillon);
    }

    [Fact]
    public void Les_lignes_montrent_les_actives_de_ce_jeu_la_derniere_partie_d_abord_sans_brouillon()
    {
        var t = new DateTime(2026, 11, 27, 20, 0, 0, DateTimeKind.Utc);
        AdventureInfo A(string id, string jeu, string? etat, DateTime? date, params string[] pseudos)
            => new() { Id = id, Game = jeu, Name = "Nom " + id, Seats = 4, State = etat, LastPlayedUtc = date, Pseudos = pseudos, Content = "c" };
        var lignes = AdventureLancement.LesLignes(
            [A("vieille", "g", "active", t.AddDays(-3), "alice", "bob"), A("brouillon", "g", "draft", t.AddHours(1)), A("autre", "h", "active", t),
             A("recente", "g", "active", t, "alice", "carl", "dora"), A("ancienne-api", "g", null, null)],
            "g", c => "Europe", "c");
        Assert.Equal(["recente", "vieille", "ancienne-api"], lignes.Select(l => l.Id).ToArray());
        Assert.Equal("Nom recente", lignes[0].Titre);
        Assert.Equal(["alice", "carl", "dora"], lignes[0].Pseudos!.ToArray());
        Assert.Equal(t, lignes[0].Date);
        Assert.Null(lignes[2].Date);
    }

    private static string Texte(string cle, string defaut) => defaut;

    [Fact]
    public void L_onglet_est_une_liste_de_lignes_avec_nom_date_et_joueurs_et_se_choisit()
    {
        var t = new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc);
        var local = t.ToLocalTime().ToString("dd/MM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var (lignes, haut) = MultiplayerPanelService.LesAventures(new AventuresDuJeu("Europe", 4,
            [new AventureLigne("a1", "Europe", 3, t, true, "Kirby #2", ["alice", "bob", "carl"]), new AventureLigne("a0", "USA", 2, null, false)]),
            "Kirby", 4, Texte);
        Assert.Equal("HOLD A : START A NEW ADVENTURE (Europe, 4 seats)", haut);
        Assert.Equal(2, lignes.Count);
        Assert.Equal("Kirby #2", lignes[0].Nom);
        Assert.Equal(local + " · alice, bob, carl · IN PROGRESS", lignes[0].Etat);
        // Sans titre ni pseudos : le jeu et sa version, le nombre de joueurs.
        Assert.Equal("Kirby (USA)", lignes[1].Nom);
        Assert.Equal("2 players", lignes[1].Etat);
        // Des lignes, pas des tuiles : ni place ni case libre.
        Assert.All(lignes, l => { Assert.Null(l.Place); Assert.False(l.Libre); });

        // Sans aventure : une ligne d'information, qui ne se choisit pas.
        Assert.Equal("NO ADVENTURE YET FOR THIS GAME", MultiplayerPanelService.LesAventures(new AventuresDuJeu("Europe", 4, []), "Kirby", 4, Texte).Lignes[0].Nom);
    }

    [Fact]
    public void Les_lignes_de_l_onglet_NEW_ADVENTURE_se_choisissent_seulement_pour_une_aventure()
    {
        var modele = new MultiplayerPanelModel();
        modele.Ouvrir();
        modele.Gauche();   // menu d'ES -> panneau, sur FOR PLAYERS
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, modele.OngletCourant);

        modele.PoserLesLignes(2);
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, modele.Bas());   // MULTIPLAYER : aucune ligne a choisir
        Assert.Equal(-1, modele.Ligne);

        modele.ListeDAventures = true;
        modele.PoserLesLignes(2);
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, modele.Valider());   // ligne du haut : rien (c'est l'appui long qui crée)
        modele.Bas();
        Assert.Equal(0, modele.Ligne);
        Assert.Equal(MultiplayerPanelModel.Effet.AgirSurLaLigne, modele.Valider());
        modele.Bas();
        modele.Bas();
        Assert.Equal(1, modele.Ligne);   // borné
        modele.Haut();
        modele.Haut();
        Assert.Equal(-1, modele.Ligne);
        modele.PoserLesLignes(0);        // « NO ADVENTURE YET » : rien à choisir
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, modele.Bas());
    }

    [Theory]
    [InlineData("rate_limited", "Too many adventures")]
    [InlineData("bad_players", "at least two players")]
    [InlineData("not_enough_players", "at least two players")]
    [InlineData("offline", "not answering")]
    [InlineData("n_importe_quoi", "Could not start")]
    public void Chaque_refus_du_site_a_son_propre_texte_Adventure_jamais_un_texte_MULTIPLAYER(string raison, string contient)
    {
        var texte = AdventureRefus.Texte(raison, Texte);
        Assert.Contains(contient, texte);
        Assert.DoesNotContain("MULTIPLAYER", texte);
        Assert.StartsWith("adventure.refused.", AdventureRefus.Cle(raison));

        // Sur le panneau : un jeu d'Adventure prend le texte d'Adventure, un jeu MULTIPLAYER garde le sien.
        var panneau = MultiplayerPanelService.TexteDuRefus(raison, true, c => c, Texte);
        Assert.Equal(texte, panneau);
        Assert.Equal("multiplayer.refused.other", MultiplayerPanelService.TexteDuRefus(raison, false, c => c, Texte));
    }

    [Fact]
    public void Le_Data_Pack_porte_un_texte_pour_chaque_refus_et_chaque_ligne_en_anglais_et_en_francais()
    {
        var pack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (string.IsNullOrEmpty(pack) || !File.Exists(Path.Combine(pack, "locales", "interface-texts.json")))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pack, "locales", "interface-texts.json")));
        var cles = AdventureRefus.Connus.Keys.Select(r => "adventure.refused." + r)
            .Concat(["adventure.new.selected", "adventure.help.select"]).ToList();
        foreach (var langue in new[] { "en", "en_gb", "fr" })
        {
            var textes = doc.RootElement.GetProperty(langue);
            foreach (var cle in cles)
            {
                Assert.True(textes.TryGetProperty(cle, out var valeur) && valeur.GetString()!.Length > 0, langue + " : " + cle);
                Assert.DoesNotContain("—", valeur.GetString());
                Assert.DoesNotContain("RAM", valeur.GetString());
            }
        }
    }

    [Fact]
    public void Le_rendu_de_la_liste_passe_au_dessin()
    {
        var t = new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc);
        var (lignes, haut) = MultiplayerPanelService.LesAventures(new AventuresDuJeu("Europe", 4,
            [new AventureLigne("a1", "Europe", 3, t, true, "Kirby #2", ["alice", "bob", "carl"]), new AventureLigne("a0", "Europe", 2, t.AddDays(-2), false, "Kirby #1", ["alice", "bob"])]),
            "Kirby", 4, Texte);
        var style = EsMenuStyle.Lire(null);
        var contenu = new LeaderboardOverlayService.ContenuMultiplayer(["INVITE", "ADVENTURE", "NEW ADVENTURE (HOLD A)"], 2, true, string.Empty, haut, string.Empty, null,
            lignes, 0, string.Empty, string.Empty, [new("dpad_leftright", "TAB")], Logo: AdventureCollection.Logo,
            Disposition: LeaderboardOverlayService.DispositionDesJoueurs.Liste);
        var png = LeaderboardOverlayService.ApercuMultiplayer(style, contenu, "", "", "", Microsoft.Extensions.Logging.Abstractions.NullLogger<LeaderboardOverlayService>.Instance);
        Assert.NotEmpty(png);
        var sortie = Environment.GetEnvironmentVariable("NELFEPLAY_APERCUS");
        if (!string.IsNullOrWhiteSpace(sortie))
        {
            var dossier = Directory.CreateDirectory(Path.Combine(sortie, "adventure_panel"));
            File.WriteAllBytes(Path.Combine(dossier.FullName, "4-liste-des-aventures.png"), png);
        }
    }

    [Fact]
    public void Sans_aventure_la_consigne_passe_au_centre_et_la_liste_reste_sinon()
    {
        var vide = new AventuresDuJeu("Europe", 4, []);
        var (lignesVides, haut) = MultiplayerPanelService.LesAventures(vide, "Four Swords", 4, Texte);
        Assert.Equal("HOLD A : START A NEW ADVENTURE (Europe, 4 seats)", MultiplayerPanelService.ConsigneAuCentre(vide, haut));
        var t = new DateTime(2026, 11, 27, 20, 30, 0, DateTimeKind.Utc);
        Assert.Equal(string.Empty, MultiplayerPanelService.ConsigneAuCentre(new AventuresDuJeu("Europe", 4, [new AventureLigne("a1", "Europe", 2, t, false, "x", ["a"])]), haut));
        Assert.Equal(string.Empty, MultiplayerPanelService.ConsigneAuCentre(null, haut));
        Assert.Equal(string.Empty, MultiplayerPanelService.ConsigneAuCentre(new AventuresDuJeu("", 4, null), haut));

        var style = EsMenuStyle.Lire(null);
        var log = Microsoft.Extensions.Logging.Abstractions.NullLogger<LeaderboardOverlayService>.Instance;
        var aides = new List<LeaderboardOverlayService.Aide> { new("dpad_leftright", "TAB") };
        var avant = new LeaderboardOverlayService.ContenuMultiplayer(["INVITE", "ADVENTURE", "CREATE"], 2, true, string.Empty, haut, string.Empty, null,
            lignesVides, 0, string.Empty, string.Empty, aides, Logo: AdventureCollection.Logo);
        var apres = new LeaderboardOverlayService.ContenuMultiplayer(["INVITE", "ADVENTURE", "CREATE"], 2, true, string.Empty,
            MultiplayerPanelService.InfoDuJeuAventure("Four Swords", "Europe", Texte), string.Empty, null,
            [], -1, string.Empty, string.Empty, aides, Logo: AdventureCollection.Logo, Consigne: haut);
        var pngAvant = LeaderboardOverlayService.ApercuMultiplayer(style, avant, "", "", "", log);
        var pngApres = LeaderboardOverlayService.ApercuMultiplayer(style, apres, "", "", "", log);
        Assert.NotEmpty(pngAvant);
        Assert.NotEmpty(pngApres);
        var sortie = Environment.GetEnvironmentVariable("NELFEPLAY_APERCUS");
        if (!string.IsNullOrWhiteSpace(sortie))
        {
            var dossier = Directory.CreateDirectory(Path.Combine(sortie, "adventure", "captures_create"));
            File.WriteAllBytes(Path.Combine(dossier.FullName, "avant.png"), pngAvant);
            File.WriteAllBytes(Path.Combine(dossier.FullName, "apres.png"), pngApres);
        }
    }

    [Fact]
    public void A_maintenu_part_depuis_l_onglet_du_milieu_jamais_depuis_la_liste_et_A_court_ouvre_la_ligne()
    {
        var liste = MultiplayerPanelModel.Onglet.WaitingForPlayers;
        // 04/12 : plus de creation depuis MY ADVENTURES ; A maintenu part sur l'onglet du milieu seulement.
        Assert.False(MultiplayerPanelService.ADepartSurLOnglet(true, liste));
        Assert.True(MultiplayerPanelService.ADepartSurLOnglet(true, MultiplayerPanelModel.Onglet.WaitingForFriends));
        Assert.False(MultiplayerPanelService.ADepartSurLOnglet(false, MultiplayerPanelModel.Onglet.WaitingForFriends));
        Assert.False(MultiplayerPanelService.ADepartSurLOnglet(true, MultiplayerPanelModel.Onglet.InviteFriends));
        // A court sur une ligne choisie ouvre cette ligne (effet du modele), A court sans ligne ne fait rien.
        var m = new MultiplayerPanelModel();
        m.Ouvrir();
        m.ListeDAventures = true;
        m.Gauche();
        m.PoserLesLignes(2);
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, m.Valider());
        m.Bas();
        Assert.Equal(MultiplayerPanelModel.Effet.AgirSurLaLigne, m.Valider());
    }

    [Fact]
    public void La_barre_du_bas_montre_la_touche_pour_partir_sur_l_onglet_du_milieu_seulement()
    {
        Assert.True(MultiplayerPanelService.AfficheLaTouchePourPartir(true, MultiplayerPanelModel.Onglet.WaitingForFriends));
        Assert.False(MultiplayerPanelService.AfficheLaTouchePourPartir(true, MultiplayerPanelModel.Onglet.WaitingForPlayers));
        Assert.False(MultiplayerPanelService.AfficheLaTouchePourPartir(true, MultiplayerPanelModel.Onglet.InviteFriends));
        Assert.False(MultiplayerPanelService.AfficheLaTouchePourPartir(false, MultiplayerPanelModel.Onglet.WaitingForFriends));
    }

    [Fact]
    public void Les_trois_onglets_d_Adventure_sont_toujours_la_et_celui_du_milieu_prend_le_nom_de_l_aventure_de_la_salle()
    {
        var sans = MultiplayerPanelService.OngletsAventure("INVITE", null, "NEW ADVENTURE", "MY ADVENTURES");
        Assert.Equal(["INVITE", "NEW ADVENTURE", "MY ADVENTURES"], sans);
        // Dans la salle d'une aventure enregistree : son nom, coupe a 16 caracteres ; en la quittant, NEW ADVENTURE revient.
        var avec = MultiplayerPanelService.OngletsAventure("INVITE", "Les heros de la vallee", "NEW ADVENTURE", "MY ADVENTURES");
        Assert.Equal(3, avec.Count);
        Assert.InRange(avec[1].Length, 1, InvitationsCiblees.OngletAuPlus);   // points de suspension compris
        Assert.EndsWith("...", avec[1]);
        Assert.Equal("Diablo #2", MultiplayerPanelService.OngletsAventure("INVITE", "Diablo #2", "NEW ADVENTURE", "MY ADVENTURES")[1]);
        Assert.DoesNotContain("CREATE", avec);
    }

    [Fact]
    public void Le_panneau_s_ouvre_sur_la_salle_si_on_y_est_sur_MY_ADVENTURES_avec_une_invitation_ou_une_aventure_sinon_sur_NEW_ADVENTURE()
    {
        var milieu = MultiplayerPanelModel.Onglet.WaitingForFriends;
        var liste = MultiplayerPanelModel.Onglet.WaitingForPlayers;
        Assert.Equal(milieu, MultiplayerPanelService.OngletDEntreeAventure(false));
        Assert.Equal(milieu, MultiplayerPanelService.OngletDEntreeAventure(true, 2, 3));
        Assert.Equal(liste, MultiplayerPanelService.OngletDEntreeAventure(false, 1, 0));
        Assert.Equal(liste, MultiplayerPanelService.OngletDEntreeAventure(false, 0, 2));
        var vide = new AventuresDuJeu("Europe", 4, []);
        Assert.True(MultiplayerPanelService.PeutOuvrirLePanneauAventure(vide, false, false));
        Assert.True(MultiplayerPanelService.PeutOuvrirLePanneauAventure(new AventuresDuJeu("", 4, null), true, false));
        Assert.True(MultiplayerPanelService.PeutOuvrirLePanneauAventure(null, false, true));
        Assert.False(MultiplayerPanelService.PeutOuvrirLePanneauAventure(new AventuresDuJeu("", 4, null), false, false));
        Assert.False(MultiplayerPanelService.PeutOuvrirLePanneauAventure(null, false, false));
    }

    [Fact]
    public void L_onglet_ADVENTURE_est_absent_sans_salle_et_la_navigation_le_saute()
    {
        var m = new MultiplayerPanelModel { OngletDeSalleCache = true };
        m.Ouvrir();
        m.Gauche();   // entre sur la liste (derniere)
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);
        Assert.Equal(1, m.IndexAffiche);   // deux onglets affiches : INVITE, liste
        m.Gauche();
        Assert.Equal(MultiplayerPanelModel.Onglet.InviteFriends, m.OngletCourant);
        Assert.Equal(0, m.IndexAffiche);
        m.Droite();
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);   // saute WAITING FOR FRIENDS
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, new MultiplayerPanelModel { OngletDeSalleCache = true }.Gauche());

        // Avec la salle, les trois onglets et l'index plein.
        var avec = new MultiplayerPanelModel();
        avec.Ouvrir();
        avec.Gauche();
        avec.Gauche();
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForFriends, avec.OngletCourant);
        Assert.Equal(1, avec.IndexAffiche);
        avec.Droite();
        Assert.Equal(2, avec.IndexAffiche);
    }

    [Fact]
    public void Le_Data_Pack_porte_la_touche_de_creation_et_aucun_ami_en_ligne()
    {
        var pack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (string.IsNullOrEmpty(pack) || !File.Exists(Path.Combine(pack, "locales", "interface-texts.json")))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pack, "locales", "interface-texts.json")));
        foreach (var langue in new[] { "en", "en_gb", "fr" })
        {
            var textes = doc.RootElement.GetProperty(langue);
            if (!textes.TryGetProperty("adventure.help.create", out _))
            {
                return;   // Data Pack de la 1.9.239 sans ces textes : les replis du code servent
            }

            Assert.True(textes.TryGetProperty("multiplayer.friends.none", out var v) && v.GetString()!.Length > 0, langue);
        }
    }

    [Fact]
    public void Le_Data_Pack_dit_ouvrir_nouvelle_aventure_et_tout_quitter_sans_doublon_avec_les_fleches()
    {
        var pack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (string.IsNullOrEmpty(pack) || !File.Exists(Path.Combine(pack, "locales", "interface-texts.json")))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(pack, "locales", "interface-texts.json")));
        var attendu = new Dictionary<string, (string Select, string Create, string LeaveAll)>
        {
            ["en"] = ("open", "hold: new adventure", "hold: leave all"),
            ["en_gb"] = ("open", "hold: new adventure", "hold: leave all"),
            ["fr"] = ("ouvrir", "maintenu : nouvelle aventure", "maintenu : tout quitter"),
        };
        foreach (var (langue, (select, create, toutQuitter)) in attendu)
        {
            var textes = doc.RootElement.GetProperty(langue);
            if (!textes.TryGetProperty("multiplayer.help.leave_all", out _))
            {
                return;   // Data Pack sans ces textes : les replis du code servent
            }

            Assert.Equal(select, textes.GetProperty("adventure.help.select").GetString());
            Assert.Equal(create, textes.GetProperty("adventure.help.create").GetString());
            Assert.Equal(toutQuitter, textes.GetProperty("multiplayer.help.leave_all").GetString());
        }
    }

    [Fact]
    public void La_liste_en_lignes_donne_nom_date_et_joueurs_et_garde_l_ordre_des_lignes_choisies()
    {
        var t = new DateTime(2026, 12, 3, 20, 30, 0, DateTimeKind.Utc);
        var local = t.ToLocalTime().ToString("dd/MM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var etat = new AventuresDuJeu("Europe", 4,
        [
            new AventureLigne("a1", "Europe", 3, t, false, "Kirby #2", ["alice", "bob", "carl"]),
            new AventureLigne("a2", "Europe", 4, t, false, "Kirby #1", ["alexandrine", "bartholomew", "constantin", "dominique"]),
            new AventureLigne("a3", "USA", 2, null, true),
            new AventureLigne("a4", "Europe", 2, t, false, "Kirby #4", ["alice", "bob"], Jouable: false, Raison: "content_missing"),
        ]);
        var lignes = MultiplayerPanelService.LesLignesDeLaListe(etat, "Kirby", Texte)!;
        Assert.Equal(4, lignes.Count);
        Assert.Equal(new LeaderboardOverlayService.LigneDeDefi("Kirby #2", local, "alice, bob, carl")
            { NativeKey = "adventure.a1" }, lignes[0]);
        Assert.Equal(new[] { "adventure.a1", "adventure.a2", "adventure.a3", "adventure.a4" }, lignes.Select(l => l.NativeKey));
        // Trop de pseudos pour la colonne : leur nombre, jamais un texte coupe en plein pseudo.
        Assert.Equal("4 players", lignes[1].Colonne2);
        // Sans titre : le jeu et sa version ; une seance ouverte remplace la date.
        Assert.Equal("Kirby (USA)", lignes[2].Nom);
        Assert.Equal("IN PROGRESS", lignes[2].Colonne1);
        Assert.Equal("2 players", lignes[2].Colonne2);
        // Une aventure que la borne ne peut pas jouer : grisee, avec sa raison.
        Assert.True(lignes[3].Grise);
        Assert.False(lignes[3].Colonne2.Length == 0);
        Assert.All(lignes.Take(3), l => Assert.False(l.Grise || l.Groupe));
        // Rien a lister : chargement, hors ligne, aucune aventure.
        Assert.Null(MultiplayerPanelService.LesLignesDeLaListe(null, "Kirby", Texte));
        Assert.Null(MultiplayerPanelService.LesLignesDeLaListe(new AventuresDuJeu("", 4, null), "Kirby", Texte));
        Assert.Null(MultiplayerPanelService.LesLignesDeLaListe(new AventuresDuJeu("Europe", 4, []), "Kirby", Texte));
    }

    [Fact]
    public void Le_defilement_garde_la_ligne_courante_visible_comme_dans_les_defis()
    {
        float[] cinq = [10, 10, 10, 10, 10];
        // 3 lignes tiennent : la liste reste en haut tant que la ligne choisie et la suivante tiennent.
        Assert.Equal(0, LeaderboardOverlayService.PremiereLigneVisible(cinq, -1, 30));
        Assert.Equal(0, LeaderboardOverlayService.PremiereLigneVisible(cinq, 1, 30));
        // La 3e ligne (index 2) avec la suivante exige 4 lignes sur 30 : on descend d'une.
        Assert.Equal(1, LeaderboardOverlayService.PremiereLigneVisible(cinq, 2, 30));
        Assert.Equal(2, LeaderboardOverlayService.PremiereLigneVisible(cinq, 3, 30));
        // La derniere : pas de suivante a montrer.
        Assert.Equal(2, LeaderboardOverlayService.PremiereLigneVisible(cinq, 4, 30));
        // Des surtitres plus hauts comptent dans la place.
        Assert.Equal(1, LeaderboardOverlayService.PremiereLigneVisible([20f, 10, 10, 10], 2, 30));
        // Toujours une ligne courante visible, quelle que soit la place.
        for (var c = 0; c < cinq.Length; c++)
        {
            var premiere = LeaderboardOverlayService.PremiereLigneVisible(cinq, c, 25);
            Assert.InRange(c, premiere, cinq.Length - 1);
        }
    }
}

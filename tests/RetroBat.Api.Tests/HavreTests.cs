using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Adventure;
using RetroBat.Api.Adventure.Havre;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 05/12 : le havre de Diablo et les heros personnels (CONTRAT.md « Havre de Diablo »). Le faux site et le faux lanceur simulent le site et le coeur ;
/// aucun jeu ni reseau.
/// </summary>
public sealed class HavreTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "havre-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_racine, true);
        }
        catch (IOException)
        {
        }
    }

    // ── l'onglet HEROES du modele ──────────────────────────────────────────────────────────────────

    private static MultiplayerPanelModel Panneau(bool heros)
    {
        var m = new MultiplayerPanelModel { AvecHeroes = heros };
        m.Ouvrir();
        m.Gauche();
        return m;
    }

    [Fact]
    public void Sans_heros_le_panneau_garde_trois_onglets_et_droite_sur_le_dernier_rend_la_main()
    {
        var m = Panneau(false);
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);
        Assert.Equal(2, m.DernierIndex);
        Assert.Equal(MultiplayerPanelModel.Effet.RendreLeFocus, m.Droite());
    }

    [Fact]
    public void Avec_heros_droite_sur_MY_ADVENTURES_va_a_HEROES_et_droite_sur_HEROES_rend_la_main()
    {
        var m = Panneau(true);
        Assert.Equal(3, m.DernierIndex);
        Assert.Equal(MultiplayerPanelModel.Effet.ChargerLOnglet, m.Droite());
        Assert.Equal(MultiplayerPanelModel.Onglet.Heroes, m.OngletCourant);
        Assert.Equal(MultiplayerPanelModel.Effet.RendreLeFocus, m.Droite());
        Assert.Equal(MultiplayerPanelModel.Foyer.MenuEs, m.Etat);
        // gauche y revient, par la porte du jeu (l'onglet d'entree), comme pour trois onglets
        Assert.Equal(MultiplayerPanelModel.Effet.PrendreLeFocus, m.Gauche());
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);
        m.PoserLaPorte(MultiplayerPanelModel.Onglet.Heroes);
        m.Droite();
        m.Droite();
        m.Gauche();
        Assert.Equal(MultiplayerPanelModel.Onglet.Heroes, m.OngletCourant);
    }

    [Fact]
    public void Gauche_depuis_HEROES_revient_a_MY_ADVENTURES_et_B_ferme()
    {
        var m = Panneau(true);
        m.Droite();
        Assert.Equal(MultiplayerPanelModel.Effet.ChargerLOnglet, m.Gauche());
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);
        m.Droite();
        Assert.Equal(MultiplayerPanelModel.Effet.Fermer, m.Annuler());
    }

    [Fact]
    public void Les_lignes_de_HEROES_se_choisissent_et_A_agit_dessus()
    {
        var m = Panneau(true);
        m.Droite();
        m.PoserLesLignes(2);
        Assert.Equal(MultiplayerPanelModel.Effet.Rien, m.Valider());   // aucune ligne choisie
        m.Bas();
        Assert.Equal(0, m.Ligne);
        Assert.Equal(MultiplayerPanelModel.Effet.AgirSurLaLigne, m.Valider());
        m.Bas();
        m.Bas();
        Assert.Equal(1, m.Ligne);
    }

    [Fact]
    public void Retirer_les_heros_sur_leur_onglet_ramene_le_modele_a_trois_onglets()
    {
        var m = Panneau(true);
        m.Droite();
        m.AvecHeroes = false;
        Assert.Equal(MultiplayerPanelModel.Onglet.WaitingForPlayers, m.OngletCourant);
    }

    [Fact]
    public void Le_panneau_porte_un_quatrieme_titre_seulement_pour_un_jeu_a_heros()
    {
        Assert.Equal(["INVITE", "NEW ADVENTURE", "MY", "HEROES"], MultiplayerPanelService.OngletsAventure("INVITE", null, "NEW ADVENTURE", "MY", "HEROES"));
        Assert.Equal(3, MultiplayerPanelService.OngletsAventure("INVITE", null, "NEW ADVENTURE", "MY").Count);
    }

    [Fact]
    public void Le_catalogue_lit_heroes_et_un_jeu_sans_cle_n_a_pas_d_onglet()
    {
        var jeu = JsonSerializer.Deserialize<MultiplayerGame>("""{"id":"devilutionx/diablo","heroes":{"universe":"diablo"}}""")!;
        Assert.Equal("diablo", jeu.Heroes!.Universe);
        var installe = new MultiplayerInstalledGame(jeu, "d", null, "c");
        Assert.True(MultiplayerPanelService.JeuAHeros(installe, true));
        Assert.False(MultiplayerPanelService.JeuAHeros(installe, false));   // MULTIPLAYER : jamais de heros
        Assert.False(MultiplayerPanelService.JeuAHeros(new MultiplayerInstalledGame(new MultiplayerGame { Id = "gba/kirby" }, "k", null, "c"), true));
    }

    private static string Texte(string cle, string parDefaut) => parDefaut;

    [Fact]
    public void Les_lignes_de_HEROES_disent_classe_niveau_nom_et_grisent_un_heros_tenu_ailleurs()
    {
        var mes = new[] { new HeroDuJoueur("h1", "warrior", "Aldric", 12, 3, false), new HeroDuJoueur("h2", "rogue", "Mira", 4, 1, true) };
        var lignes = MultiplayerPanelService.LesLignesDesHeros(mes, null, false, Texte)!;
        Assert.Equal(("Aldric", "WARRIOR", "LV 12", false), (lignes[0].Nom, lignes[0].Colonne1, lignes[0].Colonne2, lignes[0].Grise));
        Assert.True(lignes[1].Grise);
        Assert.Equal("IN USE ELSEWHERE", lignes[1].Colonne2);
        Assert.Equal(string.Empty, MultiplayerPanelService.ConsigneDesHeros(mes, true, null, false, Texte));
        Assert.Contains("NO HERO YET", MultiplayerPanelService.ConsigneDesHeros([], true, null, false, Texte));
        Assert.Contains("LOADING", MultiplayerPanelService.ConsigneDesHeros(null, false, null, false, Texte));
        Assert.Contains("OFFLINE", MultiplayerPanelService.ConsigneDesHeros(null, true, null, false, Texte));
    }

    [Fact]
    public void Dans_le_havre_l_onglet_liste_les_heros_presents()
    {
        var presents = new[] { new HeroPresent("h9", "Borin", "sorcerer", 7, 60, 70, 2, true, "borin-handle", "Borin") };
        var lignes = MultiplayerPanelService.LesLignesDesHeros([], presents, true, Texte)!;
        Assert.Equal(("Borin", "SORCERER", "LV 7"), (lignes[0].Nom, lignes[0].Colonne1, lignes[0].Colonne2));
        Assert.Contains("NO OTHER HERO", MultiplayerPanelService.ConsigneDesHeros([], true, [], true, Texte));
        Assert.Null(MultiplayerPanelService.LesLignesDesHeros([], [], true, Texte));
    }

    // ── les calculs purs ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ghosts_json_exclut_soi_les_classes_inconnues_et_plafonne_a_64()
    {
        var autres = Enumerable.Range(0, 80).Select(i => new HeroPresent("h" + i, "N" + i, "warrior", 5, i, i, 9, true)).ToList();
        autres.Add(new HeroPresent("moi", "Moi", "rogue", 5, 1, 1, 0, false));
        autres.Insert(0, new HeroPresent("monk", "Moine", "monk", 5, 1, 1, 0, false));
        var json = JsonNode.Parse(HavrePur.FantomesJson(1234, autres, "moi"))!;
        var liste = json["ghosts"]!.AsArray();
        Assert.Equal(1234, (long) json["t"]!);
        Assert.Equal(64, liste.Count);
        Assert.DoesNotContain(liste, g => (string?) g!["id"] is "moi" or "monk");
        Assert.All(liste, g => Assert.InRange((int) g!["dir"]!, 0, 7));
    }

    [Fact]
    public void ghosts_json_assainit_le_nom_et_porte_les_champs_du_contrat()
    {
        var json = JsonNode.Parse(HavrePur.FantomesJson(1, [new HeroPresent("h1", "Aldric le Brave é", "Warrior", 120, 63, 71, 3, true)], null))!;
        var g = json["ghosts"]![0]!;
        Assert.True(((string) g["name"]!).Length <= 15);
        Assert.DoesNotContain(" ", (string) g["name"]!);
        Assert.DoesNotContain("é", (string) g["name"]!);
        Assert.Equal(("warrior", 99, 63, 71, 3, true), ((string) g["class"]!, (int) g["level"]!, (int) g["x"]!, (int) g["y"]!, (int) g["dir"]!, (bool) g["moving"]!));
    }

    [Fact]
    public void me_json_se_lit_et_un_fichier_faux_est_refuse()
    {
        Assert.Equal(new MaPosition(99, 63, 71, 4, true), HavrePur.LirePosition("""{"t":99,"x":63,"y":71,"dir":4,"moving":true}"""));
        Assert.Null(HavrePur.LirePosition("""{"x":63}"""));
        Assert.Null(HavrePur.LirePosition("""{"x":999,"y":1}"""));
        Assert.Null(HavrePur.LirePosition("{pas du json"));
        Assert.Null(HavrePur.LirePosition(null));
        Assert.Equal(7, HavrePur.LirePosition("""{"x":1,"y":1,"dir":40}""")!.Dir);
    }

    [Fact]
    public void La_cadence_du_sondage_va_de_2_a_4_hertz_et_ralentit_sur_echec()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), HavrePur.CadenceDuSondage(0, false));
        Assert.Equal(TimeSpan.FromMilliseconds(500), HavrePur.CadenceDuSondage(0, true));
        Assert.Equal([1, 2, 4, 8, 8], Enumerable.Range(1, 5).Select(n => (int) HavrePur.CadenceDuSondage(n, false).TotalSeconds));
    }

    [Fact]
    public void Le_verrou_bat_toutes_les_60_s_et_se_dit_perdu_sans_battement_reussi()
    {
        var t0 = new DateTime(2026, 12, 5, 22, 0, 0, DateTimeKind.Utc);
        var v = new VerrouDuHeros("h", "jeton", 1, t0, t0, t0);
        Assert.Equal(SuiteDuVerrou.Rien, HavrePur.ConduiteDuVerrou(v, t0.AddSeconds(59)));
        Assert.Equal(SuiteDuVerrou.Battre, HavrePur.ConduiteDuVerrou(v, t0.AddSeconds(60)));
        // battements tentes mais jamais reussis (site injoignable) : perdu a 280 s
        var essaye = v with { DernierEssai = t0.AddSeconds(240) };
        Assert.Equal(SuiteDuVerrou.Rien, HavrePur.ConduiteDuVerrou(essaye, t0.AddSeconds(270)));
        Assert.Equal(SuiteDuVerrou.Perdu, HavrePur.ConduiteDuVerrou(essaye, t0.AddSeconds(281)));
    }

    [Fact]
    public void Le_premier_heros_d_une_classe_nait_ensuite_il_devient_une_version()
    {
        var mes = new[] { new HeroDuJoueur("h1", "warrior", "Aldric", 12, 3, false) };
        Assert.Equal(DepotDuHeros.Version, HavrePur.ChoixDuDepot("warrior", mes));
        Assert.Equal(DepotDuHeros.Naissance, HavrePur.ChoixDuDepot("rogue", mes));
        Assert.Equal(DepotDuHeros.Naissance, HavrePur.ChoixDuDepot("sorcerer", []));
        Assert.Equal("h1", HavrePur.HerosDeLaClasse("WARRIOR", mes)!.Id);
    }

    [Fact]
    public void L_ecriture_atomique_remplace_le_fichier_sans_laisser_de_temporaire()
    {
        var chemin = Path.Combine(_racine, "a", "ghosts.json");
        HavrePur.EcrireAtomique(chemin, "un");
        HavrePur.EcrireAtomique(chemin, "deux");
        Assert.Equal("deux", File.ReadAllText(chemin));
        Assert.Equal([chemin], Directory.GetFiles(Path.GetDirectoryName(chemin)!));
    }

    [Fact]
    public void Le_portail_se_lit_et_la_decision_de_depart_suit_le_chef_et_le_groupe()
    {
        var p = HavrePur.LirePortail("""{"t":5,"portal":"cathedral","level":1}""")!;
        Assert.Equal(new PortailFranchi(5, "cathedral", 1), p);
        Assert.Null(HavrePur.LirePortail("""{"t":5,"portal":"inconnu"}"""));
        Assert.Null(HavrePur.LirePortail("rien"));
        // le chef avec son groupe : tout le groupe part
        Assert.Equal(SuiteDuPortail.Partir, HavrePur.DecisionDuPortail(p, 0, true, true, 2));
        Assert.Equal(SuiteDuPortail.Partir, HavrePur.DecisionDuPortail(p, 0, true, true, 4));
        // le chef seul dans sa salle, ou sans groupe : il part en solo (09/12)
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(p, 0, true, true, 1));
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(p, 0, true, false, 0));
        // un membre n'ouvre rien
        Assert.Equal(SuiteDuPortail.Attendre, HavrePur.DecisionDuPortail(p, 0, false, true, 3));
        // sans groupe et sans etre chef : rien
        Assert.Equal(SuiteDuPortail.Rien, HavrePur.DecisionDuPortail(p, 0, false, false, 3));
        // deja traite, ou fichier illisible
        Assert.Equal(SuiteDuPortail.Rien, HavrePur.DecisionDuPortail(p, 5, true, true, 2));
        Assert.Equal(SuiteDuPortail.Rien, HavrePur.DecisionDuPortail(null, 0, true, true, 2));
    }

    // ── le faux site et le faux coeur ───────────────────────────────────────────────────────────

    private sealed class FauxSite : IHavreSite
    {
        public List<HeroDuJoueur> Heros { get; } = [new HeroDuJoueur("h1", "warrior", "Aldric", 10, 2, false)];
        public byte[] Octets { get; set; } = Encoding.ASCII.GetBytes("HERO-V2");
        public bool Hors { get; set; }
        public string? RefusDeLaPrise { get; set; }
        public bool BattementPerdu { get; set; }
        public List<string> Appels { get; } = [];
        public List<(string Id, byte[] Octets, int Niveau)> Depots { get; } = [];
        public List<(string Classe, int Niveau)> Naissances { get; } = [];
        public List<MaPosition> Positions { get; } = [];
        public List<HeroPresent> Autres { get; } = [new HeroPresent("h7", "Borin", "sorcerer", 8, 50, 60, 1, false, "borin", "Borin"), new HeroPresent("h1", "Aldric", "warrior", 10, 1, 1, 0, false)];

        public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct)
            => Task.FromResult(Hors ? ReponseHavre<IReadOnlyList<HeroDuJoueur>>.Hors() : new ReponseHavre<IReadOnlyList<HeroDuJoueur>>(true, null, Heros.ToList()));

        public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct)
        {
            lock (Appels) Appels.Add("lock");
            return Task.FromResult(Hors ? ReponseHavre<VerrouPris>.Hors() : RefusDeLaPrise is { } r ? new ReponseHavre<VerrouPris>(false, r) : new ReponseHavre<VerrouPris>(true, null, new VerrouPris("jeton1", 7)));
        }

        public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct)
        {
            lock (Appels) Appels.Add("get");
            return Task.FromResult(new ReponseHavre<HeroRecupere>(true, null, new HeroRecupere(2, HavrePur.Hex(Octets), Octets)));
        }

        public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct)
        {
            lock (Appels) Appels.Add("heartbeat");
            return Task.FromResult(BattementPerdu ? new ReponseHavre<bool>(false, "lock_lost") : new ReponseHavre<bool>(true, null, true));
        }

        public Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct)
        {
            lock (Appels) Appels.Add("release");
            if (Hors)
            {
                return Task.FromResult(ReponseHavre<int>.Hors());
            }

            Depots.Add((heroId, octets, niveau));
            return Task.FromResult(new ReponseHavre<int>(true, null, 3));
        }

        public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct)
        {
            lock (Appels) Appels.Add("unlock");
            return Task.FromResult(new ReponseHavre<bool>(true, null, true));
        }

        public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct)
        {
            lock (Appels) Appels.Add("birth");
            Naissances.Add((classe, niveau));
            return Task.FromResult(new ReponseHavre<HeroNe>(true, null, new HeroNe("hn", "Wirt", classe, niveau, 1)));
        }

        public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct)
        {
            lock (Appels) Appels.Add("poll");
            lock (Positions) Positions.Add(position);
            return Task.FromResult(Hors ? ReponseHavre<IReadOnlyList<HeroPresent>>.Hors() : new ReponseHavre<IReadOnlyList<HeroPresent>>(true, null, Autres.ToList()));
        }

        public int Compte(string appel)
        {
            lock (Appels) return Appels.Count(a => a == appel);
        }
    }

    /// <summary>Le coeur : il ecrit me.json, puis sort quand le test le dit.</summary>
    private sealed class FauxLanceur : IHavreLanceur
    {
        public TaskCompletionSource Sortie { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HavreLancement? Recu { get; private set; }
        public bool Refuse { get; set; }
        public bool Ferme { get; private set; }
        public volatile bool ProcessusTermine;

        public Task<IHavreSession?> LancerAsync(HavreLancement lancement, CancellationToken ct)
        {
            Recu = lancement;
            if (Refuse)
            {
                return Task.FromResult<IHavreSession?>(null);
            }

            File.WriteAllText(lancement.Chemins.Moi, """{"t":1,"x":63,"y":71,"dir":2,"moving":true}""");
            return Task.FromResult<IHavreSession?>(new Session(this));
        }

        private sealed class Session(FauxLanceur parent) : IHavreSession
        {
            public Task Sortie => parent.Sortie.Task;

            public bool ProcessusTermine => parent.ProcessusTermine;

            public void DemanderLaFermeture()
            {
                parent.Ferme = true;
                parent.Sortie.TrySetResult();
            }
        }
    }

    private static MultiplayerInstalledGame Diablo()
        => new(new MultiplayerGame { Id = "devilutionx/diablo", System = "devilutionx", Name = "Diablo" }, "diablo.game", new MultiplayerCore { Core = "devilutionx_nelfeplay" }, "c");

    private (HavreService Service, FauxSite Site, FauxLanceur Lanceur, HavreChemins Chemins) Monter(Func<DateTime>? horloge = null, Func<bool>? retroArchTourne = null)
    {
        var site = new FauxSite();
        var lanceur = new FauxLanceur();
        // Les attentes sont courtes : la boucle tourne vite, le temps du test est celui de l'horloge injectee.
        var service = new HavreService(site, lanceur, _racine, null, horloge, (duree, ct) => Task.Delay(5, ct), retroArchTourne ?? (() => true));
        return (service, site, lanceur, HavreChemins.Pour(_racine, "diablo"));
    }

    private static string Lire(string chemin)
    {
        try
        {
            return File.ReadAllText(chemin);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static async Task Attendre(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "condition non atteinte");
    }

    // ── la fin de la session constatee sans la tache de sortie (borne du 10/12) ──────────────────────

    [Fact]
    public async Task Fin_constatee_par_HasExited_meme_si_la_tache_de_sortie_ne_rend_jamais_la_main()
    {
        var (service, site, lanceur, _) = Monter();
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.True(service.EnCours);
        lanceur.ProcessusTermine = true;
        await Attendre(() => !service.EnCours);
        Assert.False(lanceur.Sortie.Task.IsCompleted);
        lock (site.Appels) Assert.Contains("unlock", site.Appels);
    }

    [Fact]
    public async Task Fin_constatee_par_status_json_exited_recent_et_plus_aucun_RetroArch()
    {
        var depart = new DateTime(2026, 12, 10, 14, 0, 0, DateTimeKind.Utc);
        long decalage = 0;
        var horloge = () => depart.AddTicks(Interlocked.Read(ref decalage));
        var tourne = true;
        var (service, site, _, chemins) = Monter(horloge, () => Volatile.Read(ref tourne));
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        var apres = new DateTimeOffset(depart.AddSeconds(30)).ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(chemins.Echange, "status.json"), "{\"t\":" + apres + ",\"state\":\"exited\"}");
        await Task.Delay(100);
        Assert.True(service.EnCours); // RetroArch tourne encore : pas de fin
        Volatile.Write(ref tourne, false);
        await Task.Delay(100);
        Assert.True(service.EnCours); // pas encore 5 s sans RetroArch
        Interlocked.Add(ref decalage, TimeSpan.FromSeconds(10).Ticks);
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public void Status_json_exited_plus_ancien_que_l_entree_ne_compte_pas()
    {
        Assert.False(HavreFinPure.StatutExited("{\"t\":100,\"state\":\"exited\"}", 200));
        Assert.True(HavreFinPure.StatutExited("{\"t\":300,\"state\":\"exited\"}", 200));
        Assert.False(HavreFinPure.StatutExited("{\"t\":300,\"state\":\"running\"}", 200));
        Assert.False(HavreFinPure.StatutExited("pas du json", 200));
        Assert.Equal(CauseDeFinDuHavre.PositionFigee, HavreFinPure.Constater(false, false, false, TimeSpan.FromSeconds(61), TimeSpan.FromSeconds(61)));
        Assert.Equal(CauseDeFinDuHavre.Aucune, HavreFinPure.Constater(false, false, false, TimeSpan.FromSeconds(61), TimeSpan.FromSeconds(10)));
        Assert.Equal(CauseDeFinDuHavre.Aucune, HavreFinPure.Constater(false, false, false, null, TimeSpan.FromSeconds(100)));
    }

    [Fact]
    public async Task Un_hero_out_restant_d_une_seance_non_deposee_est_range_avant_d_etre_efface_a_l_entree_suivante()
    {
        var (service, site, lanceur, chemins) = Monter();
        Directory.CreateDirectory(chemins.Echange);
        File.WriteAllBytes(chemins.HeroIn, [1, 2, 3]);
        var progres = new byte[] { 9, 8, 7, 6 };
        File.WriteAllBytes(chemins.HeroOut, progres);
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        var perdus = Directory.GetFiles(chemins.Perdus, "*.hero");
        Assert.Single(perdus);
        Assert.Equal(progres, File.ReadAllBytes(perdus[0]));
        Assert.False(File.Exists(chemins.HeroOut));
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public void Un_hero_out_identique_a_hero_in_n_est_pas_range_et_le_rattrapage_du_demarrage_range_le_reste()
    {
        var (service, _, _, chemins) = Monter();
        Directory.CreateDirectory(chemins.Echange);
        File.WriteAllBytes(chemins.HeroIn, [1, 2, 3]);
        File.WriteAllBytes(chemins.HeroOut, [1, 2, 3]);
        Assert.False(service.RangerLeRestant(chemins));
        File.WriteAllBytes(chemins.HeroOut, [4, 5, 6]);
        Assert.Equal(1, service.RattraperLesSeancesPerdues());
        Assert.Single(Directory.GetFiles(chemins.Perdus, "*.hero"));
        Assert.Equal(0, service.RattraperLesSeancesPerdues());
    }

    [Fact]
    public async Task Entrer_prend_le_verrou_pose_hero_in_et_player_ini_puis_lance_sans_salle()
    {
        var (service, site, lanceur, chemins) = Monter();
        var hero = site.Heros[0];
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", hero, "handle-moi", CancellationToken.None));
        Assert.Equal(["lock", "get"], site.Appels.Take(2));
        Assert.Equal(site.Octets, File.ReadAllBytes(chemins.HeroIn));
        var ini = File.ReadAllText(chemins.PlayerIni);
        Assert.Contains("id=handle-moi", ini);
        Assert.Contains("name=Aldric", ini);
        Assert.True(service.EnCours);
        Assert.Equal("devilutionx/diablo", service.JeuDuHavre);
        Assert.Equal(chemins.Echange, lanceur.Recu!.Chemins.Echange);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task Le_sondage_envoie_me_json_et_ecrit_ghosts_json_sans_le_heros_local()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        await Attendre(() => site.Compte("poll") >= 2 && Lire(chemins.Fantomes).Contains("Borin"));
        lock (site.Positions) Assert.Equal(new MaPosition(1, 63, 71, 2, true), site.Positions[0]);
        var fantomes = JsonNode.Parse(Lire(chemins.Fantomes))!["ghosts"]!.AsArray();
        Assert.Equal(["h7"], fantomes.Select(g => (string) g!["id"]!));
        Assert.Equal("Borin", service.Presents.Single().Nom);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task A_la_sortie_le_hero_out_change_est_depose_avec_son_niveau_puis_le_verrou_est_rendu()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        File.WriteAllBytes(chemins.HeroOut, Encoding.ASCII.GetBytes("HERO-V3"));
        File.WriteAllText(chemins.HeroMeta, "{\"name\":\"Aldric\",\"class\":\"warrior\",\"level\":13,\"sha256\":\"" + HavrePur.Hex(Encoding.ASCII.GetBytes("HERO-V3")) + "\"}");
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        var depot = Assert.Single(site.Depots);
        Assert.Equal(("h1", "HERO-V3", 13), (depot.Id, Encoding.ASCII.GetString(depot.Octets), depot.Niveau));
        var fin = site.Appels.Where(a => a is "release" or "unlock").ToList();
        Assert.Equal(["release", "unlock"], fin);
    }

    [Fact]
    public async Task Un_hero_inchange_n_est_pas_depose_mais_le_verrou_est_rendu()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        File.WriteAllBytes(chemins.HeroOut, site.Octets);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        Assert.Empty(site.Depots);
        lock (site.Appels) Assert.Contains("unlock", site.Appels);
        Assert.DoesNotContain("release", site.Appels);
    }

    [Fact]
    public async Task Site_injoignable_a_la_sortie_le_depot_attend_puis_part_a_l_entree_suivante()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        File.WriteAllBytes(chemins.HeroOut, Encoding.ASCII.GetBytes("HERO-V3"));
        site.Hors = true;
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        Assert.Empty(site.Depots);
        Assert.Single(Directory.GetFiles(chemins.EnAttente, "*.hero"));
        Assert.DoesNotContain("unlock", site.Appels);   // le site ne repond pas : le verrou expirera de lui-meme

        // le site revient : l'entree suivante depose d'abord ce qui attendait
        site.Hors = false;
        var suivant = new FauxLanceur();
        var service2 = new HavreService(site, suivant, _racine, null, null, (d, ct) => Task.Delay(5, ct));
        Assert.Null(await service2.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.Equal("HERO-V3", Encoding.ASCII.GetString(Assert.Single(site.Depots).Octets));
        Assert.Empty(Directory.GetFiles(chemins.EnAttente));
        suivant.Sortie.SetResult();
        await Attendre(() => !service2.EnCours);
    }

    [Fact]
    public async Task Verrou_perdu_le_hero_est_range_sans_depot_et_ne_remplace_rien()
    {
        var t = new DateTime(2026, 12, 5, 22, 0, 0, DateTimeKind.Utc);
        var (service, site, lanceur, chemins) = Monter(() => t);
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        site.BattementPerdu = true;
        t = t.AddSeconds(61);
        await Attendre(() => site.Compte("heartbeat") >= 1);
        File.WriteAllBytes(chemins.HeroOut, Encoding.ASCII.GetBytes("HERO-V3"));
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        Assert.Empty(site.Depots);
        Assert.DoesNotContain("release", site.Appels);
        Assert.Single(Directory.GetFiles(chemins.Perdus, "*.hero"));
    }

    [Fact]
    public async Task Un_battement_part_toutes_les_60_secondes()
    {
        var t = new DateTime(2026, 12, 5, 22, 0, 0, DateTimeKind.Utc);
        var (service, site, lanceur, _) = Monter(() => t);
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        await Task.Delay(100);
        Assert.Equal(0, site.Compte("heartbeat"));
        t = t.AddSeconds(61);
        await Attendre(() => site.Compte("heartbeat") == 1);
        t = t.AddSeconds(61);
        await Attendre(() => site.Compte("heartbeat") == 2);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task Heros_tenu_ailleurs_ou_site_muet_rien_ne_se_lance()
    {
        var (service, site, lanceur, _) = Monter();
        site.RefusDeLaPrise = "locked";
        Assert.Equal("locked", await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.Null(lanceur.Recu);
        Assert.False(service.EnCours);
        site.RefusDeLaPrise = null;
        site.Hors = true;
        Assert.Equal("offline", await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.Null(lanceur.Recu);
    }

    [Fact]
    public async Task Un_lancement_refuse_rend_le_verrou_et_une_seconde_entree_est_refusee_pendant_le_havre()
    {
        var (service, site, lanceur, _) = Monter();
        lanceur.Refuse = true;
        Assert.Equal("launch_failed", await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.Equal("unlock", site.Appels.Last());
        lanceur.Refuse = false;
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        Assert.Equal("busy", await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None));
        await service.QuitterAsync();
        await Attendre(() => !service.EnCours);
        Assert.True(lanceur.Ferme);
    }

    [Fact]
    public async Task Un_portail_franchi_est_signale_une_seule_fois()
    {
        var (service, site, lanceur, chemins) = Monter();
        var vus = new List<PortailFranchi>();
        service.QuandUnPortailEstFranchi += vus.Add;
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        File.WriteAllText(chemins.Portail, """{"t":42,"portal":"cathedral","level":1}""");
        await Attendre(() => vus.Count >= 1);
        await Task.Delay(100);
        Assert.Single(vus);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public void Les_options_du_havre_imposent_le_mode_sans_reseau()
    {
        var options = HavreLanceur.OptionsDuHavre(new Dictionary<string, string> { ["devilutionx_nelfeplay_mode"] = "diablo", ["devilutionx_nelfeplay_netplay"] = "enabled", ["devilutionx_nelfeplay_adventure"] = "on", ["x"] = "1" });
        Assert.Equal(("haven", "disabled", "off", "1"), (options["devilutionx_nelfeplay_mode"], options["devilutionx_nelfeplay_netplay"], options["devilutionx_nelfeplay_adventure"], options["x"]));
    }

    // ── le client du site ──────────────────────────────────────────────────────────────────────────

    private sealed class Bouteille(Func<HttpRequestMessage, (int Statut, string Corps)> reponse) : HttpMessageHandler
    {
        public List<(string Chemin, string Corps)> Appels { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage requete, CancellationToken ct)
        {
            Appels.Add((requete.RequestUri!.AbsolutePath, requete.Content is null ? string.Empty : await requete.Content.ReadAsStringAsync(ct)));
            var (statut, corps) = reponse(requete);
            return new HttpResponseMessage((System.Net.HttpStatusCode) statut) { Content = new StringContent(corps, Encoding.UTF8, "application/json") };
        }
    }

    private static HavreSiteClient Client(Bouteille b) => new(() => new HttpClient(b) { BaseAddress = new Uri("https://nelfeplay.test") });

    [Fact]
    public async Task Le_client_lit_la_liste_le_verrou_et_les_presents_comme_le_contrat()
    {
        var b = new Bouteille(r => r.RequestUri!.AbsolutePath switch
        {
            "/api/v1/agent/heroes/list" => (200, """{"ok":true,"heroes":[{"id":"h1","class":"warrior","name":"Aldric","level":12,"seq":3,"locked":false},{"id":"h2","class":"monk","name":"x"}]}"""),
            "/api/v1/agent/heroes/lock" => (200, """{"ok":true,"token":"abc","generation":9,"expires_in":300}"""),
            "/api/v1/agent/haven/poll" => (200, """{"ok":true,"others":[{"hero_id":"h7","name":"Borin","class":"sorcerer","level":8,"x":50,"y":60,"dir":1,"moving":true,"handle":"borin","pseudo":"Borin"}]}"""),
            _ => (404, """{"ok":false,"reason":"not_found"}"""),
        });
        var client = Client(b);
        var liste = await client.ListerAsync("diablo", CancellationToken.None);
        Assert.Equal([new HeroDuJoueur("h1", "warrior", "Aldric", 12, 3, false)], liste.Valeur);   // la classe inconnue est ecartee
        Assert.Contains("\"universe\":\"diablo\"", b.Appels[0].Corps);
        Assert.Equal(new VerrouPris("abc", 9), (await client.VerrouillerAsync("h1", CancellationToken.None)).Valeur);
        var presents = (await client.SonderAsync("diablo", "h1", "abc", new MaPosition(1, 63, 71, 2, true), CancellationToken.None)).Valeur!;
        Assert.Equal(new HeroPresent("h7", "Borin", "sorcerer", 8, 50, 60, 1, true, "borin", "Borin"), presents.Single());
        Assert.Contains("\"x\":63", b.Appels.Last().Corps);
        Assert.Equal("not_found", (await client.DeverrouillerAsync("h1", "abc", CancellationToken.None)).Raison);
    }

    [Fact]
    public async Task Le_client_encode_le_depot_en_base64_avec_l_empreinte_et_rend_les_refus()
    {
        var b = new Bouteille(r => r.RequestUri!.AbsolutePath.EndsWith("/heroes/release", StringComparison.Ordinal)
            ? (409, """{"ok":false,"reason":"lock_lost"}""")
            : r.RequestUri!.AbsolutePath.EndsWith("/heroes/get", StringComparison.Ordinal)
                ? (200, JsonSerializer.Serialize(new { ok = true, seq = 4, sha256 = HavrePur.Hex([1, 2, 3]), data = Convert.ToBase64String([1, 2, 3]) }))
                : (200, """{"ok":true,"hero":{"id":"hn","name":"Wirt","class":"rogue","level":2,"seq":1}}"""));
        var client = Client(b);
        var depot = await client.DeposerAsync("h1", "abc", 9, [1, 2, 3], 13, "s1", CancellationToken.None);
        Assert.Equal((false, "lock_lost"), (depot.Ok, depot.Raison));
        var corps = JsonNode.Parse(b.Appels[0].Corps)!;
        Assert.Equal((Convert.ToBase64String([1, 2, 3]), HavrePur.Hex([1, 2, 3]), 13, 9), ((string) corps["data"]!, (string) corps["sha256"]!, (int) corps["level"]!, (int) corps["generation"]!));
        var recu = (await client.RecupererAsync("h1", CancellationToken.None)).Valeur!;
        Assert.Equal(4, recu.Seq);
        Assert.Equal(new byte[] { 1, 2, 3 }, recu.Octets);
        var ne = await client.NaitreAsync("diablo", "rogue", 2, [9], null, CancellationToken.None);
        Assert.Equal(new HeroNe("hn", "Wirt", "rogue", 2, 1), ne.Valeur);
        Assert.Equal("offline", (await new HavreSiteClient(() => null).ListerAsync("diablo", CancellationToken.None)).Raison);
    }

    // ── la naissance du heros en fin d'aventure ───────────────────────────────────────────────────

    /// <summary>Un group.npa (NPAZ + NPB3) tel que le coeur l'ecrit, sans monde : seulement les heros (le meme codage que retro_party_codec.cpp).</summary>
    internal static byte[] Groupe(params (string Proprietaire, string Heritage, int Place, string Nom, int Classe, int Niveau, byte[] Hero)[] heros)
    {
        using var brut = new MemoryStream();
        void U8(int v) => brut.WriteByte((byte) v);
        void U32(uint v) { for (var i = 0; i < 4; i++) U8((int) (v >> (8 * i)) & 0xff); }
        void Raw(byte[] b) => brut.Write(b);
        void Texte(string t) { var b = Encoding.UTF8.GetBytes(t); U8(b.Length); Raw(b); }
        Raw("NPB3"u8.ToArray());
        Texte("branche");
        U32(4);
        Raw(new byte[32]);
        Raw(new byte[32]);
        U8(0);
        Raw([0, 20, 0, 0, 0, 1, 1]);
        U8(0);   // pas de monde
        U8(heros.Length);
        foreach (var h in heros)
        {
            Texte(h.Proprietaire);
            Texte(h.Heritage);
            U8(h.Place);
            var nom = new byte[32];
            Encoding.ASCII.GetBytes(h.Nom).CopyTo(nom, 0);
            Raw(nom);
            U8(h.Classe);
            U8(h.Niveau);
            U32((uint) h.Hero.Length);
            Raw(h.Hero);
            U32(0);
        }

        var octets = brut.ToArray();
        using var compresse = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(compresse, System.IO.Compression.CompressionLevel.Optimal, true))
        {
            z.Write(octets);
        }

        using var fichier = new MemoryStream();
        fichier.Write("NPAZ"u8);
        fichier.Write(BitConverter.GetBytes(1u));
        fichier.Write(BitConverter.GetBytes((uint) octets.Length));
        fichier.Write(System.Security.Cryptography.SHA256.HashData(octets));
        fichier.Write(compresse.ToArray());
        return fichier.ToArray();
    }

    [Fact]
    public void Le_groupe_du_coeur_se_lit_et_un_fichier_faux_est_refuse()
    {
        var fichier = Groupe(("alice", "", 1, "Aldric", 0, 14, [1, 2, 3]), ("bob", "", 2, "Mira", 1, 9, [4, 5]));
        var heros = GroupeDesHeros.Lire(fichier)!;
        Assert.Equal(2, heros.Count);
        Assert.Equal(("alice", 1, "Aldric", "warrior", 14), (heros[0].Proprietaire, heros[0].Place, heros[0].Nom, heros[0].Classe, heros[0].Niveau));
        Assert.Equal(new byte[] { 1, 2, 3 }, heros[0].Octets);
        Assert.Equal("rogue", heros[1].Classe);
        var abime = (byte[]) fichier.Clone();
        abime[^3] ^= 0xff;
        Assert.Null(GroupeDesHeros.Lire(abime));
        Assert.Null(GroupeDesHeros.Lire([1, 2, 3]));
        Assert.Null(GroupeDesHeros.Lire(Encoding.ASCII.GetBytes("NPAZ" + new string('x', 60))));
    }

    [Fact]
    public void Le_heros_du_joueur_est_le_sien_jamais_celui_d_un_absent_ni_une_classe_hors_univers()
    {
        var heros = GroupeDesHeros.Lire(Groupe(("alice", "", 1, "Aldric", 0, 14, [1]), ("bob", "alice", 2, "Mira", 1, 9, [2]), ("carl", "", 3, "Moine", 3, 5, [3])))!;
        Assert.Equal("Aldric", GroupeDesHeros.DuJoueur(heros, "alice")!.Nom);
        Assert.Null(GroupeDesHeros.DuJoueur(heros, "bob"));    // il joue le heros d'un absent (heritage) : ce n'est pas le sien
        Assert.Null(GroupeDesHeros.DuJoueur(heros, "carl"));   // monk : hors de l'univers
        Assert.Null(GroupeDesHeros.DuJoueur(heros, "inconnu"));
        Assert.Null(GroupeDesHeros.DuJoueur(heros, null));
    }

    [Fact]
    public void hero_json_se_lit_et_une_meta_fausse_est_refusee()
    {
        Assert.Equal(new HeroJson("Aldric", "warrior", 12, "abc", "exit"), HavrePur.LireHeroJson("""{"t":1,"export":3,"reason":"exit","sha256":"abc","size":9,"name":"Aldric","class":"Warrior","level":12}"""));
        Assert.Null(HavrePur.LireHeroJson("""{"class":"monk","level":5}"""));
        Assert.Null(HavrePur.LireHeroJson("""{"class":"rogue","level":0}"""));
        Assert.Null(HavrePur.LireHeroJson("n'importe quoi"));
    }

    private string PoserGroupe(byte[] fichier)
    {
        var sauvegardes = Path.Combine(_racine, "aventure");
        Directory.CreateDirectory(HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo"));
        File.WriteAllBytes(HerosDeSeance.GroupeDuCoeur(sauvegardes, "diablo"), fichier);
        return sauvegardes;
    }

    [Fact]
    public async Task En_fin_d_aventure_un_heros_d_une_classe_nouvelle_nait()
    {
        var site = new FauxSite();
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Mira", 1, 3, [5, 5]), ("bob", "", 2, "Borin", 2, 8, [6])));
        Assert.Equal("birth", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Equal(("rogue", 3), Assert.Single(site.Naissances));
        Assert.DoesNotContain("lock", site.Appels);
    }

    [Fact]
    public async Task En_fin_d_aventure_un_heros_connu_et_plus_avance_devient_une_version_sous_verrou()
    {
        var site = new FauxSite();   // le heros du site : guerrier niveau 10
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Aldric", 0, 14, [6, 6])));
        Assert.Equal("release", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Empty(site.Naissances);
        Assert.Equal(["lock", "release"], site.Appels);
        Assert.Equal(("h1", 14), (site.Depots[0].Id, site.Depots[0].Niveau));
    }

    [Fact]
    public async Task Un_heros_d_aventure_moins_avance_que_le_heros_du_site_ne_le_remplace_jamais()
    {
        var site = new FauxSite();
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Aldric", 0, 10, [6, 6])));
        Assert.Equal("older", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Empty(site.Depots);
        Assert.DoesNotContain("lock", site.Appels);
        Assert.True(HerosDeSeance.MeritUneVersion(11, 10));
        Assert.False(HerosDeSeance.MeritUneVersion(10, 10));
    }

    [Fact]
    public async Task En_fin_d_aventure_sans_groupe_lisible_site_muet_ou_heros_tenu_ailleurs_rien_ne_part()
    {
        var site = new FauxSite();
        Assert.Equal("none", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", Path.Combine(_racine, "vide"), "alice", "av1", CancellationToken.None));
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Aldric", 0, 14, [6])));
        Assert.Equal("none", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "personne", "av1", CancellationToken.None));
        site.Hors = true;
        Assert.Equal("offline", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Empty(site.Depots);
        site.Hors = false;
        site.Heros[0] = site.Heros[0] with { Verrouille = true };
        Assert.Equal("locked", await new HerosDeSeance(site).FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Empty(site.Depots);
    }

    // ── inviter depuis le jeu (interact.json) ──────────────────────────────────────────────────

    [Fact]
    public void interact_json_se_lit_et_une_autre_action_est_refusee()
    {
        Assert.Equal(new InteractionDuHavre(7, "invite", "h7"), HavrePur.LireInteraction("""{"t":7,"action":"invite","hero_id":"h7"}"""));
        Assert.Equal("accept", HavrePur.LireInteraction("""{"t":8,"action":"accept","hero_id":"h7"}""")!.Action);
        Assert.Null(HavrePur.LireInteraction("""{"t":7,"action":"trade","hero_id":"h7"}"""));
        Assert.Null(HavrePur.LireInteraction("""{"t":7,"action":"invite"}"""));
        Assert.Null(HavrePur.LireInteraction("rien"));
    }

    [Fact]
    public void Les_reperes_invites_you_et_in_group_suivent_les_poignees_sans_casse()
    {
        var presents = new[]
        {
            new HeroPresent("h7", "Borin", "sorcerer", 8, 1, 1, 0, false, "Borin-H"),
            new HeroPresent("h8", "Mira", "rogue", 4, 2, 2, 0, false, "mira-h"),
            new HeroPresent("h9", "Sans", "warrior", 4, 3, 3, 0, false, null),
        };
        var marques = HavrePur.Marquer(presents, HavrePur.Poignees(["borin-h"]), HavrePur.Poignees(["MIRA-H"]));
        Assert.Equal([(true, false), (false, true), (false, false)], marques.Select(h => (h.InviteLeJoueur, h.DansLeGroupe)));
        var json = JsonNode.Parse(HavrePur.FantomesJson(1, marques, null))!["ghosts"]!.AsArray();
        Assert.True((bool) json[0]!["invites_you"]!);
        Assert.Null(json[0]!["in_group"]);
        Assert.True((bool) json[1]!["in_group"]!);
        Assert.Null(json[2]!["invites_you"]);
    }

    [Fact]
    public async Task Le_service_signale_un_geste_une_fois_et_marque_les_fantomes_du_groupe_et_de_l_invitation()
    {
        var (service, site, lanceur, chemins) = Monter();
        var gestes = new List<InteractionDuHavre>();
        service.QuandOnInteragit += gestes.Add;
        service.InvitantsDuMoment = () => HavrePur.Poignees(["borin"]);
        service.GroupeDuMoment = () => HavrePur.Poignees(["borin"]);
        await service.EntrerAsync(Diablo(), "diablo", site.Heros[0], null, CancellationToken.None);
        File.WriteAllText(chemins.Interaction, """{"t":5,"action":"invite","hero_id":"h7"}""");
        await Attendre(() => gestes.Count >= 1 && Lire(chemins.Fantomes).Contains("invites_you"));
        await Task.Delay(100);
        Assert.Single(gestes);
        Assert.Contains("in_group", Lire(chemins.Fantomes));
        Assert.True(service.Presents.Single().InviteLeJoueur);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        Assert.False(File.Exists(chemins.Interaction));
    }

    [Fact]
    public void Le_portail_suit_le_groupe_forme_par_les_gestes_de_l_invitant_et_de_l_invite()
    {
        var p = new PortailFranchi(9, "cathedral", 1);
        // l'invitant a invite, l'autre a accepte : la salle compte 2 presents, l'invitant en est l'ouvreur : le groupe part
        Assert.Equal(SuiteDuPortail.Partir, HavrePur.DecisionDuPortail(p, 0, estChef: true, dansUnGroupe: true, presents: 2));
        // l'invitation n'est pas encore acceptee : seul dans la salle
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(p, 0, estChef: true, dansUnGroupe: true, presents: 1));
        // l'invite qui marche sur le portail attend son chef
        Assert.Equal(SuiteDuPortail.Attendre, HavrePur.DecisionDuPortail(p, 0, estChef: false, dansUnGroupe: true, presents: 2));
    }

    [Fact]
    public void La_liste_des_heros_passe_au_dessin_meme_sans_ligne_de_joueur_ni_consigne()
    {
        // Defaut du 05/12 (essai du havre) : l'onglet HEROES porte ses lignes dans ListeDAventures avec Lignes vide et Consigne vide ;
        // le dessin les ignorait (centre vide). Le rendu avec un heros doit differer du rendu sans rien.
        string Lire(IReadOnlyList<LeaderboardOverlayService.LigneDeDefi>? liste)
        {
            var style = EsMenuStyle.Lire(null);
            var contenu = new LeaderboardOverlayService.ContenuMultiplayer(["INVITE", "NEW ADVENTURE", "MY ADVENTURES", "HEROES"], 3, true, string.Empty,
                "YOUR HEROES: A ENTERS THE HAVEN", string.Empty, null, [], 0, string.Empty, string.Empty, [new("dpad_leftright", "TAB")],
                Logo: AdventureCollection.Logo, Disposition: LeaderboardOverlayService.DispositionDesJoueurs.Liste, Consigne: string.Empty,
                ListeDAventures: liste, ColonnesDeLaListe: ["CLASS", "LEVEL"]);
            var png = LeaderboardOverlayService.ApercuMultiplayer(style, contenu, "", "", "", Microsoft.Extensions.Logging.Abstractions.NullLogger<LeaderboardOverlayService>.Instance);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
        }

        var vide = Lire(null);
        var avecUnHeros = Lire([new LeaderboardOverlayService.LigneDeDefi("Ulfmar", "WARRIOR", "LV 1")]);
        Assert.NotEqual(vide, avecUnHeros);
    }

    // ── etage et heros personnel en aventure (05/12, « etage et heros ») ─────────────────────────────────

    [Fact]
    public void Les_lignes_de_player_ini_portent_la_classe_du_havre_et_un_etage_d_entree_du_donjon()
    {
        Assert.Equal("hero_class=rogue\nstart_level=5\n", HerosDAventurePur.Lignes("Rogue", 5));
        Assert.Equal("start_level=1\n", HerosDAventurePur.Lignes(null, 1));
        // Un etage qui n'est pas une entree du donjon, la ville ou une classe inconnue : rien.
        Assert.Equal(string.Empty, HerosDAventurePur.Lignes("monk", 7));
        Assert.Equal(string.Empty, HerosDAventurePur.Lignes(null, 0));
        Assert.Equal("sorcerer.in", HerosDAventurePur.FichierDeLaClasse("SORCERER"));
        Assert.Null(HerosDAventurePur.FichierDeLaClasse("bard"));
    }

    [Fact]
    public void Installed_json_se_lit_et_seul_le_heros_personnel_installe_reste_verrouille()
    {
        var personnel = HerosDAventurePur.LireInstalle("""{"t":1,"source":"personal","class":"warrior","name":"Aldric","level":12,"sha256_in":"ABC","exact":false,"start_level":5}""");
        Assert.Equal(new HeroInstalle("personal", "warrior", "Aldric", 12, "abc", false, 5), personnel);
        Assert.True(HerosDAventurePur.AGarder(personnel, "abc"));
        Assert.False(HerosDAventurePur.AGarder(personnel, "def"));
        var meme = HerosDAventurePur.LireInstalle("""{"source":"same","class":"rogue","name":"Mira","level":3,"sha256_in":"def","exact":true}""");
        Assert.True(meme!.EstLePersonnel && meme.Exact);
        var aventure = HerosDAventurePur.LireInstalle("""{"source":"adventure","class":"rogue","name":"Mira","level":3,"sha256_in":""}""");
        Assert.False(HerosDAventurePur.AGarder(aventure, "def"));
        Assert.Null(aventure!.Sha256In);
        Assert.Null(HerosDAventurePur.LireInstalle("""{"source":"other","class":"rogue"}"""));
        Assert.Null(HerosDAventurePur.LireInstalle("pas du json"));
        Assert.False(HerosDAventurePur.AGarder(null, "abc"));
    }

    [Fact]
    public void Un_depart_du_havre_se_prend_une_fois_garde_l_etage_du_portail_et_se_perime()
    {
        var departs = new DepartsDuHavre();
        var t0 = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        departs.Noter("devilutionx/diablo", "rogue", 5, t0);
        // Le decompte de la salle note ensuite un depart sans etage : l'etage du portail reste.
        departs.Noter("devilutionx/diablo", "rogue", 0, t0.AddSeconds(20));
        Assert.Null(departs.Prendre("autre/jeu", t0.AddSeconds(30)));
        Assert.Equal(("rogue", 5), departs.Prendre("devilutionx/diablo", t0.AddSeconds(30)) is { } d ? (d.Classe, d.Niveau) : default);
        Assert.Null(departs.Prendre("devilutionx/diablo", t0.AddSeconds(31)));
        departs.Noter("devilutionx/diablo", "warrior", 9, t0);
        Assert.Null(departs.Prendre("devilutionx/diablo", t0 + DepartsDuHavre.Validite));
    }

    private sealed class SiteAuxHeros : IHavreSite
    {
        private readonly FauxSite _base = new();
        public Dictionary<string, byte[]> Octets { get; } = [];
        public List<string> Appels => _base.Appels;
        public List<(string Id, byte[] Octets, int Niveau)> Depots => _base.Depots;
        public List<HeroDuJoueur> Heros => _base.Heros;
        public HashSet<string> Deverrouilles { get; } = [];
        public string? RefusDeLaPrise { get => _base.RefusDeLaPrise; set => _base.RefusDeLaPrise = value; }

        public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct) => _base.ListerAsync(univers, ct);
        public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct) => _base.VerrouillerAsync(heroId, ct);
        public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct)
        {
            lock (Appels) Appels.Add("get");
            var o = Octets[heroId];
            return Task.FromResult(new ReponseHavre<HeroRecupere>(true, null, new HeroRecupere(2, HavrePur.Hex(o), o)));
        }
        public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct) => _base.BattreAsync(heroId, jeton, ct);
        public Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct)
            => _base.DeposerAsync(heroId, jeton, generation, octets, niveau, seance, ct);
        public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct)
        {
            lock (Deverrouilles) Deverrouilles.Add(heroId);
            return _base.DeverrouillerAsync(heroId, jeton, ct);
        }
        public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct)
            => _base.NaitreAsync(univers, classe, niveau, octets, seance, ct);
        public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct)
            => _base.SonderAsync(univers, heroId, jeton, position, ct);
    }

    private static SiteAuxHeros DeuxHeros()
    {
        var site = new SiteAuxHeros();
        site.Heros.Clear();
        site.Heros.Add(new HeroDuJoueur("hw", "warrior", "Aldric", 10, 2, false));
        site.Heros.Add(new HeroDuJoueur("hr", "rogue", "Mira", 4, 1, false));
        site.Heros.Add(new HeroDuJoueur("hs", "sorcerer", "Zed", 6, 1, true));   // tenu par une autre borne : il ne part pas
        site.Octets["hw"] = Encoding.ASCII.GetBytes("WARRIOR-V2");
        site.Octets["hr"] = Encoding.ASCII.GetBytes("ROGUE-V1");
        return site;
    }

    private static async Task AttendreQue(Func<bool> condition)
    {
        for (var i = 0; i < 400 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    [Fact]
    public async Task Au_depart_d_une_aventure_les_heros_libres_sont_verrouilles_et_poses_et_le_havre_impose_sa_classe_et_son_etage()
    {
        var site = DeuxHeros();
        var sauvegardes = Path.Combine(_racine, "aventure");
        var heros = HerosDeSeance.DossierDesHeros(sauvegardes, "diablo");
        Directory.CreateDirectory(heros);
        File.WriteAllText(Path.Combine(heros, "installed.json"), "{}");   // d'une seance d'avant
        File.WriteAllText(Path.Combine(HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo"), "hero.out"), "vieux");
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        var lignes = await seance.PreparerAsync("salle", "diablo", sauvegardes, "rogue", 5, CancellationToken.None);
        Assert.Equal("hero_class=rogue\nstart_level=5\n", lignes);
        Assert.Equal(site.Octets["hw"], File.ReadAllBytes(Path.Combine(heros, "warrior.in")));
        Assert.Equal(site.Octets["hr"], File.ReadAllBytes(Path.Combine(heros, "rogue.in")));
        Assert.False(File.Exists(Path.Combine(heros, "sorcerer.in")));
        Assert.False(File.Exists(Path.Combine(heros, "installed.json")));
        Assert.False(File.Exists(Path.Combine(HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo"), "hero.out")));
        Assert.Equal(2, seance.PretsDe("salle").Count);
        // Une classe voulue dont le heros n'a pas pu partir n'est pas imposee au coeur.
        var autre = new HerosDeSeance(DeuxHeros(), null, null, TimeSpan.FromMilliseconds(10));
        Assert.Equal(string.Empty, await autre.PreparerAsync("salle2", "diablo", Path.Combine(_racine, "autre"), "sorcerer", 0, CancellationToken.None));
        await autre.FinDeSeanceAsync("salle2", "diablo", Path.Combine(_racine, "autre"), "alice", "av1", CancellationToken.None);
        await seance.FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None);
    }

    [Fact]
    public async Task Le_coeur_dit_quel_heros_il_joue_les_autres_verrous_sont_rendus_et_la_fin_depose_la_version_suivante_du_heros_personnel()
    {
        var site = DeuxHeros();
        var sauvegardes = Path.Combine(_racine, "aventure");
        var coeur = HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo");
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        await seance.PreparerAsync("salle", "diablo", sauvegardes, null, 0, CancellationToken.None);
        // Le coeur installe le guerrier personnel (sha256_in = celle du fichier pose), puis sauve le groupe : hero.out + hero.json.
        File.WriteAllText(Path.Combine(coeur, "heroes", "installed.json"),
            $$"""{"source":"personal","class":"warrior","name":"Aldric","level":10,"sha256_in":"{{HavrePur.Hex(site.Octets["hw"])}}","exact":false,"start_level":0}""");
        await AttendreQue(() => seance.InstalleDe("salle") is not null && seance.PretsDe("salle").Count == 1);
        Assert.Contains("hr", site.Deverrouilles);
        Assert.DoesNotContain("hw", site.Deverrouilles);
        var apres = Encoding.ASCII.GetBytes("WARRIOR-V3-NIVEAU-11");
        File.WriteAllBytes(Path.Combine(coeur, "hero.out"), apres);
        File.WriteAllText(Path.Combine(coeur, "hero.json"), $$"""{"reason":"save","sha256":"{{HavrePur.Hex(apres)}}","name":"Aldric","class":"warrior","level":11}""");
        Assert.Equal("personal", await seance.FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        var depot = Assert.Single(site.Depots);
        Assert.Equal(("hw", 11), (depot.Id, depot.Niveau));
        Assert.Equal(apres, depot.Octets);
        Assert.DoesNotContain("birth", site.Appels);
    }

    [Fact]
    public async Task Le_heros_personnel_joue_sans_sauvegarde_de_groupe_ne_revient_jamais_en_arriere()
    {
        var site = DeuxHeros();
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Aldric", 0, 14, [6, 6])));   // un vieux groupe : le heros de l'aventure, pas le personnel
        var coeur = HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo");
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        await seance.PreparerAsync("salle", "diablo", sauvegardes, null, 0, CancellationToken.None);
        File.WriteAllText(Path.Combine(coeur, "heroes", "installed.json"),
            $$"""{"source":"same","class":"warrior","name":"Aldric","level":10,"sha256_in":"{{HavrePur.Hex(site.Octets["hw"])}}","exact":true}""");
        Assert.Equal("no_save", await seance.FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Empty(site.Depots);
        Assert.Contains("hw", site.Deverrouilles);
        Assert.Contains("hr", site.Deverrouilles);
    }

    private static string EcrireInstalle(string coeur, SiteAuxHeros site)
    {
        var chemin = Path.Combine(coeur, "heroes", "installed.json");
        File.WriteAllText(chemin, $$"""{"source":"personal","class":"warrior","name":"Aldric","level":10,"sha256_in":"{{HavrePur.Hex(site.Octets["hw"])}}","exact":false,"start_level":1}""");
        return chemin;
    }

    [Fact]
    public async Task Une_expedition_solo_sans_hero_out_depose_la_sauvegarde_du_heros_ecrite_pendant_la_seance_une_seule_fois()
    {
        var site = DeuxHeros();
        var sauvegardes = Path.Combine(_racine, "expedition");
        var coeur = HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo");
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        await seance.PreparerAsync("salle", "diablo", sauvegardes, "warrior", 1, CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(coeur, ExpeditionDepotPur.NomDeLaMarque)));
        EcrireInstalle(coeur, site);
        await AttendreQue(() => seance.InstalleDe("salle") is not null);
        var apres = Encoding.ASCII.GetBytes("WARRIOR-SV-NIVEAU-12");
        File.WriteAllBytes(Path.Combine(sauvegardes, "devilutionx-nelfeplay", "diablo", "multi_0.sv"), apres);
        Assert.Equal("personal", await seance.FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        var depot = Assert.Single(site.Depots);
        Assert.Equal(("hw", 10), (depot.Id, depot.Niveau));   // jamais moins que le niveau du depart
        Assert.Equal(apres, depot.Octets);
        Assert.False(File.Exists(Path.Combine(coeur, ExpeditionDepotPur.NomDeLaMarque)));
        // Un second rattrapage ne depose rien (marque retiree).
        Assert.Equal(0, await seance.RattraperAsync(Path.Combine(sauvegardes, ".."), _ => Path.Combine(_racine, "perdus"), CancellationToken.None));
        Assert.Single(site.Depots);
    }

    [Fact]
    public async Task Le_rattrapage_depose_la_seance_dont_l_api_s_est_arretee_et_range_dans_perdus_quand_le_verrou_ne_se_reprend_pas()
    {
        var site = DeuxHeros();
        var racine = Path.Combine(_racine, "saves");
        var sauvegardes = Path.Combine(racine, "av1");
        var coeur = HerosDeSeance.DossierDuCoeur(sauvegardes, "diablo");
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        await seance.PreparerAsync("salle", "diablo", sauvegardes, "warrior", 1, CancellationToken.None);
        EcrireInstalle(coeur, site);
        var apres = Encoding.ASCII.GetBytes("WARRIOR-APRES-ARRET");
        File.WriteAllBytes(Path.Combine(sauvegardes, "devilutionx-nelfeplay", "diablo", "multi_0.sv"), apres);
        // L'API redemarre : une autre instance, aucune preparation en memoire.
        var apresArret = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        Assert.Equal(1, await apresArret.RattraperAsync(racine, _ => Path.Combine(_racine, "perdus"), CancellationToken.None));
        Assert.Equal(apres, Assert.Single(site.Depots).Octets);
        Assert.False(File.Exists(Path.Combine(coeur, ExpeditionDepotPur.NomDeLaMarque)));
        Assert.Equal(0, await apresArret.RattraperAsync(racine, _ => Path.Combine(_racine, "perdus"), CancellationToken.None));
        Assert.Single(site.Depots);

        // Verrou tenu ailleurs : l'archive est rangee, jamais deposee ni effacee.
        var site2 = DeuxHeros();
        var sauvegardes2 = Path.Combine(racine, "av2");
        var coeur2 = HerosDeSeance.DossierDuCoeur(sauvegardes2, "diablo");
        var prepare = new HerosDeSeance(site2, null, null, TimeSpan.FromMilliseconds(10));
        await prepare.PreparerAsync("salle2", "diablo", sauvegardes2, "warrior", 1, CancellationToken.None);
        EcrireInstalle(coeur2, site2);
        File.WriteAllBytes(Path.Combine(sauvegardes2, "devilutionx-nelfeplay", "diablo", "multi_0.sv"), apres);
        site2.Heros.Clear();
        site2.Heros.Add(new HeroDuJoueur("hw", "warrior", "Aldric", 10, 2, true));
        site2.RefusDeLaPrise = "locked";
        var autre = new HerosDeSeance(site2, null, null, TimeSpan.FromMilliseconds(10));
        Assert.Equal(1, await autre.RattraperAsync(racine, _ => Path.Combine(_racine, "perdus"), CancellationToken.None));
        Assert.Empty(site2.Depots);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(_racine, "perdus"), "*.hero"));
    }

    [Fact]
    public void Le_choix_de_la_sauvegarde_du_heros_et_son_niveau_sont_purs()
    {
        var t0 = new DateTime(2026, 12, 10, 17, 15, 0, DateTimeKind.Utc);
        Assert.True(ExpeditionDepotPur.EstUneSauvegardeDeHeros("multi_0.sv"));
        Assert.True(ExpeditionDepotPur.EstUneSauvegardeDeHeros("multi_12.sv"));
        Assert.False(ExpeditionDepotPur.EstUneSauvegardeDeHeros("multi_.sv"));
        Assert.False(ExpeditionDepotPur.EstUneSauvegardeDeHeros("single_0.sv"));
        Assert.Equal("b", ExpeditionDepotPur.ChoisirLaSauvegarde([("a", t0.AddMinutes(1)), ("b", t0.AddMinutes(20)), ("vieux", t0.AddHours(-3))], t0));
        Assert.Null(ExpeditionDepotPur.ChoisirLaSauvegarde([("vieux", t0.AddHours(-3))], t0));
        Assert.Equal(10, ExpeditionDepotPur.NiveauDuDepot(10, null));
        Assert.Equal(12, ExpeditionDepotPur.NiveauDuDepot(10, 12));
        Assert.Equal(10, ExpeditionDepotPur.NiveauDuDepot(10, 3));
        Assert.True(ExpeditionDepotPur.LaSauvegardeEmporte(null, t0));
        Assert.False(ExpeditionDepotPur.LaSauvegardeEmporte(t0, t0.AddSeconds(3)));
        Assert.True(ExpeditionDepotPur.LaSauvegardeEmporte(t0, t0.AddSeconds(30)));
        var marque = new MarqueDeDepart("s", "diablo", t0, [new HerosMarque("h1", "warrior", "Aldric", "ab", 7)]);
        var relue = ExpeditionDepotPur.LireLaMarque(ExpeditionDepotPur.EcrireLaMarque(marque));
        Assert.Equal("s", relue!.Seance);
        Assert.Equal(("h1", 7), (relue.Heros[0].HeroId, relue.Heros[0].Niveau));
        Assert.Null(ExpeditionDepotPur.LireLaMarque("{pas json"));
    }

    [Fact]
    public async Task Un_coeur_d_avant_sans_installed_json_garde_la_regle_d_avant_et_tous_les_verrous_sont_rendus()
    {
        var site = DeuxHeros();
        var sauvegardes = PoserGroupe(Groupe(("alice", "", 1, "Aldric", 0, 14, [6, 6])));
        var seance = new HerosDeSeance(site, null, null, TimeSpan.FromMilliseconds(10));
        await seance.PreparerAsync("salle", "diablo", sauvegardes, null, 0, CancellationToken.None);
        // Les verrous pris au depart sont rendus AVANT la regle d'avant, qui reverrouille le guerrier pour deposer le heros plus avance.
        Assert.Equal("release", await seance.FinDeSeanceAsync("salle", "diablo", sauvegardes, "alice", "av1", CancellationToken.None));
        Assert.Contains("hw", site.Deverrouilles);
        Assert.Contains("hr", site.Deverrouilles);
        Assert.Equal(("hw", 14), (site.Depots[0].Id, site.Depots[0].Niveau));
    }

    [Fact]
    public void Les_coeurs_a_sauvegarde_de_groupe_sont_une_famille_par_leur_nom_et_les_autres_restent_par_empreinte()
    {
        const string Diablo6 = "97adca943e2d0e0f250378329002aed07eb5c49d3df0197fc2648d099c532bd1";
        const string Diablo8 = "99c888e5";
        Assert.True(AdventureReprise.FamilleParLeNom("core_bundle", "devilutionx_nelfeplay", "devilutionx_nelfeplay"));
        Assert.True(AdventureReprise.FamilleParLeNom("core_bundle", null, "devilutionx_nelfeplay"));
        Assert.False(AdventureReprise.FamilleParLeNom("core_bundle", "autre_coeur", "devilutionx_nelfeplay"));
        Assert.False(AdventureReprise.FamilleParLeNom(null, "mgba", "mgba"));
        Assert.False(AdventureReprise.FamilleParLeNom("core_bundle", "devilutionx_nelfeplay", null));
        // Le depot d'une aventure creee sous la .6 garde l'empreinte de l'aventure sous la .8 (le site refuserait l'autre : core_mismatch).
        Assert.Equal(Diablo6, AdventureReprise.CoeurDuDepot(Diablo6, Diablo8, AdventureReprise.FamilleParLeNom("core_bundle", "devilutionx_nelfeplay", "devilutionx_nelfeplay")));
        // Sans la famille par le nom, la regle par empreinte reste : un coeur a etats d'une autre empreinte depose la sienne.
        Assert.Equal(Diablo8, AdventureReprise.CoeurDuDepot(Diablo6, Diablo8));
        Assert.False(AdventureReprise.CoeurCompatible(Diablo6, Diablo8));
    }
}

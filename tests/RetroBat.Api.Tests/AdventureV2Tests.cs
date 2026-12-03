using System.Net;
using System.Text;
using System.Text.Json;
using RetroBat.Api.Adventure;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// ADVENTURE v2.1 (03/12/2026, lot C) : stockage local et partage, branches, relais. Chaque calcul pur a son test ; le service est essaye contre un
/// SIMULATEUR du site fait des JSON REELS du lot B (<c>E:\claude_travail\temp\adventure\exemples_site_v2\</c>), jamais contre la prod.
/// </summary>
public class AdventureV2Tests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "adventure-v2-" + Guid.NewGuid().ToString("N")[..8]);
    private DateTime _heure = new(2026, 12, 3, 20, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        try { Directory.Delete(_racine, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private AdventureStockage Stockage() => new(Path.Combine(_racine, "adventure"));

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // ── les JSON reels du lot B ────────────────────────────────────────────────────────────────────

    private const string VueBarriere = """
    {"id":"av-1","session":"7442ddbd9567457303f8d77d3ab9f2bc","storage":2,"parent":{"id":"77777777777777777777777777777777","title":"Kirby test"},"plan":{"adventure":{"id":"av-1","title":"Kirby test (2)","parent_id":"77777777777777777777777777777777"},"chosen":{"version":"55555555555555555555555555555555","seq":2,"created_at":"2026-12-03T20:00:52Z"},"latest":{"version":"55555555555555555555555555555555","seq":2,"created_at":"2026-12-03T20:00:52Z"},"older":null,"resume":"state","via":"exact","host_pick":"dddddddddddddddd","transfer":{"from":"aaaaaaaaaaaaaaaa","to":"dddddddddddddddd"},"seats":[{"seat":1,"handle":"aaaaaaaaaaaaaaaa","hero_of":null},{"seat":2,"handle":"dddddddddddddddd","hero_of":"bbbbbbbbbbbbbbbb"}],"notice":{"code":"resume","params":{"title":"Kirby test (2)","names":["A","D"],"date":"2026-12-03T20:00:52Z"}}},"prep":{"state":"waiting","deadline_ms":46000},"relay_requests":[{"request":"9ad83cf39aaa6f6348289129ffc7df4a","version":"55555555555555555555555555555555","kinds":["state","save"],"sha256":{"state":"3824d92396e98fe63951c61aa5cdab52d3704996b04d3870cfa0a58db08581c5","save":"9c53d3c5a57118603ac15d4c5bfcfb146985ae59bcdfa96c707b17565bd3f2cb"},"purpose":"resume","for":["dddddddddddddddd"],"deadline_ms":46000,"ticket":null}],"relay":[]}
    """;

    private const string VueContinue = """
    {"id":"av-1","session":"0fda21bfabff1154240f134eaf00ead3","storage":2,"parent":null,"plan":{"adventure":{"id":"av-1","title":"","parent_id":null},"chosen":{"version":"99999999999999999999999999999992","seq":2,"created_at":"2026-11-30T12:00:00Z"},"latest":{"version":"99999999999999999999999999999992","seq":2,"created_at":"2026-11-30T12:00:00Z"},"older":null,"resume":"state","via":"exact","host_pick":"bbbbbbbbbbbbbbbb","transfer":null,"seats":[{"seat":1,"handle":"aaaaaaaaaaaaaaaa","hero_of":null},{"seat":2,"handle":"bbbbbbbbbbbbbbbb","hero_of":null}],"notice":{"code":"resume","params":{"title":"","names":["B","A"],"date":"2026-11-30T12:00:00Z"}}},"prep":{"state":"none","deadline_ms":null},"relay_requests":[],"relay":[]}
    """;

    private const string PlanEcheance = """
    {"adventure":{"id":"av-1","title":"Kirby test (2)","parent_id":"77777777777777777777777777777777"},"chosen":null,"latest":{"version":"77777777777777777777777777777777","seq":3,"created_at":"2026-12-03T20:07:11Z"},"older":{"latest":{"version":"77777777777777777777777777777777","seq":3,"created_at":"2026-12-03T20:07:11Z"},"chosen":{"version":"55555555555555555555555555555555","seq":2,"created_at":"2026-12-03T20:00:52Z"},"holders_of_latest":[]},"resume":"fresh","via":"exact","host_pick":"eeeeeeeeeeeeeeee","transfer":null,"seats":[{"seat":1,"handle":"aaaaaaaaaaaaaaaa","hero_of":null},{"seat":2,"handle":"eeeeeeeeeeeeeeee","hero_of":"bbbbbbbbbbbbbbbb"}],"notice":{"code":"prep_timeout_fresh","params":{"date2":null}}}
    """;

    private static MultiplayerAventure Vue(string json) => JsonSerializer.Deserialize<MultiplayerAventure>(json, Web)!;

    private const string D = "dddddddddddddddd";
    private const string A = "aaaaaaaaaaaaaaaa";
    private const string ShaEtat = "3824d92396e98fe63951c61aa5cdab52d3704996b04d3870cfa0a58db08581c5";

    // ── la lecture de la vue de la salle ───────────────────────────────────────────────────────────

    [Fact]
    public void La_vue_reelle_du_site_se_lit_en_entier()
    {
        var a = Vue(VueBarriere);

        Assert.Equal(2, a.Storage);
        Assert.Equal("av-1", a.Plan!.Adventure!.Id);
        Assert.Equal("77777777777777777777777777777777", a.Plan.Adventure.ParentId);
        Assert.True(a.Plan.EstUneCopie);
        Assert.Equal("Kirby test", a.Parent!.Title);
        Assert.Equal("55555555555555555555555555555555", a.Plan.Chosen!.Version);
        Assert.Equal(D, a.Plan.HostPick);
        Assert.Equal(A, a.Plan.Transfer!.From);
        Assert.Equal("bbbbbbbbbbbbbbbb", a.Plan.PlaceDe(D)!.HeroOf);
        Assert.True(a.Prep!.EnAttente);
        Assert.Equal(46000, a.Prep.DeadlineMs);
        var demande = Assert.Single(a.RelayRequests!);
        Assert.Equal(["state", "save"], demande.Kinds);
        Assert.Equal(ShaEtat, demande.Sha256!["state"]);
        Assert.Null(demande.Ticket);
        Assert.True(a.Plan.Definitif);
    }

    [Fact]
    public void Un_site_d_avant_ne_rend_rien_de_la_v2()
    {
        var a = Vue("""{"id":"x","session":"s"}""");
        Assert.Null(a.Storage);
        Assert.Null(a.Plan);
        Assert.False(AdventurePreparation.EstEnStockage2(a.Storage));
        Assert.False(AdventurePreparation.EstEnStockage2(1));
        Assert.True(AdventurePreparation.EstEnStockage2(2));
    }

    [Fact]
    public void Un_plan_provisoire_n_est_pas_definitif()
        => Assert.False(Vue("""{"id":"x","plan":{"adventure":{"id":"b","title":"B 1"},"provisional":true}}""").Plan!.Definitif);

    // ── le choix de la copie (banc du lot H) ───────────────────────────────────────────────────────

    private static AdventureVersion Locale(string id, string source = "made", string? twinOf = null, int? delta = null, DateTime? date = null)
        => new() { Id = id, Adventure = "av", StateSha256 = new string('a', 64), Source = source, TwinOf = twinOf, DeltaS = delta, CreatedUtc = date ?? new DateTime(2026, 12, 3, 20, 0, 0, DateTimeKind.Utc) };

    [Fact]
    public void La_copie_exacte_du_registre_passe_avant_une_jumelle()
    {
        var jumelle = Locale("j1", "twin", "v5", 10);
        var choix = AdventureCopies.Choisir("v5", [Locale("v5"), jumelle], _ => true, jumellesAdmises: true);
        Assert.Equal(GenreDeCopie.Exacte, choix.Genre);
        Assert.Equal("v5", choix.Version!.Id);
    }

    [Fact]
    public void Sans_copie_exacte_la_jumelle_la_plus_recente_a_300_s_au_plus_reprend()
    {
        var ancienne = Locale("j1", "twin", "v5", 100, new DateTime(2026, 12, 3, 19, 0, 0, DateTimeKind.Utc));
        var recente = Locale("j2", "twin", "v5", 250, new DateTime(2026, 12, 3, 19, 30, 0, DateTimeKind.Utc));
        var choix = AdventureCopies.Choisir("v5", [ancienne, recente], _ => true, jumellesAdmises: true);
        Assert.Equal(GenreDeCopie.Jumelle, choix.Genre);
        Assert.Equal("j2", choix.Version!.Id);
    }

    [Theory]
    [InlineData(301, true)]
    [InlineData(10, false)]
    public void Une_jumelle_trop_loin_ou_un_jeu_sans_twin_states_proven_va_au_relais(int delta, bool admises)
        => Assert.Equal(GenreDeCopie.Relais, AdventureCopies.Choisir("v5", [Locale("j", "twin", "v5", delta)], _ => true, admises).Genre);

    [Fact]
    public void Une_version_dont_l_etat_manque_ne_compte_pas_et_une_partie_neuve_n_a_pas_de_copie()
    {
        Assert.Equal(GenreDeCopie.Relais, AdventureCopies.Choisir("v5", [Locale("v5")], _ => false, true).Genre);
        Assert.Equal(GenreDeCopie.Aucune, AdventureCopies.Choisir(null, [Locale("v5")], _ => true, true).Genre);
    }

    [Fact]
    public void La_voisine_est_la_version_de_l_hote_la_plus_proche_et_se_tait_trop_loin()
    {
        var prise = new DateTime(2026, 12, 3, 20, 0, 0, DateTimeKind.Utc);
        var v = AdventureCopies.Voisine(prise, [("v1", prise.AddMinutes(-30)), ("v2", prise.AddSeconds(-90)), ("v3", prise.AddMinutes(10))]);
        Assert.Equal(("v2", 90), v);
        Assert.Null(AdventureCopies.Voisine(prise, [("v1", prise.AddHours(-5))]));
        Assert.Null(AdventureCopies.Voisine(prise, []));
    }

    [Fact]
    public void La_fin_de_seance_n_est_pas_a_recevoir_si_la_copie_est_exacte_ou_la_jumelle_a_120_s()
    {
        Assert.True(AdventureCopies.AUneCopieDeLaFin("v9", [Locale("v9")], _ => true, false));
        Assert.True(AdventureCopies.AUneCopieDeLaFin("v9", [Locale("j", "twin", "v9", 120)], _ => true, true));
        Assert.False(AdventureCopies.AUneCopieDeLaFin("v9", [Locale("j", "twin", "v9", 121)], _ => true, true));
        Assert.False(AdventureCopies.AUneCopieDeLaFin("v9", [Locale("j", "twin", "v9", 10)], _ => true, false));
    }

    // ── l'inventaire ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void L_inventaire_porte_les_versions_du_registre_les_pins_et_les_jumelles()
    {
        var locales = new[]
        {
            Locale("v1") with { SaveSha256 = new string('b', 64), CaptureSha256 = new string('c', 64) },
            Locale("v2"),
            Locale("j1", "twin", "v2", 12) with { StateSha256 = new string('d', 64) },
            Locale("j2", "twin", "v3", 40) with { StateSha256 = new string('e', 64) },
        };

        var inv = AdventureCopies.Inventaire(locales, null, _ => true, new HashSet<string> { "v1" });

        Assert.Equal(["v1", "v2", "v3"], inv.Select(e => e.Version).OrderBy(x => x).ToArray());
        Assert.True(inv.Single(e => e.Version == "v1").Pinned);
        Assert.True(inv.Single(e => e.Version == "v1").Save);
        Assert.True(inv.Single(e => e.Version == "v1").Shot);
        Assert.Null(inv.Single(e => e.Version == "v2").Twin);            // une jumelle d'une version deja detenue en exact n'ajoute rien
        var jumelle = inv.Single(e => e.Version == "v3").Twin!;
        Assert.Equal(("v3", 40), (jumelle.TwinOf, jumelle.DeltaS));
    }

    [Fact]
    public void Un_fichier_recu_du_coeur_se_rattache_a_sa_version_du_registre_par_l_empreinte()
    {
        var recu = Locale("local-1", "received") with { StateSha256 = new string('7', 64) };
        var registre = new[] { Locale("v8") with { StateSha256 = new string('7', 64) }, Locale("v9") with { StateSha256 = new string('8', 64) } };

        var inv = AdventureCopies.Inventaire([recu], registre, _ => true, null);

        Assert.Equal("v8", Assert.Single(inv).Version);
    }

    [Fact]
    public void Un_objet_absent_n_est_pas_declare()
        => Assert.Empty(AdventureCopies.Inventaire([Locale("v1")], null, _ => false, null));

    // ── la rotation (V6) ──────────────────────────────────────────────────────────────────────

    private static AdventureVersion Chaine(string id, int jour, string branche = "b1", string? parent = null, string raison = AdventureRaisons.Reguliere)
        => new() { Id = id, Adventure = "av", ParentVersionId = parent, Reason = raison, CreatedUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(jour) };

    [Fact]
    public void La_rotation_garde_les_3_dernieres_et_ne_touche_jamais_aux_tetes_parents_fins_et_pins()
    {
        var maintenant = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        // Branche b1 : 10 versions anciennes ; v3 est la fin, v5 le parent de la branche b2, v1 est pinnee par le site.
        var b1 = Enumerable.Range(1, 10).Select(i => Chaine("v" + i, i, parent: i > 1 ? "v" + (i - 1) : null, raison: i == 3 ? AdventureRaisons.Fin : AdventureRaisons.Reguliere)).ToList();
        var b2 = new[] { Chaine("w1", 20, "b2", "v5"), Chaine("w2", 21, "b2", "w1") };
        var versions = b1.Concat(b2).ToList();

        var effacees = AdventureRotation.AEffacer(versions, new HashSet<string> { "v1" }, maintenant);

        // Protegees : tetes (v10, w2), parents (v1..v9 sont parents de leur suivante : toute la chaine), v3 (fin), v1 (pin)...
        // La chaine est liee par ParentVersionId : chaque version est le parent de la suivante, donc seule la tete n'est pas parent.
        Assert.Empty(effacees);
    }

    [Fact]
    public void La_rotation_efface_les_intermediaires_de_plus_de_90_jours_au_dela_des_3_dernieres()
    {
        var maintenant = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        // Aucune chaine de parents (versions independantes) : seules les regles de tete, de fin et d'age jouent.
        var versions = Enumerable.Range(1, 8).Select(i => Chaine("v" + i, i, raison: i == 2 ? AdventureRaisons.Fin : AdventureRaisons.SauvegardeDuJeu)).ToList();

        var effacees = AdventureRotation.AEffacer(versions, null, maintenant);

        // v8 tete ; v7, v6, v5 les 3 dernieres hors protegees ; v2 est une fin ; restent v4, v3, v1 : tous vieux de plus de 90 jours.
        Assert.Equal(["v1", "v3", "v4"], effacees.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void La_rotation_garde_ce_qui_a_moins_de_90_jours()
    {
        var maintenant = new DateTime(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc);
        var versions = Enumerable.Range(1, 8).Select(i => Chaine("v" + i, i)).ToList();
        Assert.Empty(AdventureRotation.AEffacer(versions, null, maintenant));
    }

    [Fact]
    public void Au_dela_de_2_Go_les_plus_anciennes_partent_d_abord()
    {
        var maintenant = new DateTime(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc);
        var versions = Enumerable.Range(1, 8).Select(i => Chaine("v" + i, i)).ToList();

        var effacees = AdventureRotation.AEffacer(versions, null, maintenant, _ => 400L * 1024 * 1024, tailleMax: 2L * 1024 * 1024 * 1024);

        // 8 x 400 Mo = 3,2 Go : on retire les plus anciennes candidates (v1, v2, v3) pour revenir a 2,0 Go ; v8 (tete) et v5..v7 (3 dernieres) restent.
        Assert.Equal(["v1", "v2", "v3"], effacees.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void La_rotation_du_disque_efface_la_version_puis_l_objet_que_plus_rien_ne_nomme()
    {
        var s = Stockage();
        var objetPartage = s.PoserObjet(Encoding.UTF8.GetBytes("partage"));
        var objetSeul = s.PoserObjet(Encoding.UTF8.GetBytes("seul"));
        for (var i = 1; i <= 8; i++)
        {
            s.GarderVersion(new AdventureVersion
            {
                Id = "v" + i, Adventure = "av", Reason = AdventureRaisons.SauvegardeDuJeu, CreatedUtc = _heure.AddDays(-300 + i),
                StateSha256 = i == 1 ? objetSeul : objetPartage,
            });
        }

        // L'objet pose il y a plus d'une heure : date reculee.
        foreach (var f in Directory.EnumerateFiles(s.DossierDesObjets)) File.SetLastWriteTimeUtc(f, _heure.AddDays(-1));
        var effacees = s.Tourner("av", _heure);

        Assert.True(effacees >= 3);
        Assert.Null(s.LireObjet(objetSeul));                 // v1 effacee : son objet propre part avec elle
        Assert.NotNull(s.LireObjet(objetPartage));           // partage par les versions gardees : jamais retire
    }

    // ── le plan applique : l'hote, la barriere, les messages ──────────────────────────────────────

    [Fact]
    public void L_hote_du_plan_est_celui_que_designe_host_pick_seulement_quand_le_plan_est_definitif()
    {
        var plan = Vue(VueBarriere).Plan!;
        Assert.True(AdventurePreparation.EstLHoteDuPlan(plan, D));
        Assert.False(AdventurePreparation.EstLHoteDuPlan(plan, A));
        Assert.False(AdventurePreparation.EstLHoteDuPlan(plan with { Provisional = true }, D));
        Assert.False(AdventurePreparation.EstLHoteDuPlan(null, D));
    }

    [Fact]
    public void La_barriere_l_hote_qui_a_la_version_repond_pret_celui_qui_l_attend_attend_et_un_relais_en_echec_repond_absent()
    {
        var a = Vue(VueBarriere);
        var exacte = new ChoixDeCopie(GenreDeCopie.Exacte, Locale("55555555555555555555555555555555"), "x");
        var relais = new ChoixDeCopie(GenreDeCopie.Relais, null, "x");

        Assert.Equal(EtapeDeLHote.Pret, AdventurePreparation.EtapeHote(a.Plan, a.Prep, exacte, D));
        Assert.Equal(EtapeDeLHote.Attendre, AdventurePreparation.EtapeHote(a.Plan, a.Prep, relais, D));
        Assert.Equal(EtapeDeLHote.Absent, AdventurePreparation.EtapeHote(a.Plan, a.Prep, relais, D, relaisEchoue: true));
        Assert.Equal(EtapeDeLHote.Rien, AdventurePreparation.EtapeHote(a.Plan, a.Prep, exacte, A));                       // pas l'hote du plan
        Assert.Equal(EtapeDeLHote.Rien, AdventurePreparation.EtapeHote(a.Plan, new AdventurePrep { State = "none" }, exacte, D));   // pas de barriere
    }

    [Fact]
    public void Une_partie_neuve_decidee_par_le_site_est_prete_sans_version()
    {
        var plan = JsonSerializer.Deserialize<AdventurePlan>(PlanEcheance, Web)!;
        Assert.Null(plan.Chosen);
        Assert.Equal(EtapeDeLHote.Pret, AdventurePreparation.EtapeHote(plan, new AdventurePrep { State = "waiting" }, new ChoixDeCopie(GenreDeCopie.Aucune, null, "x"), "eeeeeeeeeeeeeeee"));
    }

    [Fact]
    public void Les_notices_du_site_vont_aux_cles_du_Data_Pack_et_leurs_parametres_sont_remplaces()
    {
        Assert.Equal("adventure.save.auto_copy", AdventurePreparation.CleDeLaNotice("auto_copy"));
        Assert.Equal("adventure.save.copy_failed", AdventurePreparation.CleDeLaNotice("copy_failed"));
        Assert.Equal("adventure.save.latest", AdventurePreparation.CleDeLaNotice("resume"));
        Assert.Equal("adventure.save.older", AdventurePreparation.CleDeLaNotice("older"));
        Assert.Equal("adventure.save.prep_timeout_fresh", AdventurePreparation.CleDeLaNotice("prep_timeout_fresh"));
        Assert.Equal("adventure.save.latest", AdventurePreparation.CleDeLaNotice("../hack"[..0]));   // un code vide ou illisible : la reprise ordinaire

        var copie = Vue("""{"id":"c","storage":2,"plan":{"adventure":{"id":"c","title":"Kirby (2)","parent_id":"o"},"copied_from":{"id":"o","title":"Kirby"},"notice":{"code":"auto_copy","params":{"title":"Kirby (2)","original":"","names":["A","C"]}}}}""").Plan!;
        var texte = AdventurePreparation.TexteDeLaNotice(copie, (_, repli) => repli);
        Assert.Contains("\"Kirby\"", texte);          // l'original vient de copied_from quand le site ne rend pas son titre dans la notice
        Assert.Contains("\"Kirby (2)\"", texte);
        Assert.DoesNotContain("%", texte);
        var francais = AdventurePreparation.TexteDeLaNotice(Vue(VueContinue).Plan!, (cle, _) => cle == "adventure.save.latest" ? "Reprise (%noms%), le %date%." : "?");
        Assert.Equal("Reprise (B, A), le 30/11/2026.", francais);
        Assert.Contains("copy of", "copy of {name}");
    }

    [Fact]
    public void Une_copie_dit_son_aventure_d_origine_et_la_copie_impossible_bloque_la_salle()
    {
        var plan = Vue(VueBarriere).Plan!;
        Assert.True(plan.EstUneCopie);
        Assert.Equal("77777777777777777777777777777777", AdventureDiabloBranches.ParenteDe(plan.Adventure));
        Assert.Null(AdventureDiabloBranches.ParenteDe(Vue(VueContinue).Plan!.Adventure));
        var bloquee = Vue("""{"id":"o","storage":2,"plan":{"notice":{"code":"copy_failed","params":{"reason":"full"}},"copy_refused":"full","seats":[],"resume":"fresh"},"prep":{"state":"blocked"}}""");
        Assert.True(bloquee.Prep!.Bloquee);
        Assert.False(bloquee.Plan!.Definitif);               // pas d'aventure dans le plan : rien ne se lance
        Assert.Equal("adventure.save.copy_failed", AdventurePreparation.CleDeLaNotice(bloquee.Plan.Notice!.Code));
    }

    [Fact]
    public void Le_player_ini_d_un_remplacant_dit_sa_place_le_heros_repris_et_la_branche_et_sa_parente()
    {
        var plan = Vue(VueBarriere).Plan!;

        var ini = MultiplayerIdentiteDuJoueur.Contenu(D, "Dave", plan);

        Assert.Equal("id=" + D + "\nname=Dave\nseat=2\ntakes_over=bbbbbbbbbbbbbbbb\nbranch=av-1\nparent_branch=77777777777777777777777777777777\n", ini);
    }

    [Fact]
    public void Un_joueur_qui_revient_n_a_pas_de_takes_over_et_une_continuation_n_a_pas_de_parente()
    {
        var plan = Vue(VueContinue).Plan!;

        var ini = MultiplayerIdentiteDuJoueur.Contenu("bbbbbbbbbbbbbbbb", "Bob", plan);

        Assert.Equal("id=bbbbbbbbbbbbbbbb\nname=Bob\nseat=2\nbranch=av-1\n", ini);
    }

    [Fact]
    public void Sans_plan_le_player_ini_est_celui_d_avant()
        => Assert.Equal(MultiplayerIdentiteDuJoueur.Contenu(A, "Al"), MultiplayerIdentiteDuJoueur.Contenu(A, "Al", null));

    [Fact]
    public void Le_roster_liste_les_places_occupees_avec_le_heros_repris_et_les_absentes()
    {
        var plan = Vue(VueBarriere).Plan! with
        {
            Seats = [new AdventurePlanPlace { Seat = 1, Handle = A }, new AdventurePlanPlace { Seat = 2, Handle = D, HeroOf = "bbbbbbbbbbbbbbbb" }, new AdventurePlanPlace { Seat = 3, Handle = null, HeroOf = "cccccccccccccccc" }],
        };

        using var doc = JsonDocument.Parse(AdventureDiabloBranches.Roster("av-1", plan, h => h == D ? "Dave" : null));
        var racine = doc.RootElement;

        Assert.Equal("av-1", racine.GetProperty("adventure").GetString());
        Assert.True(racine.GetProperty("fork").GetBoolean());
        Assert.Equal("77777777777777777777777777777777", racine.GetProperty("parent_branch").GetString());
        var occupees = racine.GetProperty("occupied").EnumerateArray().ToList();
        Assert.Equal(2, occupees.Count);
        Assert.Equal("Dave", occupees[1].GetProperty("name").GetString());
        Assert.Equal("bbbbbbbbbbbbbbbb", occupees[1].GetProperty("takes_over").GetString());
        Assert.Equal(JsonValueKind.Null, occupees[0].GetProperty("takes_over").ValueKind);
        var absente = Assert.Single(racine.GetProperty("absent").EnumerateArray());
        Assert.Equal((3, "cccccccccccccccc"), (absente.GetProperty("seat").GetInt32(), absente.GetProperty("id").GetString()));
    }

    // ── les adresses du relais (V13) ───────────────────────────────────────────────────────────────

    [Fact]
    public void Les_adresses_du_relais_commencent_par_le_site_la_configuration_prime_sur_le_Data_Pack_et_seul_https_passe()
    {
        const string site = "https://nelfeplay.com/api/v1/agent/adventure/";
        var liste = AdventureRelaisAdresses.Liste(site, ["https://a.example/x", "http://pas-sur.example/", "https://a.example/x/", null], ["https://datapack.example/"]);

        Assert.Equal([site, "https://a.example/x/"], liste);
        Assert.Equal([site, "https://datapack.example/"], AdventureRelaisAdresses.Liste(site, [], ["https://datapack.example", "https://datapack.example/"]));
        Assert.Equal([site], AdventureRelaisAdresses.Liste(site, null, null));
        Assert.Equal("http://127.0.0.1:8080/relay/", AdventureRelaisAdresses.Normaliser("http://127.0.0.1:8080/relay"));
        Assert.Null(AdventureRelaisAdresses.Normaliser("https://user:mdp@a.example/"));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(503, null, true)]
    [InlineData(200, "busy", true)]
    [InlineData(409, "unavailable", true)]
    [InlineData(403, "not_recipient", false)]
    [InlineData(404, "relay_gone", false)]
    [InlineData(422, "hash_mismatch", false)]
    public void On_passe_a_l_adresse_suivante_sur_panne_jamais_sur_refus_de_droits(int? statut, string? raison, bool suivante)
        => Assert.Equal(suivante, AdventureRelaisAdresses.PasserALaSuivante(statut, raison));

    [Fact]
    public async Task Un_secours_n_est_essaye_qu_apres_une_panne_et_son_objet_est_verifie()
    {
        var appels = new List<string>();
        var bon = Encoding.UTF8.GetBytes("bon");

        // Le site est en panne : le secours donne l'objet.
        var r = await AdventureRelaisAdresses.EssayerAsync<byte[]>(["https://site/", "https://secours/"], a =>
        {
            appels.Add(a);
            return Task.FromResult<(int?, string?, byte[]?)>(a.Contains("site") ? (503, "unavailable", null) : (200, null, bon));
        }, valeur => valeur.SequenceEqual(bon));
        Assert.Equal(bon, r.Valeur);
        Assert.Equal(["https://site/", "https://secours/"], appels);

        // Un refus de droits sur le site : jamais le secours.
        appels.Clear();
        r = await AdventureRelaisAdresses.EssayerAsync<byte[]>(["https://site/", "https://secours/"], a =>
        {
            appels.Add(a);
            return Task.FromResult<(int?, string?, byte[]?)>((404, "relay_gone", null));
        });
        Assert.Null(r.Valeur);
        Assert.Equal("relay_gone", r.Raison);
        Assert.Equal(["https://site/"], appels);

        // Un secours qui rend de faux octets n'est jamais cru : on essaie la suivante, sinon rien.
        r = await AdventureRelaisAdresses.EssayerAsync<byte[]>(["https://secours1/", "https://secours2/"],
            a => Task.FromResult<(int?, string?, byte[]?)>((200, null, a.Contains('1') ? Encoding.UTF8.GetBytes("faux") : bon)), valeur => valeur.SequenceEqual(bon));
        Assert.Equal(bon, r.Valeur);
        Assert.Equal("https://secours2/", r.Adresse);
        r = await AdventureRelaisAdresses.EssayerAsync<byte[]>(["https://secours1/"], _ => Task.FromResult<(int?, string?, byte[]?)>((200, null, Encoding.UTF8.GetBytes("faux"))), v => v.SequenceEqual(bon));
        Assert.Null(r.Valeur);
        Assert.Equal("hash_mismatch", r.Raison);
    }

    private sealed class Cabine(Func<HttpRequestMessage, (int Statut, byte[] Corps, string? Codage)> reponse) : HttpMessageHandler
    {
        public List<string> Appels { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage requete, CancellationToken ct)
        {
            Appels.Add(requete.Method + " " + requete.RequestUri!.Host + requete.RequestUri.AbsolutePath);
            var (statut, corps, codage) = reponse(requete);
            var r = new HttpResponseMessage((HttpStatusCode)statut) { Content = new ByteArrayContent(corps) };
            if (codage is not null) r.Headers.Add("X-Object-Encoding", codage);
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task Le_client_du_relais_prend_chez_le_secours_quand_le_site_est_en_panne_et_recalcule_l_empreinte()
    {
        var brut = Encoding.UTF8.GetBytes("le contenu du relais");
        var sha = AdventureStockage.Empreinte(brut);
        using var gz = new MemoryStream();
        using (var g = new System.IO.Compression.GZipStream(gz, System.IO.Compression.CompressionLevel.Optimal, true)) g.Write(brut);
        var cabine = new Cabine(r => r.RequestUri!.Host == "secours.test" ? (200, gz.ToArray(), "gzip") : (503, Encoding.UTF8.GetBytes("""{"ok":false,"reason":"unavailable"}"""), null));
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false)) { SecoursDeLaConfiguration = () => ["https://secours.test/relais"] };

        var octets = await client.PrendreAuRelaisAsync("av-1", sha, CancellationToken.None);

        Assert.Equal(brut, octets);
        Assert.Equal(2, cabine.Appels.Count);
        Assert.StartsWith("GET secours.test/relais/relay/" + sha, cabine.Appels[1]);

        // Un secours qui ment : jamais cru.
        var menteur = new Cabine(_ => (200, Encoding.UTF8.GetBytes("autre chose"), null));
        var client2 = new AdventureSiteClient(() => new HttpClient(menteur, disposeHandler: false));
        Assert.Null(await client2.PrendreAuRelaisAsync("av-1", sha, CancellationToken.None));
    }

    [Fact]
    public async Task Le_depot_au_relais_part_en_gzip_avec_les_parametres_du_contrat_et_un_refus_de_droits_ne_passe_pas_au_secours()
    {
        var cabine = new Cabine(_ => (403, Encoding.UTF8.GetBytes("""{"ok":false,"reason":"not_recipient"}"""), null));
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false)) { SecoursDeLaConfiguration = () => ["https://secours.test/"] };

        var (ok, raison) = await client.DeposerAuRelaisAsync("av-1", "v5", "state", ShaEtat, "resume", Encoding.UTF8.GetBytes("octets"), CancellationToken.None);

        Assert.False(ok);
        Assert.Equal("not_recipient", raison);
        Assert.Single(cabine.Appels);
        Assert.StartsWith("PUT nelfeplay.com/api/v1/agent/adventure/relay/" + ShaEtat, cabine.Appels[0]);
    }

    // ── le simulateur du site (JSON reels du lot B) ────────────────────────────────────────────────

    internal sealed class SimulateurDuSite : IAdventureSite
    {
        public List<string> Journal { get; } = [];
        public List<AdventureVersion> Registre { get; set; } = [];
        public Dictionary<string, byte[]> Relais { get; } = new();
        public List<AdventureObjetAuRelais> Pending { get; set; } = [];
        public List<(string Genre, string Sha, string But)> Deposes { get; } = [];
        public List<(string? Version, bool Have)> Pretes { get; } = [];
        public List<AdventureExemplaire[]> Inventaires { get; } = [];
        public AdventureInventaireRendu Rendu { get; set; } = new([], []);
        public Dictionary<string, byte[]> Heritage { get; } = new();
        public List<AdventureVersion> VersionsDeposees { get; } = [];
        public List<string> Prises { get; } = [];
        public AdventureDepot ReponseDuDepot { get; set; } = AdventureDepot.Parti;
        public Dictionary<string, string> Refus { get; } = new();

        public Task<AdventureInfo?> CreerAsync(string jeu, string contenu, int places, string mode, string? titre, string? coeur, string? empreinteDuCoeur, CancellationToken ct, string? version = null) => Task.FromResult<AdventureInfo?>(null);
        public Task<AdventureMesAventures?> MesAventuresAsync(CancellationToken ct) => Task.FromResult<AdventureMesAventures?>(null);
        public Task<IReadOnlyList<AdventureInfo>?> OuvertesAsync(string? jeu, CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureInfo>?>(null);
        public Task<AdventureInfo?> DetailAsync(string aventure, CancellationToken ct) => Task.FromResult<AdventureInfo?>(null);
        public Task<AdventureDerniere?> DerniereAsync(string aventure, int? joueurs, CancellationToken ct) => Task.FromResult<AdventureDerniere?>(null);
        public Task<AdventureSeance?> OuvrirSeanceAsync(string aventure, int joueurs, CancellationToken ct) => Task.FromResult<AdventureSeance?>(null);
        public Task<bool> FermerSeanceAsync(string aventure, string raison, long? dureeS, CancellationToken ct) => Task.FromResult(true);
        public Task<(bool Ok, string? Raison)> InviterAsync(string aventure, string poignee, CancellationToken ct) => Task.FromResult<(bool, string?)>((true, null));
        public Task<bool> AccepterAsync(string invitation, bool accepter, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<string>?> ObjetsManquantsAsync(IReadOnlyCollection<string> empreintes, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>?>(empreintes.ToList());
        public Task<bool> DeposerObjetAsync(string empreinte, string genre, byte[] octets, CancellationToken ct) { Journal.Add("objet " + genre); return Task.FromResult(true); }
        public Task<AdventureDepot> DeposerVersionAsync(AdventureVersion version, CancellationToken ct) { VersionsDeposees.Add(version); return Task.FromResult(ReponseDuDepot); }
        public Task<byte[]?> TelechargerObjetAsync(string aventure, string empreinte, CancellationToken ct) => Task.FromResult(Heritage.GetValueOrDefault(empreinte));

        public Task<IReadOnlyList<AdventureVersion>?> VersionsAsync(string aventure, CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureVersion>?>(Registre);
        public Task<AdventureInventaireRendu?> InventaireAsync(string aventure, IReadOnlyList<AdventureExemplaire> exemplaires, CancellationToken ct) { Inventaires.Add([.. exemplaires]); return Task.FromResult<AdventureInventaireRendu?>(Rendu); }
        public Task<AdventurePlanRendu> PreteAsync(string aventure, string? version, bool aLaVersion, CancellationToken ct) { Pretes.Add((version, aLaVersion)); return Task.FromResult(new AdventurePlanRendu(true, null, null, new AdventurePrep { State = "ready" })); }
        public Task<(bool Ok, string? Raison)> DeposerAuRelaisAsync(string aventure, string version, string genre, string empreinte, string but, byte[] octets, CancellationToken ct)
        {
            Deposes.Add((genre, empreinte, but));
            return Task.FromResult<(bool, string?)>(Refus.TryGetValue(empreinte, out var r) ? (false, r) : (true, null));
        }

        public Task<IReadOnlyList<AdventureObjetAuRelais>?> EnAttenteAuRelaisAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureObjetAuRelais>?>(Pending);
        public Task<byte[]?> PrendreAuRelaisAsync(string aventure, string empreinte, CancellationToken ct) => Task.FromResult(Relais.GetValueOrDefault(empreinte));
        public Task<bool> RelaisPrisAsync(string aventure, string version, string empreinte, CancellationToken ct) { Prises.Add(empreinte); return Task.FromResult(true); }
    }

    private (AdventureStockageService Service, SimulateurDuSite Site, AdventureStockage Stockage, AdventureFileDEnvoi File) UnService()
    {
        var stockage = Stockage();
        var site = new SimulateurDuSite();
        var file = new AdventureFileDEnvoi(stockage);
        return (new AdventureStockageService(site, stockage, file, null, _ => "coeur", () => _heure), site, stockage, file);
    }

    private static MultiplayerRoom SalleV2(string json, string moi, string jeu = "gba/kirby")
    {
        var a = Vue(json);
        return new MultiplayerRoom
        {
            Room = "r1", Game = jeu, Content = "md5kirby", State = "waiting", Adventure = a with { Id = "av-1" },
            Players = (a.Plan?.Seats ?? []).Where(p => p.Handle is not null).Select(p => new MultiplayerJoueur { Seat = p.Seat, Handle = p.Handle!, You = p.Handle == moi }).ToList(),
        };
    }

    private static MultiplayerEtat Etat(params MultiplayerRoom[] salles) => new([.. salles], [], null, null);

    // ── le service : inventaire, depot, prise, barriere (contre le simulateur) ───────────────────────

    [Fact]
    public async Task Une_salle_en_stockage_1_ne_declenche_rien()
    {
        var (service, site, _, _) = UnService();
        var salle = SalleV2(VueContinue, "bbbbbbbbbbbbbbbb");
        salle = salle with { Adventure = salle.Adventure! with { Storage = 1 } };

        await service.SurLEtatAsync(Etat(salle));

        Assert.Empty(site.Inventaires);
        Assert.Empty(site.Pretes);
    }

    [Fact]
    public async Task A_l_entree_dans_la_salle_l_inventaire_part_une_fois_avec_les_copies_locales_et_les_pins_se_gardent()
    {
        var (service, site, stockage, _) = UnService();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat"));
        stockage.GarderVersion(new AdventureVersion { Id = "99999999999999999999999999999992", Adventure = "av-1", StateSha256 = etat, CreatedUtc = _heure });
        site.Rendu = new AdventureInventaireRendu(["99999999999999999999999999999992"], []);
        var salle = SalleV2(VueContinue, "bbbbbbbbbbbbbbbb");

        await service.SurLEtatAsync(Etat(salle));
        await service.SurLEtatAsync(Etat(salle));                      // meme etat : rien de plus

        var inventaire = Assert.Single(site.Inventaires);
        var ligne = Assert.Single(inventaire);
        Assert.Equal("99999999999999999999999999999992", ligne.Version);
        Assert.True(ligne.State);
        Assert.Contains("99999999999999999999999999999992", stockage.Pins("av-1"));
    }

    [Fact]
    public async Task L_hote_qui_a_la_version_choisie_repond_pret_a_la_barriere_une_fois_le_plan_complet()
    {
        var (service, site, stockage, _) = UnService();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat"));
        stockage.GarderVersion(new AdventureVersion { Id = "55555555555555555555555555555555", Adventure = "av-1", StateSha256 = etat, CreatedUtc = _heure });

        await service.SurLEtatAsync(Etat(SalleV2(VueBarriere, D)));

        Assert.Equal([("55555555555555555555555555555555", true)], site.Pretes);
    }

    [Fact]
    public async Task La_borne_qui_detient_depose_ce_que_la_demande_nomme_lu_dans_sa_copie_locale()
    {
        var (service, site, stockage, _) = UnService();
        var octets = Encoding.UTF8.GetBytes("state");
        var sha = stockage.PoserObjet(octets);
        var save = stockage.PoserObjet(Encoding.UTF8.GetBytes("save"));
        var salle = SalleV2(VueBarriere.Replace(ShaEtat, sha).Replace("9c53d3c5a57118603ac15d4c5bfcfb146985ae59bcdfa96c707b17565bd3f2cb", save), A);

        await service.SurLEtatAsync(Etat(salle));

        Assert.Equal([("state", sha, "resume"), ("save", save, "resume")], site.Deposes);
    }

    [Fact]
    public async Task Une_demande_dont_l_objet_manque_n_est_pas_servie_et_ne_depose_rien_au_hasard()
    {
        var (service, site, _, _) = UnService();

        await service.SurLEtatAsync(Etat(SalleV2(VueBarriere, A)));

        Assert.Empty(site.Deposes);
    }

    [Fact]
    public async Task L_hote_prend_la_version_au_relais_verifie_l_empreinte_la_range_dit_pris_et_repond_pret()
    {
        var (service, site, stockage, _) = UnService();
        var octets = Encoding.UTF8.GetBytes("etat de la version");
        var sha = AdventureStockage.Empreinte(octets);
        site.Relais[sha] = octets;
        var json = VueBarriere.Replace("\"relay\":[]", $$"""
            "relay":[{"adventure":"av-1","version":"55555555555555555555555555555555","sha256":"{{sha}}","kind":"state","size_raw":{{octets.Length}},"size_stored":30,"purpose":"resume","expires_ms":604800000,"ticket":null}]
            """);
        site.Registre = [new AdventureVersion { Id = "55555555555555555555555555555555", Adventure = "av-1", Seq = 5, Players = 2, StateSha256 = sha }];

        await service.SurLEtatAsync(Etat(SalleV2(json, D)));

        Assert.Equal(octets, stockage.LireObjet(sha));
        var version = Assert.Single(stockage.Versions("av-1"));
        Assert.Equal(("55555555555555555555555555555555", "relay", "local", 5), (version.Id, version.Source, version.Copy, version.Seq));
        Assert.Equal([sha], site.Prises);
        Assert.Equal([("55555555555555555555555555555555", true)], site.Pretes);
        Assert.NotEmpty(site.Inventaires);                                  // l'inventaire suit la prise
    }

    [Fact]
    public async Task Un_objet_du_relais_dont_l_empreinte_ne_correspond_pas_n_est_jamais_garde_et_l_hote_dit_absent()
    {
        var (service, site, stockage, _) = UnService();
        var sha = AdventureStockage.Empreinte(Encoding.UTF8.GetBytes("le vrai"));
        site.Relais[sha] = Encoding.UTF8.GetBytes("un faux");
        var json = VueBarriere.Replace("\"relay\":[]", $$"""
            "relay":[{"adventure":"av-1","version":"55555555555555555555555555555555","sha256":"{{sha}}","kind":"state","size_raw":7,"size_stored":30,"purpose":"resume","expires_ms":1,"ticket":null}]
            """);

        await service.SurLEtatAsync(Etat(SalleV2(json, D)));

        Assert.False(stockage.ADejaObjet(sha));
        Assert.Empty(stockage.Versions("av-1"));
        Assert.Empty(site.Prises);
        Assert.Equal([("55555555555555555555555555555555", false)], site.Pretes);
    }

    [Fact]
    public async Task L_hote_adopte_une_version_heritee_du_site_quand_rien_n_arrive_par_le_relais()
    {
        var (service, site, stockage, _) = UnService();
        var octets = Encoding.UTF8.GetBytes("ancien etat du site");
        var sha = AdventureStockage.Empreinte(octets);
        site.Heritage[sha] = octets;
        site.Registre = [new AdventureVersion { Id = "55555555555555555555555555555555", Adventure = "av-1", Seq = 5, StateSha256 = sha }];

        await service.SurLEtatAsync(Etat(SalleV2(VueBarriere, D)));

        Assert.Equal("legacy", Assert.Single(stockage.Versions("av-1")).Source);
        Assert.Equal([("55555555555555555555555555555555", true)], site.Pretes);
    }

    [Fact]
    public async Task Un_plan_de_repli_sans_version_choisie_fait_repondre_pret_pour_une_partie_neuve()
    {
        var (service, site, _, _) = UnService();
        var json = "{\"id\":\"av-1\",\"storage\":2,\"plan\":" + PlanEcheance + ",\"prep\":{\"state\":\"waiting\",\"deadline_ms\":10},\"relay_requests\":[],\"relay\":[]}";

        await service.SurLEtatAsync(Etat(SalleV2(json, "eeeeeeeeeeeeeeee")));

        Assert.Equal([((string?)null, true)], site.Pretes);
    }

    // ── les demandes d'envoi a l'absent (sondage de 300 s) ───────────────────────────────────────

    [Fact]
    public async Task Le_champ_adventure_du_sondage_fait_deposer_en_arriere_plan_une_seule_fois_avec_purpose_share()
    {
        var (service, site, stockage, _) = UnService();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat de l'absent"));
        var save = stockage.PoserObjet(Encoding.UTF8.GetBytes("save de l'absent"));
        var champ = JsonDocument.Parse($$"""
            {"wishes":[{"adventure":"av-1","version":"55555555555555555555555555555555","kinds":["state","save"],"sha256":{"state":"{{etat}}","save":"{{save}}"},"purpose":"share"}]}
            """).RootElement.Clone();

        await service.TraiterLeChampDuSondageAsync(champ, CancellationToken.None);
        await service.TraiterLeChampDuSondageAsync(champ, CancellationToken.None);

        Assert.Equal([("state", etat, "share"), ("save", save, "share")], site.Deposes);
        Assert.NotEmpty(site.Inventaires);
    }

    [Fact]
    public async Task Une_demande_que_la_borne_ne_peut_pas_servir_reste_a_refaire_et_un_champ_illisible_est_ignore()
    {
        var (service, site, _, _) = UnService();
        var sha = new string('f', 64);
        var champ = JsonDocument.Parse($$"""{"wishes":[{"adventure":"av-1","version":"v","kinds":["state"],"sha256":{"state":"{{sha}}"},"purpose":"share"}]}""").RootElement.Clone();

        await service.TraiterLeChampDuSondageAsync(champ, CancellationToken.None);
        await service.TraiterLeChampDuSondageAsync(JsonDocument.Parse("""{"wishes":"pas une liste"}""").RootElement.Clone(), CancellationToken.None);
        await service.TraiterLeChampDuSondageAsync(JsonDocument.Parse("""{"autre":1}""").RootElement.Clone(), CancellationToken.None);

        Assert.Empty(site.Deposes);
        Assert.Empty(site.Inventaires);
    }

    [Fact]
    public async Task Ce_qui_attend_au_relais_se_prend_par_pending_avec_la_meme_verification()
    {
        var (service, site, stockage, _) = UnService();
        var octets = Encoding.UTF8.GetBytes("recu pendant l'absence");
        var sha = AdventureStockage.Empreinte(octets);
        site.Relais[sha] = octets;
        site.Pending = [new AdventureObjetAuRelais { Adventure = "av-1", Version = "v9", Sha256 = sha, Kind = "state", Purpose = "share" }];

        var pris = await service.PrendreCeQuiAttendAsync(CancellationToken.None);

        Assert.Equal(1, pris);
        Assert.Equal(octets, stockage.LireObjet(sha));
        Assert.Equal([sha], site.Prises);
    }

    // ── la file d'envoi : stockage 2 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task En_stockage_2_le_depot_ne_porte_aucun_objet_et_le_partage_de_la_fin_part_au_relais()
    {
        var (service, site, stockage, file) = UnService();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat de fin"));
        var save = stockage.PoserObjet(Encoding.UTF8.GetBytes("save de fin"));
        var version = new AdventureVersion { Id = "v-fin", Adventure = "av-1", StateSha256 = etat, SaveSha256 = save, Reason = AdventureRaisons.Fin, Copy = "local", CreatedUtc = _heure };
        stockage.GarderVersion(version);
        file.Ajouter(version);
        site.ReponseDuDepot = AdventureDepot.Parti with { Partage = new AdventurePartage(["h"], ["autre"], "share") };

        var envoyees = await file.EnvoyerAsync(site, _heure, CancellationToken.None);

        Assert.Equal(1, envoyees);
        Assert.Empty(site.Journal);                                           // aucun PUT objects/{sha}
        Assert.Equal(("v-fin", "local"), (site.VersionsDeposees[0].Id, site.VersionsDeposees[0].Copy));
        Assert.Equal([("state", etat, "share"), ("save", save, "share")], site.Deposes);
        Assert.NotEmpty(site.Inventaires);
        Assert.Empty(file.EnAttente);
    }

    [Fact]
    public async Task Une_version_de_stockage_1_garde_le_chemin_d_avant_et_repart_en_local_si_le_site_repond_storage_v2()
    {
        var (_, site, stockage, file) = UnService();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat"));
        var version = new AdventureVersion { Id = "v-1", Adventure = "av-1", StateSha256 = etat, CreatedUtc = _heure };
        stockage.GarderVersion(version);
        file.Ajouter(version);
        site.ReponseDuDepot = AdventureDepot.APlusTard("storage_v2");

        await file.EnvoyerAsync(site, _heure, CancellationToken.None);

        Assert.Equal(["objet state"], site.Journal);                          // d'abord comme en 1.9.237 (objets au site)
        Assert.Equal([null, "local"], site.VersionsDeposees.Select(v => v.Copy).ToArray());   // puis en copie locale
    }

    [Fact]
    public void La_version_porte_sa_branche_son_parent_et_sa_copie_dans_le_json_garde()
    {
        var s = Stockage();
        s.GarderVersion(new AdventureVersion { Id = "v1", Adventure = "av", ParentVersionId = "p", Copy = "local", Source = "relay", TwinOf = "t", DeltaS = 9, CreatedUtc = _heure });

        var lue = Assert.Single(s.Versions("av"));

        Assert.Equal(("p", "local", "relay", "t", 9), (lue.ParentVersionId, lue.Copy, lue.Source, lue.TwinOf, lue.DeltaS));
    }

    [Fact]
    public void Les_versions_du_site_se_lisent_par_leur_version_ref_et_leur_branche()
    {
        var v = AdventureSiteClient.LireVersion(System.Text.Json.Nodes.JsonNode.Parse("""
            {"version":"99999999999999999999999999999992","parent":"99999999999999999999999999999991","id":"22222222222222222222222222222222","seq":2,
             "state":"671423dfe1193885bd9af01e1ade324412a33773884d0c0e7041fe4ad4acd2e8","players":2,"seats":[{"seat":1,"handle":"aaaaaaaaaaaaaaaa"}],"reason":"regular","created_at":"2026-11-30T12:00:00Z"}
            """), "av")!;

        Assert.Equal(("99999999999999999999999999999992", "99999999999999999999999999999991", 2),
            (v.Id, v.ParentVersionId, v.Seq));
    }

    [Fact]
    public async Task Les_reponses_reelles_du_site_se_lisent_session_open_inventaire_depot_et_whats_new()
    {
        var corps = """
            {"ok":true,"attached":false,"session":{"id":"892c","room":"8c71","players":2,"resume":"state","base_seq":2},"room":"8c71","storage":2,
             "plan":{"adventure":{"id":"7c4b","title":"Kirby (2)","parent_id":"2d88"},"chosen":{"version":"9999","seq":2,"created_at":"2026-11-30T12:00:00Z"},"resume":"fresh_save","host_pick":"bbbb","seats":[{"seat":1,"handle":null,"hero_of":"aaaa"}],"notice":{"code":"branch_fork","params":{"branch":"Branche 2"}},"provisional":true},
             "prep":{"state":"none","deadline_ms":null}}
            """;
        var cabine = new Cabine(r => r.RequestUri!.AbsolutePath.EndsWith("/session/open", StringComparison.Ordinal)
            ? (200, Encoding.UTF8.GetBytes(corps), null)
            : r.RequestUri.AbsolutePath.EndsWith("/copies", StringComparison.Ordinal)
                ? (200, Encoding.UTF8.GetBytes("""{"ok":true,"stored":2,"unknown":1,"pins":["4444"],"wanted":["5555"]}"""), null)
                : (200, Encoding.UTF8.GetBytes("""{"ok":true,"duplicate":false,"holders":["bbbb"],"share":{"to":["aaaa"],"purpose":"share"}}"""), null));
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false) { BaseAddress = new Uri("https://nelfeplay.com") });

        var seance = await client.OuvrirSeanceAsync("av-1", 2, CancellationToken.None);
        Assert.Equal(2, seance!.Storage);
        Assert.True(seance.Plan!.Provisional);
        Assert.Null(seance.Plan.Seats![0].Handle);
        Assert.Equal("aaaa", seance.Plan.Seats[0].HeroOf);

        var rendu = await client.InventaireAsync("av-1", [new AdventureExemplaire("v1", true, false, false, false)], CancellationToken.None);
        Assert.Equal(["4444"], rendu!.Pins);
        Assert.Equal(["5555"], rendu.Wanted);

        var depot = await client.DeposerVersionAsync(new AdventureVersion { Id = "v", Adventure = "av-1", Copy = "local" }, CancellationToken.None);
        Assert.True(depot.Ok);
        Assert.Equal(["bbbb"], depot.Partage!.Holders);
        Assert.Equal(["aaaa"], depot.Partage.Destinataires);
    }

    [Fact]
    public async Task Le_409_update_required_est_rendu_tel_quel_et_le_corps_de_session_open_porte_le_choix_de_branche()
    {
        HttpRequestMessage? vue = null;
        string? corpsEnvoye = null;
        var cabine = new Cabine(r =>
        {
            vue = r;
            corpsEnvoye = r.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return (409, Encoding.UTF8.GetBytes("""{"ok":false,"reason":"update_required"}"""), null);
        });
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false) { BaseAddress = new Uri("https://nelfeplay.com") });

        var seance = await client.OuvrirSeanceAsync("av-1", 3, CancellationToken.None);

        Assert.False(seance!.Ok);
        Assert.Equal("update_required", seance.Reason);
        Assert.DoesNotContain("branch", corpsEnvoye);   // v2.2 : plus de choix de branche, jamais envoye
        Assert.Equal("Your cabinet must be updated to play this adventure", AdventureRefus.Texte("update_required", (_, repli) => repli));
        Assert.NotNull(vue);
    }

    [Fact]
    public void La_borne_annonce_sa_version_d_api_au_site_sans_le_suffixe_de_build()
    {
        Assert.DoesNotContain('+', AdventureSiteClient.VersionAnnoncee);
        Assert.Matches(@"^\d+\.\d+\.\d+", AdventureSiteClient.VersionAnnoncee);
    }

    [Fact]
    public void Le_champ_adventure_du_sondage_est_un_champ_joint_du_suivi_du_site()
        => Assert.Contains(SuiviDuSite.Aventure, SuiviDuSite.ChampsJoints);

    // ── le catalogue : heroes et twin_states ──────────────────────────────────────────────────────

    [Fact]
    public void Le_catalogue_porte_heroes_et_twin_states_et_les_jumelles_ne_sont_admises_que_proven()
    {
        Assert.False(new AdventureSpec().JumellesAdmises);
        Assert.True((new AdventureSpec { TwinStates = "proven" }).JumellesAdmises);
        Assert.False((new AdventureSpec { TwinStates = "unproven" }).JumellesAdmises);
        var spec = JsonSerializer.Deserialize<AdventureSpec>("""{"heroes":true,"twin_states":"proven"}""", Web)!;
        Assert.True(spec.Heroes);
        Assert.True(spec.JumellesAdmises);
    }

    // ── la seance : l'hote applique le plan, l'invite garde sa copie locale ─────────────────────────────────

    private sealed class FauxRetroArch(string etats) : ICommandesRetroArch
    {
        public readonly List<string> Recues = [];

        /// <summary>Les N premiers <c>SAVE_STATE</c> sont perdus sans erreur (banc du lot H : 3 fois sur 5 chez l'hote).</summary>
        public int EnvoisPerdus { get; set; }

        public string Etat { get; set; } = "etat de la partie";

        public Task<string?> DemanderAsync(string commande, CancellationToken ct, int delaiMs = 500)
        {
            Recues.Add(commande);
            return Task.FromResult<string?>(commande.Split(' ')[0] switch
            {
                "GET_STATUS" => "GET_STATUS PLAYING mgba,kirby,crc32=1",
                "GET_CONFIG_PARAM" when commande.EndsWith("savestate_directory", StringComparison.Ordinal) => "GET_CONFIG_PARAM savestate_directory " + etats,
                _ => null,
            });
        }

        public Task EnvoyerAsync(string commande, CancellationToken ct)
        {
            Recues.Add(commande);
            if (commande == "SAVE_STATE" && Recues.Count(c => c == "SAVE_STATE") > EnvoisPerdus)
            {
                Directory.CreateDirectory(etats);
                File.WriteAllText(Path.Combine(etats, "kirby.state"), Etat);
            }

            return Task.CompletedTask;
        }
    }

    private static MultiplayerInstalledGame Kirby(string chemin = "kirby.gba")
        => new(new MultiplayerGame { Id = "gba/kirby", System = "gba", Name = "Kirby", Players = 4 }, chemin, new MultiplayerCore { Core = "mgba_splitscreen" }, "md5kirby");

    private (AdventureSeanceService Service, SimulateurDuSite Site, AdventureStockage Stockage, FauxRetroArch RetroArch, AdventureFileDEnvoi File) UneSeanceV2()
    {
        var stockage = Stockage();
        var site = new SimulateurDuSite();
        var retroarch = new FauxRetroArch(Path.Combine(_racine, "etats"));
        var file = new AdventureFileDEnvoi(stockage);
        var service = new AdventureSeanceService(site, stockage, file, () => retroarch, _ => "coeur-sha", () => _heure);
        service.Stockage = new AdventureStockageService(site, stockage, file, null, _ => "coeur-sha", () => _heure);
        return (service, site, stockage, retroarch, file);
    }

    private AdventureVersion UneVersionLocale(AdventureStockage stockage, string id, int joueurs = 2)
    {
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat " + id));
        var save = stockage.PoserObjet(Encoding.UTF8.GetBytes("save " + id));
        var v = new AdventureVersion { Id = id, Adventure = "av-1", Seq = 4, Players = joueurs, CoreSha256 = "coeur-sha", StateSha256 = etat, SaveSha256 = save, CreatedUtc = _heure.AddHours(-1) };
        stockage.GarderVersion(v);
        return v;
    }

    [Fact]
    public async Task L_hote_reprend_la_version_que_le_plan_choisit_et_ses_versions_portent_branche_parent_copie_locale_et_heros_repris()
    {
        var (service, site, stockage, retroarch, file) = UneSeanceV2();
        // Branche 4 (fourche) : la version choisie est celle de la branche parente, deux joueurs, le remplacant D joue le heros de B.
        UneVersionLocale(stockage, "55555555555555555555555555555555");
        var salle = SalleV2(VueBarriere.Replace("\"state\":\"waiting\"", "\"state\":\"ready\""), D) with
        {
            State = "launching", Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 },
        };

        Assert.True(await service.PreparerAsync(salle, Kirby(), CancellationToken.None));

        var seance = service.De("r1")!;
        Assert.Equal(ModeDeReprise.Etat, seance.Decision.Mode);
        Assert.True(seance.Local);
        Assert.Equal("av-1", seance.Plan!.Adventure!.Id);
        Assert.NotNull(service.DepartDe(salle));
        var version = await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);
        Assert.NotNull(version);
        Assert.Equal("55555555555555555555555555555555", version.ParentVersionId);
        Assert.Equal("local", version.Copy);
        Assert.Equal("made", version.Source);
        Assert.Equal((D, "bbbbbbbbbbbbbbbb"), (version.Seats.Single(p => p.Seat == 2).Handle, version.Seats.Single(p => p.Seat == 2).TakesOver));
        // La version suivante part de celle-ci (la chaine de la branche).
        var suivante = await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);
        Assert.Equal(version.Id, suivante!.ParentVersionId);
        Assert.Equal(2, file.EnAttente.Count);
        Assert.Empty(site.Journal);
        _ = retroarch;
    }

    [Fact]
    public async Task L_hote_dont_la_version_choisie_n_est_pas_arrivee_quitte_au_lieu_de_faire_croire_qu_il_reprend()
    {
        var (service, _, _, _, _) = UneSeanceV2();
        var salle = SalleV2(VueContinue, "bbbbbbbbbbbbbbbb") with { Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 } };

        Assert.False(await service.PreparerAsync(salle, Kirby(), CancellationToken.None));
    }

    [Fact]
    public async Task Une_partie_neuve_decidee_par_le_site_ne_cherche_aucune_version()
    {
        var (service, _, stockage, _, _) = UneSeanceV2();
        UneVersionLocale(stockage, "00000000000000000000000000000001");
        var json = "{\"id\":\"av-1\",\"storage\":2,\"plan\":" + PlanEcheance + ",\"prep\":{\"state\":\"timeout\"},\"relay_requests\":[],\"relay\":[]}";
        var salle = SalleV2(json, "eeeeeeeeeeeeeeee") with { Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 } };

        Assert.True(await service.PreparerAsync(salle, Kirby(), CancellationToken.None));

        Assert.Equal(ModeDeReprise.Neuf, service.De("r1")!.Decision.Mode);
    }

    [Fact]
    public async Task Une_aventure_en_stockage_1_garde_le_chemin_de_la_1_9_237_versions_sans_copie_locale()
    {
        var (service, _, stockage, _, _) = UneSeanceV2();
        UneVersionLocale(stockage, "v-ancienne");
        var salle = Salle1();

        Assert.True(await service.PreparerAsync(salle, Kirby(), CancellationToken.None));

        var seance = service.De("r1")!;
        Assert.False(seance.Local);
        Assert.Null(seance.Plan);
        var v = await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);
        Assert.Null(v!.Copy);
        Assert.DoesNotContain("retroarch.savestate_directory", service.ReglagesDuLanceur(salle, hote: false).Keys);
    }

    private static MultiplayerRoom Salle1()
        => new()
        {
            Room = "r1", Game = "gba/kirby", Content = "md5kirby", State = "launching", Adventure = new MultiplayerAventure { Id = "av-1", Session = "s-77" },
            Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 },
            Players = [new MultiplayerJoueur { Seat = 1, Handle = "j1", You = true }, new MultiplayerJoueur { Seat = 2, Handle = "j2" }],
        };

    [Fact]
    public async Task L_invite_en_stockage_2_garde_sa_copie_locale_dans_le_dossier_netplay_sans_jamais_deposer_au_registre()
    {
        var (service, _, stockage, retroarch, file) = UneSeanceV2();
        var salle = SalleV2(VueContinue, A) with { State = "playing", Launch = new MultiplayerLancement { Role = "guest", Seat = 2, Players = 2 } };

        await service.PreparerInviteAsync(salle, Kirby(), CancellationToken.None);
        var seance = service.De("r1")!;

        Assert.True(seance.Invite);
        Assert.True(Directory.Exists(stockage.DossierNetplayDesSauvegardes("av-1")));
        // RetroArch range le .srm d'un client netplay dans .netplay\ (banc du lot H) : c'est la qu'on le lit.
        File.WriteAllText(Path.Combine(stockage.DossierNetplayDesSauvegardes("av-1"), "kirby.srm"), "sram de l'invite");
        var version = await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);

        Assert.NotNull(version);
        Assert.Equal("twin", version!.Source);
        Assert.Equal(Encoding.UTF8.GetBytes("sram de l'invite"), stockage.LireObjet(version.SaveSha256));
        Assert.Equal(Encoding.UTF8.GetBytes("etat de la partie"), stockage.LireObjet(version.StateSha256));
        Assert.Empty(file.EnAttente);                                      // un invite ne depose jamais
        Assert.Equal("local", version.Copy);
        _ = retroarch;
    }

    [Fact]
    public async Task Un_SAVE_STATE_perdu_est_renvoye_et_la_copie_n_est_jamais_declaree_sauvee_sans_fichier()
    {
        var (service, _, stockage, retroarch, _) = UneSeanceV2();
        var salle = SalleV2(VueContinue, A) with { Launch = new MultiplayerLancement { Role = "guest", Seat = 2, Players = 2 } };
        await service.PreparerInviteAsync(salle, Kirby(), CancellationToken.None);
        retroarch.EnvoisPerdus = 1;

        var version = await service.De("r1")!.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);

        Assert.NotNull(version);
        Assert.Equal(2, retroarch.Recues.Count(c => c == "SAVE_STATE"));

        // Trois envois perdus : jamais « sauve » sur un envoi sans preuve.
        retroarch.EnvoisPerdus = 99;
        File.Delete(Path.Combine(_racine, "etats", "kirby.state"));
        Assert.Null(await service.De("r1")!.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None));
        Assert.Equal(2 + AdventureSauveur.EnvoisMax, retroarch.Recues.Count(c => c == "SAVE_STATE"));
        _ = stockage;
    }

    [Fact]
    public async Task L_invite_en_stockage_1_ne_garde_rien_et_ses_reglages_sont_ceux_d_avant()
    {
        var (service, _, stockage, _, _) = UneSeanceV2();
        var salle = Salle1() with { Launch = new MultiplayerLancement { Role = "guest", Seat = 2, Players = 2 } };

        await service.PreparerInviteAsync(salle, Kirby(), CancellationToken.None);

        Assert.Null(service.De("r1"));
        Assert.False(Directory.Exists(stockage.DossierNetplayDesSauvegardes("av-1")));
    }

    [Fact]
    public void Les_reglages_du_lanceur_de_l_invite_en_stockage_2_posent_le_dossier_d_etats_de_l_aventure_et_jamais_l_etat_de_sortie()
    {
        var (service, _, stockage, _, _) = UneSeanceV2();
        var salle = SalleV2(VueContinue, A);

        var invite = service.ReglagesDuLanceur(salle, hote: false);

        Assert.Equal(stockage.DossierDesEtats("av-1"), invite["retroarch.savestate_directory"]);
        Assert.Equal("false", invite["retroarch.savestate_auto_index"]);
        Assert.Equal("0", invite["retroarch.state_slot"]);
        Assert.Equal("false", invite["retroarch.savestate_auto_save"]);
        Assert.Equal(stockage.DossierDesSauvegardes("av-1"), invite["retroarch.savefile_directory"]);
        // L'hote garde son etat de sortie.
        Assert.Equal("true", service.ReglagesDuLanceur(salle, hote: true)["retroarch.savestate_auto_save"]);
    }

    private (AdventureSeanceService Service, SimulateurDuSite Site, AdventureStockage Stockage, MultiplayerInstalledGame Jeu, string Dossier) SeanceDiabloV2()
    {
        var chemin = Path.Combine(_racine, "resources", "adventure", "catalogue.json");
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllText(chemin, JsonSerializer.Serialize(new
        {
            schema_version = 1,
            revision = "t",
            cores = new Dictionary<string, object>(),
            games = new object[] { new
            {
                id = "devilutionx/diablo", system = "devilutionx", name = "Diablo", family = "coop", players = new { min = 2, max = 4 }, core = "devilutionx_nelfeplay",
                content = new { md5 = new[] { "md5diablo" } },
                identity_file = "devilutionx-nelfeplay/diablo/adventure/player.ini",
                adventure = new { group_save = new { kind = "core_bundle", end_wait_s = 6 }, heroes = true, twin_states = "proven" },
            } },
        }));
        var catalogue = new AdventureCatalogueStore(path: chemin);
        var stockage = Stockage();
        var site = new SimulateurDuSite();
        var file = new AdventureFileDEnvoi(stockage);
        var service = new AdventureSeanceService(site, stockage, file, () => new FauxRetroArch(Path.Combine(_racine, "e")), _ => "coeur-sha", () => _heure, catalogue: catalogue);
        service.Stockage = new AdventureStockageService(site, stockage, file, catalogue, _ => "coeur-sha", () => _heure);
        var jeu = new MultiplayerInstalledGame(Assert.Single(catalogue.Entrees(out _)).Jeu, Path.Combine(_racine, "roms", "diablo.game"), new MultiplayerCore { Core = "devilutionx_nelfeplay" }, "md5diablo");
        return (service, site, stockage, jeu, Path.Combine(stockage.DossierDesSauvegardes("av-1"), "devilutionx-nelfeplay", "diablo", "adventure"));
    }

    private static byte[] FichierDeGroupe(string charge) => Encoding.ASCII.GetBytes("NPAZ" + new string('.', 60) + charge);

    [Fact]
    public void Le_catalogue_de_Diablo_porte_heroes_et_twin_states()
    {
        var (_, _, _, jeu, _) = SeanceDiabloV2();
        Assert.Equal("devilutionx/diablo", jeu.Game.Id);
        var spec = new AdventureCatalogueStore(path: Path.Combine(_racine, "resources", "adventure", "catalogue.json")).Entrees(out _).Single().Spec;
        Assert.True(spec.Heroes);
        Assert.True(spec.JumellesAdmises);
    }

    [Fact]
    public async Task Diablo_hote_d_une_fourche_pose_la_tete_de_la_parente_ecrit_le_roster_et_n_efface_jamais_la_copie_de_la_parente()
    {
        var (service, _, stockage, jeu, dossier) = SeanceDiabloV2();
        var octets = FichierDeGroupe("monde de la parente");
        var sha = stockage.PoserObjet(octets);
        stockage.GarderVersion(new AdventureVersion { Id = "55555555555555555555555555555555", Adventure = "av-1", Seq = 5, Players = 2, StateSha256 = sha, CoreSha256 = "coeur-sha", CreatedUtc = _heure });
        var salle = SalleV2(VueBarriere, D, "devilutionx/diablo") with { Content = "md5diablo", Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 } };

        Assert.True(await service.PreparerAsync(salle, jeu, CancellationToken.None));

        Assert.Equal(octets, File.ReadAllBytes(Path.Combine(dossier, "group.npa")));
        Assert.Equal(octets, stockage.LireObjet(sha));                          // la copie locale de la parente reste intacte
        using var roster = JsonDocument.Parse(File.ReadAllText(Path.Combine(dossier, "roster.json")));
        Assert.True(roster.RootElement.GetProperty("fork").GetBoolean());
        Assert.Equal("av-1", roster.RootElement.GetProperty("branch").GetString());
        Assert.Equal(2, roster.RootElement.GetProperty("occupied").GetArrayLength());
        Assert.Equal(ModeDeReprise.Groupe, service.De("r1")!.Decision.Mode);
    }

    [Fact]
    public async Task Diablo_invite_range_en_pile_locale_le_fichier_que_le_coeur_lui_envoie_sans_le_deposer()
    {
        var (service, _, stockage, jeu, dossier) = SeanceDiabloV2();
        Directory.CreateDirectory(dossier);
        File.WriteAllBytes(Path.Combine(dossier, "group.npa"), FichierDeGroupe("ancien"));
        var salle = SalleV2(VueContinue, A, "devilutionx/diablo") with { Content = "md5diablo", Launch = new MultiplayerLancement { Role = "guest", Seat = 2, Players = 2 } };

        await service.PreparerInviteAsync(salle, jeu, CancellationToken.None);
        var seance = service.De("r1")!;
        Assert.NotNull(seance.Groupe);
        Assert.Null(service.UnTourDuGroupe(seance, AdventureRaisons.Reguliere));      // le fichier d'avant n'est pas un changement

        var recu = FichierDeGroupe("recu par le netplay");
        File.WriteAllBytes(Path.Combine(dossier, "group.npa"), recu);
        Assert.Null(service.UnTourDuGroupe(seance, AdventureRaisons.Reguliere));      // vu une premiere fois
        var version = service.UnTourDuGroupe(seance, AdventureRaisons.Reguliere);     // vu deux fois : copie locale

        Assert.NotNull(version);
        Assert.Equal("received", version!.Source);
        Assert.Equal(recu, stockage.LireObjet(version.StateSha256));
        Assert.Empty(new AdventureFileDEnvoi(stockage).EnAttente);
    }

    [Fact]
    public void Les_refus_du_site_v2_ont_leur_texte_de_repli()
    {
        foreach (var raison in new[] { "update_required", "version_not_found", "storage_v2" })
        {
            Assert.NotEqual(AdventureRefus.Texte("other", (_, repli) => repli), AdventureRefus.Texte(raison, (_, repli) => repli));
            Assert.Equal("adventure.refused." + raison, AdventureRefus.Cle(raison));
        }
    }

    // ── v2.2 : DUPLICATION ET COPIE AUTOMATIQUE ───────────────────────────────────────────────────

    [Fact]
    public void Une_copie_reprend_le_meme_version_ref_sans_copier_d_objet_et_l_originale_ne_bouge_pas()
    {
        var s = Stockage();
        var etat = s.PoserObjet(Encoding.UTF8.GetBytes("etat de l'originale"));
        s.GarderVersion(new AdventureVersion { Id = "v7", Adventure = "orig", StateSha256 = etat, Seq = 7, CreatedUtc = _heure });
        var objetsAvant = Directory.GetFiles(s.DossierDesObjets).Length;

        Assert.True(s.AdopterDeLaParente("copie", "orig", "v7"));
        Assert.True(s.AdopterDeLaParente("copie", "orig", "v7"));                    // rejouable

        var chezLaCopie = Assert.Single(s.Versions("copie"));
        Assert.Equal(("v7", "copie", etat), (chezLaCopie.Id, chezLaCopie.Adventure, chezLaCopie.StateSha256));
        Assert.Equal("orig", Assert.Single(s.Versions("orig")).Adventure);
        Assert.Equal(objetsAvant, Directory.GetFiles(s.DossierDesObjets).Length);
        Assert.False(s.AdopterDeLaParente("copie", "orig", "inconnue"));
        Assert.False(s.AdopterDeLaParente("copie", "copie", "v7"));
        Assert.False(s.AdopterDeLaParente("copie", "../x", "v7"));
    }

    [Fact]
    public async Task L_hote_d_une_copie_automatique_reprend_la_derniere_sauvegarde_de_l_originale_et_depose_sur_l_id_de_la_copie()
    {
        var (service, _, stockage, _, file) = UneSeanceV2();
        var etat = stockage.PoserObjet(Encoding.UTF8.GetBytes("etat 5"));
        var save = stockage.PoserObjet(Encoding.UTF8.GetBytes("save 5"));
        // La version n'existe QUE chez l'originale (autre aventure, memes objets) : la copie la range chez elle.
        stockage.GarderVersion(new AdventureVersion { Id = "55555555555555555555555555555555", Adventure = "77777777777777777777777777777777", Seq = 5, Players = 2, CoreSha256 = "coeur-sha", StateSha256 = etat, SaveSha256 = save, CreatedUtc = _heure });
        var salle = SalleV2(VueBarriere.Replace("\"state\":\"waiting\"", "\"state\":\"ready\""), D) with { State = "launching", Launch = new MultiplayerLancement { Role = "host", Seat = 1, Players = 2 } };

        Assert.True(await service.PreparerAsync(salle, Kirby(), CancellationToken.None));

        var seance = service.De("r1")!;
        Assert.Equal("av-1", seance.Aventure.Id);                                          // la copie, pas l'originale
        var version = await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, CancellationToken.None);
        Assert.Equal("av-1", version!.Adventure);                                          // jamais un depot sur l'id de l'originale (403 not_host)
        Assert.Equal("55555555555555555555555555555555", version.ParentVersionId);
        Assert.Equal(2, seance.Plan!.Chosen!.Seq);                                         // base_seq de la copie : celui du plan, pas le seq de l'originale
        Assert.Single(file.EnAttente);
        Assert.Single(stockage.Versions("77777777777777777777777777777777"));              // l'originale n'a rien recu
    }

    [Fact]
    public async Task Une_copie_impossible_ne_lance_rien_dans_l_originale_la_salle_attend()
    {
        var (service, site, _, _, _) = UneSeanceV2();
        var json = "{\"id\":\"av-1\",\"storage\":2,\"plan\":{\"notice\":{\"code\":\"copy_failed\",\"params\":{\"reason\":\"full\"}},\"copy_refused\":\"full\",\"seats\":[],\"resume\":\"fresh\"},\"prep\":{\"state\":\"blocked\"},\"relay_requests\":[],\"relay\":[]}";
        var salle = SalleV2(json, D);

        await service.Stockage!.SurLEtatAsync(Etat(salle));
        Assert.Empty(site.Pretes);                                                         // l'hote ne repond rien : pas de plan definitif
    }

    [Fact]
    public async Task Le_client_duplique_par_la_route_du_site_et_lit_la_copie_et_son_origine()
    {
        string? chemin = null;
        string? corps = null;
        var cabine = new Cabine(r =>
        {
            chemin = r.RequestUri!.AbsolutePath;
            corps = r.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return (200, Encoding.UTF8.GetBytes("""{"ok":true,"duplicate":false,"adventure":{"id":"490d6867c35497a159599fa7c40596c1","storage":2,"parent":{"id":"77777777777777777777777777777777","title":"Kirby test"},"title":"Kirby test (5)","state":"draft","places":4}}"""), null);
        });
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false) { BaseAddress = new Uri("https://nelfeplay.com") });

        var (copie, raison) = await client.DupliquerAsync("77777777777777777777777777777777", null, CancellationToken.None);

        Assert.Null(raison);
        Assert.EndsWith("/api/v1/agent/adventure/77777777777777777777777777777777/duplicate", chemin);
        Assert.Contains("client_ref", corps);
        Assert.Equal(("Kirby test (5)", "Kirby test", "77777777777777777777777777777777"), (copie!.Name, copie.Parent!.Title, copie.Parent.Id));
        Assert.True(copie.EstUnBrouillon);
    }

    [Fact]
    public async Task Une_duplication_refusee_rend_la_raison_du_site()
    {
        var cabine = new Cabine(_ => (409, Encoding.UTF8.GetBytes("""{"ok":false,"reason":"no_version"}"""), null));
        var client = new AdventureSiteClient(() => new HttpClient(cabine, disposeHandler: false) { BaseAddress = new Uri("https://nelfeplay.com") });

        var (copie, raison) = await client.DupliquerAsync("a", null, CancellationToken.None);

        Assert.Null(copie);
        Assert.Equal("no_version", raison);
    }

    [Fact]
    public void La_liste_du_panneau_dit_copie_de_X_pour_une_copie_et_rien_pour_une_originale()
    {
        var originale = new AdventureInfo { Id = "o", Game = "g", Name = "Kirby" };
        var copie = originale with { Id = "c", Name = "Kirby (2)", Parent = new AdventureParente { Id = "o", Title = "Kirby" } };

        var lignes = AdventureLancement.LesLignes([originale, copie], "g", _ => "USA", "m");

        Assert.Null(lignes.Single(l => l.Id == "o").CopieDe);
        Assert.Equal("Kirby", lignes.Single(l => l.Id == "c").CopieDe);
    }

    [Fact]
    public void Le_player_ini_d_une_copie_donne_l_id_de_la_copie_et_celui_de_l_originale_et_une_originale_sans_parent()
    {
        var copie = Vue(VueBarriere).Plan!;
        var ini = AdventureDiabloBranches.LignesDeLaBranche(copie, D);
        Assert.Contains("branch=av-1\n", ini);
        Assert.Contains("parent_branch=77777777777777777777777777777777\n", ini);
        Assert.DoesNotContain("parent_branch", AdventureDiabloBranches.LignesDeLaBranche(Vue(VueContinue).Plan!, "bbbbbbbbbbbbbbbb"));
    }
}

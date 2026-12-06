using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.Scoring;
using RetroBat.Api.Speedrun;
using RetroBat.Domain.Events;
using RetroBat.Domain.Models;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// LA SESSION DE SPEEDRUN SUR LA BORNE (prototype Sonic, lot S3) : tentatives successives, etats publies au HUD,
/// relance, abandon, commandes idempotentes, puis le service branche sur un bus et un RetroArch d'essai. Les
/// frames sont celles de Green Hill 1 mesurees le 20/10 (timer a 909, main au joueur a 934, panneau a 3754, fin
/// d'acte a 3878).
/// </summary>
public class SpeedrunSessionTests
{
    private static readonly Reglement GreenHill1 = Reglement.Lire(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Reglements", "sonic-the-hedgehog.green-hill-1.json")));

    private static Signal S(long frame, string action, string adresse, int valeur, long? horloge = null)
        => Signal.Depuis(frame, action, adresse, valeur, horloge ?? 1_000_000 + (long)(frame * 1000 / 59.922743));

    private static void Image(SessionSpeedrun s, params Signal[] signaux) => s.RecevoirImage(signaux);

    /// <summary>Ecran titre, conditions de depart relevees, carton du titre, timer, main au joueur.</summary>
    private static void Partir(SessionSpeedrun s, long decalage = 0)
    {
        Image(s, S(decalage + 500, "TITLE_SCREEN", "0x00F601", 0x04));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(decalage + 905, "GAME_PLAYING", "0x00F601", 0x8C));
        Image(s, S(decalage + 909, "GENERAL_TIMER", "0x00FE1F", 1));
        Image(s, S(decalage + 934, "GAME_PLAYING", "0x00F601", 0x0C));
    }

    private static void Finir(SessionSpeedrun s, long decalage = 0)
    {
        for (var sec = 1; sec <= 47; sec++) Image(s, S(decalage + 909 + 60 * sec, "LEVEL_TIMER", "0x00FE25", sec));
        Image(s, S(decalage + 3754, "GENERAL_TIMER", "0x00FE1F", 0));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(decalage + 3878, "LEVEL_CLEAR", "0x00F7CD", 1));
    }

    private static int _ids;

    private static SessionSpeedrun Nouvelle() => new(GreenHill1.ChallengeId, GreenHill1,
        () => "id" + Interlocked.Increment(ref _ids).ToString(CultureInfo.InvariantCulture));

    [Fact]
    public void Le_joueur_est_prevenu_une_fois_que_le_defi_est_pret()
    {
        var s = Nouvelle();
        Image(s, S(500, "TITLE_SCREEN", "0x00F601", 0x04));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(501, "TITLE_SCREEN", "0x00F601", 0x04));
        Assert.Equal("speedrun.msg.ready", Assert.Single(s.PrendreLesMessages()).Cle);
        s.Commander(new CommandeSpeedrun("r1", s.SessionId, "run.restart", false, null), out _);
        s.RelanceFaite();
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(600, "TITLE_SCREEN", "0x00F601", 0x04));
        Assert.Empty(s.PrendreLesMessages());
    }

    [Fact]
    public void L_arrivee_dit_le_temps_le_meilleur_temps_et_le_classement_a_la_fermeture()
    {
        var s = Nouvelle();
        Partir(s);
        Finir(s);
        var premier = s.PrendreLesMessages().Last();
        Assert.Equal("speedrun.msg.finish_best", premier.Cle);
        Assert.Equal(("time", "0:47.48"), Assert.Single(premier.Valeurs));

        s.MeilleurTemps = 2000;
        Partir(s, 4000);
        Finir(s, 4000);
        var second = s.PrendreLesMessages().Last();
        Assert.Equal("speedrun.msg.finish", second.Cle);
        Assert.Contains(second.Valeurs, v => v.Nom == "best" && v.Valeur == "0:33.38");
        Assert.Equal(2000, s.MeilleurTemps);
        // (10/11) le fantome part du temps de CETTE arrivee, jamais du meilleur temps du journal (Green Hill 1 : un 35.78 range
        // sous le 32.13 du joueur, puis son 34.24 refuse)
        Assert.NotNull(s.DerniereArrivee);
        Assert.NotEqual(2000, s.DerniereArrivee!.Value.Images);
    }

    [Fact]
    public void Une_tentative_ratee_ou_annulee_le_dit_au_joueur()
    {
        var s = Nouvelle();
        Partir(s);
        s.PrendreLesMessages();
        Image(s, S(1500, "LOSE_LIFE", "0x00FE13", 2));
        Assert.Equal("speedrun.msg.failed", Assert.Single(s.PrendreLesMessages()).Cle);

        Partir(s, 2000);
        s.PrendreLesMessages();
        Image(s, S(3500, "PAUSE_ON", "0x00F63A", 1));
        Assert.Equal("speedrun.msg.voided_pause", Assert.Single(s.PrendreLesMessages()).Cle);
    }

    private static readonly EntreeDeLIndex EntreeGH1 = new("ch-sonic-green-hill-1-v1", new string('a', 64), null);

    private static JsonObject PasseportDePartie() => new()
    {
        ["game"] = new JsonObject { ["ruleset"] = "1cc", ["profile_version"] = 3, ["profile_document_sha256"] = new string('b', 64), ["manifest_commit"] = "abc" },
        ["metric"] = new JsonObject { ["type"] = "score" },
    };

    [Fact]
    public void Seul_le_meilleur_temps_classable_du_lancement_se_garde_et_une_seule_fois()
    {
        var s = Nouvelle();
        Partir(s);
        Finir(s);
        Partir(s, 4000);
        for (var sec = 1; sec <= 45; sec++) Image(s, S(4000 + 909 + 60 * sec, "LEVEL_TIMER", "0x00FE25", sec));
        Image(s, S(4000 + 3634, "GENERAL_TIMER", "0x00FE1F", 0));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(4000 + 3758, "LEVEL_CLEAR", "0x00F7CD", 1));

        var meilleure = s.PrendreLaMeilleure();
        Assert.Equal(2725, meilleure?.Resultat.FramesOfficielles);
        Assert.Equal(2, meilleure?.Numero);
        Assert.Null(s.PrendreLaMeilleure());
    }

    [Fact]
    public void Le_passeport_cite_le_reglement_et_porte_les_deux_chronos_sans_decimal()
    {
        var s = Nouvelle();
        Partir(s);
        Finir(s);
        var t = s.PrendreLaMeilleure()!;

        var p = PasseportDePartie();
        PasseportDeDefi.Appliquer(p, PasseportDeDefi.Decrire(GreenHill1, t), EntreeGH1);

        Assert.Equal("ch-sonic-green-hill-1-v1", (string?)p["game"]?["ruleset"]);
        Assert.Equal(1, (int?)p["game"]?["profile_version"]);
        Assert.Equal(new string('a', 64), (string?)p["game"]?["profile_document_sha256"]);
        Assert.Equal("abc", (string?)p["game"]?["manifest_commit"]);
        Assert.Equal("time", (string?)p["metric"]?["type"]);
        Assert.Equal("2845", (string?)p["metric"]?["value"]);
        Assert.Equal("lower_better", (string?)p["metric"]?["ranking_direction"]);

        var c = p["challenge"]!;
        Assert.Equal("sonic-the-hedgehog.green-hill-1", (string?)c["challenge_id"]);
        Assert.Equal(2845, (long?)c["timing"]?["aligned"]?["frames"]);
        Assert.Equal(909, (long?)c["timing"]?["aligned"]?["start_frame"]);
        Assert.Equal(934, (long?)c["timing"]?["independent"]?["start_frame"]);
        Assert.Equal(59922743, (long?)c["timing"]?["frame_rate_e6"]);
        Assert.Equal("ch-sonic-green-hill-1-v1", (string?)c["boards"]?[0]);

        var points = p["progression"]!["checkpoints"]!.AsArray();
        Assert.Equal("run_start", (string?)points[0]?["event"]);
        Assert.Equal("game_end", (string?)points[^1]?["event"]);
        Assert.Equal("2845", (string?)points[^1]?["metric"]);
        Assert.Equal(Crypto.Sha256Hex(Jcs.CanonicalBytes(points)), (string?)p["progression"]?["checkpoints_digest"]);
        // L'horloge borne le meme intervalle que le chrono officiel (909 a 3754) : le site la confronte aux frames a 1 s pres.
        Assert.InRange((long?)c["timing"]?["clock_ms"] ?? 0, 2845 * 1000 / 59.922743 - 20, 2845 * 1000 / 59.922743 + 20);
        Assert.Equal((long?)c["timing"]?["clock_ms"], (long?)p["timing"]?["monotonic_ms"]);

        // Le JCS refuse un decimal : ceci leverait s'il en restait un.
        Assert.NotEmpty(Jcs.CanonicalBytes(p));
    }

    [Theory]
    [InlineData("""{"resets":4,"save_state_loads":0,"cheats":0}""", null)]
    [InlineData("""{"resets":0,"save_state_loads":2}""", "save_state_loads")]
    [InlineData("""{"fast_forward":1}""", "fast_forward")]
    public void Un_lancement_sali_se_reconnait_au_bilan_et_la_relance_ne_salit_pas(string session, string? attendu)
        => Assert.Equal(attendu, PasseportDeDefi.Salissure(session));

    [Fact]
    public void L_index_du_site_donne_le_ruleset_et_l_empreinte_du_defi()
    {
        const string Index = """{"ok":true,"schema_version":1,"revision":"sha256:x","challenges":[{"challenge_id":"a.b","version":2,"ruleset":"ch-a-v2","document_sha256":"ff","mem_sha256":"00"}]}""";
        Assert.Equal(new EntreeDeLIndex("ch-a-v2", "ff", "00"), PasseportDeDefi.Lire(Index, "a.b", 2));
        Assert.Null(PasseportDeDefi.Lire(Index, "a.b", 1));
        Assert.Null(PasseportDeDefi.Lire(Index, "z", 2));
    }

    [Fact]
    public void Le_verdict_se_dit_en_temps()
    {
        var s = Nouvelle();
        Partir(s);
        Finir(s);
        var p = PasseportDePartie();
        PasseportDeDefi.Appliquer(p, PasseportDeDefi.Decrire(GreenHill1, s.PrendreLaMeilleure()!), EntreeGH1);
        Assert.Equal("Défi : 0:47.48 classé, 9e", PasseportDeDefi.TexteDuVerdict(p, "published", 9, ""));
        Assert.Equal("Défi : 0:47.48 classé, 1er", PasseportDeDefi.TexteDuVerdict(p, "published", 1, ""));
        // dans la langue de la borne (05/11)
        Assert.Equal("Challenge: 0:47.48 ranked 1st", PasseportDeDefi.TexteDuVerdict(p, "published", 1, "", "en_US"));
        Assert.Equal("Challenge: 0:47.48 ranked 12th", PasseportDeDefi.TexteDuVerdict(p, "published", 12, "", "en"));
        Assert.Equal("Challenge: 0:47.48 ranked 23rd", PasseportDeDefi.TexteDuVerdict(p, "published", 23, "", "en"));
        Assert.Equal("Desafío: 0:47.48 clasificado, puesto 3", PasseportDeDefi.TexteDuVerdict(p, "published", 3, "", "es"));
        Assert.StartsWith("Défi : 0:47.48 non classé", PasseportDeDefi.TexteDuVerdict(p, "refused", null, "raison"));
    }

    [Fact]
    public void Le_reglement_embarque_de_Green_Hill_1_ne_cite_que_des_lignes_du_MEM_certifie()
    {
        Assert.Equal(1, GreenHill1.Version);
        Assert.Equal(["genesis_plus_gx"], GreenHill1.Coeurs);
        var dossier = Path.Combine(AppContext.BaseDirectory, "Reglements");
        var v2 = Reglement.Lire(File.ReadAllText(Path.Combine(dossier, "sonic-the-hedgehog.green-hill-1.v2.json")));
        Assert.Equal(2, v2.Version);
        Assert.Empty(v2.VerifierContre(File.ReadAllBytes(Path.Combine(dossier, "sonic-the-hedgehog.MEM"))));

        var v3 = Reglement.Lire(File.ReadAllText(Path.Combine(dossier, "sonic-the-hedgehog.green-hill-1.v3.json")));
        Assert.Equal(3, v3.Version);
        Assert.Empty(v3.VerifierContre(File.ReadAllBytes(MemCertifie())));
    }

    [Fact]
    public void Une_tentative_passe_par_IDLE_ARMED_RUNNING_puis_FINISHED_et_publie_ses_evenements()
    {
        var s = Nouvelle();
        Assert.Equal(SessionSpeedrun.Idle, s.Etat);
        Image(s, S(500, "TITLE_SCREEN", "0x00F601", 0x04));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Assert.Equal(SessionSpeedrun.Armed, s.Etat);
        Image(s, S(905, "GAME_PLAYING", "0x00F601", 0x8C));
        var timer = S(909, "GENERAL_TIMER", "0x00FE1F", 1);
        Image(s, timer);
        Assert.Equal(SessionSpeedrun.Running, s.Etat);
        var depart = s.Instantane().Depart;
        Assert.Equal(909, depart?.Frame);
        Assert.Equal(timer.HorlogeMs, depart?.HorlogeMs);
        Assert.Equal(59.922743, depart?.Cadence);

        Image(s, S(934, "GAME_PLAYING", "0x00F601", 0x0C));
        Finir(s);
        Assert.Equal(SessionSpeedrun.Finished, s.Etat);
        var snap = s.Instantane();
        Assert.Equal(2845, snap.Officiel?.Frames);
        Assert.False(snap.Officiel?.Provisoire);
        Assert.Equal("0:47.48", snap.Officiel?.Affichage);
        Assert.Equal(2944, snap.Demonstration?.Independant?.Frames);
        Assert.Equal("ok", snap.Demonstration?.Controle);
        Assert.Equal(2845, s.MeilleurTemps);

        var types = s.PrendreLesEvenements().Select(e => e.Type).ToList();
        Assert.Equal(["speedrun.state", "speedrun.started", "speedrun.finish.provisional", "speedrun.attempt.ended"], types);
        Assert.Single(s.PrendreLesCloses());
    }

    [Fact]
    public void La_sequence_croit_a_chaque_evenement()
    {
        var s = Nouvelle();
        Partir(s);
        Finir(s);
        var sequences = s.PrendreLesEvenements().Select(e => e.Sequence).ToList();
        Assert.Equal(Enumerable.Range(1, sequences.Count).Select(i => (long)i), sequences);
        Assert.Equal(sequences[^1], s.Instantane().Sequence);
    }

    [Fact]
    public void A_l_arrivee_provisoire_le_HUD_recoit_un_temps_provisoire()
    {
        var s = Nouvelle();
        Partir(s);
        for (var sec = 1; sec <= 47; sec++) Image(s, S(909 + 60 * sec, "LEVEL_TIMER", "0x00FE25", sec));
        Image(s, S(3754, "GENERAL_TIMER", "0x00FE1F", 0));
        var snap = s.Instantane();
        Assert.Equal(SessionSpeedrun.Running, snap.Etat);
        Assert.Equal(2845, snap.Officiel?.Frames);
        Assert.True(snap.Officiel?.Provisoire);
    }

    [Fact]
    public void Une_tentative_close_reste_affichee_jusqu_au_depart_suivant()
    {
        var s = Nouvelle();
        Partir(s);
        var premiere = s.AttemptId;
        Image(s, S(2000, "LOSE_LIFE", "0x00FE13", 2));
        Assert.Equal(SessionSpeedrun.Invalid, s.Etat);
        Assert.Equal("LOSE_LIFE", s.Instantane().Cause);

        // La reprise de l'acte apres la mort : zone et acte deja connus, la tentative suivante attend en coulisse.
        Image(s, S(2300, "GAME_PLAYING", "0x00F601", 0x8C));
        Assert.Equal(SessionSpeedrun.Invalid, s.Etat);
        Assert.Equal(premiere, s.AttemptId);
        Assert.Contains(0xFE10L, s.AdressesInconnues);
        Assert.DoesNotContain(0xF601L, s.AdressesInconnues);
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(2304, "GENERAL_TIMER", "0x00FE1F", 1));
        Assert.Equal(SessionSpeedrun.Running, s.Etat);
        Assert.NotEqual(premiere, s.AttemptId);
        Assert.Equal(2, s.Numero);
        Assert.Equal(2304, s.Instantane().Depart?.Frame);
    }

    [Fact]
    public void Relancer_pendant_un_run_demande_confirmation_puis_ouvre_une_tentative_neuve()
    {
        var s = Nouvelle();
        Partir(s);
        var avant = s.AttemptId;

        var sans = s.Commander(new CommandeSpeedrun("r1", s.SessionId, SessionSpeedrun.ActionRelancer), out var effet);
        Assert.Equal(("rejected", "confirm_required"), (sans.Statut, sans.Raison));
        Assert.Equal(EffetDemande.Aucun, effet);

        var avec = s.Commander(new CommandeSpeedrun("r2", s.SessionId, SessionSpeedrun.ActionRelancer, Confirme: true), out effet);
        Assert.Equal("pending", avec.Statut);
        Assert.Equal(SessionSpeedrun.Restarting, avec.Etat);
        Assert.Equal(EffetDemande.Relancer, effet);

        // La meme demande rend la meme reponse, sans rien refaire ; une autre trouve la relance en cours.
        Assert.Same(avec, s.Commander(new CommandeSpeedrun("r2", s.SessionId, SessionSpeedrun.ActionRelancer, Confirme: true), out effet));
        Assert.Equal(EffetDemande.Aucun, effet);
        var autre = s.Commander(new CommandeSpeedrun("r3", s.SessionId, SessionSpeedrun.ActionRelancer, Confirme: true), out effet);
        Assert.Equal(("rejected", "restart_in_progress"), (autre.Statut, autre.Raison));

        // Pendant la relance, le flux du jeu ne compte pour personne.
        Image(s, S(3000, "GENERAL_TIMER", "0x00FE1F", 1));
        Assert.Equal(SessionSpeedrun.Restarting, s.Etat);

        s.RelanceFaite();
        Assert.Equal(SessionSpeedrun.Idle, s.Etat);
        Assert.NotEqual(avant, s.AttemptId);
        var close = Assert.Single(s.PrendreLesCloses());
        Assert.Equal((avant, EtatTentative.Abandonnee, "restart"), (close.AttemptId, close.Resultat.Etat, close.Resultat.Cause));
        Assert.Contains(s.PrendreLesEvenements(), e => e.Type == "speedrun.attempt.opened");

        Partir(s, decalage: 10_000);
        Assert.Equal(SessionSpeedrun.Running, s.Etat);
    }

    [Fact]
    public void Relancer_avant_le_depart_est_immediat_et_n_ecrit_rien_au_journal()
    {
        var s = Nouvelle();
        Image(s, S(500, "TITLE_SCREEN", "0x00F601", 0x04));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        var r = s.Commander(new CommandeSpeedrun("r1", s.SessionId, SessionSpeedrun.ActionRelancer), out var effet);
        Assert.Equal("pending", r.Statut);
        Assert.Equal(EffetDemande.Relancer, effet);
        s.RelanceFaite();
        Assert.Empty(s.PrendreLesCloses());
        Assert.DoesNotContain(s.PrendreLesEvenements(), e => e.Type == "speedrun.attempt.ended");
    }

    [Fact]
    public void Une_relance_que_RetroArch_ne_recoit_pas_est_dite()
    {
        var s = Nouvelle();
        s.Commander(new CommandeSpeedrun("r1", s.SessionId, SessionSpeedrun.ActionRelancer), out _);
        s.RelanceEchouee("retroarch_unreachable");
        Assert.Equal(SessionSpeedrun.Idle, s.Etat);
        Assert.Contains(s.PrendreLesEvenements(), e => e.Type == "speedrun.restart.failed");
    }

    [Fact]
    public void Abandonner_ne_vaut_que_pendant_un_run_et_avec_confirmation()
    {
        var s = Nouvelle();
        var avant = s.Commander(new CommandeSpeedrun("a1", s.SessionId, SessionSpeedrun.ActionAbandonner, Confirme: true), out _);
        Assert.Equal(("rejected", "no_attempt_running"), (avant.Statut, avant.Raison));

        Partir(s);
        var sans = s.Commander(new CommandeSpeedrun("a2", s.SessionId, SessionSpeedrun.ActionAbandonner), out _);
        Assert.Equal("confirm_required", sans.Raison);
        var ok = s.Commander(new CommandeSpeedrun("a3", s.SessionId, SessionSpeedrun.ActionAbandonner, Confirme: true), out var effet);
        Assert.Equal(("accepted", SessionSpeedrun.Aborted), (ok.Statut, ok.Etat));
        Assert.Equal(EffetDemande.Aucun, effet);
        Assert.Equal("abandoned", Assert.Single(s.PrendreLesCloses()).Resultat.Cause);
    }

    [Fact]
    public void Une_commande_d_une_session_perimee_ou_d_entrainement_est_refusee()
    {
        var s = Nouvelle();
        Assert.Equal("stale_session", s.Commander(new CommandeSpeedrun("c1", "ancienne", SessionSpeedrun.ActionRelancer), out _).Raison);
        Assert.Equal("ranked_challenge", s.Commander(new CommandeSpeedrun("c2", s.SessionId, "run.split"), out _).Raison);
        Assert.Equal("ranked_challenge", s.Commander(new CommandeSpeedrun("c3", s.SessionId, "run.pause"), out _).Raison);
        Assert.Equal("unknown_action", s.Commander(new CommandeSpeedrun("c4", s.SessionId, "run.teleport"), out _).Raison);
        Assert.All(s.ActionsPermises().Where(a => SessionSpeedrun.ActionsDEntrainement.Contains(a.Action)), a => Assert.False(a.Permise));
    }

    [Fact]
    public void Seul_le_meilleur_temps_du_joueur_se_compare_avant_S4()
    {
        var s = Nouvelle();
        Assert.Equal("accepted", s.Commander(new CommandeSpeedrun("k1", s.SessionId, SessionSpeedrun.ActionComparaison, Argument: "pb"), out _).Statut);
        Assert.Equal("not_available_yet", s.Commander(new CommandeSpeedrun("k2", s.SessionId, SessionSpeedrun.ActionComparaison, Argument: "record"), out _).Raison);
        Assert.Equal("unknown_comparison", s.Commander(new CommandeSpeedrun("k3", s.SessionId, SessionSpeedrun.ActionComparaison, Argument: "x"), out _).Raison);
    }

    [Fact]
    public void Le_snapshot_parle_le_contrat_du_HUD()
    {
        var s = Nouvelle();
        Partir(s);
        var json = JsonSerializer.Serialize(s.Instantane(), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        foreach (var champ in new[] { "sessionId", "attemptId", "state", "sequence", "start", "official", "splits", "comparisons", "allowedActions" })
            Assert.True(r.TryGetProperty(champ, out _), champ);
        Assert.Equal("RUNNING", r.GetProperty("state").GetString());
        var relancer = r.GetProperty("allowedActions").EnumerateArray().First(a => a.GetProperty("action").GetString() == "run.restart");
        Assert.True(relancer.GetProperty("allowed").GetBoolean());
        Assert.True(relancer.GetProperty("confirm").GetBoolean());
    }

    [Theory]
    [InlineData("[21:15:30.250] [ADDR:0x00FE1F] [VAL:0x01] [UDP_OUT] ...", "2026-10-29T21:16:00+01:00", "2026-10-29T21:15:30.250+01:00")]
    [InlineData("[23:59:59.900] [ADDR:0x00FE1F] ...", "2026-10-30T00:00:00.100+01:00", "2026-10-29T23:59:59.900+01:00")]
    [InlineData(null, "2026-10-29T12:00:00+01:00", "2026-10-29T12:00:00+01:00")]
    public void L_horloge_d_un_evenement_est_celle_de_son_emission_par_le_wrapper(string? ligne, string maintenant, string attendu)
    {
        Assert.Equal(DateTimeOffset.Parse(attendu, CultureInfo.InvariantCulture).ToUnixTimeMilliseconds(),
            SpeedrunSessionService.HorlogeDeLaLigne(ligne, DateTimeOffset.Parse(maintenant, CultureInfo.InvariantCulture)));
    }

    /// <summary>
    /// Un RetroArch d'essai : READ_CORE_RAM rend la valeur donnee, 0 sinon ; GET_STATUS rend le statut pose (rien par
    /// defaut), PAUSE_TOGGLE le remet en jeu ; les commandes envoyees sont notees.
    /// </summary>
    private sealed class RetroArchDEssai(IReadOnlyDictionary<long, int>? valeurs = null) : ICommandesRetroArch
    {
        public List<string> Envoyees { get; } = new();

        public string? Statut { get; set; }

        /// <summary>Le joueur tient la touche pause : l'appui virtuel de PAUSE_TOGGLE ne fait rien.</summary>
        public bool PauseTenue { get; set; }

        public Task<string?> DemanderAsync(string commande, CancellationToken ct, int delaiMs = 500)
        {
            if (commande == "GET_STATUS") return Task.FromResult(Statut);
            var m = commande.Split(' ');
            if (m[0] != "READ_CORE_RAM") return Task.FromResult<string?>(null);
            var valeur = valeurs?.GetValueOrDefault(long.Parse(m[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture)) ?? 0;
            return Task.FromResult<string?>($"READ_CORE_RAM {m[1]} {valeur:X2}");
        }

        public Task EnvoyerAsync(string commande, CancellationToken ct)
        {
            lock (Envoyees) Envoyees.Add(commande);
            if (commande == "PAUSE_TOGGLE" && !PauseTenue && Statut?.StartsWith("GET_STATUS PAUSED", StringComparison.Ordinal) == true)
                Statut = "GET_STATUS PLAYING" + Statut["GET_STATUS PAUSED".Length..];
            return Task.CompletedTask;
        }

        public int Commandes(string commande)
        {
            lock (Envoyees) return Envoyees.Count(c => c == commande);
        }
    }

    private sealed record Service(SpeedrunSessionService S, SimpleEventBus Bus, RetroArchDEssai RetroArch, List<EventEnvelope> Publies, string Journal);

    private static async Task<Service> Demarrer(IReadOnlyDictionary<long, int>? valeurs = null)
    {
        var bus = new SimpleEventBus();
        var publies = new List<EventEnvelope>();
        bus.Subscribe<EventEnvelope>(e => { if (e.Type.StartsWith("speedrun.", StringComparison.Ordinal)) lock (publies) publies.Add(e); });
        var contexte = new ApiContext();
        var rom = Path.Combine(Path.GetTempPath(), "Sonic The Hedgehog (USA, Europe).zip");
        contexte.Ui.Running = new GameReference { SystemId = "megadrive", GamePath = rom };
        var retroArch = new RetroArchDEssai(valeurs);
        var journal = Path.Combine(Path.GetTempPath(), "speedrun-" + Guid.NewGuid().ToString("N") + ".jsonl");
        var service = new SpeedrunSessionService(bus, contexte, NullLogger<SpeedrunSessionService>.Instance, null, retroArch, journal);
        await service.StartAsync(default);
        service.AttendreLeLancement(GreenHill1, rom);
        await bus.PublishAsync(new EventEnvelope { Type = "ui.game.started", Payload = new { GamePath = rom } });
        return new Service(service, bus, retroArch, publies, journal);
    }

    private static Task Emettre(SimpleEventBus bus, long frame, string action, string adresse, int valeur, string heure)
        => bus.PublishAsync(new EventEnvelope
        {
            Type = "retroarch.memory.changed",
            Payload = new
            {
                SystemId = "megadrive",
                Rom = "sonic-the-hedgehog",
                signal = new RetroArchRuntimeSignal
                {
                    Name = action, Address = adresse, Value = valeur, Frame = frame,
                    RawLine = $"[{heure}] [ADDR:{adresse}] [VAL:0x{valeur:X2}] [UDP_OUT] ACTION:{action}",
                },
            },
        });

    private static async Task Attendre(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(30);
        Assert.True(condition());
    }

    private static string Heure(long frame) => TimeSpan.FromHours(10).Add(TimeSpan.FromMilliseconds(frame * 1000 / 59.922743)).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Le_service_ouvre_la_session_au_lancement_type_et_arme_par_READ_CORE_RAM()
    {
        var (service, bus, retroArch, publies, journal) = await Demarrer();
        try
        {
            Assert.Equal(SessionSpeedrun.Idle, service.Instantane()?.Etat);
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Armed);
            await Emettre(bus, 905, "GAME_PLAYING", "0x00F601", 0x8C, Heure(905));
            await Emettre(bus, 909, "GENERAL_TIMER", "0x00FE1F", 1, Heure(909));
            await Emettre(bus, 934, "GAME_PLAYING", "0x00F601", 0x0C, Heure(934));
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Running);
            Assert.Equal(909, service.Instantane()?.Depart?.Frame);
            lock (retroArch.Envoyees) Assert.Single(retroArch.Envoyees, c => c.StartsWith("SHOW_MSG Challenge ready.", StringComparison.Ordinal));
            lock (publies) Assert.Contains(publies, e => e.Type == "speedrun.session");

            await bus.PublishAsync(new EventEnvelope { Type = "ui.game.ended", Payload = new { } });
            Assert.Null(service.Instantane());
            lock (publies) Assert.Contains(publies, e => e.Type == "speedrun.session.closed");
            var ligne = Assert.Single(File.ReadAllLines(journal));
            Assert.Contains("\"cause\":\"game_closed\"", ligne);
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task Les_evenements_d_une_meme_frame_sont_juges_ensemble()
    {
        // Les minutes valent 1 avant la reprise : le depart ne voit 0 que si l'image est jugee d'un bloc.
        var (service, bus, _, _, journal) = await Demarrer(new Dictionary<long, int> { [0xFE22] = 1 });
        try
        {
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Armed);
            await Task.Delay(150);
            await Emettre(bus, 905, "GAME_PLAYING", "0x00F601", 0x8C, Heure(905));
            // Sonic remet ses minutes a 0 dans l'image ou son timer repart ; le wrapper emet le timer en premier.
            await Emettre(bus, 909, "GENERAL_TIMER", "0x00FE1F", 1, Heure(909));
            await Emettre(bus, 909, "LEVEL_TIMER", "0x00FE22", 0, Heure(909));
            await Emettre(bus, 934, "GAME_PLAYING", "0x00F601", 0x0C, Heure(934));
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Running);
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    /// <summary>Des priorites d'essai : note les appels, ne touche a aucun processus.</summary>
    private sealed class PrioritesDEssai : IPrioritesDuJeu
    {
        public int Donnees;
        public int Rendues;

        public Task DonnerLaMainAuJeuAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Donnees);
            return Task.CompletedTask;
        }

        public void RendreLaMain() => Interlocked.Increment(ref Rendues);
    }

    [Fact]
    public async Task Le_jeu_passe_devant_pendant_la_session_et_ES_retrouve_sa_priorite_a_la_fermeture()
    {
        var bus = new SimpleEventBus();
        var contexte = new ApiContext();
        var rom = Path.Combine(Path.GetTempPath(), "Sonic The Hedgehog (USA, Europe).zip");
        contexte.Ui.Running = new GameReference { SystemId = "megadrive", GamePath = rom };
        var priorites = new PrioritesDEssai();
        var journal = Path.Combine(Path.GetTempPath(), "speedrun-" + Guid.NewGuid().ToString("N") + ".jsonl");
        using var service = new SpeedrunSessionService(bus, contexte, NullLogger<SpeedrunSessionService>.Instance, null, new RetroArchDEssai(),
            journal, priorites: priorites);
        try
        {
            await service.StartAsync(default);
            // Au demarrage de l'API : ES remis a la normale, au cas ou une API arretee en plein defi l'aurait laisse en retrait.
            await Attendre(() => Volatile.Read(ref priorites.Rendues) == 1);
            Assert.Equal(0, priorites.Donnees);

            service.AttendreLeLancement(GreenHill1, rom);
            await bus.PublishAsync(new EventEnvelope { Type = "ui.game.started", Payload = new { GamePath = rom } });
            await Attendre(() => Volatile.Read(ref priorites.Donnees) == 1);

            await bus.PublishAsync(new EventEnvelope { Type = "ui.game.ended", Payload = new { } });
            Assert.Equal(2, priorites.Rendues);
            // Une fin de jeu sans session ne touche a rien.
            await bus.PublishAsync(new EventEnvelope { Type = "ui.game.ended", Payload = new { } });
            Assert.Equal(2, priorites.Rendues);
        }
        finally
        {
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task La_pause_de_RetroArch_est_levee_pendant_tout_le_defi()
    {
        const string Pause = "GET_STATUS PAUSED megadrive,Sonic The Hedgehog (USA, Europe),crc32=f9394e97";
        var (service, bus, retroArch, _, journal) = await Demarrer();
        try
        {
            // Touche pause ou image par image : RetroArch repond PAUSED. Avant le depart deja, la pause est levee.
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Armed);
            retroArch.Statut = Pause;
            await Attendre(() => retroArch.Commandes("PAUSE_TOGGLE") == 1);
            Assert.StartsWith("GET_STATUS PLAYING", retroArch.Statut);

            await Emettre(bus, 905, "GAME_PLAYING", "0x00F601", 0x8C, Heure(905));
            await Emettre(bus, 909, "GENERAL_TIMER", "0x00FE1F", 1, Heure(909));
            await Emettre(bus, 934, "GAME_PLAYING", "0x00F601", 0x0C, Heure(934));
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Running);

            // Remis en jeu, il n'est plus touche ; une nouvelle pause pendant la course est levee a son tour.
            await Task.Delay(600);
            Assert.Equal(1, retroArch.Commandes("PAUSE_TOGGLE"));
            retroArch.Statut = Pause;
            await Attendre(() => retroArch.Commandes("PAUSE_TOGGLE") == 2);
            Assert.Equal(SessionSpeedrun.Running, service.Instantane()?.Etat);

            // Apres la fin de la tentative aussi (essai du 01/11 : la pause apres un echec surprenait).
            await Emettre(bus, 1200, "PAUSE_ON", "0x00F63A", 1, Heure(1200));
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Invalid);
            retroArch.Statut = Pause;
            await Attendre(() => retroArch.Commandes("PAUSE_TOGGLE") == 3);
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task Une_pause_tenue_une_seconde_ramene_au_depart_quand_la_touche_est_lachee()
    {
        var (service, bus, retroArch, _, journal) = await Demarrer();
        try
        {
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Armed);
            await Emettre(bus, 905, "GAME_PLAYING", "0x00F601", 0x8C, Heure(905));
            await Emettre(bus, 909, "GENERAL_TIMER", "0x00FE1F", 1, Heure(909));
            await Emettre(bus, 934, "GAME_PLAYING", "0x00F601", 0x0C, Heure(934));
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Running);

            retroArch.PauseTenue = true;
            retroArch.Statut = "GET_STATUS PAUSED megadrive,Sonic The Hedgehog (USA, Europe),crc32=f9394e97";
            await Attendre(() => retroArch.Commandes("SHOW_MSG No pause during a challenge.") == 1);
            await Attendre(() => retroArch.Commandes("SHOW_MSG Pause held: back to the start.") == 1);
            // Rien ne repart tant que la touche est tenue.
            Assert.Equal(0, retroArch.Commandes("RESET"));

            retroArch.PauseTenue = false;
            await Attendre(() => retroArch.Commandes("RESET") == 1);
            // Un message par pause, pas un par releve.
            Assert.Equal(1, retroArch.Commandes("SHOW_MSG No pause during a challenge."));
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task L_avance_rapide_annule_la_tentative()
    {
        var (service, bus, _, _, journal) = await Demarrer();
        try
        {
            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Armed);
            await Emettre(bus, 905, "GAME_PLAYING", "0x00F601", 0x8C, Heure(905));
            await Emettre(bus, 909, "GENERAL_TIMER", "0x00FE1F", 1, Heure(909));
            await Emettre(bus, 934, "GAME_PLAYING", "0x00F601", 0x0C, Heure(934));
            // Quatre fois plus vite que l'horloge : une seconde du jeu toutes les 250 ms.
            for (var sec = 1; sec <= 12; sec++)
            {
                var frame = 909 + 60L * sec;
                var heure = TimeSpan.FromHours(10).Add(TimeSpan.FromMilliseconds(934 * 1000 / 59.922743 + 250 * sec)).ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);
                await Emettre(bus, frame, "LEVEL_TIMER", "0x00FE25", sec, heure);
            }

            await Attendre(() => service.Instantane()?.Etat == SessionSpeedrun.Invalid);
            Assert.Equal("fast_forward", service.Instantane()?.Cause);
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task Une_relance_envoie_RESET_et_ouvre_une_tentative_neuve()
    {
        var (service, bus, retroArch, _, journal) = await Demarrer();
        try
        {
            var snap = service.Instantane()!;
            var r = await service.CommanderAsync(new CommandeSpeedrun("x1", snap.SessionId, SessionSpeedrun.ActionRelancer));
            Assert.Equal("pending", r.Statut);
            lock (retroArch.Envoyees) Assert.Equal(["RESET"], retroArch.Envoyees);
            Assert.Equal(SessionSpeedrun.Idle, service.Instantane()?.Etat);
            Assert.NotEqual(snap.AttemptId, service.Instantane()?.AttemptId);
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public async Task Hotkey_gauche_avant_le_depart_relance_aussitot()
    {
        var (service, bus, retroArch, _, journal) = await Demarrer();
        try
        {
            await bus.PublishAsync(new EventEnvelope { Type = "panel.input.pressed", Payload = new { Player = 1, Identity = "select" } });
            await bus.PublishAsync(new EventEnvelope { Type = "panel.input.pressed", Payload = new { Player = 1, Identity = "left" } });
            await Attendre(() => { lock (retroArch.Envoyees) return retroArch.Envoyees.Contains("RESET"); });
        }
        finally
        {
            service.Dispose();
            File.Delete(journal);
        }
    }

    [Fact]
    public void Le_meilleur_temps_vient_du_journal_local()
    {
        var journal = Path.Combine(Path.GetTempPath(), "speedrun-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            File.WriteAllLines(journal,
            [
                """{"kind":"attempt","challengeId":"sonic-the-hedgehog.green-hill-1","state":"FINISHED","officialFrames":2900}""",
                """{"kind":"attempt","challengeId":"sonic-the-hedgehog.green-hill-1","state":"INVALID","officialFrames":null}""",
                """{"kind":"wrapper_summary","sessionId":"s"}""",
                """{"kind":"attempt","challengeId":"sonic-the-hedgehog.green-hill-1","state":"FINISHED","officialFrames":2845}""",
                """{"kind":"attempt","challengeId":"sonic-the-hedgehog.green-hill-2","state":"FINISHED","officialFrames":100}""",
            ]);
            var service = new SpeedrunSessionService(new SimpleEventBus(), new ApiContext(), NullLogger<SpeedrunSessionService>.Instance, null,
                new RetroArchDEssai(), journal);
            Assert.Equal(2845, service.MeilleurTempsDuJournal("sonic-the-hedgehog.green-hill-1"));
            Assert.Null(service.MeilleurTempsDuJournal("sonic-the-hedgehog.marble-1"));
        }
        finally
        {
            File.Delete(journal);
        }
    }

    private static string MemCertifie()
    {
        var relatif = Path.Combine("ram", "megadrive", "sonic-the-hedgehog.MEM");
        var dataPack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (!string.IsNullOrWhiteSpace(dataPack)) return Path.Combine(dataPack, relatif);

        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "RetroBat-DataPack", relatif);
            if (File.Exists(c)) return c;
        }

        throw new FileNotFoundException("Le .MEM certifie de Sonic est introuvable dans RetroBat-DataPack.", relatif);
    }
}

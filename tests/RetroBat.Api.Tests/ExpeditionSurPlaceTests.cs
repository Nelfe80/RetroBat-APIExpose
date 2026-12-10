using System.Text;
using System.Text.Json.Nodes;
using RetroBat.Api.Adventure;
using RetroBat.Api.Adventure.Havre;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// L'EXPEDITION SOLO SANS RELANCE (10/12, etude <c>transition\ETUDE.md</c>) : le drapeau <c>expedition=inplace</c>, la lecture d'<c>expedition.json</c>, un seul depot a la sortie
/// du havre, et la non-regression du groupe et de l'ancien chemin. Les <c>expedition.json</c> ci-dessous sont ceux ecrits par le coeur au banc (run_e1, e3, e4).
/// </summary>
public sealed class ExpeditionSurPlaceTests : IDisposable
{
    // Fichiers du banc du coeur (E:\claude_travail\temp\interieurs\transition\banc\run_e*), recopies tels quels.
    private const string Descend = """{"v":1,"t":1796934158570,"seq":2,"state":"descending","door":"portal_1","start_level":1,"level":0,"deepest":1,"started_t":1796934158570}""";
    private const string EnCours = """{"v":1,"t":1796934165025,"seq":2,"state":"underway","door":"portal_1","start_level":1,"level":1,"deepest":1,"started_t":1796934158570}""";
    private const string Revenu = """{"v":1,"t":1796930938622,"seq":1,"state":"returned","door":"portal_1","start_level":1,"level":0,"deepest":1,"started_t":1796930867048,"recap":{"v":1,"id":"exp-1796930867048-1","t":1796930938623,"source":"core","end":"death","door":"portal_1","start_level":1,"deepest":1,"duration_s":71,"hero":{"level_before":1,"level_after":1,"xp_before":0,"xp_after":0,"gold_before":100,"gold_after":100},"kills":0,"items":[],"items_more":0,"quests":[]}}""";
    private const string Abandonnee = """{"v":1,"t":1796937277801,"seq":2,"state":"abandoned","door":"portal_1","start_level":1,"level":0,"deepest":1,"started_t":1796937267224,"recap":{"v":1,"id":"exp-1796937267224-2","t":1796937277801,"source":"core","end":"quit","door":"portal_1","start_level":1,"deepest":1,"duration_s":10,"hero":{"level_before":1,"level_after":1,"xp_before":0,"xp_after":0,"gold_before":100,"gold_after":100},"kills":0,"items":[],"items_more":0,"quests":[]}}""";

    private readonly string _racine = Path.Combine(Path.GetTempPath(), "expedition-sur-place-" + Guid.NewGuid().ToString("N"));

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

    // ── calculs purs ──────────────────────────────────────────────────────────────────────────────

    private static InstantaneDuGroupe Groupe(int membres)
        => new("salle", "moi", 4, Enumerable.Range(0, membres).Select(i => new MembreDuGroupe(i == 0 ? "moi" : "ami" + i, "P" + i, true, i == 0)).ToList(), []);

    [Fact]
    public void Le_drapeau_n_est_pose_que_pour_un_havre_seul()
    {
        Assert.Equal("expedition=inplace\n", ExpeditionSurPlacePur.LignesDuHavre(null));
        Assert.Equal("expedition=inplace\n", ExpeditionSurPlacePur.LignesDuHavre(Groupe(1)));
        Assert.Equal(string.Empty, ExpeditionSurPlacePur.LignesDuHavre(Groupe(2)));
        Assert.Equal(string.Empty, ExpeditionSurPlacePur.LignesDuHavre(Groupe(4)));
    }

    [Fact]
    public void expedition_json_du_coeur_se_lit_dans_ses_quatre_etats_et_un_fichier_faux_est_refuse()
    {
        var d = ExpeditionSurPlacePur.Lire(Descend)!;
        Assert.Equal((EtatDeLExpedition.Descend, 2, "portal_1", 1), (d.Etat, d.Seq, d.Porte, d.EtageDeDepart));
        Assert.True(d.Dehors);
        var e = ExpeditionSurPlacePur.Lire(EnCours)!;
        Assert.Equal((EtatDeLExpedition.EnCours, 1, 1), (e.Etat, e.Etage, e.LePlusProfond));
        Assert.True(e.Dehors);
        var r = ExpeditionSurPlacePur.Lire(Revenu)!;
        Assert.Equal(EtatDeLExpedition.Revenu, r.Etat);
        Assert.False(r.Dehors);
        Assert.Equal("death", (string) JsonNode.Parse(r.Recap!)!["end"]!);
        Assert.Equal(EtatDeLExpedition.Abandonnee, ExpeditionSurPlacePur.Lire(Abandonnee)!.Etat);
        Assert.Null(ExpeditionSurPlacePur.Lire(null));
        Assert.Null(ExpeditionSurPlacePur.Lire("{pas du json"));
        Assert.Null(ExpeditionSurPlacePur.Lire("""{"seq":1,"state":"autre"}"""));
        Assert.Null(ExpeditionSurPlacePur.Lire("""{"seq":0,"state":"underway"}"""));
    }

    [Fact]
    public void Le_lieu_et_la_position_suivent_l_etat_de_l_expedition()
    {
        Assert.Equal("expedition", ExpeditionSurPlacePur.Lieu(ExpeditionSurPlacePur.Lire(EnCours)));
        Assert.Equal("expedition", ExpeditionSurPlacePur.Lieu(ExpeditionSurPlacePur.Lire(Descend)));
        Assert.Equal("town", ExpeditionSurPlacePur.Lieu(ExpeditionSurPlacePur.Lire(Revenu)));
        Assert.Equal("town", ExpeditionSurPlacePur.Lieu(null));
        Assert.False(ExpeditionSurPlacePur.PositionAEnvoyer(ExpeditionSurPlacePur.Lire(EnCours)));
        Assert.True(ExpeditionSurPlacePur.PositionAEnvoyer(ExpeditionSurPlacePur.Lire(Abandonnee)));
        Assert.True(ExpeditionSurPlacePur.PositionAEnvoyer(null));
    }

    [Fact]
    public void Jamais_un_depot_d_un_niveau_inferieur_a_celui_de_l_entree()
    {
        Assert.True(ExpeditionSurPlacePur.DepotAdmis(10, 10));
        Assert.True(ExpeditionSurPlacePur.DepotAdmis(10, 12));
        Assert.True(ExpeditionSurPlacePur.DepotAdmis(10, null));
        Assert.False(ExpeditionSurPlacePur.DepotAdmis(10, 9));
    }

    [Fact]
    public void Le_coeur_ne_s_occupe_de_l_expedition_que_si_le_drapeau_est_pose_et_son_fichier_est_de_la_seance()
    {
        var e = ExpeditionSurPlacePur.Lire(EnCours)!;
        Assert.True(ExpeditionSurPlacePur.LeCoeurSEnOccupe(true, e, e.T - 500));
        Assert.False(ExpeditionSurPlacePur.LeCoeurSEnOccupe(false, e, e.T - 500));
        Assert.False(ExpeditionSurPlacePur.LeCoeurSEnOccupe(true, null, 0));
        Assert.False(ExpeditionSurPlacePur.LeCoeurSEnOccupe(true, e, e.T + 60_000));
    }

    [Fact]
    public void Le_recap_d_une_aventure_relancee_recopie_kills_objets_et_profondeur_du_hero_json_du_coeur()
    {
        var fin = new ExpeditionFinie("salle", "diablo", "h1", "Ulfmar", "warrior", true, new DateTime(2026, 12, 10, 17, 15, 0, DateTimeKind.Utc), new DateTime(2026, 12, 10, 17, 25, 0, DateTimeKind.Utc), "personal", null, null, null, "x");
        var heroJson = """{"name":"Ulfmar","class":"warrior","level":9,"kills":57,"deepest":4,"items_more":2,"items_new":[{"name":"Epee longue","quality":"magic"},{"name":"Le Hachoir","quality":"unique"}]}""";
        var json = JsonNode.Parse(RecapDExpeditionPur.Composer(fin, null, """{"depth":3}""", DateTime.UtcNow, heroJson))!;
        Assert.Equal(57, (int) json["kills"]!);
        Assert.Equal(4, (int) json["depth"]!);
        Assert.Equal(2, json["items_new"]!.AsArray().Count);
        Assert.Equal("unique", (string) json["items_new"]![1]!["quality"]!);
        Assert.Equal(2, (int) json["items_more"]!);
        // Sans hero.json : comme avant (null, jamais une valeur inventee).
        var sans = JsonNode.Parse(RecapDExpeditionPur.Composer(fin, null, """{"depth":3}""", DateTime.UtcNow))!;
        Assert.Null(sans["kills"]);
        Assert.Null(sans["items_new"]);
        Assert.Equal(3, (int) sans["depth"]!);
        Assert.Null(sans["items_more"]);
        // Un hero.json sans ces champs (ancien coeur) ne change rien.
        var ancien = JsonNode.Parse(RecapDExpeditionPur.Composer(fin, null, null, DateTime.UtcNow, """{"name":"Ulfmar","class":"warrior","level":9}"""))!;
        Assert.Null(ancien["kills"]);
        Assert.Null(ancien["depth"]);
    }

    // ── le service du havre, du fichier du coeur au depot ────────────────────────────────────────────

    private sealed class Site : IHavreSite
    {
        public HeroDuJoueur Hero { get; } = new("h1", "warrior", "Aldric", 10, 2, false);
        public byte[] Octets { get; } = Encoding.ASCII.GetBytes("HERO-V2");
        public List<string> Appels { get; } = [];
        public List<(byte[] Octets, int Niveau)> Depots { get; } = [];
        public List<MaPosition> Positions { get; } = [];

        public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct) => Task.FromResult(new ReponseHavre<IReadOnlyList<HeroDuJoueur>>(true, null, [Hero]));

        public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct) => Journal("lock", new ReponseHavre<VerrouPris>(true, null, new VerrouPris("j", 7)));

        public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct) => Task.FromResult(new ReponseHavre<HeroRecupere>(true, null, new HeroRecupere(2, HavrePur.Hex(Octets), Octets)));

        public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct) => Journal("heartbeat", new ReponseHavre<bool>(true, null, true));

        public Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct)
        {
            lock (Appels)
            {
                Appels.Add("release");
                Depots.Add((octets, niveau));
            }

            return Task.FromResult(new ReponseHavre<int>(true, null, 3));
        }

        public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct) => Journal("unlock", new ReponseHavre<bool>(true, null, true));

        public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct) => Task.FromResult(new ReponseHavre<HeroNe>(false, "offline"));

        public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct)
        {
            lock (Appels)
            {
                Appels.Add("poll");
                Positions.Add(position);
            }

            return Task.FromResult(new ReponseHavre<IReadOnlyList<HeroPresent>>(true, null, []));
        }

        private Task<ReponseHavre<T>> Journal<T>(string appel, ReponseHavre<T> reponse)
        {
            lock (Appels) Appels.Add(appel);
            return Task.FromResult(reponse);
        }

        public int Compte(string appel)
        {
            lock (Appels) return Appels.Count(a => a == appel);
        }
    }

    private sealed class Lanceur : IHavreLanceur
    {
        public TaskCompletionSource Sortie { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Lancements;

        public Task<IHavreSession?> LancerAsync(HavreLancement lancement, CancellationToken ct)
        {
            Interlocked.Increment(ref Lancements);
            File.WriteAllText(lancement.Chemins.Moi, """{"t":1,"x":63,"y":71,"dir":2,"moving":true}""");
            return Task.FromResult<IHavreSession?>(new Session(this));
        }

        private sealed class Session(Lanceur parent) : IHavreSession
        {
            public Task Sortie => parent.Sortie.Task;

            public void DemanderLaFermeture() => parent.Sortie.TrySetResult();
        }
    }

    private static MultiplayerInstalledGame Diablo()
        => new(new MultiplayerGame { Id = "devilutionx/diablo", System = "devilutionx", Name = "Diablo" }, "diablo.game", new MultiplayerCore { Core = "devilutionx_nelfeplay" }, "c");

    private (HavreService Service, Site Site, Lanceur Lanceur, HavreChemins Chemins) Monter(InstantaneDuGroupe? groupe = null)
    {
        var site = new Site();
        var lanceur = new Lanceur();
        var service = new HavreService(site, lanceur, _racine, null, null, (d, ct) => Task.Delay(5, ct), () => true);
        if (groupe is not null)
        {
            service.Groupe = new HavreGroupeContexte { Instantane = () => groupe };
        }

        return (service, site, lanceur, HavreChemins.Pour(_racine, "diablo"));
    }

    /// <summary>Le fichier du banc, date de maintenant (le coeur ecrit <c>t</c> a l'instant de l'ecriture ; le service ne croit que les fichiers de SA seance).</summary>
    private static string Frais(string json)
        => System.Text.RegularExpressions.Regex.Replace(json, "\"t\":\\d+,\"seq\"", "\"t\":" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + ",\"seq\"");

    private static async Task Attendre(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "condition non atteinte");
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

    [Fact]
    public async Task Seul_player_ini_porte_le_drapeau_dans_le_havre_et_pas_dans_la_copie_de_l_aventure()
    {
        var (service, site, lanceur, chemins) = Monter();
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None));
        Assert.Contains("expedition=inplace", Lire(chemins.PlayerIni));
        Assert.DoesNotContain("expedition=", Lire(Path.Combine(chemins.DossierDeSauvegardes, "devilutionx-nelfeplay", "diablo", "adventure", "player.ini")));
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task En_groupe_de_plus_d_un_heros_le_drapeau_n_est_pas_pose_et_le_portail_garde_son_chemin()
    {
        var (service, site, lanceur, chemins) = Monter(Groupe(2));
        var vus = new List<PortailFranchi>();
        service.QuandUnPortailEstFranchi += vus.Add;
        Assert.Null(await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None));
        Assert.DoesNotContain("expedition=", Lire(chemins.PlayerIni));
        // Meme un expedition.json egare n'y change rien : sans drapeau, c'est l'ancien chemin.
        File.WriteAllText(chemins.Expedition, Frais(EnCours));
        File.WriteAllText(chemins.Portail, """{"t":42,"portal":"cathedral","level":1}""");
        await Task.Delay(150);
        Assert.Null(service.ExpeditionSurPlace);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task Un_coeur_sans_le_drapeau_ecrit_portal_json_et_l_ancien_chemin_part_comme_avant()
    {
        // Havre seul, drapeau pose, mais un VIEUX coeur l'ignore : il ecrit portal.json et n'ecrit jamais expedition.json.
        var (service, site, lanceur, chemins) = Monter();
        var vus = new List<PortailFranchi>();
        service.QuandUnPortailEstFranchi += vus.Add;
        await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None);
        File.WriteAllText(chemins.Portail, """{"t":42,"portal":"cathedral","level":1}""");
        await Attendre(() => vus.Count == 1);
        Assert.Null(service.ExpeditionSurPlace);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }

    [Fact]
    public async Task Une_seance_sur_place_du_banc_descend_remonte_et_ne_depose_qu_une_fois_a_la_sortie()
    {
        var (service, site, lanceur, chemins) = Monter();
        var portails = new List<PortailFranchi>();
        service.QuandUnPortailEstFranchi += portails.Add;
        var changements = 0;
        service.Change += () => Interlocked.Increment(ref changements);
        await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None);
        await Attendre(() => site.Compte("poll") >= 2);

        // Descente : le heros est dans le donjon, aucune relance, aucune position envoyee au site, le verrou continue d'etre battu.
        File.WriteAllText(chemins.Expedition, Frais(Descend));
        await Attendre(() => service.ExpeditionSurPlace is { Etat: EtatDeLExpedition.Descend });
        File.WriteAllText(chemins.Expedition, Frais(EnCours));
        await Attendre(() => service.ExpeditionSurPlace is { Etat: EtatDeLExpedition.EnCours });
        Assert.Equal("expedition", service.LieuDuHeros);
        var sondages = site.Compte("poll");
        File.WriteAllText(chemins.Portail, """{"t":99,"portal":"cathedral","level":1}""");   // un portal.json de trop est ignore
        await Task.Delay(200);
        Assert.Equal(sondages, site.Compte("poll"));
        Assert.Empty(portails);
        Assert.Equal(1, Volatile.Read(ref lanceur.Lancements));
        Assert.Empty(site.Depots);

        // Retour au havre : la position reprend, toujours aucun depot intermediaire.
        File.WriteAllText(chemins.Expedition, Frais(Revenu.Replace("\"seq\":1", "\"seq\":2")));
        await Attendre(() => service.ExpeditionSurPlace is { Etat: EtatDeLExpedition.Revenu });
        Assert.Equal("town", service.LieuDuHeros);
        await Attendre(() => site.Compte("poll") > sondages);
        Assert.Empty(site.Depots);

        // Sortie du havre : le hero.out final (niveau 11) est depose UNE fois, le verrou rendu.
        var final = Encoding.ASCII.GetBytes("HERO-V3-APRES-EXPEDITION");
        File.WriteAllBytes(chemins.HeroOut, final);
        File.WriteAllText(chemins.HeroMeta, "{\"name\":\"Aldric\",\"class\":\"warrior\",\"level\":11,\"reason\":\"exit\",\"sha256\":\"" + HavrePur.Hex(final) + "\"}");
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        var depot = Assert.Single(site.Depots);
        Assert.Equal(("HERO-V3-APRES-EXPEDITION", 11), (Encoding.ASCII.GetString(depot.Octets), depot.Niveau));
        Assert.Equal(1, Volatile.Read(ref lanceur.Lancements));
        Assert.Equal(1, site.Compte("unlock"));
        Assert.False(File.Exists(chemins.Recap));   // aucun recap.json ecrit par l'API pour une expedition sur place
        Assert.True(changements > 0);
    }

    [Fact]
    public async Task Une_expedition_coupee_par_la_fin_du_jeu_depose_le_dernier_export_et_jamais_un_niveau_inferieur()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None);
        File.WriteAllText(chemins.Expedition, Frais(Abandonnee));
        await Attendre(() => service.ExpeditionSurPlace is { Etat: EtatDeLExpedition.Abandonnee });
        // Le hero.out d'un niveau INFERIEUR (9 < 10 a l'entree) : range dans perdus, jamais depose.
        var vieux = Encoding.ASCII.GetBytes("HERO-VIEUX");
        File.WriteAllBytes(chemins.HeroOut, vieux);
        File.WriteAllText(chemins.HeroMeta, "{\"name\":\"Aldric\",\"class\":\"warrior\",\"level\":9,\"sha256\":\"" + HavrePur.Hex(vieux) + "\"}");
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
        Assert.Empty(site.Depots);
        Assert.Single(Directory.GetFiles(chemins.Perdus, "*.hero"));
        Assert.Equal(1, site.Compte("unlock"));
    }

    [Fact]
    public async Task Un_hero_out_dont_le_hero_json_est_en_retard_est_attendu_puis_depose()
    {
        var (service, site, lanceur, chemins) = Monter();
        await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None);
        var final = Encoding.ASCII.GetBytes("HERO-FINAL");
        File.WriteAllBytes(chemins.HeroOut, final);
        File.WriteAllText(chemins.HeroMeta, "{\"name\":\"Aldric\",\"class\":\"warrior\",\"level\":12,\"sha256\":\"" + new string('0', 64) + "\"}");
        lanceur.Sortie.SetResult();
        // Le coeur finit d'ecrire hero.json un instant plus tard.
        _ = Task.Run(async () =>
        {
            await Task.Delay(40);
            File.WriteAllText(chemins.HeroMeta, "{\"name\":\"Aldric\",\"class\":\"warrior\",\"level\":12,\"sha256\":\"" + HavrePur.Hex(final) + "\"}");
        });
        await Attendre(() => !service.EnCours);
        Assert.Equal(12, Assert.Single(site.Depots).Niveau);
    }

    [Fact]
    public async Task Preparer_range_un_expedition_json_d_une_seance_precedente_mais_ne_touche_jamais_recap_json()
    {
        var (service, site, lanceur, chemins) = Monter();
        Directory.CreateDirectory(chemins.Echange);
        File.WriteAllText(chemins.Expedition, Frais(EnCours));
        File.WriteAllText(chemins.Recap, """{"v":1,"t":1}""");
        await service.EntrerAsync(Diablo(), "diablo", site.Hero, "moi", CancellationToken.None);
        Assert.False(File.Exists(chemins.Expedition));
        Assert.True(File.Exists(chemins.Recap));
        Assert.Null(service.ExpeditionSurPlace);
        lanceur.Sortie.SetResult();
        await Attendre(() => !service.EnCours);
    }
}

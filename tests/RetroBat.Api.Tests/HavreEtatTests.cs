using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// Lot 10a des quetes de Tremain : l'etat du havre garde par joueur (CONTRAT_ETAT_HAVRE.md). Fusion monotone (les memes vecteurs que le site), lignes de
/// <c>player.ini</c>, fichier local et historique, copie du site, faits du havre et progression de l'aventure.
/// </summary>
public sealed class HavreEtatTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "havre-etat-" + Guid.NewGuid().ToString("N"));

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

    private static Dictionary<string, string> Cles(params (string, string)[] paires) => paires.ToDictionary(p => p.Item1, p => p.Item2);

    [Fact]
    public void Les_vecteurs_communs_avec_le_site_passent()
    {
        var vecteurs = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "vecteurs_etat.json")))!["cas"]!.AsArray();
        Assert.NotEmpty(vecteurs);
        foreach (var cas in vecteurs)
        {
            var nom = cas!["nom"]!.ToString();
            var types = new List<string>();
            var fusion = HavreEtatPur.Fusionner(HavreEtatPur.LireCles(cas["stocke"]), HavreEtatPur.LireClesEtEcartees(cas["depose"], types));
            Assert.True(HavreEtatPur.Egaux(HavreEtatPur.LireCles(cas["attendu"]), fusion.Cles), nom + " : " + HavreEtatPur.Serialiser(fusion.Cles));
            Assert.Equal(cas["dropped"]!.AsArray().Select(n => n!.ToString()).OrderBy(x => x), fusion.Ecartees.Concat(types).Distinct().OrderBy(x => x));
            // Idempotence : redeposer le resultat ne change rien (meme regle que le test du site).
            Assert.True(HavreEtatPur.Egaux(fusion.Cles, HavreEtatPur.Fusionner(fusion.Cles, fusion.Cles).Cles), nom + " : idempotence");
        }
    }

    [Fact]
    public void La_fusion_est_idempotente_et_commutative_pour_les_faits_monotones()
    {
        var a = Cles(("tremain", "mort"), ("tremain.dites", "1,5"), ("profondeur", "9"));
        var b = Cles(("tremain.dites", "4"), ("profondeur", "12"), ("lazarus", "tue"));
        var ab = HavreEtatPur.Fusionner(a, b).Cles;
        var ba = HavreEtatPur.Fusionner(b, a).Cles;
        Assert.True(HavreEtatPur.Egaux(ab, ba));
        Assert.True(HavreEtatPur.Egaux(ab, HavreEtatPur.Fusionner(ab, a).Cles));
        Assert.Equal("1,4,5", ab["tremain.dites"]);
        Assert.Equal("12", ab["profondeur"]);
    }

    [Fact]
    public void Un_ensemble_de_plus_de_2_Ko_n_est_pas_retenu()
    {
        var gros = Enumerable.Range(0, 60).ToDictionary(i => "state.cle" + i, _ => new string('a', 60));
        Assert.True(HavreEtatPur.Fusionner(null, gros).TropGros);
    }

    [Fact]
    public void Les_lignes_du_player_ini_ne_portent_que_des_cles_valides_et_jamais_id_ni_name()
    {
        var lignes = HavreEtatPur.Lignes(new Dictionary<string, string>
        {
            ["tremain"] = "mort", ["state.cathedral"] = "apres_tremain", ["id"] = "pirate", ["name"] = "x", ["state.x"] = "a\nid=pirate", ["autre"] = "y", ["hero_class"] = "rogue",
        });
        Assert.Equal("state.cathedral=apres_tremain\ntremain=mort\n", lignes);
    }

    [Fact]
    public void La_progression_de_l_aventure_et_la_sortie_du_havre_se_lisent()
    {
        var p = HavreEtatPur.LaProgressionDeLAventure("{\"t\":1,\"depth\":12,\"lazarus\":\"tue\",\"fleshdoom\":\"vivant\"}");
        Assert.Equal(["lazarus", "profondeur"], p.Keys.OrderBy(k => k));
        Assert.Equal("12", p["profondeur"]);
        Assert.Empty(HavreEtatPur.LaProgressionDeLAventure("{\"depth\":99}"));
        Assert.Empty(HavreEtatPur.LaProgressionDeLAventure("illisible"));
        var sortie = HavreEtatPur.LireLaSortieDuHavre("{\"t\":5,\"keys\":{\"tremain\":\"mort\"}}");
        Assert.Equal(5, sortie!.Value.T);
        Assert.Null(HavreEtatPur.LireLaSortieDuHavre("{\"keys\":{}}"));
    }

    private const string H1 = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
    private const string H2 = "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";

    private sealed class SiteDEtat : IHavreSite
    {
        // Un etat par heros (le site garde (compte, univers, heros)) ; `Cles` = celui du heros H1.
        public Dictionary<string, Dictionary<string, string>> ParHeros { get; } = [];
        public Dictionary<string, string> Cles
        {
            get => ParHeros.TryGetValue(H1, out var c) ? c : (ParHeros[H1] = []);
            set => ParHeros[H1] = value;
        }

        public bool Hors { get; set; }
        public int Depots { get; private set; }
        public int Rev { get; private set; }

        public Task<ReponseHavre<EtatDuHavre>> LireEtatAsync(string univers, string heroId, CancellationToken ct)
            => Task.FromResult(Hors ? ReponseHavre<EtatDuHavre>.Hors() : new ReponseHavre<EtatDuHavre>(true, null, new EtatDuHavre(Rev, ParHeros.TryGetValue(heroId, out var c) ? c : [])));

        public Task<ReponseHavre<EtatDuHavre>> DeposerEtatAsync(string univers, string heroId, IReadOnlyDictionary<string, string> cles, string? seance, CancellationToken ct)
        {
            if (Hors)
            {
                return Task.FromResult(ReponseHavre<EtatDuHavre>.Hors());
            }

            Depots++;
            var avant = ParHeros.TryGetValue(heroId, out var c) ? c : [];
            var fusion = HavreEtatPur.Fusionner(avant, cles).Cles;
            if (!HavreEtatPur.Egaux(fusion, avant))
            {
                Rev++;
            }

            ParHeros[heroId] = new Dictionary<string, string>(fusion);
            return Task.FromResult(new ReponseHavre<EtatDuHavre>(true, null, new EtatDuHavre(Rev, ParHeros[heroId])));
        }

        public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct) => throw new NotSupportedException();
        public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Un_fait_du_havre_est_garde_en_local_avec_son_historique_et_rendu_au_site_puis_reecrit_dans_les_lignes()
    {
        var site = new SiteDEtat();
        var service = new HavreEtatService(site, _racine);
        var sortie = "{\"t\":10,\"keys\":{\"tremain\":\"mort\",\"tremain.dites\":\"1,5,7\",\"state.cathedral\":\"apres_tremain\"}}";
        var t = await service.NoterLaSortieDuHavreAsync("Hero1", H1, "diablo", sortie, 0, "s1", CancellationToken.None, attendreLeSite: true);
        Assert.Equal(10, t);
        Assert.Equal("mort", site.Cles["tremain"]);
        var fichier = HavreEtatService.FichierDe(_racine, "diablo", "Hero1", H1)!;
        Assert.True(File.Exists(fichier));
        Assert.Equal(3, File.ReadAllLines(Path.ChangeExtension(fichier, ".historique.jsonl")).Length);
        // Le meme t n'est pas retraite.
        Assert.Equal(10, await service.NoterLaSortieDuHavreAsync("Hero1", H1, "diablo", sortie, 10, "s1", CancellationToken.None, attendreLeSite: true));
        Assert.Equal(1, site.Depots);
        var lignes = await service.LignesPourLancerAsync("hero1", H1, "diablo", CancellationToken.None);
        Assert.Equal("state.cathedral=apres_tremain\ntremain=mort\ntremain.dites=1,5,7\n", lignes);
        // Un autre joueur et un autre univers n'en savent rien.
        Assert.Empty(service.EtatLocal("autre", H1, "diablo"));
        Assert.Empty(service.EtatLocal("hero1", H1, "hellfire"));
    }

    [Fact]
    public async Task Le_site_rend_ce_qu_une_autre_borne_a_note_et_reprend_ce_qu_il_ignore()
    {
        var site = new SiteDEtat { Cles = Cles(("lazarus", "tue"), ("profondeur", "9")) };
        var service = new HavreEtatService(site, _racine);
        await service.NoterAsync("j", H1, "diablo", Cles(("tremain", "mort")), "haven", null, CancellationToken.None, deposerAuSite: false);
        var lignes = await service.LignesPourLancerAsync("j", H1, "diablo", CancellationToken.None);
        Assert.Equal("lazarus=tue\nprofondeur=9\ntremain=mort\n", lignes);
        Assert.Equal("mort", site.Cles["tremain"]);
        Assert.Equal("tue", site.Cles["lazarus"]);
    }

    [Fact]
    public async Task Sans_site_l_etat_local_fait_foi_et_rien_ne_se_perd_ni_ne_bloque()
    {
        var site = new SiteDEtat { Hors = true };
        var service = new HavreEtatService(site, _racine);
        Assert.True(await service.NoterAsync("j", H1, "diablo", Cles(("tremain", "mort")), "haven", null, CancellationToken.None));
        Assert.Equal("tremain=mort\n", await service.LignesPourLancerAsync("j", H1, "diablo", CancellationToken.None));
        site.Hors = false;
        await service.LignesPourLancerAsync("j", H1, "diablo", CancellationToken.None);
        Assert.Equal("mort", site.Cles["tremain"]);
    }

    [Fact]
    public async Task Sans_poignee_il_n_y_a_pas_d_etat_et_un_fait_ne_se_defait_pas()
    {
        var service = new HavreEtatService(new SiteDEtat(), _racine);
        Assert.False(await service.NoterAsync(null, H1, "diablo", Cles(("tremain", "mort")), "haven", null, CancellationToken.None));
        Assert.Equal(string.Empty, await service.LignesPourLancerAsync("  ", H1, "diablo", CancellationToken.None));
        await service.NoterAsync("j", H1, "diablo", Cles(("tremain", "mort"), ("profondeur", "9")), "haven", null, CancellationToken.None);
        Assert.False(await service.NoterAsync("j", H1, "diablo", Cles(("tremain", "vivant"), ("profondeur", "3")), "haven", null, CancellationToken.None));
        Assert.Equal("mort", service.EtatLocal("j", H1, "diablo")["tremain"]);
    }

    [Fact]
    public async Task La_progression_de_l_aventure_est_creditee_au_joueur_puis_effacee_pour_la_seance_suivante()
    {
        var service = new HavreEtatService(new SiteDEtat(), _racine);
        var coeur = Path.Combine(_racine, "coeur");
        Directory.CreateDirectory(coeur);
        File.WriteAllText(Path.Combine(coeur, "progress.json"), "{\"t\":1,\"depth\":12,\"lazarus\":\"tue\"}");
        Assert.True(await service.NoterLaProgressionAsync("j", H1, "diablo", coeur, "s", CancellationToken.None));
        Assert.Equal("12", service.EtatLocal("j", H1, "diablo")["profondeur"]);
        HavreEtatService.EffacerLaProgression(coeur);
        Assert.False(File.Exists(Path.Combine(coeur, "progress.json")));
        Assert.False(await service.NoterLaProgressionAsync("j", H1, "diablo", coeur, "s2", CancellationToken.None));
    }

    [Fact]
    public async Task Deux_heros_du_meme_joueur_ont_des_etats_independants_en_local_et_au_site()
    {
        var site = new SiteDEtat();
        var service = new HavreEtatService(site, _racine);
        await service.NoterAsync("j", H1, "diablo", Cles(("tremain", "mort"), ("profondeur", "9")), "haven", null, CancellationToken.None);
        // Le second heros (une autre classe) n'a rien : Tremain est vivant pour lui.
        Assert.Empty(service.EtatLocal("j", H2, "diablo"));
        Assert.Equal(string.Empty, await service.LignesPourLancerAsync("j", H2, "diablo", CancellationToken.None));
        await service.NoterAsync("j", H2, "diablo", Cles(("tremain.dites", "1"), ("lightforge", "donnee")), "haven", null, CancellationToken.None);
        Assert.Equal("mort", service.EtatLocal("j", H1, "diablo")["tremain"]);
        Assert.False(service.EtatLocal("j", H1, "diablo").ContainsKey("lightforge"));
        Assert.False(service.EtatLocal("j", H2, "diablo").ContainsKey("tremain"));
        Assert.Equal("lightforge=donnee\ntremain.dites=1\n", await service.LignesPourLancerAsync("j", H2, "diablo", CancellationToken.None));
        // Le site garde deux etats ; deux fichiers locaux distincts.
        Assert.Equal("mort", site.ParHeros[H1]["tremain"]);
        Assert.False(site.ParHeros[H2].ContainsKey("tremain"));
        Assert.NotEqual(HavreEtatService.FichierDe(_racine, "diablo", "j", H1), HavreEtatService.FichierDe(_racine, "diablo", "j", H2));
        // Sans heros, pas d'etat.
        Assert.Null(HavreEtatService.FichierDe(_racine, "diablo", "j", null));
        Assert.False(await service.NoterAsync("j", null, "diablo", Cles(("tremain", "mort")), "haven", null, CancellationToken.None));
        Assert.Equal(string.Empty, await service.LignesPourLancerAsync("j", " ", "diablo", CancellationToken.None));
    }
}

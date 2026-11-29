using System.Text.Json;
using System.Xml.Linq;
using RetroBat.Api.Extend;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Media;
using RetroBat.Domain.Models;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// EXTEND MODE, MEDIAS (28/11) : un jeu derive emprunte l'identite de sa ROM d'ORIGINE pour interroger ScreenScraper, garde son nom,
/// ses joueurs et son resume, et n'a jamais le md5 de l'origine dans sa gamelist. Aucun appel reseau : la requete est celle que
/// le fournisseur enverrait, lue sur l'URL.
/// </summary>
public class ExtendMediasTests : IDisposable
{
    private const string Md5Origine = "a0797d35cfb48d68ebb8b977d057ba3e";
    private const string Md5Patchee = "ba3dbafee6f58f902d1ece102a71d5c0";
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "extend-medias-" + Guid.NewGuid().ToString("N")[..8]);

    public ExtendMediasTests() => Directory.CreateDirectory(_racine);

    public void Dispose()
    {
        try { Directory.Delete(_racine, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private static ExtendConversion Dune(bool avecFiche = true) => new()
    {
        Id = "megadrive/dune2-multiplayer", System = "megadrive", Title = "Dune II Multiplayer", Version = "0.12-alpha",
        Source = new ExtendSource { Sha256 = new string('a', 64), Md5 = Md5Origine, Crc = "b58ae71d", Size = 1_048_576, Label = "Dune II - The Battle for Arrakis (Europe)" },
        Patch = new ExtendPatch { Format = "ips", Path = "extend/patches/megadrive/dune2-multiplayer/0.12-alpha.ips", Sha256 = new string('b', 64), Size = 10 },
        Result = new ExtendResultat { Sha256 = new string('c', 64), Md5 = Md5Patchee, Size = 2_097_152, File = "Dune II Multiplayer (NelfePlay).md" },
        Core = new ExtendCoeur { Name = "genesis_plus_gx_nelfelink" },
        Fiche = avecFiche
            ? new ExtendFiche
            {
                Title = "Dune II", MediaRegion = "EU", Genre = "strategy", Players = new ExtendJoueurs { Min = 2, Max = 4 },
                Summary = new Dictionary<string, string> { ["fr"] = "Resume francais", ["en"] = "English summary", ["es"] = "Resumen" },
            }
            : null,
    };

    private static ScreenScraperConnectionInfo Connexion() => new()
    {
        BaseUrl = "https://exemple.invalide/api2", User = "u", Password = "p", DevId = "d", DevPassword = "dp", SoftName = "s",
    };

    private static MediaProjectionPlan Plan(string chemin, string md5 = "") => new()
    {
        SystemId = "megadrive", FrontendSystemId = "megadrive", GameSlug = "dune-ii-multiplayer-nelfeplay",
        DisplayName = "Dune II Multiplayer", GamePath = chemin, GamelistMd5 = md5,
    };

    private static Dictionary<string, string> Requete(string url)
    {
        var requete = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        return requete.AllKeys.Where(k => k is not null).ToDictionary(k => k!, k => requete[k]!);
    }

    // ---- la reconnaissance ----

    [Fact]
    public void Un_jeu_est_reconnu_par_le_nom_du_resultat_ou_par_son_md5_dans_le_bon_systeme_seulement()
    {
        var fiches = new[] { Dune() };
        Assert.Same(fiches[0], ExtendIdentite.Reconnaitre(fiches, "megadrive", @"E:\RetroBat\roms\megadrive\Dune II Multiplayer (NelfePlay).md", null));
        Assert.Same(fiches[0], ExtendIdentite.Reconnaitre(fiches, "megadrive", "./renomme.md", Md5Patchee.ToUpperInvariant()));
        Assert.Null(ExtendIdentite.Reconnaitre(fiches, "snes", "Dune II Multiplayer (NelfePlay).md", null));
        // La ROM d'origine du joueur n'est pas un jeu derive : elle garde son identite et son scrap ordinaires.
        Assert.Null(ExtendIdentite.Reconnaitre(fiches, "megadrive", "Dune II - The Battle for Arrakis (Europe).md", Md5Origine));
        Assert.Null(ExtendIdentite.Reconnaitre(null, "megadrive", "x.md", null));
    }

    // ---- la requete ScreenScraper ----

    [Fact]
    public void La_requete_d_un_jeu_derive_part_avec_l_identite_de_l_origine_jamais_celle_du_fichier_patche()
    {
        var chemin = Path.Combine(_racine, "Dune II Multiplayer (NelfePlay).md");
        File.WriteAllBytes(chemin, new byte[2048]); // le fichier patche existe sur le disque, avec SA taille
        var origine = ExtendIdentite.Origine(Dune())!;
        Assert.Equal(["Dune II - The Battle for Arrakis (Europe).md", "Dune II - The Battle for Arrakis (Europe)"], origine.NomsDeRom);

        var q = Requete(ScreenScraperRemoteProvider.BuildCatalogUrl(Connexion(), "29", Plan(chemin, Md5Patchee), origine.NomsDeRom[0], origine));
        Assert.Equal("Dune II - The Battle for Arrakis (Europe).md", q["romnom"]);
        Assert.Equal("1048576", q["romtaille"]);
        Assert.Equal(Md5Origine, q["md5"]);
        Assert.Equal("b58ae71d", q["crc"]);
        Assert.Equal("29", q["systemeid"]);
        Assert.DoesNotContain(Md5Patchee, q.Values);
        Assert.DoesNotContain("2048", q.Values);
    }

    [Fact]
    public void La_requete_d_un_jeu_ordinaire_ne_change_pas()
    {
        var chemin = Path.Combine(_racine, "Autre.md");
        File.WriteAllBytes(chemin, new byte[2048]);
        var q = Requete(ScreenScraperRemoteProvider.BuildCatalogUrl(Connexion(), "29", Plan(chemin, "11111111111111111111111111111111"), "Autre.md"));
        Assert.Equal("Autre.md", q["romnom"]);
        Assert.Equal("2048", q["romtaille"]);
        Assert.Equal("11111111111111111111111111111111", q["md5"]);
        Assert.False(q.ContainsKey("crc"));
    }

    [Fact]
    public void Une_fiche_sans_taille_ni_libelle_ne_devine_rien()
    {
        var f = Dune(); f.Source!.Size = 0;
        Assert.Null(ExtendIdentite.Origine(f));
        var g = Dune(); g.Source!.Label = null; g.Source.Md5 = null;
        Assert.Null(ExtendIdentite.Origine(g));
        Assert.Null(ExtendIdentite.Origine(null));
    }

    // ---- ce qui revient de ScreenScraper est habille par la fiche ----

    [Fact]
    public void Le_catalogue_de_l_origine_est_habille_du_nom_des_joueurs_et_du_resume_de_la_fiche()
    {
        var catalogue = new ScreenScraperRemoteProvider.ScreenScraperGameCatalog
        {
            GameId = "4242", Name = "Dune II : La Bataille d'Arrakis", Players = "1", Developer = "Westwood", ReleaseDate = "1993",
            SynopsisByLanguage = { ["fr"] = "Texte de l'origine", ["de"] = "Ursprung" },
            GenreByLanguage = { ["fr"] = "Strategie" },
        };
        ScreenScraperRemoteProvider.AppliquerFiche(catalogue, Dune());

        var fr = catalogue.BuildFieldsForLanguage("fr");
        Assert.Equal("Dune II", fr["name"]);   // le nom d'ES : fiche.title, pas l'identifiant de la conversion
        Assert.Equal("2-4", fr["players"]);
        Assert.Equal("Resume francais", fr["desc"]);
        Assert.Equal("Strategie", fr["genre"]);   // le genre, le studio et l'annee restent ceux de l'origine
        Assert.Equal("Westwood", fr["developer"]);
        Assert.Equal("1993", fr["releasedate"]);
        Assert.Equal("English summary", catalogue.BuildFieldsForLanguage("en")["desc"]);
        Assert.False(catalogue.BuildFieldsForLanguage("de").ContainsKey("desc")); // le texte de l'origine est ecarte
    }

    // ---- joueurs et resume selon la langue de la borne ----

    [Theory]
    [InlineData("fr", "Resume francais")]
    [InlineData("FR_fr", "Resume francais")]
    [InlineData("es", "Resumen")]
    [InlineData("de", "English summary")]
    [InlineData(null, "English summary")]
    public void Le_resume_suit_la_langue_de_la_borne_puis_l_anglais(string? langue, string attendu)
        => Assert.Equal(attendu, ExtendIdentite.Description(Dune().Fiche, langue));

    [Fact]
    public void Resume_et_joueurs_absents_ou_incoherents_ne_donnent_rien()
    {
        Assert.Null(ExtendIdentite.Description(null, "fr"));
        Assert.Null(ExtendIdentite.Description(new ExtendFiche { Summary = [] }, "fr"));
        Assert.Equal("Seul", ExtendIdentite.Description(new ExtendFiche { Summary = new() { ["ja"] = "Seul" } }, "fr"));
        Assert.Null(ExtendIdentite.Joueurs(null));
        Assert.Null(ExtendIdentite.Joueurs(new ExtendFiche { Players = new ExtendJoueurs { Min = 4, Max = 2 } }));
        Assert.Equal("2", ExtendIdentite.Joueurs(new ExtendFiche { Players = new ExtendJoueurs { Min = 2, Max = 2 } }));
        Assert.Equal("2-4", ExtendIdentite.Joueurs(Dune().Fiche));
    }

    // ---- la gamelist : joueurs et resume, jamais de md5 ----

    [Fact]
    public void L_entree_de_gamelist_porte_joueurs_et_resume_et_jamais_un_md5_d_origine()
    {
        var noeud = new XElement("game", new XElement("image", "./media/images/dune.png"));
        GamelistUpdateService.ChampsDuJeuDerive(noeud, "./Dune II Multiplayer (NelfePlay).md", "Dune II Multiplayer (NelfePlay)",
            "Dune II", "genesis_plus_gx_nelfelink", "2-4", "Resume francais", cacher: true);
        Assert.Equal("Dune II", noeud.Element("name")!.Value);
        Assert.Equal("true", noeud.Element("hidden")!.Value);
        Assert.Equal("2-4", noeud.Element("players")!.Value);
        Assert.Equal("Resume francais", noeud.Element("desc")!.Value);
        Assert.Equal("genesis_plus_gx_nelfelink", noeud.Element("core")!.Value);
        Assert.Equal("./media/images/dune.png", noeud.Element("image")!.Value); // les medias deja la sont gardes
        Assert.Null(noeud.Element("md5"));
        Assert.DoesNotContain(Md5Origine, noeud.ToString());

        // Option coupee : le <hidden> que nous avions pose est retire, celui du joueur ne l'est jamais.
        GamelistUpdateService.ChampsDuJeuDerive(noeud, "./Dune II Multiplayer (NelfePlay).md", "x", "Dune II", "c", "2-4", "r", cacher: false);
        Assert.Null(noeud.Element("hidden"));
        var duJoueur = new XElement("game", new XElement("hidden", "true"));
        GamelistUpdateService.ChampsDuJeuDerive(duJoueur, "./x.md", "x", "T", "c", null, null, cacher: false);
        Assert.Equal("true", duJoueur.Element("hidden")!.Value);

        // Sans fiche : rien d'ajoute, et une valeur deja la n'est pas effacee.
        var nu = new XElement("game", new XElement("desc", "garde"));
        GamelistUpdateService.ChampsDuJeuDerive(nu, "./x.md", "x", "Titre", "c", null, null);
        Assert.Equal("garde", nu.Element("desc")!.Value);
        Assert.Null(nu.Element("players"));
    }

    [Fact]
    public void Le_jeu_derive_reste_visible_par_defaut_et_le_cache_d_une_ancienne_version_est_nettoye()
    {
        Assert.False(new NelfePlayOptions().HideExtendGamesFromSystem);

        // Gamelist d'une borne qui avait cache le jeu (hidden + marque) : nettoyee au passage, option a faux.
        var cache = new XElement("game", new XElement("hidden", "true"), new XElement(GamelistUpdateService.MarqueCacheeParExtend, "true"));
        GamelistUpdateService.ChampsDuJeuDerive(cache, "./x.md", "x", "Dune II", "c", null, null, cacher: false);
        Assert.Null(cache.Element("hidden"));
        Assert.Null(cache.Element(GamelistUpdateService.MarqueCacheeParExtend));

        // hidden du joueur (sans marque) : garde.
        var duJoueur = new XElement("game", new XElement("hidden", "true"));
        GamelistUpdateService.ChampsDuJeuDerive(duJoueur, "./x.md", "x", "Dune II", "c", null, null, cacher: false);
        Assert.Equal("true", duJoueur.Element("hidden")!.Value);
        Assert.Null(duJoueur.Element(GamelistUpdateService.MarqueCacheeParExtend));
    }

    // ---- le service Extend passe joueurs et resume dans la langue de la borne ----

    [Theory]
    [InlineData("fr", "Resume francais")]
    [InlineData("de", "English summary")]
    public void Le_service_Extend_declare_la_fiche_dans_la_langue_de_la_borne(string langue, string attendu)
    {
        var source = new byte[2048];
        for (var i = 0; i < source.Length; i++) { source[i] = (byte)(i * 7 + 1); }
        var patch = new byte[] { (byte)'P', (byte)'A', (byte)'T', (byte)'C', (byte)'H', 0, 0, 16, 0, 2, 0xDE, 0xAD, (byte)'E', (byte)'O', (byte)'F' };
        Assert.True(PatchIps.Appliquer(source, patch, ExtendCatalogue.PlafondResultat, out var resultat, out var erreur), erreur);
        var resources = Path.Combine(_racine, "r-" + langue, "resources");
        var roms = Path.Combine(_racine, "r-" + langue, "roms");
        var dossier = Path.Combine(roms, "megadrive");
        Directory.CreateDirectory(dossier);
        Directory.CreateDirectory(Path.Combine(resources, "extend", "patches", "megadrive", "jeu"));
        File.WriteAllBytes(Path.Combine(resources, "extend", "patches", "megadrive", "jeu", "1.0.ips"), patch);
        File.WriteAllBytes(Path.Combine(dossier, "Jeu (Europe).md"), source);

        var fiche = Dune();
        fiche.Id = "megadrive/jeu";
        fiche.Result = new ExtendResultat { Sha256 = Sha(resultat!), Size = resultat!.Length, File = "Jeu Multiplayer (NelfePlay).md" };
        fiche.Source = new ExtendSource { Sha256 = Sha(source), Size = source.Length, Label = "Jeu (Europe)" };
        fiche.Patch = new ExtendPatch { Format = "ips", Path = "extend/patches/megadrive/jeu/1.0.ips", Sha256 = Sha(patch), Size = patch.Length };
        File.WriteAllText(Path.Combine(resources, "extend", "catalogue.json"),
            JsonSerializer.Serialize(new { schema = ExtendCatalogue.Schema, conversions = new[] { fiche } }));

        var inscrites = new List<string>();
        var nomsAffiches = new List<string>();
        var service = new ExtendRomsService(reglages: new ExtendRomsService.Reglages
        {
            RacineResources = resources, RacineRoms = roms, FichierEtat = Path.Combine(_racine, "r-" + langue, "extend.json"),
            PartieEnCours = () => false, Actif = () => true, Api = new Version(1, 9, 227),
            CacherDeLaListe = () => true,
            Declarer = (_, chemin, nom, _) => { nomsAffiches.Add(nom); return true; },
            DeclarerFiche = (systeme, chemin, joueurs, description, cacher) =>
            {
                inscrites.Add(Path.GetFileName(chemin) + "|" + joueurs + "|" + description + "|" + cacher);
                return true;
            },
            LangueDesJeux = () => langue,
            Retirer = (_, _) => true, CoeurPose = _ => true,
        });
        Assert.True(service.Passe("essai", CancellationToken.None));
        Assert.Equal(["Jeu Multiplayer (NelfePlay).md|2-4|" + attendu + "|True"], inscrites);
        Assert.Equal(["Dune II"], nomsAffiches);
    }

    private static string Sha(byte[] octets) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(octets)).ToLowerInvariant();

    [Fact]
    public void Le_nom_affiche_est_fiche_title_puis_title_et_la_region_des_medias_passe_en_tete()
    {
        Assert.Equal("Dune II", ExtendIdentite.Nom(Dune()));
        Assert.Equal("Dune II Multiplayer", ExtendIdentite.Nom(Dune(avecFiche: false)));
        var sansTitre = Dune(); sansTitre.Fiche!.Title = " ";
        Assert.Equal("Dune II Multiplayer", ExtendIdentite.Nom(sansTitre));
        Assert.Equal("eu", ExtendIdentite.RegionDesMedias(Dune()));
        Assert.Null(ExtendIdentite.RegionDesMedias(Dune(avecFiche: false)));

        Assert.Equal(["eu", "fr", "us"], ExtendIdentite.RegionsAvecPreferee(["fr", "EU", "us"], "eu"));
        Assert.Equal(["fr", "us"], ExtendIdentite.RegionsAvecPreferee(["fr", "us"], null));
    }

    [Fact]
    public void Le_logo_HD_de_la_region_de_la_fiche_passe_avant_un_logo_ordinaire_d_une_autre_region()
    {
        // Ce que la boucle des types produisait : tous les « wheel » (dont le « wheel » sans region, l'americain de Dune II) avant « wheel-hd(eu) ».
        IReadOnlyList<string> avant = ["wheel(eu)", "wheel(wor)", "wheel", "wheel(us)", "wheel-hd(eu)", "wheel-hd(wor)", "wheel-hd"];
        var apres = ExtendIdentite.TypesRegionDeLaFicheDabord(avant, ["wheel", "wheel-hd"], "eu");
        Assert.Equal(["wheel(eu)", "wheel-hd(eu)", "wheel(wor)", "wheel", "wheel(us)", "wheel-hd(wor)", "wheel-hd"], apres);

        // Sans region de fiche (jeu ordinaire) : rien ne change.
        Assert.Same(avant, ExtendIdentite.TypesRegionDeLaFicheDabord(avant, ["wheel", "wheel-hd"], null));
    }

    // ---- le catalogue ----

    [Fact]
    public void Le_catalogue_lit_le_bloc_fiche_et_une_fiche_sans_bloc_reste_valide()
    {
        var json = JsonSerializer.Serialize(new { schema = ExtendCatalogue.Schema, conversions = new[] { Dune(), Autre() } });
        using var flux = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var catalogue = ExtendCatalogue.Lire(flux, new Version(1, 9, 227), out var erreur, out var ecartees);
        Assert.Null(erreur);
        Assert.Empty(ecartees);
        Assert.Equal(2, catalogue!.Conversions.Count);
        Assert.Equal("2-4", ExtendIdentite.Joueurs(catalogue.Conversions[0].Fiche));
        Assert.Null(catalogue.Conversions[1].Fiche);
    }

    private static ExtendConversion Autre()
    {
        var f = Dune(avecFiche: false);
        f.Id = "megadrive/autre"; f.Result!.File = "Autre (NelfePlay).md";
        return f;
    }

    [Fact]
    public void Le_lecteur_du_catalogue_reconnait_la_rom_derivee_et_suit_le_fichier()
    {
        var resources = Path.Combine(_racine, "resources");
        Directory.CreateDirectory(Path.Combine(resources, "extend"));
        var chemin = Path.Combine(resources, "extend", "catalogue.json");
        File.WriteAllText(chemin, JsonSerializer.Serialize(new { schema = ExtendCatalogue.Schema, conversions = new[] { Dune() } }));
        var lecteur = new ExtendFiches(() => resources, () => new Version(1, 9, 227));
        Assert.NotNull(lecteur.Reconnaitre("megadrive", "Dune II Multiplayer (NelfePlay).md"));
        Assert.Null(lecteur.Reconnaitre("megadrive", "Autre.md"));

        File.WriteAllText(chemin, JsonSerializer.Serialize(new { schema = ExtendCatalogue.Schema, conversions = new[] { Autre() } }));
        File.SetLastWriteTimeUtc(chemin, DateTime.UtcNow.AddMinutes(1));
        Assert.Null(lecteur.Reconnaitre("megadrive", "Dune II Multiplayer (NelfePlay).md"));
        Assert.NotNull(lecteur.Reconnaitre("megadrive", "Autre (NelfePlay).md"));

        File.Delete(chemin);
        Assert.Empty(new ExtendFiches(() => resources).Fiches());
    }

    [Fact]
    public void La_fiche_du_Data_Pack_porte_son_bloc_fiche_si_le_Data_Pack_est_la()
    {
        var pack = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        var fichier = pack is null ? null : Path.Combine(pack, "extend", "catalogue.json");
        if (fichier is null || !File.Exists(fichier))
        {
            return;
        }

        using var flux = File.OpenRead(fichier);
        var catalogue = ExtendCatalogue.Lire(flux, new Version(99, 0, 0), out var erreur, out var ecartees);
        Assert.True(catalogue is not null, erreur);
        Assert.Empty(ecartees);
        foreach (var c in catalogue!.Conversions.Where(c => c.Fiche is not null))
        {
            Assert.NotNull(ExtendIdentite.Origine(c));
            Assert.NotNull(ExtendIdentite.Description(c.Fiche, "fr"));
            Assert.NotNull(ExtendIdentite.Joueurs(c.Fiche));
            Assert.Equal(6, ExtendIdentite.Resumes(c.Fiche).Count);
        }
    }
}

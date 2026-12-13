using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using RetroBat.Api.Adventure;
using RetroBat.Api.Media;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// DIABLO PAR LE COEUR DEVILUTIONX NELFEPLAY (03/12/2026, nelfeplay.5) : les calculs purs et les fichiers de l'integration : le dossier
/// « .game », les assets du coeur, l'emulateur libretro ajoute au systeme d'ES, l'identite du joueur, la sauvegarde de groupe. Aucun
/// reseau, aucun RetroArch, aucun vrai jeu.
/// </summary>
public class DiabloDevilutionxTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "diablo-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_racine, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    // ── le dossier « .game » ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("C:\\RetroBat\\roms\\devilutionx\\diablo.game", true)]
    [InlineData("C:\\RetroBat\\roms\\devilutionx\\Diablo.GAME\\", true)]
    [InlineData("C:\\RetroBat\\roms\\devilutionx\\diablo.mpq", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Un_nom_en_game_est_un_dossier_game(string? chemin, bool attendu)
        => Assert.Equal(attendu, ContenuDuDossierGame.EstUnNomDeDossierGame(chemin));

    [Fact]
    public void Le_contenu_d_un_dossier_game_est_son_fichier_mpq_quelle_que_soit_la_casse()
    {
        var dossier = Path.Combine(_racine, "diablo.game");
        Directory.CreateDirectory(dossier);
        var mpq = Path.Combine(dossier, "diabdat.mpq");
        File.WriteAllText(mpq, "x");

        Assert.Equal(mpq, ContenuDuDossierGame.Fichier(dossier), ignoreCase: true);
        Assert.Equal(mpq, ContenuDuDossierGame.Contenu(dossier), ignoreCase: true);
    }

    [Fact]
    public void Un_dossier_game_vide_ou_un_fichier_ordinaire_ne_changent_pas()
    {
        var vide = Path.Combine(_racine, "vide.game");
        Directory.CreateDirectory(vide);
        var rom = Path.Combine(_racine, "x.gba");
        File.WriteAllText(rom, "x");

        Assert.Null(ContenuDuDossierGame.Fichier(vide));
        Assert.Equal(vide, ContenuDuDossierGame.Contenu(vide));
        Assert.Null(ContenuDuDossierGame.Fichier(rom));
        Assert.Equal(rom, ContenuDuDossierGame.Contenu(rom));
    }

    [Fact]
    public void L_inventaire_liste_un_dossier_game_qui_contient_le_contenu_et_ignore_les_autres()
    {
        var racine = Path.Combine(_racine, "roms", "devilutionx");
        Directory.CreateDirectory(Path.Combine(racine, "diablo.game"));
        File.WriteAllText(Path.Combine(racine, "diablo.game", "DIABDAT.MPQ"), "x");
        Directory.CreateDirectory(Path.Combine(racine, "autre.game"));
        File.WriteAllText(Path.Combine(racine, "autre.game", "readme.txt"), "x");

        var inventaire = new InstalledGameCatalog(new SansDefinition(), logger: null, romsRoot: Path.Combine(_racine, "roms"), ramRoot: Path.Combine(_racine, "ram"));
        var jeu = Assert.Single(inventaire.Enumerate(["devilutionx"], avecGroupe: false));

        Assert.Equal(Path.Combine(racine, "diablo.game"), jeu.AbsolutePath, ignoreCase: true);
    }

    private sealed class SansDefinition : RetroBat.Api.Media.IScoreSlugResolver
    {
        public string? ResolveScoreSlug(string systemId, string? romFileName, string? md5, string? cheevosHash) => null;
    }

    [Fact]
    public void Le_jeu_garde_son_dossier_et_le_fichier_est_celui_du_contenu()
    {
        var dossier = Path.Combine(_racine, "diablo.game");
        Directory.CreateDirectory(dossier);
        File.WriteAllText(Path.Combine(dossier, "DIABDAT.MPQ"), "x");
        var jeu = new MultiplayerInstalledGame(new MultiplayerGame { Id = "devilutionx/diablo", System = "devilutionx" }, dossier, null, "md5");

        Assert.Equal(dossier, jeu.Path);
        Assert.Equal(Path.Combine(dossier, "DIABDAT.MPQ"), jeu.Fichier);
        var rom = new MultiplayerInstalledGame(new MultiplayerGame { Id = "gba/x", System = "gba" }, Path.Combine(_racine, "x.gba"), null, "md5");
        Assert.Equal(rom.Path, rom.Fichier);
    }

    // ── les assets du coeur ────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("fonts/dejavu.ttf", "fonts/dejavu.ttf")]
    [InlineData("data\\boxleftend.clx", "data/boxleftend.clx")]
    [InlineData("a.gmo", "a.gmo")]
    public void Un_chemin_d_asset_sur_est_garde(string entree, string attendu)
        => Assert.Equal(attendu, MultiplayerAssetsDuCoeur.CheminSur(entree));

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/windows/x.dll")]
    [InlineData("a//b")]
    [InlineData("dossier/")]
    [InlineData("a/./b")]
    [InlineData("nom.")]
    [InlineData("")]
    [InlineData(null)]
    public void Un_chemin_d_asset_hors_du_dossier_est_refuse(string? entree)
        => Assert.Null(MultiplayerAssetsDuCoeur.CheminSur(entree));

    [Fact]
    public void Le_manifeste_se_lit_a_la_mode_sha256sum_et_refuse_le_douteux()
    {
        var a = new string('a', 64);
        var b = new string('B', 64);
        var m = MultiplayerAssetsDuCoeur.LireLeManifeste($"{a}  ./fonts/x.ttf\n{b} *data/y.clx\r\n")!;
        Assert.Equal(a, m["fonts/x.ttf"]);
        Assert.Equal(new string('b', 64), m["data/y.clx"]);
        Assert.Null(MultiplayerAssetsDuCoeur.LireLeManifeste($"{a}  ../x\n"));
        Assert.Null(MultiplayerAssetsDuCoeur.LireLeManifeste("zz  x\n"));
        Assert.Null(MultiplayerAssetsDuCoeur.LireLeManifeste(""));
    }

    private string Archive(string nom, IDictionary<string, string> fichiers, bool manifeste = true, string? fausseEmpreinte = null)
    {
        var chemin = Path.Combine(_racine, nom);
        Directory.CreateDirectory(_racine);
        using (var zip = ZipFile.Open(chemin, ZipArchiveMode.Create))
        {
            var lignes = new StringBuilder();
            foreach (var (chemin2, contenu) in fichiers)
            {
                using (var flux = zip.CreateEntry(chemin2).Open())
                {
                    flux.Write(Encoding.UTF8.GetBytes(contenu));
                }

                lignes.Append(fausseEmpreinte ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(contenu))).ToLowerInvariant()).Append("  ").Append(chemin2).Append('\n');
            }

            if (manifeste)
            {
                using var flux = zip.CreateEntry("SHA256SUMS").Open();
                flux.Write(Encoding.UTF8.GetBytes(lignes.ToString()));
            }
        }

        return chemin;
    }

    [Fact]
    public void Les_assets_se_posent_verifies_puis_ne_sont_pas_refaits()
    {
        var cible = Path.Combine(_racine, "bios", "devilutionx", "assets");
        var archive = Archive("v1.zip", new Dictionary<string, string> { ["fonts/a.ttf"] = "AAA", ["bg.gmo"] = "BBB" });

        var premier = MultiplayerAssetsDuCoeur.Poser(archive, cible);
        Assert.True(premier.Pose);
        Assert.Equal(2, premier.Fichiers);
        Assert.Equal("AAA", File.ReadAllText(Path.Combine(cible, "fonts", "a.ttf")));
        Assert.False(File.Exists(Path.Combine(cible, "SHA256SUMS")));
        Assert.True(MultiplayerAssetsDuCoeur.EstPose(cible));

        Assert.False(MultiplayerAssetsDuCoeur.Poser(archive, cible).Pose);
        Assert.False(Directory.Exists(cible + ".nelfeplay-tmp"));
    }

    [Fact]
    public void Une_autre_version_refait_le_dossier_sans_reste_de_l_ancienne()
    {
        var cible = Path.Combine(_racine, "assets");
        MultiplayerAssetsDuCoeur.Poser(Archive("v1.zip", new Dictionary<string, string> { ["vieux.txt"] = "1", ["commun.txt"] = "1" }), cible);

        var maj = MultiplayerAssetsDuCoeur.Poser(Archive("v2.zip", new Dictionary<string, string> { ["commun.txt"] = "2", ["neuf.txt"] = "2" }), cible);

        Assert.True(maj.Pose);
        Assert.False(File.Exists(Path.Combine(cible, "vieux.txt")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(cible, "commun.txt")));
        Assert.True(File.Exists(Path.Combine(cible, "neuf.txt")));
        Assert.False(Directory.Exists(cible + ".nelfeplay-old"));
    }

    [Fact]
    public void Une_archive_refusee_laisse_l_ancien_dossier_intact()
    {
        var cible = Path.Combine(_racine, "assets");
        MultiplayerAssetsDuCoeur.Poser(Archive("v1.zip", new Dictionary<string, string> { ["a.txt"] = "1" }), cible);

        Assert.Throws<InvalidDataException>(() => MultiplayerAssetsDuCoeur.Poser(Archive("sans.zip", new Dictionary<string, string> { ["a.txt"] = "2" }, manifeste: false), cible));
        Assert.Throws<InvalidDataException>(() => MultiplayerAssetsDuCoeur.Poser(Archive("faux.zip", new Dictionary<string, string> { ["a.txt"] = "2" }, fausseEmpreinte: new string('0', 64)), cible));
        Assert.Throws<InvalidDataException>(() => MultiplayerAssetsDuCoeur.Poser(Archive("slip.zip", new Dictionary<string, string> { ["../evil.txt"] = "2" }), cible));

        Assert.Equal("1", File.ReadAllText(Path.Combine(cible, "a.txt")));
        Assert.False(Directory.Exists(cible + ".nelfeplay-tmp"));
        Assert.False(File.Exists(Path.Combine(_racine, "evil.txt")));
    }

    // ── le systeme d'ES et le coeur ────────────────────────────────────────────────────────────────

    private const string EsSystems = """
        <systemList>
          <system>
            <name>devilutionx</name>
            <emulators><emulator name="devilutionx"><cores><core>devilutionx</core></cores></emulator></emulators>
          </system>
          <system>
            <name>gba</name>
            <emulators><emulator name="libretro"><cores><core>mgba</core></cores></emulator></emulators>
          </system>
        </systemList>
        """;

    [Fact]
    public void Le_systeme_devilutionx_recoit_l_emulateur_libretro_apres_l_exe_autonome()
    {
        var diablo = MultiplayerCoeursService.Coeurs.Single(c => c.Nom == MultiplayerCoeursService.DevilutionxNelfePlay);

        var cfg = MultiplayerCoeursService.EsSystemsNelfePlay(EsSystems, [diablo])!;

        var systeme = System.Xml.Linq.XDocument.Parse(cfg.Substring(cfg.IndexOf("<systemList", StringComparison.Ordinal))).Root!.Elements("system").Single();
        var emulateurs = systeme.Element("emulators")!.Elements("emulator").Select(e => (string) e.Attribute("name")!).ToList();
        Assert.Equal(["devilutionx", "libretro"], emulateurs);
        Assert.Equal("devilutionx_nelfeplay", (string?) systeme.Element("emulators")!.Elements("emulator").Last().Element("cores")!.Element("core"));
        Assert.Equal("devilutionx", (string?) systeme.Element("emulators")!.Elements("emulator").First().Element("cores")!.Element("core"));
        // Idempotent : la meme entree donne le meme fichier.
        Assert.Equal(cfg, MultiplayerCoeursService.EsSystemsNelfePlay(EsSystems, [diablo]));
    }

    [Fact]
    public void Un_coeur_sans_ajout_libretro_saute_toujours_un_systeme_sans_libretro()
    {
        var sans = new MultiplayerCoeurLivre("devilutionx", "autre_coeur", ["a.dll"], "a.info", "x");
        Assert.Null(MultiplayerCoeursService.EsSystemsNelfePlay(EsSystems, [sans]));
    }

    [Fact]
    public void Le_coeur_diablo_livre_sa_dll_sa_licence_sa_fiche_et_ses_assets_et_se_pose_avec_eux()
    {
        var diablo = MultiplayerCoeursService.Coeurs.Single(c => c.Nom == MultiplayerCoeursService.DevilutionxNelfePlay);

        Assert.Equal(["tools/cores/devilutionx_nelfeplay_libretro.dll", "tools/cores/devilutionx_nelfeplay_license.txt",
            "tools/cores/devilutionx_nelfeplay_libretro.info", "tools/cores/devilutionx_nelfeplay_assets.zip"], diablo.CheminsDesOutils);
        Assert.Equal("devilutionx", diablo.Systeme);
        Assert.True(diablo.AjouterLibretro);
        Assert.EndsWith(Path.Combine("bios", "devilutionx", "assets"), diablo.DossierDesAssetsChezRetroBat);
    }

    // ── l'identite du joueur ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Qarak", "Qarak")]
    [InlineData("Joueur Un!", "JoueurUn!")]
    [InlineData("Ñandú_[2]", "and_[2]")]
    [InlineData("PseudoBeaucoupTropLongPourLeCoeur", "PseudoBeaucoupT")]
    [InlineData("", "player")]
    [InlineData(null, "player")]
    [InlineData("###", "player")]
    public void Le_nom_du_heros_est_celui_que_le_coeur_garde(string? pseudo, string attendu)
        => Assert.Equal(attendu, MultiplayerIdentiteDuJoueur.NomDuHeros(pseudo));

    [Fact]
    public void L_identite_est_la_poignee_du_compte_jamais_le_pseudo_et_tient_sur_une_ligne_de_64_octets()
    {
        Assert.Equal("3fa9c2d41b", MultiplayerIdentiteDuJoueur.Identite("3fa9c2d41b", "Pseudo"));
        Assert.Equal("Pseudo", MultiplayerIdentiteDuJoueur.Identite("", "Pseudo"));
        Assert.Equal("player", MultiplayerIdentiteDuJoueur.Identite(null, null));
        Assert.Equal("ab", MultiplayerIdentiteDuJoueur.Identite("a\r\nb\u0000", "x"));
        var longue = MultiplayerIdentiteDuJoueur.Identite(new string('z', 200), "x");
        Assert.Equal(64, Encoding.UTF8.GetByteCount(longue));
        Assert.Equal(64, MultiplayerIdentiteDuJoueur.Identite(new string('é', 100), "x").Length * 2);
    }

    [Fact]
    public void Le_fichier_player_ini_porte_l_id_et_le_nom_sur_deux_lignes()
        => Assert.Equal("id=h-77\nname=Qarak\n", MultiplayerIdentiteDuJoueur.Contenu("h-77", "Qarak"));

    [Fact]
    public void Le_fichier_d_identite_s_ecrit_pour_le_joueur_de_cette_borne_dans_le_dossier_de_sauvegardes()
    {
        var jeu = new MultiplayerGame { Id = "devilutionx/diablo", System = "devilutionx", IdentityFile = "devilutionx-nelfeplay/diablo/adventure/player.ini" };
        var salle = new MultiplayerRoom
        {
            Room = "r", Game = jeu.Id,
            Players =
            [
                new MultiplayerJoueur { Seat = 1, Handle = "h-hote", Pseudo = "Hote", Host = true },
                new MultiplayerJoueur { Seat = 2, Handle = "h-moi", Pseudo = "Moi!", You = true },
            ],
        };

        var chemin = MultiplayerIdentiteDuJoueur.Poser(jeu, salle, Path.Combine(_racine, "saves", "av-1"));

        Assert.Equal(Path.Combine(_racine, "saves", "av-1", "devilutionx-nelfeplay", "diablo", "adventure", "player.ini"), chemin);
        Assert.Equal("id=h-moi\nname=Moi!\n", File.ReadAllText(chemin!));
        // Reecrit a chaque lancement.
        MultiplayerIdentiteDuJoueur.Poser(jeu with { IdentityFile = jeu.IdentityFile }, salle with { Players = [new MultiplayerJoueur { Seat = 1, Handle = "h-autre", Pseudo = "Autre", You = true }] }, Path.Combine(_racine, "saves", "av-1"));
        Assert.Equal("id=h-autre\nname=Autre\n", File.ReadAllText(chemin!));
    }

    [Theory]
    [InlineData("../player.ini")]
    [InlineData("/player.ini")]
    [InlineData("C:/player.ini")]
    [InlineData("a/../../player.ini")]
    public void Un_fichier_d_identite_qui_sortirait_du_dossier_n_est_jamais_ecrit(string relatif)
    {
        var jeu = new MultiplayerGame { Id = "devilutionx/diablo", IdentityFile = relatif };
        Assert.Null(MultiplayerIdentiteDuJoueur.Poser(jeu, new MultiplayerRoom { Players = [new MultiplayerJoueur { You = true, Handle = "h" }] }, Path.Combine(_racine, "saves")));
        Assert.False(File.Exists(Path.Combine(_racine, "player.ini")));
    }

    [Fact]
    public void En_partie_libre_les_heros_ont_leur_dossier_propre_et_les_autres_jeux_rien()
    {
        var diablo = new MultiplayerGame { Id = "devilutionx/diablo", IdentityFile = "x/player.ini" };
        var reglages = MultiplayerIdentiteDuJoueur.ReglagesDuLanceur(diablo)!;

        Assert.EndsWith(Path.Combine("state", "nelfeplay", "multiplayer", "saves", "devilutionx-diablo"), reglages["retroarch.savefile_directory"]);
        Assert.Equal("false", reglages["retroarch.sort_savefiles_enable"]);
        Assert.Null(MultiplayerIdentiteDuJoueur.ReglagesDuLanceur(new MultiplayerGame { Id = "gba/x" }));
        Assert.Equal("jeu", MultiplayerIdentiteDuJoueur.NomDeDossier("../.."));
    }

    // ── la sauvegarde de groupe (calculs purs) ─────────────────────────────────────────────────────

    private static byte[] Groupe(string charge = "x") => Encoding.ASCII.GetBytes("NPAZ" + new string('.', 60) + charge);

    [Fact]
    public void Un_fichier_de_groupe_porte_le_conteneur_du_coeur()
    {
        Assert.True(AdventureGroupe.EstUnGroupe(Groupe()));
        Assert.False(AdventureGroupe.EstUnGroupe("PK\u0003\u0004"u8.ToArray()));
        Assert.False(AdventureGroupe.EstUnGroupe(Encoding.ASCII.GetBytes("NPAZ")));
        Assert.False(AdventureGroupe.EstUnGroupe([]));
    }

    [Fact]
    public void Les_chemins_du_groupe_viennent_du_catalogue_et_ne_sortent_jamais_du_dossier()
    {
        var c = AdventureGroupe.Chemins(Path.Combine(_racine, "saves"), new AdventureGroupSave())!;
        Assert.EndsWith(Path.Combine("devilutionx-nelfeplay", "diablo", "adventure", "group.npa"), c.Fichier);
        Assert.EndsWith("save.request", c.Demande);
        Assert.EndsWith("status.json", c.Statut);
        Assert.Null(AdventureGroupe.Chemins(_racine, new AdventureGroupSave { Dir = "../dehors" }));
        Assert.Null(AdventureGroupe.Chemins(_racine, new AdventureGroupSave { File = "a/../../x" }));
        Assert.Null(AdventureGroupe.Chemins(_racine, new AdventureGroupSave { Request = "C:/x" }));
        Assert.Null(AdventureGroupe.Chemins(_racine, new AdventureGroupSave { Kind = "autre" }));
        Assert.Null(AdventureGroupe.Chemins(_racine, null));
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-4, 30)]
    [InlineData(2, 5)]
    [InlineData(45, 45)]
    [InlineData(900, 120)]
    public void L_attente_de_la_fin_est_bornee(int demande, int attendu)
        => Assert.Equal(TimeSpan.FromSeconds(attendu), AdventureGroupe.AttenteDeLaFin(new AdventureGroupSave { EndWaitS = demande }));

    [Fact]
    public void Le_statut_du_coeur_se_lit_et_un_statut_douteux_est_ignore()
    {
        var s = AdventureGroupe.LireLeStatut("""
            {"format":1,"role":"host","seat":2,"phase":4,"resume":"exact","generation":7,"saves_this_session":3,"reason":"timer","request":"done","last_error":"","bundle_sha256":"ab","bundle_size":470000}
            """)!;
        Assert.Equal("host", s.Role);
        Assert.Equal(4, s.Phase);
        Assert.Equal("exact", s.Resume);
        Assert.Equal(7, s.Generation);
        Assert.Equal(3, s.SauvegardesDeLaSeance);
        Assert.Equal("timer", s.Raison);
        Assert.Equal("done", s.Demande);
        Assert.Equal(470000, s.TailleDuFichier);
        Assert.Null(AdventureGroupe.LireLeStatut("{ pas du json"));
        Assert.Null(AdventureGroupe.LireLeStatut(""));
        Assert.Null(AdventureGroupe.LireLeStatut("[1]"));
    }

    [Theory]
    [InlineData(null, "a", 100, true)]       // aventure neuve : premier fichier du coeur
    [InlineData("a", "a", 100, false)]       // le fichier pose au depart n'est pas une version
    [InlineData("a", "b", 100, true)]
    [InlineData("a", "b", 0, false)]
    [InlineData("a", null, 0, false)]
    [InlineData("a", "b", 16 * 1024 * 1024, true)]
    [InlineData("a", "b", 16 * 1024 * 1024 + 1, false)] // plus qu'un objet du site
    public void Une_version_de_groupe_part_quand_le_fichier_change_et_tient_dans_un_objet(string? vue, string? lue, long taille, bool attendu)
        => Assert.Equal(attendu, AdventureGroupe.ADeposer(vue, lue, taille));

    [Fact]
    public void La_fin_de_seance_attend_le_nouveau_fichier_ou_le_done_du_coeur()
    {
        Assert.True(AdventureGroupe.FinPrete("a", "b", null, 0));
        Assert.False(AdventureGroupe.FinPrete("a", "a", null, 0));
        Assert.False(AdventureGroupe.FinPrete("a", null, null, 0));
        var fait = AdventureGroupe.LireLeStatut("""{"request":"done","generation":5}""");
        Assert.True(AdventureGroupe.FinPrete("a", "a", fait, 4));
        Assert.False(AdventureGroupe.FinPrete("a", "a", fait, 5));
        Assert.False(AdventureGroupe.FinPrete("a", "a", AdventureGroupe.LireLeStatut("""{"request":"pending","generation":9}"""), 4));
    }

    [Theory]
    [InlineData("start", false, "regular")]
    [InlineData("timer", false, "regular")]
    [InlineData("level", false, "regular")]
    [InlineData("request", false, "end")]
    [InlineData("timer", true, "end")]
    [InlineData(null, true, "end")]
    public void La_raison_de_la_version_de_groupe(string? raisonDuCoeur, bool fin, string attendu)
        => Assert.Equal(attendu, AdventureGroupe.Raison(raisonDuCoeur, fin));

    // ── le suivi sur disque ────────────────────────────────────────────────────────────────────────

    private AdventureSuiviDuGroupe Suivi(string? depart = null)
        => new(AdventureGroupe.Chemins(Path.Combine(_racine, "saves"), new AdventureGroupSave())!, TimeSpan.FromSeconds(30), depart);

    [Fact]
    public void Le_suivi_pose_le_fichier_d_une_version_une_seule_fois_et_retire_celui_d_une_aventure_neuve()
    {
        var suivi = Suivi();
        var octets = Groupe("v1");

        var empreinte = suivi.Poser(octets);

        Assert.Equal(AdventureGroupe.Empreinte(octets), empreinte);
        Assert.Equal(octets, suivi.Lire());
        var date = File.GetLastWriteTimeUtc(suivi.Chemins.Fichier);
        Assert.Equal(empreinte, suivi.Poser(octets));
        Assert.Equal(date, File.GetLastWriteTimeUtc(suivi.Chemins.Fichier));
        Assert.Null(suivi.Poser(null));
        Assert.Null(suivi.Lire());
    }

    [Fact]
    public void Le_suivi_demande_la_sauvegarde_et_efface_les_temoins_d_avant()
    {
        var suivi = Suivi();
        Directory.CreateDirectory(suivi.Chemins.Dossier);
        File.WriteAllText(suivi.Chemins.Statut, "{\"request\":\"done\"}");
        File.WriteAllText(suivi.Chemins.Demande, "vieille");

        suivi.EffacerLesTemoins();
        Assert.False(File.Exists(suivi.Chemins.Statut));
        Assert.False(File.Exists(suivi.Chemins.Demande));

        Assert.True(suivi.DemanderLaSauvegarde());
        Assert.Equal("end", File.ReadAllText(suivi.Chemins.Demande));
        Assert.Null(suivi.Statut());
        File.WriteAllText(suivi.Chemins.Statut, "{\"request\":\"done\",\"generation\":3}");
        Assert.Equal(3, suivi.Statut()!.Generation);
    }

    // ── les catalogues du Data Pack (quand le poste a l'entree) ────────────────────────────────────

    private static string? CataloguesDuDataPack(string collection)
    {
        var env = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        if (!string.IsNullOrWhiteSpace(env)) return Path.Combine(env, collection, "catalogue.json");
        var chemin = Path.Combine(@"E:\RetroBat\plugins\RetroBat-DataPack", collection, "catalogue.json");
        // Le Data Pack du poste peut etre en retard sur cette branche : le test ne juge que s'il a l'entree.
        return File.Exists(chemin) && File.ReadAllText(chemin).Contains("\"devilutionx/diablo\"", StringComparison.Ordinal) ? chemin : null;
    }

    [Fact]
    public void Diablo_est_au_catalogue_multiplayer_en_partie_libre_avec_le_coeur_et_l_entree_automatique()
    {
        if (CataloguesDuDataPack("multiplayer") is not { } chemin) return;
        var catalogue = new MultiplayerCatalogueStore(logger: null, path: chemin).Lire(out var erreur);
        Assert.Null(erreur);
        var jeu = Assert.Single(catalogue!.Games, g => g.Id == "devilutionx/diablo");
        var coeur = catalogue.CoreOf(jeu)!;

        Assert.Equal("devilutionx", jeu.System);
        Assert.Equal("coop", jeu.Family);
        Assert.Equal(MultiplayerLevels.Classique, jeu.Level);
        Assert.Equal(4, jeu.Players);
        Assert.Null(jeu.RankingEnd);
        Assert.Equal(["011bc6518e6166206231080a4440b373"], jeu.Content!.Md5);
        Assert.Contains(517501282L, jeu.Content.Size);
        Assert.Equal("devilutionx_nelfeplay", coeur.Core);
        var options = MultiplayerLaunchPlan.OptionsDuCoeur(coeur, 3, 2);
        Assert.Equal("auto", options["devilutionx_nelfeplay_party"]);
        Assert.Equal("off", options["devilutionx_nelfeplay_adventure"]);
        Assert.Equal("3", options["devilutionx_nelfeplay_players"]);
        Assert.Equal("2", options["devilutionx_nelfeplay_seat"]);
        Assert.Equal("none", options["devilutionx_nelfeplay_checkpoint"]);
        Assert.Equal("devilutionx-nelfeplay/diablo/adventure/player.ini", jeu.IdentityFile);
        Assert.False(jeu.AdmisPar(new Version(1, 9, 241)));
        // Le min_api suit le coeur livre (1.9.242, puis 1.9.249, 1.9.250...) : l'API EN CONSTRUCTION doit l'admettre (un Data Pack qui
        // exigerait une API plus recente que celle qu'on livre retirerait Diablo aux bornes a jour). Avant : 1.9.242 en dur (faux des la 1.9.249).
        Assert.True(jeu.AdmisPar(typeof(MultiplayerCatalogueStore).Assembly.GetName().Version!), $"min_api {jeu.MinApi} au-dessus de l'API construite");
    }

    [Fact]
    public void Diablo_est_au_catalogue_adventure_avec_sa_sauvegarde_de_groupe_et_sans_cartouche_ni_depart()
    {
        if (CataloguesDuDataPack("adventure") is not { } chemin) return;
        var entree = Assert.Single(new AdventureCatalogueStore(path: chemin).Entrees(out var erreur), e => e.Jeu.Id == "devilutionx/diablo");
        Assert.Null(erreur);

        Assert.Equal(4, entree.Jeu.Players);
        Assert.Equal(2, entree.Spec.MinPlayers);
        Assert.NotNull(entree.Spec.GroupSave);
        Assert.NotNull(AdventureGroupe.Chemins(_racine, entree.Spec.GroupSave));
        Assert.Null(entree.Spec.Cartridge);
        Assert.Null(entree.Jeu.Start);
        Assert.False(entree.Jeu.EstNelfePlay);
        var catalogue = new AdventureCatalogueStore(path: chemin).Lire(out _)!;
        var options = MultiplayerLaunchPlan.OptionsDuCoeur(catalogue.CoreOf(entree.Jeu), 2, 1);
        Assert.Equal("on", options["devilutionx_nelfeplay_adventure"]);
        Assert.Equal("auto", options["devilutionx_nelfeplay_party"]);
        Assert.Equal("devilutionx-nelfeplay/diablo/adventure/player.ini", entree.Jeu.IdentityFile);
    }

    [Fact]
    public void L_archive_livree_des_155_assets_se_pose_et_se_verifie_quand_le_poste_l_a()
    {
        // La vraie archive de la livraison (labo : temp\diablo\livraison, faite par preparer_livraison.py a partir de la compilation prouvee).
        var archive = @"E:\claude_travail\temp\diablo\livraison\devilutionx_nelfeplay_assets.zip";
        if (!File.Exists(archive)) return;
        var cible = Path.Combine(_racine, "bios", "devilutionx", "assets");

        var pose = MultiplayerAssetsDuCoeur.Poser(archive, cible);

        Assert.True(pose.Pose);
        Assert.Equal(155, pose.Fichiers);
        Assert.Equal(155, Directory.EnumerateFiles(cible, "*", SearchOption.AllDirectories).Count(f => Path.GetFileName(f) != MultiplayerAssetsDuCoeur.Marque));
        Assert.True(MultiplayerAssetsDuCoeur.EstPose(cible));
        Assert.False(MultiplayerAssetsDuCoeur.Poser(archive, cible).Pose);
    }
}

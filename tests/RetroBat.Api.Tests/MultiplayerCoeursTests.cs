using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// Les coeurs de MULTIPLAYER sur chaque borne (GBA le 23/10, NGPC le 25/10) : ils arrivent par outils.json, se posent au
/// bon endroit selon le montage du wrapper, et chaque systeme d'EmulationStation apprend le sien sans perdre ses autres
/// emulateurs.
/// </summary>
public class MultiplayerCoeursTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "coeurs-mp-" + Guid.NewGuid().ToString("N")[..8]);

    public MultiplayerCoeursTests() => Directory.CreateDirectory(_racine);

    public void Dispose()
    {
        try { Directory.Delete(_racine, recursive: true); } catch (IOException) { }
        GC.SuppressFinalize(this);
    }

    private const string EsSystems = """
        <?xml version="1.0"?>
        <systemList>
          <system>
            <name>snes</name>
            <emulators><emulator name="libretro"><cores><core>snes9x</core></cores></emulator></emulators>
          </system>
          <system>
            <name>gba</name>
            <fullname>Game Boy Advance</fullname>
            <emulators>
              <emulator name="libretro">
                <cores>
                  <core>mgba</core>
                  <core>gpsp</core>
                </cores>
              </emulator>
              <emulator name="mgba"><cores><core>mgba</core></cores></emulator>
              <emulator name="nosgba"/>
            </emulators>
          </system>
          <system>
            <name>ngpc</name>
            <emulators>
              <emulator name="libretro"><cores><core>mednafen_ngp</core><core>race</core></cores></emulator>
            </emulators>
          </system>
          <system>
            <name>fbneo</name>
            <emulators>
              <emulator name="libretro"><cores><core>fbneo</core></cores></emulator>
            </emulators>
          </system>
        </systemList>
        """;

    private static string[] CoeursDe(System.Xml.Linq.XElement systeme)
        => systeme.Element("emulators")!.Elements("emulator").First().Element("cores")!.Elements("core").Select(c => c.Value).ToArray();

    [Fact]
    public void Chaque_systeme_garde_ses_emulateurs_et_gagne_son_coeur_en_dernier()
    {
        var sortie = MultiplayerCoeursService.EsSystemsNelfePlay(EsSystems, MultiplayerCoeursService.Coeurs);
        Assert.NotNull(sortie);
        var doc = System.Xml.Linq.XDocument.Parse(sortie!);
        var systemes = doc.Root!.Elements("system").Where(s => (string?) s.Element("name") != "snes").ToArray();
        Assert.Equal(["gba", "ngpc", "fbneo"], systemes.Select(s => (string?) s.Element("name")));
        Assert.Equal(["snes9x", "snes9x_ghosts"], CoeursDe(doc.Root!.Elements("system").Single(s => (string?) s.Element("name") == "snes")));
        var emulateurs = systemes[0].Element("emulators")!.Elements("emulator").Select(e => e.Attribute("name")!.Value).ToArray();
        Assert.Equal(["libretro", "mgba", "nosgba"], emulateurs);
        Assert.Equal(["mgba", "gpsp", "mgba_splitscreen"], CoeursDe(systemes[0]));
        Assert.Equal(["mednafen_ngp", "race", "mednafen_ngp_link"], CoeursDe(systemes[1]));
        Assert.Equal(["fbneo", "fbneo_multi32", "fbneo_ghosts"], CoeursDe(systemes[2]));
        // Rien des autres systemes, rien que RetroBat decrit ailleurs (nom complet, extensions).
        Assert.Null(systemes[0].Element("fullname"));
        // Une seconde passe ne l'ajoute pas deux fois.
        Assert.Equal(sortie, MultiplayerCoeursService.EsSystemsNelfePlay(
            EsSystems.Replace("<core>gpsp</core>", "<core>gpsp</core><core>mgba_splitscreen</core>"), MultiplayerCoeursService.Coeurs));
    }

    [Fact]
    public void Un_coeur_de_deux_systemes_entre_dans_chacun()
    {
        // TGBDual Multi (29/10) : les jeux a deux Game Boy se lancent en gb2players ou gbc2players, ou le lanceur branche le cable.
        const string deuxGameBoy = """
            <systemList>
              <system><name>gb2players</name><emulators><emulator name="libretro"><cores><core>tgbdual</core><core>sameboy</core></cores></emulator></emulators></system>
              <system><name>gbc2players</name><emulators><emulator name="libretro"><cores><core>tgbdual</core></cores></emulator></emulators></system>
            </systemList>
            """;
        var tgbdual = MultiplayerCoeursService.Coeurs.Where(c => c.Nom == "tgbdual_multi").ToArray();
        var doc = System.Xml.Linq.XDocument.Parse(MultiplayerCoeursService.EsSystemsNelfePlay(deuxGameBoy, tgbdual)!);
        var systemes = doc.Root!.Elements("system").ToArray();
        Assert.Equal(["gb2players", "gbc2players"], systemes.Select(s => (string?) s.Element("name")));
        Assert.Equal(["tgbdual", "sameboy", "tgbdual_multi"], CoeursDe(systemes[0]));
        Assert.Equal(["tgbdual", "tgbdual_multi"], CoeursDe(systemes[1]));
    }

    [Fact]
    public void Un_coeur_pas_encore_livre_ne_touche_pas_a_son_systeme()
    {
        var gba = MultiplayerCoeursService.Coeurs.Where(c => c.Systeme == "gba").ToArray();
        var doc = System.Xml.Linq.XDocument.Parse(MultiplayerCoeursService.EsSystemsNelfePlay(EsSystems, gba)!);
        Assert.Equal(["gba"], doc.Root!.Elements("system").Select(s => (string?) s.Element("name")));
    }

    [Theory]
    [InlineData("<systemList><system><name>snes</name><emulators/></system></systemList>")]
    [InlineData("<systemList><system><name>gba</name><emulators><emulator name=\"mgba\"/></emulators></system></systemList>")]
    public void Sans_le_systeme_ou_sans_libretro_rien_n_est_ecrit(string esSystems)
        => Assert.Null(MultiplayerCoeursService.EsSystemsNelfePlay(esSystems, MultiplayerCoeursService.Coeurs));

    [Fact]
    public void Le_coeur_va_dans_cores_real_si_l_ancien_montage_l_y_range_deja()
    {
        const string coeur = "mednafen_ngp_link_libretro.dll";
        var cores = Path.Combine(_racine, "cores");
        var coresReal = Path.Combine(_racine, "cores_real");
        Directory.CreateDirectory(cores);
        Directory.CreateDirectory(coresReal);
        Assert.Equal(Path.Combine(cores, coeur), MultiplayerCoeursService.OuEstLeVraiCoeur(cores, coresReal, coeur));
        File.WriteAllText(Path.Combine(coresReal, coeur), "vrai coeur");
        Assert.Equal(Path.Combine(coresReal, coeur), MultiplayerCoeursService.OuEstLeVraiCoeur(cores, coresReal, coeur));
    }

    [Fact]
    public void Un_coeur_pas_encore_pose_se_reessaie_vite()
    {
        // 27/10 : fbneo_multi32 arrivait apres la premiere passe, ses jeux restaient caches 30 min.
        Assert.Equal(TimeSpan.FromMinutes(2), MultiplayerCoeursService.ProchainePasse(toutEstPose: false));
        Assert.Equal(TimeSpan.FromMinutes(30), MultiplayerCoeursService.ProchainePasse(toutEstPose: true));
    }

    [Fact]
    public void Un_fichier_identique_n_est_pas_recopie()
    {
        var source = Path.Combine(_racine, "source.dll");
        var cible = Path.Combine(_racine, "sous", "cible.dll");
        File.WriteAllText(source, "v1");
        Assert.True(MultiplayerCoeursService.Poser(source, cible));
        Assert.False(MultiplayerCoeursService.Poser(source, cible));
        File.WriteAllText(source, "v2");
        Assert.True(MultiplayerCoeursService.Poser(source, cible));
        Assert.Equal("v2", File.ReadAllText(cible));
    }

    [Fact]
    public void Outils_json_peut_livrer_les_coeurs_et_leurs_fiches_et_rien_d_autre_sous_tools_cores()
    {
        const string sha = "28e99e260bb5914fad5a1dc2055c1d8bea4b817ef9b95199700824dedee32708";
        string Outil(string fichier) => System.Text.Json.JsonSerializer.Serialize(new
        {
            fichier, version = Path.GetFileName(fichier), sha256 = sha, taille = 2003921,
            url = "https://github.com/Nelfe80/RetroBat-APIExpose/releases/download/v1.9.92/" + Path.GetFileName(fichier),
        });
        var livres = MultiplayerCoeursService.Coeurs.SelectMany(c => c.CheminsDesOutils).ToArray();
        Assert.Equal(["tools/cores/mgba_splitscreen_libretro.dll", "tools/cores/mgba_splitscreen_libretro.info",
            "tools/cores/mednafen_ngp_link_libretro.dll", "tools/cores/mednafen_ngp_link_libretro.info",
            "tools/cores/fbneo_multi32_libretro.dll", "tools/cores/fbneo_multi32_license.txt", "tools/cores/fbneo_multi32_libretro.info",
            "tools/cores/ppsspp_netplay_libretro.dll", "tools/cores/ppsspp_netplay_license.txt", "tools/cores/ppsspp_netplay_libretro.info",
            "tools/cores/tgbdual_multi_libretro.dll", "tools/cores/tgbdual_multi_license.txt", "tools/cores/tgbdual_multi_libretro.info",
            "tools/cores/fceumm_ghosts_libretro.dll", "tools/cores/fceumm_ghosts_libretro.info",
            "tools/cores/snes9x_ghosts_libretro.dll", "tools/cores/snes9x_ghosts_libretro.info",
            "tools/cores/genesis_plus_gx_ghosts_libretro.dll", "tools/cores/genesis_plus_gx_ghosts_libretro.info",
            "tools/cores/fbneo_ghosts_libretro.dll", "tools/cores/fbneo_ghosts_libretro.info",
            "tools/cores/genesis_plus_gx_nelfelink_libretro.dll", "tools/cores/genesis_plus_gx_nelfelink_libretro.info",
            "tools/cores/devilutionx_nelfeplay_libretro.dll", "tools/cores/devilutionx_nelfeplay_license.txt",
            "tools/cores/devilutionx_nelfeplay_libretro.info", "tools/cores/devilutionx_nelfeplay_assets.zip"], livres);
        var json = "{\"outils\":[" + string.Join(",", livres.Append("tools/cores/fbneo_libretro.dll").Select(Outil)) + "]}";
        var retenus = SelfUpdateService.LireOutils(json, "Nelfe80/RetroBat-APIExpose").Select(o => o.Fichier).ToArray();
        Assert.Equal(livres, retenus);
        Assert.All(retenus, f => Assert.False(SelfUpdateService.EstUnExe(f)));
    }

    [Fact]
    public void Release_ps1_livre_les_memes_fichiers_que_le_service()
    {
        var release = File.ReadAllText(Path.Combine(TrouverLaRacine(), "release.ps1"));
        foreach (var chemin in MultiplayerCoeursService.Coeurs.SelectMany(c => c.CheminsDesOutils))
        {
            Assert.Contains("'" + chemin + "'", release, StringComparison.Ordinal);
        }
    }

    private static string TrouverLaRacine()
    {
        var dossier = new DirectoryInfo(AppContext.BaseDirectory);
        while (dossier is not null && !File.Exists(Path.Combine(dossier.FullName, "release.ps1")))
        {
            dossier = dossier.Parent;
        }

        return dossier?.FullName ?? throw new InvalidOperationException("release.ps1 introuvable");
    }
}

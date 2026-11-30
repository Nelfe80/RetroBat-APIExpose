using System.Text.Json;
using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// La NVRAM que le profil epingle est effacee avant le jeu, pour que la partie parte d'une EEPROM
/// vierge que le jeu initialise a ses reglages d'usine (2026-09-25). Premier motif de refus avant
/// cela : sur 19xx, une EEPROM qui n'etait plus d'usine faisait refuser toutes les parties
/// suivantes, et une copie vierge ecrite par la lecture d'un replay passait avant la vraie.
/// </summary>
public class NvramEpingleeTests
{
    [Fact]
    public void Les_epingles_se_lisent_dans_la_reponse_du_profil()
    {
        using var doc = JsonDocument.Parse(
            """{"profile":{"nvram_pins":[{"file":"fbneo/19xx.nv","cores":["800f"]},{"file":"nvram/19xx/eeprom","cores":[]}]}}""");

        Assert.Equal(new[] { "fbneo/19xx.nv", "nvram/19xx/eeprom" },
            NvramSnapshotService.EpinglesDuProfil(doc.RootElement).ToArray());
    }

    [Fact]
    public void Un_profil_sans_epingle_n_efface_rien()
    {
        using var doc = JsonDocument.Parse("""{"profile":{"bios":{"mode":"none"}}}""");

        Assert.Empty(NvramSnapshotService.EpinglesDuProfil(doc.RootElement));
        Assert.Empty(NvramSnapshotService.EpinglesDuProfil(null));
    }

    [Theory]
    [InlineData("../../Windows/win.ini")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("")]
    public void Une_epingle_ne_designe_jamais_rien_hors_des_sauvegardes(string epingle)
    {
        Assert.Null(NvramSnapshotService.EpingleSure(epingle));
    }

    [Fact]
    public void Une_barre_initiale_ne_fait_pas_sortir_des_sauvegardes()
    {
        const string saves = @"E:\RetroBat\saves";
        var sure = NvramSnapshotService.EpingleSure("/fbneo/19xx.nv");

        Assert.Equal("fbneo/19xx.nv", sure);
        Assert.StartsWith(saves, NvramSnapshotService.Canonique("fbneo", sure!, saves), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Le_coeur_range_sa_NVRAM_sous_le_dossier_du_systeme_et_MAME_autonome_sous_le_sien()
    {
        const string saves = @"E:\RetroBat\saves";

        Assert.Equal(Path.Combine(saves, "fbneo", "fbneo", "19xx.nv"), NvramSnapshotService.Canonique("fbneo", "fbneo/19xx.nv", saves));
        Assert.Equal(Path.Combine(saves, "mame", "nvram", "19xx", "eeprom"), NvramSnapshotService.Canonique("fbneo", "nvram/19xx/eeprom", saves));
    }

    [Fact]
    public void Toutes_les_copies_epinglees_sont_trouvees_et_rien_d_autre()
    {
        var saves = Path.Combine(Path.GetTempPath(), "nelfe-nvram-" + Guid.NewGuid().ToString("N"));
        try
        {
            // L'etat de la borne de test le 2026-09-25 : la vraie EEPROM, la copie ecrite par la
            // lecture d'un replay, le fichier de records (a garder) et un autre jeu (a garder).
            Poser(saves, "fbneo/fbneo/19xx.nv");
            Poser(saves, "fbneo/19xx.nv");
            Poser(saves, "fbneo/fbneo/19xx.hi");
            Poser(saves, "fbneo/fbneo/1942.nv");
            Poser(saves, "mame/nvram/19xx/eeprom");

            var copies = NvramSnapshotService.CopiesEpinglees("fbneo", "19xx", ["fbneo/19xx.nv", "nvram/19xx/eeprom"], saves)
                .Select(c => Path.GetRelativePath(saves, c).Replace('\\', '/'))
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(new[] { "fbneo/19xx.nv", "fbneo/fbneo/19xx.nv", "mame/nvram/19xx/eeprom" }, copies);
        }
        finally
        {
            Directory.Delete(saves, recursive: true);
        }
    }

    [Fact]
    public void Sans_epingle_aucune_copie()
    {
        Assert.Empty(NvramSnapshotService.CopiesEpinglees("fbneo", "19xx", [], @"E:\RetroBat\saves"));
    }

    private static void Poser(string saves, string relatif)
    {
        var chemin = Path.Combine(saves, relatif.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllBytes(chemin, [0xFF]);
    }
}

public class NvramAvantLeLancementTests
{
    [Theory]
    [InlineData("-system fbneo -emulator libretro -core fbneo -rom \"E:/RetroBat/roms/fbneo/ddpdojblka.zip\"", "fbneo", "E:/RetroBat/roms/fbneo/ddpdojblka.zip")]
    [InlineData("-rom \"E:/r/neogeo/mslug.zip\" -system \"neogeo\"", "neogeo", "E:/r/neogeo/mslug.zip")]
    public void Un_lancement_direct_dit_son_systeme_et_sa_rom(string arguments, string systeme, string rom)
    {
        Assert.Equal(systeme, RetroBat.Api.Netplay.FicheDeLancement.SystemeDesArguments(arguments));
        Assert.Equal(rom, RetroBat.Api.Netplay.FicheDeLancement.RomDesArguments(arguments));
    }

    [Fact]
    public void Des_arguments_sans_systeme_n_en_inventent_pas()
        => Assert.Null(RetroBat.Api.Netplay.FicheDeLancement.SystemeDesArguments("-rom \"E:\a\b.zip\""));

    [Fact]
    public void Une_NVRAM_epinglee_laissee_par_une_partie_sans_passeport_s_efface_et_le_hi_reste()
    {
        var saves = Path.Combine(Path.GetTempPath(), "nvramlancement_" + Guid.NewGuid().ToString("N"));
        var nv = Path.Combine(saves, "fbneo", "fbneo");
        Directory.CreateDirectory(nv);
        var fs = Path.Combine(nv, "ddpdojblka.fs");
        var hi = Path.Combine(nv, "ddpdojblka.hi");
        File.WriteAllBytes(fs, new byte[] { 1 });
        File.WriteAllBytes(hi, new byte[] { 2 });
        try
        {
            var copies = NvramSnapshotService.CopiesEpinglees("fbneo", "ddpdojblka", new[] { "fbneo/ddpdojblka.fs" }, saves);
            Assert.Equal(new[] { fs }, copies.ToArray());
        }
        finally { Directory.Delete(saves, true); }
    }
}

/// <summary>
/// Robotron (29/11) : la CMOS vierge le bloque sur « FACTORY SETTINGS RESTORED » ; le Data Pack porte alors la NVRAM
/// d'usine (<c>ram/arcade/nvram-usine/fbneo/robotron.fs</c>), posee a la place de la copie effacee.
/// </summary>
public class NvramUsinePoseeTests
{
    [Fact]
    public void L_usine_du_Data_Pack_est_posee_a_l_emplacement_du_coeur_et_ecrase_la_copie_laissee()
    {
        var racine = Path.Combine(Path.GetTempPath(), "nvramusine_" + Guid.NewGuid().ToString("N"));
        var saves = Path.Combine(racine, "saves");
        var usine = Path.Combine(racine, "usine");
        try
        {
            Directory.CreateDirectory(Path.Combine(usine, "fbneo"));
            var octets = Enumerable.Range(0, 1024).Select(i => (byte)(0xF0 | (i & 0x0F))).ToArray();
            File.WriteAllBytes(Path.Combine(usine, "fbneo", "robotron.fs"), octets);
            var copie = Path.Combine(saves, "fbneo", "fbneo", "robotron.fs");
            Directory.CreateDirectory(Path.GetDirectoryName(copie)!);
            File.WriteAllBytes(copie, new byte[] { 1, 2, 3 });

            var poses = NvramSnapshotService.PoserLUsine("fbneo", ["fbneo/robotron.fs"], saves, usine);

            Assert.Equal(1, poses);
            Assert.Equal(octets, File.ReadAllBytes(copie));
        }
        finally { Directory.Delete(racine, recursive: true); }
    }

    [Fact]
    public void Sans_usine_au_Data_Pack_rien_n_est_pose_et_une_epingle_dangereuse_est_ignoree()
    {
        var racine = Path.Combine(Path.GetTempPath(), "nvramusine_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(racine, "usine"));
            var saves = Path.Combine(racine, "saves");
            var usine = Path.Combine(racine, "usine");
            File.WriteAllBytes(Path.Combine(racine, "secret.fs"), [1]);

            Assert.Equal(0, NvramSnapshotService.PoserLUsine("fbneo", ["fbneo/19xx.nv"], saves, usine));
            Assert.Equal(0, NvramSnapshotService.PoserLUsine("fbneo", ["../secret.fs"], saves, usine));
            Assert.Equal(0, NvramSnapshotService.PoserLUsine("../x", ["fbneo/robotron.fs"], saves, usine));
            Assert.False(Directory.Exists(saves));
        }
        finally { Directory.Delete(racine, recursive: true); }
    }
}

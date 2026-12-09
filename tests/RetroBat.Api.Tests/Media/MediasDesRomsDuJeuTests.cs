using RetroBat.Api.Infrastructure;
using Xunit;
using P = RetroBat.Api.Infrastructure.PhysicalMediaWebSocketProjectionService;

namespace RetroBat.Api.Tests.Media;

/// <summary>
/// Support du 06/12 (ZeDMD fige sur le logo du systeme) : magasin > roms\ (gamelist d'ES) > systeme, sans disque.
/// </summary>
public class MediasDesRomsDuJeuTests
{
    private static P.MediaStreamAsset Asset(string kind, string chemin, string? racine = "retrobat") => new(
        Kind: kind, Origin: "user", Path: chemin, FileName: System.IO.Path.GetFileName(chemin),
        Stem: System.IO.Path.GetFileNameWithoutExtension(chemin), Extension: "png",
        Length: 0, LastWriteTimeUtc: DateTime.MinValue, Url: "")
    { PathRoot = racine };

    private static P.MarqueeMediaSnapshot Vide(P.MediaStreamAsset? marquee = null, P.MediaStreamAsset? logo = null)
        => new(marquee, null, null, null, new P.DmdMediaSnapshot("dmd", null, null, []), null, null, logo, null);

    private static Dictionary<string, P.MediaStreamAsset> Roms() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["marquee"] = Asset("marquee", "roms/snes/images/jeu-marquee.png"),
        ["wheel"] = Asset("wheel", "roms/snes/images/jeu-wheel.png"),
        ["fanart"] = Asset("fanart", "roms/snes/images/jeu-fanart.png"),
    };

    [Fact]
    public void Roms_comble_les_cases_vides_du_jeu_avant_le_systeme()
    {
        var jeu = P.CompleterAvecLesAssetsDesRoms(Vide(), Roms());
        var systeme = Vide(Asset("marquee", "media/systems/snes/marquee.png", null), Asset("logo", "media/systems/snes/logo.png", null));

        var media = P.MergeGameOverSystem(jeu, systeme);

        Assert.Equal("roms/snes/images/jeu-wheel.png", media.Logo!.Path);
        Assert.Equal("game", media.Logo.Scope);
        Assert.Equal("retrobat", media.Logo.PathRoot);
        Assert.Equal("roms/snes/images/jeu-marquee.png", media.Marquee!.Path);
        Assert.Equal("game", media.Fanart!.Scope);
    }

    [Fact]
    public void Le_magasin_gagne_sur_roms()
    {
        var magasin = Asset("marquee", "media/systems/snes/games/jeu/artwork/marquee/marquee.png", null);
        var jeu = P.CompleterAvecLesAssetsDesRoms(Vide(marquee: magasin), Roms());
        Assert.Same(magasin, jeu.Marquee);
    }

    [Fact]
    public void Sans_media_de_roms_le_bloc_est_inchange_et_le_systeme_reste_le_repli()
    {
        var jeu = Vide();
        Assert.Same(jeu, P.CompleterAvecLesAssetsDesRoms(jeu, null));
        Assert.Same(jeu, P.CompleterAvecLesAssetsDesRoms(jeu, new Dictionary<string, P.MediaStreamAsset>()));
        var systeme = Vide(logo: Asset("logo", "media/systems/snes/logo.png", null));
        var media = P.MergeGameOverSystem(P.CompleterAvecLesAssetsDesRoms(jeu, null), systeme);
        Assert.Equal("system", media.Logo!.Scope);
    }

    [Fact]
    public void La_fusion_de_la_table_laisse_gagner_le_magasin()
    {
        var canonique = new Dictionary<string, P.MediaStreamAsset> { ["marquee"] = Asset("marquee", "media/m.png", null) };
        var fusion = P.FusionnerMagasinEtRoms(canonique, Roms());
        Assert.Equal("media/m.png", fusion["marquee"].Path);
        Assert.Equal("roms/snes/images/jeu-fanart.png", fusion["fanart"].Path);
        Assert.Same(canonique, P.FusionnerMagasinEtRoms(canonique, null));
    }

    [Fact]
    public void Le_dmd_prend_fanart_et_logo_de_roms_quand_le_magasin_n_en_a_pas()
    {
        string? Phys(P.MediaStreamAsset a) => "C:/rb/" + a.Path;

        var (fanart, logo) = P.ChoisirSourcesDmd(null, null, Roms(), Phys);
        Assert.Equal("C:/rb/roms/snes/images/jeu-fanart.png", fanart);
        Assert.Equal("C:/rb/roms/snes/images/jeu-wheel.png", logo);

        var (f2, l2) = P.ChoisirSourcesDmd("S:/fanart.png", null, Roms(), Phys);
        Assert.Equal("S:/fanart.png", f2);
        Assert.Equal("C:/rb/roms/snes/images/jeu-wheel.png", l2);

        var (f3, l3) = P.ChoisirSourcesDmd(null, null, null, Phys);
        Assert.Null(f3);
        Assert.Null(l3);
    }
}

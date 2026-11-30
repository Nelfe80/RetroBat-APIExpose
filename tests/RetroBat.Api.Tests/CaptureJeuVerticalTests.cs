using RetroBat.Api.Replay.Video;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// UN JEU VERTICAL FILME COUCHE (08/11, Contra de Getupor sur YouTube) : le film d'un jeu vertical ne part que si son image,
/// tournee comme le coeur l'annonce, est en portrait.
/// </summary>
public class CaptureJeuVerticalTests
{
    [Theory]
    [InlineData(256, 224, 1, true)]   // image du coeur en paysage, un quart de tour : portrait
    [InlineData(256, 224, 3, true)]
    [InlineData(224, 256, 0, true)]   // le coeur la tourne deja : portrait
    [InlineData(256, 224, 0, false)]  // le cas de Contra : paysage, aucune rotation annoncee
    [InlineData(224, 256, 1, false)]  // deja tournee, tournee encore : couchee
    [InlineData(256, 224, null, false)] // rotation inconnue : on ne devine pas
    [InlineData(240, 240, 1, false)]  // carree : rien a dire
    public void Le_film_d_un_jeu_vertical_doit_etre_en_portrait_une_fois_tourne(long largeur, long hauteur, int? rotation, bool attendu)
        => Assert.Equal(attendu, ReplayCaptureService.PortraitUneFoisTourne(largeur, hauteur, rotation));

    // ESP Ra.De. de Vampire (29/11) : image du coeur en paysage 320x240, jeu vertical, aucune rotation retenue.
    [Theory]
    [InlineData(true, 320, 240, null, true)]   // le cas : jeu vertical, paysage, rotation inconnue
    [InlineData(true, 320, 240, 0, true)]      // rotation annoncee a 0 : couche aussi
    [InlineData(true, 320, 240, 2, true)]      // un demi-tour ne redresse pas
    [InlineData(true, 320, 240, 1, false)]     // redresse par le quart de tour du coeur
    [InlineData(true, 320, 240, 3, false)]
    [InlineData(true, 240, 320, null, false)]  // deja en portrait
    [InlineData(false, 320, 240, null, false)] // jeu horizontal : rien a dire
    public void Un_jeu_vertical_en_paysage_sans_quart_de_tour_est_couche(bool vertical, long largeur, long hauteur, int? rotation, bool attendu)
        => Assert.Equal(attendu, ReplayCaptureService.VerticalFilmeCouche(vertical, largeur, hauteur, rotation));

    [Fact]
    public void Sans_groupe_le_jeu_du_direct_n_est_pas_dit_vertical()
    {
        Assert.False(ReplayCaptureService.JeuVerticalDuGroupe("arcade", null));
        Assert.False(ReplayCaptureService.JeuVerticalDuGroupe("arcade", " "));
    }

    [Fact]
    public void Sans_chemin_le_jeu_n_est_pas_dit_vertical()
    {
        Assert.False(ReplayCaptureService.JeuVertical(null));
        Assert.False(ReplayCaptureService.JeuVertical(""));
    }

    // 30/11 : l'API redresse elle-meme un jeu vertical quand le coeur se tait (sens de la base de MAME).
    [Theory]
    [InlineData(true, 320, 240, null, 1, 1)]      // coeur muet, MAME ROT270 : quart de tour 1
    [InlineData(true, 320, 240, null, 3, 3)]      // coeur muet, MAME ROT90 : 3
    [InlineData(true, 320, 240, null, null, null)] // sens inconnu : refus
    [InlineData(true, 320, 240, null, 2, null)]   // un demi-tour ne redresse pas : refus
    [InlineData(true, 320, 240, null, 0, null)]
    [InlineData(true, 240, 320, null, null, 0)]   // deja en portrait : pas tourne
    [InlineData(true, 320, 240, 3, 1, 3)]         // le coeur parle : on le croit, MAME n'est pas consulte
    [InlineData(true, 320, 240, 0, 1, 1)]         // coeur a 0 mais image couchee : MAME tranche
    [InlineData(false, 320, 240, null, 1, 0)]     // jeu horizontal : 0
    [InlineData(false, 320, 240, 2, 1, 2)]        // jeu droit retourne par le coeur : son demi-tour
    public void La_rotation_du_film_vient_du_coeur_sinon_de_mame(bool vertical, long l, long h, int? coeur, int? mame, int? attendu)
        => Assert.Equal(attendu, SensDesJeuxVerticaux.RotationDuFilm(vertical, l, h, coeur, () => mame));

    [Fact]
    public void Mame_n_est_pas_interroge_quand_le_coeur_parle_ou_que_le_jeu_est_droit()
    {
        var appels = 0;
        SensDesJeuxVerticaux.RotationDuFilm(true, 320, 240, 1, () => { appels++; return 3; });
        SensDesJeuxVerticaux.RotationDuFilm(false, 320, 240, null, () => { appels++; return 3; });
        SensDesJeuxVerticaux.RotationDuFilm(true, 240, 320, null, () => { appels++; return 3; });
        Assert.Equal(0, appels);
    }

    // Les sens releves le 30/11 dans mame.exe -listxml (rotate) des jeux touches, traduits en quarts de tour libretro.
    [Theory]
    [InlineData("esprade", 270, 1)]
    [InlineData("batsugun", 270, 1)]
    [InlineData("bgaregga", 270, 1)]
    [InlineData("dfeveron", 270, 1)]
    [InlineData("ddpdojblk", 270, 1)]
    [InlineData("ddpdojblka", 270, 1)]
    [InlineData("ket", 270, 1)]
    [InlineData("bombjack", 90, 3)]
    [InlineData("mspacman", 90, 3)]
    [InlineData("rayforce", 90, 3)]
    [InlineData("gunlock", 90, 3)]
    public void Le_sens_des_jeux_touches_est_celui_de_mame(string set, int degres, int attendu)
    {
        var xml = "<machine name=\"" + set + "\"><display tag=\"screen\" type=\"raster\" rotate=\"" + degres + "\" width=\"1\"/></machine>";
        Assert.Equal(attendu, SensDesJeuxVerticaux.DepuisMame(SensDesJeuxVerticaux.RotationDuListXml(xml, set)!.Value));
    }
}

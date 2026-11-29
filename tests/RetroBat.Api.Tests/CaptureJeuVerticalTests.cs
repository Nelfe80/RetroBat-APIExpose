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
}

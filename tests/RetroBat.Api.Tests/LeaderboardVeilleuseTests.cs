using RetroBat.Api.Leaderboard;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// La veilleuse au-dessus d'ES (30/10/2026) : elle evite le flash du panneau, et ne doit jamais rester pendant une partie,
/// ou le jeu passerait par le compositeur de Windows, avec une image de retard.
/// </summary>
public class LeaderboardVeilleuseTests
{
    [Fact]
    public void Les_polices_du_menu_retrouvent_la_famille_du_fichier_quand_deux_graisses_la_partagent()
    {
        using var catalogue = new System.Drawing.Text.PrivateFontCollection();
        var dossier = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        using var premiere = LeaderboardOverlayService.AjouterPoliceDeTheme(catalogue, Path.Combine(dossier, "times.ttf"));
        using var titre = LeaderboardOverlayService.AjouterPoliceDeTheme(catalogue, Path.Combine(dossier, "arialbd.ttf"));
        using var texte = LeaderboardOverlayService.AjouterPoliceDeTheme(catalogue, Path.Combine(dossier, "arial.ttf"));
        Assert.NotEqual(premiere.Name, titre.Name);
        Assert.Equal("Arial", texte.Name);
        Assert.Equal(titre.Name, texte.Name);
    }

    [Theory]
    [InlineData(1280, 500, 60, 768)]
    [InlineData(1280, 587, 60, 693)]
    [InlineData(1280, 587, 0, 501)]
    [InlineData(1920, 640, 55, 1056)]
    public void La_largeur_du_theme_respecte_le_menu_du_jeu(int ecran, float menu, int pourcentage, int attendu)
        => Assert.Equal(attendu, LeaderboardOverlayService.LargeurDuVolet(ecran, menu, pourcentage));

    [Theory]
    [InlineData("browsing", true)]
    [InlineData("Browsing", true)]
    [InlineData("playing", false)]
    [InlineData("launching", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Elle_ne_se_pose_qu_en_navigation(string? etat, bool attendu)
        => Assert.Equal(attendu, LeaderboardOverlayService.VeilleuseVoulue(true, etat, esPresent: true, replayEnLecture: false));

    [Fact]
    public void Sans_ES_pas_de_veilleuse()
        => Assert.False(LeaderboardOverlayService.VeilleuseVoulue(true, "browsing", esPresent: false, replayEnLecture: false));

    [Fact]
    public void Pendant_un_replay_pas_de_veilleuse()
        => Assert.False(LeaderboardOverlayService.VeilleuseVoulue(true, "browsing", esPresent: true, replayEnLecture: true));

    [Fact]
    public void Le_reglage_la_coupe()
        => Assert.False(LeaderboardOverlayService.VeilleuseVoulue(false, "browsing", esPresent: true, replayEnLecture: false));
}

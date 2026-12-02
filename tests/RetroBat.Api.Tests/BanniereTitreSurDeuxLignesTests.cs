using RetroBat.Api.Leaderboard;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// Neogeoff, 30/11 : le bandeau « TENTATIVE ANNULEE : PAUSE. HOTKEY + GAUCHE : REL... » sortait coupe (titre d'une seule ligne,
/// ellipse a la largeur du bandeau). Un titre trop large passe sur deux lignes et la barre grandit ; le sens est entier.
/// </summary>
public class BanniereTitreSurDeuxLignesTests
{
    [Theory]
    [InlineData(300f, 800f, 1)]
    [InlineData(800f, 800f, 1)]
    [InlineData(801f, 800f, 2)]
    [InlineData(1500f, 800f, 2)]
    [InlineData(1500f, 0f, 1)]
    public void Un_titre_trop_large_passe_sur_deux_lignes(float texte, float disponible, int lignes)
        => Assert.Equal(lignes, EsBanniereForm.LignesDuTitre(texte, disponible));

    [Fact]
    public void La_barre_du_titre_grandit_avec_la_deuxieme_ligne_et_reste_comme_avant_sur_une()
    {
        Assert.Equal(30f, EsBanniereForm.HauteurDuTitre(20f, 1), 3);   // comme avant : 1,5 fois la police
        Assert.Equal(51f, EsBanniereForm.HauteurDuTitre(20f, 2), 3);
        Assert.Equal(30f, EsBanniereForm.HauteurDuTitre(20f, 0), 3);   // jamais moins d'une ligne
    }
}

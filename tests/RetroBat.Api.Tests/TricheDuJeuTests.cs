using System.Text.Json;
using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// La triche integree au jeu (CDC Demandes v1.2, D3, 31/10/2026) : une ligne LEVEL_CHEAT_ACTIVATED du .MEM, emise avec une
/// valeur non nulle, marque la partie ; le passeport porte cheats = true.
/// </summary>
public class TricheDuJeuTests
{
    [Fact]
    public void Une_triche_integree_au_jeu_se_reconnait_a_sa_ligne_non_nulle()
    {
        // CDC Demandes v1.2, D3 (31/10) : le mode debug de Sonic 1, 0xFFFB = 1 au chargement du niveau.
        JsonElement Signal(string json) => JsonDocument.Parse(json).RootElement.Clone();
        Assert.Equal(1, NelfePlayScoringReporter.ValeurDeTricheDuJeu(Signal(
            "{\"signal\":{\"Name\":\"LEVEL_CHEAT_ACTIVATED\",\"Address\":\"0xFFFB\",\"Value\":1}}")));
        Assert.Null(NelfePlayScoringReporter.ValeurDeTricheDuJeu(Signal(
            "{\"signal\":{\"Name\":\"LEVEL_CHEAT_ACTIVATED\",\"Address\":\"0xFFFB\",\"Value\":0}}")));
        Assert.Null(NelfePlayScoringReporter.ValeurDeTricheDuJeu(Signal(
            "{\"signal\":{\"Name\":\"LOSE_LIFE\",\"Address\":\"0xFE12\",\"Value\":1}}")));
        Assert.Null(NelfePlayScoringReporter.ValeurDeTricheDuJeu(Signal("{\"score\":120}")));
    }

    /// <summary>02/12 (support neogeoff, Battle Garegga) : le bandeau de triche en partie existe dans les six langues de la borne.</summary>
    [Theory]
    [InlineData("fr")]
    [InlineData("en")]
    [InlineData("es")]
    [InlineData("ja")]
    [InlineData("zh")]
    [InlineData("ko")]
    public void Le_bandeau_de_triche_en_partie_a_son_texte_dans_chaque_langue(string langue)
    {
        var titre = CabinetAnnounceText.Find("scoring_cheat_active_title", langue);
        var detail = CabinetAnnounceText.Find("scoring_cheat_active_sub", langue);

        Assert.False(string.IsNullOrWhiteSpace(titre));
        Assert.False(string.IsNullOrWhiteSpace(detail));
        if (langue != "en")
        {
            // pas un repli sur l'anglais : la langue a sa propre phrase
            Assert.NotEqual(CabinetAnnounceText.Get("scoring_cheat_active_title", "en"), titre);
            Assert.NotEqual(CabinetAnnounceText.Get("scoring_cheat_active_sub", "en"), detail);
        }
    }

    [Fact]
    public void La_plaque_du_deck_dit_que_la_partie_n_est_pas_certifiee()
    {
        var n = RetroBat.Api.Deck.DeckNotices.Scoring("scoring_cheat_active");

        Assert.Equal("CHEAT CODE", n.Title);
        Assert.Equal("GAME NOT CERTIFIED", n.Text);
        Assert.Equal(RetroBat.Api.Deck.DeckSeverity.Alert, n.Severity);
        Assert.Equal("scoring", n.Source);
    }
}

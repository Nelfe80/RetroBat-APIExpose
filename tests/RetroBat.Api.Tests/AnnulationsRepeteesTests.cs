using System.Globalization;
using RetroBat.Api.Deck;
using RetroBat.Api.Speedrun;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// ANNULATIONS REPETEES REGROUPEES (support neogeoff du 01/12) : Mega Man X a montre 4 bandeaux « TENTATIVE ANNULEE : PAUSE » en
/// 4 minutes. La premiere annulation d'une cause garde son bandeau complet ; les suivantes, de meme cause a moins de 2 min de la
/// precedente, n'ont qu'un bandeau court avec un compteur.
/// </summary>
public class AnnulationsRepeteesTests
{
    private static readonly Reglement GreenHill1 = Reglement.Lire(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Reglements", "sonic-the-hedgehog.green-hill-1.json")));

    private static int _ids;

    private static SessionSpeedrun Nouvelle() => new(GreenHill1.ChallengeId, GreenHill1,
        () => "ar" + Interlocked.Increment(ref _ids).ToString(CultureInfo.InvariantCulture));

    private static Signal S(long frame, string action, string adresse, int valeur)
        => Signal.Depuis(frame, action, adresse, valeur, 1_000_000 + (long)(frame * 1000 / 59.922743));

    private static void Image(SessionSpeedrun s, params Signal[] signaux) => s.RecevoirImage(signaux);

    /// <summary>Une tentative qui demarre a <paramref name="decalage"/> (60 images = 1 s) puis une pause 1500 images plus tard.</summary>
    private static MessageJoueur Annuler(SessionSpeedrun s, long decalage, string? controle = null)
    {
        Image(s, S(decalage + 500, "TITLE_SCREEN", "0x00F601", 0x04));
        foreach (var a in s.AdressesInconnues) s.Relever(a, 0);
        Image(s, S(decalage + 905, "GAME_PLAYING", "0x00F601", 0x8C));
        Image(s, S(decalage + 909, "GENERAL_TIMER", "0x00FE1F", 1));
        Image(s, S(decalage + 934, "GAME_PLAYING", "0x00F601", 0x0C));
        s.PrendreLesMessages();
        if (controle is null) Image(s, S(decalage + 1500, "PAUSE_ON", "0x00F63A", 1));
        else
        {
            Image(s, S(decalage + 1400, "GAME_PLAYING", "0x00F601", 0x0C));
            s.Controle(controle, decalage + 1500);
        }

        return Assert.Single(s.PrendreLesMessages());
    }

    [Fact]
    public void La_premiere_annulation_garde_son_bandeau_complet()
    {
        var s = Nouvelle();

        Assert.Equal("speedrun.msg.voided_pause", Annuler(s, 0).Cle);
    }

    [Fact]
    public void Une_annulation_de_meme_cause_a_moins_de_deux_minutes_devient_un_bandeau_court_avec_son_compteur()
    {
        var s = Nouvelle();
        Annuler(s, 0);

        var deuxieme = Annuler(s, 2000);
        var troisieme = Annuler(s, 4000);
        var quatrieme = Annuler(s, 6000);

        Assert.Equal("speedrun.msg.voided_again_pause", deuxieme.Cle);
        Assert.Contains(deuxieme.Valeurs, v => v is { Nom: "count", Valeur: "2" });
        Assert.Contains(troisieme.Valeurs, v => v is { Nom: "count", Valeur: "3" });
        Assert.Contains(quatrieme.Valeurs, v => v is { Nom: "count", Valeur: "4" });
        Assert.Contains("{count}", deuxieme.ParDefaut);
    }

    [Fact]
    public void Apres_deux_minutes_de_calme_le_bandeau_redevient_complet_et_la_serie_repart()
    {
        var s = Nouvelle();
        Annuler(s, 0);
        Assert.Equal("speedrun.msg.voided_again_pause", Annuler(s, 2000).Cle);

        // 9000 images = 150 s apres l'annulation precedente
        Assert.Equal("speedrun.msg.voided_pause", Annuler(s, 11000).Cle);
        Assert.Contains(Annuler(s, 13000).Valeurs, v => v is { Nom: "count", Valeur: "2" });
    }

    [Fact]
    public void Une_autre_cause_n_est_pas_regroupee_avec_la_precedente()
    {
        var s = Nouvelle();
        Annuler(s, 0);

        var autre = Annuler(s, 2000, "fast_forward");

        // la cause change : pas un « encore », la tentative garde le message de sa cause
        Assert.Equal("speedrun.msg.voided_fast_forward", autre.Cle);
        // et la pause qui revient juste apres n'est pas la suite de l'avance rapide : bandeau complet
        Assert.Equal("speedrun.msg.voided_pause", Annuler(s, 4000).Cle);
    }

    [Theory]
    [InlineData("speedrun.msg.voided_pause", "speedrun.msg.voided_again_pause")]
    [InlineData("speedrun.msg.voided_fast_forward", "speedrun.msg.voided_again_fast_forward")]
    [InlineData("speedrun.msg.voided_slowdown", "speedrun.msg.voided_again_slowdown")]
    [InlineData("speedrun.msg.voided", "speedrun.msg.voided_again")]
    public void Chaque_cause_a_son_bandeau_court(string cle, string court)
    {
        var m = SessionSpeedrun.AnnulationRepetee(cle, 3);

        Assert.Equal(court, m.Cle);
        Assert.Contains(m.Valeurs, v => v is { Nom: "count", Valeur: "3" });
    }

    [Fact]
    public void La_plaque_du_deck_porte_le_compteur_et_la_cause()
    {
        var n = DeckNotices.DuSpeedrun(SessionSpeedrun.AnnulationRepetee("speedrun.msg.voided_pause", 4))!;

        Assert.Equal("VOIDED X4", n.Title);
        Assert.Equal("PAUSE", n.Text);
        Assert.Equal(DeckSeverity.Alert, n.Severity);
        Assert.Equal(DeckNotices.Court, n.DurationMs);
    }
}

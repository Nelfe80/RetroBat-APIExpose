using System.Text.Json;
using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 02/12 (support Super Metroid) : un lancement de defi qui se termine sans que le wrapper ait emis sa session ne doit plus
/// se taire. Le calcul est pur ; les textes sont dans le Data Pack (locales/interface-texts.json).
/// </summary>
public class DefiSansSessionTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(2);

    [Fact]
    public void Un_defi_termine_sans_session_previent_le_joueur()
        => Assert.True(DefiSansSession.Doit(estDefi: true, sessionRecue: false, duree: Long, dejaDit: false));

    [Fact]
    public void Une_session_recue_ne_previent_pas()
        => Assert.False(DefiSansSession.Doit(true, sessionRecue: true, Long, false));

    [Fact]
    public void Une_partie_hors_defi_ne_previent_pas_par_ce_chemin()
        => Assert.False(DefiSansSession.Doit(estDefi: false, false, Long, false));

    [Fact]
    public void Une_fermeture_immediate_n_est_pas_une_tentative()
    {
        Assert.False(DefiSansSession.Doit(true, false, TimeSpan.FromSeconds(5), false));
        Assert.False(DefiSansSession.Doit(true, false, null, false));
    }

    [Fact]
    public void Le_bandeau_ne_se_dit_qu_une_fois()
        => Assert.False(DefiSansSession.Doit(true, false, Long, dejaDit: true));

    [Fact]
    public void La_plaque_du_deck_est_une_alerte_courte()
    {
        var n = DefiSansSession.Plaque();
        Assert.Equal("scoring", n.Source);
        Assert.False(string.IsNullOrWhiteSpace(n.Title));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("en_gb")]
    [InlineData("fr")]
    [InlineData("es")]
    [InlineData("it")]
    [InlineData("pt")]
    [InlineData("pt_br")]
    [InlineData("ja")]
    public void Le_texte_est_dans_le_data_pack_pour_chaque_langue(string langue)
    {
        var env = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        var chemin = Path.Combine(!string.IsNullOrEmpty(env) ? env : @"E:\RetroBat\plugins\RetroBat-DataPack", "locales", "interface-texts.json");
        if (!File.Exists(chemin)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(chemin));
        var bloc = doc.RootElement.GetProperty(langue);
        foreach (var cle in new[] { DefiSansSession.CleTitre, DefiSansSession.CleDetail })
        {
            Assert.True(bloc.TryGetProperty(cle, out var v) && !string.IsNullOrWhiteSpace(v.GetString()), $"{langue} : {cle} manque");
            if (langue != "en" && langue != "en_gb")
                Assert.NotEqual(doc.RootElement.GetProperty("en").GetProperty(cle).GetString(), v.GetString());
        }
    }
}

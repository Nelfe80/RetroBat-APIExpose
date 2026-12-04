using System.Text.Json.Nodes;
using RetroBat.Api.Replay.Video;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Reprise apres une coupure pour connexion trop lente (04/12) : la partie n'est pas finie, elle se represente.</summary>
public sealed class DirectPartageRepriseTests
{
    [Fact]
    public void Apres_une_coupure_la_partie_se_represente_avec_after_yield()
    {
        Assert.Equal(RepriseApresCoupure.Suite.SeRepresenter, RepriseApresCoupure.Apres(finie: false, coupee: true, siteAReponduALaCoupure: true));
        var d = new JsonObject();
        RepriseApresCoupure.AjouterAuxChamps(d, 1, enAttenteDAntenne: true);
        Assert.True((bool)d["after_yield"]!);
        Assert.Equal(1, (int)d["yields"]!);
    }

    [Fact]
    public void La_coupure_n_est_close_qu_une_fois_le_site_joint()
    {
        Assert.Equal(RepriseApresCoupure.Suite.Continuer, RepriseApresCoupure.Apres(false, true, siteAReponduALaCoupure: false));
    }

    [Fact]
    public void Yields_s_incremente_et_after_yield_cesse_une_fois_a_l_antenne()
    {
        var d = new JsonObject();
        RepriseApresCoupure.AjouterAuxChamps(d, 3, enAttenteDAntenne: true);
        Assert.Equal(3, (int)d["yields"]!);
        var e = new JsonObject();
        RepriseApresCoupure.AjouterAuxChamps(e, 3, enAttenteDAntenne: false);
        Assert.Equal(3, (int)e["yields"]!);
        Assert.False(e.ContainsKey("after_yield"));
    }

    [Fact]
    public void Une_partie_jamais_coupee_n_ajoute_rien()
    {
        var d = new JsonObject();
        RepriseApresCoupure.AjouterAuxChamps(d, 0, enAttenteDAntenne: true);
        Assert.Empty(d);
    }

    [Fact]
    public void Une_vraie_fin_apres_une_coupure_ne_se_represente_plus()
    {
        Assert.Equal(RepriseApresCoupure.Suite.Terminer, RepriseApresCoupure.Apres(finie: true, coupee: false, siteAReponduALaCoupure: true));
        Assert.Equal(RepriseApresCoupure.Suite.Terminer, RepriseApresCoupure.Apres(finie: true, coupee: true, siteAReponduALaCoupure: true));
    }

    [Fact]
    public void L_attente_suit_retry_after_s_puis_poll_after()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), RepriseApresCoupure.Attente(JsonNode.Parse("{\"role\":\"wait\",\"retry_after_s\":120,\"poll_after\":10}") as JsonObject, 0));
        Assert.Equal(TimeSpan.FromSeconds(900), RepriseApresCoupure.Attente(JsonNode.Parse("{\"retry_after_s\":5000}") as JsonObject, 0));
        Assert.Equal(TimeSpan.FromSeconds(10), RepriseApresCoupure.Attente(JsonNode.Parse("{\"poll_after\":10}") as JsonObject, 0));
        Assert.Equal(TimeSpan.FromSeconds(30), RepriseApresCoupure.Attente(JsonNode.Parse("{\"role\":\"wait\"}") as JsonObject, 0));
    }

    [Fact]
    public void La_relance_de_l_exe_vise_le_film_en_cours_et_la_coupure_ne_finit_pas_la_partie()
    {
        // Garde de source : Lancer relit _capture.FilmEnCours() (le film qui tourne toujours) et RendreLAntenne ne pose plus Finie.
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "src", "RetroBat.Api", "Replay", "Video", "DirectPartageService.cs")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var src = File.ReadAllText(Path.Combine(dir!, "src", "RetroBat.Api", "Replay", "Video", "DirectPartageService.cs")).Replace("\r", "");
        var lancer = src[src.IndexOf("Task<LanceurDuDirect.Rapport>? Lancer(", StringComparison.Ordinal)..];
        Assert.Contains("_capture.FilmEnCours() is not { } film", lancer[..600]);
        Assert.Contains("film.Fichier", lancer);
        var rendre = src[src.IndexOf("private void RendreLAntenne(", StringComparison.Ordinal)..];
        rendre = rendre[..rendre.IndexOf("\n    }\n", StringComparison.Ordinal)];
        Assert.DoesNotContain("p.Finie = true", rendre);
    }

    [Fact]
    public void Un_test_de_reprise_rate_attend_retry_after_s_puis_se_represente()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"ok\":true,\"role\":\"stop\",\"reason\":\"test\",\"retry_after_s\":120}") as JsonObject));
        Assert.Equal(TimeSpan.FromSeconds(90), RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"stop\",\"reason\":\"test\",\"retry_after_s\":90}") as JsonObject));
        Assert.Equal(TimeSpan.FromSeconds(120), RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"stop\",\"reason\":\"test\"}") as JsonObject, enReprise: true));
        Assert.Null(RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"stop\",\"reason\":\"test\"}") as JsonObject, enReprise: false));
        Assert.Equal(TimeSpan.FromSeconds(120), RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"stop\",\"reason\":\"test\",\"retry_after_s\":120}") as JsonObject, enReprise: false));
    }

    [Fact]
    public void Un_stop_sans_retry_after_s_reste_une_fin_comme_avant()
    {
        Assert.Null(RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"stop\"}") as JsonObject, true));
        Assert.Null(RepriseApresCoupure.AttenteApresTestRate(JsonNode.Parse("{\"role\":\"wait\",\"retry_after_s\":120}") as JsonObject, true));
        Assert.Null(RepriseApresCoupure.AttenteApresTestRate(null, true));
    }
}

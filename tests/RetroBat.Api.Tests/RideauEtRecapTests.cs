using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Le rideau du depart d'expedition (regle « tenir ou retirer ») et le recapitulatif <c>recap.json</c> (10/12).</summary>
public sealed class RideauEtRecapTests
{
    [Fact]
    public void Le_rideau_se_tient_jusqu_a_l_apparition_du_retroarch_puis_se_retire_apres_la_grace()
    {
        Assert.Equal(MotifDuRideau.Aucun, RideauPur.Decider(TimeSpan.FromSeconds(5), null, false));
        // RetroArch vient d'apparaitre : sa fenetre n'est pas encore la, le rideau tient.
        Assert.Equal(MotifDuRideau.Aucun, RideauPur.Decider(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(500), false));
        Assert.Equal(MotifDuRideau.RetroArchApparu, RideauPur.Decider(TimeSpan.FromSeconds(23), RideauPur.GraceApresLApparition, false));
    }

    [Fact]
    public void Le_rideau_se_retire_au_delai_maximal_ou_si_le_depart_est_abandonne()
    {
        Assert.Equal(MotifDuRideau.Aucun, RideauPur.Decider(RideauPur.DelaiMax - TimeSpan.FromSeconds(1), null, false));
        Assert.Equal(MotifDuRideau.DelaiDepasse, RideauPur.Decider(RideauPur.DelaiMax, null, false));
        Assert.Equal(MotifDuRideau.DepartAbandonne, RideauPur.Decider(TimeSpan.FromSeconds(1), null, true));
        // L'abandon l'emporte sur tout.
        Assert.Equal(MotifDuRideau.DepartAbandonne, RideauPur.Decider(RideauPur.DelaiMax, TimeSpan.FromSeconds(10), true));
    }

    [Fact]
    public void Le_texte_du_rideau_vient_du_data_pack_sinon_de_l_anglais()
    {
        Assert.Equal("Le groupe descend...", RideauPur.Texte(c => c == "haven.curtain.descending" ? "Le groupe descend..." : c, retour: false));
        Assert.Equal("The group is descending...", RideauPur.Texte(c => c, retour: false));
        Assert.Equal("Back to the haven...", RideauPur.Texte(c => c, retour: true));
    }

    private static ExpeditionFinie Fin(int? niveau = null, int? xp = null, int? or = null)
        => new("salle", "diablo", "h1", "Ulfmar", "warrior", true, new DateTime(2026, 12, 10, 17, 15, 0, DateTimeKind.Utc), new DateTime(2026, 12, 10, 17, 39, 40, DateTimeKind.Utc), "personal", niveau, xp, or, "x");

    [Fact]
    public void Le_recap_dit_la_duree_la_profondeur_et_les_quetes_faites_sans_inventer_ce_qu_il_ignore()
    {
        var avant = new SortieDuHavre("diablo", "h1", "Ulfmar", "warrior", 1, 0, 150, DateTime.UtcNow);
        var json = JsonNode.Parse(RecapDExpeditionPur.Composer(Fin(), avant, """{"t":1,"depth":9,"lazarus":"tue","fleshdoom":"vivant"}""", DateTime.UtcNow))!;
        Assert.Equal(1, (int) json["v"]!);
        Assert.Equal(1480, (int) json["duration_s"]!);
        Assert.Equal(9, (int) json["depth"]!);
        Assert.Equal("Ulfmar", (string) json["hero"]!["name"]!);
        Assert.Equal(1, (int) json["before"]!["level"]!);
        Assert.Equal(150, (int) json["before"]!["gold"]!);
        Assert.Null(json["after"]);
        Assert.Null(json["gained"]);
        Assert.Null(json["kills"]);
        Assert.Equal(["lazarus"], json["quests"]!["completed"]!.AsArray().Select(n => (string) n!));
        Assert.Equal("personal", (string) json["deposit"]!);
    }

    [Fact]
    public void Le_recap_calcule_le_gain_quand_le_heros_d_apres_est_lu()
    {
        var avant = new SortieDuHavre("diablo", "h1", "Ulfmar", "warrior", 1, 0, 150, DateTime.UtcNow);
        var json = JsonNode.Parse(RecapDExpeditionPur.Composer(Fin(2, 4142, 215), avant, null, DateTime.UtcNow))!;
        Assert.Equal(2, (int) json["after"]!["level"]!);
        Assert.Equal(1, (int) json["gained"]!["levels"]!);
        Assert.Equal(4142, (int) json["gained"]!["experience"]!);
        Assert.Equal(65, (int) json["gained"]!["gold"]!);
        Assert.Null(json["depth"]);
        // Sans le « avant » (sortie du havre inconnue), aucun gain n'est invente.
        var sansAvant = JsonNode.Parse(RecapDExpeditionPur.Composer(Fin(2, 4142, 215), null, "pas json", DateTime.UtcNow))!;
        Assert.Null(sansAvant["before"]);
        Assert.Null(sansAvant["gained"]!["experience"]);
    }

    [Fact]
    public void La_sortie_du_havre_se_lit_dans_hero_json_ou_se_replie_sur_le_heros_connu()
    {
        var sortie = RecapDExpeditionPur.DepuisLaSortie("diablo", "h1", "Repli", "rogue", 3,
            """{"t":1,"sha256":"ab","name":"Ulfmar","class":"warrior","level":4,"experience":900,"gold":77}""", DateTime.UtcNow)!;
        Assert.Equal(("Ulfmar", "warrior", 4, 900, 77), (sortie.Nom, sortie.Classe, sortie.Niveau, sortie.Experience, sortie.Or));
        var repli = RecapDExpeditionPur.DepuisLaSortie("diablo", "h1", "Repli", "rogue", 3, null, DateTime.UtcNow)!;
        Assert.Equal(("Repli", "rogue", 3, null, null), (repli.Nom, repli.Classe, repli.Niveau, repli.Experience, repli.Or));
    }
}

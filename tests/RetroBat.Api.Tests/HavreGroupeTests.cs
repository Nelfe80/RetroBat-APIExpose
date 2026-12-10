using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Le groupe et le chat du havre (CONTRAT_GROUPE_HAVRE.md) : calculs purs.</summary>
public sealed class HavreGroupeTests
{
    private static readonly string H1 = new('a', 32);

    private static JsonObject Expedition(string etat, string porte, params (string Heros, string Reponse)[] reponses)
    {
        var a = new JsonObject();
        foreach (var (h, r) in reponses)
        {
            a[h] = r;
        }

        return new JsonObject { ["state"] = etat, ["door"] = porte, ["answers"] = a };
    }

    private static InstantaneDuGroupe Groupe(int membres = 1)
        => new("room1", "chef", 4, Enumerable.Range(0, membres).Select(i => new MembreDuGroupe("h" + i, "P" + i, true, i == 0)).ToList(), []);

    [Fact]
    public void Un_groupe_meme_d_un_seul_ferme_le_portail_direct_et_sans_groupe_il_reste_ouvert()
    {
        Assert.False(HavreGroupePur.PortailDirectAutorise(Groupe(1)));
        Assert.False(HavreGroupePur.PortailDirectAutorise(Groupe(3)));
        Assert.True(HavreGroupePur.PortailDirectAutorise(null));
    }

    [Fact]
    public void Sans_groupe_portal_json_part_en_solo_comme_en_1_9_244()
    {
        var portail = new PortailFranchi(10, "portal_5", 5);
        Assert.Equal(SuiteDuPortail.PartirSeul, HavrePur.DecisionDuPortail(portail, 0, true, false, 1));
    }

    [Fact]
    public void Avec_un_groupe_le_depart_vient_du_launch_du_site_a_l_etage_de_la_porte()
    {
        var exclus = HavreGroupePur.DepartDuGroupe(Expedition("launching", "portal_5", ("h0", "yes"), ("h1", "no")), out var etage);
        Assert.Equal(5, etage);
        Assert.Equal(["h1"], exclus);
        Assert.Null(HavreGroupePur.DepartDuGroupe(Expedition("choosing", "portal_5"), out _));
        Assert.Null(HavreGroupePur.DepartDuGroupe(null, out _));
    }

    [Fact]
    public void Les_galeries_de_quete_et_les_portes_inconnues_ne_partent_pas()
    {
        Assert.Null(HavreGroupePur.DepartDuGroupe(Expedition("launching", "gillian"), out _));
        Assert.Null(HavreGroupePur.DepartDuGroupe(Expedition("launching", "portal_2"), out _));
        Assert.Equal(0, HavreGroupePur.EtageDeLaPorte("fleshdoom"));
        Assert.Equal(13, HavreGroupePur.EtageDeLaPorte("portal_13"));
        Assert.Equal(-1, HavreGroupePur.EtageDeLaPorte("portal_2"));
    }

    [Fact]
    public void Les_commandes_du_coeur_sont_lues_dans_l_ordre_et_une_seule_fois()
    {
        var json = """{"v":1,"cmds":[{"seq":3,"cmd":"leave"},{"seq":1,"cmd":"invite","hero_id":"x"},{"seq":2,"cmd":"accept","id":"i"}]}""";
        Assert.Equal([1L, 2, 3], HavreGroupePur.LireCommandes(json, 0).Select(c => c.Seq));
        Assert.Equal([3L], HavreGroupePur.LireCommandes(json, 2).Select(c => c.Seq));
        Assert.Empty(HavreGroupePur.LireCommandes("pas du json", 0));
        Assert.Empty(HavreGroupePur.LireCommandes(null, 0));
    }

    [Fact]
    public void Les_commandes_de_salle_et_les_operations_du_site_sont_separees()
    {
        Assert.All(new[] { "invite", "accept", "decline", "leave" }, c => Assert.True(HavreGroupePur.EstUneCommandeDeSalle(c)));
        Assert.False(HavreGroupePur.EstUneCommandeDeSalle("choose"));
        Assert.Equal("choose", HavreGroupePur.OperationDuSite("choose"));
        Assert.Null(HavreGroupePur.OperationDuSite("invite"));
    }

    [Fact]
    public void Le_debit_du_chat_est_de_cinq_messages_par_cinq_secondes()
    {
        var q = new Queue<long>();
        for (var i = 0; i < 5; i++)
        {
            Assert.False(HavreGroupePur.DebitDepasse(q, 1000));
            q.Enqueue(1000);
        }

        Assert.True(HavreGroupePur.DebitDepasse(q, 2000));
        Assert.False(HavreGroupePur.DebitDepasse(q, 6000));
    }

    [Fact]
    public void Le_texte_est_nettoye_les_canaux_et_les_identifiants_verifies()
    {
        Assert.Equal("a b", HavreGroupePur.NettoyerLeTexte("  a\t\n b  "));
        Assert.Equal(HavreGroupePur.TexteMax, HavreGroupePur.NettoyerLeTexte(new string('x', 500)).Length);
        Assert.True(HavreGroupePur.CanalDeParole("party"));
        Assert.False(HavreGroupePur.CanalDeParole("all"));
        Assert.True(HavreGroupePur.HerosValide(H1));
        Assert.False(HavreGroupePur.HerosValide("ABC"));
        Assert.Equal("town", HavreGroupePur.Zone(null));
        Assert.Equal("cellar", HavreGroupePur.Zone(" Cellar!! "));
    }

    [Fact]
    public void Une_invitation_expire_apres_trente_secondes()
    {
        Assert.False(HavreGroupePur.InvitationExpiree(0, 29_000));
        Assert.True(HavreGroupePur.InvitationExpiree(0, 30_000));
    }
}

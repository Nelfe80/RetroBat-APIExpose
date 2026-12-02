using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// L'ECRAN DE L'INVITE TIENT JUSQU'A SA CONNEXION (Ash et Snapouille, Bubble Bobble, 01/12) : il s'effacait 3 s apres l'arrivee
/// du jeu, la connexion en prend jusqu'a 11 (mot de passe tape quatre fois) : ecran noir, jeu deja parti. Le signal est le
/// passage en joueur netplay lu dans le journal de RetroArch ; sans journal a lire, 3 s comme avant ; borne haute 20 s.
/// </summary>
public class MultiplayerTenueDeLInviteTests
{
    private static readonly TimeSpan S3 = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData("[INFO] [Netplay] Vous avez rejoint le jeu en tant que joueur 2 (ping: 1393 ms)")]
    [InlineData("[INFO] [Netplay] You have joined as player 2 (ping: 49 ms)")]
    [InlineData("[INFO] [Netplay] You have joined as player 2")]
    [InlineData("[INFO] [Netplay] Du bist als Spieler 2 beigetreten (ping: 80 ms)")]
    public void Le_passage_en_joueur_se_lit_dans_toutes_les_langues(string ligne)
        => Assert.True(MultiplayerAttenteDesInvites.ARejoint([ligne]));

    [Fact]
    public void Une_connexion_encore_en_cours_n_est_pas_un_passage_en_joueur()
    {
        string[] journal =
        [
            "[INFO] [Netplay] Queued tunnel link connection.",
            "[WARN] [Netplay] Le CRC32 du contenu est différent. Impossible d'utiliser des jeux non-identiques.",
            "[INFO] [Netplay] Connecté à: \"NELFEPLAY_Ash_f77b0403\"",
            "[INFO] [Config] ping: 10 ms",
        ];
        Assert.False(MultiplayerAttenteDesInvites.ARejoint(journal));
    }

    [Fact]
    public void Seules_les_lignes_de_ce_lancement_comptent_et_un_journal_recree_se_relit_du_debut()
    {
        var chemin = Path.Combine(Path.GetTempPath(), "tenue-invite-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(chemin, "[INFO] [Netplay] Vous avez rejoint le jeu en tant que joueur 2 (ping: 40 ms)\n[INFO] autre\n");
            var marque = MultiplayerAttenteDesInvites.NombreDeLignes(chemin);
            Assert.False(MultiplayerAttenteDesInvites.ARejoint(chemin, marque), "la ligne d'avant le lancement ne compte pas");

            File.AppendAllText(chemin, "[INFO] [Netplay] Vous avez rejoint le jeu en tant que joueur 2 (ping: 90 ms)\n");
            Assert.True(MultiplayerAttenteDesInvites.ARejoint(chemin, marque));

            // Le journal d'un nouveau lancement, plus court que la marque : relu depuis son debut.
            File.WriteAllText(chemin, "[INFO] [Netplay] You have joined as player 2 (ping: 12 ms)\n");
            Assert.True(MultiplayerAttenteDesInvites.ARejoint(chemin, 50));
        }
        finally
        {
            File.Delete(chemin);
        }
    }

    [Fact]
    public void Un_journal_absent_ne_se_lit_pas()
        => Assert.False(MultiplayerAttenteDesInvites.LeJournalExiste(Path.Combine(Path.GetTempPath(), "absent-" + Guid.NewGuid().ToString("N") + ".log")));

    [Theory]
    [InlineData(1, false)]
    [InlineData(2.9, false)]
    [InlineData(3, true)]
    [InlineData(40, true)]
    public void Sans_journal_a_lire_la_tenue_reste_de_3_s(double secondes, bool partir)
        => Assert.Equal(partir, MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(secondes), journalLisible: false, rejointA: null));

    [Fact]
    public void L_invite_qui_se_connecte_en_11_s_garde_son_ecran_jusqu_a_sa_jonction()
    {
        // Snapouille : 3 s, 8 s, 11 s sans passage en joueur, l'ecran tient.
        foreach (var s in new[] { 3.0, 5.0, 8.0, 11.0, 19.5 })
        {
            Assert.False(MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(s), true, null), $"{s} s");
        }

        // Il rejoint a 11 s : une seconde pour charger l'etat de l'hote, puis le depart.
        var rejoint = TimeSpan.FromSeconds(11);
        Assert.False(MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(11.5), true, rejoint));
        Assert.True(MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(12), true, rejoint));
    }

    [Fact]
    public void Un_invite_deja_connecte_ne_part_jamais_avant_3_s()
    {
        Assert.False(MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(2), true, TimeSpan.FromSeconds(0.5)));
        Assert.True(MultiplayerPanelService.LInviteDoitPartir(S3, true, TimeSpan.FromSeconds(0.5)));
    }

    [Fact]
    public void La_borne_haute_rend_l_ecran_meme_sans_passage_en_joueur()
    {
        Assert.False(MultiplayerPanelService.LInviteDoitPartir(TimeSpan.FromSeconds(19.9), true, null));
        Assert.True(MultiplayerPanelService.LInviteDoitPartir(MultiplayerPanelService.BorneHauteDeLInvite, true, null));
    }
}

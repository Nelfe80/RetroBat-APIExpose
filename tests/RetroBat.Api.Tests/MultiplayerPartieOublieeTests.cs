using System.Text.Json;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using RetroBat.Domain.Events;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 02/12, Bubble Bobble en MULTIPLAYER (Ash et Snapouille, 01/12) : « partie MULTIPLAYER oubliee : le jeu charge
/// (bubble-bobble) n'est pas celui de la gameroom ». Le champ <c>Rom</c> de l'attestation est le NOM DU GROUPE apres alias,
/// sans extension ; la salle porte le chemin du fichier. Leur comparaison par nom de fichier etait fausse pour toute coop.
/// </summary>
[Collection("MultiplayerScoring")]
public class MultiplayerPartieOublieeTests
{
    private const string Chemin = @"E:\RetroBat\roms\fbneo\bublbobl.zip";

    [Fact]
    public void L_ancienne_comparaison_par_nom_de_fichier_rate_toujours_le_groupe()
    {
        // Ce que valait le controle : « bubble-bobble » (Rom, apres alias) contre « bublbobl.zip » (Chemin de la salle).
        Assert.NotEqual(Path.GetFileName("bubble-bobble"), Path.GetFileName(Chemin));
        // Meme sans alias, le nom sans extension n'est jamais egal au nom du fichier.
        Assert.NotEqual(Path.GetFileName("bublbobl"), Path.GetFileName(Chemin));
    }

    [Fact]
    public void Le_meme_fichier_lance_est_le_jeu_de_la_salle()
    {
        Assert.True(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, Chemin, null));
        Assert.True(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, @"e:\retrobat\roms\fbneo\BUBLBOBL.ZIP", null));
        Assert.True(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, @"E:\RetroBat\roms\fbneo\..\fbneo\bublbobl.zip", null));
    }

    [Fact]
    public void Un_autre_jeu_n_est_jamais_celui_de_la_salle()
    {
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, @"E:\RetroBat\roms\fbneo\ddragon.zip", null, _ => "aaaa"));
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, @"E:\RetroBat\roms\fbneo\ddragon.zip", "bbbb", _ => "aaaa"));
        // Sans rien pour le dire, on ne sait pas : jamais de porte ouverte.
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, null, null));
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, "", "  ", _ => "aaaa"));
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, null, "bbbb", _ => null));
        Assert.False(MultiplayerScoring.MemeJeuQueLaSalle("", Chemin, "aaaa", _ => "aaaa"));
    }

    [Fact]
    public void Le_md5_du_contenu_dit_le_meme_jeu_quand_le_chemin_manque_ou_differe()
    {
        // Le chemin n'etait pas connu (contexte d'ES pas encore a jour) : le md5 mesure par le wrapper fait foi.
        Assert.True(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, null, "AAAA", _ => "aaaa"));
        // Le meme zip range ailleurs (autre dossier de roms).
        Assert.True(MultiplayerScoring.MemeJeuQueLaSalle(Chemin, @"F:\autre\bublbobl.zip", "aaaa", _ => "aaaa"));
    }

    private static string Attestation(string? contentPath, string? md5, string rom = "bubble-bobble")
        => JsonSerializer.Serialize(new
        {
            SystemId = "arcade",
            Rom = rom,
            ListenerSha256 = "ab12",
            ContentMd5 = md5,
            ContentPath = contentPath,
            ContentSet = "bublbobl",
        });

    private static PartieMultiplayerCertifiee Partie() => new("0123456789abcdef0123456789abcdef", 1, 1, 2, Chemin, null, [], 0);

    private static NelfePlayScoringReporter Rapporteur(out SimpleEventBus bus)
    {
        bus = new SimpleEventBus();
        return new NelfePlayScoringReporter(bus, new HttpClientFactoryBidon(),
            new NelfePlayDeviceStore(Microsoft.Extensions.Logging.Abstractions.NullLogger<NelfePlayDeviceStore>.Instance));
    }

    private static EventEnvelope Evenement(string type, string json)
        => new() { Type = type, Payload = JsonDocument.Parse(json).RootElement.Clone() };

    private static EventEnvelope Debut() => Evenement("ui.game.started",
        JsonSerializer.Serialize(new { Source = "multiplayer", SystemId = "arcade", GamePath = Chemin, GameName = "Bubble Bobble" }));

    [Fact]
    public void L_attestation_du_jeu_de_la_salle_ne_fait_plus_oublier_la_partie()
    {
        var r = Rapporteur(out _);
        MultiplayerScoring.Oublier();
        MultiplayerScoring.Poser(Partie(), DateTime.UtcNow);
        r.HandleEvent(Debut());
        Assert.NotNull(r.MultiplayerDeLaPartie());

        // Le cas du 01/12 : Rom = groupe apres alias, chemin complet du fichier lance.
        r.HandleEvent(Evenement("scoring.listener.attestation", Attestation(Chemin, null)));

        Assert.NotNull(r.MultiplayerDeLaPartie());
        Assert.Equal("ab12", r.ListenerShaVu());
    }

    [Fact]
    public void Un_autre_jeu_charge_fait_toujours_oublier_la_partie()
    {
        var r = Rapporteur(out _);
        MultiplayerScoring.Oublier();
        MultiplayerScoring.Poser(Partie(), DateTime.UtcNow);
        r.HandleEvent(Debut());

        r.HandleEvent(Evenement("scoring.listener.attestation", Attestation(@"E:\RetroBat\roms\fbneo\ddragon.zip", "ffff", rom: "double-dragon")));

        Assert.Null(r.MultiplayerDeLaPartie());
    }

    [Fact]
    public void L_attestation_arrivee_avant_le_debut_de_la_partie_survit_a_la_remise_a_zero()
    {
        // Le lancement MULTIPLAYER annonce « ui.game.started » quand l'API VOIT l'emulateur : le wrapper a pu attester avant,
        // et la remise a zero du debut effacait l'empreinte (« 1CC MULTI : STOP, pas d'attestation »).
        var r = Rapporteur(out _);
        MultiplayerScoring.Oublier();
        MultiplayerScoring.Poser(Partie(), DateTime.UtcNow);
        // Le contexte d'ES n'avait pas encore le jeu : ni chemin ni set, seul le md5 du wrapper (inconnu ici de l'API).
        r.HandleEvent(Evenement("scoring.listener.attestation", Attestation(null, null)));
        Assert.Equal("ab12", r.ListenerShaVu());

        r.HandleEvent(Debut());

        Assert.NotNull(r.MultiplayerDeLaPartie());
        Assert.Equal("ab12", r.ListenerShaVu());
    }

    [Fact]
    public void Une_attestation_d_avant_la_pose_n_est_pas_reprise()
    {
        var r = Rapporteur(out _);
        MultiplayerScoring.Oublier();
        r.HandleEvent(Evenement("scoring.listener.attestation", Attestation(@"E:\autre\jeu.zip", null, rom: "autre")));
        MultiplayerScoring.Poser(Partie(), DateTime.UtcNow.AddSeconds(1));

        r.HandleEvent(Debut());

        Assert.Null(r.ListenerShaVu());
    }

    [Fact]
    public void Les_trois_causes_de_l_arret_sur_les_ports_se_distinguent()
    {
        const string vide = """{"ports":[{"port":0,"press_count":0,"impossible_inputs":0}]}""";
        Assert.False(NelfePlayScoringReporter.PortsDetailles("""{"press_count":12}"""));
        Assert.True(NelfePlayScoringReporter.PortsDetailles(vide));
        Assert.Equal(0, NelfePlayScoringReporter.JoueursActifs(vide));
        Assert.Equal(1, NelfePlayScoringReporter.JoueursActifs("""{"ports":[{"port":0,"press_count":9},{"port":1,"press_count":0}]}"""));
    }

    private sealed class HttpClientFactoryBidon : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}

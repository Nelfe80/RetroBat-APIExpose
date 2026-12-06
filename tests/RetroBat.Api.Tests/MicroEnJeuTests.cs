using RetroBat.Api.Adventure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.VocalRoom;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>HOTKEY + Y en jeu (27/11), ligne et badge du panneau Adventure, indice de depart.</summary>
public sealed class MicroEnJeuTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void Y_n_arme_le_geste_qu_en_jeu_avec_la_hotkey(bool enJeu, bool hotkey, bool attendu)
        => Assert.Equal(attendu, MicroEnJeu.Arme(enJeu, hotkey));

    [Fact]
    public void Court_coupe_le_micro_maintenu_coupe_le_son_non_arme_rien()
    {
        Assert.Equal(GesteDuVocal.Micro, MicroEnJeu.Relache(true, 150, 600));
        Assert.Equal(GesteDuVocal.Son, MicroEnJeu.Relache(true, 600, 600));
        Assert.Equal(GesteDuVocal.Son, MicroEnJeu.Relache(true, 2000, 600));
        Assert.Equal(GesteDuVocal.Rien, MicroEnJeu.Relache(false, 2000, 600));
    }

    [Fact]
    public void Chaque_issue_a_une_cle_du_data_pack_et_aucune_pour_rien()
    {
        Assert.Null(MicroEnJeu.Annonce(IssueDuGeste.Aucune));
        Assert.Equal("multiplayer.voice.mic_on", MicroEnJeu.Annonce(IssueDuGeste.MicroOuvert)!.Value.Cle);
        Assert.Equal("MIC OFF", MicroEnJeu.Annonce(IssueDuGeste.MicroCoupe)!.Value.Defaut);
        Assert.Equal("multiplayer.voice.sound_off", MicroEnJeu.Annonce(IssueDuGeste.SonCoupe)!.Value.Cle);
        Assert.Equal("multiplayer.voice.sound_on", MicroEnJeu.Annonce(IssueDuGeste.SonRendu)!.Value.Cle);
    }

    private sealed class BusMuet : IEventBus
    {
        public IDisposable Subscribe<T>(Action<T> handler) where T : class => new Rien();
        public Task PublishAsync<T>(T evt) where T : class => Task.CompletedTask;
        private sealed class Rien : IDisposable { public void Dispose() { } }
    }

    private static EventEnvelope Bouton(string type, string identite)
        => new() { Type = type, Payload = new { Player = 1, Identity = identite } };

    private static (MicroEnJeuService, List<bool>) Service()
    {
        var appels = new List<bool>();
        var s = new MicroEnJeuService(new BusMuet(), m => { lock (appels) appels.Add(m); return Task.FromResult(IssueDuGeste.MicroCoupe); }, () => 600)
        {
            Annonce = (_, _) => { },
        };
        return (s, appels);
    }

    [Fact]
    public async Task Y_seul_en_jeu_ne_touche_pas_au_vocal()
    {
        var (s, appels) = Service();
        s.SurEvenement(new EventEnvelope { Type = "ui.game.started" });
        s.SurEvenement(Bouton("panel.input.pressed", "y"));
        s.SurEvenement(Bouton("panel.input.released", "y"));
        await Task.Delay(100);
        Assert.Empty(appels);
    }

    [Fact]
    public async Task Hotkey_plus_Y_court_en_jeu_coupe_le_micro()
    {
        var (s, appels) = Service();
        s.SurEvenement(new EventEnvelope { Type = "ui.game.started" });
        s.SurEvenement(Bouton("panel.input.pressed", "select"));
        s.SurEvenement(Bouton("panel.input.pressed", "y"));
        s.SurEvenement(Bouton("panel.input.released", "y"));
        s.SurEvenement(Bouton("panel.input.released", "select"));
        await Task.Delay(200);
        Assert.Equal([false], appels);
    }

    [Fact]
    public async Task Hors_jeu_la_hotkey_ne_commande_rien_ici()
    {
        var (s, appels) = Service();
        s.SurEvenement(Bouton("panel.input.pressed", "select"));
        s.SurEvenement(Bouton("panel.input.pressed", "y"));
        s.SurEvenement(Bouton("panel.input.released", "y"));
        await Task.Delay(100);
        Assert.Empty(appels);
        s.SurEvenement(new EventEnvelope { Type = "ui.game.started" });
        Assert.True(s.EnJeu);
        s.SurEvenement(new EventEnvelope { Type = "ui.game.ended" });
        Assert.False(s.EnJeu);
    }

    [Fact]
    public void La_ligne_du_haut_d_une_aventure_nomme_le_jeu_et_ne_dit_pas_classic()
    {
        string T(string k, string d) => d;
        Assert.Equal("Zelda Four Swords (USA) · ADVENTURE · no ranking", MultiplayerPanelService.InfoDuJeuAventure("Zelda Four Swords", "USA", T));
        Assert.Equal("Secret of Mana · ADVENTURE · no ranking", MultiplayerPanelService.InfoDuJeuAventure("Secret of Mana", null, T));
    }

    [Theory]
    [InlineData(2, "2")]
    [InlineData(3, "2 and 3")]
    [InlineData(4, "2, 3 and 4")]
    public void Les_places_de_l_indice(int joueurs, string attendu) => Assert.Equal(attendu, AdventureIndice.Places(joueurs, "and"));

    [Fact]
    public void L_indice_vient_de_la_cle_du_catalogue_jamais_du_jeu()
    {
        string T(string k, string? d) => k switch
        {
            "adventure.hint.and" => "and",
            "adventure.hint.press_start_to_join" => "Players {players}: press START when your character joins the party",
            "adventure.hint.press_start_to_join_one" => "Player {players}: press START",
            _ => d ?? string.Empty,
        };
        Assert.Equal("Players 2 and 3: press START when your character joins the party", AdventureIndice.Composer("adventure.hint.press_start_to_join", 3, T));
        Assert.Equal("Player 2: press START", AdventureIndice.Composer("adventure.hint.press_start_to_join", 2, T));
        Assert.Null(AdventureIndice.Composer(null, 3, T));
        Assert.Null(AdventureIndice.Composer("cle.inconnue", 3, T));
    }

    [Fact]
    public void Le_catalogue_lit_start_hint_et_la_version_peut_le_surcharger()
    {
        var spec = new AdventureSpec { StartHint = "a" };
        Assert.Equal("a", spec.PourLeContenu(null).StartHint);
    }

    private static MultiplayerRoom Salle(string room, string jeu, string etat, bool aventure, int presents)
        => new()
        {
            Room = room,
            Game = jeu,
            State = etat,
            Adventure = aventure ? new MultiplayerAventure { Id = "adv_" + room } : null,
            Players = Enumerable.Range(0, presents).Select(_ => new MultiplayerJoueur { Present = true }).ToList(),
        };

    private static MultiplayerRoom SalleDecompte(string room, string jeu, int resteMs)
        => Salle(room, jeu, "countdown", false, 2) with { CountdownMs = resteMs };

    [Fact]
    public void La_place_se_donne_au_lanceur_en_arguments_pour_que_le_lanceur_recent_ne_l_efface_pas()
    {
        Assert.Equal(["-netplay_device_layout", "custom_slot", "-netplay_custom_slot", "2"], MultiplayerLaunchPlan.ArgumentsDeLaPlace([2]));
        // Deux ports par place (Title Fight : 1 et 3 pour l'hote), dans l'ordre, sans doublon.
        Assert.Equal(["-netplay_device_layout", "custom_slot", "-netplay_custom_slot", "1_3"], MultiplayerLaunchPlan.ArgumentsDeLaPlace([3, 1, 3]));
        // Hors 1 a 16 : rien (le lanceur ne les lirait pas).
        Assert.Empty(MultiplayerLaunchPlan.ArgumentsDeLaPlace([0, 17, -1]));
        Assert.Empty(MultiplayerLaunchPlan.ArgumentsDeLaPlace([]));
    }

    [Fact]
    public void L_annulation_de_l_hote_sans_invite_part_au_plus_tard_a_140_s_du_lancement_de_la_salle()
    {
        var lancee = new DateTime(2026, 12, 6, 0, 57, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromSeconds(140), MultiplayerPanelService.TempsAvantAnnulation(lancee, lancee));
        // Le jeu arrive 85 s apres le lancement de la salle : il ne reste que 55 s, pas 150.
        Assert.Equal(TimeSpan.FromSeconds(55), MultiplayerPanelService.TempsAvantAnnulation(lancee, lancee.AddSeconds(85)));
        Assert.Equal(TimeSpan.Zero, MultiplayerPanelService.TempsAvantAnnulation(lancee, lancee.AddSeconds(140)));
        Assert.Equal(TimeSpan.Zero, MultiplayerPanelService.TempsAvantAnnulation(lancee, lancee.AddSeconds(200)));
        // Marge sous la tolerance du site (150 s).
        Assert.True(MultiplayerPanelService.LimiteDAnnulation < TimeSpan.FromSeconds(150));
    }

    [Fact]
    public void Sortir_du_panneau_quitte_une_salle_en_attente_ou_un_decompte_qui_a_du_temps()
    {
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "waiting", false, 1), null));
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(SalleDecompte("a", "sf2", 12_000), null));
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "countdown", false, 2), null));   // decompte sans reste connu
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(Salle("b", "mana", "waiting", true, 1), null));      // aventure : meme regle
    }

    [Fact]
    public void Sortir_du_panneau_ne_casse_ni_une_partie_lancee_ni_les_dernieres_secondes_d_un_decompte()
    {
        // Le decompte se fige dans ses 5 dernieres secondes (site) : la marge du sondage porte la garde a 6 s.
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(SalleDecompte("a", "sf2", 5_000), null));
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(SalleDecompte("a", "sf2", 6_000), null));
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(SalleDecompte("a", "sf2", 6_001), null));
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "launching", false, 2), null));
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "playing", false, 2), null));
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "finished", false, 2), null));
        // Le jeu demarre sur cette borne : jamais, meme en attente.
        Assert.False(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "waiting", false, 1), "a"));
        Assert.True(MultiplayerPanelService.PeutQuitterEnSortant(Salle("a", "sf2", "waiting", false, 1), "autre"));
    }

    [Fact]
    public void Une_seule_salle_a_la_fois_les_autres_jeux_en_attente_se_quittent_sans_toucher_aux_parties_ni_aux_aventures()
    {
        var salles = new[]
        {
            Salle("a", "sf2", "waiting", false, 1), Salle("a2", "tmnt", "waiting", false, 1), Salle("a3", "mk", "playing", false, 2),
            Salle("b", "mana", "waiting", true, 1), SalleDecompte("c", "kof", 3_000), SalleDecompte("d", "fatal", 20_000),
        };
        // Le panneau de sf2 s'ouvre : tmnt (attente) et fatal (decompte long) se quittent ; mk joue, kof est fige, mana est une aventure.
        Assert.Equal(["a2", "d"], MultiplayerPanelService.SallesDAutresJeux(salles, "sf2", null).Select(r => r.Room));
        Assert.Equal(["d"], MultiplayerPanelService.SallesDAutresJeux(salles, "sf2", "a2").Select(r => r.Room));
        Assert.Empty(MultiplayerPanelService.SallesDAutresJeux([], "sf2", null));
    }

    [Theory]
    [InlineData(500f, 1000f, 1f)]      // tient : rien ne change
    [InlineData(1000f, 1000f, 1f)]
    [InlineData(1250f, 1000f, 0.8f)]   // deborde : tout est reduit du meme facteur
    [InlineData(4000f, 1000f, 0.55f)]  // plancher : texte lisible
    [InlineData(0f, 1000f, 1f)]
    public void La_barre_d_aide_tient_dans_la_largeur(float total, float place, float attendu)
    {
        var facteur = LeaderboardOverlayService.FacteurPourTenir(total, place);
        Assert.Equal(attendu, facteur, 3);
        if (facteur > 0.55f)
        {
            Assert.True(total * facteur <= place + 0.001f);
        }
    }

    [Fact]
    public void Une_salle_d_aventure_ou_personne_n_est_venu_se_ferme_sauf_celle_du_jeu_ouvert()
    {
        var salles = new[]
        {
            Salle("a", "sf2", "waiting", false, 1),
            Salle("b", "mana", "waiting", true, 1),
            Salle("c", "kirby", "waiting", true, 2),
            Salle("d", "shining", "countdown", true, 1),
            Salle("e", "zelda", "waiting", true, 1),
        };
        Assert.Equal(["b", "e"], MultiplayerPanelService.SallesSeules(salles, null).Select(r => r.Room));
        Assert.Equal(["e"], MultiplayerPanelService.SallesSeules(salles, "mana").Select(r => r.Room));
    }

    private static string T(string k, string d) => d;

    private static MultiplayerInvitation Invitation(string jeu, string? aventure)
        => new() { Invitation = "inv1", Game = jeu, Adventure = aventure, From = new MultiplayerJoueur { Pseudo = "Alice" } };

    private static AventuresDuJeu Aventures(bool enCours)
        => new("", 4, [new AventureLigne("adv1", "", 2, null, enCours, "", ["Bob"])]);

    [Fact]
    public void Une_invitation_recue_n_est_plus_une_offre_mais_une_ligne_de_la_liste()
    {
        // 04/12 : l'offre d'entree ne porte plus que l'aventure dont la salle attend ; l'invitation est une ligne de MY ADVENTURES.
        var offre = MultiplayerPanelService.OffreDEntreeAventure(Aventures(true), false, T);
        Assert.Null(offre!.Invitation);
        Assert.Equal("adv1", offre.Aventure);
    }

    [Fact]
    public void Une_aventure_dont_la_salle_attend_est_montree_en_tete()
    {
        var offre = MultiplayerPanelService.OffreDEntreeAventure(Aventures(true), false, T);
        Assert.Equal("Bob is waiting for you: A to join", offre!.Texte);
        Assert.Equal("adv1", offre.Aventure);
    }

    [Fact]
    public void Ouvrir_le_panneau_seul_ne_propose_aucune_entree()
    {
        Assert.Null(MultiplayerPanelService.OffreDEntreeAventure(Aventures(false), false, T));
        Assert.Null(MultiplayerPanelService.OffreDEntreeAventure(null, false, T));
        Assert.Null(MultiplayerPanelService.OffreDEntreeAventure(Aventures(true), true, T));
    }
}

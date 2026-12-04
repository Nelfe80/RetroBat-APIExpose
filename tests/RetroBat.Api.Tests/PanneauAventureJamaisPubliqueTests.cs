using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 04/12 nuit : un panneau ouvert depuis nelfeplay-adventure sur un jeu des DEUX catalogues (Diablo) restait en ADVENTURE tant que
/// la comparaison de references de EstUneAventure tenait ; une passe de synchronisation la rompait et les gestes gauche/droite
/// rejoignaient une gameroom publique MULTIPLAYER. Le mode est maintenant decide a l'ouverture et tenu.
/// </summary>
public class PanneauAventureJamaisPubliqueTests
{
    [Fact]
    public void Le_jeu_ouvert_garde_le_mode_de_l_ouverture_meme_si_la_session_ne_le_reconnait_plus()
    {
        // La session (references recalculees) dit « pas une aventure » : le panneau ouvert depuis Adventure reste ADVENTURE.
        Assert.True(MultiplayerPanelService.ModeAventure("diablo", true, "diablo", () => false));
        // Ouvert depuis MULTIPLAYER, il reste MULTIPLAYER meme si la session le croit d'Adventure.
        Assert.False(MultiplayerPanelService.ModeAventure("diablo", false, "diablo", () => true));
        // Un autre jeu est tranche par la session.
        Assert.True(MultiplayerPanelService.ModeAventure("diablo", false, "autre", () => true));
    }

    [Fact]
    public void La_salle_du_panneau_est_celle_de_son_mode()
    {
        var multi = new MultiplayerRoom { Room = "m", Game = "diablo", State = "waiting" };
        var aventure = new MultiplayerRoom { Room = "a", Game = "diablo", State = "waiting", Adventure = new MultiplayerAventure { Id = "1aeb" } };
        MultiplayerRoom[] rooms = [multi, aventure];
        Assert.Same(aventure, MultiplayerPanelService.SalleDuMode(rooms, "diablo", true));
        Assert.Same(multi, MultiplayerPanelService.SalleDuMode(rooms, "diablo", false));
        Assert.Null(MultiplayerPanelService.SalleDuMode([multi], "diablo", true));
    }
}

using System.Windows.Forms;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;

internal static class CarbonBezelProof
{
    internal static void Write(string rom, string kind)
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        // Exercise the existing side-panel path even on a 4:3 virtual desktop.
        var aspect = screen.Width / (double)screen.Height >= 1.67 ? 4d / 3 : 3d / 4;
        var bands = PanneauxEnJeu.Calculer(screen.Width, screen.Height, aspect)
            ?? throw new InvalidOperationException("The fixture display does not have side bands.");
        var players = new List<PanneauxEnJeu.Joueur>
        {
            new(1, "Ada", "P1", null, "A", "1700", .75, 16, 8, 3),
            new(2, "Sam", "P2", null, "B", "1500", .4, 31, 4, 2)
        };
        if (kind == StylesDesEcrans.Coop)
        {
            players.Add(new(3, "Lou", "P3", null, "", "", null, 25));
            players.Add(new(4, "Cam", "P4", null, "", "", null, 32));
        }
        using var frame = PanneauxEnJeu.Dessiner(screen.Width, screen.Height, bands, kind, null, players);
        if (!MultiplayerDecor.Ecrire("nes", rom, frame, bands))
            throw new IOException("The production API did not write the in-game bezel.");
    }
}

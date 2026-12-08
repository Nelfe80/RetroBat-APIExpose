using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Text.Json;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;

internal static class CarbonBezelProof
{
    internal static void Capture(string source, string screenshot)
    {
        var screen = Screen.PrimaryScreen!.Bounds;
        using var expected = new Bitmap(source);
        if (expected.Size != screen.Size) throw new InvalidDataException("Bezel size differs from the physical display.");
        using var info = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(source, ".info")));
        var leftWidth = info.RootElement.GetProperty("left").GetInt32();
        var rightWidth = info.RootElement.GetProperty("right").GetInt32();
        var samples = new List<(Point Ink, Color Foreground, Point Nearby, Color Background)>[2] { new(), new() };
        // A pair must include a high-contrast local detail, inside the rail, away from its edge.
        // A monochrome title passes; a matching empty desktop or solid strip cannot pass both samples.
        foreach (var (side, start, end) in new[] { (0, 0, leftWidth), (1, screen.Width - rightWidth, screen.Width) })
        {
            for (var y = 4; y < expected.Height - 4; y += 4)
            for (var x = start + 8; x < end - 14; x += 3)
            {
                var ink = expected.GetPixel(x, y);
                var beside = expected.GetPixel(x + 6, y);
                if (ink.A >= 245 && beside.A >= 245 && Difference(ink, beside) >= 80)
                    samples[side].Add((new Point(x, y), ink, new Point(x + 6, y), beside));
            }
        }
        if (samples.Any(side => side.Count < 20)) throw new InvalidDataException("Insufficient contrasting text or icons in a player rail.");
        using var frame = new Bitmap(screen.Width, screen.Height);
        using var graphics = Graphics.FromImage(frame);
        var matched = new int[2];
        for (var attempt = 0; attempt < 32; attempt++)
        {
            graphics.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
            for (int side = 0; side < samples.Length; side++)
                matched[side] = samples[side].Count(p =>
                {
                    return Difference(frame.GetPixel(p.Ink.X, p.Ink.Y), p.Foreground) < 22 &&
                        Difference(frame.GetPixel(p.Nearby.X, p.Nearby.Y), p.Background) < 22;
                });
            if (Enumerable.Range(0, 2).All(i => matched[i] > samples[i].Count * 0.50))
            {
                frame.Save(screenshot, ImageFormat.Png);
                Console.WriteLine($"RetroArch displayed both player rails: {matched[0]}/{samples[0].Count}, {matched[1]}/{samples[1].Count}.");
                return;
            }
            Thread.Sleep(350);
        }
        frame.Save(screenshot, ImageFormat.Png);
        throw new InvalidDataException($"RetroArch rail pixels mismatch: {matched[0]}/{samples[0].Count}, {matched[1]}/{samples[1].Count}.");
    }

    private static int Difference(Color a, Color b) =>
        Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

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

using System.Drawing;
using Microsoft.Extensions.Logging.Abstractions;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using Xunit;
using L = RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Tests;

[Collection(PolicesPartagees.Nom)]
public sealed class CarbonSceneDrawingTests
{
    [Theory]
    [InlineData("launch")]
    [InlineData("results")]
    public void Shipped_layout_changes_the_real_Windows_drawing(string scene)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "theme-overlays", "es-theme-carbon")))
            root = root.Parent;
        Assert.NotNull(root);
        var appearance = NelfePlayThemeViews.Load(Path.Combine(root!.FullName, "theme-overlays", "es-theme-carbon"), scene);
        Assert.NotNull(appearance.Region("header"));
        Assert.True(appearance.Flag("menu", false));

        L.JoueurDeLancement Player(int seat, string name, L.EtatAuLancement state, string label) =>
            new(seat, name, "", null, "FR", "", "", "", "", "", "", state, label, 28, 4, DateTime.UnixEpoch);
        var launch = new L.EcranDeLancement("pair", "coop", "CO-OP", "Pair", "NELFEPLAY", "Co-op", null,
            [Player(1, "Alex", L.EtatAuLancement.Pret, "Ready"), Player(2, "Sam", L.EtatAuLancement.Synchronisation, "Joining")],
            "", "", "", "", ["Connect", "Play"], 0, "Go!", null, false, "Retry", "Exit", "Hold", "a", "b");
        var fin = new L.EcranDeFin("pair", "coop", "Results", "Pair", "02:42", null,
            [new(1, "Alex", "", null, "A", "1420", "+12", true, 1, "MVP", []),
             new(2, "Sam", "", null, "B", "1400", "+8", false, 2, "", [])], null, "Completed", "Co-op",
            new("Session complete", "Winner", "", "Hold", "Rematch", "Exit"), "a", "b");
        var content = new L.ContenuMultiplayer(["Room"], 0, true, "", "", "", null, [], -1, "", "", [],
            PleinEcran: true, Lancement: scene == "launch" ? launch : null, Fin: scene == "results" ? fin : null);

        byte[] Draw(NelfePlayViewStyle style) => L.ApercuMultiplayer(new EsMenuStyle(), content, "", "", "",
            NullLogger<L>.Instance, temps: 3, sceneStyle: style);
        var original = Draw(NelfePlayViewStyle.Empty);
        var carbon = Draw(appearance);
        using var originalBytes = new MemoryStream(original);
        using var carbonBytes = new MemoryStream(carbon);
        using var a = new Bitmap(originalBytes);
        using var b = new Bitmap(carbonBytes);
        Assert.Equal(a.Size, b.Size);
        // The official menubg is an opaque 242424. Sample the clear margin inside its frame.
        var viewport = appearance.Region("content")!.Map(new RectangleF(0, 0, b.Width, b.Height));
        Assert.Equal(Color.FromArgb(255, 36, 36, 36).ToArgb(), b.GetPixel((int)viewport.Left + 2, (int)viewport.Top + 2).ToArgb());
        var changed = 0;
        for (var y = 8; y < a.Height; y += 16)
            for (var x = 8; x < a.Width; x += 16)
                if (a.GetPixel(x, y) != b.GetPixel(x, y)) changed++;
        Assert.True(changed > 100, $"Only {changed} pixels sampled from the two {scene} scenes changed.");
        if (Environment.GetEnvironmentVariable("NELFEPLAY_THEME_EVIDENCE") is { Length: > 0 } evidence)
        {
            Directory.CreateDirectory(evidence);
            File.WriteAllBytes(Path.Combine(evidence, scene + "-carbon.png"), carbon);
            File.WriteAllBytes(Path.Combine(evidence, scene + "-fallback.png"), original);
        }
    }
}

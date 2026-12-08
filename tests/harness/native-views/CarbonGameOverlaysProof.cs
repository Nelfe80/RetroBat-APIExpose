using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using QRCoder;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Media;

internal static class CarbonGameOverlaysProof
{
    internal static void Capture(string carbonDirectory, string evidenceDirectory)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { Draw(carbonDirectory, evidenceDirectory); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static void Draw(string directory, string evidence)
    {
        NelfePlayViewStyle Load(string id)
        {
            var style = NelfePlayThemeViews.Load(directory, id);
            if (style == NelfePlayViewStyle.Empty) throw new InvalidDataException("Missing Carbon " + id);
            return style;
        }
        Bitmap Render(Form form, string name)
        {
            var image = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(image, form.ClientRectangle);
            image.Save(Path.Combine(evidence, name + ".png"), ImageFormat.Png);
            return image;
        }

        using (var warning = new EsBanniereForm())
        {
            warning.Presenter("World Scoring", "Cette partie ne sera pas classée", "Réglage de difficulté modifié.",
                null, alerte: true, appearance: Load("ingame-warning"));
            using var image = Render(warning, "carbon-ingame-warning");
            var start = Load("ingame-warning").DrawingColor("warningStart", Color.Empty);
            // Sample the left edge of the actual painted gradient, away from the title text.
            int matching = 0;
            for (int y = 0; y < image.Height; y++)
            {
                var pixel = image.GetPixel(3, y);
                if (Math.Abs(pixel.R - start.R) < 6 && Math.Abs(pixel.G - start.G) < 6 && Math.Abs(pixel.B - start.B) < 6) matching++;
            }
            if (matching < 5) throw new InvalidDataException("Carbon warning band was not painted.");
            warning.Masquer();
        }

        var screen = Screen.PrimaryScreen ?? throw new InvalidOperationException("Missing Windows display.");
        using var announcement = new ChallengeAnnounceOverlayService.AnnounceForm(() => screen, () => {}, "fr");
        using var generator = new QRCodeGenerator();
        using var code = generator.CreateQrCode("NelfePlay-CI-Checkin", QRCodeGenerator.ECCLevel.M);
        using var qr = new PngByteQRCode(code);
        announcement.Configure("Pair NES", "Terminer le premier niveau", "Une vie", DateTime.UtcNow.AddMinutes(1),
            null, null, qr.GetGraphic(5), appearance: Load("challenge-announce"));
        announcement.PositionCentered(screen);
        announcement.Show();
        Application.DoEvents();
        using var before = Render(announcement, "carbon-challenge-announce");
        announcement.Configure("Pair NES", "Premier niveau", "", null, null, null, null, "#1", "Temps 00:42",
            Load("challenge-result"));
        announcement.PositionCentered(screen);
        using var after = Render(announcement, "carbon-challenge-result");
        if (announcement.Controls.OfType<PictureBox>().Any(p => p.Visible && p.Image is not null))
            throw new InvalidDataException("Expired challenge QR still visible on the results screen.");
        announcement.Hide();
    }
}

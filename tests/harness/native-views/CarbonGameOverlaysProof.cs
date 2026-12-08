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
        NelfePlayViewStyle Load(string id, string palette = "blue")
        {
            var colors = NelfePlayThemeViews.ReadPalette(directory, palette);
            var style = NelfePlayThemeViews.Load(directory, id, colors);
            if (style == NelfePlayViewStyle.Empty) throw new InvalidDataException("Missing Carbon " + id);
            return style;
        }
        Bitmap Render(Form form, string name)
        {
            // Let the real window paint, including its fade-in, above the running RetroArch game.
            for (int i = 0; i < 32; i++)
            {
                Application.DoEvents();
                Thread.Sleep(25);
            }
            var image = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(image, form.ClientRectangle);
            image.Save(Path.Combine(evidence, name + ".png"), ImageFormat.Png);
            var bounds = Screen.FromControl(form).Bounds;
            using var desktop = new Bitmap(bounds.Width, bounds.Height);
            using (var graphics = Graphics.FromImage(desktop))
                graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            desktop.Save(Path.Combine(evidence, "playing-" + name + ".png"), ImageFormat.Png);
            var origin = form.PointToScreen(Point.Empty) - (Size)bounds.Location;
            int samples = 0, matched = 0;
            for (int y = 2; y < image.Height - 2; y += 3)
            for (int x = 2; x < image.Width - 2; x += 3)
            {
                var ink = image.GetPixel(x, y);
                if (Math.Max(ink.R, Math.Max(ink.G, ink.B)) < 140) continue;
                var dx = x + origin.X;
                var dy = y + origin.Y;
                if (dx < 0 || dy < 0 || dx >= desktop.Width || dy >= desktop.Height) continue;
                samples++;
                var live = desktop.GetPixel(dx, dy);
                if (Math.Abs(ink.R - live.R) < 50 && Math.Abs(ink.G - live.G) < 50 && Math.Abs(ink.B - live.B) < 50)
                    matched++;
            }
            if (samples < 10 || matched < samples * 0.2)
                throw new InvalidDataException($"{name} was not visible over RetroArch: {matched}/{samples} foreground pixels.");
            return image;
        }

        // Read both installed official Carbon palettes and verify the rendered selection band at both ends.
        foreach (var (palette, start, end) in new[] {
            ("blue", Color.FromArgb(0x36, 0x75, 0xCA), Color.FromArgb(0x00, 0x20, 0x5B)),
            ("red", Color.FromArgb(0x8B, 0x00, 0x00), Color.FromArgb(0x6B, 0x20, 0x20)) })
        {
            var view = Load("ingame-warning", palette);
            using var type = view.Font("title", 24f, FontStyle.Bold);
            if (type is null || !type.FontFamily.Name.Contains("Cabin", StringComparison.OrdinalIgnoreCase)
                || view.AssetPath("images", "brand") is null || view.AssetPath("images", "frame") is null)
                throw new InvalidDataException($"Missing official Carbon frame, icon or Cabin-Bold ({palette}).");
            using var warning = new EsBanniereForm();
            warning.Presenter("World Scoring", "Cette partie ne sera pas classée", "Réglage de difficulté modifié.",
                null, alerte: true, appearance: view);
            using var image = Render(warning, palette == "blue" ? "carbon-ingame-warning" : "carbon-ingame-warning-red");
            static bool Close(Color a, Color b) => Math.Abs(a.R - b.R) < 6 && Math.Abs(a.G - b.G) < 6 && Math.Abs(a.B - b.B) < 6;
            var matches = Enumerable.Range(0, image.Height).Count(y =>
                Close(image.GetPixel(3, y), start) && Close(image.GetPixel(image.Width - 4, y), end));
            if (matches < 5) throw new InvalidDataException($"Neither end of the official {palette} Carbon gradient shared a band ({matches}).");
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
        var objective = announcement.Controls.OfType<Label>().Single(label => label.Text == "Terminer le premier niveau");
        if (objective.ForeColor.ToArgb() != Color.FromArgb(0x51, 0x78, 0xC3).ToArgb()
            || !objective.Font.FontFamily.Name.Contains("Cabin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The challenge did not render with Carbon’s blue group color and Cabin face.");
        announcement.Configure("Pair NES", "Premier niveau", "", null, null, null, null, "#1", "Temps 00:42",
            Load("challenge-result", "red"));
        announcement.PositionCentered(screen);
        using var after = Render(announcement, "carbon-challenge-result");
        var result = announcement.Controls.OfType<Label>().Single(label => label.Text == "#1");
        if (result.ForeColor.ToArgb() != Color.FromArgb(0xBD, 0x47, 0x47).ToArgb())
            throw new InvalidDataException("The result did not switch to Carbon’s red group color.");
        if (announcement.Controls.OfType<PictureBox>().Any(p => p.Visible && p.Image is not null))
            throw new InvalidDataException("Expired challenge QR still visible on the results screen.");
        announcement.Hide();
    }
}

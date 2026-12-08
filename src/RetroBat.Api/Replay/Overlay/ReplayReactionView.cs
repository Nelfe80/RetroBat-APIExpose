using System.Drawing;
using System.Drawing.Drawing2D;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Replay.Input;

namespace RetroBat.Api.Replay.Overlay;

/// <summary>Applies the active ES theme to the layered reactions HUD above RetroArch.</summary>
internal sealed class ReplayReactionView
{
    private readonly NelfePlayViewStyle _style;
    private readonly bool _flat;
    private readonly Color _accent, _selection, _selectionEnd, _idle, _plate, _text, _secondary;
    private readonly ThemeRegion? _legend;
    private readonly ThemeRegion? _charge;
    private readonly ThemeRegion? _reaction;
    private readonly Color _legendBackground;
    private readonly Color _legendText;
    private readonly Color _glyphTint;
    internal Color Track { get; }
    internal Color ChargeBackground { get; }
    internal bool HasReactionRegion => _reaction is not null;

    internal ReplayReactionView(NelfePlayViewStyle style)
    {
        _style = style;
        _flat = style.Flag("flat", false);
        _accent = style.DrawingColor("accent", Color.Empty);
        _selection = style.DrawingColor("selection", Color.DimGray);
        _selectionEnd = style.DrawingColor("selectionEnd", Color.DimGray);
        _idle = style.DrawingColor("idle", Color.Empty);
        _plate = style.DrawingColor("plate", Color.Empty);
        _text = style.DrawingColor("text", Color.Empty);
        _secondary = style.DrawingColor("secondary", Color.Empty);
        _legend = style.Region("legend");
        _charge = style.Region("charge");
        _reaction = style.Region("reaction");
        _legendBackground = style.DrawingColor("legendBackground", Color.FromArgb(150, 8, 16, 28));
        _legendText = style.DrawingColor("legendText", Color.FromArgb(245, 245, 200, 90));
        _glyphTint = style.DrawingColor("glyphTint", Color.White);
        Track = style.DrawingColor("track", Color.FromArgb(90, 200, 214, 235));
        ChargeBackground = style.DrawingColor("chargeBackground", Color.FromArgb(150, 8, 16, 28));
    }

    internal Font Typeface(string role, string fallback, float size, FontStyle weight) =>
        _style.Font(role, size, weight) ?? new Font(fallback, size, weight, GraphicsUnit.Pixel);
    internal Color Accent(Color fallback) => _accent.IsEmpty ? fallback : _accent;
    internal Color Plate(Color fallback) => _plate.IsEmpty ? fallback : _plate;
    internal Color Text(Color fallback) => _text.IsEmpty ? fallback : _text;
    internal Color Secondary(Color fallback) => _secondary.IsEmpty ? fallback : _secondary;

    internal RectangleF ReactionBounds(RectangleF playArea, Size screen) => _reaction?.Map(playArea) ??
        new RectangleF(screen.Width * .15f, 0, screen.Width * .70f, screen.Height);

    private Placement PlaceCharge(Graphics graphics, RectangleF playArea, float cx, float cy, float wordWidth)
    {
        // Include the complete family label, the acquisition ring and the three level markers.
        var halfWidth = Math.Max(68, wordWidth / 2 + 4);
        return Place(graphics, _charge?.Map(playArea), new RectangleF(cx - halfWidth, cy - 68, halfWidth * 2, 178));
    }

    // Keep every button and marker visible at the authored position without stretching the glyphs.
    private static Placement Place(Graphics graphics, RectangleF? destination, RectangleF natural)
    {
        if (destination is not { } area || area.Width < 1 || area.Height < 1) return default;
        var scale = Math.Min(area.Width / natural.Width, area.Height / natural.Height);
        var x = area.X + (area.Width - natural.Width * scale) / 2 - natural.X * scale;
        var y = area.Y + (area.Height - natural.Height * scale) / 2 - natural.Y * scale;
        var previous = graphics.Save();
        using var transform = new Matrix(scale, 0, 0, scale, x, y);
        graphics.MultiplyTransform(transform);
        return new Placement(graphics, previous);
    }

    private readonly struct Placement(Graphics graphics, GraphicsState saved) : IDisposable
    {
        public void Dispose() { if (saved is not null) graphics.Restore(saved); }
    }

    // ── légende (bandeau haut) : bouton -> petite icône de réaction (niveau 1) ──
    private static readonly (string Btn, string Fam)[] LegendItems =
    {
        ("A", "hype"), ("B", "wow"), ("X", "respect"), ("Y", "laugh"),
        ("L", "tension"), ("R", "ouch"), ("L2", "love"), ("R2", "rage"), ("×3", "celebrate"),
    };

    internal void DrawLegend(Graphics g, RectangleF playArea, ReplayReactionService.Availability av,
        ReplayReactionSprites? sprites, string locale)
    {
        // Sans planche, la legende garde ses emojis : elle disparaissait tout entiere, et le
        // spectateur ne savait plus qu'il pouvait reagir.
        var can = av.CanReact;
        var rowAlpha = can ? 1f : 0.4f; // légende ESTOMPÉE quand on ne peut pas réagir

        const int icon = 44, gap = 20, padX = 20, padY = 8, statusW = 96;
        using var btnF = Typeface("title", "Segoe UI", 15f, FontStyle.Bold);
        using var gold = new SolidBrush(Color.FromArgb((int)(_legendText.A * rowAlpha), _legendText));

        float total = statusW; // pastille de statut à gauche
        // Les touches se DESSINENT comme dans la barre d'aide d'ES (pictogrammes du theme), et
        // non en lettres : le joueur ne doit apprendre ses boutons qu'une fois. Tant qu'un
        // pictogramme n'est pas pret, la lettre reste en repli.
        const int touche = 30;
        var images = new Image?[LegendItems.Length];
        var bw = new float[LegendItems.Length];
        for (var i = 0; i < LegendItems.Length; i++)
        {
            var id = LegendItems[i].Btn.ToLowerInvariant();
            images[i] = id.StartsWith('\u00d7') ? null : EsButtonGlyphs.Touche(id, touche, _glyphTint);
            bw[i] = images[i]?.Width ?? g.MeasureString(LegendItems[i].Btn, btnF).Width;
            total += bw[i] + 6 + icon + gap;
        }
        total -= gap;

        var rowH = icon + padY * 2;
        var x = (playArea.Width - total) / 2f;
        var y = 16f;
        var natural = new RectangleF(x - padX, y - padY, total + padX * 2, rowH);
        using var placement = Place(g, _legend?.Map(playArea), natural);
        using (var bg = new SolidBrush(_legendBackground))
        {
            if (_flat)
            {
                g.FillRectangle(bg, natural);
                using var accent = new LinearGradientBrush(natural, _selection, _selectionEnd, LinearGradientMode.Horizontal);
                g.FillRectangle(accent, natural.X, natural.Y, natural.Width, 4);
            }
            else FillRounded(g, bg, natural.X, natural.Y, natural.Width, natural.Height, 16);
        }
        var mid = y + rowH / 2f - padY;

        // pastille de statut : anneau de cooldown + compteur de budget restant.
        DrawStatus(g, x + 24, mid, av);
        x += statusW;

        using var fallbackFont = sprites is { Ok: true } ? null : new Font("Segoe UI Emoji", 30, FontStyle.Regular, GraphicsUnit.Pixel);
        for (var i = 0; i < LegendItems.Length; i++)
        {
            var (btn, fam) = LegendItems[i];
            if (images[i] is { } image)
            {
                using var attributs = new System.Drawing.Imaging.ImageAttributes();
                var matrice = new System.Drawing.Imaging.ColorMatrix { Matrix33 = rowAlpha };
                attributs.SetColorMatrix(matrice);
                g.DrawImage(image, new Rectangle((int) x, (int) (mid - image.Height / 2f), image.Width, image.Height),
                    0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributs);
            }
            else
            {
                var bh = g.MeasureString(btn, btnF);
                g.DrawString(btn, btnF, gold, x, mid - bh.Height / 2f);
            }
            x += bw[i] + 6;
            if (sprites is { Ok: true }) sprites.Draw(g, fam, 0, x + icon / 2f, mid, icon, rowAlpha);
            else
            {
                var emoji = ReplayReactionText.Resolve(fam, 1, locale).Emoji;
                var size = g.MeasureString(emoji, fallbackFont!);
                using var ink = new SolidBrush(Color.FromArgb((int)(255 * rowAlpha), Accent(ReplayReactionText.ColorOf(fam))));
                g.DrawString(emoji, fallbackFont!, ink, x + (icon - size.Width) / 2f, mid - size.Height / 2f);
            }
            x += icon + gap;
        }
    }

    // ── jauge de charge (bas-centre, au-dessus de la barre) ──
    internal void DrawCharge(Graphics g, RectangleF playArea, ReplayReactionService.ChargeSnapshot c,
        ReplayReactionSprites? sprites, string locale, Font wordFont, Font? emojiFont)
    {
        var (emoji, word) = ReplayReactionText.Resolve(c.Family, c.Level, locale);
        var color = Accent(ReplayReactionText.ColorOf(c.Family));
        float cx = playArea.Width / 2f;
        float cy = playArea.Bottom - 150f; // au-dessus de la barre d'info (sinon le texte
                                                      // clignote : 2 fenêtres topmost se disputent la zone)
        const float R = 54f;

        using var placement = _charge is null ? default : PlaceCharge(g, playArea, cx, cy,
            g.MeasureString(word, wordFont).Width);
        using (var back = new SolidBrush(ChargeBackground))
        {
            var panel = new RectangleF(cx - R - 14, cy - R - 14, (R + 14) * 2, (R + 14) * 2);
            if (_flat) g.FillRectangle(back, panel);
            else g.FillEllipse(back, panel);
        }
        using (var bp = new Pen(Track, 8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(bp, cx - R, cy - R, R * 2, R * 2, 135, 270);
        using (var pp = new Pen(Color.FromArgb(235, color), 8f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(pp, cx - R, cy - R, R * 2, R * 2, 135, (float)(270 * c.Progress));

        // sprite central : escalade à travers les 6 colonnes selon la charge (le maintien fait « monter » l'icône)
        var eSize = 66f + c.Level * 10f;
        if (sprites is { Ok: true })
        {
            var col = Math.Clamp(c.Level - 1, 0, 2); // icône du design au niveau courant
            sprites.Draw(g, c.Family, col, cx, cy - 2, eSize, 1f);
        }
        else if (emojiFont is not null)
        {
            using var brush = new SolidBrush(color);
            var measured = g.MeasureString(emoji, emojiFont);
            g.DrawString(emoji, emojiFont, brush, cx - measured.Width / 2, cy - 4 - measured.Height / 2);
        }
        DrawWord(g, word, cx, cy + R + 22, wordFont, Text(color), 1f);
        for (var i = 0; i < 3; i++)
        {
            using var b = new SolidBrush(i < c.Level ? color : Secondary(Color.FromArgb(120, 150, 165, 190)));
            g.FillEllipse(b, cx - 16 + i * 14, cy + R + 46, 8, 8);
        }
    }

    internal void DrawWord(Graphics g, string word, float cx, float cy, Font f, Color color, float alpha)
    {
        if (alpha <= 0.02f) return;
        var sz = g.MeasureString(word, f);
        var a = (int)(255 * Math.Clamp(alpha, 0f, 1f));
        var off = Math.Max(2f, f.Size * 0.03f); // ombre proportionnelle à la taille
        if (!_flat)
        {
            using var shadow = new SolidBrush(Color.FromArgb((int)(a * 0.55f), 0, 0, 0));
            g.DrawString(word, f, shadow, cx - sz.Width / 2f + off, cy - sz.Height / 2f + off);
        }
        using var br = new SolidBrush(Color.FromArgb(a, color));
        g.DrawString(word, f, br, cx - sz.Width / 2f, cy - sz.Height / 2f);
    }

    private void DrawStatus(Graphics g, float cx, float cy, ReplayReactionService.Availability av)
    {
        const float r = 20f;
        var empty = av.Budget <= 0;
        var color = empty ? Color.FromArgb(235, 90, 90) : av.CanReact ? Color.FromArgb(90, 220, 120) : Color.FromArgb(240, 190, 70);

        color = av.CanReact ? Accent(color) : _idle.IsEmpty ? color : _idle;
        using (var ring = new Pen(Track, 4f)) g.DrawEllipse(ring, cx - r, cy - r, r * 2, r * 2);
        // remplissage cooldown (ou plein si prêt)
        using (var arc = new Pen(color, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawArc(arc, cx - r, cy - r, r * 2, r * 2, -90, (float)(360 * (empty ? 1 : av.CooldownProgress)));

        // compteur de budget — chiffre GROS avec CONTOUR (effet typo), centré, déborde l'anneau.
        using var numeral = Typeface("title", "Segoe UI", 38f, FontStyle.Bold);
        var fam = numeral.FontFamily;
        using var path = new GraphicsPath();
        path.AddString(av.Budget.ToString(), fam, (int)FontStyle.Bold, 38f, PointF.Empty, StringFormat.GenericTypographic);
        var bnd = path.GetBounds();
        using (var mat = new Matrix()) { mat.Translate(cx - bnd.X - bnd.Width / 2f, cy - bnd.Y - bnd.Height / 2f); path.Transform(mat); }
        if (!_flat)
        {
            using var outline = new Pen(Color.FromArgb(235, 6, 12, 22), 5f) { LineJoin = LineJoin.Round };
            g.DrawPath(outline, path);
        }
        using (var fill = new SolidBrush(Text(color))) g.FillPath(fill, path);
    }

    internal static void FillRounded(Graphics g, Brush b, float x, float y, float w, float h, float r)
    {
        using var path = new GraphicsPath();
        path.AddArc(x, y, r * 2, r * 2, 180, 90);
        path.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        path.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();
        g.FillPath(b, path);
    }
}

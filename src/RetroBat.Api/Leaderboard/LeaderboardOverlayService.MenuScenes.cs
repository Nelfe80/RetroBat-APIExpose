using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Leaderboard;

public sealed partial class LeaderboardOverlayService
{
    private sealed partial class Panneau
    {
        private sealed record MenuEntry(string Title, string[] Lines, string? Portrait = null,
            IReadOnlyList<string?>? Team = null);
        private sealed record MenuHint(string Glyph, string Label);

        private static string SceneText(params string?[] values)
            => string.Join(" · ", values.Where(v => !string.IsNullOrWhiteSpace(v)));

        private void DessinerLaSceneDeMenu(Graphics g, NelfePlayViewStyle style, EcranDeLancement l, Font fallback)
        {
            var cards = new List<MenuEntry>();
            if (l.Fiche is { Count: > 0 } sheet)
                cards.AddRange(sheet.Select(row => new MenuEntry(row.Etiquette, [row.Valeur])));
            else
            {
                foreach (var player in l.Joueurs)
                {
                    cards.Add(new(SceneText(player.Place is { } seat ? "P" + seat : "", player.Pseudo),
                        [SceneText(player.Personnage, player.Pays),
                         SceneText(player.Lettre, player.Cote),
                         SceneText(player.LibelleVictoires, player.Victoires, player.LibelleSerie, player.Serie),
                         SceneText(player.TexteDeLEtat, player.PingMs is { } ping ? ping + " ms" : "")],
                        player.Portrait, player.Coequipiers));
                }
                if (l.Cible is { } target)
                    cards.Add(new(SceneText(target.Pastille, target.Rang), [target.Libelle, target.Valeur, SceneText(target.Joueur, target.Pays),
                        .. target.Chiffres.Select(stat => SceneText(stat.Libelle, stat.Valeur))]));
            }
            var progress = l.Progression?.Lire();
            var hints = new List<MenuHint>();
            if (l.DepartUtc is null && l.AttenteLongue) hints.Add(new(l.GlypheReessayer, l.Reessayer));
            if (l.DepartUtc is null && (l.AttenteLongue || l.SortiePossible)) hints.Add(new(l.GlypheQuitter, SceneText(l.Maintenir, l.Quitter)));
            var step = l.Etape >= 0 && l.Etape < l.Etapes.Count ? l.Etapes[l.Etape] : "";
            DrawSceneMenu(g, style, fallback, l.DepartUtc is null ? l.Mot : l.AVous,
                SceneText(l.Jeu, l.Entete, l.SousTitre), cards, SceneText(l.Etiquette, l.TitreDuConseil, l.Conseil),
                SceneText(l.Legende, step, progress?.Texte), l.DepartUtc is null ? progress?.Part : null, hints);
        }

        private void DessinerLaSceneDeMenu(Graphics g, NelfePlayViewStyle style, EcranDeFin fin, Font fallback)
        {
            var cards = new List<MenuEntry>();
            foreach (var player in fin.Joueurs)
            {
                var lines = new List<string>
                {
                    SceneText(player.Personnage, player.Gagnant ? fin.Textes.Vainqueur : null, player.Distinction),
                    SceneText(player.Rang is { } rank ? "#" + rank : "", player.Lettre,
                        string.IsNullOrEmpty(player.Cote) ? "" : player.PrefixeCote + player.Cote, player.Ecart)
                };
                foreach (var stat in player.Mesures)
                {
                    var value = stat.Texte ?? stat.Valeur?.ToString(stat.Milliers ? "N0" : "0", CultureInfo.CurrentCulture);
                    lines.Add(SceneText(stat.Libelle, value is null ? "" : value + stat.Suffixe));
                }
                cards.Add(new(SceneText(player.Pastille ?? (player.Place is { } seat ? "P" + seat : ""), player.Pseudo),
                    lines.ToArray(), player.Portrait, player.Coequipiers));
            }
            if (fin.Classement is { Count: > 0 } ranking)
                cards.Add(new(fin.Textes.FinDePartie, ranking.Select(row => SceneText(row.Nom, row.Colonne1, row.Colonne2, row.Marque)).ToArray()));
            var score = fin.MonScore;
            var progression = fin.Progression;
            var ratio = fin.Jauge is { } gauge ? SceneText(gauge.Libelle, string.Join(" · ",
                gauge.Parts.Select(p => $"P{p.Place} {p.Part:P0}"))) : "";
            var status = progression is null ? ratio :
                SceneText(progression.Libelle, progression.Gauche, progression.RangGauche, progression.Droite, progression.RangDroite);
            var hints = fin.SansBoutons ? Array.Empty<MenuHint>() : new MenuHint[] {
                new(fin.GlypheRevanche, SceneText(fin.Textes.Maintenir, fin.Textes.Revanche)), new(fin.GlypheQuitter, fin.Textes.Quitter) };
            DrawSceneMenu(g, style, fallback, fin.Titre, SceneText(fin.Textes.FinDePartie, fin.Jeu, fin.Duree, fin.Badge),
                cards, SceneText(score?.Libelle, score?.Valeur, score?.Ruban, score?.Second, fin.Note, fin.Textes.Phrase),
                status, progression?.Part, hints);
        }

        private void DrawSceneMenu(Graphics g, NelfePlayViewStyle style, Font fallback, string title, string subtitle,
            IReadOnlyList<MenuEntry> cards, string note, string status, double? progress, IReadOnlyList<MenuHint> hints)
        {
            if (Width < 2 || Height < 2) return;
            var menu = (style.Region("content") ?? new ThemeRegion(.055, .045, .89, .91)).Map(ClientRectangle);
            var header = (style.Region("header") ?? new ThemeRegion(.025, .018, .95, .135)).Map(menu);
            var players = (style.Region("players") ?? new ThemeRegion(.035, .19, .93, .51)).Map(menu);
            var bg = style.DrawingColor("backdrop", Color.FromArgb(5, 18, 34));
            g.Clear(bg);
            if (Portrait(style.AssetPath("images", "background")) is { } background)
            {
                // Carbon's basic view stretches art/bg.png and multiplies it by the active backgroundColor.
                using var tint = new ImageAttributes();
                tint.SetColorMatrix(new ColorMatrix { Matrix00 = bg.R / 255f, Matrix11 = bg.G / 255f, Matrix22 = bg.B / 255f });
                g.DrawImage(background, ClientRectangle, 0, 0, background.Width, background.Height, GraphicsUnit.Pixel, tint);
            }

            Font Face(string role, string dimension, double fraction, FontStyle weight, float limit = float.MaxValue)
            {
                var size = Math.Max(1f, Math.Min(limit, (float)(Height * style.Number(dimension, fraction, .007, .12))));
                return style.Font(role, size, weight) ?? new Font(fallback.FontFamily, size,
                    fallback.FontFamily.IsStyleAvailable(weight) ? weight : fallback.Style, GraphicsUnit.Pixel);
            }
            using var panel = new SolidBrush(style.DrawingColor("shade", Color.FromArgb(36, 36, 36)));
            using var heading = new SolidBrush(style.DrawingColor("title", Color.FromArgb(250, 250, 250)));
            using var body = new SolidBrush(style.DrawingColor("text", Color.FromArgb(150, 150, 150)));
            using var section = new SolidBrush(style.DrawingColor("group", Color.FromArgb(81, 120, 195)));
            using var footer = new SolidBrush(style.DrawingColor("footer", Color.FromArgb(119, 119, 119)));
            using var selected = new SolidBrush(style.DrawingColor("selected", Color.White));
            using var grid = new Pen(style.DrawingColor("grid", Color.FromArgb(8, 255, 255, 255)));
            var accent = style.DrawingColor("accent", Color.FromArgb(54, 117, 202));
            var end = style.DrawingColor("accentEnd", Color.FromArgb(0, 32, 91));
            using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            using var left = new StringFormat(center) { Alignment = StringAlignment.Near };
            using var titleFont = Face("title", "titleSize", .034, FontStyle.Bold);
            using var bodyFont = Face("body", "bodySize", .026, FontStyle.Regular);
            using var footerFont = Face("body", "footerSize", .02, FontStyle.Regular);
            g.FillRectangle(panel, menu);
            g.DrawString(title.ToUpperInvariant(), titleFont, heading, new RectangleF(header.X, header.Y, header.Width, header.Height * .57f), center);
            g.DrawString(subtitle, bodyFont, body, new RectangleF(header.X, header.Y + header.Height * .57f, header.Width, header.Height * .43f), center);

            int columns = Math.Max(1, Math.Min(cards.Count, 2));
            int rows = Math.Max(1, (cards.Count + columns - 1) / columns);
            float w = players.Width / columns, h = players.Height / rows;
            for (var i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                var bounds = new RectangleF(players.X + i % columns * w, players.Y + i / columns * h, w, h);
                var pad = Math.Min(w * .035f, h * .08f);
                g.DrawRectangle(grid, bounds.X, bounds.Y, bounds.Width, bounds.Height);
                bounds.Inflate(-pad, -pad);
                var pictures = new[] { card.Portrait }.Concat(card.Team ?? []).Select(Portrait).OfType<Image>().ToArray();
                if (pictures.Length > 0)
                {
                    var thumb = Math.Min(bounds.Width * .2f, bounds.Height / pictures.Length);
                    for (int p = 0; p < pictures.Length; p++)
                    {
                        var image = pictures[p];
                        var scale = Math.Min(thumb / image.Width, thumb / image.Height);
                        float iw = image.Width * scale, ih = image.Height * scale;
                        g.DrawImage(image, bounds.X + (thumb - iw) / 2, bounds.Y + p * thumb + (thumb - ih) / 2, iw, ih);
                    }
                    bounds.X += thumb + pad;
                    bounds.Width -= thumb + pad;
                }
                var lines = card.Lines.Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();
                var rowHeight = Math.Min(bounds.Height / (1 + lines.Length), Height * .06f);
                using var name = Face("title", "groupSize", .018, FontStyle.Bold, rowHeight * .72f);
                using var value = Face("body", "bodySize", .026, FontStyle.Regular, rowHeight * .72f);
                var line = new RectangleF(bounds.X, bounds.Y, bounds.Width, rowHeight);
                g.DrawString(card.Title.ToUpperInvariant(), name, section, line, left);
                foreach (var text in lines)
                {
                    line.Y += rowHeight;
                    g.DrawString(text, value, body, line, left);
                }
            }

            RectangleF Band(float y, float height) => new(players.X, menu.Y + menu.Height * y, players.Width, menu.Height * height);
            g.DrawString(note, bodyFont, body, Band(.715f, .08f), center);
            var band = Band(.81f, .058f);
            if (status.Length > 0)
            {
                using var selector = new LinearGradientBrush(band, accent, end, LinearGradientMode.Horizontal);
                g.FillRectangle(selector, band);
                g.DrawString(status, footerFont, selected, band, center);
            }
            if (progress is { } part && double.IsFinite(part))
            {
                var track = Band(.88f, .007f);
                g.FillRectangle(footer, track);
                track.Width *= (float)Math.Clamp(part, 0, 1);
                g.FillRectangle(section, track);
            }
            var hintsArea = Band(.905f, .07f);
            var x = hintsArea.Right;
            foreach (var hint in hints.Reverse())
            {
                if (string.IsNullOrWhiteSpace(hint.Label)) continue;
                var width = Math.Min(hintsArea.Width / hints.Count, g.MeasureString(hint.Label, footerFont).Width + hintsArea.Height);
                var glyph = _service._glyphes?.Glyphe(hint.Glyph, Math.Max(1, (int)footerFont.GetHeight(g)), footer.Color);
                x -= width;
                var label = new RectangleF(x, hintsArea.Y, width, hintsArea.Height);
                if (glyph is not null)
                {
                    g.DrawImage(glyph, label.X, label.Y + (label.Height - glyph.Height) / 2, glyph.Width, glyph.Height);
                    label.X += glyph.Width + 4;
                    label.Width = Math.Max(1, label.Width - glyph.Width - 4);
                }
                g.DrawString(hint.Label, footerFont, footer, label, left);
            }
        }
    }
}

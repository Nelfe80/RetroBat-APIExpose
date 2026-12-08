using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using RetroBat.Domain.Paths;
using RetroBat.Api.Infrastructure;
using static RetroBat.Api.Leaderboard.TraitsDesEcrans;

namespace RetroBat.Api.Leaderboard;

/// <summary>
/// LES PANNEAUX EN JEU (CDC Ecrans v1.0, chapitre 3, lot E3) : un panneau par joueur dans les bandes du decor, rendu UNE
/// FOIS en image a plat a la taille de l'ecran, le centre transparent. RetroArch l'affiche comme un decor (overlay) : rien
/// n'est pose par-dessus le jeu, donc ni saccade ni question de focus. La meme image servira aux directs et aux replays.
///
/// Les places impaires a gauche, les paires a droite ; deux joueurs par bande au-dela de deux. Le portrait est le
/// personnage choisi dans le jeu, dans la forme de son type ; sans personnage, le pseudo remonte sous « P1 ».
/// </summary>
[SupportedOSPlatform("windows")]
public static class PanneauxEnJeu
{
    /// <summary>
    /// Un joueur : <c>Palier</c> va de 0 a 1 vers la lettre suivante ; <c>PingMs</c>, la latence vers le relais ; ses
    /// victoires sur ce jeu et sa serie en cours, que la plateforme donne avec la cote (null : pas montrees).
    /// </summary>
    public sealed record Joueur(int Place, string Pseudo, string Personnage, string? Portrait, string Lettre, string Cote, double? Palier, int? PingMs,
        int? Victoires = null, int? Serie = null);

    /// <summary>Les libelles des panneaux, dans la langue d'ES.</summary>
    public sealed record MotsDesPanneaux(string Victoires, string Serie)
    {
        public static readonly MotsDesPanneaux ParDefaut = new("WINS", "STREAK");
    }

    private static readonly Color Trophee = Color.FromArgb(255, 210, 60);
    private static readonly Color Flamme = Color.FromArgb(255, 138, 61);

    /// <summary>Les bandes de part et d'autre du jeu, en pixels de l'ecran.</summary>
    public sealed record Bandes(int Gauche, int Droite, int Jeu);

    /// <summary>
    /// Les bandes d'un jeu de <paramref name="formatDuJeu"/> (largeur sur hauteur) affiche sur toute la hauteur de l'ecran, ou
    /// null si elles sont trop etroites pour un panneau (moins d'un dixieme de l'ecran chacune).
    /// </summary>
    public static Bandes? Calculer(int largeur, int hauteur, double formatDuJeu)
    {
        var jeu = (int)Math.Round(hauteur * formatDuJeu);
        var gauche = (largeur - jeu) / 2;
        var droite = largeur - jeu - gauche;
        return largeur <= 0 || hauteur <= 0 || Math.Min(gauche, droite) < largeur * 0.1 ? null : new(gauche, droite, jeu);
    }

    /// <param name="police">Une police imposee par le catalogue a la place de celle du type.</param>
    /// <param name="regardeAGauche">Les personnages du jeu regardent a gauche : le portrait se retourne a gauche, pas a droite.</param>
    public static Bitmap Dessiner(int largeur, int hauteur, Bandes bandes, string type, string? fanart, IReadOnlyList<Joueur> joueurs,
        MotsDesPanneaux? mots = null, string? police = null, bool regardeAGauche = false, string? fichierDuLogo = null)
        => DessinerAvecTheme(NelfePlayThemeViews.Get(VueDuTheme(type)), largeur, hauteur, bandes, type,
            fanart, joueurs, mots, police, regardeAGauche, fichierDuLogo);

    internal static string VueDuTheme(string type) => type == StylesDesEcrans.Coop ? "multiplayer-ingame" : "versus-ingame";

    internal static Bitmap DessinerAvecTheme(NelfePlayViewStyle vue, int largeur, int hauteur, Bandes bandes,
        string type, string? fanart, IReadOnlyList<Joueur> joueurs, MotsDesPanneaux? mots = null,
        string? police = null, bool regardeAGauche = false, string? fichierDuLogo = null)
    {
        mots ??= MotsDesPanneaux.ParDefaut;
        var image = new Bitmap(largeur, hauteur, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.Transparent);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        using var secours = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel);
        var style = StylesDesEcrans.Pour(type);
        if (police is { Length: > 0 })
        {
            style = style with { Police = police };
        }
        using var titre = vue.Font("title", 32, FontStyle.Bold);
        var famille = titre?.FontFamily ?? (vue.Flag("flat", false) ? secours.FontFamily : Famille(style.Police, secours));
        using var fond = Charger(fanart);
        // Le logo de la collection ADVENTURE pour une aventure, celui de MULTIPLAYER s'il manque ou sans collection.
        var cheminDuLogo = Path.Combine(RetroBatPaths.ThemeResourcesRoot, "images", fichierDuLogo ?? "nelfeplay-multiplayer.png");
        if (fichierDuLogo is not null && !File.Exists(cheminDuLogo))
        {
            cheminDuLogo = Path.Combine(RetroBatPaths.ThemeResourcesRoot, "images", "nelfeplay-multiplayer.png");
        }

        using var logo = vue.Flag("flat", false) ? null : Charger(cheminDuLogo);
        foreach (var (gaucheDeLaBande, largeurDeLaBande, cote) in new[] { (0, bandes.Gauche, 1), (largeur - bandes.Droite, bandes.Droite, 0) })
        {
            var ici = joueurs.Where(j => j.Place % 2 == cote).OrderBy(j => j.Place).ToList();
            var bande = new Rectangle(gaucheDeLaBande, 0, largeurDeLaBande, hauteur);
            // Clip the background and its antialiased inner edge as well as the player:
            // even one translucent pixel outside this rail covers the emulator's game.
            var etat = g.Save();
            g.SetClip(bande);
            DessinerLaBande(g, bande, fond, largeur, hauteur, ici, cote == 1, vue);
            var k = hauteur / 1080f;
            g.TranslateTransform(bande.X, 0);
            g.ScaleTransform(k, k);
            var largeurUtile = bande.Width / k;
            var compact = ici.Count > 1;
            var hauteurPlace = compact ? 540f : 1080f;
            var region = vue.Region(cote == 1 ? "leftPlayer" : "rightPlayer");
            for (var i = 0; i < ici.Count && i < 2; i++)
            {
                // Each card is authored inside its own seat. The transparent game viewport and
                // the odd/even rail assignment remain those calculated by RetroBat.
                var slot = new RectangleF(0, i * hauteurPlace, largeurUtile, hauteurPlace);
                var card = region?.Map(slot) ?? slot;
                if (card.Width < Math.Min(80f, slot.Width) || card.Height < 180f) card = slot;
                var echelle = Math.Min(card.Width / slot.Width, card.Height / slot.Height);
                var etatPlace = g.Save();
                if (region is not null) g.IntersectClip(card);
                g.TranslateTransform(card.X, card.Y);
                g.ScaleTransform(echelle, echelle);
                DessinerUnPanneau(g, ici[i], style, famille, secours, i == 0 ? logo : null, mots,
                    card.Width / echelle, 0, card.Height / echelle, cote == 1, compact, regardeAGauche, vue);
                g.Restore(etatPlace);
            }

            g.Restore(etat);
        }

        return image;
    }

    private static Color LisibleSur(Color fond)
        => fond.R * .299 + fond.G * .587 + fond.B * .114 > 145 ? Color.FromArgb(36, 36, 36) : Color.White;

    private static Bitmap? Charger(string? chemin)
    {
        try
        {
            if (chemin is null || !File.Exists(chemin))
            {
                return null;
            }

            using var flux = File.OpenRead(chemin);
            using var lue = System.Drawing.Image.FromStream(flux);
            return new Bitmap(lue);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Le fond d'une bande : le fanart net, opaque en haut puis efface vers le bas, sous un voile de la couleur de la place
    /// (le premier joueur de la bande) et un voile sombre ; un filet de la couleur du joueur borde le jeu.
    /// </summary>
    private static void DessinerLaBande(Graphics g, Rectangle bande, Bitmap? fanart, int largeur, int hauteur, IReadOnlyList<Joueur> ici, bool aGauche, NelfePlayViewStyle vue)
    {
        var couleur = vue.DrawingColor("edge", Hex(StylesDesEcrans.CouleurDeLaPlace(ici.FirstOrDefault()?.Place)));
        var fond = vue.DrawingColor("background", Nuit);
        using (var nuit = new SolidBrush(fond))
        {
            g.FillRectangle(nuit, bande);
        }

        if (fanart is not null)
        {
            var echelle = Math.Max(largeur / (float)fanart.Width, hauteur / (float)fanart.Height);
            var w = fanart.Width * echelle;
            var h = fanart.Height * echelle;
            using var clip = g.Clip;
            g.SetClip(bande);
            g.DrawImage(fanart, (largeur - w) / 2f, (hauteur - h) / 2f, w, h);
            g.Clip = clip;
            // Le fanart s'efface vers le bas : le fond sombre le recouvre progressivement.
            using var efface = new LinearGradientBrush(bande, Color.Transparent, Color.Transparent, LinearGradientMode.Vertical)
            {
                InterpolationColors = new ColorBlend
                {
                    Positions = [0f, 0.34f, 0.6f, 0.84f, 1f],
                    Colors = [Color.FromArgb(0, fond), Color.FromArgb(0, fond), Color.FromArgb(166, fond), Color.FromArgb(255, fond), Color.FromArgb(255, fond)],
                },
            };
            g.FillRectangle(efface, bande);
        }

        // Le voile : la teinte de la place, assombrie, puis un voile sombre (le motif ne lutte pas avec le texte).
        using (var teinte = new SolidBrush(Color.FromArgb(118, couleur.R / 3, couleur.G / 3, couleur.B / 3)))
        using (var voile = new SolidBrush(vue.DrawingColor("veil", Color.FromArgb(82, 10, 6, 24))))
        {
            if (!vue.Flag("flat", false)) g.FillRectangle(teinte, bande);
            g.FillRectangle(voile, bande);
        }

        using (var lueur = new LinearGradientBrush(bande, Color.Transparent, Color.Transparent, LinearGradientMode.Vertical)
        {
            InterpolationColors = new ColorBlend
            {
                Positions = [0f, 0.4f, 1f],
                Colors = [Color.FromArgb(0, couleur), Color.FromArgb(0, couleur), Color.FromArgb(70, couleur)],
            },
        })
        {
            if (!vue.Flag("flat", false)) g.FillRectangle(lueur, bande);
        }

        var k = hauteur / 1080f;
        var filet = Math.Min(bande.Width, Math.Max(2, (int)Math.Round(vue.Number("edgeWidth", 4, 2, 12) * k)));
        using var trait = new SolidBrush(couleur);
        g.FillRectangle(trait, aGauche ? bande.Right - filet : bande.X, 0, filet, hauteur);
    }

    /// <summary>
    /// Un panneau, en pixels d'un ecran de 1080 de haut : le logo, « P1 », le personnage dans sa forme (ou le pseudo
    /// remonte), le pseudo, la lettre de rang et l'ELO, ses victoires et sa serie, et le ping en bas. Compact a deux joueurs
    /// par bande.
    /// </summary>
    private static void DessinerUnPanneau(Graphics g, Joueur j, StyleDEcran style, FontFamily famille, Font secours, Bitmap? logo,
        MotsDesPanneaux mots, float largeur, float haut, float hauteur, bool aGauche, bool compact, bool regardeAGauche, NelfePlayViewStyle vue)
    {
        var plat = vue.Flag("flat", false);
        var poids = plat && famille.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
        RectangleF MesurerTitre(string valeur, float taille)
        {
            if (!plat) return BoiteDuTexte(valeur, famille, taille);
            using var chemin = new GraphicsPath();
            chemin.AddString(valeur, famille, (int)poids, taille, PointF.Empty, Typo);
            return chemin.GetBounds();
        }
        var couleur = vue.DrawingColor("player", Hex(StylesDesEcrans.CouleurDeLaPlace(j.Place)));
        var texte = vue.DrawingColor("text", Color.White);
        var secondaire = vue.DrawingColor("secondary", Color.FromArgb(216, 212, 240));
        var trophee = vue.DrawingColor("wins", Trophee);
        var flamme = vue.DrawingColor("streak", Flamme);
        var marge = 16f;
        var utile = largeur - 2 * marge;
        var milieu = largeur / 2f;
        var y = haut + (compact ? 14 : 20);
        if (logo is not null)
        {
            var w = Math.Min(utile, compact ? 150 : 176);
            var h = w * logo.Height / logo.Width;
            g.DrawImage(logo, milieu - w / 2f, y, w, h);
            y += h + 4;
        }

        var place = "P" + j.Place.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var taillePlace = plat ? (compact ? 40f : 54f) : compact ? 64f : 92f;
        var boitePlace = MesurerTitre(place, taillePlace);
        if (plat)
        {
            var titre = new RectangleF(0, y - 8, largeur, boitePlace.Height + 16);
            using var selecteur = new LinearGradientBrush(titre, vue.DrawingColor("selection", Color.DimGray),
                vue.DrawingColor("selectionEnd", Color.DimGray), LinearGradientMode.Horizontal);
            g.FillRectangle(selecteur, titre);
        }
        TexteEnRelief(g, place, famille, taillePlace, new PointF(milieu - boitePlace.Width / 2f - boitePlace.X, y - boitePlace.Y), couleur, Nuit, plat ? 0 : 6,
            plat ? [] : [(5, 5, Nuit)], style: poids);
        y += boitePlace.Height + (compact ? 12 : 20);

        if (Charger(j.Portrait) is { } portrait)
        {
            using (portrait)
            {
                var echellePortrait = (float)vue.Number("portraitScale", 1, 0.5, 1.25);
                var w = (compact ? 96 : 150) * echellePortrait;
                var h = (compact ? 114 : 178) * echellePortrait;
                var forme = new RectangleF(milieu - w / 2, y, w, h);
                // Le portrait regarde le jeu : retourne du cote ou il tournerait le dos.
                DessinerLePortrait(g, portrait, style.Forme, forme, vue.DrawingColor("edge", couleur), plat, miroir: regardeAGauche ? aGauche : !aGauche);
                y = forme.Bottom + 8;
            }

            if (j.Personnage.Length > 0)
            {
                using var police = vue.Font("body", compact ? 15 : 19) ?? Libelles(compact ? 15 : 19, secours);
                var mot = j.Personnage.ToUpperInvariant();
                var largeurMot = LargeurEspacee(g, mot, police, 3);
                TexteEspace(g, mot, police, vue.DrawingColor("secondary", Color.FromArgb(232, 228, 255)), milieu - largeurMot / 2f, y, 3);
                y += Mesure(g, mot, police).Height + 6;
            }
        }

        var pseudo = j.Pseudo.ToUpperInvariant();
        var taillePseudo = plat ? (compact ? 32f : 46f) : compact ? 40f : (j.Portrait is null ? 70f : 60f);
        var boitePseudo = MesurerTitre(pseudo, taillePseudo);
        if (boitePseudo.Width > utile && boitePseudo.Width > 0)
        {
            taillePseudo *= utile / boitePseudo.Width;
            boitePseudo = MesurerTitre(pseudo, taillePseudo);
        }
        TexteEnRelief(g, pseudo, famille, taillePseudo, new PointF(milieu - boitePseudo.Width / 2f - boitePseudo.X, y - boitePseudo.Y), texte, Nuit, plat ? 0 : 5,
            plat ? [] : [(4, 4, couleur)], style: poids);
        y += boitePseudo.Height + (compact ? 14 : 26);

        if (j.Cote.Length > 0)
        {
            var hauteurLigne = compact ? 30f : 44f;
            var hexagone = new RectangleF(marge, y, hauteurLigne * 1.15f, hauteurLigne);
            if (j.Lettre.Length > 0)
            {
                using var formeHexa = FormesDesEcrans.Hexagone(hexagone);
                using var or = new SolidBrush(vue.DrawingColor("rank", Color.FromArgb(255, 210, 60)));
                g.FillPath(or, formeHexa);
                using var policeLettre = vue.Font("title", hauteurLigne * 0.72f, FontStyle.Bold) ?? Chiffres(hauteurLigne * 0.72f, secours);
                using var nuit = new SolidBrush(vue.DrawingColor("rankText", plat ? LisibleSur(or.Color) : Nuit));
                var taille = Mesure(g, j.Lettre, policeLettre);
                g.DrawString(j.Lettre, policeLettre, nuit, hexagone.X + (hexagone.Width - taille.Width) / 2f, hexagone.Y + (hexagone.Height - taille.Height) / 2f, Typo);
            }

            using (var petite = vue.Font("body", compact ? 13 : 17) ?? Libelles(compact ? 13 : 17, secours))
            using (var grande = vue.Font("title", compact ? 30 : 44, FontStyle.Bold) ?? Chiffres(compact ? 30 : 44, secours))
            using (var blanc = new SolidBrush(texte))
            {
                var x = hexagone.Right + 12;
                if (!compact)
                {
                    TexteEspace(g, "ELO", petite, secondaire, x, y - 4, 2.5f);
                }

                g.DrawString(j.Cote, grande, blanc, x, compact ? y - 2 : y + 8, Typo);
            }

            y += hauteurLigne + (compact ? 8 : 12);
            if (j.Palier is { } palier && !compact)
            {
                var piste = new RectangleF(marge, y, utile, 8);
                using var gris = new SolidBrush(Color.FromArgb(31, 255, 255, 255));
                using var plein = new SolidBrush(vue.DrawingColor("selection", couleur));
                using var formePiste = FormesDesEcrans.Arrondi(piste, 4);
                g.FillPath(gris, formePiste);
                if (palier > 0.02)
                {
                    using var formePleine = FormesDesEcrans.Arrondi(new RectangleF(piste.X, piste.Y, (float)(piste.Width * Math.Clamp(palier, 0, 1)), piste.Height), 4);
                    g.FillPath(plein, formePleine);
                }

                y += piste.Height;
            }
        }

        if (j.Victoires is not null || j.Serie is not null)
        {
            var basUtile = haut + hauteur - (compact ? 44 : 70);
            if (compact)
            {
                // Une ligne, deux moities : le trophee et ses victoires, la flamme et la serie.
                var ligne = new RectangleF(marge, y + 4, utile, 30);
                if (ligne.Bottom <= basUtile)
                {
                    DessinerUnBilan(g, "trophee", trophee, null, j.Victoires, new RectangleF(ligne.X, ligne.Y, ligne.Width / 2 - 6, ligne.Height), secours, false, texte, secondaire, flamme, vue);
                    DessinerUnBilan(g, "flamme", flamme, null, j.Serie, new RectangleF(ligne.X + ligne.Width / 2 + 6, ligne.Y, ligne.Width / 2 - 6, ligne.Height), secours, j.Serie >= 2, texte, secondaire, flamme, vue);
                }
            }
            else
            {
                var ligne = new RectangleF(marge, y + 30, utile, 56);
                foreach (var (icone, couleurIcone, mot, valeur, vive) in new[]
                         {
                             ("trophee", trophee, mots.Victoires, j.Victoires, false),
                             ("flamme", flamme, mots.Serie, j.Serie, j.Serie >= 2),
                         })
                {
                    if (ligne.Bottom > basUtile)
                    {
                        break;
                    }

                    using (var filet = new SolidBrush(Color.FromArgb(31, 255, 255, 255)))
                    {
                        g.FillRectangle(filet, ligne.X, ligne.Y, ligne.Width, 1.5f);
                    }

                    DessinerUnBilan(g, icone, couleurIcone, mot, valeur, new RectangleF(ligne.X, ligne.Y + 4, ligne.Width, ligne.Height - 4), secours, vive, texte, secondaire, flamme, vue);
                    ligne.Y += ligne.Height + 4;
                }
            }
        }

        if (j.PingMs is { } ping && ping > 0)
        {
            DessinerLePing(g, ping, secours, milieu, haut + hauteur - (compact ? 22 : 30), compact, vue);
        }
    }

    private static readonly System.Globalization.NumberFormatInfo Groupes = new() { NumberGroupSeparator = " ", NumberGroupSizes = [3] };

    /// <summary>
    /// Une ligne de bilan : l'icone en pixels, le libelle (absent en compact) et la valeur. <paramref name="vive"/> : une
    /// serie qui compte, en couleur de flamme.
    /// </summary>
    private static void DessinerUnBilan(Graphics g, string icone, Color couleurIcone, string? mot, int? valeur, RectangleF zone, Font secours, bool vive, Color texteNormal, Color secondaire, Color flamme, NelfePlayViewStyle vue)
    {
        var cote = Math.Min(zone.Height, mot is null ? 24f : 30f);
        var boite = new RectangleF(zone.X, zone.Y + (zone.Height - cote) / 2f, cote * IconesPixel.Rapport(icone), cote);
        IconesPixel.Dessiner(g, icone, boite, icone == "flamme" && !vive ? Alpha(couleurIcone, 0.55) : couleurIcone);
        var texte = valeur is { } v ? v.ToString("#,0", Groupes) : "-";
        using var police = vue.Font("title", mot is null ? 26 : 38, FontStyle.Bold) ?? Chiffres(mot is null ? 26 : 38, secours);
        using var encre = new SolidBrush(vive ? flamme : texteNormal);
        var taille = Mesure(g, texte, police);
        if (mot is null)
        {
            g.DrawString(texte, police, encre, boite.Right + 8, zone.Y + (zone.Height - taille.Height) / 2f, Typo);
            return;
        }

        var droite = zone.Right - taille.Width;
        g.DrawString(texte, police, encre, droite, zone.Y + (zone.Height - taille.Height) / 2f, Typo);
        using var petite = vue.Font("body", 16) ?? Libelles(16, secours);
        var libelle = mot.ToUpperInvariant();
        var place = droite - 10 - (boite.Right + 10);
        var espacement = LargeurEspacee(g, libelle, petite, 2.5f) <= place ? 2.5f : 0f;
        TexteEspace(g, libelle, petite, secondaire, boite.Right + 10, zone.Y + (zone.Height - Mesure(g, libelle, petite).Height) / 2f, espacement);
    }

    /// <summary>Le portrait du personnage choisi dans la forme du type, agrandi sans lissage, avec son ombre.</summary>
    private static void DessinerLePortrait(Graphics g, Bitmap portrait, FormeDuPortrait forme, RectangleF zone, Color couleur, bool plat, bool miroir)
    {
        GraphicsPath Cadre(RectangleF rect)
        {
            if (!plat) return FormesDesEcrans.Portrait(forme, rect, miroir);
            var cadrePlat = new GraphicsPath();
            cadrePlat.AddRectangle(rect);
            return cadrePlat;
        }
        using (var ombre = Cadre(new RectangleF(zone.X + 5, zone.Y + 7, zone.Width, zone.Height)))
        using (var noir = new SolidBrush(Color.FromArgb(140, 0, 0, 0)))
        {
            if (!plat) g.FillPath(noir, ombre);
        }

        using (var cadre = Cadre(zone))
        using (var pinceau = new SolidBrush(couleur))
        {
            g.FillPath(pinceau, cadre);
        }

        var dedans = RectangleF.Inflate(zone, -5, -5);
        using var chemin = Cadre(dedans);
        using var clip = g.Clip;
        var interpolation = g.InterpolationMode;
        var decalage = g.PixelOffsetMode;
        g.SetClip(chemin, CombineMode.Intersect);
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var echelle = Math.Max(dedans.Width / portrait.Width, dedans.Height / portrait.Height);
        var w = portrait.Width * echelle;
        var h = portrait.Height * echelle;
        g.DrawImage(portrait, dedans.X + (dedans.Width - w) / 2f, dedans.Y + (dedans.Height - h) / 2f, w, h);
        g.Clip = clip;
        g.InterpolationMode = interpolation;
        g.PixelOffsetMode = decalage;
    }

    /// <summary>La couleur d'etat de la latence : vert, orange, rouge. Jamais une couleur de place.</summary>
    public static Color CouleurDuPing(int ms) => ms <= 50 ? Color.FromArgb(57, 229, 140) : ms <= 100 ? Color.FromArgb(255, 176, 46) : Color.FromArgb(255, 79, 100);

    /// <summary>Le nombre de barres pleines (sur quatre) d'une latence.</summary>
    public static int BarresDuPing(int ms) => ms < 40 ? 4 : ms < 80 ? 3 : ms < 150 ? 2 : 1;

    private static void DessinerLePing(Graphics g, int ms, Font secours, float milieu, float bas, bool compact, NelfePlayViewStyle vue)
    {
        var couleur = vue.DrawingColor("ping", CouleurDuPing(ms));
        var barres = BarresDuPing(ms);
        using var police = vue.Font("body", compact ? 17 : 22) ?? Libelles(compact ? 17 : 22, secours);
        var texte = ms.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms";
        var taille = Mesure(g, texte, police);
        var largeurBarres = 4 * 5 + 3 * 3;
        var x = milieu - (largeurBarres + 10 + taille.Width) / 2f;
        for (var i = 0; i < 4; i++)
        {
            var h = 8 + i * 5;
            using var pinceau = new SolidBrush(i < barres ? couleur : Color.FromArgb(64, 255, 255, 255));
            g.FillRectangle(pinceau, x + i * 8, bas - h, 5, h);
        }

        using var encre = new SolidBrush(couleur);
        g.DrawString(texte, police, encre, x + largeurBarres + 10, bas - taille.Height + 2, Typo);
    }
}

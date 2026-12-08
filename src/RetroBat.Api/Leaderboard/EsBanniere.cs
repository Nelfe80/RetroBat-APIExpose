using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Leaderboard;

/// <summary>
/// LE BANDEAU DU HAUT, AUX COULEURS D'EMULATIONSTATION (demande user 2026-09-26).
///
/// L'annonce au lancement (« Partie certifiable »), les consignes de challenge et les messages du
/// replay s'affichaient dans une petite fenetre noire en police systeme : une piece rapportee sur
/// l'ecran d'un jeu lance depuis ES. Le panneau de classement, lui, se lit comme un menu d'ES,
/// parce qu'il en prend la charte dans le theme actif (<see cref="EsMenuStyle"/>). Le bandeau
/// prend la meme :
///   - le fond du panneau : degrade vertical de la couleur des menus (menubg), assombrie aux bords ;
///   - l'en-tete : le logo NelfePlay et la marque (« SCORING ») en police et couleur des en-tetes
///     de section (menugroup), sous un filet d'un pixel (menugrid) ;
///   - le titre en majuscules, police de titre (menutitle), sur la barre de SELECTION d'ES
///     (son degrade, son texte choisi) : ce qu'on doit lire d'un coup d'oeil ;
///   - le detail en petite police des menus (menutextsmall), sur deux lignes au plus.
/// Les tailles sont des fractions de la hauteur d'ecran, comme dans ES. La fenetre est topmost et
/// ne prend jamais le focus : elle ne sort pas le jeu du premier plan.
/// </summary>
internal sealed class EsBanniereForm : Form
{
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private readonly PrivateFontCollection _polices = new();
    private readonly Dictionary<string, FontFamily> _familles = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Windows.Forms.Timer _masquer = new();
    private readonly System.Windows.Forms.Timer _fondu = new() { Interval = 25 };
    private EsMenuStyle _style = new();
    private EsGlyphCache? _glyphes;
    private string _marque = "";
    private string _titre = "";
    private string _detail = "";
    private bool _alerte;
    private readonly OverlayThemeArt _art = new();
    private float _hauteurEcran = 1080f;
    private int _pas;
    private double _opacity = 0.96;
    private Color _alertStart = OrangeDebut, _alertEnd = OrangeFin, _alertTitle = Color.White;
    private int _lignesTitre = 1;

    public EsBanniereForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        _masquer.Tick += (_, _) => Masquer();
        _fondu.Tick += (_, _) =>
        {
            _pas++;
            Opacity = Math.Min(_opacity, 0.12 + _pas * 0.08);
            if (_pas >= 12) _fondu.Stop();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExTopmost | WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        var arrondi = 2;   // DWMWCP_ROUND : les boites de dialogue d'ES ont des coins adoucis
        _ = DwmSetWindowAttribute(Handle, 33, ref arrondi, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Montre le bandeau en haut de l'ecran, centre, pour la duree donnee. <paramref name="zone"/> : le trou du decor du
    /// PlayerDeck (ecran principal) ; le bandeau s'y tient, centre en haut du jeu, sans deborder sur les rails (08/11).
    /// </summary>
    public void Presenter(string marque, string titre, string detail, int? dureeMs, bool alerte = false, Rectangle? zone = null, NelfePlayViewStyle? appearance = null)
    {
        _alerte = alerte;
        var view = appearance ?? NelfePlayThemeViews.Get(alerte ? "ingame-warning" : "live-contest");
        _art.Select(view);
        _alertStart = view.DrawingColor("warningStart", OrangeDebut);
        _alertEnd = view.DrawingColor("warningEnd", OrangeFin);
        _alertTitle = view.DrawingColor("warningTitle", Color.White);
        var menu = EsMenuStyle.Lire();
        _style = menu with
        {
            TitleFontPath = view.AssetPath("fonts", "title") ?? menu.TitleFontPath,
            GroupFontPath = view.AssetPath("fonts", "title") ?? menu.GroupFontPath,
            TextFontPath = view.AssetPath("fonts", "body") ?? menu.TextFontPath,
            SmallFontPath = view.AssetPath("fonts", "body") ?? menu.SmallFontPath,
            BackgroundColor = view.Color("bannerBackground", menu.BackgroundColor),
            GroupColor = view.Color("bannerBrand", menu.GroupColor),
            SelectedTextColor = view.Color("bannerTitle", menu.SelectedTextColor),
            TextColor = view.Color("bannerSecondary", menu.TextColor),
            SelectorColor = view.Color("bannerHighlight", menu.SelectorColor),
            SelectorColorEnd = view.Color("bannerHighlightEnd", menu.SelectorColorEnd)
        };
        _opacity = view.Number("bannerOpacity", 0.96, 0.35, 1);
        ChargerLesPolices(_style);
        if (_glyphes is null && _art.ImageFor("brand") is null)
        {
            _glyphes = new EsGlyphCache(_style);
            _glyphes.Pret += () => { if (IsHandleCreated) BeginInvoke(Invalidate); };
        }
        _marque = (alerte && view.Flag("warningMark", false) ? "!  " : "") + marque.ToUpperInvariant();
        _titre = titre.ToUpperInvariant();   // ES met ses entrees de menu en majuscules
        _detail = detail;

        var principal = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        _hauteurEcran = principal.Height;
        var ecran = zone is { Width: > 0, Height: > 0 } z ? new Rectangle(principal.Left + z.X, principal.Top + z.Y, z.Width, z.Height) : principal;
        var largeur = Largeur(principal.Width, zone?.Width);
        // LE TITRE SUR DEUX LIGNES QUAND IL NE TIENT PAS (Neogeoff, 30/11 : « TENTATIVE ANNULEE : PAUSE. HOTKEY + GAUCHE : REL... »,
        // un titre d'une ligne ellipse a la largeur du bandeau) : le sens du message reste entier.
        _lignesTitre = 1;
        using (var policeDuTitre = Police(_style.TitleFontPath, TailleTitre(), FontStyle.Bold))
        using (var mesureTitre = CreateGraphics())
        using (var format = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap })
        {
            _lignesTitre = LignesDuTitre(mesureTitre.MeasureString(_titre, policeDuTitre, 100000, format).Width, largeur - Marge * 2);
        }
        var (hGroupe, hTitre, tPetit) = (Taille(_style.GroupFontSize) * 1.9f, HauteurDuTitre(TailleTitre(), _lignesTitre), Taille(_style.SmallFontSize));
        var lignesDetail = 0;
        if (_detail.Length > 0)
        {
            using var police = Police(_style.SmallFontPath.Length > 0 ? _style.SmallFontPath : _style.TextFontPath, tPetit, FontStyle.Regular);
            using var mesure = CreateGraphics();
            var taille = mesure.MeasureString(_detail, police, (int) (largeur - Marge * 2));
            lignesDetail = Math.Clamp((int) Math.Ceiling(taille.Height / (police.GetHeight(mesure) * 0.98f)), 1, 2);
        }
        var hauteur = (int) (hGroupe + hTitre + (lignesDetail == 0 ? Marge * 0.6f : lignesDetail * tPetit * 1.45f + Marge));
        Size = new Size(largeur, hauteur);
        var fallback = new Point(ecran.Left + (ecran.Width - largeur) / 2, ecran.Top + (int) (_hauteurEcran * 0.02f));
        Location = LiveContestOverlayService.PlaceWindow(view, "banner", ecran, Size, fallback);

        Invalidate();
        _pas = 0;
        Opacity = 0.12;
        _fondu.Stop();
        _fondu.Start();
        if (!Visible) Show();
        _masquer.Stop();
        if (dureeMs is > 0)
        {
            _masquer.Interval = dureeMs.Value;
            _masquer.Start();
        }
    }

    /// <summary>La largeur du bandeau : 46 % de l'ecran (560 a 1100 px), sans depasser le trou du decor du Deck. Pur.</summary>
    internal static int Largeur(int largeurEcran, int? largeurDuTrou)
    {
        var largeur = (int) Math.Clamp(largeurEcran * 0.46f, 560f, 1100f);
        return largeurDuTrou is int t && t > 0 ? Math.Min(largeur, (int) (t * 0.94f)) : largeur;
    }

    /// <summary>Le titre tient-il sur une ligne de <paramref name="disponible"/> pixels ? Sinon deux lignes (jamais plus : le reste s'ellipse). Pur.</summary>
    internal static int LignesDuTitre(float largeurDuTexte, float disponible)
        => disponible <= 0 || largeurDuTexte <= disponible ? 1 : 2;

    /// <summary>La hauteur de la barre du titre : une ligne et demie de la police, puis 1,05 ligne par ligne de plus. Pur.</summary>
    internal static float HauteurDuTitre(float tailleDuTitre, int lignes)
        => tailleDuTitre * (1.5f + (Math.Max(1, lignes) - 1) * 1.05f);

    public void Masquer()
    {
        _masquer.Stop();
        _fondu.Stop();
        if (Visible) Hide();
    }

    private float Marge => Math.Max(12f, _hauteurEcran * 0.018f);

    private float Taille(double fraction) => (float) Math.Max(10, fraction * _hauteurEcran);

    /// <summary>Le titre, un cran sous la police de titre d'ES : il annonce, il ne crie pas (demande user).</summary>
    private float TailleTitre() => Taille(_style.TitleFontSize) * 0.78f;

    // L'ALERTE EN ORANGE (demande user 2026-09-26) : une partie qui ne sera pas classee ne doit
    // pas se lire avec la couleur d'une selection ordinaire.
    private static readonly Color OrangeDebut = Color.FromArgb(230, 126, 34);
    private static readonly Color OrangeFin = Color.FromArgb(140, 62, 0);

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var s = _style;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAlias;   // FreeType chez ES : niveaux de gris
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;

        // Le fond du panneau de classement : la couleur des menus au centre, assombrie aux bords.
        var (r, v, b, _) = EsMenuStyle.Couleur(s.BackgroundColor);
        Color Teintee(double f) => Color.FromArgb(255, Math.Clamp((int) (r * f), 0, 255), Math.Clamp((int) (v * f), 0, 255), Math.Clamp((int) (b * f), 0, 255));
        var zone = new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height));
        if (!_art.DrawFrame(g, zone, Teintee(1.0)))
        using (var fond = new LinearGradientBrush(zone, Teintee(0.35), Teintee(0.35), LinearGradientMode.Vertical))
        {
            fond.InterpolationColors = new ColorBlend { Colors = new[] { Teintee(0.35), Teintee(1.0), Teintee(0.35) }, Positions = new[] { 0f, 0.5f, 1f } };
            g.FillRectangle(fond, zone);
        }

        var marge = Marge;
        var tGroupe = Taille(s.GroupFontSize);
        var hGroupe = tGroupe * 1.9f;

        // L'en-tete : le logo, puis la marque en police et couleur des en-tetes de section.
        var x = marge;
        var tailleLogo = (int)(tGroupe * 1.35f);
        var logo = _art.ImageFor("brand") ?? _glyphes?.Glyphe("nelfeplay", tailleLogo);
        if (logo is not null)
        {
            var largeur = tailleLogo * logo.Width / (float)logo.Height;
            g.DrawImage(logo, x, (hGroupe - tailleLogo) / 2f, largeur, tailleLogo);
            x += largeur + tGroupe * 0.5f;
        }
        using (var policeGroupe = Police(s.GroupFontPath, tGroupe, FontStyle.Bold))
        using (var encre = new SolidBrush(Teinte(s.GroupColor)))
        using (var milieu = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center })
        {
            g.DrawString(_marque, policeGroupe, encre, new RectangleF(x, 0, Width - x - marge, hGroupe), milieu);
        }
        using (var filet = new SolidBrush(Teinte(s.GridSeparatorColor)))
        {
            g.FillRectangle(filet, 0, hGroupe - 1, Width, 1);
        }

        // Le titre sur la barre de selection d'ES : ce qu'on lit d'un coup d'oeil.
        var tTitre = TailleTitre();
        var hTitre = HauteurDuTitre(tTitre, _lignesTitre);
        var bande = new RectangleF(0, hGroupe, Width, hTitre);
        using (var selection = new LinearGradientBrush(new RectangleF(0, hGroupe, Width + 1, hTitre),
                   _alerte ? _alertStart : Teinte(s.SelectorColor), _alerte ? _alertEnd : Teinte(s.SelectorColorEnd), LinearGradientMode.Horizontal))
        {
            g.FillRectangle(selection, bande);
        }
        using (var policeTitre = Police(s.TitleFontPath, tTitre, FontStyle.Bold))
        using (var encre = new SolidBrush(_alerte ? _alertTitle : Teinte(s.SelectedTextColor)))
        using (var centre = new StringFormat(StringFormat.GenericTypographic)
        { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = _lignesTitre > 1 ? StringTrimming.EllipsisWord : StringTrimming.EllipsisCharacter,
          FormatFlags = _lignesTitre > 1 ? StringFormatFlags.LineLimit : StringFormatFlags.NoWrap })
        {
            g.DrawString(_titre, policeTitre, encre, new RectangleF(marge, bande.Top, Width - marge * 2, hTitre), centre);
        }

        // Le detail, en petite police des menus.
        if (_detail.Length > 0)
        {
            var tPetit = Taille(s.SmallFontSize);
            using var policePetite = Police(s.SmallFontPath.Length > 0 ? s.SmallFontPath : s.TextFontPath, tPetit, FontStyle.Regular);
            using var encre = new SolidBrush(Teinte(s.TextColor));
            using var centre = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisWord };
            var haut = bande.Bottom + marge * 0.35f;
            g.DrawString(_detail, policePetite, encre, new RectangleF(marge, haut, Width - marge * 2, Height - haut - marge * 0.35f), centre);
        }
    }

    private static Color Teinte(string hex)
    {
        var (r, g, b, a) = EsMenuStyle.Couleur(hex);
        return Color.FromArgb(a, r, g, b);
    }

    /// <summary>Les polices du theme, chargees une fois ; sans elles, la police systeme.</summary>
    private void ChargerLesPolices(EsMenuStyle style)
    {
        foreach (var chemin in new[] { style.TitleFontPath, style.TextFontPath, style.GroupFontPath, style.SmallFontPath })
        {
            if (chemin.Length == 0 || _familles.ContainsKey(chemin) || !File.Exists(chemin)) continue;
            try
            {
                var avant = _polices.Families.Length;
                _polices.AddFontFile(chemin);
                var famille = _polices.Families.Skip(avant).FirstOrDefault() ?? _polices.Families.LastOrDefault();
                if (famille is not null) _familles[chemin] = famille;
            }
            catch (Exception)
            {
                // Une police illisible : la police systeme prend le relais.
            }
        }
    }

    private Font Police(string chemin, float taille, FontStyle variante)
    {
        if (chemin.Length > 0 && _familles.TryGetValue(chemin, out var famille))
        {
            foreach (var essai in new[] { variante, FontStyle.Regular, FontStyle.Bold })
            {
                if (famille.IsStyleAvailable(essai)) return new Font(famille, taille, essai, GraphicsUnit.Pixel);
            }
        }
        return new Font("Segoe UI", taille, variante, GraphicsUnit.Pixel);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _art.Dispose();
            _masquer.Dispose();
            _fondu.Dispose();
            _glyphes?.Dispose();
            _polices.Dispose();
        }
        base.Dispose(disposing);
    }
}

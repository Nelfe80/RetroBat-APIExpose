using System.Drawing;
using System.Windows.Forms;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// Petite fenetre Live Contest en surimpression du jeu (coin bas-droit) :
/// decompte avant le depart, GO, bravo final... Pilotee en local par le
/// client de jeu (POST /api/v1/overlay/livecontest). La fenetre est topmost,
/// sans bordure et NE PREND JAMAIS le focus (WS_EX_NOACTIVATE) pour ne pas
/// sortir RetroArch du premier plan.
/// </summary>
public sealed class LiveContestOverlayService : IDisposable
{
    private readonly object _gate = new();
    private OverlayForm? _form;
    // Le bandeau du haut, dessine aux couleurs des menus d'ES (voir EsBanniereForm).
    private RetroBat.Api.Leaderboard.EsBanniereForm? _banniere;
    private Thread? _uiThread;
    private DateTime _echecA = DateTime.MinValue;
    private ManualResetEventSlim? _creation;

    /// <summary>
    /// Une icone embarquee dans l'exe (voir RetroBat.Api.csproj), ou null. Lue dans media/ jusqu'a
    /// la 1.9.43, elle n'existait que sur la borne qui fabrique la release : ce dossier ne part ni
    /// dans la mise a jour ni dans l'installeur.
    /// </summary>
    internal static Image? IconeEmbarquee(string nom)
    {
        try
        {
            using var flux = typeof(LiveContestOverlayService).Assembly.GetManifestResourceStream("RetroBat.Api." + nom);
            if (flux is null) return null;
            // Une copie : l'image lue d'un flux a besoin de lui tant qu'elle vit.
            using var lue = Image.FromStream(flux);
            return new Bitmap(lue);
        }
        catch (Exception) { return null; }
    }

    public void Show(string? title, string text, string? sub, int? durationMs)
    {
        Poster(form => form.Present(
            string.IsNullOrWhiteSpace(title) ? "LIVE CONTEST" : title!,
            text, sub ?? "", durationMs, center: false));
    }

    /// <summary>
    /// Scene CENTRALE (« Tiens-toi prêt ! », decompte 5..1, GO!) : grande
    /// fenetre au centre de l'ecran, gros chiffres, fondu a chaque message.
    /// </summary>
    public void ShowCenter(string text, string? sub, int? durationMs)
    {
        Poster(form => form.Present(
            "LIVE CONTEST", text, sub ?? "", durationMs, center: true));
    }

    /// <summary>Ce qui se tait quand le PlayerDeck est pose (demande du user du 08/11) ; pose par Program.cs.</summary>
    public RetroBat.Api.Deck.DeckSilence? Silence { get; set; }

    /// <summary>
    /// Ou va un bandeau du haut quand le Deck est pose : au Deck (plaque de ses rails) s'il a un texte anglais, sinon confine
    /// au trou du decor (un message traduit par la plateforme ne se reecrit pas), sinon comme avant. Pur.
    /// </summary>
    internal enum RouteDuBandeau { CommeAvant, AuDeck, DansLeJeu }

    /// <summary>Chaque bandeau du scoring (prevol, continue...), pour les ecrans du World Scoring (P-D7).</summary>
    public static event Action<RetroBat.Api.Deck.DeckNotice>? AnnonceDuScoring;

    /// <summary>L'ecran de depart du World Scoring tient l'ecran : il dit deja la certification.</summary>
    public static Func<bool>? PageDuScoringDevant { get; set; }

    /// <summary>La certification d'une partie, deja dite par l'ecran de depart qui tient l'ecran : ni bandeau ni plaque du Deck. Pur.</summary>
    internal static bool TaireLaBonneNouvelle(string? kind, bool pageDuScoringDevant)
        => pageDuScoringDevant && kind is "scoring_certifiable" or "scoring_offline_certifiable";

    internal static RouteDuBandeau Router(bool auDeck, bool deckVisible, bool aUnTexteAnglais)
        => auDeck && aUnTexteAnglais ? RouteDuBandeau.AuDeck
            : deckVisible ? RouteDuBandeau.DansLeJeu
            : RouteDuBandeau.CommeAvant;

    /// <summary>Bandeau HAUT d'écran (challenge de salle) : « Appuyez sur
    /// START… », « Ne touchez plus à rien ! » - centré en haut du jeu. <paramref name="auDeck"/> : le meme message, court et
    /// en anglais, pour la plaque du PlayerDeck quand il est pose (rien ne passe alors devant ses rails).</summary>
    public void ShowTop(string? title, string text, string? sub, int? durationMs, bool alerte = false, RetroBat.Api.Deck.DeckNotice? auDeck = null)
    {
        var silence = Silence;
        var route = silence is null ? RouteDuBandeau.CommeAvant : Router(silence.AuDeck, silence.DeckVisible, auDeck is not null);
        if (auDeck is { Source: "scoring" } annonce)
        {
            // LES ECRANS DU WORLD SCORING (P-D7) : l'ecran de depart dit la certification ; il apprend chaque bandeau du scoring.
            try { AnnonceDuScoring?.Invoke(annonce); }
            catch (Exception) { /* un ecran ne fait jamais tomber le scoring */ }

            // La bonne nouvelle (CERTIFIABLE) est deja sur l'ecran de depart : pas de bandeau par-dessus. Une partie non
            // certifiable garde son bandeau, qui en dit la raison. (brief 13/11, ECR-02) Le Deck aussi : sa plaque
            // « CERTIFIABLE FOR THE LEADERBOARD » arrivait pendant la page, ou juste apres elle, la meme annonce deux fois.
            if (TaireLaBonneNouvelle(annonce.Kind, PageDuScoringDevant?.Invoke() == true)) return;
        }

        if (route == RouteDuBandeau.AuDeck && silence!.Dire(auDeck, true)) return;
        var zone = route == RouteDuBandeau.DansLeJeu && silence!.ZoneDuJeu is { } t ? new Rectangle(t.X, t.Y, t.Width, t.Height) : (Rectangle?)null;
        Poster(form =>
        {
            var marque = string.IsNullOrWhiteSpace(title) ? "CHALLENGE" : title!;
            if (_banniere is { IsDisposed: false } banniere)
            {
                banniere.Presenter(marque, text, sub ?? "", durationMs, alerte, zone);
            }
            else
            {
                form.PresentTop(marque, text, sub ?? "", durationMs, alerte);   // repli : l'ancien bandeau
            }
        });
    }

    public void Hide()
    {
        OverlayForm? form;
        lock (_gate) form = _form;
        if (form is { IsHandleCreated: true, IsDisposed: false })
        {
            Envoyer(form, f =>
            {
                f.Conceal();
                _banniere?.Masquer();
            });
        }
    }

    /// <summary>
    /// UN BANDEAU QUI NE PEUT PAS S'AFFICHER SE TAIT (2026-09-29). Ce service etait celui qui
    /// tombait chez un joueur dont l'API avait epuise ses objets fenetre : la fenetre n'etait pas
    /// creee, et l'appel suivant l'utilisait quand meme. Desormais une fenetre sans handle n'est
    /// jamais utilisee, et l'envoi vers elle ne peut pas lever chez l'appelant (le reporter du
    /// scoring, qui n'a pas a mourir parce qu'un bandeau manque).
    /// </summary>
    private void Poster(Action<OverlayForm> action)
    {
        var form = FormPrete();
        if (form is not null)
        {
            Envoyer(form, action);
        }
    }

    private static void Envoyer(OverlayForm form, Action<OverlayForm> action)
    {
        try
        {
            form.BeginInvoke(() => action(form));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
            OverlayUiGuard.Signaler("LiveContestOverlayService, envoi", ex);
        }
    }

    /// <summary>
    /// La fenetre, prete (handle cree) ; null si elle ne peut pas l'etre. Apres un echec, on ne
    /// retente qu'au bout de 30 s : quand le quota d'objets fenetre est plein, chaque essai en
    /// consommerait encore, pour rien.
    /// </summary>
    private OverlayForm? FormPrete()
    {
        ManualResetEventSlim attente;
        lock (_gate)
        {
            if (_form is { IsDisposed: false, IsHandleCreated: true } prete)
            {
                return prete;
            }

            // Une creation deja en cours : on l'attend avec elle, jamais une seconde fenetre.
            if (_creation is null)
            {
                if (DateTime.UtcNow - _echecA < TimeSpan.FromSeconds(30))
                {
                    return null;
                }

                _form = null;
                _creation = Creer();
            }

            attente = _creation;
        }

        // Hors du verrou : le fil le prend pour publier la fenetre.
        attente.Wait(TimeSpan.FromSeconds(5));
        lock (_gate)
        {
            if (ReferenceEquals(_creation, attente))
            {
                _creation = null;
            }

            if (_form is { IsDisposed: false, IsHandleCreated: true } creee)
            {
                return creee;
            }

            _echecA = DateTime.UtcNow;
            return null;
        }
    }

    /// <summary>Le fil de la fenetre ; appele sous le verrou.</summary>
    private ManualResetEventSlim Creer()
    {
        // Pas de « using » : si la creation traine au-dela de l'attente, le fil signalera plus
        // tard sur un objet encore vivant.
        var ready = new ManualResetEventSlim();
        _uiThread = new Thread(() => OverlayUiGuard.Run("LiveContestOverlayService", ready, () =>
        {
            var form = new OverlayForm();
            // cree le handle sans afficher la fenetre
            _ = form.Handle;
            try
            {
                _banniere = new RetroBat.Api.Leaderboard.EsBanniereForm();
                _ = _banniere.Handle;
            }
            catch (Exception)
            {
                _banniere = null;   // sans charte lisible, l'ancien bandeau prend le relais
            }
            lock (_gate) _form = form;
            ready.Set();
            Application.Run();
        }))
        {
            IsBackground = true,
            Name = "livecontest-overlay"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        return ready;
    }

    public void Dispose()
    {
        OverlayForm? form;
        lock (_gate) form = _form;
        if (form is { IsHandleCreated: true, IsDisposed: false })
        {
            Envoyer(form, f => { f.Close(); Application.ExitThread(); });
        }
    }

    // Each region is relative to its own display (or the PlayerDeck game viewport).
    // Keep the measured content size, especially for countdown digits and wrapped instructions.
    internal static Point PlaceWindow(NelfePlayViewStyle style, string role, Rectangle area, Size size, Point fallback)
    {
        if (style.Region(role) is not { } region) return fallback;
        var target = Rectangle.Round(region.Map(area));
        var x = role == "corner" ? target.Right - size.Width : target.Left + (target.Width - size.Width) / 2;
        var y = role switch
        {
            "corner" => target.Bottom - size.Height,
            "center" => target.Top + (target.Height - size.Height) / 2,
            _ => target.Top
        };
        return new Point(size.Width > area.Width ? fallback.X : Math.Clamp(x, area.Left, area.Right - size.Width),
            size.Height > area.Height ? fallback.Y : Math.Clamp(y, area.Top, area.Bottom - size.Height));
    }

    private sealed class OverlayForm : Form
    {
        private const int WsExTopmost = 0x00000008;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;

        private readonly Label _brand;
        private readonly Label _text;
        private readonly Label _sub;
        private readonly PictureBox _bigIcon;
        private readonly System.Windows.Forms.Timer _hideTimer;
        private readonly System.Windows.Forms.Timer _fadeTimer;
        private readonly OverlayThemeArt _art = new();
        private readonly PictureBox _smallIcon;
        private readonly Image? _builtinSmall, _builtinBig;
        private Font DigitFont(int step) => _art.LabelFont("title", 72f + Math.Clamp(step, 0, 12) * 10f, FontStyle.Bold);
        private int _animStep;
        private bool _animGrow;
        private double _targetOpacity = 1;

        public OverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            Padding = new Padding(1);
            Size = new Size(380, 104);



            _builtinSmall = IconeEmbarquee("livecontest-icon.png");
            _builtinBig = IconeEmbarquee("livecontest-icon-big.png");
            _smallIcon = new PictureBox
            {
                Image = _builtinSmall, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(20, 20),
                Location = new Point(14, 10), BackColor = Color.Transparent
            };
            Controls.Add(_smallIcon);

            _brand = new Label
            {
                Text = "LIVE CONTEST",
                ForeColor = Color.FromArgb(139, 92, 246),  // violet RetroCreator
                Font = _art.LabelFont("title", 8.5f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(_builtinSmall is null ? 14 : 40, 12),
                BackColor = Color.Transparent
            };

            _text = new Label
            {
                ForeColor = Color.White,
                Font = _art.LabelFont("title", 15f, FontStyle.Bold),
                AutoSize = false,
                Size = new Size(352, 34),
                Location = new Point(14, 34),
                BackColor = Color.Transparent
            };

            _sub = new Label
            {
                ForeColor = Color.FromArgb(138, 138, 165),
                Font = _art.LabelFont("body", 9f),
                AutoSize = false,
                Size = new Size(352, 20),
                Location = new Point(14, 70),
                BackColor = Color.Transparent
            };

            _bigIcon = new PictureBox
            {
                Image = _builtinBig, SizeMode = PictureBoxSizeMode.Zoom, Size = new Size(96, 96),
                Visible = false, BackColor = Color.Transparent
            };
            Controls.Add(_bigIcon);

            Controls.Add(_brand);
            Controls.Add(_text);
            Controls.Add(_sub);


            _hideTimer = new System.Windows.Forms.Timer();
            _hideTimer.Tick += (_, _) => Conceal();

            // chiffres : grossissement + fade-in puis fade-out avant le suivant ;
            // phrases : simple fade-in
            _fadeTimer = new System.Windows.Forms.Timer { Interval = 25 };
            _fadeTimer.Tick += (_, _) =>
            {
                _animStep++;
                if (_animStep <= 12)
                {
                    Opacity = Math.Min(_targetOpacity, 0.15 + _animStep * _targetOpacity * 0.08);
                    if (_animGrow)
                    {
                        _text.Font = DigitFont(_animStep);
                    }

                    if (_animStep == 12 && !_animGrow)
                    {
                        Opacity = _targetOpacity;
                        _fadeTimer.Stop();
                    }
                }
                else if (_animGrow && _animStep >= 27)
                {
                    // fade-out : le chiffre s'efface avant le suivant
                    Opacity = Math.Max(0.05, _targetOpacity - (_animStep - 27) * 0.09);
                    if (_animStep >= 38)
                    {
                        _fadeTimer.Stop();
                    }
                }
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // coins arrondis (Windows 11)
            var preference = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int));
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(
            IntPtr hwnd, int attribute, ref int value, int size);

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

        private NelfePlayViewStyle ApplyTheme(bool warning = false)
        {
            var style = NelfePlayThemeViews.Get(warning ? "ingame-warning" : "live-contest");
            _art.Select(style);
            var image = _art.ImageFor("brand");
            _smallIcon.Image = image ?? _builtinSmall;
            _bigIcon.Image = image ?? _builtinBig;
            _smallIcon.Visible = _smallIcon.Image is not null;
            _brand.UseCompatibleTextRendering = _sub.UseCompatibleTextRendering = _text.UseCompatibleTextRendering = true;
            _brand.Font = _art.LabelFont("title", 8.5f, FontStyle.Bold);
            BackColor = Color.FromArgb(255, style.DrawingColor("background", Color.Black));
            _brand.ForeColor = style.DrawingColor("brand", Color.FromArgb(139, 92, 246));
            _text.ForeColor = style.DrawingColor("text", Color.White);
            _sub.ForeColor = style.DrawingColor("secondary", Color.FromArgb(138, 138, 165));
            return style;
        }

        public void Present(string brand, string text, string sub, int? durationMs, bool center)
        {
            var style = ApplyTheme();
            _brand.Text = brand.ToUpperInvariant();
            _text.Text = text;
            _sub.Text = sub;
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            if (center)
            {
                // chiffres/GO : enorme et anime ; phrases : police adaptee (rien de coupe)
                var digit = text.Trim().Length <= 4;
                Size = digit ? new Size(780, 600) : new Size(700, 280);
                _brand.Location = new Point((Width - _brand.PreferredWidth) / 2, 16);
                _text.Font = digit ? DigitFont(0) : _art.LabelFont("title", 30f, FontStyle.Bold);
                _text.TextAlign = ContentAlignment.MiddleCenter;
                _bigIcon.Visible = !digit && _bigIcon.Image is not null;
                _bigIcon.Location = new Point(34, (Height - 96) / 2 - 10);
                var textLeft = digit || _bigIcon.Image is null ? 10 : 146;
                _text.SetBounds(textLeft, 40, Width - textLeft - 10, digit ? 490 : 150);
                _sub.Font = _art.LabelFont("body", 11.5f);
                _sub.TextAlign = ContentAlignment.MiddleCenter;
                _sub.SetBounds(10, digit ? 538 : 200, Width - 20, 54);
                Location = new Point(
                    area.Left + (area.Width - Width) / 2,
                    area.Top + (area.Height - Height) / 2);
                _animGrow = digit;
            }
            else
            {
                Size = new Size(380, 112);
                _brand.Location = new Point(_brand.Left <= 14 ? 14 : 40, 12);
                _text.Font = _art.LabelFont("title", 15f, FontStyle.Bold);
                _text.TextAlign = ContentAlignment.TopLeft;
                _text.SetBounds(14, 34, 352, 34);
                _sub.Font = _art.LabelFont("body", 9f);
                _sub.TextAlign = ContentAlignment.TopLeft;
                _sub.SetBounds(14, 68, 352, 38); // deux lignes : plus de texte coupe
                Location = new Point(area.Right - Width - 24, area.Bottom - Height - 24);
                _bigIcon.Visible = false;

                _animGrow = false;
            }

            Location = PlaceWindow(style, center ? "center" : "corner", area, Size, Location);
            _targetOpacity = style.Number("opacity", 0.9, 0.35, 1);
            Opacity = 0.1;
            _animStep = 0;
            _fadeTimer.Stop();
            _fadeTimer.Start();
            if (!Visible)
            {
                Show();
            }

            _hideTimer.Stop();
            if (durationMs is > 0)
            {
                _hideTimer.Interval = durationMs.Value;
                _hideTimer.Start();
            }
        }

        /// <summary>Bandeau haut-centre : consignes de challenge par-dessus le
        /// jeu (le joueur les lit sans quitter l'écran des yeux).</summary>
        public void PresentTop(string brand, string text, string sub, int? durationMs, bool warning)
        {
            var style = ApplyTheme(warning);
            _brand.Text = (warning && style.Flag("warningMark", false) ? "!  " : "") + brand.ToUpperInvariant();
            _text.Text = text;
            _sub.Text = sub;
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            Size = new Size(680, 116);
            _brand.Location = new Point((Width - _brand.PreferredWidth) / 2, 10);
            _text.Font = _art.LabelFont("title", 15f, FontStyle.Bold);
            _text.TextAlign = ContentAlignment.MiddleCenter;
            _text.SetBounds(14, 30, Width - 28, 40);
            _sub.Font = _art.LabelFont("body", 9f);
            _sub.TextAlign = ContentAlignment.MiddleCenter;
            _sub.SetBounds(14, 72, Width - 28, 34);
            _bigIcon.Visible = false;

            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 18);
            _animGrow = false;
            Location = PlaceWindow(style, "banner", area, Size, Location);
            _targetOpacity = style.Number("bannerOpacity", 0.92, 0.35, 1);
            Opacity = 0.1;
            _animStep = 0;
            _fadeTimer.Stop();
            _fadeTimer.Start();
            if (!Visible)
            {
                Show();
            }

            _hideTimer.Stop();
            if (durationMs is > 0)
            {
                _hideTimer.Interval = durationMs.Value;
                _hideTimer.Start();
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            _art.DrawFrame(e.Graphics, ClientRectangle, BackColor);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer.Dispose();
                _fadeTimer.Dispose();
                _builtinSmall?.Dispose();
                _builtinBig?.Dispose();
                _art.Dispose();
            }
            base.Dispose(disposing);
        }

        public void Conceal()
        {
            _hideTimer.Stop();
            if (Visible)
            {
                Hide();
            }
        }
    }
}

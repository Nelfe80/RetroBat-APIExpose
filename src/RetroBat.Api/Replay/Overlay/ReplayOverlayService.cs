using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using RetroBat.Api.Replay.Models;
using RetroBat.Api.Replay.Playback;
using RetroBat.Api.Replay.Storage;

using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Replay.Overlay;

/// <summary>
/// Overlay Replay baseline (étape 1) — barre en bas de l'écran de JEU pendant une lecture.
/// Modèle : mêmes fenêtres WinForms topmost/no-activate que les overlays existants
/// (Toast/Claim…). N'affiche RIEN d'autre qu'une timeline + l'état lecture/pause + les
/// contrôles panel ; se montre quand une lecture démarre et se cache à la fin. Aucune
/// dépendance à MarqueeManager. Piloté par un timer qui LIT <see cref="ReplayPlaybackService.GetState"/>
/// en direct (in-process, pas de HTTP) — l'overlay ne fait que CONSOMMER l'état.
/// </summary>
public sealed class ReplayOverlayService : BackgroundService
{
    private readonly ReplayPlaybackService _playback;
    private readonly ReplayStore _store;
    private readonly RetroBat.Api.Replay.Social.ReplaySocialStore _social;
    private readonly ILogger<ReplayOverlayService> _logger;

    private readonly object _sync = new();
    private Thread? _uiThread;
    private ApplicationContext? _appContext;
    private ReplayOverlayForm? _form;
    private ReplayReactionSprites? _sprites; // créé sur le thread UI de la barre

    public ReplayOverlayService(ReplayPlaybackService playback, ReplayStore store,
        RetroBat.Api.Replay.Social.ReplaySocialStore social, ILogger<ReplayOverlayService> logger,
        RetroBat.Api.Replay.Social.SocialIssuerPin pin,
        RetroBat.Api.Infrastructure.CabinetLocale locale)
    {
        _locale = locale;
        _playback = playback;
        _store = store;
        _social = social;
        _logger = logger;
        _pin = pin;
    }

    private readonly RetroBat.Api.Replay.Social.SocialIssuerPin _pin;
    private readonly RetroBat.Api.Infrastructure.CabinetLocale _locale;

    /// <summary>Les libelles de la barre, dans la langue de la borne, en MAJUSCULES comme ES.</summary>
    internal sealed record TextesDeLaBarre(string Lecture, string Deplacement, string RetourAuDebut, string Quitter, string Score, CultureInfo Culture,
        string Maintenir = "(HOLD)", string DoubleAppui = "(×2)", string Reduire = "MINIMIZE");

    private TextesDeLaBarre Textes()
    {
        var culture = _locale.Culture;
        string T(string cle) => _locale.Text(cle).ToUpper(culture);
        // Une cle neuve manque tant que le Data Pack de la borne n'a pas suivi, et Text rend alors
        // le nom de la cle : on garde le libelle d'origine pour ne pas afficher « REPLAY.BAR.… ».
        string TouDefaut(string cle, string defaut) => _locale.Text(cle) is var t && t != cle ? t.ToUpper(culture) : defaut;
        // ▼ ramene au debut du run (ReplayInputRouterService) : la barre l'annoncait « CHECKPOINT ».
        // La cle replay.bar.checkpoint reste au Data Pack pour les bornes d'avant la 1.9.44.
        return new TextesDeLaBarre(T("replay.bar.play_pause"), T("replay.bar.rewind_forward"), TouDefaut("replay.bar.back_to_start", "BACK TO START"),
            T("replay.bar.quit"), T("replay.card.score"), culture, T("replay.bar.hold"),
            TouDefaut("replay.bar.double", "(×2)"), TouDefaut("replay.bar.minimize", "MINIMIZE"));
    }

    /// <summary>
    /// Les rappels du panel qui tiennent dans <paramref name="place"/> pixels, dans leur ordre
    /// d'affichage. Quand la place manque, ils cedent un a un dans l'ordre de
    /// <paramref name="ordreDeRetrait"/>. Avant, ils passaient sous la carte du record. Les
    /// <paramref name="masques"/> ne s'affichent pas (une commande sans effet sur ce replay).
    /// </summary>
    internal static IReadOnlyList<int> RappelsQuiTiennent(IReadOnlyList<float> largeurs, IReadOnlyList<int> ordreDeRetrait, float ecart, float place,
        IReadOnlyCollection<int>? masques = null)
    {
        var gardes = Enumerable.Range(0, largeurs.Count).Where(i => masques is null || !masques.Contains(i)).ToList();
        float Total() => gardes.Sum(i => largeurs[i]) + ecart * Math.Max(0, gardes.Count - 1);
        foreach (var retire in ordreDeRetrait)
        {
            if (Total() <= place) break;
            gardes.Remove(retire);
        }
        return Total() <= place ? gardes : Array.Empty<int>();
    }

    /// <summary>Le texte tel quel s'il tient dans <paramref name="max"/> pixels, sinon coupe et suivi de « … ».</summary>
    internal static string Abreger(string texte, float max, Func<string, float> mesure)
    {
        if (mesure(texte) <= max) return texte;
        for (var n = texte.Length - 1; n > 0; n--)
        {
            var essai = texte[..n].TrimEnd() + "…";
            if (mesure(essai) <= max) return essai;
        }
        return "…";
    }

    /// <summary>
    /// La barre est PLEINE (piste, temps, aides du panel, carte du record) ou REDUITE a un filet
    /// (piste, chaleur, curseur, marqueurs), au CHOIX du spectateur : un double appui sur START
    /// pendant la lecture bascule, et le choix tient jusqu'au prochain double appui (pas de
    /// minuteur qui deciderait a sa place). Le HUD lit la hauteur courante pour poser ses bulles
    /// et ses cameos.
    /// </summary>
    public const int HauteurPleine = 118;
    public const int HauteurReduite = 24;
    public static volatile int HauteurCourante = HauteurPleine;
    public static volatile bool ReduiteVoulue;

    /// <summary>Le double appui sur START : on bascule. Appelable de tout fil.</summary>
    public static void BasculerReduite() => ReduiteVoulue = !ReduiteVoulue;

    private RetroBat.Api.Replay.Social.SocialSummary? LireResume(string replayId)
    {
        return _social.ReadSummary(replayId, _pin);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsWindows()) return Task.CompletedTask;

        EnsureUiThreadStarted(stoppingToken);
        _logger.LogInformation("Replay overlay : service initialisé (thread UI prêt).");

        // Rien à pomper ici : le form gère lui-même son cycle via son timer interne.
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        CloseUiThread();
        await base.StopAsync(cancellationToken);
    }

    private void EnsureUiThreadStarted(CancellationToken ct)
    {
        lock (_sync) { if (_uiThread != null) return; }

        var ready = new ManualResetEventSlim(false);
        var thread = new Thread(() => OverlayUiGuard.Run("ReplayOverlayService", ready, () =>
        {
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var context = new ApplicationContext();
            var sprites = new ReplayReactionSprites(_logger); // sur CE thread UI
            var form = new ReplayOverlayForm(() => _playback.GetState(), id => _social.Display(id, _store.ReadReactions(id)), sprites, _logger, LireResume, Textes);

            lock (_sync) { _appContext = context; _form = form; _sprites = sprites; }

            ready.Set();
            Application.Run(context);

            lock (_sync)
            {
                _form?.Dispose();
                _form = null;
                _appContext = null;
                _sprites?.Dispose();
                _sprites = null;
            }
        }))
        {
            IsBackground = true,
            Name = "APIExpose.ReplayOverlay"
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        lock (_sync) { _uiThread = thread; }

        try { ready.Wait(ct); } catch (OperationCanceledException) { }
    }

    private void CloseUiThread()
    {
        ApplicationContext? context;
        lock (_sync) context = _appContext;
        if (context == null) return;
        try { context.ExitThread(); } catch { /* arrêt best-effort */ }
    }

    internal sealed class ReplayBarAppearance(NelfePlayViewStyle view)
    {
        public NelfePlayViewStyle View { get; } = view;
        public Color Background { get; } = view.DrawingColor("background", ColorTranslator.FromHtml("#0B1524"));
        public Color Track { get; } = view.DrawingColor("track", ColorTranslator.FromHtml("#1B2B45"));
        public Color Run { get; } = view.DrawingColor("run", ColorTranslator.FromHtml("#2E63B2"));
        public Color Checkpoint { get; } = view.DrawingColor("checkpoint", ColorTranslator.FromHtml("#3A4E70"));
        public Color Cursor { get; } = view.DrawingColor("cursor", ColorTranslator.FromHtml("#F4F7FF"));
        public Color Text { get; } = view.DrawingColor("text", ColorTranslator.FromHtml("#DCE6F5"));
        public Color Secondary { get; } = view.DrawingColor("secondary", ColorTranslator.FromHtml("#8AA0C2"));
        public Color Accent { get; } = view.DrawingColor("accent", ColorTranslator.FromHtml("#5EA0FF"));
        public Color Record { get; } = view.DrawingColor("record", ColorTranslator.FromHtml("#F5B940"));
        public Color Heat { get; } = view.DrawingColor("heat", Color.FromArgb(140, 255, 150, 70));
        public Color HeatLine { get; } = view.DrawingColor("heatLine", Color.FromArgb(220, 255, 176, 90));
        public int SidePadding { get; } = (int)view.Number("sidePadding", 30, 4, 60);
        public int TrackHeight { get; } = (int)view.Number("trackHeight", 8, 3, 14);
        public int TrackTop { get; } = (int)view.Number("trackTop", 16, 8, 20);
        public int RowTop { get; } = (int)view.Number("rowTop", 42, 42, 62);
        public double Opacity { get; } = view.Number("opacity", 0.9, 0.35, 1);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // Fenêtre overlay : bande en bas de l'écran de jeu, topmost, sans focus, sans barre des tâches.
    // ─────────────────────────────────────────────────────────────────────────────────────────
    private sealed class ReplayOverlayForm : Form
    {
        private const int BarHeight = HauteurPleine;
        private bool _reduite;
        private const int GlyphSize = 40; // taille d'un glyphe de touche
        private const double AutoHideLingerSeconds = 1.2; // petit délai avant de cacher en fin de lecture

        private readonly Func<ReplayPlaybackService.StateSnapshot> _snapshotProvider;
        private readonly Func<string, IReadOnlyList<ReplayReaction>> _loadReactions;
        private readonly ReplayReactionSprites _sprites;
        private readonly ILogger _logger;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly OverlaySurface _surface;

        private ReplayPlaybackService.StateSnapshot _snapshot =
            new("none", "idle", null, 0, null, null, null, false, null, 60, null, null);
        private DateTime? _inactiveSince;
        private int _ticks;
        private bool _shownLogged;

        // courbe + marqueurs de réactions le long du replay
        private readonly Func<string, RetroBat.Api.Replay.Social.SocialSummary?>? _lireResume;
        private RetroBat.Api.Replay.Social.SocialSummary? _resume;
        private DateTime _resumeProchainEssai = DateTime.MinValue;
        private string? _curveReplayId;
        private IReadOnlyList<ReplayReaction> _curveReactions = Array.Empty<ReplayReaction>();
        private float[]? _curve;
        private IReadOnlyList<ReactionMarker> _markers = Array.Empty<ReactionMarker>();

        // curseur INTERPOLÉ (la frame réelle n'arrive que ~toutes les 500 ms) : on prédit à vitesse estimée.
        private long _baseFrame, _baseTime;
        private double _rate;         // frames par ms
        private long _displayFrame;   // position lissée du curseur

        private readonly Func<TextesDeLaBarre>? _textes;

        public ReplayOverlayForm(Func<ReplayPlaybackService.StateSnapshot> snapshotProvider,
            Func<string, IReadOnlyList<ReplayReaction>> loadReactions, ReplayReactionSprites sprites, ILogger logger,
            Func<string, RetroBat.Api.Replay.Social.SocialSummary?>? lireResume = null,
            Func<TextesDeLaBarre>? textes = null)
        {
            _textes = textes;
            _snapshotProvider = snapshotProvider;
            _lireResume = lireResume;
            _loadReactions = loadReactions;
            _sprites = sprites;
            _logger = logger;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            Opacity = 0d;
            Size = new Size(800, BarHeight); // recalculé à l'affichage

            _surface = new OverlaySurface(() => _snapshot, () => _curve, () => _markers, () => _displayFrame, _sprites, () => _reduite, _textes) { Dock = DockStyle.Fill };
            Controls.Add(_surface);

            _timer = new System.Windows.Forms.Timer { Interval = 250 }; // ~4 fps : la barre est layered
            // (compositing DWM par-dessus RetroArch) → on limite les repeints pour ne pas hacher l'audio
            // sur borne faible (curseur moins fluide, mais la lecture prime). Cf. diagnostic i3-N305.
            _timer.Tick += (_, _) => OnTick();
            // Démarre TOUT DE SUITE : la fenêtre naît cachée et s'auto-affiche via le poll.
            // (Ne PAS attacher au 'Shown' : il ne se déclenche jamais tant qu'on ne montre rien.)
            _timer.Start();
        }

        // Recharge les réactions au changement de replay ; calcule les bacs d'intensité dès que la durée est connue.
        private void UpdateCurve()
        {
            if (!string.Equals(_snapshot.ReplayId, _curveReplayId, StringComparison.Ordinal))
            {
                _curveReplayId = _snapshot.ReplayId;
                try { _curveReactions = _snapshot.ReplayId is null ? Array.Empty<ReplayReaction>() : _loadReactions(_snapshot.ReplayId); }
                catch { _curveReactions = Array.Empty<ReplayReaction>(); }
                try { _resume = _snapshot.ReplayId is null || _lireResume is null ? null : _lireResume(_snapshot.ReplayId); }
                catch { _resume = null; }
                _curve = null;
            }
            // Le resume arrive quelques secondes apres le lancement : tant qu'il manque, on le relit
            // toutes les deux secondes, et la courbe se refait avec lui.
            if (_resume is null && _lireResume is not null && _snapshot.ReplayId is not null && DateTime.UtcNow >= _resumeProchainEssai)
            {
                _resumeProchainEssai = DateTime.UtcNow.AddSeconds(2);
                try { _resume = _lireResume(_snapshot.ReplayId); } catch { _resume = null; }
                if (_resume is not null) _curve = null;
            }
            if (_curve is null && _snapshot.ReplayEndFrame is long end && end > 0)
            {
                // Le resume signe d'abord : sa chaleur compte TOUS les spectateurs, sans plafond, et ses
                // moments forts grossissent avec le nombre de gens qui ont reagi ensemble. Sans resume
                // (replay jamais commente, ou plateforme injoignable), les reactions locales font foi.
                if (_resume is { } r && r.Chaleur.Count > 0)
                {
                    _curve = CurveFromSummary(r);
                    _markers = MarkersFromSummary(r);
                }
                else
                {
                    _curve = BuildCurve(_curveReactions, end);
                    _markers = ReplayReactionText.Clusterize(_curveReactions, end, 24);
                }
            }
        }

        // Interpolation du curseur : estime la vitesse depuis les frames réelles et prédit entre deux.
        private void UpdateDisplayFrame()
        {
            var now = Environment.TickCount64;
            var f = _snapshot.Frame;
            var end = _snapshot.ReplayEndFrame ?? 0;
            var playing = string.Equals(_snapshot.Mode, "replay", StringComparison.Ordinal) && !_snapshot.Paused;

            if (!playing) { _rate = 0; _baseFrame = f; _baseTime = now; _displayFrame = f; return; }

            if (f != _baseFrame)
            {
                var dt = now - _baseTime;
                var delta = f - _baseFrame;
                if (delta > 0 && delta < 400 && dt > 0) // avance normale : (ré)estime la vitesse
                {
                    var nr = delta / (double)dt;
                    _rate = _rate <= 0 ? nr : _rate * 0.5 + nr * 0.5;
                }
                else _rate = 0; // seek (arrière ou saut) : NE PLUS prédire → évite le va-et-vient du curseur
                _baseFrame = f; _baseTime = now;
            }

            const long capMs = 700; // ne pas prédire au-delà de ~un intervalle de mesure
            var pred = _baseFrame + _rate * Math.Min(now - _baseTime, capMs);
            _displayFrame = (long)Math.Clamp(pred, 0, end <= 0 ? pred : end);
        }

        private static float[] CurveFromSummary(RetroBat.Api.Replay.Social.SocialSummary r)
        {
            var acc = r.Chaleur.Select(t => (float) t.Intensite).ToArray();
            var max = acc.Length == 0 ? 0f : acc.Max();
            if (max <= 0f) return acc;
            for (var i = 0; i < acc.Length; i++) acc[i] /= max;
            return acc;
        }

        /// <summary>Un marqueur par moment fort, dont la taille dit combien ont reagi ensemble.</summary>
        private static IReadOnlyList<ReactionMarker> MarkersFromSummary(RetroBat.Api.Replay.Social.SocialSummary r)
            => r.Moments
                .Where(m => m.Reaction.Length > 0)
                .Select(m => new ReactionMarker(m.Frame, m.Reaction, m.Reactions >= 5 ? 3 : m.Reactions >= 2 ? 2 : 1, ""))
                .ToList();

        private static float[] BuildCurve(IReadOnlyList<ReplayReaction> reactions, long end)
        {
            const int bins = 160;
            var acc = new float[bins];
            foreach (var r in reactions)
            {
                var b = (int)Math.Clamp(r.Frame / (double)end * bins, 0, bins - 1);
                acc[b] += Math.Clamp(r.Level, 1, 3);
            }
            var max = acc.Length == 0 ? 0f : acc.Max();
            if (max <= 0f) return acc; // tout à zéro
            for (var i = 0; i < bins; i++) acc[i] = acc[i] / max; // normalisé 0-1
            return acc;
        }

        private void OnTick()
        {
            try { _snapshot = _snapshotProvider(); }
            catch (Exception ex) { _logger.LogDebug(ex, "Replay overlay : lecture d'état échouée"); return; }

            // Vérité terrain : prouve que le timer tourne et ce que voit le form.
            if (_ticks < 3) _logger.LogInformation("Replay overlay : tick {N}, mode={Mode}, visible={Vis}", _ticks, _snapshot.Mode, Visible);
            _ticks++;

            UpdateCurve();
            UpdateDisplayFrame();

            var active = string.Equals(_snapshot.Mode, "replay", StringComparison.Ordinal);
            if (active)
            {
                var reduite = ReduiteVoulue;
                if (reduite != _reduite)
                {
                    _reduite = reduite;
                    HauteurCourante = reduite ? HauteurReduite : HauteurPleine;
                    if (Visible) PlacerBarre();
                }

                _inactiveSince = null;
                if (!Visible || Opacity <= 0d) ShowOverlay();
                else ForceTopmostNoActivate(); // ré-affirme le premier plan à chaque tick (150 ms)
                _surface.Invalidate();
            }
            else
            {
                // Petit délai anti-clignotement (transitions launching/finished).
                _inactiveSince ??= DateTime.UtcNow;
                if (Visible && (DateTime.UtcNow - _inactiveSince.Value).TotalSeconds >= AutoHideLingerSeconds)
                    HideOverlay();
            }
        }

        private void PlacerBarre()
        {
            var (screen, _) = ResolveGameScreenWithSource();
            var area = screen?.Bounds ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            var hauteur = _reduite ? HauteurReduite : HauteurPleine;
            Size = new Size(area.Width, hauteur);
            Location = new Point(area.Left, area.Bottom - hauteur);
        }

        private void ShowOverlay()
        {
            _reduite = ReduiteVoulue;
            HauteurCourante = _reduite ? HauteurReduite : HauteurPleine;
            var (screen, src) = ResolveGameScreenWithSource();
            var area = screen?.Bounds ?? Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            Size = new Size(area.Width, HauteurCourante);
            Location = new Point(area.Left, area.Bottom - HauteurCourante);
            _surface.Appearance = new ReplayBarAppearance(NelfePlayThemeViews.Get("replay-playback"));
            Opacity = _surface.Appearance.Opacity;
            if (!Visible) Show();
            ForceTopmostNoActivate();
            _surface.Invalidate();
            if (!_shownLogged)
            {
                _shownLogged = true;
                _logger.LogInformation("Replay overlay : barre affichée (écran={Src} {W}x{H} @ {L},{T}) → barre à {X},{Y} taille {BW}x{BH}",
                    src, area.Width, area.Height, area.Left, area.Top, Location.X, Location.Y, Width, Height);
            }
        }

        private void HideOverlay()
        {
            Opacity = 0d;
            if (Visible) Hide();
        }

        private void ForceTopmostNoActivate()
        {
            if (!IsHandleCreated) return;
            // Bascule NoTopMost -> TopMost : force la fenêtre en TÊTE de la bande topmost, même si
            // RetroArch (topmost lui aussi) vient de repasser devant. Un simple HWND_TOPMOST sur une
            // fenêtre déjà topmost ne re-trie pas. L'écart entre les deux appels est infime (même
            // thread), donc pas de scintillement à l'échelle d'une frame DWM. Sans focus (NOACTIVATE).
            SetWindowPos(Handle, HWND_NOTOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE);
            SetWindowPos(Handle, HWND_TOPMOST, Left, Top, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        // Ré-affirme le topmost à chaque passage visible (comme l'overlay « réclame ton score »).
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) ForceTopmostNoActivate();
        }

        // Ne prend jamais le focus (le jeu doit garder l'entrée).
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_NOACTIVATE = 0x08000000;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_COMPOSITED = 0x02000000;
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_COMPOSITED;
                return cp;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }

        private static (Screen? Screen, string Source) ResolveGameScreenWithSource()
        {
            // Le jeu (RetroArch) est la référence pendant une lecture ; on s'aligne sur SA fenêtre
            // en priorité (sinon EmulationStation, sinon l'écran principal).
            foreach (var p in SafeProcesses("retroarch"))
                using (p) { if (!p.HasExited && p.MainWindowHandle != IntPtr.Zero && GetWindowRect(p.MainWindowHandle, out var rr))
                    return (Screen.FromRectangle(Rectangle.FromLTRB(rr.Left, rr.Top, rr.Right, rr.Bottom)), "retroarch"); }

            var handle = FindWindowW(null, "EmulationStation");
            if (handle != IntPtr.Zero && GetWindowRect(handle, out var r))
                return (Screen.FromRectangle(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom)), "emulationstation");

            return (Screen.PrimaryScreen, "primary");
        }

        private static Process[] SafeProcesses(string name)
        {
            try { return name == "retroarch" ? RetroBat.Api.Infrastructure.RetroArchProcessus.Tous() : Process.GetProcessesByName(name); } catch { return Array.Empty<Process>(); }
        }

        // ─────────────────────────────────────────────────────────────────────────────────────
        // Surface peinte (double-buffered) : timeline + état + rappels de contrôles.
        // ─────────────────────────────────────────────────────────────────────────────────────
        private sealed class OverlaySurface : Panel
        {
            private readonly OverlayThemeArt _art = new();
            private ReplayBarAppearance _appearance = new(NelfePlayViewStyle.Empty);
            internal ReplayBarAppearance Appearance
            {
                get => _appearance;
                set { _art.Select(value.View); _appearance = value; }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _art.Dispose();
                base.Dispose(disposing);
            }

            private readonly Func<ReplayPlaybackService.StateSnapshot> _get;
            private readonly Func<float[]?> _curve;
            private readonly Func<IReadOnlyList<ReactionMarker>> _markers;
            private readonly Func<bool> _reduite;
            private readonly Func<long> _displayFrame;
            private readonly ReplayReactionSprites _sprites;

            private readonly Func<TextesDeLaBarre>? _textesDeLaBarre;

            /// <summary>Les libelles localises ; le francais d'origine en repli si la locale manque.</summary>
            private TextesDeLaBarre Libelles()
            {
                try { if (_textesDeLaBarre is not null) return _textesDeLaBarre(); }
                catch (Exception) { }
                return new TextesDeLaBarre("LECTURE / PAUSE", "RECUL / AVANCE", "RETOUR AU DÉBUT", "QUITTER", "SCORE", CultureInfo.GetCultureInfo("fr-FR"), "(MAINTENIR)", "(×2)", "RÉDUIRE");
            }

            public OverlaySurface(Func<ReplayPlaybackService.StateSnapshot> get, Func<float[]?> curve,
                Func<IReadOnlyList<ReactionMarker>> markers, Func<long> displayFrame, ReplayReactionSprites sprites,
                Func<bool>? reduite = null, Func<TextesDeLaBarre>? textes = null)
            {
                _textesDeLaBarre = textes;
                _reduite = reduite ?? (() => false);
                _get = get;
                _curve = curve;
                _markers = markers;
                _displayFrame = displayFrame;
                _sprites = sprites;
                DoubleBuffered = true;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                    | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var s = _get();
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                using (var bg = new SolidBrush(Appearance.Background)) g.FillRectangle(bg, ClientRectangle);
                // liseré supérieur accent
                using (var top = new Pen(Appearance.Accent, 2f)) g.DrawLine(top, 0, 0, Width, 0);

                if (_reduite())
                {
                    // Le filet : la piste, la chaleur, le curseur, les marqueurs. Rien qui se lise.
                    DrawTimeline(g, s, 12, 5, 11f, 10f);
                    return;
                }
                DrawTimeline(g, s);
                // La carte d'abord : les rappels s'arretent avant son bord gauche.
                var limite = s.Card is not null ? DrawRecordCard(g, s.Card) - 24f : Width - Appearance.SidePadding;
                DrawStateAndHints(g, s, limite);
            }

            private void DrawTimeline(Graphics g, ReplayPlaybackService.StateSnapshot s)
                => DrawTimeline(g, s, Appearance.TrackTop, Appearance.TrackHeight, 20f, 13f);

            private void DrawTimeline(Graphics g, ReplayPlaybackService.StateSnapshot s, int y, int hauteurPiste, float tailleMarqueur, float hauteurCourbe)
            {
                var left = Appearance.SidePadding;
                var right = Width - Appearance.SidePadding;
                var w = Math.Max(1, right - left);

                // piste
                using (var track = new SolidBrush(Appearance.Track))
                    FillRounded(g, track, new Rectangle(left, y, w, hauteurPiste), hauteurPiste / 2);

                var end = s.ReplayEndFrame ?? 0;
                if (end <= 0) return;

                double Norm(long f) => Math.Clamp(f / (double)end, 0d, 1d);
                int X(long f) => left + (int)Math.Round(w * Norm(f));

                // courbe de réactions (aire au-dessus de la piste)
                DrawReactionCurve(g, left, w, y, hauteurCourbe);

                // segment de RUN (la partie « officielle » du replay)
                if (s.RunStartFrame is long rs && s.RunEndFrame is long re && re > rs)
                {
                    var x0 = X(rs); var x1 = X(re);
                    using var run = new SolidBrush(Appearance.Run);
                    FillRounded(g, run, new Rectangle(x0, y, Math.Max(2, x1 - x0), hauteurPiste), hauteurPiste / 2);
                }

                // ticks de checkpoint (intervalle 5 s — cf. replay_checkpoint_interval)
                var fps = s.NominalFps <= 0 ? 60 : s.NominalFps;
                var stepFrames = (long)Math.Round(5 * fps);
                if (stepFrames > 0)
                {
                    using var tick = new Pen(Appearance.Checkpoint, 1f);
                    for (var f = stepFrames; f < end; f += stepFrames)
                    {
                        var x = X(f);
                        g.DrawLine(tick, x, y - 2, x, y + hauteurPiste + 2);
                    }
                }

                // marqueurs de réactions majoritaires (petites icônes sur la timeline)
                if (_sprites.Ok)
                {
                    var mmid = y + hauteurPiste / 2;
                    foreach (var m in _markers())
                        _sprites.Draw(g, m.Family, Math.Clamp(m.Level - 1, 0, 2), X(m.Frame), mmid, tailleMarqueur, 1f);
                }

                // curseur de lecture (position INTERPOLÉE pour un mouvement fluide)
                var cx = X(Math.Clamp(_displayFrame(), 0, end));
                using (var cur = new Pen(Appearance.Cursor, 2.5f))
                    g.DrawLine(cur, cx, y - 5, cx, y + hauteurPiste + 5);
                using (var knob = new SolidBrush(Appearance.Cursor))
                    g.FillEllipse(knob, cx - 4, y + (hauteurPiste / 2) - 4, 8, 8);
            }

            // Aire d'intensité des réactions, au-dessus de la piste (les données sont normalisées 0-1).
            private void DrawReactionCurve(Graphics g, int left, int w, int trackTop, float H = 13f)
            {
                var curve = _curve();
                if (curve is null || curve.Length < 2) return;
                var baseY = trackTop - 2f;
                var pts = new PointF[curve.Length + 2];
                pts[0] = new PointF(left, baseY);
                for (var i = 0; i < curve.Length; i++)
                {
                    var x = left + w * (i + 0.5f) / curve.Length;
                    pts[i + 1] = new PointF(x, baseY - curve[i] * H);
                }
                pts[^1] = new PointF(left + w, baseY);
                using var fill = new SolidBrush(Appearance.Heat); // aire chaude
                g.FillPolygon(fill, pts);
                using var line = new Pen(Appearance.HeatLine, 1.5f);
                g.DrawLines(line, pts[1..^1]);
            }

            private enum Dir { Up, Down, LeftRight }

            /// <summary>
            /// La tenue des rappels : la taille du libelle, l'ecart entre pictogramme et libelle, l'ecart
            /// entre deux rappels. La tenue serree ne sert que si l'aisee perdrait un rappel : en
            /// francais, avec une carte courte en 1920, l'aisee depassait d'un pixel.
            /// </summary>
            private readonly record struct Tenue(float Police, int EcartGlyphe, int Ecart);

            private static readonly Tenue Aisee = new(19f, 12, 30);
            private static readonly Tenue Serree = new(17f, 8, 16);

            /// <summary>
            /// L'ordre dans lequel les rappels cedent leur place quand elle manque : le double appui
            /// d'abord (il ne fait que signaler une fonction), puis le retour au debut, le recul et
            /// l'avance, la lecture. QUITTER part en dernier : c'est la seule sortie.
            /// </summary>
            private static readonly int[] OrdreDeRetrait = { 4, 2, 1, 0, 3 };

            private void DrawStateAndHints(Graphics g, ReplayPlaybackService.StateSnapshot s, float limite)
            {
                var mid = Appearance.RowTop + GlyphSize / 2; // centre vertical de la rangée
                var x = Appearance.SidePadding;

                using var timeFont = Appearance.View.Font("title", 22f, FontStyle.Bold) ?? new Font("Segoe UI", 22f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var textBrush = new SolidBrush(Appearance.Text);

                // état ▶/⏸ + temps mm:ss / mm:ss
                DrawStateGlyph(g, new Rectangle(x, mid - 15, 24, 30), s.Paused);
                x += 24 + 16;
                var fps = s.NominalFps <= 0 ? 60 : s.NominalFps;
                var time = $"{Fmt(s.Frame, fps)} / {Fmt(s.ReplayEndFrame ?? 0, fps)}";
                var tsz = g.MeasureString(time, timeFont);
                g.DrawString(time, timeFont, textBrush, x, mid - tsz.Height / 2);
                x += (int)Math.Ceiling(tsz.Width) + 30;

                // séparateur vertical
                using (var sep = new Pen(Appearance.Secondary)) g.DrawLine(sep, x - 15, Appearance.RowTop + 4, x - 15, Appearance.RowTop + GlyphSize - 4);

                // rappels ES-style : glyphe de touche + libellé MAJUSCULE
                var libelles = Libelles();
                var rappels = new (Glyphe Glyphe, string Texte)[]
                {
                    (GlypheDe(g, Dir.Up), libelles.Lecture),
                    (GlypheDe(g, Dir.LeftRight), libelles.Deplacement),
                    (GlypheDe(g, Dir.Down), libelles.RetourAuDebut),
                    (GlypheDe(g, null), libelles.Maintenir + "  " + libelles.Quitter),
                    // Le double appui sur START bascule la barre depuis longtemps ; rien ne le disait.
                    (GlypheDe(g, null), libelles.DoubleAppui + "  " + libelles.Reduire),
                };
                // Un replay sans point de controle ne recule ni n'avance : son rappel ne s'affiche pas.
                int[]? masques = s.Navigable == false ? new[] { 1 } : null;
                var attendus = rappels.Length - (masques?.Length ?? 0);
                // La rangee se resserre avant que les rappels cedent leur place.
                foreach (var tenue in new[] { Aisee, Serree })
                {
                    using var label = Appearance.View.Font("body", tenue.Police, FontStyle.Regular) ?? new Font("Segoe UI Semibold", tenue.Police, FontStyle.Regular, GraphicsUnit.Pixel);
                    var largeurs = rappels.Select(r => r.Glyphe.Largeur + tenue.EcartGlyphe + (float)Math.Ceiling(g.MeasureString(r.Texte, label).Width)).ToArray();
                    var gardes = RappelsQuiTiennent(largeurs, OrdreDeRetrait, tenue.Ecart, limite - x, masques);
                    if (gardes.Count < attendus && tenue != Serree) continue;
                    foreach (var i in gardes)
                        x = DrawHint(g, x, mid, label, textBrush, rappels[i].Glyphe, rappels[i].Texte, tenue);
                    return;
                }
            }

            /// <summary>
            /// Le pictogramme d'un rappel, choisi une seule fois : la mesure et le dessin portent sur
            /// la meme image, meme si sa conversion se termine entre les deux.
            /// </summary>
            private readonly record struct Glyphe(Image? Image, Dir? Croix, int Largeur);

            private static Glyphe GlypheDe(Graphics g, Dir? croix)
            {
                if (croix is Dir dir)
                {
                    // Le pictogramme de la barre d'aide d'ES pour cette direction ; la croix vectorielle
                    // ne sert plus que de repli le temps que l'image soit prete.
                    var nom = dir switch { Dir.Up => "dpad_up", Dir.Down => "dpad_down", _ => "dpad_leftright" };
                    var image = RetroBat.Api.Leaderboard.EsButtonGlyphs.Aide(nom, GlyphSize);
                    return new Glyphe(image, dir, image?.Width ?? GlyphSize);
                }
                var start = RetroBat.Api.Leaderboard.EsButtonGlyphs.Touche("start", GlyphSize);
                return new Glyphe(start, null, start?.Width ?? LargeurDuBadgeStart(g));
            }

            /// <summary>Un rappel = pictogramme de touche + libellé. Renvoie le x du rappel suivant.</summary>
            private int DrawHint(Graphics g, int x, int mid, Font label, Brush textBrush, Glyphe glyphe, string text, Tenue tenue)
            {
                if (glyphe.Image is { } image)
                    g.DrawImage(image, x, mid - image.Height / 2, image.Width, image.Height);
                else if (glyphe.Croix is Dir dir)
                    DrawDpad(g, new Rectangle(x, mid - GlyphSize / 2, GlyphSize, GlyphSize), dir);
                else
                    DrawStartBadge(g, x, mid);
                x += glyphe.Largeur + tenue.EcartGlyphe;
                var sz = g.MeasureString(text, label);
                g.DrawString(text, label, textBrush, x, mid - sz.Height / 2);
                return x + (int)Math.Ceiling(sz.Width) + tenue.Ecart;
            }

            // ── Fiche « performance NelfePlay » (droite de la barre), façon record esport ──
            private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

            /// <summary>
            /// Un morceau d'une ligne de la carte : un texte, ou la place d'une image quand Texte est
            /// null, precede d'un ecart en pixels. Les ecarts etaient des espaces, et MeasureString
            /// ignore ceux de fin : la place du sceau (six espaces) mesurait 4 px pour un sceau de
            /// 22, qui mordait sur « SCORE » et sur le nombre.
            /// </summary>
            private readonly record struct Morceau(string? Texte, Font? Police, Brush? Encre, float Avant, float Place = 0f);

            private const int TailleDuSceau = 22;

            /// <summary>Dessine la carte du record a droite de la barre ; renvoie son bord gauche.</summary>
            private float DrawRecordCard(Graphics g, ReplayPlaybackService.ReplayCard card)
            {
                var midY = Appearance.RowTop + GlyphSize / 2;

                // logo NelfePlay (branding, extrême droite)
                const int logoSize = 60;
                var logoBox = new Rectangle(Width - Appearance.SidePadding - logoSize, midY - logoSize / 2, logoSize, logoSize);
                if (_art.ImageFor("brand") is { } brand) g.DrawImage(brand, logoBox);
                else DrawNelfePlayLogo(g, logoBox);

                using var labelFont = Appearance.View.Font("body", 13f, FontStyle.Regular) ?? new Font("Segoe UI Semibold", 13f, FontStyle.Regular, GraphicsUnit.Pixel);
                using var scoreFont = Appearance.View.Font("title", 25f, FontStyle.Bold) ?? new Font("Segoe UI", 25f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var rankFont = Appearance.View.Font("title", 17f, FontStyle.Bold) ?? new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var playerFont = Appearance.View.Font("body", 15f, FontStyle.Regular) ?? new Font("Segoe UI Semibold", 15f, FontStyle.Regular, GraphicsUnit.Pixel);
                using var infoFont = Appearance.View.Font("body", 14f, FontStyle.Regular) ?? new Font("Segoe UI Semibold", 14f, FontStyle.Regular, GraphicsUnit.Pixel);
                using var white = new SolidBrush(Appearance.Text);
                using var dim = new SolidBrush(Appearance.Secondary);
                using var gold = new SolidBrush(Appearance.Record);
                // Sans marge cachee autour du texte : les ecarts sont ceux qu'on ecrit.
                using var typo = StringFormat.GenericTypographic;

                float Mesure(string texte, Font police) => g.MeasureString(texte, police, PointF.Empty, typo).Width;
                float Largeur(IEnumerable<Morceau> ligne) => ligne.Sum(m => m.Avant + (m.Texte is null ? m.Place : Mesure(m.Texte, m.Police!)));

                var libelles = Libelles();
                var score = card.Score is long v ? v.ToString("N0", libelles.Culture) : "—";
                var rank = card.Rank is int r ? $"#{r}" : "#—";

                // Le sceau « certifié » : PETIT et ORANGE, juste devant le score qu'il certifie. Le grand
                // hexagone a gauche du bloc lisait comme un logo de plus, pas comme une preuve.
                var menuCheck = Appearance.View.Flag("menuCheck", false);
                var sceau = card.Certified && !menuCheck ? RetroBat.Api.Leaderboard.EsButtonGlyphs.TelQuel("nelfe-verified", TailleDuSceau) : null;

                // Ligne 1 (EN HAUT) = le SCORE, titre du record, en or + rang. Le sceau a sa place
                // entre « SCORE » et le nombre qu'il certifie, meme avant que son image soit prete.
                var ligne1 = new List<Morceau> { new(libelles.Score, labelFont, dim, 0f) };
                if (card.Certified) ligne1.Add(new(null, null, null, 7f, sceau?.Width ?? TailleDuSceau));
                ligne1.Add(new(score, scoreFont, gold, card.Certified ? 7f : 8f));
                ligne1.Add(new(rank, rankFont, white, 14f));

                // Ligne 2 = joueur · jeu · date (secondaire). Un nom de jeu trop long s'abrege pour
                // laisser leur place aux rappels du panel.
                var joueur = new Morceau(card.Player.ToUpperInvariant(), playerFont, white, 0f);
                var point = new Morceau("·", infoFont, dim, 9f);
                var date = new Morceau(card.DateText, infoFont, dim, 9f);
                var placeDuJeu = Math.Max(120f, Width * 0.40f) - Largeur(new[] { joueur, point, point, date }) - 9f;
                var jeu = new Morceau(Abreger(card.Game.ToUpperInvariant(), placeDuJeu, t => Mesure(t, infoFont)), infoFont, dim, 9f);
                var ligne2 = new List<Morceau> { joueur, point, jeu, point, date };

                var w1 = Largeur(ligne1);
                var w2 = Largeur(ligne2);
                var textRight = logoBox.Left - 18f;

                void DrawLine(List<Morceau> ligne, float width, float centerY)
                {
                    var x = textRight - width;
                    foreach (var m in ligne)
                    {
                        x += m.Avant;
                        if (m.Texte is null)
                        {
                            if (menuCheck)
                            {
                                var y = centerY - TailleDuSceau / 2f;
                                using var pen = new Pen(Appearance.Accent, 2);
                                g.DrawEllipse(pen, x + 1, y + 1, TailleDuSceau - 2, TailleDuSceau - 2);
                                g.DrawLines(pen, new PointF[] { new(x + 5, y + 11), new(x + 9, y + 15), new(x + 17, y + 7) });
                            }
                            else if (sceau is not null)
                                g.DrawImage(sceau, x + (m.Place - sceau.Width) / 2f, centerY - sceau.Height / 2f, sceau.Width, sceau.Height);
                            x += m.Place;
                            continue;
                        }
                        var sz = g.MeasureString(m.Texte, m.Police!, PointF.Empty, typo);
                        g.DrawString(m.Texte, m.Police!, m.Encre!, x, centerY - sz.Height / 2, typo);
                        x += sz.Width;
                    }
                }
                DrawLine(ligne1, w1, midY - 12);
                DrawLine(ligne2, w2, midY + 16);
                return textRight - Math.Max(w1, w2);
            }

            // Marque « N » NelfePlay = 3 polygones à segments droits (viewBox 1000x1000, avant transform).
            private static readonly PointF[][] NMark =
            {
                new PointF[]{ new(62.5f,6.9f), new(81.3f,6.9f), new(937.5f,820.9f), new(937.5f,993.1f), new(723.2f,993.1f), new(62.5f,358f) },
                new PointF[]{ new(923.5f,0f), new(937.5f,0f), new(937.5f,700.2f), new(565.3f,343.3f) },
                new PointF[]{ new(63.6f,475.1f), new(347.2f,747.3f), new(87.5f,1000f), new(61.8f,1000f) },
            };

            private static readonly PointF[] Hex =
            {
                new(500f,20f), new(915.7f,260f), new(915.7f,740f), new(500f,980f), new(84.3f,740f), new(84.3f,260f),
            };

            private static void DrawNMark(Graphics g, Rectangle box, float translate, float scale, Brush brush)
            {
                var s = box.Width / 1000f;
                foreach (var path in NMark)
                {
                    var pts = new PointF[path.Length];
                    for (var i = 0; i < path.Length; i++)
                        pts[i] = new PointF(box.Left + (translate + path[i].X * scale) * s,
                                            box.Top + (translate + path[i].Y * scale) * s);
                    g.FillPolygon(brush, pts);
                }
            }

            private static void DrawNelfePlayLogo(Graphics g, Rectangle box)
            {
                var s = box.Width / 1000f;
                using (var pen = new Pen(Color.White, Math.Max(1.5f, 40f * s)))
                    g.DrawEllipse(pen, box.Left + 20f * s, box.Top + 20f * s, 960f * s, 960f * s);
                using var b = new SolidBrush(Color.White);
                DrawNMark(g, box, 230f, 0.54f, b);
            }

            private void DrawVerifiedBadge(Graphics g, Rectangle box, bool certified)
            {
                var s = box.Width / 1000f;
                var color = certified ? Appearance.Record : Appearance.Checkpoint; // or si certifié, gris sinon (emplacement)
                var hex = new PointF[Hex.Length];
                for (var i = 0; i < Hex.Length; i++)
                    hex[i] = new PointF(box.Left + Hex[i].X * s, box.Top + Hex[i].Y * s);
                using (var pen = new Pen(color, Math.Max(1.5f, 40f * s)) { LineJoin = LineJoin.Round })
                    g.DrawPolygon(pen, hex);
                using var b = new SolidBrush(color);
                DrawNMark(g, box, 260f, 0.48f, b);
            }

            private void DrawStateGlyph(Graphics g, Rectangle box, bool paused)
            {
                using var brush = new SolidBrush(Appearance.Accent);
                if (paused)
                {
                    var bw = box.Width / 3;
                    g.FillRectangle(brush, box.Left, box.Top, bw, box.Height);
                    g.FillRectangle(brush, box.Right - bw, box.Top, bw, box.Height);
                }
                else
                {
                    Point[] tri =
                    {
                        new(box.Left, box.Top),
                        new(box.Left, box.Bottom),
                        new(box.Right, box.Top + box.Height / 2),
                    };
                    g.FillPolygon(brush, tri);
                }
            }

            /// <summary>Croix directionnelle : base grise, le(s) bras actif(s) en bleu accent.</summary>
            private void DrawDpad(Graphics g, Rectangle box, Dir dir)
            {
                var t = box.Width / 3;
                var midX = box.Left + t;
                var midY = box.Top + t;
                using var baseB = new SolidBrush(Appearance.Checkpoint);
                using var accB = new SolidBrush(Appearance.Accent);

                // croix de base
                FillRounded(g, baseB, new Rectangle(midX, box.Top, t, box.Height), 4);
                FillRounded(g, baseB, new Rectangle(box.Left, midY, box.Width, t), 4);

                // bras actif(s)
                var half = box.Height / 2;
                switch (dir)
                {
                    case Dir.Up:
                        FillRounded(g, accB, new Rectangle(midX, box.Top, t, half + 2), 4); break;
                    case Dir.Down:
                        FillRounded(g, accB, new Rectangle(midX, box.Top + half - 2, t, half + 2), 4); break;
                    case Dir.LeftRight:
                        FillRounded(g, accB, new Rectangle(box.Left, midY, box.Width / 2 + 2, t), 4);
                        FillRounded(g, accB, new Rectangle(box.Left + box.Width / 2 - 2, midY, box.Width / 2 + 2, t), 4);
                        break;
                }
            }

            private static Font PoliceDuBadgeStart() => new("Segoe UI", 12f, FontStyle.Bold, GraphicsUnit.Pixel);

            /// <summary>La largeur du badge « START » de repli, sans le dessiner.</summary>
            private static int LargeurDuBadgeStart(Graphics g)
            {
                using var f = PoliceDuBadgeStart();
                return (int)Math.Ceiling(g.MeasureString("START", f).Width) + 18;
            }

            /// <summary>Badge de touche « START » (contour accent + texte). Renvoie sa largeur.</summary>
            private int DrawStartBadge(Graphics g, int x, int mid)
            {
                using var f = PoliceDuBadgeStart();
                const string t = "START";
                var tw = g.MeasureString(t, f);
                var w = LargeurDuBadgeStart(g);
                const int h = 26;
                var rect = new Rectangle(x, mid - h / 2, w, h);
                using (var pen = new Pen(Appearance.Accent, 1.5f)) DrawRounded(g, pen, rect, 7);
                using var b = new SolidBrush(Appearance.Accent);
                g.DrawString(t, f, b, x + (w - tw.Width) / 2, mid - tw.Height / 2);
                return w;
            }

            private static string Fmt(long frame, double fps)
            {
                var totalSec = frame / (fps <= 0 ? 60 : fps);
                var m = (int)(totalSec / 60);
                var sec = (int)(totalSec % 60);
                return $"{m:00}:{sec:00}";
            }

            private static void FillRounded(Graphics g, Brush brush, Rectangle r, int radius)
            {
                if (radius <= 0 || r.Width < radius * 2 || r.Height < radius * 2) { g.FillRectangle(brush, r); return; }
                using var path = new GraphicsPath();
                var d = radius * 2;
                path.AddArc(r.Left, r.Top, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
            }

            private static void DrawRounded(Graphics g, Pen pen, Rectangle r, int radius)
            {
                using var path = new GraphicsPath();
                var d = radius * 2;
                path.AddArc(r.Left, r.Top, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.DrawPath(pen, path);
            }
        }
    }

    // ── P/Invoke (topmost sans focus + résolution d'écran) ──
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }
}

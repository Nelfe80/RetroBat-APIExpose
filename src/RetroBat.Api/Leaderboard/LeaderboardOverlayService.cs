using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Leaderboard;

/// <summary>
/// Le panneau de classement, a gauche du menu d'EmulationStation, HABILLE COMME LUI.
///
/// Il s'affiche par-dessus ES sans lui prendre le focus tant que c'est ES qui navigue, et prend
/// le focus quand le joueur entre chez nous - ce qui fige la navigation d'ES (SDL ne livre plus
/// la manette a une fenetre inactive) pendant que nous continuons de lire le pad par le canal
/// panel. Mesure sur la borne : le menu d'ES RESTE OUVERT, il devient seulement inerte.
///
/// QUATRE REGLES APPRISES A L'ECRAN, qu'on ne peut pas deviner :
///   1. `Form.TopMost` ne suffit pas sur une fenetre `WS_EX_NOACTIVATE` : Windows ne l'applique
///      pas et le panneau passe DERRIERE ES. Il faut la bascule NOTOPMOST -> TOPMOST en
///      SWP_NOACTIVATE, repetee (comme l'overlay de replay).
///   2. Une fenetre `WS_EX_NOACTIVATE` ne peut PAS etre activee : on retire le drapeau le temps
///      de prendre la main, et on le remet des qu'on la rend.
///   3. `SetForegroundWindow` seul est refuse a un processus d'arriere-plan : passage par la
///      methode maison (attachement au fil de la fenetre de devant).
///   4. LE RETOUR DU FOCUS EST UN CONTRAT. Sur une borne il n'y a pas de clavier : un panneau
///      qui garde le focus sans le rendre laisse le joueur sans aucun controle.
///
/// L'habillage ne s'invente pas non plus : police, tailles et couleurs viennent du theme actif
/// (<see cref="EsMenuStyle"/>), le cadre est le nine-patch des menus d'ES, et les pictogrammes
/// sont ses propres glyphes de boutons.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class LeaderboardOverlayService : IDisposable
{
    /// <summary>Au-dela de ce silence, on rend la main a ES de nous-memes.</summary>
    public static readonly TimeSpan SilenceMax = TimeSpan.FromSeconds(45);

    private readonly ILogger<LeaderboardOverlayService> _logger;
    private readonly object _gate = new();

    private Thread? _fil;
    private Panneau? _forme;
    private EsMenuStyle _style = new();
    private EsGlyphCache? _glyphes;
    private readonly PrivateFontCollection _polices = new();
    private readonly Dictionary<string, FontFamily> _familles = new(StringComparer.OrdinalIgnoreCase);
    private FontFamily? _policeSymboles;
    /// <summary>Les poignees suivies, pour marquer les lignes sans interroger le reseau.</summary>
    internal IReadOnlySet<string> _suivis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public void PoserLesSuivis(IReadOnlySet<string> suivis) => _suivis = suivis;
    private DateTime _dernierGeste = DateTime.UtcNow;

    /// <summary>Le voile noir de fin de partie est a l'ecran, sans rien d'autre (voir FonduAuNoir).</summary>
    private bool _noir;

    public LeaderboardOverlayService(ILogger<LeaderboardOverlayService> logger,
        EsNativePresentationClient? presentation = null,
        Microsoft.Extensions.Options.IOptionsMonitor<ApiExposeOptions>? options = null,
        NativePresentationMessages? messages = null)
    {
        _logger = logger;
        _presentation = presentation;
        _presentationOptions = options;
        _presentationMessages = messages;
    }

    public bool Affiche { get; private set; }

    private System.Diagnostics.Stopwatch? _depuisLAppui;

    /// <summary>Le chrono de l'appui, pour dire QUAND le panneau est reellement apparu.</summary>
    public void ChronometrerLePremierDessin(System.Diagnostics.Stopwatch? chrono)
    {
        _depuisLAppui = chrono;
        _forme?.Rafraichir();
    }

    /// <summary>
    /// Prepare TOUS les pictogrammes du panneau, une fois, en arriere-plan. Chaque conversion
    /// lance un processus ImageMagick ; les faire a la premiere ouverture, glyphe par glyphe,
    /// laissait le panneau vide pres d'une minute. Une fois ecrits dans <c>.cache</c>, ils
    /// servent pour toujours : plus aucune conversion tant que le theme ne change pas.
    /// </summary>
    public void Prechauffer(EsMenuStyle style)
    {
        lock (_gate)
        {
            _style = style;
            ChargerLesPolices(style);
            // La fenetre nait MAINTENANT, cachee : la creer a la premiere ouverture (fil STA,
            // polices du theme) coutait presque une seconde, montre en main.
            if (_fil is null)
            {
                _fil = new Thread(Boucle) { IsBackground = true, Name = "leaderboard-overlay" };
                _fil.SetApartmentState(ApartmentState.STA);
                _fil.Start();
            }
        }
        _glyphes ??= new EsGlyphCache(style, _logger);
        var glyphes = _glyphes;
        var hauteurEcran = HauteurDeLEcranDEs();
        _ = Task.Run(() =>
        {
            try
            {
                int Taille(double fraction, double facteur) => (int) Math.Max(9, fraction * hauteurEcran * facteur);
                var texte = style.TextFontSize;
                var couleurs = new[]
                {
                    EsMenuStyle.Couleur(style.TextColor), EsMenuStyle.Couleur(style.SelectedTextColor),
                    EsMenuStyle.Couleur(style.HelpIconColor), EsMenuStyle.Couleur(style.TitleColor),
                };
                var noms = new List<string> { "dpad_updown", "dpad_leftright", "dpad_left", "dpad_right", "star_filled", "star_unfilled" };
                noms.AddRange(style.HelpIcons.Values);
                foreach (var identite in new[] { "a", "b", "x", "y", "l", "r" })
                {
                    var chemin = style.HelpIcon(identite);
                    if (chemin.Length > 0) noms.Add(chemin);
                }
                foreach (var nom in noms.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    foreach (var facteur in new[] { 0.9d, 1.0d, 1.1d, 1.2d })
                    {
                        foreach (var (r, v, b, _) in couleurs)
                        {
                            glyphes.Preparer(nom, Taille(texte, facteur), Color.FromArgb(r, v, b));
                        }
                    }
                }
                // Les images qui gardent leurs couleurs : sceau, logo, sabliers.
                glyphes.Preparer("nelfe-verified", Taille(texte, 1.0), null);
                glyphes.Preparer("nelfeplay", (int) Math.Max(9, style.TitleFontSize * hauteurEcran * 1.15), null);
                foreach (var i in new[] { 0, 1, 2, 3 })
                {
                    foreach (var (r, v, b, _) in couleurs.Take(1))
                    {
                        glyphes.Preparer("busy_" + i, Taille(texte, 1.1), Color.FromArgb(r, v, b));
                    }
                }
                _logger.LogInformation("Classement : pictogrammes prets ({Combien} en cache).", glyphes.Combien);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Classement : preparation des pictogrammes interrompue.");
            }
        });
    }

    private static int HauteurDeLEcranDEs()
    {
        try
        {
            var h = EmulatorForeground.FenetreDEmulationStation();
            if (h != IntPtr.Zero) return Screen.FromHandle(h).Bounds.Height;
        }
        catch (Exception) { }
        return Screen.PrimaryScreen?.Bounds.Height ?? 1080;
    }
    public bool ANousLaMain { get; private set; }

    /// <summary>Une ligne de l'onglet LIVE & CONTEST : quoi, qui, ou, et ce qu'on peut faire.</summary>
    /// <summary>Une ligne de LIVE & CONTEST. <c>Actions</c> : ce que les boutons font sur CETTE ligne
    /// (JOIN et WATCH sur un direct), dessine quand elle est choisie ; null = le bouton de toujours.</summary>
    public sealed record Evenement(string Etiquette, string Qui, string Detail, bool EnDirect, IReadOnlyList<Aide>? Actions = null)
    {
        internal string NativeKey { get; init; } = "";
    }

    /// <summary>Un glyphe d'ES et son mot, deja traduit : une consigne d'aide ou une action.</summary>
    public sealed record Aide(string Glyphe, string Mot)
    {
        internal bool NativeHold { get; init; }
    }

    /// <summary>
    /// LA BARRE D'AIDE NE DEBORDE JAMAIS (04/12) : le facteur (1 = rien a changer, jamais plus) qui fait tenir une largeur
    /// <paramref name="total"/> dans <paramref name="place"/>. Tout (police, glyphes, espaces) est proportionnel a la taille, donc le
    /// rapport suffit ; <paramref name="plancher"/> garde un texte lisible. Pur.
    /// </summary>
    internal static float FacteurPourTenir(float total, float place, float plancher = 0.55f)
        => total <= 0f || place <= 0f || total <= place ? 1f : Math.Max(plancher, place / total);

    /// <summary>Ce que le panneau montre. Remplace en bloc : jamais d'etat a moitie mis a jour.</summary>
    public sealed record Contenu(
        string Jeu,
        IReadOnlyList<string> Onglets,
        int OngletCourant,
        IReadOnlyList<LeaderboardClient.Ligne> Lignes,
        int LigneCourante,
        string Message,
        bool SurLaPorte,
        bool NousAvonsLaMain,
        IReadOnlyList<Aide> Aides,
        IReadOnlyList<Aide> ActionsDeLaLigne,
        string Titre,
        string EtiquetteReplay,
        string SurtitrePodium,
        string SurtitreClassement,
        IReadOnlyList<string> Ordinaux,
        string Defier,
        string MaPlace,
        string SuivreMot,
        string SuiviMot,
        bool SuitLaLigne,
        string GlypheDefier,
        string GlypheSuivre,
        IReadOnlyList<Evenement>? Evenements = null,
        string Rejoindre = "",
        string GlypheRejoindre = "",
        string Attente = "",
        string AttenteTitre = "",
        string AttenteDetail = "",
        IReadOnlySet<long>? ReplaysEnPreparation = null,
        IReadOnlyDictionary<string, int>? RangsPrecedents = null,
        /// <summary>Le pseudo du joueur de cette borne, affiche en bas a droite. Vide : rien.</summary>
        string Pseudo = "",
        /// <summary>La liaison avec NelfePlay : pastille verte devant le pseudo, rouge sans liaison.</summary>
        bool EnLigne = false,
        /// <summary>Le defi que le bouton lance (« 1CC », « 1CC LIVE », « 1CC MULTI »), a cote de CHALLENGE.</summary>
        string DefierMode = "",
        /// <summary>La regle de chaque onglet, dans un petit cadre arrondi (« 1CC », « 1CC MULTI ») ; vide : aucune.</summary>
        IReadOnlyList<string>? Pastilles = null,
        /// <summary>Ni surtitre PODIUM, ni coupe, ni rang en gras : les parties du joueur (MES RECORDS).</summary>
        bool SansPodium = false)
    {
        public string NativeRom { get; init; } = "";
        internal NativePanelKeys NativeKeys { get; init; } = new();
    }

    private Contenu _contenu = new("", Array.Empty<string>(), 0, Array.Empty<LeaderboardClient.Ligne>(), 0, "", true, false,
        Array.Empty<Aide>(), Array.Empty<Aide>(), "", "", "", "", Array.Empty<string>(),
        "", "", "", "", false, "", "");

    // ── Ouvrir, montrer, fermer ──────────────────────────────────────────────

    public void Ouvrir(EsMenuStyle style, Contenu contenu) => OuvrirAvec(style, contenu, null);

    private void OuvrirAvec(EsMenuStyle style, Contenu contenu, ContenuMultiplayer? multiplayer, ContenuDefis? defis = null)
    {
        lock (_gate)
        {
            _style = style;
            _contenu = contenu;
            _multiplayer = multiplayer;
            _defis = defis;
            _noir = false;
            _dernierGeste = DateTime.UtcNow;
            Affiche = true;
            if (ChoosePresentationLocked())
                return;
        }
        ShowWindowsPanel();
    }

    private void ShowWindowsPanel()
    {
        lock (_gate)
        {
            if (!Affiche || _presentationOwner is not null) return;
            var style = _style;
            var multiplayer = _multiplayer;
            if (_glyphes is null)
            {
                _glyphes = new EsGlyphCache(style, _logger);
                _glyphes.Pret += () => _forme?.Rafraichir();   // un glyphe pret : on redessine
            }
            ChargerLesPolices(style);
            // Jamais rouvrir en plein ecran d'attente ; le resultat MULTIPLAYER, lui, prend tout l'ecran (23/10).
            _forme?.SEtendre(multiplayer?.PleinEcran == true || _contenu.Attente.Length > 0);

            if (_fil is null)
            {
                _fil = new Thread(Boucle) { IsBackground = true, Name = "leaderboard-overlay" };
                _fil.SetApartmentState(ApartmentState.STA);
                _fil.Start();
            }
        }
        // Sans cela, la fenetre n'apparaissait qu'au prochain tour du minuteur : jusqu'a une
        // demi-seconde d'attente apres que tout etait pret.
        _forme?.Paraitre();
        if (LireMultiplayer()?.PleinEcran == true)
        {
            // L'ecran de fin sort du noir (retour du user du 23/10), celui du fondu de fin de partie s'il est la.
            _forme?.SortirDuNoir();
        }
    }

    /// <summary>
    /// LE FONDU AU NOIR DE FIN DE PARTIE (retour du user du 23/10) : le noir monte sur l'image du jeu juste avant que
    /// RetroArch se ferme ; l'ecran de fin en sortira. Rien si un panneau est deja la ou si la fenetre n'existe pas
    /// encore. Un voile que rien ne vient remplacer s'en va de lui-meme au bout de 30 s. Vrai si le fondu part.
    /// </summary>
    public bool FonduAuNoir(EsMenuStyle style, TimeSpan duree)
    {
        Panneau? forme;
        lock (_gate)
        {
            forme = _forme;
            if (Affiche || forme is null)
            {
                return false;
            }

            _style = style;
            _noir = true;
            _multiplayer = null;
            _defis = null;
            _dernierGeste = DateTime.UtcNow;
            Affiche = true;
        }

        forme.FonduAuNoir(duree);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            bool encore;
            lock (_gate)
            {
                encore = _noir && Affiche;
            }

            if (encore)
            {
                _logger.LogInformation("MULTIPLAYER : le voile de fin de partie n'a pas ete remplace en 30 s, il s'en va.");
                Fermer();
            }
        });
        return true;
    }

    public void Montrer(Contenu contenu)
    {
        lock (_gate)
        {
            _contenu = contenu;
            RefreshNativePresentation();
            _dernierGeste = DateTime.UtcNow;
        }
        _forme?.Rafraichir();
    }

    public void Fermer()
    {
        lock (_gate)
        {
            if (!Affiche) return;
            CancelPresentationLocked();
            Affiche = false;
        }
        if (ANousLaMain) RendreLeFocus("fermeture");
        _forme?.Cacher();
        _forme?.SEtendre(false);
        lock (_gate)
        {
            _contenu = _contenu with { Attente = "", AttenteTitre = "", AttenteDetail = "" };
            _progressionDAttente = null;
            _multiplayer = null;
            _defis = null;
            _noir = false;
        }
    }

    /// <summary>
    /// Fermer parce qu'un jeu demarre : on ne rend PAS la main a EmulationStation, c'est
    /// l'emulateur qui la prend. Refocaliser ES ici volerait le premier plan a RetroArch.
    /// </summary>
    public void FermerPourLeJeu()
    {
        lock (_gate)
        {
            if (!Affiche) return;
            CancelPresentationLocked();
            Affiche = false;
            _contenu = _contenu with { Attente = "", AttenteTitre = "", AttenteDetail = "" };
            _progressionDAttente = null;
            _multiplayer = null;
            _defis = null;
            _noir = false;
        }
        ANousLaMain = false;
        _forme?.RefuserLActivation();
        _forme?.Cacher();
        _forme?.SEtendre(false);
    }

    /// <summary>Les etapes du lancement que la boite d'attente montre sous elle (la barre discrete, 13/11) ; null, pas de barre.</summary>
    private ProgressionDuLancement? _progressionDAttente;

    /// <summary>La boite d'attente est-elle a l'ecran ?</summary>
    public bool EnAttente
    {
        get { lock (_gate) return Affiche && _contenu.Attente.Length > 0; }
    }

    /// <summary>
    /// L'attente d'un replay : la boite « WORKING… » d'ES, plein ecran floute. Le panneau
    /// s'etend a tout l'ecran d'ES le temps que le jeu demarre.
    /// </summary>
    public void Attendre(string message, string titre = "", string detail = "", ProgressionDuLancement? progression = null)
    {
        lock (_gate)
        {
            _contenu = _contenu with { Attente = message, AttenteTitre = titre, AttenteDetail = detail };
            _progressionDAttente = progression;
            if (NativeOwnsInput) ChoosePresentationLocked(forceWindows: true);
            _dernierGeste = DateTime.UtcNow;
        }
        _forme?.SEtendre(true);
    }

    /// <summary>Prend la manette. Faux si Windows a refuse : on ne fait alors rien croire.</summary>
    public bool PrendreLeFocus()
    {
        lock (_gate)
        {
            if (_presentationOwner is { } owner)
            {
                // A result may request the controller while its native support is still being checked.
                if (_multiplayer?.Fin is not null) owner.WantsFocus = true;
                return ANousLaMain;
            }
            if (NativeOwnsInput) return ANousLaMain;
        }
        var forme = _forme;
        if (forme is null || !Affiche) return false;
        var pris = forme.Imposer();
        ANousLaMain = pris;
        _dernierGeste = DateTime.UtcNow;
        if (!pris) _logger.LogWarning("Classement : le premier plan a ete refuse, ES garde la main.");
        return pris;
    }

    internal bool CederLaPresentationAuLancement(string room, IntPtr frontend, int pid)
        => _forme?.CederLaPresentationAuLancement(room, frontend, pid) == true;

    internal static bool PeutCederLaPresentation(bool active, bool visible, string? presentedRoom, string requestedRoom, IntPtr foreground, IntPtr overlay)
        => active && visible && !string.IsNullOrEmpty(presentedRoom) && presentedRoom == requestedRoom && overlay != IntPtr.Zero && foreground == overlay;

    /// <summary>Rend la manette a EmulationStation. Verifie, et reessaye.</summary>
    public bool RendreLeFocus(string contexte = "geste")
    {
        lock (_gate)
        {
            ANousLaMain = false;
            if (_presentationOwner is { } owner) owner.WantsFocus = false;
            _classicFocusPending = null;
            if (NativeOwnsInput) return true;
        }
        _forme?.RefuserLActivation();
        for (var essai = 0; essai < 3; essai++)
        {
            var r = EmulatorForeground.FocusEmulationStationDetail();
            if (r.Ok)
            {
                // UNE ligne par retour (04/12, la « saute » a la fermeture) : le chemin pris, les essais, la duree, et l'ordre reel : le premier
                // plan est rendu PENDANT que le panneau est encore dessine (« fermeture »), il se cache juste apres, sans recomposition a vide.
                _logger.LogInformation("Classement : premier plan rendu a EmulationStation ({Chemin}), {Essais} essai(s), {Ms} ms, tour {Tour}/3, contexte {Contexte}, panneau {Etat}",
                    r.Chemin, r.Essais, r.Ms, essai + 1, contexte, contexte == "fermeture" ? "encore dessine, cache apres" : Affiche ? "affiche" : "cache");
                return true;
            }

            Thread.Sleep(120);
        }
        _logger.LogError("Classement : EmulationStation n'a pas repris le premier plan. Le joueur peut se retrouver sans controle.");
        return false;
    }

    /// <summary>
    /// Le panneau est-il la fenetre active ?
    ///
    /// Sert a le fermer quand le joueur est parti ailleurs : notre fenetre est topmost, elle
    /// resterait sinon par-dessus l'application suivante, et l'etat du modele ne reviendrait
    /// jamais a « ferme » -- ce qui rendait l'appui long definitivement sourd (borne du
    /// 2026-09-24 : panneau ouvert a 16:59:44, plus une seule ouverture jusqu'a 18:06).
    /// </summary>
    public bool EstAuPremierPlan()
    {
        var h = _handle;
        return h != IntPtr.Zero && GetForegroundWindow() == h;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static extern uint ProcessusDeLaFenetre(IntPtr fenetre, out uint pid);

    /// <summary>Le programme dont la fenetre a le premier plan (« nous » si c'est le panneau), pour le journal.</summary>
    public string QuiALePremierPlan()
    {
        var devant = GetForegroundWindow();
        if (devant == IntPtr.Zero) return "personne";
        if (devant == _handle) return "nous";
        try
        {
            _ = ProcessusDeLaFenetre(devant, out var pid);
            using var p = Process.GetProcessById((int) pid);
            return p.ProcessName;
        }
        catch (Exception)
        {
            return "?";
        }
    }

    /// <summary>Le handle de la fenetre, retenu a sa creation.</summary>
    private IntPtr _handle;

    /// <summary>Tests : une page affichee, la manette prise, le dernier geste a cette heure (aucune fenetre n'est creee).</summary>
    internal void SimulerUnePageTenue(DateTime dernierGeste)
    {
        lock (_gate)
        {
            Affiche = true;
            _dernierGeste = dernierGeste;
        }
        ANousLaMain = true;
    }

    public bool TropLongSilence()
    {
        if (NativeOwnsInput || !ANousLaMain) return false;
        if (DateTime.UtcNow - _dernierGeste < SilenceMax) return false;
        _logger.LogInformation("Classement : {Secondes} s sans geste, on rend la main a EmulationStation.", (int) SilenceMax.TotalSeconds);
        return true;
    }

    /// <summary>Les polices du theme, chargees une fois. Sans elles, la police systeme.</summary>
    // GDI+ enumerates private font families by name. Adding another face of Cabin does not
    // add a family, and adding Cabin after FontAwesome need not put Cabin last in the list.
    internal static FontFamily AjouterPoliceDeTheme(PrivateFontCollection catalogue, string chemin)
    {
        using var fichier = new PrivateFontCollection();
        fichier.AddFontFile(chemin);
        using var familleDuFichier = fichier.Families[0];
        var nom = familleDuFichier.Name;
        catalogue.AddFontFile(chemin);
        return catalogue.Families.First(famille => string.Equals(famille.Name, nom, StringComparison.OrdinalIgnoreCase));
    }

    private void ChargerLesPolices(EsMenuStyle style)
    {
        // Les pictogrammes de FontAwesome, la police d'icones d'ES elle-meme.
        if (_policeSymboles is null && style.ResourcesRoot.Length > 0)
        {
            var fa = Path.Combine(style.ResourcesRoot, "fontawesome-webfont.ttf");
            if (File.Exists(fa))
            {
                try
                {
                    _policeSymboles = AjouterPoliceDeTheme(_polices, fa);
                }
                catch (Exception ex) { _logger.LogDebug(ex, "Classement : FontAwesome illisible."); }
            }
        }
        foreach (var chemin in new[] { style.TitleFontPath, style.TextFontPath, style.GroupFontPath, style.SmallFontPath, style.FooterFontPath })
        {
            if (chemin.Length == 0 || _familles.ContainsKey(chemin)) continue;
            try
            {
                _familles[chemin] = AjouterPoliceDeTheme(_polices, chemin);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Classement : police {Police} illisible.", Path.GetFileName(chemin));
            }
        }
    }

    /// <summary>
    /// LA VEILLEUSE (30/10/2026, « mon ecran s'eteint comme s'il changeait de definition », Intel UHD) : ES plein ecran passe
    /// directement a l'ecran, et la premiere fenetre posee dessus oblige Windows a tout recomposer : l'ecran s'eteignait
    /// juste avant le panneau. Deux pixels noirs laisses dans un coin gardent cette composition en place, le panneau n'a
    /// plus de transition a provoquer. Essai sur la borne : plus de flash avec eux, le flash revient sans eux. Retiree
    /// pendant les parties : un jeu passe directement a l'ecran, sans une image de retard.
    /// </summary>
    private sealed class Veilleuse : Form
    {
        public Veilleuse()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            MinimumSize = Size.Empty;
            Size = new Size(2, 2);
            // Windows impose une taille minimale (16 pixels) : seuls deux se dessinent, rien ne deborde sur un ecran voisin.
            Region = new Region(new Rectangle(0, 0, 2, 2));
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WsExNoActivate = 0x08000000;
                const int WsExTopmost = 0x00000008;
                const int WsExToolWindow = 0x00000080;
                var p = base.CreateParams;
                p.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
                return p;
            }
        }
    }

    private Veilleuse? _veilleuse;
    private bool _veilleuseVoulue;

    /// <summary>La veilleuse ne se pose que sur ES a l'ecran, jamais pendant une partie ni la lecture d'un replay.</summary>
    internal static bool VeilleuseVoulue(bool activee, string? etat, bool esPresent, bool replayEnLecture)
        => activee && esPresent && !replayEnLecture && string.Equals(etat, "browsing", StringComparison.OrdinalIgnoreCase);

    public void PoserLaVeilleuse(bool voulue)
    {
        if (voulue == _veilleuseVoulue) return;
        var forme = _forme;
        if (forme is null || !forme.IsHandleCreated) return;
        _veilleuseVoulue = voulue;
        forme.BeginInvoke(() =>
        {
            if (!voulue)
            {
                _veilleuse?.Hide();
                return;
            }

            _veilleuse ??= new Veilleuse();
            var es = EmulatorForeground.FenetreDEmulationStation();
            var ecran = (es != IntPtr.Zero ? Screen.FromHandle(es) : Screen.PrimaryScreen)?.Bounds ?? Rectangle.Empty;
            _veilleuse.Bounds = new Rectangle(ecran.Right - 2, ecran.Bottom - 2, 2, 2);
            _veilleuse.Show();
        });
    }

    private void Boucle()
    {
        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            _forme = new Panneau(this);
            // La fenetre est creee ICI, cachee. Application.Run(forme) l'aurait MONTREE avant le
            // premier tic du minuteur qui la cache : le panneau vide clignotait a chaque
            // demarrage de l'API. Le handle suffit ; Show() viendra a la premiere ouverture.
            // Le handle est retenu ici, sur le fil de la fenetre : le relire depuis le chien de
            // garde forcerait une creation ou leverait selon l'etat de la forme.
            _handle = _forme.Handle;
            _forme.FormClosed += (_, _) => Application.ExitThread();
            Application.Run();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Classement : la fenetre du panneau s'est arretee.");
        }
    }

    private Contenu Lire()
    {
        lock (_gate) return _contenu;
    }

    private (EsMenuStyle Source, NelfePlayViewStyle Appearance, EsMenuStyle Result)? _menuStyleCache;

    private EsMenuStyle Style()
    {
        lock (_gate)
        {
            var viewId = _multiplayer?.NativeFamily ?? _defis?.ActiveThemeView ?? "world-scoring";
            var appearance = NelfePlayThemeViews.Get(viewId);
            if (ReferenceEquals(appearance, NelfePlayViewStyle.Empty)) return _style;
            if (_menuStyleCache is { } cached && ReferenceEquals(cached.Source, _style) &&
                ReferenceEquals(cached.Appearance, appearance)) return cached.Result;
            var result = _style with
            {
                UseMenuPresentation = appearance.Flag("menu", false),
                PanelWidthPercent = (int)appearance.Number("widthPercent", 0, 25, 75),
                TitleColor = appearance.Color("title", _style.TitleColor),
                GroupColor = appearance.Color("accent", _style.GroupColor),
                TextColor = appearance.Color("text", _style.TextColor)
            };
            _menuStyleCache = (_style, appearance, result);
            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate) { CancelPresentationLocked(); Affiche = false; }
        try { _forme?.Fermer(); } catch { }
        _glyphes?.Dispose();
        _polices.Dispose();
    }

    /// <summary>
    /// Le texte coupe pour tenir dans la largeur, termine par trois points (2026-10-04). GDI+
    /// coupait sur « … », que la police du theme n'a pas : chargee en police privee, elle n'a
    /// aucun repli, et le caractere sortait en carres (« PLAYER » suivi de trois cases).
    /// </summary>
    internal static string Couper(Graphics g, string texte, Font police, float largeur)
    {
        float Mesure(string t) => g.MeasureString(t, police, PointF.Empty, StringFormat.GenericTypographic).Width;
        if (texte.Length == 0 || Mesure(texte) <= largeur) return texte;
        for (var n = texte.Length - 1; n > 0; n--)
        {
            var coupe = texte[..n].TrimEnd() + "...";
            if (Mesure(coupe) <= largeur) return coupe;
        }
        return "...";
    }

    // ── La fenetre ───────────────────────────────────────────────────────────

    internal static int LargeurDuVolet(int ecran, float menuEs, int pourcentage)
    {
        var disponible = ecran - menuEs;
        var voulue = pourcentage > 0 ? ecran * (pourcentage / 100f) : disponible - ecran * 0.15f;
        return Math.Max(1, (int)Math.Min(voulue, disponible));
    }

    private sealed partial class Panneau : Form
    {
        private readonly LeaderboardOverlayService _service;
        private readonly System.Windows.Forms.Timer _minuteur;
        private readonly int _hauteurEcran;
        private readonly int _largeurEcran;
        /// <summary>La camera des onglets, comme ComponentTab : l'onglet courant reste visible.</summary>
        private float _cameraOnglets;
        private int _imageAttente;
        private int _imageSablier;

        /// <summary>
        /// LE FONDU (23/10) : la fenetre monte de transparente a opaque en <c>_montee</c> ms, noire ; puis le voile noir peint
        /// par-dessus le contenu (<c>_voile</c>, 0 a 255) s'efface en <c>_sortie</c> ms. Une seule horloge pour les deux.
        /// </summary>
        private readonly System.Windows.Forms.Timer _horlogeDuFondu = new() { Interval = 16 };
        private DateTime _debutDuFondu;
        private double _montee;
        private double _sortie;
        private int _voile;

        private const int MonteeAvantLEcranDeFin = 300;
        private const int SortieDuNoir = 500;

        /// <summary>
        /// LES DESSINS DE SURETE (2026-10-26, borne de falken) : un panneau qui ne se redessine plus apres son apparition
        /// ou son fondu reste invisible sur certaines machines (l'ecran de fin, le classement a l'appui long), et parait au
        /// premier geste qui le redessine ; le panneau d'attente, redessine toutes les 500 ms, se voit. On le redessine donc
        /// a chaque tour du minuteur pendant les premieres secondes.
        /// </summary>
        private const int DessinsDeSurete = 6;
        private int _dessinsRestants;

        private static bool AUnReplayEnPreparation(Contenu c)
            => (c.ReplaysEnPreparation is { Count: > 0 } attente
                && c.Lignes.Any(l => l.CestMoi && l.ReplayId is not { Length: > 0 } && attente.Contains(l.Valeur)))
               // MES RECORDS : le sablier d'une partie pas encore envoyee tourne aussi.
               || c.Lignes.Any(l => l.EnAttente);

        public Panneau(LeaderboardOverlayService service)
        {
            _service = service;
            var (ecranDEs, ecran, largeur) = EcranDEs();
            _hauteurEcran = ecran;
            _largeurEcran = largeur;

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            Opacity = 1d;
            // WinForms refuse une couleur de fond avec alpha : le fond translucide (242424D0 de
            // blurfx) se peint dans OnPaint, la propriete ne recoit que l'opaque.
            BackColor = Color.FromArgb(255, Teinte(service.Style().BackgroundColor));

            Bounds = service.LireMultiplayer() is { PleinEcran: true } || service.Lire().Attente.Length > 0
                ? ecranDEs
                : BornesDuVolet(ecranDEs);

            _minuteur = new System.Windows.Forms.Timer { Interval = 500 };
            _minuteur.Tick += (_, _) =>
            {
                if (!_service.Affiche || _service.HideClassicWindow) { Cacher(); return; }
                if (!Visible) Show();
                PasserDevant();
                _service.RestoreClassicFocus(this);
                var contenu = _service.Lire();
                // Le sablier tourne : attente d'un lancement, ou replay en cours d'envoi. Le
                // decompte MULTIPLAYER aussi : il se recalcule a chaque tour, entre deux sondages.
                if (contenu.Attente.Length > 0 || AUnReplayEnPreparation(contenu) || _service.LireMultiplayer()?.DecompteFinUtc is not null)
                {
                    _imageSablier++;
                    Invalidate();
                }
                else if (_dessinsRestants > 0)
                {
                    Invalidate();
                }
                if (_dessinsRestants > 0)
                {
                    _dessinsRestants--;
                }
            };
            _minuteur.Start();
            _horlogeDuFondu.Tick += (_, _) => AnimerLeFondu();
        }

        /// <summary>Le noir monte sur ce qui est a l'ecran (le jeu), plein ecran, sans prendre le premier plan.</summary>
        public void FonduAuNoir(TimeSpan duree)
        {
            if (!IsHandleCreated) return;
            BeginInvoke(() =>
            {
                var (ecran, _, _) = EcranDEs();
                Bounds = ecran;
                _voile = 255;
                _montee = Math.Max(1, duree.TotalMilliseconds);
                _sortie = 0;
                Opacity = 0;
                if (!Visible) Show();
                PasserDevant();
                _debutDuFondu = DateTime.UtcNow;
                _horlogeDuFondu.Start();
                Invalidate();
            });
        }

        /// <summary>
        /// L'ecran de fin sort du noir : tout de suite si le voile est deja la, sinon apres une courte montee au noir (on ne
        /// passe jamais d'ES a l'ecran de fin sans fondu).
        /// </summary>
        public void SortirDuNoir()
        {
            if (!IsHandleCreated) return;
            BeginInvoke(() =>
            {
                var dejaNoir = Visible && Opacity >= 0.99 && _voile == 255;
                _montee = dejaNoir ? 0 : MonteeAvantLEcranDeFin;
                _sortie = SortieDuNoir;
                if (!dejaNoir)
                {
                    _voile = 255;
                    Opacity = 0;
                }

                _debutDuFondu = DateTime.UtcNow;
                _horlogeDuFondu.Start();
                Invalidate();
            });
        }

        private void AnimerLeFondu()
        {
            var t = (DateTime.UtcNow - _debutDuFondu).TotalMilliseconds;
            if (_montee > 0 && t < _montee)
            {
                Opacity = t / _montee;
                _voile = 255;
            }
            else
            {
                Opacity = 1d;
                var apres = t - _montee;
                if (_sortie > 0)
                {
                    _voile = apres >= _sortie ? 0 : (int)Math.Round(255 * (1 - apres / _sortie));
                }

                if (_sortie <= 0 || apres >= _sortie)
                {
                    _horlogeDuFondu.Stop();
                    _dessinsRestants = DessinsDeSurete;
                }
            }

            Invalidate();
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WsExToolWindow = 0x00000080;
                var p = base.CreateParams;
                p.ExStyle |= WsExNoActivate | WsExToolWindow;
                return p;
            }
        }

        /// <summary>Le noir pur ne sert plus de trou vers le flou : le fond est un degrade opaque.</summary>
        private Color Opaque(Color c) => c;

        public void Rafraichir()
        {
            if (IsHandleCreated) BeginInvoke(Invalidate);
        }

        /// <summary>Se montrer immediatement, et passer devant.</summary>
        public void Paraitre()
        {
            if (!IsHandleCreated) return;
            BeginInvoke(() =>
            {
                if (!_service.Affiche || _service.HideClassicWindow) return;
                if (!Visible) Show();
                PasserDevant();
                _service.RestoreClassicFocus(this);
                Invalidate();
                _dessinsRestants = DessinsDeSurete;
                // OU EST LE PANNEAU (2026-10-17 : un joueur ne le voyait pas, ES en plein ecran comme sans bordure) : sa
                // place, l'ecran d'ES et s'il a ete trouve, le programme dont une fenetre passerait devant nous, et si le
                // compositeur de Windows nous masque (cloaking, 2026-10-26).
                try
                {
                    var es = EmulatorForeground.FenetreDEmulationStation();
                    var ecran = es != IntPtr.Zero ? Screen.FromHandle(es) : Screen.PrimaryScreen;
                    _service._logger.LogInformation(
                        "Classement : panneau a {Place} ; ES {Es} sur l'ecran {Ecran} {EcranPlace} ; devant nous : {Devant} ; masque par Windows : {Masque}.",
                        Bounds, es != IntPtr.Zero ? "trouve" : "introuvable (ecran principal)", ecran?.DeviceName, ecran?.Bounds,
                        QuiNousPasseDevant() ?? "personne", MasqueParLeCompositeur(Handle));
                }
                catch (Exception ex)
                {
                    _service._logger.LogDebug(ex, "Classement : place du panneau illisible.");
                }
                // Ce qui separe « ouvert » de « VISIBLE » : l'attente du fil de la fenetre, ou le
                // premier dessin. Mesure pour trancher (2026-09-30).
                if (_service._depuisLAppui is { } chrono)
                {
                    _service._logger.LogInformation("Classement : fenetre montree {Ms} ms apres l'appui.", chrono.ElapsedMilliseconds);
                }
            });
        }

        private Rectangle BornesDuVolet(Rectangle ecranDEs)
        {
            var style = _service.Style();
            // La largeur du menu de jeu d'ES (GuiGameOptions) : max(W/3, min(W/2, 33 x « S »)).
            // Il est colle au bord droit sur toute la hauteur ; nous, au bord gauche, mais on
            // s'arrete AU-DESSUS de la barre d'aide d'ES (HelpStyle : 0,9515 x H) pour ne jamais
            // cacher ses consignes.
            var tailleTexte = Math.Max(9, (int)(style.TextFontSize * Math.Min(_largeurEcran, _hauteurEcran)));
            float largeurDeS;
            using (var police = Police(style.TextFontPath, tailleTexte, FontStyle.Regular))
            using (var g = CreateGraphics())
            {
                // GuiGameOptions reserves 33 advances of S. GDI+ can include end padding
                // in an isolated glyph, so use the difference between successive runs.
                float Avance(string texte) => g.MeasureString(texte, police, PointF.Empty, StringFormat.GenericTypographic).Width;
                largeurDeS = MathF.Round(Avance("SS") - Avance("S"));
            }
            var largeurMenuEs = Math.Min(_largeurEcran * 0.5f, largeurDeS * 33f);
            largeurMenuEs = Math.Max(largeurMenuEs, _largeurEcran / 3f);
            var w = LargeurDuVolet(_largeurEcran, largeurMenuEs, style.PanelWidthPercent);
            return new Rectangle(ecranDEs.X, ecranDEs.Y, w, BasDuPanneau(_hauteurEcran));
        }

        /// <summary>Plein ecran (boite d'attente) ou le volet normal.</summary>
        public void SEtendre(bool pleinEcran)
        {
            if (!IsHandleCreated) return;
            BeginInvoke(() =>
            {
                var (ecran, _, _) = EcranDEs();
                Bounds = pleinEcran
                    ? ecran
                    : BornesDuVolet(ecran);
                Invalidate();
            });
        }

        public void Cacher()
        {
            if (IsHandleCreated) BeginInvoke(() =>
            {
                if (Visible) Hide();
                if (_voile != 0 || Opacity < 1d)
                {
                    _horlogeDuFondu.Stop();
                    _voile = 0;
                    Opacity = 1d;
                }
            });
        }

        public void Fermer()
        {
            if (IsHandleCreated) BeginInvoke(Close);
        }

        /// <summary>
        /// Le premier plan impose. PIEGE MESURE : une fenetre `WS_EX_NOACTIVATE` ne peut pas
        /// etre activee (Windows refuse en silence), d'ou le retrait du drapeau ici.
        /// </summary>
        public bool Imposer()
        {
            if (!IsHandleCreated) return false;
            var ok = false;
            Invoke(() =>
            {
                SetWindowLong(Handle, GwlExStyle, GetWindowLong(Handle, GwlExStyle) & ~WsExNoActivate);
                var devant = GetForegroundWindow();
                var filDevant = devant == IntPtr.Zero ? 0u : GetWindowThreadProcessId(devant, out _);
                var monFil = GetCurrentThreadId();
                var attache = filDevant != 0 && filDevant != monFil && AttachThreadInput(filDevant, monFil, true);
                try
                {
                    BringWindowToTop(Handle);
                    SetForegroundWindow(Handle);
                }
                finally
                {
                    if (attache) AttachThreadInput(filDevant, monFil, false);
                }
                ok = GetForegroundWindow() == Handle;
            });
            return ok;
        }

        public bool CederLaPresentationAuLancement(string room, IntPtr frontend, int pid)
        {
            if (!IsHandleCreated || frontend == IntPtr.Zero) return false;
            var rendu = false;
            Invoke(() =>
            {
                ProcessusDeLaFenetre(frontend, out var owner);
                if (pid <= 0 || owner != (uint)pid || !PeutCederLaPresentation(_service.ANousLaMain, _service.Affiche,
                    _service.LireMultiplayer()?.Lancement?.Cle, room, GetForegroundWindow(), Handle)) return;
                if (!SetForegroundWindow(frontend) || GetForegroundWindow() != frontend) return;
                SetWindowLong(Handle, GwlExStyle, GetWindowLong(Handle, GwlExStyle) | WsExNoActivate);
                _service.ANousLaMain = false;
                rendu = true;
            });
            return rendu;
        }

        /// <summary>Le panneau redevient inactivable : il ne prendra plus le focus par accident.</summary>
        public void RefuserLActivation()
        {
            if (!IsHandleCreated) return;
            Invoke(() => SetWindowLong(Handle, GwlExStyle, GetWindowLong(Handle, GwlExStyle) | WsExNoActivate));
        }

        /// <summary>
        /// Rester devant, sans clignoter.
        ///
        /// MESURE : apres avoir ete cachee puis remontree, la fenetre garde le BIT
        /// WS_EX_TOPMOST mais perd sa PLACE dans la bande topmost - elle se retrouve sous
        /// EmulationStation. Le bit de style ne prouve donc rien ; seule une position mesuree
        /// le fait. Une reaffirmation simple de HWND_TOPMOST est idempotente et ne clignote
        /// pas ; la bascule NOTOPMOST -> TOPMOST, elle, fait clignoter l'ecran face a un
        /// emulateur plein ecran, donc on ne la garde que pour le cas ou l'on est REELLEMENT
        /// passe derriere la fenetre d'un autre processus.
        /// </summary>
        private void PasserDevant()
        {
            SetWindowPos(Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize);
            if (!QuelquUnNousPasseDevant()) return;
            SetWindowPos(Handle, HwndNoTopmost, Left, Top, Width, Height, SwpNoActivate);
            SetWindowPos(Handle, HwndTopmost, Left, Top, Width, Height, SwpNoActivate | SwpShowWindow);
        }

        /// <summary>Une fenetre visible d'un AUTRE processus se trouve-t-elle au-dessus de nous ?</summary>
        private bool QuelquUnNousPasseDevant() => PidDevantNous() != 0;

        /// <summary>
        /// MESURE DU 25/10 (l'ecran s'eteignait a chaque ouverture du panneau MULTIPLAYER) : tout en haut de la bande
        /// topmost vit une fenetre d'aide de l'Explorateur (ThumbnailDeviceHelperWnd, 1 x 1 pixel en 0,0), « visible ».
        /// Elle passait toujours devant nous, et la bascule NOTOPMOST -> TOPMOST qui suivait faisait clignoter l'ecran face a
        /// ES en plein ecran. Ne compte donc qu'une fenetre qui RECOUVRE vraiment le panneau (16 x 16 pixels au moins).
        /// </summary>
        private uint PidDevantNous()
        {
            var moi = GetCurrentProcessId();
            var nous = Bounds;
            for (var h = GetWindow(Handle, GwHwndPrev); h != IntPtr.Zero; h = GetWindow(h, GwHwndPrev))
            {
                if (!IsWindowVisible(h) || !GetWindowRect(h, out var r)) continue;
                var commun = Rectangle.Intersect(nous, Rectangle.FromLTRB(r.Gauche, r.Haut, r.Droite, r.Bas));
                if (commun.Width < 16 || commun.Height < 16) continue;
                GetWindowThreadProcessId(h, out var pid);
                if (pid != moi) return pid;
            }
            return 0;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

        /// <summary>
        /// Si le compositeur de Windows masque la fenetre (DWMWA_CLOAKED) : « non », ou la raison (l'application, le
        /// bureau de Windows, une fenetre parente), ou « ? » si Windows ne le dit pas.
        /// </summary>
        private static string MasqueParLeCompositeur(IntPtr fenetre)
        {
            try
            {
                if (DwmGetWindowAttribute(fenetre, 14, out var raison, sizeof(int)) != 0) return "?";
                return raison switch
                {
                    0 => "non",
                    1 => "oui (application)",
                    2 => "oui (bureau de Windows)",
                    4 => "oui (fenetre parente)",
                    _ => "oui (" + raison + ")",
                };
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>Le programme dont une fenetre visible passe devant le panneau, ou null.</summary>
        private string? QuiNousPasseDevant()
        {
            var pid = PidDevantNous();
            if (pid == 0) return null;
            try
            {
                using var p = Process.GetProcessById((int) pid);
                return p.ProcessName;
            }
            catch (Exception)
            {
                return "pid " + pid;
            }
        }

        /// <summary>
        /// Ou s'arrete le panneau. La barre d'aide d'ES commence a 0,9515 x H (HelpStyle) : on
        /// s'arrete AU-DESSUS, en laissant de l'air, sinon les deux lignes d'aide se touchent
        /// et le panneau a l'air de deborder sur celle d'ES.
        /// </summary>
        private static int BasDuPanneau(int hauteurEcran) => (int) (hauteurEcran * (0.9515f - 0.022f));

        /// <summary>L'ecran QUI PORTE ES, et ses dimensions.</summary>
        private static (Rectangle Ecran, int Hauteur, int Largeur) EcranDEs()
        {
            var ecran = Screen.PrimaryScreen;
            try
            {
                var h = EmulatorForeground.FenetreDEmulationStation();
                if (h != IntPtr.Zero) ecran = Screen.FromHandle(h);
            }
            catch { }
            var b = ecran?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            return (b, b.Height, b.Width);
        }

        private static Color Teinte(string hex, int alpha = 255)
        {
            var (r, g, b, a) = EsMenuStyle.Couleur(hex, alpha);
            return Color.FromArgb(a, r, g, b);
        }

        // ── Le dessin, aux mesures d'ES ──────────────────────────────────────
        //
        // Tout vient de la source d'ES, pas d'un jugement d'oeil :
        //   MenuComponent : titre en gras, CENTRE, TITLE_VERT_PADDING = 0,0637 x hauteur ;
        //   ComponentTab  : onglets en police d'entree, marge 0,015 x LARGEUR de chaque cote,
        //                   bloc degrade pleine hauteur quand ils ont le focus, SOULIGNEMENT de
        //                   0,0025 x largeur sinon, separateurs d'1 px, texte choisi en couleur
        //                   de titre ;
        //   ComponentList : lignes hautes de 1,5 x la taille de police, barre de selection
        //                   pleine largeur en degrade horizontal, texte choisi en selectedColor,
        //                   la valeur ou l'action a DROITE de la ligne ;
        //   ComponentGrid : une bordure d'1 px (menugrid) sous l'en-tete et sous les onglets.

        protected override void OnPaint(PaintEventArgs e)
        {
            var s = _service.Style();
            var c = _service.Lire();
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // FreeType chez ES : anticrenelage en niveaux de gris, pas de hinting, glyphes
            // filtres. ClearType « grid fit » epaissit et durcit tout ; AntiAlias s'en approche.
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;

            // Les tailles d'un theme sont des FRACTIONS DE LA HAUTEUR D'ECRAN, pas des pixels.
            float Taille(double fraction) => (float) Math.Max(9, fraction * _hauteurEcran);
            var tailleTitre = Taille(s.TitleFontSize);
            var tailleTexte = Taille(s.TextFontSize);
            var taillePetite = Taille(s.SmallFontSize);
            var taillePied = Taille(s.FooterFontSize);
            var tailleGroupe = Taille(s.GroupFontSize);
            using var policeGroupe = Police(s.GroupFontPath, tailleGroupe, FontStyle.Bold);
            using var policeGras = Police(s.GroupFontPath.Length > 0 ? s.GroupFontPath : s.TitleFontPath, tailleTexte, FontStyle.Bold);
            using var policeTitre = Police(s.TitleFontPath, tailleTitre, FontStyle.Bold);
            using var policeTexte = Police(s.TextFontPath, tailleTexte, FontStyle.Regular);
            using var policePetite = Police(s.SmallFontPath, taillePetite, FontStyle.Regular);
            using var policePied = Police(s.FooterFontPath, taillePied, FontStyle.Regular);

            if (_service._depuisLAppui is { } chrono)
            {
                _service._logger.LogInformation("Classement : panneau VISIBLE {Ms} ms apres l'appui.", chrono.ElapsedMilliseconds);
                _service._depuisLAppui = null;
            }

            // Le voile de fin de partie seul : du noir, rien d'autre.
            bool noir;
            lock (_service._gate) noir = _service._noir;
            if (noir)
            {
                g.Clear(Color.Black);
                return;
            }

            DessinerLeCadre(g);

            // MULTIPLAYER (lot M3) : la meme fenetre, un autre contenu.
            if (_service.LireMultiplayer() is { } multiplayer && c.Attente.Length == 0)
            {
                DessinerLeMultiplayer(g, multiplayer, c, s, policeTitre, policeTexte, policePetite, policeGras, policePied,
                    tailleTitre, tailleTexte, taillePetite, taillePied);
                // Le vocal Discord (lot B) : la fenetre en direct seulement, jamais les apercus ni les cartes du film.
                if (_service.VocalEnDirect?.Invoke() is { } voix)
                {
                    DessinerLeVocal(g, voix, policePetite, taillePetite);
                }
                if (_voile > 0)
                {
                    using var voile = new SolidBrush(Color.FromArgb(_voile, 0, 0, 0));
                    g.FillRectangle(voile, ClientRectangle);
                }

                return;
            }

            // Le panneau des defis (lot P5) : la meme fenetre, un troisieme contenu.
            if (_service.LireDefis() is { } defis && c.Attente.Length == 0)
            {
                DessinerLesDefis(g, defis, c, s, policeTitre, policeTexte, policePetite, policeGras, policeGroupe, policePied,
                    tailleTitre, tailleTexte, taillePetite, tailleGroupe, taillePied);
                return;
            }

            if (c.Attente.Length > 0)
            {
                DessinerLAttente(g, c, s, policeTexte, tailleTexte);
                return;
            }

            // Le logo de la marque, a la hauteur du titre et jamais plus large que les trois
            // quarts du panneau : « WORLD SCORING » doit rester lisible sans deborder.
            Image? LogoDeLaMarque(float hauteurTitre)
            {
                var chemin = Path.Combine(RetroBatPaths.ThemeResourcesRoot, "images", "nelfeplay-worldscoring.png");
                if (!File.Exists(chemin))
                {
                    return null;
                }

                // Un cran plus grand qu'avant (1,45) : la marque tient le titre a elle seule, et
                // la garde de largeur ci-dessous l'empeche de deborder sur un panneau etroit.
                var hauteur = (int) Math.Round(hauteurTitre * 1.75f);
                var image = _service._glyphes?.Glyphe(chemin, hauteur);
                if (image is null)
                {
                    return null;
                }

                return image.Width <= Width * 0.75f
                    ? image
                    : _service._glyphes?.Glyphe(chemin, (int) Math.Round(hauteur * (Width * 0.75f) / image.Width));
            }

            // Le titre : centre, gras, en majuscules, avec l'aeration d'ES (TITLE_VERT_PADDING).
            var hauteurTitre = tailleTitre * 1.5f;
            var y = _hauteurEcran * 0.0637f - hauteurTitre / 2f;
            using (var encre = new SolidBrush(Teinte(s.TitleColor)))
            using (var centre = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.Character })
            {
                // La marque World Scoring tient le titre a elle seule : c'est la plateforme qui
                // parle ici, a cote du jeu qu'ES presente. Le mot « Classement » ne revient
                // qu'en repli, si le logo n'est pas installe sur cette borne.
                var marque = s.UseMenuPresentation ? null : LogoDeLaMarque(hauteurTitre);
                if (marque is not null)
                {
                    // Un peu plus haut que le centre de la bande : agrandi, le logo descendait
                    // vers la premiere ligne du classement et la serrait.
                    g.DrawImage(marque, (Width - marque.Width) / 2f,
                        y + (hauteurTitre - marque.Height) / 2f - hauteurTitre * 0.22f,
                        marque.Width, marque.Height);
                }
                else
                {
                    var titre = c.Titre.ToUpperInvariant();
                    var largeurTitre = g.MeasureString(titre, policeTitre, PointF.Empty, StringFormat.GenericTypographic).Width;
                    var logo = s.UseMenuPresentation ? null : _service._glyphes?.Glyphe("nelfeplay", (int) (tailleTitre * 1.15f));
                    var largeurLogo = logo is null ? 0 : logo.Width + tailleTitre * 0.45f;
                    var x = (Width - largeurTitre - largeurLogo) / 2f;
                    if (logo is not null)
                    {
                        g.DrawImage(logo, x, y + (hauteurTitre - logo.Height) / 2f, logo.Width, logo.Height);
                        x += largeurLogo;
                    }
                    g.DrawString(titre, policeTitre, encre, new RectangleF(x, y, largeurTitre + 4, hauteurTitre), centre);
                }
            }
            y = _hauteurEcran * 0.0637f * 2f - hauteurTitre / 2f;
            Bordure(g, s, y);

            y = DessinerLesOnglets(g, c, s, policeTexte, tailleTexte, y);

            // La barre d'actions, puis la ligne d'aide : deux rangees en bas du panneau.
            var basDeLAide = Height - taillePied * 1.5f - tailleTexte * 1.9f - _hauteurEcran * 0.012f;
            if (c.Evenements is { Count: > 0 } evenements)
            {
                DessinerLesEvenements(g, c, s, evenements, policeTexte, policePetite, policeGras, tailleTexte, y, basDeLAide);
            }
            else if (c.Lignes.Count == 0)
            {
                // Le message d'attente ou d'absence, en entree de menu ordinaire.
                using var encre = new SolidBrush(Teinte(s.TextColor));
                using var gauche = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
                g.DrawString(c.Message.ToUpperInvariant(), policeTexte, encre,
                    new RectangleF(10f, y, Width, tailleTexte * 1.5f), gauche);
            }
            else
            {
                DessinerLesLignes(g, c, s, policeTexte, policePetite, policeGroupe, policeGras, tailleTexte, tailleGroupe, y, basDeLAide);
            }

            DessinerLaBarre(g, c, s, policeTexte, policePetite, tailleTexte, basDeLAide);
            DessinerLAide(g, c, s, policePied, taillePied, basDeLAide + tailleTexte * 1.9f);
        }

        /// <summary>
        /// Le fond du menu. ES pose un nine-patch (frame.png) TEINTE de la couleur de fond, ce
        /// qui le rend invisible sur carbon : un aplat de cette couleur est exactement ce que
        /// l'oeil voit. Le dessiner sans teinte donnait des bords blancs.
        /// </summary>
        /// <summary>
        /// Le fond : un degrade vertical, du presque noir en haut vers le gris du menu d'ES en
        /// bas. Les deux teintes viennent du theme (menubg), assombrie puis telle quelle, pour
        /// que le panneau reste de la meme famille que le menu d'en face.
        /// </summary>
        private void DessinerLeCadre(Graphics g)
        {
            var style = _service.Style();
            if (style.UseMenuPresentation)
            {
                g.Clear(Color.FromArgb(255, Teinte(style.BackgroundColor)));
                return;
            }
            var (r, v, b, _) = EsMenuStyle.Couleur(style.BackgroundColor);
            Color Teintee(double facteur) => Color.FromArgb(255,
                Math.Clamp((int) (r * facteur), 0, 255), Math.Clamp((int) (v * facteur), 0, 255), Math.Clamp((int) (b * facteur), 0, 255));

            // Le gris du menu au centre, le noir aux deux bords : le panneau ne devient JAMAIS
            // plus clair que le menu d'ES en face, et il se fond dans l'ecran en haut et en bas.
            var sombre = Teintee(0.22);
            var zone = new Rectangle(0, 0, Math.Max(1, Width), Math.Max(1, Height));
            using var degrade = new LinearGradientBrush(zone, sombre, sombre, LinearGradientMode.Vertical);
            degrade.InterpolationColors = new ColorBlend
            {
                Colors = new[] { sombre, Teintee(1.0), sombre },
                Positions = new[] { 0f, 0.45f, 1f },
            };
            var avant = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            g.FillRectangle(degrade, zone);
            g.SmoothingMode = avant;
        }


        /// <summary>
        /// La boite d'attente d'ES (BusyComponent) : un cadre aux couleurs du menu, centre,
        /// le spinner busy_0..3 qui tourne, et le message en entree de menu.
        /// </summary>
        private void DessinerLAttente(Graphics g, Contenu c, EsMenuStyle s, Font police, float taille)
        {
            var texte = c.Attente.ToUpperInvariant();
            var largeurTexte = g.MeasureString(texte, police, PointF.Empty, StringFormat.GenericTypographic).Width;
            var hauteur = taille * 2.2f;
            var icone = _service._glyphes?.Glyphe("busy_" + (_imageAttente % 4), (int) (taille * 1.1f), Teinte(s.TextColor));
            var largeurIcone = icone?.Width ?? 0;
            var marge = taille * 1.2f;
            var largeur = marge + largeurIcone + (largeurIcone > 0 ? taille * 0.6f : 0) + largeurTexte + marge;
            var zone = new RectangleF((Width - largeur) / 2f, (Height - hauteur) / 2f, largeur, hauteur);

            // Le rappel du DEFI au-dessus de la boite : le mot, puis l'objectif. Le joueur sait ce
            // qu'il va jouer pendant que l'emulateur demarre.
            if (c.AttenteTitre.Length > 0)
            {
                // Un nom long (« Street Fighter II' Champion Edition ») tient sur la largeur : la police se reduit, jamais
                // sous la taille du texte courant (vu le 22/10 : le nom etait coupe a « CHAMPION »).
                var titreAffiche = c.AttenteTitre.ToUpperInvariant();
                var tailleTitre = taille * 1.6f;
                using (var essai = new Font(police.FontFamily, tailleTitre, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    var mesure = g.MeasureString(titreAffiche, essai, PointF.Empty, StringFormat.GenericTypographic).Width;
                    if (mesure > Width * 0.94f)
                    {
                        tailleTitre = Math.Max(taille, tailleTitre * Width * 0.94f / mesure);
                    }
                }

                using var policeTitre = new Font(police.FontFamily, tailleTitre, FontStyle.Bold, GraphicsUnit.Pixel);
                using var enBas = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Far };
                using var encreTitre = new SolidBrush(Teinte(s.GroupColor));
                using var encreDetail = new SolidBrush(Teinte(s.TitleColor));
                var yDetail = zone.Y - taille * 1.2f;
                if (c.AttenteDetail.Length > 0)
                {
                    g.DrawString(c.AttenteDetail.ToUpperInvariant(), police, encreDetail, new RectangleF(0, yDetail - taille * 1.6f, Width, taille * 1.6f), enBas);
                    yDetail -= taille * 1.9f;
                }
                g.DrawString(titreAffiche, policeTitre, encreTitre, new RectangleF(0, yDetail - taille * 2.2f, Width, taille * 2.2f), enBas);
            }

            using (var fond = new SolidBrush(Color.FromArgb(255, Teinte(s.BackgroundColor))))
            using (var chemin = Arrondi(zone, (float) Math.Clamp(s.ButtonCornerSize * _hauteurEcran / 1080d, 4, 24)))
            {
                g.FillPath(fond, chemin);
            }
            var x = zone.X + marge;
            if (icone is not null)
            {
                g.DrawImage(icone, x, zone.Y + (hauteur - icone.Height) / 2f, icone.Width, icone.Height);
                x += icone.Width + taille * 0.6f;
            }
            using var encre = new SolidBrush(Teinte(s.TextColor));
            using var centre = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
            g.DrawString(texte, police, encre, new RectangleF(x, zone.Y, largeurTexte + 4, hauteur), centre);
            _imageAttente++;

            // La barre discrete sous la boite (13/11) : la meme que celle des ecrans de lancement, aux couleurs du menu d'ES.
            ProgressionDuLancement? progression;
            lock (_service._gate) progression = _service._progressionDAttente;
            if (progression is not null)
            {
                var largeurBarre = Math.Max(zone.Width, taille * 22);
                var hauteurPolice = Math.Max(11f, taille * 0.62f);
                using var policeBarre = new Font(police.FontFamily, hauteurPolice, FontStyle.Bold, GraphicsUnit.Pixel);
                var epaisseur = Math.Max(2f, taille * 0.14f);
                var ligne = new RectangleF((Width - largeurBarre) / 2f, zone.Bottom + taille * 0.9f, largeurBarre, hauteurPolice * 1.25f + taille * 0.5f + epaisseur);
                var teintes = new BarreDeLancement.Teintes(Teinte(s.TextColor), Color.FromArgb(60, Teinte(s.TextColor)), Teinte(s.SelectorColor),
                    Color.FromArgb(229, 83, 75));
                var vue = progression.Lire();
                BarreDeLancement.Dessiner(g, vue, vue.Part, ligne, policeBarre, teintes, 1, _imageAttente * 0.5,
                    epaisseur, Math.Max(1f, taille * 0.08f));
            }
        }

        /// <summary>La bordure d'une grille d'ES : 1 px, couleur menugrid. Transparente = rien.</summary>
        private void Bordure(Graphics g, EsMenuStyle s, float y)
            => Aplat(g, Teinte(s.GridSeparatorColor), new RectangleF(0, y, Width, 1f));

        /// <summary>
        /// La rangee d'onglets, comme ComponentTab la dessine. Elle prend TOUTE la largeur du
        /// panneau ; chaque onglet a sa largeur de texte plus les marges d'ES. Quand les onglets
        /// ont le focus, l'onglet courant porte le bloc degrade pleine hauteur ; sinon, le
        /// soulignement. Le texte choisi passe en couleur de titre.
        /// </summary>
        private float DessinerLesOnglets(Graphics g, Contenu c, EsMenuStyle s, Font police, float taille, float y)
        {
            var hauteur = taille * 1.5f;
            var margeOnglet = _largeurEcran * 0.015f;
            var soulignement = Math.Max(2f, _largeurEcran * 0.0025f);
            var couleurTexte = Teinte(s.TextColor);
            var couleurChoisi = Teinte(s.TitleColor);
            var separateur = Teinte(s.SeparatorColor);
            using var centre = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            // LA REGLE DE L'ONGLET, dans un petit cadre arrondi comme les boutons de ligne
            // (2026-10-02) : « MONDE [1CC] », puis « [1CC MULTI] » a cote. Un onglet peut n'avoir
            // que sa pastille.
            var pastilles = c.Pastilles ?? Array.Empty<string>();
            using var policePastille = new Font(police.FontFamily, police.Size * 0.72f, FontStyle.Bold, police.Unit);
            using var aGauche = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
            var ecartPastille = taille * 0.4f;
            var margePastille = taille * 0.42f;
            var hauteurPastille = taille * 1.05f;
            var rayonPastille = Math.Min(hauteurPastille / 2f, (float) Math.Clamp(s.ButtonCornerSize * _hauteurEcran / 1080d, 4, 24));
            var largeursNoms = c.Onglets.Select(n => n.Length == 0 ? 0f : g.MeasureString(n.ToUpperInvariant(), police, PointF.Empty, StringFormat.GenericTypographic).Width).ToArray();
            var largeursPastilles = Enumerable.Range(0, c.Onglets.Count)
                .Select(i => i < pastilles.Count && pastilles[i].Length > 0
                    ? g.MeasureString(pastilles[i], policePastille, PointF.Empty, StringFormat.GenericTypographic).Width + 2 * margePastille
                    : 0f)
                .ToArray();

            // Les largeurs d'abord, pour placer la camera : l'onglet courant doit etre visible
            // en entier, et on ne laisse pas de vide a gauche si tout tient.
            var largeurs = Enumerable.Range(0, c.Onglets.Count)
                .Select(i => largeursNoms[i] + (largeursNoms[i] > 0 && largeursPastilles[i] > 0 ? ecartPastille : 0f) + largeursPastilles[i] + 2 * margeOnglet)
                .ToArray();
            var total = largeurs.Sum();
            var debutCourant = largeurs.Take(c.OngletCourant).Sum();
            var finCourant = debutCourant + (c.OngletCourant < largeurs.Length ? largeurs[c.OngletCourant] : 0);
            if (total <= Width) _cameraOnglets = 0;
            else
            {
                if (finCourant - _cameraOnglets > Width) _cameraOnglets = finCourant - Width;
                if (debutCourant < _cameraOnglets) _cameraOnglets = debutCourant;
                _cameraOnglets = Math.Clamp(_cameraOnglets, 0, total - Width);
            }
            g.SetClip(new RectangleF(0, y, Width, hauteur));

            var x = -_cameraOnglets;
            for (var i = 0; i < c.Onglets.Count; i++)
            {
                var nom = c.Onglets[i].ToUpperInvariant();
                var largeur = largeurs[i];
                var actif = i == c.OngletCourant;
                if (actif)
                {
                    // ComponentTab remplit en selectorColor UNI (drawRect couleur -> meme couleur) ;
                    // le degrade, c'est la barre de ligne, pas l'onglet.
                    Aplat(g, Teinte(s.SelectorColor), c.NousAvonsLaMain
                        ? new RectangleF(x, y, largeur, hauteur)
                        : new RectangleF(x, y + hauteur - soulignement, largeur, soulignement));
                }
                using (var encre = new SolidBrush(actif ? couleurChoisi : couleurTexte))
                {
                    if (largeursPastilles[i] <= 0)
                    {
                        g.DrawString(nom, police, encre, new RectangleF(x, y, largeur, hauteur), centre);
                    }
                    else
                    {
                        var xContenu = x + margeOnglet;
                        if (largeursNoms[i] > 0)
                        {
                            g.DrawString(nom, police, encre, new RectangleF(xContenu, y, largeursNoms[i] + 1f, hauteur), aGauche);
                            xContenu += largeursNoms[i] + ecartPastille;
                        }
                        var zone = new RectangleF(xContenu, y + (hauteur - hauteurPastille) / 2f, largeursPastilles[i], hauteurPastille);
                        using (var chemin = Arrondi(zone, rayonPastille))
                        using (var trait = new Pen(encre.Color, Math.Max(1.2f, _hauteurEcran / 900f)))
                        {
                            g.DrawPath(trait, chemin);
                        }
                        g.DrawString(pastilles[i], policePastille, encre, zone, centre);
                    }
                }
                Aplat(g, separateur, new RectangleF(x, y, 1f, hauteur));
                x += largeur;
            }
            Aplat(g, separateur, new RectangleF(x, y, 1f, hauteur));
            g.ResetClip();

            // La porte vers le menu d'ES, a droite : le glyphe d'ES lui-meme.
            if (c.SurLaPorte && c.NousAvonsLaMain)
            {
                var icone = _service._glyphes?.Glyphe("dpad_right", (int) (taille * 1.1f), couleurTexte);
                if (icone is not null)
                {
                    g.DrawImage(icone, Width - margeOnglet - icone.Width, y + (hauteur - icone.Height) / 2f, icone.Width, icone.Height);
                }
            }

            y = (float) Math.Floor(y + hauteur);
            if (c.NousAvonsLaMain)
            {
                // Le trait de couleur qui dit « c'est ici que vous etes » : la couleur de
                // selection, sur toute la largeur, sous la rangee d'onglets - colle a l'onglet,
                // sans le pixel sombre que laissait un remplissage fractionnaire.
                Aplat(g, Teinte(s.SelectorColor), new RectangleF(0, y, Width, soulignement));
                return y + soulignement;
            }
            Bordure(g, s, y);
            return y + 1f;
        }

        /// <summary>
        /// La barre de selection d'ES : un degrade horizontal du theme.
        ///
        /// Les bords sont ARRONDIS A L'ENTIER et l'anticrenelage coupe : un rectangle
        /// antialiase a coordonnees fractionnaires laisse une couture sombre d'un pixel entre
        /// deux surfaces qui se touchent - c'est ce qu'on voyait entre l'onglet et son trait.
        /// </summary>
        private void BarreDeSelection(Graphics g, EsMenuStyle s, RectangleF zone)
        {
            var r = Entier(zone);
            if (r.Width <= 0 || r.Height <= 0) return;
            using var degrade = new LinearGradientBrush(
                new Rectangle(r.X, r.Y, r.Width + 1, r.Height),
                Teinte(s.SelectorColor), Teinte(s.SelectorColorEnd), LinearGradientMode.Horizontal);
            var avant = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            g.FillRectangle(degrade, r);
            g.SmoothingMode = avant;
        }

        /// <summary>Un rectangle cale sur la grille de pixels : pas de couture entre deux aplats.</summary>
        /// <summary>Le dore du ✓1CC, celui du site la nuit.</summary>
        private static readonly Color OrDuClear = Color.FromArgb(0xFF, 0xCB, 0x05);

        /// <summary>
        /// LA MARQUE DU ✓1CC (One-Credit Clear, 24/10) : la coche puis « 1CC ». La coche vient de la police d'icones d'ES
        /// (FontAwesome, comme la coupe du premier) : la police du theme, chargee a part, peut ne pas l'avoir.
        /// </summary>
        private void DessinerClear(Graphics g, Font petite, float taille, float xDroite, float y, float hauteur, Color couleur, StringFormat droite)
        {
            using var encre = new SolidBrush(couleur);
            g.DrawString("1CC", petite, encre, new RectangleF(0, y, xDroite, hauteur), droite);
            var largeur = g.MeasureString("1CC", petite, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 0.12f;
            if (_service._policeSymboles is { } symboles)
            {
                using var coche = new Font(symboles, taille * 0.62f, FontStyle.Regular, GraphicsUnit.Pixel);
                g.DrawString("", coche, encre, new RectangleF(0, y, xDroite - largeur, hauteur), droite);
            }
            else
            {
                g.DrawString("✓", petite, encre, new RectangleF(0, y, xDroite - largeur, hauteur), droite);
            }
        }

        /// <summary>La place de la marque du ✓1CC devant le score, ecart compris.</summary>
        private float LargeurClear(Graphics g, Font petite, float taille)
            => g.MeasureString("1CC", petite, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 1.1f;

        private static Rectangle Entier(RectangleF z)
            => Rectangle.FromLTRB((int) Math.Floor(z.Left), (int) Math.Floor(z.Top), (int) Math.Ceiling(z.Right), (int) Math.Ceiling(z.Bottom));

        /// <summary>Un aplat net, sans anticrenelage : traits, bordures, fonds de section.</summary>
        private static void Aplat(Graphics g, Color couleur, RectangleF zone)
        {
            var r = Entier(zone);
            if (r.Width <= 0 || r.Height <= 0 || couleur.A == 0) return;
            var avant = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            using var encre = new SolidBrush(couleur);
            g.FillRectangle(encre, r);
            g.SmoothingMode = avant;
        }

        /// <summary>
        /// Les lignes, comme ComponentList : hautes de 1,5 x la police, la ligne choisie sous la
        /// barre pleine largeur et en selectedColor. Chaque ligne ouvre sur une icone, comme le
        /// menu principal d'ES (etoile pleine sur le podium) ; puis le rang, le joueur et son
        /// origine en petit ; a droite le score, precede du sceau s'il est scelle. Sur la ligne
        /// CHOISIE, les actions se presentent en vrais boutons d'ES avec leur touche. Des
        /// surtitres de section (menugroup) separent le podium du reste.
        /// </summary>
        private void DessinerLesLignes(Graphics g, Contenu c, EsMenuStyle s, Font police, Font petite, Font groupe, Font gras, float taille, float tailleGroupe, float y, float bas)
        {
            var hauteur = taille * 1.5f;
            var hauteurGroupe = tailleGroupe * 2.0f;             // menugroup : lineSpacing 2.0
            var marge = Math.Max(12f, _largeurEcran * 0.014f);  // TEXT_PADDING d'ES
            var couleurTexte = Teinte(s.TextColor);
            var couleurChoisi = Teinte(s.SelectedTextColor);
            var couleurMoi = Teinte(s.TitleColor);
            var couleurGroupe = Teinte(s.GroupColor);
            using var gauche = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.Character, FormatFlags = StringFormatFlags.NoWrap };
            using var droite = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };

            // Ce que chaque ligne occupe, surtitre compris, pour faire defiler juste.
            float Occupe(int i) => hauteur + (Surtitre(c, i).Length > 0 ? hauteurGroupe : 0);
            var premier = 0;
            {
                var place = bas - y;
                var fin = c.LigneCourante;
                var somme = 0f;
                for (var i = fin; i >= 0; i--) { somme += Occupe(i); if (somme > place) { premier = i + 1; break; } }
            }
            var yDepart = y;
            var largeurRang = g.MeasureString("#000", police, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 0.4f;
            var hauteurIcone = (int) (taille * 0.9f);            // 1,25 x la hauteur de lettre
            var etiquette = c.EtiquetteReplay.ToUpperInvariant();
            var premiereLigne = premier;

            // LES COLONNES (2026-10-04). Chaque ligne placait ses elements a la suite, selon sa
            // propre place : la touche de la ligne choisie poussait FOLLOWING, ses boutons
            // rognaient le pseudo (coupe sur un « … » que la police du theme n'a pas : trois
            // carres), la maison suivait chaque pseudo et le sceau chaque score. Les largeurs se
            // mesurent une fois sur les lignes visibles, et chaque colonne commence au meme x.
            var finVisible = Math.Min(c.Lignes.Count, premier + (int) Math.Ceiling(Math.Max(0f, bas - y) / hauteur) + 1);
            var largeurScore = 0f;
            var largeurNomMax = 0f;
            var sceauVisible = false;
            var attenteVisible = false;
            var suiviVisible = false;
            var mondeVisible = false;
            for (var i = premier; i < finVisible; i++)
            {
                var l = c.Lignes[i];
                largeurScore = Math.Max(largeurScore, g.MeasureString(l.Valeur.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), gras, PointF.Empty, StringFormat.GenericTypographic).Width
                    + (l.Clear ? LargeurClear(g, petite, taille) : 0f));
                largeurNomMax = Math.Max(largeurNomMax, g.MeasureString((l.Joueur.Length > 0 ? l.Joueur : "?").ToUpperInvariant(), police, PointF.Empty, StringFormat.GenericTypographic).Width + 2);
                sceauVisible |= l.Scelle;
                attenteVisible |= l.EnAttente;
                suiviVisible |= l.Poignee.Length > 0;
                mondeVisible |= l.Monde is "station" or "stream" or "home";
            }

            // A droite : le score (aligne a droite), le sceau, puis la colonne REPLAY / boutons.
            var sceau = sceauVisible ? _service._glyphes?.Glyphe("nelfe-verified", (int) (taille * 1.0f)) : null;
            // Le sablier d'une partie gardee sur la borne prend la place du sceau (MES RECORDS).
            var tailleSablier = (int) (taille * 0.9f);
            var largeurMarque = Math.Max(sceau?.Width ?? 0, attenteVisible ? tailleSablier : 0);
            var xScore = Width - marge;
            var xSceau = xScore - largeurScore - taille * 0.5f;
            var xReplay = xSceau - (largeurMarque == 0 ? 0f : largeurMarque + taille * 0.5f) - taille * 0.7f;

            // La colonne REPLAY prend la largeur de son contenu le plus large : l'etiquette, le
            // sablier d'un replay en preparation, ou les boutons de la ligne choisie.
            var largeurReplay = 0f;
            for (var i = premier; i < finVisible; i++)
            {
                var choisie = i == c.LigneCourante && c.NousAvonsLaMain;
                largeurReplay = Math.Max(largeurReplay, xReplay - GroupeReplay(c.Lignes[i], choisie, xReplay, 0f, Color.Empty, dessiner: false));
            }

            // A gauche : la coupe, le rang, la touche et l'etat de suivi, puis le pseudo et son monde.
            // MES RECORDS : une partie en attente ou retenue (pas au classement) s'ecrit en italique et grisee (24/11).
            using var policeItalique = new Font(police, police.Style | FontStyle.Italic);
            using var grasItalique = new Font(gras, gras.Style | FontStyle.Italic);
            var xRang = marge + hauteurIcone + 10f;
            var xSuivi = xRang + largeurRang;
            var touche = suiviVisible && c.GlypheSuivre.Length > 0 ? _service._glyphes?.Glyphe(c.GlypheSuivre, (int) (taille * 0.9f), Teinte(s.SelectedTextColor)) : null;
            var largeurTouche = touche is null ? 0f : touche.Width + taille * 0.2f;
            var largeurSuivi = !suiviVisible ? 0f : largeurTouche + taille * 0.5f + new[] { c.SuivreMot, c.SuiviMot }
                .Select(mot => mot.Length == 0 ? 0f : g.MeasureString(mot.ToUpperInvariant(), petite, PointF.Empty, StringFormat.GenericTypographic).Width)
                .Max();
            var xNom = xSuivi + largeurSuivi;
            var largeurMonde = mondeVisible ? taille * 0.6f + taille * 1.1f : 0f;
            var placeDuNom = xReplay - largeurReplay - taille * 0.6f - largeurMonde - xNom;
            var largeurNom = Math.Max(10f, Math.Min(largeurNomMax, placeDuNom));
            var xMonde = xNom + largeurNom + taille * 0.6f;

            for (var i = premier; i < c.Lignes.Count; i++)
            {
                var surtitre = Surtitre(c, i);
                if (surtitre.Length > 0)
                {
                    if (y + hauteurGroupe + hauteur > bas) break;
                    Aplat(g, Color.FromArgb(16, 0, 0, 0), new RectangleF(0, y, Width, hauteurGroupe));
                    using var encreGroupe = new SolidBrush(couleurGroupe);
                    g.DrawString(surtitre.ToUpperInvariant(), groupe, encreGroupe, new RectangleF(marge, y, Width - 2 * marge, hauteurGroupe), gauche);
                    y += hauteurGroupe;
                }
                if (y + hauteur > bas) break;

                var l = c.Lignes[i];
                var choisie = i == c.LigneCourante && c.NousAvonsLaMain;
                if (choisie) BarreDeSelection(g, s, new RectangleF(0, y, Width, hauteur));
                var encre = choisie ? couleurChoisi : (l.CestMoi ? couleurMoi : couleurTexte);
                if (l.Grise) encre = Color.FromArgb(choisie ? 200 : 140, encre);
                using var pinceau = new SolidBrush(encre);
                var policeLigne = l.Grise ? policeItalique : police;
                var grasLigne = l.Grise ? grasItalique : gras;

                // Le score en GRAS : c'est la donnee que l'oeil cherche en premier. Un ✓1CC (jeu fini sur un
                // seul credit) passe en dore, sa marque juste devant le nombre.
                var valeur = l.Valeur.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
                using var pinceauScore = new SolidBrush(l.Clear && !choisie ? OrDuClear : encre);
                g.DrawString(valeur, grasLigne, pinceauScore, new RectangleF(0, y, xScore, hauteur), droite);
                if (l.Clear)
                {
                    var largeurValeur = g.MeasureString(valeur, gras, PointF.Empty, StringFormat.GenericTypographic).Width;
                    DessinerClear(g, petite, taille, xScore - largeurValeur - taille * 0.3f, y, hauteur, choisie ? encre : OrDuClear, droite);
                }
                if (l.Scelle && sceau is not null)
                {
                    g.DrawImage(sceau, xSceau - sceau.Width, y + (hauteur - sceau.Height) / 2f, sceau.Width, sceau.Height);
                }
                else if (l.EnAttente)
                {
                    // Partie gardee sur la borne, pas encore envoyee : le sablier d'ES, qui tourne.
                    var gris = Color.FromArgb(choisie ? 200 : 150, Teinte(s.TextColor));
                    var sablier = _service._glyphes?.Glyphe("busy_" + (_imageSablier % 4), tailleSablier, gris);
                    if (sablier is not null)
                    {
                        g.DrawImage(sablier, xSceau - sablier.Width, y + (hauteur - sablier.Height) / 2f, sablier.Width, sablier.Height);
                    }
                }
                GroupeReplay(l, choisie, xReplay, y, encre, dessiner: true);

                // La coupe de la premiere place, par la police d'icones d'ES (FontAwesome).
                if (l.Rang == 1 && !c.SansPodium && _service._policeSymboles is { } coupe)
                {
                    using var policeCoupe = new Font(coupe, taille * 0.95f, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var encreCoupe = new SolidBrush(choisie ? couleurChoisi : Teinte(s.TitleColor));
                    g.DrawString("\uF091", policeCoupe, encreCoupe, new RectangleF(marge, y, hauteurIcone * 1.6f, hauteur), gauche);
                }

                // Le rang s'ecrit comme sur nelfeplay.com : la colonne « # ». Les trois
                // premiers portent en plus leur ordinal, le meme mot que le podium du site.
                var rang = "#" + l.Rang;
                var policeRang = l.Rang <= 3 && !c.SansPodium ? grasLigne : policeLigne;
                g.DrawString(rang, policeRang, pinceau, new RectangleF(xRang, y, largeurRang, hauteur), gauche);

                // Le mouvement depuis la derniere consultation : fleche BLEUE vers le haut quand le
                // joueur est monte, ORANGE vers le bas quand il est descendu. Couleurs de sens, pas du
                // theme : elles doivent se lire pareil quel que soit le colorset.
                var mouvement = LeaderboardRankHistory.Mouvement(l, c.RangsPrecedents);
                if (mouvement != 0)
                {
                    var cote = taille * 0.42f;
                    var xFleche = xRang + g.MeasureString(rang, policeRang, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 0.22f;
                    var yMilieu = y + hauteur / 2f;
                    var couleur = mouvement > 0
                        ? (choisie ? Color.White : Color.FromArgb(255, 60, 140, 255))
                        : Color.FromArgb(255, 245, 160, 50);
                    using var encreFleche = new SolidBrush(couleur);
                    var avant = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPolygon(encreFleche, mouvement > 0
                        ? new[] { new PointF(xFleche + cote / 2f, yMilieu - cote * 0.55f), new PointF(xFleche + cote, yMilieu + cote * 0.45f), new PointF(xFleche, yMilieu + cote * 0.45f) }
                        : new[] { new PointF(xFleche, yMilieu - cote * 0.45f), new PointF(xFleche + cote, yMilieu - cote * 0.45f), new PointF(xFleche + cote / 2f, yMilieu + cote * 0.55f) });
                    g.SmoothingMode = avant;
                }

                // L'etat de suivi, dans sa colonne : sur la ligne choisie il annonce ce que fait la
                // touche (dessinee dans sa place reservee), sur les autres il rappelle qui l'on suit.
                if (l.Poignee.Length > 0)
                {
                    var etiquetteSuivi = (choisie
                        ? (c.SuitLaLigne ? c.SuiviMot : c.SuivreMot)
                        : (_service._suivis.Contains(l.Poignee) ? c.SuiviMot : "")).ToUpperInvariant();
                    if (etiquetteSuivi.Length > 0)
                    {
                        if (choisie && touche is not null)
                        {
                            g.DrawImage(touche, xSuivi, y + (hauteur - touche.Height) / 2f, touche.Width, touche.Height);
                        }
                        using var encreSuivi = new SolidBrush(choisie ? couleurChoisi : couleurGroupe);
                        g.DrawString(etiquetteSuivi, petite, encreSuivi, new RectangleF(xSuivi + largeurTouche, y, largeurSuivi, hauteur), gauche);
                    }
                }

                // Le pseudo en CAPITALES, comme les entrees d'ES, coupe par trois points s'il deborde.
                var nom = Couper(g, (l.Joueur.Length > 0 ? l.Joueur : "?").ToUpperInvariant(), policeLigne, largeurNom);
                g.DrawString(nom, policeLigne, pinceau, new RectangleF(xNom, y, largeurNom + 2, hauteur), gauche);

                // Le monde du record, par la police FontAwesome d'ES : maison, immeuble (salle
                // verifiee) ou trophee (contest). Un pictogramme que le joueur lit sans legende.
                var monde = l.Monde switch { "station" => "\uF1AD", "stream" => "\uF091", "home" => "\uF015", _ => "" };
                if (monde.Length > 0 && _service._policeSymboles is { } symboles)
                {
                    using var policeSymboles = new Font(symboles, taille * 0.8f, FontStyle.Regular, GraphicsUnit.Pixel);
                    using var encreMonde = new SolidBrush(choisie ? couleurChoisi : couleurTexte);
                    g.DrawString(monde, policeSymboles, encreMonde, new RectangleF(xMonde, y, taille * 1.2f, hauteur), gauche);
                }

                y += hauteur;
            }

            // La colonne REPLAY d'une ligne, alignee a droite sur xDroite : les boutons de la ligne
            // choisie, sinon l'etiquette REPLAY, ou REPLAY en gris avec le sablier quand le replay
            // de cette borne n'est pas encore sur la plateforme. Mesure (dessiner = false) ou
            // dessine ; rend le bord gauche.
            float GroupeReplay(LeaderboardClient.Ligne l, bool choisie, float xDroite, float yLigne, Color encre, bool dessiner)
            {
                if (choisie)
                {
                    foreach (var action in c.ActionsDeLaLigne)
                    {
                        xDroite = Bouton(g, s, petite, taille * 0.8f, action.Mot.ToUpperInvariant(), xDroite, yLigne, hauteur, enFocus: true, discret: true, dessiner: dessiner);
                        var icone = _service._glyphes?.Glyphe(action.Glyphe, (int) (taille * 1.2f), dessiner ? encre : Teinte(s.SelectedTextColor));
                        if (icone is not null)
                        {
                            xDroite -= taille * 0.35f;
                            if (dessiner) g.DrawImage(icone, xDroite - icone.Width, yLigne + (hauteur - icone.Height) / 2f, icone.Width, icone.Height);
                            xDroite -= icone.Width + taille * 0.8f;
                        }
                    }
                }
                if (etiquette.Length > 0 && l.CestMoi && l.ReplayId is not { Length: > 0 }
                    && c.ReplaysEnPreparation is { } enAttente && enAttente.Contains(l.Valeur))
                {
                    // Le replay est enregistre ICI mais pas encore sur la plateforme : « REPLAY » en
                    // gris et le sablier d'ES qui tourne. Rien a lancer tant qu'il n'est pas arrive.
                    var gris = Color.FromArgb(choisie ? 200 : 150, Teinte(s.TextColor));
                    var sablier = _service._glyphes?.Glyphe("busy_" + (_imageSablier % 4), (int) (taille * 0.9f), gris);
                    if (sablier is not null)
                    {
                        if (dessiner) g.DrawImage(sablier, xDroite - sablier.Width, yLigne + (hauteur - sablier.Height) / 2f, sablier.Width, sablier.Height);
                        xDroite -= sablier.Width + taille * 0.3f;
                    }
                    if (dessiner)
                    {
                        using var encreGrise = new SolidBrush(gris);
                        g.DrawString(etiquette, petite, encreGrise, new RectangleF(0, yLigne, xDroite, hauteur), droite);
                    }
                    xDroite -= g.MeasureString(etiquette, petite, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 0.8f;
                }
                else if (!choisie && l.ReplayId is { Length: > 0 } && etiquette.Length > 0)
                {
                    if (dessiner)
                    {
                        using var encreEtiquette = new SolidBrush(couleurGroupe);
                        g.DrawString(etiquette, petite, encreEtiquette, new RectangleF(0, yLigne, xDroite, hauteur), droite);
                    }
                    xDroite -= g.MeasureString(etiquette, petite, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 0.8f;
                }
                return xDroite;
            }

            // La barre de defilement : elle dit qu'il y a plus de scores que l'ecran n'en
            // montre, et ou l'on se trouve. ES en dessine une pour les memes raisons.
            var affichees = Math.Max(1, c.LigneCourante - premiereLigne + 1);
            if (c.Lignes.Count > affichees || premiereLigne > 0)
            {
                var hautDeListe = bas - (bas - yDepart);
                var piste = new RectangleF(Width - 3f, yDepart, 3f, Math.Max(1, bas - yDepart));
                Aplat(g, Color.FromArgb(40, Teinte(s.TextColor)), piste);
                var part = Math.Min(1f, (float) affichees / c.Lignes.Count);
                var hauteurCurseur = Math.Max(taille, piste.Height * part);
                var progres = c.Lignes.Count <= 1 ? 0f : (float) c.LigneCourante / (c.Lignes.Count - 1);
                var yCurseur = piste.Y + (piste.Height - hauteurCurseur) * progres;
                Aplat(g, Teinte(s.SelectorColor), new RectangleF(piste.X, yCurseur, piste.Width, hauteurCurseur));
                _ = hautDeListe;
            }
        }

        /// <summary>
        /// Les lignes de l'onglet LIVE & CONTEST, sur la meme grille que les scores : l'etiquette
        /// (LIVE en couleur de selection, ou le nom du contest), le joueur en capitales, la machine
        /// en petit, et sur la ligne choisie le bouton REJOINDRE avec sa touche.
        /// </summary>
        private void DessinerLesEvenements(Graphics g, Contenu c, EsMenuStyle s, IReadOnlyList<Evenement> evenements,
            Font police, Font petite, Font gras, float taille, float y, float bas)
        {
            var hauteur = taille * 1.5f;
            var marge = Math.Max(12f, _largeurEcran * 0.014f);
            var place = Math.Max(1, (int) ((bas - y) / hauteur));
            var premier = Math.Clamp(c.LigneCourante - place + 1, 0, Math.Max(0, evenements.Count - place));
            using var gauche = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.Character, FormatFlags = StringFormatFlags.NoWrap };
            using var droite = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            var largeurEtiquette = Math.Min(Width * 0.34f, evenements.Max(e => g.MeasureString(e.Etiquette.ToUpperInvariant(), gras, PointF.Empty, StringFormat.GenericTypographic).Width) + taille);

            for (var i = premier; i < evenements.Count && i < premier + place; i++)
            {
                var e = evenements[i];
                var choisie = i == c.LigneCourante && c.NousAvonsLaMain;
                if (choisie) BarreDeSelection(g, s, new RectangleF(0, y, Width, hauteur));
                var encre = choisie ? Teinte(s.SelectedTextColor) : Teinte(s.TextColor);
                using var pinceau = new SolidBrush(encre);

                var xDroite = Width - marge;
                if (choisie && e.Actions is { Count: > 0 } actions)
                {
                    // De droite a gauche, dans l'ordre inverse : la premiere action se lit en premier.
                    for (var a = actions.Count - 1; a >= 0; a--)
                    {
                        xDroite = Bouton(g, s, petite, taille * 0.8f, actions[a].Mot.ToUpperInvariant(), xDroite, y, hauteur, enFocus: true, discret: true);
                        var glyphe = actions[a].Glyphe.Length > 0 ? _service._glyphes?.Glyphe(actions[a].Glyphe, (int) (taille * 1.1f), encre) : null;
                        if (glyphe is not null)
                        {
                            xDroite -= taille * 0.35f;
                            g.DrawImage(glyphe, xDroite - glyphe.Width, y + (hauteur - glyphe.Height) / 2f, glyphe.Width, glyphe.Height);
                            xDroite -= glyphe.Width;
                        }
                        xDroite -= taille * 0.8f;
                    }
                }
                else if (choisie && c.Rejoindre.Length > 0)
                {
                    xDroite = Bouton(g, s, petite, taille * 0.8f, c.Rejoindre.ToUpperInvariant(), xDroite, y, hauteur, enFocus: true, discret: true);
                    var touche = c.GlypheRejoindre.Length > 0 ? _service._glyphes?.Glyphe(c.GlypheRejoindre, (int) (taille * 1.1f), encre) : null;
                    if (touche is not null)
                    {
                        xDroite -= taille * 0.35f;
                        g.DrawImage(touche, xDroite - touche.Width, y + (hauteur - touche.Height) / 2f, touche.Width, touche.Height);
                        xDroite -= touche.Width;
                    }
                    xDroite -= taille * 0.8f;
                }

                // L'etiquette : LIVE en couleur de selection (rouge-bleu du theme), sinon le contest.
                using (var encreEtiquette = new SolidBrush(choisie ? encre : (e.EnDirect ? Teinte(s.SelectorColor) : Teinte(s.GroupColor))))
                {
                    g.DrawString(e.Etiquette.ToUpperInvariant(), gras, encreEtiquette, new RectangleF(marge, y, largeurEtiquette, hauteur), gauche);
                }
                var x = marge + largeurEtiquette;
                var qui = Couper(g, e.Qui.ToUpperInvariant(), police, Math.Max(10, xDroite - x) - 2);
                var largeurQui = Math.Min(g.MeasureString(qui, police, PointF.Empty, StringFormat.GenericTypographic).Width + 2, Math.Max(10, xDroite - x));
                g.DrawString(qui, police, pinceau, new RectangleF(x, y, largeurQui, hauteur), gauche);
                x += largeurQui + taille * 0.6f;
                if (e.Detail.Length > 0 && xDroite - x > taille * 2)
                {
                    g.DrawString(e.Detail, petite, pinceau, new RectangleF(x, y, xDroite - x, hauteur), gauche);
                }
                y += hauteur;
            }
        }

        /// <summary>Le surtitre qui precede la ligne i : PODIUM avant le rang 1, CLASSEMENT avant le 4e.</summary>
        private static string Surtitre(Contenu c, int i)
        {
            if (i < 0 || i >= c.Lignes.Count || c.SansPodium) return "";
            var rang = c.Lignes[i].Rang;
            if (i == 0 && rang <= 3) return c.SurtitrePodium;
            if (rang == 4 || (i == 0 && rang > 3)) return c.SurtitreClassement;
            return "";
        }

        /// <summary>
        /// Un bouton d'ES (ButtonComponent) : un contour arrondi aux coins du theme, le texte
        /// avec TEXT_PADDING de chaque cote, la largeur d'au moins « DELETE ». Gris au repos ;
        /// en focus, contour et texte en blanc (le fond bleu de la ligne porte deja la couleur
        /// de selection). Dessine a droite de xDroite, rend le nouveau bord gauche.
        /// </summary>
        private float Bouton(Graphics g, EsMenuStyle s, Font police, float taille, string texte, float xDroite, float y, float hauteurLigne, bool enFocus, bool discret = false, float? padding = null, bool dessiner = true)
        {
            // Un bouton DE LIGNE reste discret : il accompagne un score, il ne le domine pas.
            // Les autres gardent la construction d'ES (TEXT_PADDING, largeur minimale de « DELETE »),
            // a l'echelle de la taille demandee.
            var marge = padding ?? (discret ? taille * 0.6f : Math.Max(12f, _largeurEcran * 0.014f));
            var largeurTexte = g.MeasureString(texte, police, PointF.Empty, StringFormat.GenericTypographic).Width;
            var largeurMin = discret ? 0f : g.MeasureString("DELETE", police, PointF.Empty, StringFormat.GenericTypographic).Width + marge;
            var largeur = Math.Max(largeurTexte + marge, largeurMin);
            if (!dessiner) return xDroite - largeur;
            var hauteur = discret ? taille * 1.15f : taille * 1.4f;
            var zone = new RectangleF(xDroite - largeur, y + (hauteurLigne - hauteur) / 2f, largeur, hauteur);
            var couleur = enFocus ? Opaque(Teinte(s.SelectedTextColor)) : Opaque(Teinte(s.TextColor));
            var rayon = (float) Math.Clamp(s.ButtonCornerSize * _hauteurEcran / 1080d, 4, 24);

            using (var chemin = Arrondi(zone, rayon))
            using (var contour = new Pen(couleur, Math.Max(1.5f, _hauteurEcran / 720f)))
            {
                g.DrawPath(contour, chemin);
            }
            using var encre = new SolidBrush(couleur);
            using var centre = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(texte, police, encre, zone, centre);
            return zone.Left;
        }

        private static GraphicsPath Arrondi(RectangleF r, float rayon)
        {
            var d = rayon * 2f;
            var chemin = new GraphicsPath();
            chemin.AddArc(r.X, r.Y, d, d, 180, 90);
            chemin.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            chemin.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            chemin.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            chemin.CloseFigure();
            return chemin;
        }

        /// <summary>
        /// La barre d'actions du panneau : a gauche le defi, qui vaut pour le jeu entier et non
        /// pour une ligne ; a droite MA PLACE et ce qu'il manque pour gagner un rang. Les deux
        /// se lisent d'un coup d'oeil, sans quitter le classement.
        /// </summary>
        private void DessinerLaBarre(Graphics g, Contenu c, EsMenuStyle s, Font police, Font petite, float taille, float y)
        {
            if (c.Defier.Length == 0 && c.MaPlace.Length == 0) return;
            var hauteur = taille * 1.9f;
            var marge = Math.Max(12f, _largeurEcran * 0.014f);
            Bordure(g, s, y);

            if (c.Defier.Length > 0)
            {
                // Un cran plus petit que les boutons d'ES : le defi invite, il ne doit pas ecraser le
                // classement qu'il surplombe.
                var x = marge;
                var tailleBouton = taille * 0.82f;
                var touche = _service._glyphes?.Glyphe(c.GlypheDefier, (int) (taille * 1.05f), Teinte(s.HelpIconColor));
                if (touche is not null)
                {
                    g.DrawImage(touche, x, y + (hauteur - touche.Height) / 2f, touche.Width, touche.Height);
                    x += touche.Width + taille * 0.3f;
                }
                var texte = c.Defier.ToUpperInvariant();
                var largeur = Math.Max(
                    g.MeasureString(texte, petite, PointF.Empty, StringFormat.GenericTypographic).Width,
                    g.MeasureString("DELETE", petite, PointF.Empty, StringFormat.GenericTypographic).Width) + tailleBouton * 1.2f;
                Bouton(g, s, petite, tailleBouton, texte, x + largeur, y + (hauteur - tailleBouton * 1.4f) / 2f, tailleBouton * 1.4f, enFocus: true, discret: false, padding: tailleBouton * 1.2f);
                // Le defi que ce bouton lance, d'apres les reglages du joueur : 1CC, 1CC LIVE, 1CC MULTI.
                if (c.DefierMode.Length > 0)
                {
                    using var encreMode = new SolidBrush(Teinte(s.SelectorColor));
                    using var aGauche = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
                    g.DrawString(c.DefierMode.ToUpperInvariant(), petite, encreMode, new RectangleF(x + largeur + taille * 0.6f, y, Width, hauteur), aGauche);
                }
            }

            if (c.MaPlace.Length > 0)
            {
                using var encre = new SolidBrush(Teinte(s.GroupColor));
                using var droite = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                g.DrawString(c.MaPlace.ToUpperInvariant(), petite, encre, new RectangleF(0, y, Width - marge, hauteur), droite);
            }
        }

        /// <summary>
        /// Notre ligne d'aide, dans le style de la barre d'aide d'ES et alignee sur elle
        /// (HelpStyle : 0,012 x W) : un glyphe, un mot, et on avance. Elle se tient juste
        /// AU-DESSUS de la barre d'ES, jamais a sa place.
        /// </summary>
        private void DessinerLAide(Graphics g, Contenu c, EsMenuStyle s, Font police, float taille, float y)
        {
            var hauteur = taille * 1.5f;
            var x = _largeurEcran * 0.012f;
            var couleur = Teinte(s.FooterColor);
            var couleurIcone = Teinte(s.HelpIconColor);   // la barre d'aide d'ES colore ses pictogrammes a part

            // Jamais plus large que l'ecran : on mesure, et si la ligne deborde on reduit police, glyphes et espaces d'un meme facteur.
            var place = Width - 2f * x;
            float Total(float t, Font f)
            {
                var somme = 0f;
                foreach (var aide in c.Aides)
                {
                    var i = _service._glyphes?.Glyphe(aide.Glyphe, (int) (t * 1.2f), couleurIcone);
                    somme += (i is null ? 0f : i.Width + t * 0.35f)
                        + g.MeasureString(aide.Mot.ToUpperInvariant(), f, PointF.Empty, StringFormat.GenericTypographic).Width + t * 1.2f;
                }
                return somme - (c.Aides.Count > 0 ? t * 1.2f : 0f);
            }
            var facteur = FacteurPourTenir(Total(taille, police), place);
            Font? reduite = null;
            if (facteur < 1f)
            {
                reduite = new Font(police.FontFamily, police.Size * facteur, police.Style, police.Unit);
                police = reduite;
                taille *= facteur;
                hauteur = taille * 1.5f;
            }

            using var encre = new SolidBrush(couleur);
            using var centre = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center };
            foreach (var aide in c.Aides)
            {
                var icone = _service._glyphes?.Glyphe(aide.Glyphe, (int) (taille * 1.2f), couleurIcone);
                if (icone is not null)
                {
                    g.DrawImage(icone, x, y + (hauteur - icone.Height) / 2f, icone.Width, icone.Height);
                    x += icone.Width + taille * 0.35f;
                }
                var mot = aide.Mot.ToUpperInvariant();
                g.DrawString(mot, police, encre, new RectangleF(x, y, Width, hauteur), centre);
                x += g.MeasureString(mot, police, PointF.Empty, StringFormat.GenericTypographic).Width + taille * 1.2f;
            }
            reduite?.Dispose();

            // LE JOUEUR DE CETTE BORNE, au bout de la ligne d'aide.
            //
            // Le panneau montre un classement mondial sans jamais dire AU NOM DE QUI il parle :
            // devant une borne partagee, on ne sait pas quel compte y est lie. Le pseudo se pose
            // donc la, a droite, sur la rangee qui reste libre -- « ma place » occupe deja celle
            // du dessus.
            if (c.Pseudo.Length > 0)
            {
                var marge = _largeurEcran * 0.012f;
                using var pale = new SolidBrush(Teinte(s.GroupColor));
                using var droite = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = StringAlignment.Far,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.Character,
                };
                // Jamais par-dessus l'aide : on ne dessine que si la place restante suffit.
                var largeur = Width - marge - x;
                if (largeur > taille * 4f)
                {
                    // LA PASTILLE DE LIAISON (2026-10-04), devant le pseudo : verte quand le dernier
                    // echange avec NelfePlay a abouti, rouge sinon. Le joueur voit d'un coup d'oeil
                    // si le classement est frais et si ses scores partent.
                    var diametre = taille * 0.5f;
                    var ecart = taille * 0.4f;
                    var texte = Couper(g, c.Pseudo.ToUpperInvariant(), police, largeur - diametre - ecart);
                    g.DrawString(texte, police, pale, new RectangleF(x, y, largeur, hauteur), droite);
                    var mesure = g.MeasureString(texte, police, PointF.Empty, StringFormat.GenericTypographic).Width;
                    var lissage = g.SmoothingMode;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    using var pastille = new SolidBrush(c.EnLigne ? Color.FromArgb(63, 185, 80) : Color.FromArgb(229, 83, 75));
                    g.FillEllipse(pastille, x + largeur - mesure - ecart - diametre, y + (hauteur - diametre) / 2f, diametre, diametre);
                    g.SmoothingMode = lissage;
                }
            }
        }

        private Font Police(string chemin, float taille, FontStyle variante)
        {
            if (chemin.Length > 0 && _service._familles.TryGetValue(chemin, out var famille))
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
                _minuteur.Dispose();
                _horlogeDuFondu.Dispose();
                _imagesDeLaFin?.Dispose();
                _fondDeFin?.Dispose();
                foreach (var portrait in _portraits.Values)
                {
                    portrait?.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr apres, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attacher);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr h, int index, int valeur);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        private static readonly IntPtr HwndTopmost = new(-1);
        private static readonly IntPtr HwndNoTopmost = new(-2);
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const int GwlExStyle = -20;
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint commande);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
        [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Gauche, Haut, Droite, Bas; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoSize = 0x0001;
        private const uint GwHwndPrev = 3;   // la fenetre juste AU-DESSUS dans l'ordre z
        private const int WsExNoActivate = 0x08000000;
    }
}

using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Domain.Models;
using RetroBat.Domain.Services;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// Ce que MULTIPLAYER montre dans ES (CDC MULTIPLAYER v2.5, lots M3 et M5), et ce que la manette y fait :
///
///   - le PANNEAU, ouvert par l'appui long sur un jeu de la collection (V24-01, V24-03) : le joueur est
///     place dans une gameroom tout de suite, deja pret, et voit qui l'attend ;
///   - la PRESENTATION, « Les joueurs se synchronisent… », du decompte jusqu'a l'arrivee du jeu ;
///   - le RESULTAT, apres la partie : les joueurs, la duree, « Rejouer » (A maintenu), retour a ES en 12 s ;
///   - en haut d'ES, le rappel de « Votre selection » (panneau ferme, le joueur attend toujours) et le
///     toast d'une invitation (A maintenu pour rejoindre, B pour refuser).
///
/// La fenetre, le focus et l'habillage sont ceux du panneau de classement
/// (<see cref="LeaderboardOverlayService"/>) ; l'appui long et la lecture de la manette restent a
/// <see cref="LeaderboardInputService"/>, qui transmet ici les gestes tant que MULTIPLAYER est a l'ecran.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MultiplayerPanelService
{
    /// <summary>Les couleurs d'avatar, tirees de la poignee : la meme pour un joueur sur toutes les bornes.</summary>
    private static readonly string[] Couleurs = ["A98BFF", "78E5A3", "FF9F6B", "49E3CB", "FFD37A", "FF8C9A"];

    /// <summary>
    /// Le resultat ne se ferme pas d'un appui fait juste avant qu'il paraisse : en fin de rencontre, les joueurs appuient
    /// encore sur leurs boutons.
    /// </summary>
    private static readonly TimeSpan GardeDuResultat = TimeSpan.FromSeconds(1.5);

    /// <summary>Le noir qui monte sur le jeu avant qu'il se ferme (retour du user du 23/10).</summary>
    private static readonly TimeSpan DureeDuFondu = TimeSpan.FromMilliseconds(600);

    /// <summary>Le temps laisse a RetroArch pour disparaitre avant que le resultat prenne la manette.</summary>
    private static readonly TimeSpan PatienceDeLaSortie = TimeSpan.FromSeconds(20);

    private enum Mode
    {
        Ferme,
        Panneau,
        Presentation,
        Resultat,
    }

    private readonly MultiplayerSessionService _session;

    /// <summary>Quelqu'un est-il devant la borne (un geste depuis moins de 5 min, ou le panneau ouvert) ?</summary>
    internal bool JoueurPresent => _session.JoueurPresent(DateTime.UtcNow);
    private readonly LeaderboardOverlayService _overlay;
    private readonly InterfaceTextService _textes;
    private readonly EmulationStationSettingsService _reglages;
    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly ILogger<MultiplayerPanelService> _journal;
    private readonly MultiplayerToastOverlay? _cartes;
    private readonly IDisposable? _sortieDEs;
    private string? _message;
    private DateTime _messageJusqua;
    private readonly ApiContext? _contexte;
    private readonly MediaRuntimeState? _etatDesMedias;
    private readonly MultiplayerPanelModel _modele = new();
    private readonly object _verrou = new();
    private readonly Dictionary<string, MultiplayerRoom> _connues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invitationsVues = new(StringComparer.Ordinal);
    private Mode _mode = Mode.Ferme;
    private MultiplayerInstalledGame? _jeuOuvert;

    /// <summary>
    /// LE MODE DU PANNEAU (04/12 nuit) : ADVENTURE ou MULTIPLAYER, decide UNE FOIS a l'ouverture (le carrousel d'ou on l'ouvre), puis tenu.
    /// <see cref="MultiplayerSessionService.EstUneAventure"/> compare des REFERENCES : les listes de jeux sont recalculees a chaque passe
    /// (et un jeu des deux catalogues, Diablo, existe en deux exemplaires), donc un panneau ouvert depuis Adventure cessait d'y etre
    /// reconnu et glissait en MULTIPLAYER (gameroom publique, invitations MULTIPLAYER). Jamais relu du seul jeu.
    /// </summary>
    private bool _ouvertEnAventure;

    internal bool EnAventure(MultiplayerInstalledGame? jeu)
        => jeu is not null && ModeAventure(_jeuOuvert?.Game.Id, _ouvertEnAventure, jeu.Game.Id, () => _session.EstUneAventure(jeu));

    /// <summary>Pur : le mode du jeu affiche. Le jeu ouvert garde le mode decide a l'ouverture ; un autre jeu est tranche par la session.</summary>
    internal static bool ModeAventure(string? idOuvert, bool ouvertEnAventure, string idDuJeu, Func<bool> parLaSession)
        => idOuvert is not null && idOuvert == idDuJeu ? ouvertEnAventure : parLaSession();

    /// <summary>Pur : la salle d'un jeu DANS LE MODE du panneau (une salle d'aventure n'est jamais la salle MULTIPLAYER du meme jeu).</summary>
    internal static MultiplayerRoom? SalleDuMode(IEnumerable<MultiplayerRoom> rooms, string idDuJeu, bool aventure)
        => rooms.FirstOrDefault(room => room.Game == idDuJeu && room.State != "finished" && (room.AdventureId is not null) == aventure);

    /// <summary>
    /// Le jeu du panneau tel que SA SALLE le joue (02/12) : un jeu de niveau NelfePlay dont la salle est en mode CLASSIC prend le
    /// chemin du niveau Classique (<see cref="MultiplayerSessionService.EnModeDeLaRoom"/>), partout dans le panneau (badge, choix de
    /// personnage, roulement, ecran de lancement, resultat). Sans salle, ou en mode NELFEPLAY : le jeu ouvert.
    /// </summary>
    private MultiplayerInstalledGame? _jeu
    {
        get
        {
            var ouvert = _jeuOuvert;
            if (ouvert is null)
            {
                return null;
            }

            lock (_verrou)
            {
                var salle = _mode == Mode.Resultat && _connues.TryGetValue(_roomDuResultat, out var connue)
                    ? connue
                    : SalleDuMode(_session.Etat.Rooms, ouvert.Game.Id, _ouvertEnAventure);
                return salle is null ? ouvert : MultiplayerSessionService.EnModeDeLaRoom(ouvert, salle);
            }
        }
    }
    private readonly RetroBat.Api.Avatar.AvatarSheetStore? _planches;
    private readonly RetroBat.Api.Replay.Sharing.ReplayRelayService? _relaisDesPlanches;
    private readonly RetroAchievementsService? _retroAchievements;

    /// <summary>Les planches et les portraits deja demandes : une demande par fichier manquant, pas une par dessin.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _demandes = new(StringComparer.Ordinal);
    private IReadOnlyList<MultiplayerAmi> _amis = [];
    private bool _amisLus;
    private readonly SemaphoreSlim _telechargementsDePortraits = new(2, 2);

    private static string DossierDuCatalogue => Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, "resources", "multiplayer");

    /// <summary>Les statistiques que cette borne a vues pendant la rencontre : l'ecran de fin s'en sert sans celles du site.</summary>
    private IReadOnlyDictionary<int, StatsDeLaPlace>? _statsVues;

    /// <summary>Les statistiques du profil du jeu (lot 2) que cette borne a mesurees : l'ecran de fin s'en sert sans celles du site.</summary>
    private MultiplayerStatsResultat? _mesuresVues;

    /// <summary>
    /// Les rangs d'une fin a plusieurs lus sur cette borne (CDC Classements v1.0 §7) : l'ecran de fin les montre tant que le
    /// site n'a pas les siens.
    /// </summary>
    private IReadOnlyList<MultiplayerRang>? _rangsVus;

    /// <summary>L'issue d'une coop a fin lue sur cette borne (mission accomplie ou GAME OVER), ou null.</summary>
    private MultiplayerFinDeMission? _missionVue;

    /// <summary>Les statistiques d'une rencontre finie : celles de la plateforme (l'hote), sinon celles vues ici.</summary>
    private IReadOnlyDictionary<string, MultiplayerStatsPlace>? StatsDeLaRencontre(MultiplayerRoom? room)
        => room?.Ended?.Stats is { Count: > 0 } envoyees ? envoyees
            : _statsVues is { Count: > 0 } vues
                ? vues.ToDictionary(p => p.Key.ToString(CultureInfo.InvariantCulture),
                    p => new MultiplayerStatsPlace { Hits = p.Value.Coups, Kos = p.Value.KO, Perfects = p.Value.Perfects, Damage = p.Value.Degats })
                : null;
    private string? _refus;
    private DateTime? _validerDepuis;
    private DateTime? _annulerDepuis;
    private DateTime? _toutQuitterDepuis;
    private string _glypheValider = "button_a";
    private string _glypheAnnuler = "button_b";
    private string _glypheX = "button_x";
    private string _glypheL = "button_l";
    private string _glypheR = "button_r";
    private string _langue = "";

    /// <summary>Un passage d'une gameroom a l'autre a la fois (FOR PLAYERS… et FOR FRIENDS, 28/10).</summary>
    private readonly SemaphoreSlim _changementDeSalle = new(1, 1);

    /// <summary>
    /// Une rencontre MULTIPLAYER classee (ELO) tourne sur cette borne (pose par MultiplayerLaunchService) : une invitation
    /// recue n'y parait pas, elle attend le retour dans ES (decision du user du 28/10).
    /// </summary>
    public Func<bool>? RencontreClasseeEnCours { get; set; }

    private readonly IServiceProvider? _services;

    /// <summary>Les cartes du film de la rencontre (lot M4, 08/11) : l'ecran de lancement et l'ecran de fin, notes tels qu'ils paraissent.</summary>
    private readonly MultiplayerCartesDuFilm? _cartesDuFilm;
    private string _roomDuResultat = "";
    private int? _dureeDuResultat;
    private DateTime _resultatDepuis;

    /// <summary>Le resultat a pris la manette : s'il la perd, il se ferme (voir RendreLaMain).</summary>
    private bool _resultatALaMain;
    private CancellationTokenSource? _retour;
    private string _texteDuBandeau = "";

    // LES INVITATIONS CIBLEES (04/12) : l'heure d'arrivee de chaque invitation (la plus recente en haut), celles que le joueur a refusees (la salle de
    // l'hote reste rejoignable : elles se montrent encore tant que le site les renvoie), les lignes deja montrees au journal, les noms d'aventures lus.
    private readonly Dictionary<string, DateTime> _recuesLe = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invitationsRefusees = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invitationsAffichees = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _nomsDAventures = new(StringComparer.Ordinal);
    private DateTime _presenteeDepuis;

    /// <summary>
    /// La presentation ne dure pas plus : au-dela, la partie ne s'est pas ouverte, le joueur retrouve ES. Le meme delai que
    /// la plateforme laisse a l'hote pour publier sa session (3 min depuis le 25/10 : 60 s pour que le jeu soit pret).
    /// </summary>
    private static readonly TimeSpan PresentationMax = TimeSpan.FromMinutes(3);

    public MultiplayerPanelService(
        MultiplayerSessionService session,
        LeaderboardOverlayService overlay,
        InterfaceTextService textes,
        EmulationStationSettingsService reglages,
        IOptionsMonitor<ApiExposeOptions> options,
        ILogger<MultiplayerPanelService> journal,
        MultiplayerToastOverlay? cartes = null,
        ApiContext? contexte = null,
        MediaRuntimeState? etatDesMedias = null,
        RetroBat.Api.Avatar.AvatarSheetStore? planches = null,
        RetroBat.Api.Replay.Sharing.ReplayRelayService? relais = null,
        RetroAchievementsService? retroAchievements = null,
        RetroBat.Domain.Interfaces.IEventBus? bus = null,
        RetroBat.Domain.Interfaces.IEmulationStationNotificationService? notifications = null,
        IServiceProvider? services = null,
        MultiplayerCartesDuFilm? cartesDuFilm = null)
    {
        _cartesDuFilm = cartesDuFilm;
        _services = services;
        _notifications = notifications;
        _planches = planches;
        _relaisDesPlanches = relais;
        _retroAchievements = retroAchievements;
        _session = session;
        _overlay = overlay;
        _textes = textes;
        _reglages = reglages;
        _options = options;
        _journal = journal;
        _cartes = cartes;
        _contexte = contexte;
        _etatDesMedias = etatDesMedias;
        _session.Change += SurChangement;
        _session.DansLaCollection = () => DansLaCollection && !EnJeu();
        _session.CarrouselCourant = () => Carrousel;
        // En partie pour le site jusqu'a la fermeture de l'ecran de fin : l'echeance d'une invitation attend le retour (30/10).
        _session.EnPartie = () =>
        {
            lock (_verrou)
            {
                return EnJeu() || _mode == Mode.Resultat;
            }
        };
        _session.Propositions += SurPropositions;
        // ES FERME, PLUS DE PANNEAU (2026-10-26, borne de falken) : le panneau reste ouvert quand il rend la main a ES ;
        // ES ferme, il restait sur le bureau jusqu'a l'arret de l'API. Il part avec ES, cartes comprises.
        _sortieDEs = bus?.Subscribe<RetroBat.Domain.Events.EventEnvelope>(e =>
        {
            switch (e.Type)
            {
                case "ui.frontend.stopped":
                    QuandEsSeFerme();
                    break;
                case "ui.game.started":
                    EndormirLaSelection();
                    break;
                case "ui.game.ended":
                    lock (_verrou)
                    {
                        _finDePartieUtc = DateTime.UtcNow;
                    }

                    RafraichirLesCartesApres(InvitationApresUnePartie + TimeSpan.FromMilliseconds(200));
                    break;
                case "panel.input.pressed" or "ui.game.selected.raw" or "ui.system.selected.raw":
                    ReveillerLaSelection();
                    break;
            }
        });
    }

    /// <summary>
    /// LA SELECTION DORT PENDANT UNE PARTIE (retour du user du 26/10 : au sortir d'une partie et de son ecran de fin, la
    /// carte « Votre selection » clignotait). Elle s'efface au lancement d'un jeu et ne revient qu'au premier geste du
    /// joueur dans ES : un appui, un jeu ou un systeme selectionne. Ni le « game-selected » qu'ES envoie de lui-meme apres
    /// une partie, ni l'appui qui ferme l'ecran de fin ne la reveillent : il faut le panneau ferme depuis 2 s et la partie
    /// finie depuis 3 s.
    /// </summary>
    private bool _selectionEndormie;
    private DateTime _fermeDepuisUtc = DateTime.MinValue;
    private DateTime _finDePartieUtc = DateTime.MinValue;

    /// <summary>
    /// L'INVITATION AU RETOUR D'UNE PARTIE (decisions du user du 30/10) : elle ne parait que 5 s apres le retour dans ES (la
    /// partie finie, l'ecran de fin ferme), le temps que le joueur se retrouve ; et seule une invitation visible se prend ou
    /// se refuse : une invitation qu'il ne voit pas ne prend jamais son appui long. Le site met son echeance en pause pendant
    /// la partie et lui laisse le temps de decider a son retour.
    /// </summary>
    private static readonly TimeSpan InvitationApresUnePartie = TimeSpan.FromSeconds(5);

    /// <summary>L'heure ou l'ecran de fin d'une partie MULTIPLAYER s'est ferme : le retour dans ES.</summary>
    private DateTime _resultatFermeUtc = DateTime.MinValue;

    /// <summary>Les cartes se recomposent un peu apres : une invitation retenue y parait a son heure.</summary>
    private void RafraichirLesCartesApres(TimeSpan delai)
        => _ = Task.Run(async () =>
        {
            await Task.Delay(delai).ConfigureAwait(false);
            MettreAJourLeBandeau();
        });

    private void EndormirLaSelection()
    {
        lock (_verrou)
        {
            if (_selectionEndormie)
            {
                return;
            }
            _selectionEndormie = true;
        }
        MettreAJourLeBandeau();
    }

    private void ReveillerLaSelection()
    {
        lock (_verrou)
        {
            var maintenant = DateTime.UtcNow;
            if (!_selectionEndormie || _mode != Mode.Ferme
                || maintenant - _fermeDepuisUtc < TimeSpan.FromSeconds(2)
                || maintenant - _finDePartieUtc < TimeSpan.FromSeconds(3)
                || EnJeu())
            {
                return;
            }
            _selectionEndormie = false;
        }
        MettreAJourLeBandeau();
    }

    private bool _classementOuvert;

    /// <summary>
    /// LE CLASSEMENT DE L'APPUI LONG EST OUVERT (retour du user du 26/10) : le menu du jeu d'ES s'ouvre a droite, et la
    /// carte « Votre selection » du haut a droite en cachait le debut. Elle se tait le temps du panneau ; une invitation,
    /// elle, passe toujours.
    /// </summary>
    public void PoserLeClassementOuvert(bool ouvert)
    {
        lock (_verrou)
        {
            if (_classementOuvert == ouvert)
            {
                return;
            }
            _classementOuvert = ouvert;
        }
        MettreAJourLeBandeau();
    }

    private readonly RetroBat.Domain.Interfaces.IEmulationStationNotificationService? _notifications;
    private readonly HashSet<string> _propositionsVues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _messagesAEnvoyer = new();
    private DateTime _dernierMessageUtc = DateTime.MinValue;
    private bool _envoiEnCours;
    private static readonly TimeSpan EspacementDesMessages = TimeSpan.FromSeconds(3);

    /// <summary>
    /// « X PROPOSE DE JOUER A Y » (demande du user du 26/10) : un joueur que ce compte suit attend dans une gameroom, les
    /// deux bornes montrent la collection MULTIPLAYER, et celle-ci a le meme jeu ET le meme contenu. Un message d'ES par
    /// salle et par joueur, jamais plus d'un toutes les 3 s.
    /// </summary>
    private void SurPropositions(IReadOnlyList<MultiplayerProposition> propositions)
    {
        if (_notifications is null || !DansLaCollection || EnJeu())
        {
            return;
        }

        var langue = Langue();
        lock (_verrou)
        {
            foreach (var proposition in propositions)
            {
                if (proposition.From is not { } de || !_propositionsVues.Add(proposition.Room + "|" + de.Handle)
                    || _session.JeuCompatible(proposition.Game, proposition.Content) is not { } jeu)
                {
                    continue;
                }

                var message = _textes.Format("multiplayer.proposal", langue, ("player", de.Pseudo), ("game", jeu.Game.Name));
                _messagesAEnvoyer.Enqueue(message.StartsWith("multiplayer.", StringComparison.Ordinal)
                    ? de.Pseudo + " wants to play " + jeu.Game.Name
                    : message);
            }

            if (_messagesAEnvoyer.Count == 0 || _envoiEnCours)
            {
                return;
            }
            _envoiEnCours = true;
        }

        _ = Task.Run(EnvoyerLesPropositionsAsync);
    }

    private async Task EnvoyerLesPropositionsAsync()
    {
        while (true)
        {
            TimeSpan attente;
            lock (_verrou)
            {
                if (_messagesAEnvoyer.Count == 0)
                {
                    _envoiEnCours = false;
                    return;
                }
                attente = _dernierMessageUtc + EspacementDesMessages - DateTime.UtcNow;
            }

            if (attente > TimeSpan.Zero)
            {
                await Task.Delay(attente).ConfigureAwait(false);
            }

            string message;
            lock (_verrou)
            {
                message = _messagesAEnvoyer.Dequeue();
                _dernierMessageUtc = DateTime.UtcNow;
            }

            // Sorti de la collection ou parti jouer entre-temps : le message n'a plus lieu d'etre.
            if (!DansLaCollection || EnJeu())
            {
                continue;
            }
            try
            {
                await _notifications!.NotifyAsync(message).ConfigureAwait(false);
                _journal.LogInformation("MULTIPLAYER : proposition annoncee dans ES ({Message})", message);
            }
            catch (Exception ex)
            {
                _journal.LogDebug(ex, "MULTIPLAYER : proposition non annoncee");
            }
        }
    }

    /// <summary>ES vient de se fermer : rien du MULTIPLAYER ne reste a l'ecran.</summary>
    internal void QuandEsSeFerme()
    {
        bool ouvert;
        lock (_verrou)
        {
            ouvert = _mode != Mode.Ferme;
        }

        if (ouvert)
        {
            _journal.LogInformation("MULTIPLAYER : EmulationStation fermee, le panneau se ferme");
            Fermer();
        }
        _cartes?.Cacher();
    }

    /// <summary>MULTIPLAYER est-il a l'ecran ? Tant qu'il l'est, les gestes viennent ici.</summary>
    public bool Ouvert
    {
        get { lock (_verrou) return _mode != Mode.Ferme; }
    }

    /// <summary>Le bouton « valider » tenu depuis cet instant, quand un ecran MULTIPLAYER a l'appui ; null sinon.</summary>
    public DateTime? ValiderTenuDepuis
    {
        get { lock (_verrou) return _validerDepuis; }
    }

    /// <summary>L'ecran MULTIPLAYER montre, pour le journal : panneau, presentation (et sa tenue), resultat (et sa manette).</summary>
    public string EcranAffiche
    {
        get
        {
            lock (_verrou)
            {
                return _mode switch
                {
                    Mode.Resultat => "resultat, manette " + (_resultatALaMain ? "prise" : "laissee a ES"),
                    Mode.Presentation => "presentation" + (_tenirLeLancement ? " tenue devant le jeu" : string.Empty),
                    _ => _mode.ToString().ToLowerInvariant(),
                };
            }
        }
    }

    /// <summary>Le panneau des gamerooms est-il a l'ecran ? Ni la presentation d'un lancement, ni un resultat.</summary>
    public bool PanneauAffiche
    {
        get { lock (_verrou) return _mode == Mode.Panneau; }
    }

    /// <summary>Le panneau des gamerooms est a l'ecran et ES a la main : un « gauche » y entrerait.</summary>
    public bool AttendQuOnEntre
    {
        get { lock (_verrou) return _mode == Mode.Panneau && _modele.Etat == MultiplayerPanelModel.Foyer.MenuEs; }
    }

    /// <summary>MULTIPLAYER est-il en service sur cette borne ?</summary>
    public bool Actif => _options.CurrentValue.NelfePlay is { Enabled: true } np && (np.ShowMultiplayerCollection || np.ShowAdventureCollection);

    /// <summary>
    /// Le carrousel montre-t-il la collection MULTIPLAYER ? C'est le carrousel qui compte, pas le systeme du
    /// jeu : a la selection d'un jeu, l'API prend le systeme du jeu (« fbneo »), meme dans une collection
    /// (vu le 22/10 : l'appui long ouvrait le classement).
    /// </summary>
    public bool DansLaCollection
        => string.Equals(_etatDesMedias?.CarouselSystemId, MultiplayerCollectionSyncService.CollectionName, StringComparison.OrdinalIgnoreCase)
           || string.Equals(_etatDesMedias?.CarouselSystemId, RetroBat.Api.Adventure.AdventureCollection.Nom, StringComparison.OrdinalIgnoreCase);

    /// <summary>Le carrousel tel que l'API le connait, pour le journal de l'appui long.</summary>
    public string Carrousel => _etatDesMedias?.CarouselSystemId ?? string.Empty;

    // ── le panneau ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// L'APPUI LONG sur un jeu de la collection : le joueur rejoint une gameroom et le panneau s'ouvre.
    /// Rend faux quand le jeu n'est pas MULTIPLAYER sur cette borne.
    /// </summary>
    public async Task<bool> OuvrirAsync(string cheminDuJeu, string glypheValider, string glypheAnnuler, CancellationToken ct, bool rejoindre = true,
        string glypheX = "", string glypheL = "", string glypheR = "")
    {
        var jeu = _session.JeuDe(cheminDuJeu);
        if (jeu is null)
        {
            _journal.LogInformation("MULTIPLAYER : {Chemin} n'est pas un jeu de la collection", cheminDuJeu);
            return false;
        }

        // UN JEU DEMARRE SUR CETTE BORNE : l'appui long ne rouvre pas le panneau (il rejoindrait une salle, et B maintenu la
        // quitterait en plein lancement : 25/10, session refusee, invite jamais connecte). La presentation revient.
        if (_session.LancementEnCours is { } enLancement
            && _session.Etat.Rooms.FirstOrDefault(room => room.Room == enLancement) is { } salle)
        {
            _journal.LogInformation("MULTIPLAYER : {Room} est en cours de lancement, l'appui long remontre l'attente", enLancement);
            AnnoncerLeLancement(salle, _session.JeuDeLaRoom(salle));
            return true;
        }

        // ADVENTURE (04/12) : jamais un panneau vide. On lit d'abord les aventures (3 s au plus) : sans salle, sans offre et sans moyen d'en creer
        // (site injoignable), le panneau ne s'ouvre pas ; le refus se dit par la carte passagere du haut.
        if (_session.EstUneAventure(jeu) && _session.AventuresDuJeu is { } lireLesAventures)
        {
            RetroBat.Api.Adventure.AventuresDuJeu? lues = null;
            var lecture = lireLesAventures(jeu, ct);
            try
            {
                if (await Task.WhenAny(lecture, Task.Delay(TimeSpan.FromSeconds(3), ct)).ConfigureAwait(false) == lecture)
                {
                    lues = await lecture.ConfigureAwait(false);
                    lock (_verrou) _aventures = new AventuresDuJeuEtat(jeu.Game.Id, lues);
                }
                else
                {
                    lues = new RetroBat.Api.Adventure.AventuresDuJeu(string.Empty, 2, []);   // lent : on ouvre, la liste arrivera
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                _journal.LogDebug(ex, "ADVENTURE : aventures du jeu non lues a l'ouverture");
            }

            var avecSalle = _session.Etat.Rooms.Any(room => room.Game == jeu.Game.Id && room.State != "finished");
            bool avecInvitation;
            lock (_verrou)
            {
                avecInvitation = InvitationsDAventureDuJeu(jeu.Game.Id).Count > 0;
            }

            var avecOffre = avecInvitation || OffreDEntreeAventure(lues, avecSalle, Texte) is not null;
            if (!PeutOuvrirLePanneauAventure(lues, avecSalle, avecOffre))
            {
                _journal.LogInformation("ADVENTURE : {Jeu} sans salle, sans offre et sans liste (site muet) : le panneau ne s'ouvre pas", jeu.Game.Id);
                Signaler(Texte("adventure.new.offline", "ADVENTURES UNAVAILABLE (OFFLINE)"));
                return false;
            }
        }

        lock (_verrou)
        {
            _jeuOuvert = jeu;
            _ouvertEnAventure = _session.EstUneAventure(jeu);
            _refus = null;
            _amis = [];
            _amisLus = false;
            _glypheValider = glypheValider.Length > 0 ? glypheValider : _glypheValider;
            _glypheAnnuler = glypheAnnuler.Length > 0 ? glypheAnnuler : _glypheAnnuler;
            _glypheX = glypheX.Length > 0 ? glypheX : _glypheX;
            _glypheL = glypheL.Length > 0 ? glypheL : _glypheL;
            _glypheR = glypheR.Length > 0 ? glypheR : _glypheR;
            _langue = "";
            _mode = Mode.Panneau;
            _retour?.Cancel();
            _modele.Ouvrir();
            // ADVENTURE (04/12) : l'onglet par defaut est la salle si le joueur y est, MY ADVENTURES s'il a une invitation ou une aventure, NEW ADVENTURE sinon.
            if (EnAventure(jeu))
            {
                var aventuresLues = _aventures is { } lueALOuverture && lueALOuverture.Jeu == jeu.Game.Id ? lueALOuverture.Contenu.Lignes?.Count ?? 0 : 0;
                _modele.PlacerSurLOnglet(OngletDEntreeAventure(RoomDuJeu() is not null, InvitationsDAventureDuJeu(jeu.Game.Id).Count, aventuresLues));
            }
        }

        _session.PanneauOuvert = true;
        MettreAJourLeBandeau();
        _overlay.OuvrirMultiplayer(EsMenuStyle.Lire(_journal), Composer());
        _journal.LogInformation("MULTIPLAYER : panneau ouvert sur {Jeu}", jeu.Game.Id);

        // ADVENTURE (27/11) : regarder le panneau n'assoit plus le joueur dans une salle (trois salles en attente pour trois coups d'oeil). On
        // y entre par une action : inviter un ami, choisir une aventure (A), appui long sur NEW ADVENTURE. Les salles de brouillon restees seules
        // des autres jeux se ferment.
        var enAventure = EnAventure(jeu);
        _ = Task.Run(() => QuitterLesSallesSeulesAsync(jeu.Game.Id));
        if (enAventure) _ = ChargerLesAventuresAsync(jeu);
        if (JeuAHeros(jeu, enAventure)) _ = ChargerLesHerosAsync(jeu);
        if (rejoindre && !enAventure)
        {
            var refus = await _session.RejoindreAsync(cheminDuJeu, ct).ConfigureAwait(false);
            lock (_verrou)
            {
                _refus = refus;
                // L'appui long l'a mene dans une gameroom d'amis (la sienne, ou celle d'un ami qui l'attend) : FOR FRIENDS.
                // Jamais un joueur qui a deja navigue (defaut du 04/12) : seule la porte change alors.
                if (RoomDuJeu() is { EntreAmis: true } && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers)
                {
                    var avant = _modele.IndexOnglet;
                    var deplace = _modele.PlacerSiPasNavigue(MultiplayerPanelModel.Onglet.WaitingForFriends);
                    _journal.LogInformation("MULTIPLAYER : placement tardif sur WAITING FOR FRIENDS ({Suite}, onglet {Avant} -> {Apres})",
                        deplace ? "fait" : "ignore, le joueur a deja navigue", avant, _modele.IndexOnglet);
                }
            }
        }

        Rafraichir();
        _ = ChargerLesAmisAsync(ct);
        return true;
    }

    /// <summary>
    /// D'UNE GAMEROOM A L'AUTRE (demande du user du 28/10) : sur WAITING FOR FRIENDS, le joueur passe dans la gameroom d'amis
    /// (celle d'un ami, sinon la sienne) ; revenu sur FOR PLAYERS…, dans une gameroom publique. INVITE ne change rien : on y
    /// arrive par FOR FRIENDS, et l'invitation fait entrer l'ami dans la gameroom d'amis.
    /// </summary>
    private async Task ChangerDeGameroomAsync()
    {
        // Une aventure n'a ni gameroom publique ni d'amis a choisir : un seul onglet de salle (l'autre commence une aventure, A maintenu).
        if (_jeu is { } enAventure && EnAventure(enAventure))
        {
            return;
        }

        // Deuxieme garde : jamais de changement de salle quand la salle du joueur est une salle d'aventure, quel que soit le mode lu.
        if (_session.Etat.Rooms.Any(room => room.AdventureId is not null && room.State != "finished" && _jeuOuvert is { } o && room.Game == o.Game.Id))
        {
            return;
        }

        await _changementDeSalle.WaitAsync().ConfigureAwait(false);
        try
        {
            string? sorte;
            MultiplayerInstalledGame? jeu;
            lock (_verrou)
            {
                jeu = _jeu;
                var room = RoomDuJeu();
                sorte = _mode != Mode.Panneau ? null : _modele.OngletCourant switch
                {
                    MultiplayerPanelModel.Onglet.WaitingForFriends when room is not { EntreAmis: true } => MultiplayerSortes.Amis,
                    MultiplayerPanelModel.Onglet.WaitingForPlayers when room is null or { EntreAmis: true } => MultiplayerSortes.Publique,
                    _ => null,
                };
            }

            if (sorte is null || jeu is null)
            {
                return;
            }

            var refus = await _session.RejoindreAsync(jeu.Path, CancellationToken.None, sorte).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : {Jeu}, passage en gameroom {Sorte} ({Statut})", jeu.Game.Id,
                sorte == MultiplayerSortes.Amis ? "d'amis" : "publique", refus ?? "ok");
            lock (_verrou)
            {
                _refus = refus;
            }

            Rafraichir();
        }
        finally
        {
            _changementDeSalle.Release();
        }
    }

    /// <summary>L'onglet NEW ADVENTURE : les aventures de ce jeu et ce que A maintenu va faire, lus chez le site.</summary>
    private AventuresDuJeuEtat? _aventures;

    private sealed record AventuresDuJeuEtat(string Jeu, RetroBat.Api.Adventure.AventuresDuJeu Contenu);

    private async Task ChargerLesAventuresAsync(MultiplayerInstalledGame jeu)
    {
        if (_session.AventuresDuJeu is not { } lire)
        {
            return;
        }

        try
        {
            var contenu = await lire(jeu, CancellationToken.None).ConfigureAwait(false);
            lock (_verrou)
            {
                _aventures = new AventuresDuJeuEtat(jeu.Game.Id, contenu);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal.LogDebug(ex, "ADVENTURE : aventures du jeu non lues");
        }

        Rafraichir();
    }

    /// <summary>A sur une ligne de la liste : cette aventure devient l'aventure courante, sa seance s'ouvre et l'onglet ADVENTURE la montre.</summary>
    private async Task ChoisirLAventureAsync()
    {
        MultiplayerInstalledGame? jeu;
        string? aventure;
        LigneDInvitation? invitee = null;
        lock (_verrou)
        {
            jeu = _jeu;
            // Les lignes d'INVITATION sont en tete de la liste (04/12) : A sur l'une d'elles rejoint la salle de l'hote.
            var invitations = jeu is null ? [] : InvitationsDAventureDuJeu(jeu.Game.Id);
            var rang = _modele.Ligne - invitations.Count;
            if (_modele.Ligne >= 0 && _modele.Ligne < invitations.Count)
            {
                invitee = invitations[_modele.Ligne];
            }

            var lignes = jeu is not null && _aventures is { } lu && lu.Jeu == jeu.Game.Id ? lu.Contenu.Lignes : null;
            aventure = lignes is not null && rang >= 0 && rang < lignes.Count ? lignes[rang].Id : null;
        }

        if (invitee is not null)
        {
            if (!invitee.Jouable)
            {
                lock (_verrou) _refus = invitee.Raison ?? RetroBat.Api.Adventure.AdventureRefus.ContenuAbsent;
                Rafraichir();
                return;
            }

            await AccepterInvitationAsync(invitee.Invitation).ConfigureAwait(false);
            return;
        }

        if (jeu is null || aventure is null)
        {
            return;
        }

        // Une ligne grisee (le contenu exact de l'aventure manque a cette borne) ne se choisit pas : la raison est dite, rien ne s'ouvre.
        if (_aventures is { } vues && vues.Contenu.Lignes?.FirstOrDefault(l => l.Id == aventure) is { Jouable: false } grisee)
        {
            lock (_verrou) _refus = grisee.Raison ?? RetroBat.Api.Adventure.AdventureRefus.ContenuAbsent;
            Rafraichir();
            return;
        }

        var refus = await _session.ChoisirAventureAsync(jeu, aventure, CancellationToken.None).ConfigureAwait(false);
        _journal.LogInformation("ADVENTURE : aventure {Aventure} choisie pour {Jeu} ({Statut})", aventure, jeu.Game.Id, refus ?? "ok");
        lock (_verrou)
        {
            _refus = refus ?? "adventure_selected";
            if (refus is null)
            {
                _modele.PlacerSurLOnglet(MultiplayerPanelModel.Onglet.WaitingForFriends);
            }
        }

        _ = ChargerLesAventuresAsync(jeu);
        Rafraichir();
    }

    private string? _copieFaite;

    /// <summary>X sur une ligne de la liste : DUPLIQUER cette aventure (<c>POST {id}/duplicate</c>), puis la liste se relit et montre « copie de X ».</summary>
    private async Task DupliquerLAventureAsync()
    {
        MultiplayerInstalledGame? jeu;
        string? aventure;
        lock (_verrou)
        {
            jeu = _jeu;
            var rang = _modele.Ligne - (jeu is null ? 0 : InvitationsDAventureDuJeu(jeu.Game.Id).Count);
            var lignes = jeu is not null && _aventures is { } lu && lu.Jeu == jeu.Game.Id ? lu.Contenu.Lignes : null;
            aventure = lignes is not null && rang >= 0 && rang < lignes.Count ? lignes[rang].Id : null;
        }

        if (jeu is null || aventure is null || _session.DupliquerUneAventure is not { } dupliquer)
        {
            return;
        }

        var (nom, raison) = await dupliquer(aventure, CancellationToken.None).ConfigureAwait(false);
        _journal.LogInformation("ADVENTURE : aventure {Aventure} dupliquee ({Statut})", aventure, raison ?? "ok");
        lock (_verrou)
        {
            _copieFaite = nom;
            _refus = raison is null ? "adventure_duplicated" : raison;
        }

        _ = ChargerLesAventuresAsync(jeu);
        Rafraichir();
    }

    /// <summary>
    /// PARTIR (04/12) : A maintenu sur l'onglet du milieu. Sans salle, la salle d'une aventure NEUVE s'ouvre (brouillon et seance) et les amis invites
    /// y prennent place ; avec une salle d'amis en attente dont le joueur est l'ouvreur, les presents (deux au moins) font le nombre de joueurs, ce qui
    /// lance la partie. Le site n'a pas de route de depart a un seul joueur : seul ou en attente, le joueur voit « attente des autres ».
    /// </summary>
    private async Task PartirAsync(MultiplayerInstalledGame jeu)
    {
        // Le havre se ferme avant l'aventure (le heros est depose et libere) : le groupe part de la ville de l'aventure.
        if (Havre is { EnCours: true } havreOuvert)
        {
            // L'aventure part avec le heros du havre, a l'etage du portail franchi (0 : A maintenu, la ville).
            int etage;
            lock (_verrou)
            {
                etage = _niveauDeDepart;
                _niveauDeDepart = 0;
            }

            havreOuvert.NoterLeDepartEnAventure(etage);
            await havreOuvert.QuitterAsync().ConfigureAwait(false);
        }

        var room = RoomDuJeu();
        if (room is null)
        {
            _journal.LogInformation("ADVENTURE : A maintenu sans salle, la salle d'une aventure neuve s'ouvre ({Jeu})", jeu.Game.Id);
            await NouvelleAventureAsync(jeu).ConfigureAwait(false);
            return;
        }

        var presents = room.Players.Count(j => j.Present);
        if (room.State is not ("waiting" or "countdown") || !room.Owner || presents < 2)
        {
            lock (_verrou)
            {
                _refus = room.State is not ("waiting" or "countdown") ? "session_running" : !room.Owner ? "not_owner" : "waiting_players";
            }

            _journal.LogInformation("ADVENTURE : A maintenu, depart impossible (etat {Etat}, ouvreur {Ouvreur}, presents {Presents})", room.State, room.Owner, presents);
            Rafraichir();
            return;
        }

        if (presents >= room.Max)
        {
            return;   // la salle est complete : le decompte part tout seul
        }

        var refus = await _session.ReglerAsync(room.Room, presents).ConfigureAwait(false);
        _journal.LogInformation("ADVENTURE : A maintenu, depart a {Joueurs} joueurs ({Statut})", presents, refus ?? "ok");
        lock (_verrou)
        {
            _refus = refus;
        }

        Rafraichir();
    }

    private async Task NouvelleAventureAsync(MultiplayerInstalledGame jeu)
    {
        var refus = await _session.NouvelleAventureAsync(jeu, CancellationToken.None).ConfigureAwait(false);
        _journal.LogInformation("ADVENTURE : nouvelle aventure de {Jeu} ({Statut})", jeu.Game.Id, refus ?? "ok");
        lock (_verrou)
        {
            _refus = refus;
            if (refus is null)
            {
                _modele.PlacerSurLOnglet(MultiplayerPanelModel.Onglet.WaitingForFriends);
                // Le joueur voit que ca a marche : la salle de la nouvelle aventure, et un mot.
                _refus = "adventure_started";
            }
        }

        _ = ChargerLesAventuresAsync(jeu);
        Rafraichir();
    }

    /// <summary>
    /// LA TOUCHE X DE FOR FRIENDS (28/10) : l'ouvreur de la gameroom d'amis fait passer le nombre de joueurs attendus au
    /// suivant (jusqu'au maximum du jeu, puis retour a ceux qui sont la). Rien ailleurs.
    /// </summary>
    public void Joueurs()
    {
        // REFUS D'UNE INVITATION (04/12) : X sur la ligne d'une invitation la refuse. Seul geste de refus, et seulement dans le panneau du jeu.
        if (RefuserLaLigneChoisie())
        {
            return;
        }

        // ADVENTURE v2.2 : sur une LIGNE de la liste des aventures, X la DUPLIQUE (nouvelle aventure partie de sa derniere sauvegarde ; l'originale ne change pas).
        if (_modele.ListeDAventures && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers && _modele.Ligne >= 0)
        {
            _ = Task.Run(DupliquerLAventureAsync);
            return;
        }

        MultiplayerRoom? room;
        lock (_verrou)
        {
            if (_mode != Mode.Panneau || _modele.Etat != MultiplayerPanelModel.Foyer.Panneau
                || _modele.OngletCourant != MultiplayerPanelModel.Onglet.WaitingForFriends)
            {
                return;
            }

            room = RoomDuJeu();
        }

        // ADVENTURE (28/11) : X ne se tait plus pour un joueur qui n'a pas ouvert la salle (le site ne laisse regler qu'a celui qui l'a ouverte) :
        // le panneau le dit. Les gamerooms MULTIPLAYER gardent leur silence d'avant.
        if (room is { EntreAmis: true, AdventureId: not null, State: "waiting" or "countdown" } && (!room.Owner || room.GameMax <= 2))
        {
            lock (_verrou)
            {
                _refus = !room.Owner ? "not_owner" : "size_refused";
            }

            Rafraichir();
            return;
        }

        if (room is not { EntreAmis: true, Owner: true, State: "waiting" or "countdown" } || room.GameMax <= 2)
        {
            return;
        }

        var suivante = MultiplayerPanelModel.TailleSuivante(room.Max, room.Players.Count, room.GameMax);
        _ = Task.Run(async () =>
        {
            var refus = await _session.ReglerAsync(room.Room, suivante).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : gameroom d'amis {Room}, {Joueurs} joueurs attendus ({Statut})", room.Room, suivante, refus ?? "ok");
            lock (_verrou)
            {
                _refus = refus;
            }

            Rafraichir();
        });
    }

    /// <summary>
    /// X REFUSE L'INVITATION CHOISIE (04/12) : sur une ligne d'invitation de MY ADVENTURES ; dans un panneau MULTIPLAYER, quand une invitation de ce
    /// jeu attend et que X n'a pas deja un autre sens (le nombre de joueurs de l'ouvreur d'une salle d'amis). Rend vrai quand le geste a ete pris.
    /// </summary>
    private bool RefuserLaLigneChoisie()
    {
        string? identifiant = null;
        lock (_verrou)
        {
            if (_jeu is not { } jeu)
            {
                return false;
            }

            var aventure = EnAventure(jeu);
            var surLaListe = aventure && _modele.ListeDAventures && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers;
            var invitations = InvitationsCiblees.PourLePanneau(LesInvitations(), jeu.Game.Id, aventure ? GenreDInvitation.Aventure : GenreDInvitation.Multiplayer);
            LigneDInvitation? choisie = aventure
                ? surLaListe && _modele.Ligne >= 0 && _modele.Ligne < invitations.Count ? invitations[_modele.Ligne] : null
                : XEstLibrePourRefuser() ? invitations.FirstOrDefault() : null;
            if (InvitationsCiblees.GesteRefuse(_mode == Mode.Panneau, _modele.Etat == MultiplayerPanelModel.Foyer.Panneau, choisie is not null, GesteDuJoueur.X) && choisie is not null)
            {
                identifiant = choisie.Invitation;
            }
        }

        if (identifiant is null)
        {
            return false;
        }

        RefuserInvitation(identifiant);
        return true;
    }

    /// <summary>X du panneau MULTIPLAYER est libre pour refuser, sauf pour l'ouvreur d'une salle d'amis qui regle le nombre de joueurs. Sous le verrou.</summary>
    private bool XEstLibrePourRefuser()
        => !(_modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForFriends
             && RoomDuJeu() is { EntreAmis: true, Owner: true, GameMax: > 2, State: "waiting" or "countdown" });

    /// <summary>
    /// LE MODE DE LA SALLE (decision du user du 02/12) : sur un jeu de niveau NelfePlay, la touche L fait passer NELFEPLAY a CLASSIC et
    /// inversement. Le mode est celui de la salle a son ouverture : le joueur change donc de salle (il quitte la sienne et entre dans
    /// une salle de l'autre mode, ou en ouvre une), tant que la sienne n'est pas lancee ni dans ses dernieres secondes (le site
    /// refuse alors, <c>locked</c>). Rien pour un jeu de niveau Classique, qui a toujours ses succes en hardcore.
    /// </summary>
    public void ChangerLeMode()
    {
        MultiplayerInstalledGame? jeu;
        string? sorte;
        lock (_verrou)
        {
            if (_mode != Mode.Panneau || _modele.Etat != MultiplayerPanelModel.Foyer.Panneau
                || _modele.OngletCourant is not (MultiplayerPanelModel.Onglet.WaitingForPlayers or MultiplayerPanelModel.Onglet.WaitingForFriends))
            {
                return;
            }

            jeu = _jeuOuvert;
            var room = RoomDuJeu();
            if (jeu is null || !_session.ProposeLesDeuxModes(jeu) || room is { State: not ("waiting" or "countdown") })
            {
                return;
            }

            sorte = _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForFriends ? MultiplayerSortes.Amis : MultiplayerSortes.Publique;
        }

        _ = Task.Run(async () =>
        {
            var mode = _session.BasculerLeMode(jeu.Game.Id);
            var refus = await _session.RejoindreAsync(jeu.Path, CancellationToken.None, sorte).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : {Jeu}, mode {Mode} voulu ({Statut})", jeu.Game.Id, mode, refus ?? "ok");
            if (refus is not null)
            {
                // Le site a refuse le changement de salle (verrou des 5 dernieres secondes, selection pleine) : le mode voulu revient.
                _session.BasculerLeMode(jeu.Game.Id);
            }

            lock (_verrou)
            {
                _refus = refus;
            }

            Rafraichir();
        });
    }

    /// <summary>Fermer sans quitter : le jeu reste dans « Votre selection » (V24-09).</summary>
    public void Fermer()
    {
        FinDuResultatPourLeVocal(Interlocked.Exchange(ref _raisonDeFermeture, null) ?? "ok");
        OublierLeLancement();
        lock (_verrou)
        {
            if (_mode == Mode.Resultat)
            {
                // Le retour dans ES : une invitation qui attend parait dans 5 s (30/10).
                _resultatFermeUtc = DateTime.UtcNow;
                RafraichirLesCartesApres(InvitationApresUnePartie + TimeSpan.FromMilliseconds(200));
            }

            _modele.Fermer();
            _mode = Mode.Ferme;
            _fermeDepuisUtc = DateTime.UtcNow;
            _validerDepuis = null;
            _annulerDepuis = null;
            _toutQuitterDepuis = null;
            _retour?.Cancel();
        }

        _session.PanneauOuvert = false;
        // L'ORDRE (04/12, la « saute » a la fermeture) : le premier plan est rendu a ES PENDANT que le panneau est encore dessine, puis le
        // panneau se cache (LeaderboardOverlayService.Fermer). La carte « YOUR SELECTION » est une AUTRE fenetre toujours au-dessus : la montrer
        // dans la meme seconde ajoutait un second changement d'affichage devant un ES plein ecran (le panneau du World Scoring n'en a pas). Elle
        // revient donc apres ES et le panneau, 700 ms plus tard.
        _overlay.Fermer();
        RafraichirLesCartesApres(TimeSpan.FromMilliseconds(700));
        _ = Task.Run(() => QuitterLesSallesSeulesAsync(null));
    }

    /// <summary>Ce qui peut asseoir le joueur dans une salle d'aventure depuis l'onglet ADVENTURE : l'aventure dont la salle l'attend (un ami y est assis). Les INVITATIONS ne sont plus des offres : ce sont des lignes de MY ADVENTURES (04/12).</summary>
    internal sealed record OffreDEntree(string Texte, string? Invitation, string? Aventure, bool Jouable = true, string? Raison = null);

    /// <summary>
    /// ENTRER DANS UNE SALLE D'AVENTURE SANS L'AVOIR OUVERTE (27/11) : ouvrir le panneau n'assoit plus personne, mais une invitation recue, ou une
    /// aventure dont je suis participant et dont la salle attend (un ami y est assis), se montre en tete de l'onglet ADVENTURE ; A y entre. L'invitation
    /// passe avant. Rien quand le joueur est deja dans une salle. Pur.
    /// </summary>
    internal static OffreDEntree? OffreDEntreeAventure(RetroBat.Api.Adventure.AventuresDuJeu? aventures, bool dejaDansUneSalle, Func<string, string, string> texte)
    {
        if (dejaDansUneSalle)
        {
            return null;
        }

        // Les aventures en cours dont la borne a le contenu passent avant celles qu'elle ne peut pas rejoindre (28/11).
        if (aventures?.Lignes?.Where(l => l.EnCours).OrderByDescending(l => l.Jouable).FirstOrDefault() is { } attend)
        {
            var qui = attend.Pseudos is { Count: > 0 } p ? p[0] : attend.Createur.Length > 0 ? attend.Createur : "?";
            return new OffreDEntree(texte("adventure.offer.waiting", "{player} is waiting for you: A to join")
                .Replace("{player}", qui, StringComparison.Ordinal), null, attend.Id, attend.Jouable, attend.Raison);
        }

        return null;
    }

    /// <summary>Cette borne a-t-elle ce jeu sur ce contenu exact (version) ? Pour griser ce qu'elle ne peut pas rejoindre.</summary>
    private bool PossedeLeContenu(string jeu, string contenu) => _session.JeuCompatible(jeu, contenu, aventure: true) is not null;

    /// <summary>
    /// LES SALLES D'AVENTURE OU PERSONNE N'EST VENU (27/11) : en attente, le joueur seul dedans, jamais celle de <paramref name="sauf"/> (le jeu
    /// du panneau qui s'ouvre). Pur.
    /// </summary>
    internal static IReadOnlyList<MultiplayerRoom> SallesSeules(IEnumerable<MultiplayerRoom> rooms, string? sauf)
        => rooms.Where(r => r.AdventureId is not null && r.State == "waiting" && r.Game != sauf && r.Players.Count(j => j.Present) <= 1).ToList();

    /// <summary>La selection d'un panneau : les salles d'aventure pour ADVENTURE, les autres pour MULTIPLAYER (en attente ou en decompte). Pur.</summary>
    internal static IEnumerable<MultiplayerRoom> SelectionDuPanneau(IEnumerable<MultiplayerRoom> rooms, bool aventure)
        => rooms.Where(r => r.State is "waiting" or "countdown" && (r.AdventureId is not null) == aventure);

    /// <summary>
    /// R MAINTENU DANS LE PANNEAU (04/12, un seul B ferme) : les salles de la selection du panneau a quitter. Jamais celle dont le jeu demarre sur
    /// cette borne (<paramref name="lancementEnCours"/>, meme garde que QuitterAsync). Pur.
    /// </summary>
    internal static IReadOnlyList<MultiplayerRoom> SallesAQuitter(IEnumerable<MultiplayerRoom> rooms, bool aventure, string? lancementEnCours)
        => SelectionDuPanneau(rooms, aventure).Where(r => lancementEnCours is null || r.Room != lancementEnCours).ToList();

    private async Task QuitterToutAsync()
    {
        var aventure = _jeu is { } jeuAffiche && EnAventure(jeuAffiche);
        Fermer();
        try
        {
            var enLancement = _session.LancementEnCours;
            var rooms = _session.Etat.Rooms.ToList();
            foreach (var room in SelectionDuPanneau(rooms, aventure))
            {
                if (enLancement is not null && room.Room == enLancement)
                {
                    _journal.LogInformation("MULTIPLAYER : R maintenu ignore, {Room} est en cours de lancement", room.Room);
                    continue;
                }

                await _session.QuitterAsync(room.Room).ConfigureAwait(false);
                _journal.LogInformation("MULTIPLAYER : gameroom {Room} de {Jeu} quittee (R maintenu, toute la selection)", room.Room, room.Game);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : R maintenu, sortie de la selection echouee");
        }
    }

    private async Task QuitterLesSallesSeulesAsync(string? sauf)
    {
        try
        {
            if (_session.LancementEnCours is not null) return;
            foreach (var room in SallesSeules(_session.Etat.Rooms, sauf))
            {
                _journal.LogInformation("ADVENTURE : salle {Room} de {Jeu} quittee, personne d'autre n'est venu", room.Room, room.Game);
                await _session.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal.LogDebug(ex, "ADVENTURE : fermeture des salles seules ignoree");
        }
    }

    /// <summary>
    /// Une autre fenetre est passee devant ES (un rendu de replay, un editeur sur un autre ecran), ou le
    /// joueur ne touche plus a rien : le panneau reste a l'ecran, on y attend un joueur. Seul le foyer revient a ES.
    /// </summary>
    public void RendreLaMain()
    {
        bool change;
        bool resultat;
        lock (_verrou)
        {
            change = _mode == Mode.Panneau && _modele.RendreLaMain();
            // Le resultat qui perd la manette ne sert plus : le « valider » du bouton OK irait aussi a ES. Avant de l'avoir
            // prise (RetroArch sort encore, ES n'est pas encore revenu), il reste.
            resultat = _mode == Mode.Resultat && _resultatALaMain && !EnJeu();
        }

        if (resultat)
        {
            _journal.LogInformation("MULTIPLAYER : le resultat perd la manette, il se ferme.");
            _raisonDeFermeture = "lost";
            Fermer();
            return;
        }

        if (change)
        {
            _journal.LogInformation("MULTIPLAYER : le panneau reste ouvert et rend la main a ES.");
            Rafraichir();
        }
    }

    /// <summary>Un jeu demarre : la fenetre s'efface sans reprendre le premier plan a l'emulateur (sauf l'ecran de lancement qui tient).</summary>
    public void FermerPourLeJeu()
    {
        if (TientLeLancement)
        {
            return;
        }

        FinDuResultatPourLeVocal("lost");
        OublierLeLancement();
        lock (_verrou)
        {
            _modele.Fermer();
            _mode = Mode.Ferme;
            _fermeDepuisUtc = DateTime.UtcNow;
            _selectionEndormie = true;
        }

        _session.PanneauOuvert = false;
        _overlay.FermerPourLeJeu();
        _cartes?.Cacher();
        _texteDuBandeau = "";
    }

    /// <summary>
    /// L'emulateur est la : la presentation s'efface, sauf l'ecran de lancement qui tient devant le jeu (la boucle du depart
    /// chez l'hote, la connexion chez l'invite).
    /// </summary>
    public void EffacerPourLeJeu()
    {
        if (!TenirDevantLeJeu())
        {
            FermerPourLeJeu();
        }
    }

    // ── la presentation et le resultat ────────────────────────────────────────────────────────────

    /// <summary>
    /// Le decompte est fini : « Les joueurs se synchronisent… » jusqu'a l'arrivee du jeu (ecrans 9 et 14 de
    /// la toile). Au niveau Classique, le message de la borne d'origine s'ajoute.
    /// </summary>
    public void AnnoncerLeLancement(MultiplayerRoom room, MultiplayerInstalledGame? jeu, bool tenir = false)
    {
        FinDuResultatPourLeVocal("replay");
        var langue = Langue();
        bool deja;
        lock (_verrou)
        {
            deja = _mode == Mode.Presentation;
            // Le lancement annonce par la plateforme passe avant celui de cette borne : la tenue s'ajoute alors.
            _tenirLeLancement |= tenir && deja;
            _mode = Mode.Presentation;
            _modele.Fermer();
            if (jeu is not null)
            {
                _ouvertEnAventure = _session.EstUneAventure(jeu);
            }

            _jeuOuvert = jeu ?? _jeuOuvert;
            _retour?.Cancel();
            if (!deja)
            {
                _presenteeDepuis = DateTime.UtcNow;
            }
        }

        _session.PanneauOuvert = false;
        _cartes?.Cacher();
        _texteDuBandeau = "";
        if (deja)
        {
            return;
        }

        // L'ECRAN DE LANCEMENT (le VS, 28/10) ; l'ancienne attente reste en secours, sans jeu connu.
        PreparerLeLancement(room, tenir);
        if (ComposerLEcranDeLancement() is { } ecran)
        {
            _overlay.OuvrirMultiplayer(EsMenuStyle.Lire(_journal), ContenuDuLancement(ecran));
            return;
        }

        var classique = room.NiveauEffectif != MultiplayerLevels.NelfePlay;
        // NIVEAU NELFEPLAY : les personnages dans l'ordre des places (00quater.10), a la place du message du Classique.
        var personnages = string.Join("  ·  ", room.Players
            .Where(joueur => joueur.Seat is not null)
            .OrderBy(joueur => joueur.Seat)
            .Select(joueur => (Place: joueur.Seat!.Value, Nom: PersonnageDe(joueur)))
            .Where(paire => paire.Nom.Length > 0)
            .Select(paire => "P" + paire.Place.ToString(CultureInfo.InvariantCulture) + " " + paire.Nom));
        _overlay.OuvrirMultiplayer(EsMenuStyle.Lire(_journal), Composer());
        _overlay.Attendre(
            _textes.Text("multiplayer.syncing", langue),
            jeu?.Game.Name ?? string.Empty,
            classique ? _textes.Text("multiplayer.classic.message", langue) : personnages,
            ProgressionDe(room));
    }

    /// <summary>
    /// Apres la partie, l'ecran de resultat (V24-17, 00quater.10) : au niveau Classique, les joueurs et la
    /// duree. Il se ferme de lui-meme au bout de 12 s ; A maintenu relance le meme jeu.
    /// </summary>
    public void MontrerLeResultat(string room, int? dureeSecondes, IReadOnlyDictionary<int, StatsDeLaPlace>? statsVues = null,
        MultiplayerStatsResultat? mesuresVues = null, IReadOnlyList<MultiplayerRang>? rangsVus = null, MultiplayerFinDeMission? missionVue = null)
    {
        lock (_verrou)
        {
            _statsVues = statsVues;
            _mesuresVues = mesuresVues;
            _rangsVus = rangsVus is { Count: > 0 } ? rangsVus : null;
            _missionVue = missionVue;
        }

        _ = Task.Run(async () =>
        {
            // L'hote annonce la fin : un ou deux sondages plus tard, la gameroom est « finished ».
            for (var essai = 0; essai < 6 && !_session.Etat.Rooms.Any(r => r.Room == room && r.State == "finished"); essai++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }

            var retour = new CancellationTokenSource();
            lock (_verrou)
            {
                _retour?.Cancel();
                _retour = retour;
                _mode = Mode.Resultat;
                _roomDuResultat = room;
                _dureeDuResultat = dureeSecondes;
                _resultatDepuis = DateTime.UtcNow;
                _resultatALaMain = false;
                _vocalPrevenu = false;
                _modele.Fermer();
            }

            // LE VOCAL RESTE PENDANT L'ECRAN DE FIN (CDC NelfeVoice §9.2) : le site compte les joueurs encore devant.
            if (Vocal is { } vocal)
            {
                _ = vocal.EcranDeFinMontreAsync(room);
            }

            // EN PLEIN ECRAN, JUSQU'A OK (retour du user du 23/10). Le resultat parait des que le coeur est decharge, souvent
            // avant que RetroArch ait fini de sortir ; il prend la manette une fois l'emulateur parti, sinon le « valider »
            // du bouton OK irait aussi a ES, qui lancerait le jeu selectionne.
            var resultat = Composer();
            _cartesDuFilm?.NoterLaFin(room, resultat, _cartesDuFilm is null ? null : ComposerLaFinDuFilm());
            _overlay.OuvrirMultiplayer(EsMenuStyle.Lire(_journal), resultat);
            try
            {
                var limite = DateTime.UtcNow + PatienceDeLaSortie;
                while (EmulatorForeground.EmulateurDeJeuTourne() && DateTime.UtcNow < limite)
                {
                    await Task.Delay(250, retour.Token).ConfigureAwait(false);
                }

                bool encore;
                lock (_verrou)
                {
                    encore = _mode == Mode.Resultat && ReferenceEquals(_retour, retour);
                }

                if (encore)
                {
                    var pris = _overlay.PrendreLeFocus();
                    lock (_verrou)
                    {
                        _resultatALaMain = pris;
                    }

                    _journal.LogInformation("MULTIPLAYER : resultat de {Room} a l'ecran, manette {Prise}", room,
                        pris ? "prise" : "refusee par Windows (ES la garde)");
                    if (pris)
                    {
                        await GarderLePremierPlanAsync(retour).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Rejouer, ou fermer a la main : rien a faire de plus.
            }
        });
    }

    /// <summary>
    /// L'ECRAN DE FIN GARDE LE PREMIER PLAN (2026-10-26, borne de falken : manette prise, ecran pourtant invisible ; sur
    /// cette machine un panneau ne se voit que s'il est la fenetre active). Pendant 6 s, s'il lui echappe, le journal dit
    /// qui l'a pris et l'ecran le reprend, une fois.
    /// </summary>
    private async Task GarderLePremierPlanAsync(CancellationTokenSource retour)
    {
        var repris = false;
        for (var tour = 0; tour < 12; tour++)
        {
            await Task.Delay(500, retour.Token).ConfigureAwait(false);
            lock (_verrou)
            {
                if (_mode != Mode.Resultat || !ReferenceEquals(_retour, retour))
                {
                    return;
                }
            }

            if (_overlay.EstAuPremierPlan())
            {
                continue;
            }

            var qui = _overlay.QuiALePremierPlan();
            if (repris)
            {
                _journal.LogInformation("MULTIPLAYER : l'ecran de fin a encore perdu le premier plan ({Qui})", qui);
                return;
            }
            repris = true;
            var pris = _overlay.PrendreLeFocus();
            _journal.LogInformation("MULTIPLAYER : l'ecran de fin avait perdu le premier plan ({Qui}), repris : {Pris}", qui, pris ? "oui" : "non");
        }
    }

    // ── les gestes ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>Une direction du DPAD : <c>left</c>, <c>right</c>, <c>up</c>, <c>down</c>.</summary>
    public void Direction(string? identite)
    {
        MultiplayerPanelModel.Effet effet;
        var sens = (identite ?? string.Empty).ToLowerInvariant();
        MultiplayerPanelModel.Foyer foyerAvant;
        int ongletAvant;
        lock (_verrou)
        {
            if (_mode != Mode.Panneau)
            {
                return;
            }

            // NIVEAU NELFEPLAY : ▲▼ change le personnage dans WAITING FOR PLAYERS (V24-04) et dans la gameroom d'amis (28/10),
            // quand nous avons la main.
            if (sens is "up" or "down" && AuChoixDuPersonnage() is ({ } salle, { } jeuNelfePlay))
            {
                _ = ChangerDePersonnageAsync(salle, jeuNelfePlay, sens == "down" ? 1 : -1);
                return;
            }

            // On entre par l'onglet de la gameroom ou l'on attend : WAITING FOR FRIENDS pour une gameroom d'amis (28/10).
            if (sens == "left" && _modele.Etat == MultiplayerPanelModel.Foyer.MenuEs)
            {
                PoserLaPorteDeLEntree();
            }

            // L'onglet de la salle se decide sur l'etat DU MOMENT (salle, offre, refus), pas sur celui du dernier dessin : une offre arrivee
            // entre deux images (lecture des aventures du site) ou une salle partie ne doit pas fausser le saut d'onglet (04/12).
            RecalculerLOngletDeSalle();
            foyerAvant = _modele.Etat;
            ongletAvant = _modele.IndexOnglet;
            effet = sens switch
            {
                "left" => _modele.Gauche(),
                "right" => _modele.Droite(),
                "up" => _modele.Haut(),
                "down" => _modele.Bas(),
                _ => MultiplayerPanelModel.Effet.Rien,
            };
        }

        NoterLeGeste("direction " + sens, effet, foyerAvant, ongletAvant);
        Appliquer(effet);
    }

    /// <summary>Pose le drapeau de l'onglet de la salle d'un jeu d'Adventure (ni salle, ni offre, ni aventure qui vient de s'ouvrir : cache). Sous le verrou.</summary>
    private void RecalculerLOngletDeSalle()
    {
        _modele.OngletDeSalleCache = false;   // 04/12 : trois onglets fixes, l'onglet du milieu est toujours la
        _modele.AvecHeroes = JeuAHeros(_jeu, _jeu is { } pourLesHeros && EnAventure(pourLesHeros));   // 05/12 : le quatrieme onglet HEROES
    }

    private void PoserLaPorteDeLEntree()
        => _modele.PoserLaPorte(_jeu is { } aventureDeLaPorte && EnAventure(aventureDeLaPorte)
            ? OngletDEntreeAventure(RoomDuJeu() is not null, InvitationsDAventureDuJeu(aventureDeLaPorte.Game.Id).Count, _aventures is { } lueDeLaPorte && lueDeLaPorte.Jeu == aventureDeLaPorte.Game.Id ? lueDeLaPorte.Contenu.Lignes?.Count ?? 0 : 0)
            : RoomDuJeu() is { EntreAmis: true }
                ? MultiplayerPanelModel.Onglet.WaitingForFriends
                : MultiplayerPanelModel.Onglet.WaitingForPlayers);

    /// <summary>
    /// L'ENTREE AUTOMATIQUE (le « gauche » de l'API quand le joueur n'a pas bouge) : sous le meme verrou que les gestes du joueur, elle ne joue rien
    /// s'il est deja entre (avant, le test et le geste etaient separes : un gauche du joueur arrive entre les deux se doublait, le panneau
    /// passait sur un autre onglet que celui que le joueur croyait voir). Vrai si elle est entree.
    /// </summary>
    public bool EntrerAutomatiquement()
    {
        MultiplayerPanelModel.Effet effet;
        MultiplayerPanelModel.Foyer foyerAvant;
        int ongletAvant;
        lock (_verrou)
        {
            if (_mode != Mode.Panneau || _modele.Etat != MultiplayerPanelModel.Foyer.MenuEs)
            {
                return false;
            }

            RecalculerLOngletDeSalle();
            PoserLaPorteDeLEntree();
            foyerAvant = _modele.Etat;
            ongletAvant = _modele.IndexOnglet;
            effet = _modele.EntrerAutomatiquement();
        }

        NoterLeGeste("entree automatique", effet, foyerAvant, ongletAvant);
        if (effet == MultiplayerPanelModel.Effet.Rien)
        {
            return false;
        }

        Appliquer(effet);
        return true;
    }

    /// <summary>Une ligne par geste dans le panneau (jamais par image) : de quoi relire un cas au journal (geste, effet, onglet et foyer avant et apres).</summary>
    private void NoterLeGeste(string geste, MultiplayerPanelModel.Effet effet, MultiplayerPanelModel.Foyer foyerAvant, int ongletAvant)
    {
        MultiplayerPanelModel.Foyer foyerApres;
        int ongletApres;
        string salle;
        lock (_verrou)
        {
            foyerApres = _modele.Etat;
            ongletApres = _modele.IndexOnglet;
            salle = RoomDuJeu() is { } room ? (room.EntreAmis ? "amis" : "publique") : "aucune";
            if (_modele.ListeDAventures)
            {
                // Adventure : de quoi relire pourquoi l'onglet de la salle etait cache ou non (04/12).
                salle += ", trois onglets fixes, refus " + (_refus ?? "aucun");
            }
        }

        _journal?.LogInformation("MULTIPLAYER : geste {Geste} -> {Effet}, onglet {Avant} -> {Apres}, foyer {FoyerAvant} -> {FoyerApres}, salle {Salle}",
            geste, effet, ongletAvant, ongletApres, foyerAvant, foyerApres, salle);
    }

    /// <summary>Le joueur est-il au choix de son personnage (onglet d'attente, la main, gameroom ouverte) ? La gameroom et le jeu.</summary>
    private (MultiplayerRoom Salle, MultiplayerGame Jeu)? AuChoixDuPersonnage()
        => _modele.Etat == MultiplayerPanelModel.Foyer.Panneau
           && _modele.OngletCourant is MultiplayerPanelModel.Onglet.WaitingForPlayers or MultiplayerPanelModel.Onglet.WaitingForFriends
           && _jeu is { ChoixOuverts: true, Game: var jeu }
           && RoomDuJeu() is { State: "waiting" or "countdown" } salle
            ? (salle, jeu)
            : null;

    /// <summary>Plusieurs choix par place (v1.0 §8.2) : celui que ▲▼ change, de 1 a <see cref="MultiplayerChoice.Picks"/>, par jeu.</summary>
    private (string Jeu, int Rang) _choixCourant = (string.Empty, 1);

    private int RangDuChoix(MultiplayerGame jeu)
        => _choixCourant.Jeu == jeu.Id && jeu.Choices is [{ Picks: > 1 }, ..] ? Math.Clamp(_choixCourant.Rang, 1, Math.Max(1, MesChoixDansLaSalle(jeu))) : 1;

    /// <summary>Le nombre de choix de ce joueur, a sa place et au nombre de joueurs assis de la gameroom (une partie a deux au moins).</summary>
    private int ChoixDe(MultiplayerJoueur joueur, MultiplayerGame jeu, MultiplayerChoice premier)
        => premier.PicksDe(joueur.Seat, Math.Max(2, RoomDuJeu()?.Players.Count(j => j.Seat is not null) ?? 2));

    /// <summary>Le nombre de choix de la place de cette borne ; tous, tant qu'elle n'est pas assise.</summary>
    private int MesChoixDansLaSalle(MultiplayerGame jeu)
        => jeu.Choices is not [var premier, ..] ? 1
            : RoomDuJeu()?.Players.FirstOrDefault(j => j.You) is { } moi ? ChoixDe(moi, jeu, premier) : premier.PicksDe(null, 2);

    /// <summary>Le bouton « valider » : relache, il agit sur la ligne ; au resultat, maintenu, il relance le jeu.</summary>
    public void Valider(bool appuye)
    {
        MultiplayerPanelModel.Effet effet;
        bool rejouer;
        lock (_verrou)
        {
            if (appuye)
            {
                _validerDepuis = DateTime.UtcNow;
                return;
            }

            var maintenu = Maintenu(_validerDepuis);
            _validerDepuis = null;
            if (_mode == Mode.Presentation)
            {
                // L'attente trop longue : A relance l'attente ; sinon la presentation ne s'interrompt pas.
                _ = Task.Run(() => ReessayerLeLancement());
                return;
            }

            // INVITATION MULTIPLAYER (04/12) : on accepte DANS le panneau du jeu, jamais ailleurs. A maintenu dans le panneau d'un jeu MULTIPLAYER
            // rejoint la plus recente invitation de CE jeu (refusee ou non : la salle de l'hote est ouverte). Les invitations d'aventure sont des
            // lignes de l'onglet MY ADVENTURES (A sur la ligne).
            if (maintenu && _mode == Mode.Panneau && _jeu is { } pourInvitation && !EnAventure(pourInvitation)
                && InvitationsCiblees.PourLePanneau(LesInvitations(), pourInvitation.Game.Id, GenreDInvitation.Multiplayer).FirstOrDefault() is { } aRejoindre)
            {
                var identifiant = aRejoindre.Invitation;
                _ = Task.Run(() => AccepterInvitationAsync(identifiant));
                return;
            }

            // NELFEPLAY ADVENTURE (04/12, trois onglets fixes) : A MAINTENU sur l'onglet du milieu (NEW ADVENTURE, ou le nom de l'aventure de la salle) =
            // PARTIR. On ne cree plus d'aventure depuis la liste MY ADVENTURES, ni au simple passage sur un onglet : la salle ne se cree qu'ici ou en
            // invitant un ami.
            if (_mode == Mode.Panneau && _modele.Etat == MultiplayerPanelModel.Foyer.Panneau && _jeu is { } pourAventure && EnAventure(pourAventure)
                && ADepartSurLOnglet(maintenu, _modele.OngletCourant))
            {
                _ = Task.Run(() => PartirAsync(pourAventure));
                return;
            }

            // Plusieurs choix par place (v1.0 §8.2) : A passe au choix suivant de l'equipe, ▲▼ change celui-la.
            if (!maintenu && _mode == Mode.Panneau && AuChoixDuPersonnage() is (_, { Choices: [{ Picks: > 1 }, ..] } jeuDeLEquipe)
                && MesChoixDansLaSalle(jeuDeLEquipe) > 1)
            {
                _choixCourant = (jeuDeLEquipe.Id, RangDuChoix(jeuDeLEquipe) % MesChoixDansLaSalle(jeuDeLEquipe) + 1);
                Rafraichir();
                return;
            }

            rejouer = _mode == Mode.Resultat && maintenu;
            effet = _mode == Mode.Panneau ? _modele.Valider()
                : _mode == Mode.Resultat && !maintenu && ResultatGarde() ? MultiplayerPanelModel.Effet.Fermer
                : MultiplayerPanelModel.Effet.Rien;
        }

        if (rejouer)
        {
            _ = RejouerAsync();
            return;
        }

        Appliquer(effet);
    }

    /// <summary>
    /// R (04/12) : maintenu avec la main au panneau, il quitte toutes les salles de la selection (la garde du lancement en cours
    /// est dans QuitterToutAsync). Court, ou sans la main : rien.
    /// </summary>
    public void ToutQuitter(bool appuye)
    {
        MultiplayerPanelModel.Effet effet;
        (string Nom, MultiplayerPanelModel.Foyer Foyer, int Onglet) geste;
        lock (_verrou)
        {
            if (appuye)
            {
                _toutQuitterDepuis = DateTime.UtcNow;
                return;
            }

            var maintenu = Maintenu(_toutQuitterDepuis);
            _toutQuitterDepuis = null;
            if (!maintenu || _mode != Mode.Panneau)
            {
                return;
            }

            geste = ("R maintenu", _modele.Etat, _modele.IndexOnglet);
            effet = _modele.ToutQuitterMaintenu();
        }

        NoterLeGeste(geste.Nom, effet, geste.Foyer, geste.Onglet);
        Appliquer(effet);
    }

    /// <summary>Le bouton « annuler » : relache court, il rend la main ou ferme ; maintenu, il quitte la gameroom.</summary>
    public void Annuler(bool appuye)
    {
        MultiplayerPanelModel.Effet effet;
        (string Nom, MultiplayerPanelModel.Foyer Foyer, int Onglet)? geste = null;
        lock (_verrou)
        {
            if (appuye)
            {
                _annulerDepuis = DateTime.UtcNow;
                return;
            }

            var maintenu = Maintenu(_annulerDepuis);
            _annulerDepuis = null;
            // 04/12 : B ne refuse PLUS jamais une invitation (un B pour ES, « B recu pendant qu'ES a la main », en refusait deux). Refuser = X sur sa ligne.
            if (_mode == Mode.Resultat)
            {
                effet = ResultatGarde() ? MultiplayerPanelModel.Effet.Fermer : MultiplayerPanelModel.Effet.Rien;
                if (effet == MultiplayerPanelModel.Effet.Fermer)
                {
                    _raisonDeFermeture = "cancel";
                }
            }
            else if (_mode == Mode.Panneau)
            {
                geste = (maintenu ? "B maintenu" : "B", _modele.Etat, _modele.IndexOnglet);
                effet = maintenu ? _modele.AnnulerMaintenu() : _modele.Annuler();
            }
            else
            {
                // La presentation ne s'interrompt pas, sauf B maintenu pendant l'attente trop longue (QUITTER).
                if (maintenu)
                {
                    _ = Task.Run(() => QuitterLeLancement());
                }

                return;
            }
        }

        if (geste is { } note)
        {
            NoterLeGeste(note.Nom, effet, note.Foyer, note.Onglet);
        }

        Appliquer(effet);
    }

    /// <summary>
    /// LE FONDU AU NOIR DE FIN DE PARTIE (retour du user du 23/10) : le noir monte sur le jeu, l'ecran de fin en sortira.
    /// Rendu une fois le noir complet ; tout de suite s'il n'a pas pu partir (un voile deja la, par exemple).
    /// </summary>
    public Task FonduAuNoirAsync()
        => _overlay.FonduAuNoir(EsMenuStyle.Lire(_journal), DureeDuFondu) ? Task.Delay(DureeDuFondu) : Task.CompletedTask;

    /// <summary>Le resultat est-il la depuis assez longtemps pour qu'un appui le ferme (voir GardeDuResultat) ?</summary>
    private bool ResultatGarde() => DateTime.UtcNow - _resultatDepuis >= GardeDuResultat;

    /// <summary>
    /// LE JOUEUR REJOINT LA SALLE DE SON AMI (04/12) : A sur la ligne de l'invitation (aventure), A maintenu dans le panneau MULTIPLAYER du jeu. Jamais hors
    /// du panneau du jeu. Une invitation refusee se rejoint encore tant que le site la renvoie.
    /// </summary>
    public async Task AccepterInvitationAsync(string identifiant, CancellationToken ct = default)
    {
        // Depuis le havre, accepter forme le groupe SANS quitter la ville : le havre se ferme quand la salle part (FermerLeHavreSiUneAventurePart).
        MultiplayerInvitation? invitation;
        lock (_verrou)
        {
            invitation = _session.Etat.Invitations.FirstOrDefault(i => i.Invitation == identifiant);
        }

        if (invitation is null)
        {
            _journal?.LogInformation("MULTIPLAYER : invitation {Invitation} introuvable (le site ne la renvoie plus), rien a rejoindre", identifiant);
            Signaler(Texte("multiplayer.refused.expired", "This invitation has expired."));
            return;
        }

        var genre = InvitationsCiblees.Genre(invitation);
        string Ligne(string etape, string? detail = null) => InvitationsCiblees.LigneDuJournal(etape, genre, invitation.Game, invitation.Adventure, TitreConnu(invitation),
            invitation.From?.Pseudo ?? "?", invitation.Room, detail);
        _journal?.LogInformation("{Ligne}", Ligne("acceptee", _invitationsRefusees.Contains(invitation.Invitation) ? "elle avait ete refusee" : null));
        RetirerLaNotification(invitation.Invitation);
        var jeu = _session.JeuDeLaRoom(new MultiplayerRoom
        {
            Game = invitation.Game,
            Content = invitation.Content,
            Adventure = invitation.Adventure is { Length: > 0 } aventure ? new MultiplayerAventure { Id = aventure } : null,
        });
        if (jeu is null)
        {
            // Sans le meme contenu, la partie se desynchroniserait : on refuse plutot que de rejoindre.
            await _session.RepondreAsync(invitation.Invitation, false, ct).ConfigureAwait(false);
            _journal?.LogInformation("{Ligne}", Ligne("refusee", "contenu absent de cette borne"));
            Signaler(invitation.Adventure is { Length: > 0 } ? RetroBat.Api.Adventure.AdventureRefus.Texte(RetroBat.Api.Adventure.AdventureRefus.ContenuAbsent, Texte)
                : _textes.Text("multiplayer.refused.content_refused", Langue()));
            return;
        }

        var refus = await _session.RepondreAsync(invitation.Invitation, true, ct).ConfigureAwait(false);
        if (refus is not null)
        {
            _journal?.LogInformation("{Ligne}", Ligne("acceptation refusee par le site", refus));
            Signaler(invitation.Adventure is { Length: > 0 } ? RetroBat.Api.Adventure.AdventureRefus.Texte(refus, Texte) : _textes.Text("multiplayer.refused." + refus, Langue()));
            return;
        }

        await OuvrirAsync(jeu.Path, string.Empty, string.Empty, ct, rejoindre: false).ConfigureAwait(false);
    }

    /// <summary>
    /// X SUR LA LIGNE D'UNE INVITATION (04/12) : le joueur la refuse (le site en est averti). La ligne reste rejoignable tant que le site renvoie
    /// l'invitation (la salle de l'hote est ouverte) ; elle se marque « DECLINED » et ne se renotifie plus.
    /// </summary>
    public void RefuserInvitation(string identifiant)
    {
        MultiplayerInvitation? invitation;
        lock (_verrou)
        {
            invitation = _session.Etat.Invitations.FirstOrDefault(i => i.Invitation == identifiant);
            if (invitation is null || !_invitationsRefusees.Add(identifiant))
            {
                return;
            }
        }

        _journal?.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("refusee", InvitationsCiblees.Genre(invitation), invitation.Game, invitation.Adventure,
            TitreConnu(invitation), invitation.From?.Pseudo ?? "?", invitation.Room, "X dans le panneau"));
        RetirerLaNotification(identifiant);
        _ = _session.RepondreAsync(invitation.Invitation, false);
        Rafraichir();
    }

    /// <summary>Le nom connu de l'aventure d'une invitation (le site, sinon ce que la borne a lu), ou null.</summary>
    private string? TitreConnu(MultiplayerInvitation invitation)
    {
        if (invitation.AdventureTitle is { Length: > 0 } duSite)
        {
            return duSite;
        }

        lock (_verrou)
        {
            return invitation.Adventure is { Length: > 0 } aventure && _nomsDAventures.TryGetValue(aventure, out var nom) ? nom : null;
        }
    }

    private void RetirerLaNotification(string identifiant)
    {
        if (_services?.GetService(typeof(RetroBat.Api.Infrastructure.NelfePlayMessageRouter)) is RetroBat.Api.Infrastructure.NelfePlayMessageRouter routeur)
        {
            routeur.Retirer(IdentifiantDeNotification(identifiant));
        }
    }

    private static string IdentifiantDeNotification(string invitation)
        => RetroBat.Api.Infrastructure.NelfePlayMessageRouter.PrefixeLocal + "invitation:" + invitation;

    /// <summary>
    /// LA NOTIFICATION D'ES D'UNE INVITATION (04/12) : « RetroLife t'invite en ADVENTURE : Diablo · nom de l'aventure », ou « ... en MULTIPLAYER : jeu ».
    /// Elle passe par le routeur de messages (niveau « social ») : partout dans ES, JAMAIS pendant une partie (retenue, remise au retour dans ES).
    /// </summary>
    private async Task NotifierLInvitationAsync(MultiplayerInvitation invitation, SortDeLaNotification sort)
    {
        var genre = InvitationsCiblees.Genre(invitation);
        var nom = invitation.AdventureTitle;
        if (genre == GenreDInvitation.Aventure && string.IsNullOrEmpty(nom) && invitation.Adventure is { Length: > 0 } aventure && _session.NomDeLAventure is { } lire)
        {
            try
            {
                using var delai = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                nom = await lire(aventure, delai.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _journal.LogDebug(ex, "ADVENTURE : nom de l'aventure invitee non lu");
            }
        }

        if (genre == GenreDInvitation.Aventure && nom is { Length: > 0 } && invitation.Adventure is { Length: > 0 } cle)
        {
            lock (_verrou)
            {
                _nomsDAventures[cle] = nom;
            }

            Rafraichir();
        }

        var de = invitation.From?.Pseudo is { Length: > 0 } pseudo ? pseudo : "?";
        var texte = InvitationsCiblees.TexteDeNotification(genre, de, NomDuJeu(invitation.Game), nom, Texte);
        if (_services?.GetService(typeof(RetroBat.Api.Infrastructure.NelfePlayMessageRouter)) is not RetroBat.Api.Infrastructure.NelfePlayMessageRouter routeur)
        {
            _journal.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("non notifiee (routeur absent)", genre, invitation.Game, invitation.Adventure, nom, de, invitation.Room));
            return;
        }

        routeur.Recevoir([new RetroBat.Api.Infrastructure.NelfePlayMessageRouter.Message(IdentifiantDeNotification(invitation.Invitation), "invitation",
            RetroBat.Api.Infrastructure.NelfePlayMessageRouter.NiveauSocial, texte, (int)InvitationsCiblees.VieDeLaNotification.TotalSeconds)]);
        _journal.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("notifiee", genre, invitation.Game, invitation.Adventure, nom, de, invitation.Room,
            (sort == SortDeLaNotification.Retenir ? "retenue (partie en cours), remise au retour dans ES" : "remise a ES des que possible") + " : " + texte));
    }

    /// <summary>Les invitations de la borne en lignes, la plus recente en haut. Sous le verrou.</summary>
    private IReadOnlyList<LigneDInvitation> LesInvitations()
        => InvitationsCiblees.Lignes(_session.Etat.Invitations, _recuesLe, _invitationsRefusees,
            (genre, jeu, contenu) => _session.JeuCompatible(jeu, contenu, aventure: genre == GenreDInvitation.Aventure) is not null,
            id => _nomsDAventures.TryGetValue(id, out var nom) ? nom : null, _session.PlacesDuJeu);

    /// <summary>Les invitations d'aventure de CE jeu (les lignes en tete de MY ADVENTURES), la plus recente d'abord. Sous le verrou.</summary>
    private IReadOnlyList<LigneDInvitation> InvitationsDAventureDuJeu(string jeu)
        => InvitationsCiblees.PourLePanneau(LesInvitations(), jeu, GenreDInvitation.Aventure);

    private bool Maintenu(DateTime? depuis)
        => depuis is { } debut && (DateTime.UtcNow - debut).TotalMilliseconds >= Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs);

    private void Appliquer(MultiplayerPanelModel.Effet effet)
    {
        switch (effet)
        {
            case MultiplayerPanelModel.Effet.PrendreLeFocus:
                _overlay.PrendreLeFocus();
                break;
            case MultiplayerPanelModel.Effet.RendreLeFocus:
                _overlay.RendreLeFocus();
                break;
            case MultiplayerPanelModel.Effet.Fermer:
                Fermer();
                return;
            case MultiplayerPanelModel.Effet.QuitterLaGameroom:
                _ = QuitterAsync();
                return;
            case MultiplayerPanelModel.Effet.QuitterTouteLaSelection:
                _ = QuitterToutAsync();
                return;
            case MultiplayerPanelModel.Effet.AgirSurLaLigne:
                if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.Heroes)
                {
                    _ = Task.Run(AgirSurUnHeroAsync);
                }
                else if (_modele.ListeDAventures && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers)
                {
                    _ = Task.Run(ChoisirLAventureAsync);
                }
                else
                {
                    _ = InviterAsync();
                }

                break;
            case MultiplayerPanelModel.Effet.ChargerLOnglet:
                if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers && _jeu is { } pourLesAventures && EnAventure(pourLesAventures))
                {
                    _ = ChargerLesAventuresAsync(pourLesAventures);
                }

                if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.Heroes && _jeu is { } pourLesHeros && Havre is not { EnCours: true })
                {
                    _ = ChargerLesHerosAsync(pourLesHeros);
                }

                // FOR PLAYERS… et FOR FRIENDS sont deux gamerooms : passer de l'un a l'autre en change (28/10).
                _ = Task.Run(ChangerDeGameroomAsync);
                if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.InviteFriends)
                {
                    _ = ChargerLesAmisAsync(CancellationToken.None);
                }

                break;
        }

        Rafraichir();
    }

    private async Task RejouerAsync()
    {
        FinDuResultatPourLeVocal("replay");
        var jeu = _jeu;
        if (jeu is null)
        {
            Fermer();
            return;
        }

        _journal.LogInformation("MULTIPLAYER : rejouer a {Jeu}", jeu.Game.Id);
        lock (_verrou)
        {
            _resultatALaMain = false;
        }

        await OuvrirAsync(jeu.Path, string.Empty, string.Empty, CancellationToken.None).ConfigureAwait(false);
        // COMME UN APPUI LONG DANS LA COLLECTION (verifie le 28/10) : ES garde la main, le panneau s'affiche par-dessus. Sans
        // cela, la fenetre gardait la manette prise par l'ecran de fin, avec un panneau qui croyait la main a ES.
        _overlay.RendreLeFocus();
    }

    private async Task QuitterAsync()
    {
        var room = RoomDuJeu();
        Fermer();
        if (room is not null && _session.LancementEnCours == room.Room)
        {
            // Son jeu demarre sur cette borne : la quitter maintenant ferait refuser la session aux autres.
            _journal.LogInformation("MULTIPLAYER : B maintenu ignore, {Room} est en cours de lancement", room.Room);
            return;
        }

        if (room is not null)
        {
            await _session.QuitterAsync(room.Room).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : gameroom {Room} quittee (B maintenu)", room.Room);
        }
    }

    private async Task InviterAsync()
    {
        var room = RoomDuJeu();
        MultiplayerAmi? ami;
        lock (_verrou)
        {
            var invitables = Invitables();
            ami = _modele.Ligne >= 0 && _modele.Ligne < invitables.Count ? invitables[_modele.Ligne] : null;
        }

        // ADVENTURE (27/11) : sans salle, inviter en ouvre une (le brouillon et sa seance se creent a cet instant, pas a l'ouverture du panneau).
        if (room is null && ami is not null && _jeu is { } pourInviter && EnAventure(pourInviter))
        {
            var refusOuverture = await _session.RejoindreAsync(pourInviter.Path).ConfigureAwait(false);
            if (refusOuverture is not null)
            {
                lock (_verrou) _refus = refusOuverture;
                Rafraichir();
                return;
            }

            room = RoomDuJeu();
        }

        if (room is null || ami is null)
        {
            return;
        }

        var refus = await _session.InviterAsync(room.Room, ami.Handle).ConfigureAwait(false);
        _journal?.LogInformation("MULTIPLAYER : invitation envoyee a {Ami} pour {Jeu} ({Statut})", ami.Pseudo, room.Game, refus ?? "ok");
        lock (_verrou)
        {
            _refus = refus;
        }

        await ChargerLesAmisAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task ChargerLesAmisAsync(CancellationToken ct)
    {
        var amis = await _session.AmisAsync(ct).ConfigureAwait(false);
        lock (_verrou)
        {
            _amis = amis;
            _amisLus = true;
        }

        Rafraichir();
    }

    // ── l'etat qui change ────────────────────────────────────────────────────────────────────────

    private void SurChangement(MultiplayerEtat etat)
    {
        FermerLeHavreSiUneAventurePart(etat);
        MultiplayerRoom? aPresenter = null;
        lock (_verrou)
        {
            foreach (var room in etat.Rooms)
            {
                _connues[room.Room] = room;
                if (room.State == "launching" && room.Launch is not null && _mode != Mode.Presentation)
                {
                    aPresenter = room;
                }
            }

            // INVITATIONS CIBLEES (04/12) : TOUTES les nouvelles se notent (avant, seule la premiere par changement). Chacune s'annonce UNE fois par une
            // notification d'ES (retenue pendant une partie, jamais par-dessus un jeu). Elle se montre en ligne tant que le site la renvoie, refusee ou non.
            foreach (var nouvelle in etat.Invitations.Where(i => !_invitationsVues.Contains(i.Invitation)).ToList())
            {
                _invitationsVues.Add(nouvelle.Invitation);
                _recuesLe[nouvelle.Invitation] = nouvelle.CreatedAt?.ToUniversalTime() ?? DateTime.UtcNow;
                if (nouvelle.Declined)
                {
                    _invitationsRefusees.Add(nouvelle.Invitation);
                }

                var enJeu = EnJeu();
                _journal?.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("recue", InvitationsCiblees.Genre(nouvelle), nouvelle.Game, nouvelle.Adventure,
                    nouvelle.AdventureTitle, nouvelle.From?.Pseudo ?? "?", nouvelle.Room,
                    "panneau " + _mode + ", en jeu " + enJeu + (nouvelle.Declined ? ", deja refusee" : string.Empty)));
                var sort = InvitationsCiblees.Notifier(enJeu, false, nouvelle.Declined);
                if (sort != SortDeLaNotification.Aucune)
                {
                    _ = Task.Run(() => NotifierLInvitationAsync(nouvelle, sort));
                }
            }
        }

        // La presentation s'efface quand la partie ne part plus : la gameroom est revenue a l'attente (l'hote
        // n'a pas publie sa session), ou rien n'arrive depuis deux minutes. Sinon le joueur restait devant
        // « Les joueurs se synchronisent… » pour toujours.
        bool presentationPerimee;
        lock (_verrou)
        {
            presentationPerimee = _mode == Mode.Presentation && !EnJeu()
                && (etat.Rooms.All(r => r.State is not ("launching" or "playing")) || DateTime.UtcNow - _presenteeDepuis > PresentationMax);
        }

        if (presentationPerimee)
        {
            _journal.LogInformation("MULTIPLAYER : la partie ne s'est pas ouverte, la presentation s'efface.");
            Fermer();
            Signaler(_textes.Text("multiplayer.launch.failed", Langue()));
            return;
        }

        if (aPresenter is not null && !EnJeu())
        {
            // Le decompte est fini : l'hote lance, les invites attendent sa session. Tout le monde voit la presentation.
            AnnoncerLeLancement(aPresenter, _session.JeuDeLaRoom(aPresenter));
            return;
        }

        Rafraichir();
        MettreAJourLeBandeau();
    }

    private void Rafraichir()
    {
        bool lancement;
        lock (_verrou)
        {
            // L'ecran de lancement se recompose aussi (un ping, un joueur qui change).
            lancement = _mode == Mode.Presentation && _roomDuLancement is not null;
            if (!lancement && _mode is not (Mode.Panneau or Mode.Resultat))
            {
                return;
            }
        }

        if (lancement)
        {
            MontrerLeLancement();
            return;
        }

        // Un contenu compose plus tot ne passe jamais apres un plus recent (defaut du 04/12 : une recomposition lancee par la fin d'un changement de
        // gameroom, retardee, pouvait s'afficher apres celle du geste suivant : le panneau montrait un onglet que le modele avait deja quitte).
        var serie = Interlocked.Increment(ref _serieAffichage);
        var contenu = Composer();
        string? roomDuResultat;
        lock (_verrou)
        {
            roomDuResultat = _mode == Mode.Resultat ? _roomDuResultat : null;
        }

        // Le resultat se recompose quand les cotes arrivent : la carte de fin du film prend le dernier.
        if (roomDuResultat is { Length: > 0 })
        {
            _cartesDuFilm?.NoterLaFin(roomDuResultat, contenu, _cartesDuFilm is null ? null : ComposerLaFinDuFilm());
        }

        lock (_verrouAffichage)
        {
            if (serie < _derniereSerieMontree)
            {
                return;
            }

            _derniereSerieMontree = serie;
            _overlay.MontrerMultiplayer(contenu);
        }
    }

    private readonly object _verrouAffichage = new();
    private long _serieAffichage;
    private long _derniereSerieMontree;

    /// <summary>
    /// Les cartes du haut d'ES, quand le panneau est ferme (retour du user du 22/10 : petites, discretes, en
    /// haut a droite, comme le cartouche d'un defi) : l'invitation d'abord, puis un message passager, puis une
    /// carte par jeu de « Votre selection » (V24-09), avec son decompte. Jamais pendant une partie.
    /// </summary>
    private void MettreAJourLeBandeau()
    {
        if (_cartes is null)
        {
            return;
        }

        var langue = Langue();
        string T(string cle) => _textes.Text(cle, langue);
        var cartes = new List<MultiplayerToastOverlay.Carte>();
        lock (_verrou)
        {
            if (EnJeu())
            {
                cartes.Clear();
            }
            else
            {
                // Panneau ouvert, seule la selection se tait (le panneau la montre) : une invitation ne se voyait pas quand
                // l'invite attendait deja dans son panneau (retour du user du 22/10).
                if (_session.Etat is { SuspenduJusquaUtc: { } jusqua, Conduite: { } conduite } && jusqua > DateTime.UtcNow)
                {
                    // L'ABANDON : le temps qui reste, et pourquoi (retour du user du 22/10).
                    cartes.Add(new MultiplayerToastOverlay.Carte(
                        T("multiplayer.suspended.title"),
                        _textes.Format("multiplayer.suspended.reason", langue, ("n", conduite.Abandons.ToString(CultureInfo.InvariantCulture))),
                        T("multiplayer.suspended.help"),
                        jusqua,
                        Alerte: true));
                }

                // 04/12 : plus de carte d'invitation en haut a droite. Elle promettait « A maintenu / B » partout, deux gestes qui n'existent plus hors
                // du panneau du jeu, et le user ne la voyait pas. La notification d'ES (type et jeu) et les lignes du panneau la remplacent.
                if (_message is { } message && DateTime.UtcNow < _messageJusqua)
                {
                    cartes.Add(new MultiplayerToastOverlay.Carte("MULTIPLAYER", message, string.Empty, Alerte: true));
                }

                // Un seul bloc « Votre selection », un jeu par ligne (retour du user du 22/10).
                // UNE SELECTION PAR PANNEAU (27/11) : les salles MULTIPLAYER dans « YOUR SELECTION », celles d'aventure dans « YOUR ADVENTURES ».
                foreach (var aventures in new[] { false, true })
                {
                var lignes = _mode != Mode.Ferme || _classementOuvert || _selectionEndormie ? [] : SelectionDuPanneau(_session.Etat.Rooms, aventures).Take(3).Select(room =>
                {
                    var absent = room.Players.Any(j => j.You && !j.Present);
                    return new MultiplayerToastOverlay.Ligne(
                        NomDuJeu(room.Game),
                        // [AMIS] devant le compte d'une gameroom d'amis, comme dans le panneau (demande du user du 29/10).
                        (room.EntreAmis ? "[" + Texte("multiplayer.selection.friends", "FRIENDS") + "]  " : string.Empty)
                        // [1CC MULTI] devant une coop qui concourt (31/10) : la partie entre au classement, sans rien a choisir.
                        + (_session.Concourt(room.Game) ? "[" + MultiplayerScoring.Etiquette + "]  " : string.Empty)
                        + room.Players.Count(j => j.Present) + "/" + room.Max + "   " + (absent ? T("multiplayer.selection.away")
                            : room.EntreAmis ? Texte("multiplayer.selection.help_friends", "waiting for friends") : T("multiplayer.selection.help")),
                        room is { State: "countdown", CountdownMs: { } ms } ? DateTime.UtcNow.AddMilliseconds(ms) : null);
                }).ToList();
                if (lignes.Count > 0)
                {
                    cartes.Add(new MultiplayerToastOverlay.Carte(aventures ? Texte("adventure.selection", "YOUR ADVENTURES") : T("multiplayer.selection"), string.Empty, string.Empty, Lignes: lignes));
                }
                }
            }
        }

        // La pile ne change que si son contenu change ; le decompte, lui, se recalcule dans la carte.
        var cle = string.Join("|", cartes.Select(c => c.Surtitre + "/" + c.Titre + "/" + c.Detail + "/" + (c.FinDuDecompteUtc is null ? "" : "d")
            + string.Concat((c.Lignes ?? []).Select(l => "/" + l.Titre + "/" + l.Detail + "/" + (l.FinDuDecompteUtc is null ? "" : "d")))));
        if (cle == _texteDuBandeau && !cartes.Any(c => c.Decompte))
        {
            return;
        }

        _texteDuBandeau = cle;
        _cartes.Montrer(cartes);
    }

    /// <summary>Un message passager dans les cartes du haut (un refus), 5 s.</summary>
    private void Signaler(string message)
    {
        lock (_verrou)
        {
            _message = message;
            _messageJusqua = DateTime.UtcNow.AddSeconds(5);
        }

        MettreAJourLeBandeau();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5.5)).ConfigureAwait(false);
            MettreAJourLeBandeau();
        });
    }

    private bool EnJeu()
        => EmulatorForeground.EmulateurDeJeuTourne() || string.Equals(_contexte?.Ui.State, "playing", StringComparison.OrdinalIgnoreCase);

    // L'INVITATION RECUE EN PARTIE (28/10 : un message de RetroArch) est RETIREE le 04/12 : rien d'une invitation ne parait pendant une partie. La
    // notification d'ES est retenue par le routeur de messages (niveau « social ») et remise au retour dans ES.

    private MultiplayerRoom? RoomDuJeu()
    {
        var jeu = _jeu;
        return jeu is null ? null : SalleDuMode(_session.Etat.Rooms, jeu.Game.Id, EnAventure(jeu));
    }

    /// <summary>Les amis qu'on peut inviter : en ligne, et pas deja avec vous.</summary>
    private List<MultiplayerAmi> Invitables() => AmisDuJeu().Where(ami => ami.State != "with_you").ToList();

    /// <summary>
    /// Les amis vus depuis le jeu du panneau. La plateforme dit « deja avec vous » des qu'un ami partage UNE de vos
    /// gamerooms ; ici, cela ne vaut que pour celle de ce jeu : un ami avec vous sur un autre jeu est seulement en ligne,
    /// et on peut l'inviter (retour du user du 22/10).
    /// </summary>
    private IEnumerable<MultiplayerAmi> AmisDuJeu()
    {
        var avecMoi = RoomDuJeu()?.Players.Select(j => j.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        return _amis.Select(ami => ami.State == "with_you" && !avecMoi.Contains(ami.Handle) ? ami with { State = "in_es" } : ami);
    }

    private string NomDuJeu(string id) => _session.NomDuJeu(id);

    // ── la composition ─────────────────────────────────────────────────────────────────────────

    /// <summary>Ce que le panneau montre, compose en bloc depuis l'etat courant.</summary>
    internal LeaderboardOverlayService.ContenuMultiplayer Composer()
    {
        var langue = Langue();
        string T(string cle) => _textes.Text(cle, langue);
        lock (_verrou)
        {
            return _mode == Mode.Resultat ? ComposerLeResultat(T) : ComposerLePanneau(T);
        }
    }

    /// <summary>
    /// L'ONGLET NEW ADVENTURE : les aventures de ce jeu (la plus recente d'abord ; « en cours » quand une seance est ouverte) et, en haut, la ligne
    /// « HOLD A : START A NEW ADVENTURE (version, places) ». Sans aventure : « NO ADVENTURE YET FOR THIS GAME ».
    /// </summary>
    private (List<LeaderboardOverlayService.JoueurMultiplayer>, string) LesAventures(MultiplayerInstalledGame jeu, Func<string, string> T)
        => LesAventures(_aventures is { } lu && lu.Jeu == jeu.Game.Id ? lu.Contenu : null, jeu.Game.Name, Math.Max(2, jeu.Game.Players), Texte);

    /// <summary>Pur : les lignes de l'onglet et sa ligne du haut, depuis ce que le site a rendu (null : pas encore lu).</summary>
    internal static (List<LeaderboardOverlayService.JoueurMultiplayer> Lignes, string Haut) LesAventures(
        RetroBat.Api.Adventure.AventuresDuJeu? etat, string nomDuJeu, int placesParDefaut, Func<string, string, string> texte)
    {
        var version = etat?.Version is { Length: > 0 } v ? v : string.Empty;
        var places = etat?.Places ?? placesParDefaut;
        var ligneDuHaut = texte("adventure.new.hold", "HOLD A : START A NEW ADVENTURE ({version}, {seats} seats)")
            .Replace("{version}", version, StringComparison.Ordinal).Replace("{seats}", places.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("(, ", "(", StringComparison.Ordinal);
        var lignes = new List<LeaderboardOverlayService.JoueurMultiplayer>();
        if (etat?.Lignes is null)
        {
            lignes.Add(new(etat is null ? texte("adventure.new.loading", "LOADING...") : texte("adventure.new.offline", "ADVENTURES UNAVAILABLE (OFFLINE)"),
                string.Empty, string.Empty, false, false, false, null, string.Empty, Place: 1));
            return (lignes, ligneDuHaut);
        }

        if (etat.Lignes.Count == 0)
        {
            lignes.Add(new(texte("adventure.new.none", "NO ADVENTURE YET FOR THIS GAME"), string.Empty, string.Empty, false, false, false, null, string.Empty, Place: 1));
            return (lignes, ligneDuHaut);
        }

        var joueurs = texte("adventure.new.players", "{n} players");
        var enCours = texte("adventure.new.in_progress", "IN PROGRESS");
        var par = texte("adventure.new.by", "by {player}");
        // UNE LIGNE PAR AVENTURE (27/11, comme la liste d'amis de l'onglet INVITE) : son nom a gauche ; a droite la date de la derniere partie, les
        // pseudos des joueurs et « IN PROGRESS » si une seance est ouverte.
        foreach (var a in etat.Lignes)
        {
            var date = a.Date is { } d ? d.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture) : string.Empty;
            var pseudos = a.Pseudos is { Count: > 0 } p ? string.Join(", ", p) : joueurs.Replace("{n}", a.Joueurs.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            // LE CREATEUR PAR SON PSEUDO, puis les joueurs par leurs pseudos (28/11) : jamais le code d'une poignee quand le pseudo est connu.
            var createur = a.Createur.Length > 0 ? par.Replace("{player}", a.Createur, StringComparison.Ordinal) : string.Empty;
            var copieDe = a.CopieDe is { Length: > 0 } origine ? texte("adventure.list.copy_of", "copy of {name}").Replace("{name}", origine, StringComparison.Ordinal).Replace("%nom%", origine, StringComparison.Ordinal) : string.Empty;
            var detail = string.Join(" · ", new[] { copieDe, date, createur, pseudos, a.EnCours ? enCours : string.Empty }.Where(t => t.Length > 0));
            var nom = a.Titre.Length > 0 ? a.Titre : a.Version.Length > 0 ? nomDuJeu + " (" + a.Version + ")" : nomDuJeu;
            // GRISEE quand la borne n'a pas le contenu exact : la raison est dite en dessous, a la place du detail.
            lignes.Add(a.Jouable
                ? new(nom, string.Empty, CouleurDe(a.Id), false, false, true, null, detail)
                : new(nom, string.Empty, CouleurDe(a.Id), false, false, false, null, RetroBat.Api.Adventure.AdventureRefus.Texte(a.Raison, texte)));
        }

        return (lignes, ligneDuHaut);
    }

    /// <summary>Au plus ce nombre de caracteres de pseudos dans la colonne JOUEURS de la liste ; au-dela, leur nombre (« 4 joueurs »).</summary>
    internal const int PseudosAuPlus = 24;

    /// <summary>
    /// Pur (04/12) : les aventures de ce jeu en LIGNES pour le dessin des defis : nom, colonne 1 = date de la derniere partie (« 03/12 21:30 », ou
    /// « EN COURS » quand une seance est ouverte), colonne 2 = les pseudos (virgules) tant qu'ils tiennent en <see cref="PseudosAuPlus"/> caracteres, leur nombre sinon.
    /// Une aventure que cette borne ne peut pas jouer est grisee, sa raison en colonne 2. Meme ordre que les lignes choisies du modele. Null : rien a lister
    /// (chargement, hors ligne, aucune aventure : les consignes habituelles).
    /// </summary>
    internal static List<LeaderboardOverlayService.LigneDeDefi>? LesLignesDeLaListe(RetroBat.Api.Adventure.AventuresDuJeu? etat, string nomDuJeu, Func<string, string, string> texte,
        IReadOnlyList<LigneDInvitation>? invitations = null)
    {
        var aventures = etat?.Lignes is { Count: > 0 } lues ? lues : [];
        if (aventures.Count == 0 && invitations is not { Count: > 0 })
        {
            return null;
        }

        var nombre = texte("adventure.new.players", "{n} players");
        var enCours = texte("adventure.new.in_progress", "IN PROGRESS");
        var lignes = new List<LeaderboardOverlayService.LigneDeDefi>();
        // LES INVITATIONS EN TETE (04/12), la plus recente en haut : nom de l'aventure (coupe), « de <pseudo> », joueurs assis sur places. Grisee quand
        // cette borne n'a pas le contenu exact.
        foreach (var invitation in invitations ?? [])
        {
            var (nom, de, places) = InvitationsCiblees.Colonnes(invitation, nomDuJeu, texte);
            lignes.Add(invitation.Jouable
                ? new(nom, de, places)
                : new(nom, de, RetroBat.Api.Adventure.AdventureRefus.Texte(invitation.Raison, texte), Grise: true));
        }

        foreach (var a in aventures)
        {
            var date = a.Date is { } d ? d.ToLocalTime().ToString("dd/MM HH:mm", CultureInfo.InvariantCulture) : string.Empty;
            var pseudos = a.Pseudos is { Count: > 0 } p ? string.Join(", ", p) : string.Empty;
            var joueurs = pseudos.Length > 0 && pseudos.Length <= PseudosAuPlus ? pseudos : nombre.Replace("{n}", a.Joueurs.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            var nom = a.Titre.Length > 0 ? a.Titre : a.Version.Length > 0 ? nomDuJeu + " (" + a.Version + ")" : nomDuJeu;
            lignes.Add(a.Jouable
                ? new(nom, a.EnCours ? enCours : date, joueurs)
                : new(nom, date, RetroBat.Api.Adventure.AdventureRefus.Texte(a.Raison, texte), Grise: true));
        }

        return lignes;
    }

    /// <summary>Le nom de l'aventure de la salle (liste lue, sinon notification) ; null s'il est inconnu. Sous le verrou.</summary>
    private string? NomDeLAventureDeLaSalle(MultiplayerRoom? room)
    {
        if (room?.AdventureId is not { Length: > 0 } id)
        {
            return null;
        }

        if (_aventures?.Contenu.Lignes?.FirstOrDefault(l => l.Id == id)?.Titre is { Length: > 0 } nom)
        {
            return nom;
        }

        return _nomsDAventures.TryGetValue(id, out var lu) ? lu : null;
    }

    /// <summary>Une ligne de journal, une fois par invitation et par panneau : l'invitation vient de se montrer en ligne (ou son renvoi vers l'autre panneau). Sous le verrou.</summary>
    private void NoterLesInvitationsAffichees(IReadOnlyList<LigneDInvitation> lignes, LigneDInvitation? ailleurs, GenreDInvitation panneau)
    {
        if (_mode != Mode.Panneau)
        {
            return;
        }

        foreach (var ligne in lignes)
        {
            if (_invitationsAffichees.Add(ligne.Invitation + "|" + panneau))
            {
                _journal.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("affichee en ligne", ligne.Genre, ligne.Jeu, ligne.Aventure, ligne.Titre, ligne.De, ligne.Room,
                    "panneau " + InvitationsCiblees.NomDuGenre(panneau) + (ligne.Refusee ? ", refusee" : string.Empty)));
            }
        }

        if (ailleurs is not null && _invitationsAffichees.Add(ailleurs.Invitation + "|" + panneau))
        {
            _journal.LogInformation("{Ligne}", InvitationsCiblees.LigneDuJournal("affichee en ligne", ailleurs.Genre, ailleurs.Jeu, ailleurs.Aventure, ailleurs.Titre, ailleurs.De, ailleurs.Room,
                "panneau " + InvitationsCiblees.NomDuGenre(panneau) + " : renvoi vers le panneau " + InvitationsCiblees.NomDuGenre(ailleurs.Genre)));
        }
    }

    /// <summary>Pur : le message du panneau MULTIPLAYER quand une invitation de ce jeu attend : comment la rejoindre, et la refuser si X est libre.</summary>
    internal static string TexteDInvitationMultiplayer(LigneDInvitation ligne, bool xLibre, Func<string, string, string> texte)
    {
        var cle = xLibre ? "multiplayer.invitation.panel" : "multiplayer.invitation.panel_join";
        var repli = xLibre ? "{player} invites you: hold A to join, X to decline" : "{player} invites you: hold A to join";
        var base_ = texte(cle, repli).Replace("{player}", ligne.De, StringComparison.Ordinal);
        return ligne.Refusee ? base_ + " (" + texte("adventure.invitation.declined", "DECLINED") + ")" : base_;
    }

    /// <summary>Pur : A maintenu PART, sur l'onglet du milieu seulement (jamais depuis la liste MY ADVENTURES : on n'y cree plus d'aventure).</summary>
    internal static bool ADepartSurLOnglet(bool maintenu, MultiplayerPanelModel.Onglet onglet)
        => maintenu && onglet == MultiplayerPanelModel.Onglet.WaitingForFriends;

    /// <summary>Pur : la barre du bas porte « HOLD A : START » sur l'onglet du milieu d'un jeu d'Adventure, et seulement la.</summary>
    internal static bool AfficheLaTouchePourPartir(bool jeuDAventure, MultiplayerPanelModel.Onglet onglet)
        => jeuDAventure && onglet == MultiplayerPanelModel.Onglet.WaitingForFriends;

    /// <summary>Pur : le panneau d'un jeu d'Adventure s'ouvre s'il y a une salle ou une offre a rejoindre, ou si l'on peut creer (le site a repondu).</summary>
    internal static bool PeutOuvrirLePanneauAventure(RetroBat.Api.Adventure.AventuresDuJeu? lu, bool salle, bool offre)
        => salle || offre || lu?.Lignes is not null;

    /// <summary>
    /// Pur : l'onglet par defaut a l'ouverture d'un jeu d'Adventure (04/12) : la salle (onglet du milieu) si le joueur y est deja ; sinon MY ADVENTURES
    /// s'il a une invitation ou une aventure enregistree ; sinon NEW ADVENTURE (le milieu).
    /// </summary>
    internal static MultiplayerPanelModel.Onglet OngletDEntreeAventure(bool salle, int invitations = 0, int aventures = 0)
        => salle || (invitations == 0 && aventures == 0) ? MultiplayerPanelModel.Onglet.WaitingForFriends : MultiplayerPanelModel.Onglet.WaitingForPlayers;

    /// <summary>Pur : les trois onglets d'un jeu d'Adventure, toujours presents, dans l'ordre : INVITE, le milieu (nom de l'aventure de la salle, NEW ADVENTURE sinon), MY ADVENTURES.</summary>
    internal static IReadOnlyList<string> OngletsAventure(string titreInvite, string? nomDeLaSalle, string titreNouvelle, string titreListe, string? titreHeroes = null)
        => titreHeroes is null
            ? [titreInvite, InvitationsCiblees.TitreDeLOngletDeSalle(nomDeLaSalle, titreNouvelle), titreListe]
            : [titreInvite, InvitationsCiblees.TitreDeLOngletDeSalle(nomDeLaSalle, titreNouvelle), titreListe, titreHeroes];

    /// <summary>Pur : la consigne a poser AU CENTRE de l'onglet CREATE (le joueur n'a aucune aventure pour ce jeu), vide sinon (liste, chargement, hors ligne).</summary>
    internal static string ConsigneAuCentre(RetroBat.Api.Adventure.AventuresDuJeu? etat, string ligneDuHaut)
        => etat?.Lignes is { Count: 0 } ? ligneDuHaut : string.Empty;

    /// <summary>Le message de groupe de la salle d'une aventure enregistree (vide : groupe identique, premiere partie ou rien de lu).</summary>
    private string MessageDeGroupe(MultiplayerRoom room, MultiplayerInstalledGame? jeu, Func<string, string, string> texte)
    {
        if (room.AdventureId is not { } id || _aventures?.Contenu.Lignes?.FirstOrDefault(l => l.Id == id) is not { } avant)
        {
            return string.Empty;
        }

        var moi = room.Players.FirstOrDefault(j => j.You);
        var plan = room.Adventure?.Plan;
        var maPlace = plan?.Seats?.FirstOrDefault(p => moi is not null && string.Equals(p.Handle, moi.Handle, StringComparison.OrdinalIgnoreCase));
        var maintenant = plan?.Seats is { Count: > 0 } places ? places.Count : room.Max;
        var messages = RetroBat.Api.Adventure.AdventureGroupeMessage.Choisir(RetroBat.Api.Adventure.AdventureGroupeMessage.EstDiablo(jeu?.Core?.Core),
            avant.Joueurs, avant.PseudosParPlace ?? avant.Pseudos, maintenant, moi?.Pseudo, maPlace?.Seat, maPlace?.HeroOf is { Length: > 0 } h && !string.Equals(h, moi?.Handle, StringComparison.OrdinalIgnoreCase) ? h : null);
        return RetroBat.Api.Adventure.AdventureGroupeMessage.Dire(messages, texte);
    }

    /// <summary>Le texte d'un refus : propre a Adventure pour un jeu de la collection Adventure (jamais un texte MULTIPLAYER), celui de MULTIPLAYER sinon.</summary>
    internal static string TexteDuRefus(string refus, bool aventure, Func<string, string> T, Func<string, string, string> texte)
    {
        if (aventure)
        {
            return RetroBat.Api.Adventure.AdventureRefus.Texte(refus, texte);
        }

        var message = T("multiplayer.refused." + refus);
        return message.StartsWith("multiplayer.refused.", StringComparison.Ordinal) ? T("multiplayer.refused.other") : message;
    }

    /// <summary>
    /// LA LIGNE DU HAUT D'UN PANNEAU ADVENTURE (27/11) : le jeu (et sa version) de la salle, puis « ADVENTURE · no ranking » (jamais le badge
    /// ni le texte MULTIPLAYER classique : une aventure ne classe pas). Le user avait pris une salle de Four Swords (4 places) pour celle de
    /// Secret of Mana, faute de nom. Pur.
    /// </summary>
    internal static string InfoDuJeuAventure(string nomDuJeu, string? version, Func<string, string, string> texte)
    {
        var nom = string.IsNullOrWhiteSpace(version) ? nomDuJeu : nomDuJeu + " (" + version + ")";
        return nom + " · " + texte("adventure.info.no_ranking", "ADVENTURE · no ranking");
    }

    private LeaderboardOverlayService.ContenuMultiplayer ComposerLePanneau(Func<string, string> T)
    {
        var jeu = _jeu;
        // LES DEUX GAMEROOMS (28/10) : FOR PLAYERS… montre la gameroom publique, WAITING FOR FRIENDS celle des amis ; pendant
        // le passage de l'une a l'autre, l'onglet n'en montre aucune.
        // ADVENTURE (04/12, trois onglets fixes) : seul l'onglet du milieu est une salle (une grille) ; MY ADVENTURES est une liste.
        var estAventure = jeu is not null && EnAventure(jeu);
        var surUneSalle = estAventure
            ? _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForFriends
            : _modele.OngletCourant is MultiplayerPanelModel.Onglet.WaitingForPlayers or MultiplayerPanelModel.Onglet.WaitingForFriends;
        var room = RoomDuJeu() is { } salle && (!surUneSalle
            || salle.EntreAmis == (_modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForFriends)) ? salle : null;
        var classique = (room?.NiveauEffectif ?? jeu?.Game.Level) != MultiplayerLevels.NelfePlay;
        var classe = jeu?.Game.EstClasse == true;
        var max = room?.Max ?? jeu?.Game.Players ?? 2;
        var presents = room?.Players.Count(joueur => joueur.Present) ?? 0;

        // L'ONGLET NEW ADVENTURE (27/11) : jamais vide. Ce qui va se passer (A maintenu sur la ligne du haut), puis une LIGNE par aventure de ce jeu
        // (▲▼ puis A en choisit une), ou « NO ADVENTURE YET ».
        var nouvelle = estAventure && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers;
        _modele.ListeDAventures = estAventure;
        _modele.AvecHeroes = JeuAHeros(jeu, estAventure);
        var surLesHeros = _modele.AvecHeroes && _modele.OngletCourant == MultiplayerPanelModel.Onglet.Heroes;
        // LES INVITATIONS (04/12) : celles du genre de CE panneau, la plus recente d'abord ; celle d'un autre genre pour ce jeu dit ou aller.
        var genreDuPanneau = estAventure ? GenreDInvitation.Aventure : GenreDInvitation.Multiplayer;
        var toutes = jeu is null ? [] : LesInvitations();
        var invitations = jeu is null ? [] : InvitationsCiblees.PourLePanneau(toutes, jeu.Game.Id, genreDuPanneau);
        var ailleurs = jeu is null ? null : InvitationsCiblees.Ailleurs(toutes, jeu.Game.Id, genreDuPanneau);
        NoterLesInvitationsAffichees(invitations, ailleurs, genreDuPanneau);
        // Les trois onglets d'Adventure sont toujours la : l'onglet du milieu ne se cache plus.
        _modele.OngletDeSalleCache = false;
        IReadOnlyList<LeaderboardOverlayService.JoueurMultiplayer> lignes = surUneSalle
            ? LesPlaces(room, max, T, estAventure)
            : Invitables().Select(ami => Ami(ami, T)).ToList();

        string? infoDeLaNouvelle = null;
        var consigne = string.Empty;
        // INVITE sans ami : le texte au centre (jamais rien). « LOADING » tant que la liste n'est pas lue ; le site muet ne se distingue pas d'une liste vide.
        List<LeaderboardOverlayService.LigneDeDefi>? lignesDesHeros = null;
        if (surLesHeros)
        {
            // L'ONGLET HEROES (05/12) : les heros du joueur, ou les heros presents dans le havre ; ni amis ni salle.
            lignes = [];
            var havre = Havre is { EnCours: true } h ? h : null;
            var mesHeros = _heros is { } lus && jeu is not null && lus.Jeu == jeu.Game.Id ? lus.Liste : null;
            var presentsDuHavre = havre?.Presents;
            lignesDesHeros = LesLignesDesHeros(mesHeros, presentsDuHavre, havre is not null, Texte);
            consigne = ConsigneDesHeros(mesHeros, _heros is { } deja && jeu is not null && deja.Jeu == jeu.Game.Id, presentsDuHavre, havre is not null, Texte);
            infoDeLaNouvelle = InfoDesHeros(havre is not null, presentsDuHavre?.Count ?? 0, Texte);
            _modele.PoserLesLignes(lignesDesHeros?.Count ?? 0);
        }
        else if (!surUneSalle && lignes.Count == 0)
        {
            consigne = _amisLus ? Texte("multiplayer.friends.none", "No friends online") : Texte("adventure.new.loading", "LOADING...");
        }

        if (nouvelle)
        {
            (lignes, infoDeLaNouvelle) = LesAventures(jeu!, T);
            // Aucune aventure : la consigne passe AU CENTRE, en gros, a la place de la carte « NO ADVENTURE YET » ; le bandeau du haut dit le jeu.
            // 04/12 : la liste ne cree plus rien (c'est NEW ADVENTURE), son bandeau n'annonce donc plus « HOLD A : START A NEW ADVENTURE ».
            var contenuLu = _aventures is { } vuesNeuves && vuesNeuves.Jeu == jeu!.Game.Id ? vuesNeuves.Contenu : null;
            infoDeLaNouvelle = InfoDuJeuAventure(jeu!.Game.Name, contenuLu?.Version, Texte);
            consigne = invitations.Count > 0 ? string.Empty : ConsigneAuCentre(contenuLu, Texte("adventure.new.none", "NO ADVENTURE YET FOR THIS GAME"));
            if (consigne.Length > 0)
            {
                lignes = [];
            }
            // Les lignes de « chargement », « hors ligne » et « aucune aventure » ne se choisissent pas.
            _modele.PoserLesLignes(invitations.Count + (_aventures is { } lues && lues.Jeu == jeu!.Game.Id ? lues.Contenu.Lignes?.Count ?? 0 : 0));
            // Une invitation en tete : la premiere ligne est deja choisie a l'arrivee (A la rejoint), tant que le joueur n'a pas touche aux lignes.
            if (invitations.Count > 0)
            {
                _modele.PreselectionnerLaLigne(0);
            }
        }
        else if (!surLesHeros)
        {
            _modele.PoserLesLignes(lignes.Count(ligne => !ligne.Libre));
        }

        var laFiche = LaFicheDeLaLigne(jeu?.Game.Id, nouvelle && consigne.Length == 0, Texte, invitations.Count);
        var (selection, selectionCourante) = surUneSalle ? LaBandeDesPersonnages() : (null, -1);

        var message = _refus is { } refusDuHavre && refusDuHavre.StartsWith("haven:", StringComparison.Ordinal)
                ? Texte("haven.refused." + refusDuHavre[6..], TexteDuRefusDuHavre(refusDuHavre[6..]))
            : _refus is "adventure_started" ? Texte("adventure.new.started", "NEW ADVENTURE STARTED")
            : _refus is "adventure_selected" ? Texte("adventure.new.selected", "ADVENTURE SELECTED")
            : _refus is "adventure_duplicated" ? Texte("adventure.duplicate.done", "Adventure \"{name}\" created from the latest save. The original does not change.").Replace("{name}", _copieFaite ?? string.Empty, StringComparison.Ordinal).Replace("%nom%", _copieFaite ?? string.Empty, StringComparison.Ordinal)
            : _refus is { Length: > 0 } refus ? TexteDuRefus(refus, estAventure, T, Texte)
            // UNE INVITATION D'UN AUTRE GENRE pour ce jeu (04/12) : le panneau dit ou aller (« RetroLife t'invite en MULTIPLAYER : ... »).
            : ailleurs is not null ? InvitationsCiblees.TexteDAilleurs(ailleurs, NomDuJeu(ailleurs.Jeu), Texte)
            // Une invitation MULTIPLAYER dans ce panneau : le geste pour la rejoindre ou la refuser.
            : !estAventure && invitations.Count > 0 ? TexteDInvitationMultiplayer(invitations[0], XEstLibrePourRefuser(), Texte)
            // v2.2 : sans refus, la notice du plan (reprise, copie automatique « auto_copy », copie impossible « copy_failed », repli) ou la preparation en cours.
            : estAventure && room?.Adventure is { Plan.Notice: not null } aventureDeLaSalle
                ? (aventureDeLaSalle.Prep?.EnAttente == true ? Texte("adventure.save.preparing", "Preparing the adventure save...") : RetroBat.Api.Adventure.AdventurePreparation.TexteDeLaNotice(aventureDeLaSalle.Plan!, Texte))
                // Sans notice : ce que la reprise va faire quand le groupe change (monde neuf, console redemarree, heros repris ou neuf).
                : estAventure && room is not null ? MessageDeGroupe(room, jeu, Texte)
                : string.Empty;

        return new LeaderboardOverlayService.ContenuMultiplayer(
            jeu is not null && EnAventure(jeu)
                // ADVENTURE : « reprendre » est la salle de l'aventure (retiree sans salle), « nouvelle » en commence une autre (A maintenu).
                // 04/12 : trois onglets FIXES. Celui du milieu est la grille de la salle : NEW ADVENTURE, ou le NOM DE L'AVENTURE de la salle (coupe).
                ? OngletsAventure(MultiplayerPanelModel.Titre(MultiplayerPanelModel.Onglet.InviteFriends), NomDeLAventureDeLaSalle(RoomDuJeu()),
                    Texte("adventure.tab.new", "NEW ADVENTURE"), T("adventure.tab.list"), _modele.AvecHeroes ? Texte("heroes.tab", "HEROES") : null)
                : MultiplayerPanelModel.Onglets.Select(MultiplayerPanelModel.Titre).ToList(),
            _modele.IndexAffiche,
            _modele.Etat == MultiplayerPanelModel.Foyer.Panneau,
            nouvelle || estAventure ? string.Empty : classique ? T("multiplayer.badge.classic") : string.Empty,
            infoDeLaNouvelle ?? (estAventure ? InfoDuJeuAventure(
                room is not null ? NomDuJeu(room.Game) : jeu!.Game.Name,
                _aventures is { } vues && vues.Jeu == (room?.Game ?? jeu!.Game.Id) ? vues.Contenu.Version : null, Texte) : classique ? T(classe ? "multiplayer.info.classic_ranked" : room is { EstClassic: true } && _jeuOuvert is { } ouvertInfo && _session.ProposeLesDeuxModes(ouvertInfo) ? T("multiplayer.info.classic_mode") : T("multiplayer.info.classic")) : LeRoulement(jeu?.Game, DateTimeOffset.UtcNow, T)),
            nouvelle || surLesHeros ? string.Empty : presents + "/" + max,
            room is { State: "countdown", CountdownMs: { } ms } ? DateTime.UtcNow.AddMilliseconds(ms) : null,
            lignes,
            _modele.Ligne,
            message,
            string.Empty,
            AidesDuPanneau(T),
            Selection: selection,
            SelectionCourante: selectionCourante,
            Disposition: surUneSalle
                ? DispositionPour(max)
                : LeaderboardOverlayService.DispositionDesJoueurs.Liste,
            // « VOTRE SELECTION » en haut a gauche du panneau (demande du user du 26/10), les memes jeux que la carte d'ES.
            // Une gameroom d'amis s'y dit « [AMIS] » devant son compte (question du user du 28/10).
            MaSelection: SelectionDuPanneau(_session.Etat.Rooms, estAventure).Take(3)
                .Select(r => new LeaderboardOverlayService.JeuDeMaSelection(
                    NomDuJeu(r.Game), (r.EntreAmis ? "[" + Texte("multiplayer.selection.friends", "FRIENDS") + "]  " : string.Empty)
                        + r.Players.Count(j => j.Present) + "/" + r.Max,
                    RoomDuJeu() is { } courante && r.Room == courante.Room))
                .ToList(),
            TitreDeMaSelection: estAventure ? Texte("adventure.selection", "YOUR ADVENTURES") : T("multiplayer.selection"),
            // Un jeu vu depuis la collection ADVENTURE (ou la seance d'une aventure) porte le logo d'ADVENTURE, pas celui de MULTIPLAYER.
            Logo: jeu is not null && EnAventure(jeu) ? RetroBat.Api.Adventure.AdventureCollection.Logo : null,
            Consigne: consigne,
            ListeDAventures: surLesHeros ? lignesDesHeros : nouvelle && consigne.Length == 0 ? LesLignesDeLaListe(_aventures is { } lues2 && lues2.Jeu == jeu!.Game.Id ? lues2.Contenu : null, jeu!.Game.Name, Texte, invitations) : null,
            ColonnesDeLaListe: surLesHeros ? [Texte("heroes.column.class", "CLASS"), Texte("heroes.column.level", "LEVEL")]
                : nouvelle ? [Texte("adventure.column.date", "DATE"), Texte("adventure.column.players", "PLAYERS")] : null,
            FicheDeLAventure: laFiche.Champs,
            CleDeLaCapture: laFiche.Sha,
            CaptureDeLAventure: laFiche.Capture);
    }

    // ── LA FICHE DE L'AVENTURE CHOISIE (04/12) ─────────────────────────────────────────────────────

    /// <summary>Les captures d'arret deja lues (PNG, au plus <see cref="CapturesGardees"/>) : jamais relues ni redecodees a chaque image.</summary>
    private readonly Dictionary<string, byte[]> _captures = new(StringComparer.Ordinal);

    private readonly Dictionary<string, DateTime> _capturesEnEchec = new(StringComparer.Ordinal);

    private readonly HashSet<string> _capturesEnCours = new(StringComparer.Ordinal);

    internal const int CapturesGardees = 6;

    private static readonly TimeSpan AttenteAvantNouvelEssai = TimeSpan.FromSeconds(60);

    /// <summary>Le png d'une capture si elle est deja en memoire ; sinon null et son chargement part EN TACHE DE FOND (disque, puis site), le panneau se redessine a l'arrivee.</summary>
    private byte[]? LaCapture(string sha, string aventure)
    {
        lock (_captures)
        {
            if (_captures.TryGetValue(sha, out var gardee))
            {
                return gardee;
            }

            if (_capturesEnCours.Contains(sha) || (_capturesEnEchec.TryGetValue(sha, out var echec) && DateTime.UtcNow - echec < AttenteAvantNouvelEssai))
            {
                return null;
            }

            _capturesEnCours.Add(sha);
        }

        _ = Task.Run(async () =>
        {
            byte[]? octets = null;
            try
            {
                var stockage = _services?.GetService(typeof(RetroBat.Api.Adventure.AdventureStockage)) as RetroBat.Api.Adventure.AdventureStockage;
                octets = stockage?.LireObjet(sha);
                if (octets is null && stockage is not null && RetroBat.Api.Adventure.AdventureStockage.NomSur(aventure)
                    && _services?.GetService(typeof(RetroBat.Api.Adventure.IAdventureSite)) is RetroBat.Api.Adventure.IAdventureSite site)
                {
                    // Le meme chemin que les autres objets d'une aventure partagee ; verifie contre son empreinte avant d'etre gardee.
                    using var delai = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var recu = await site.TelechargerObjetAsync(aventure, sha, delai.Token).ConfigureAwait(false);
                    if (recu is { Length: > 0 and <= 4_000_000 } && string.Equals(RetroBat.Api.Adventure.AdventureStockage.Empreinte(recu), sha, StringComparison.OrdinalIgnoreCase))
                    {
                        stockage.PoserObjet(recu);
                        octets = recu;
                    }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _journal.LogDebug(ex, "ADVENTURE : capture {Sha} non lue", sha);
            }

            lock (_captures)
            {
                _capturesEnCours.Remove(sha);
                if (octets is null)
                {
                    _capturesEnEchec[sha] = DateTime.UtcNow;
                    return;
                }

                if (_captures.Count >= CapturesGardees)
                {
                    _captures.Clear();
                }

                _captures[sha] = octets;
            }

            Rafraichir();
        });
        return null;
    }

    /// <summary>La fiche de la ligne choisie de la liste : ses champs, l'empreinte de sa capture et le png s'il est deja la. Rien sans liste ni ligne choisie.</summary>
    private (IReadOnlyList<LeaderboardOverlayService.ChampDeFiche>? Champs, string? Sha, byte[]? Capture) LaFicheDeLaLigne(string? jeu, bool liste, Func<string, string, string> texte, int invitations = 0)
    {
        // Les lignes d'invitation sont en tete : la fiche est celle de l'aventure choisie, decalee d'autant (rien sur une invitation).
        var rang = _modele.Ligne - invitations;
        if (!liste || jeu is null || _aventures is not { } vues || vues.Jeu != jeu || vues.Contenu.Lignes is not { Count: > 0 } lignes
            || rang < 0 || rang >= lignes.Count)
        {
            return (null, null, null);
        }

        var ligne = lignes[rang];
        var champs = RetroBat.Api.Adventure.AdventureFiche.Champs(ligne, texte, ligne.Jouable ? string.Empty : RetroBat.Api.Adventure.AdventureRefus.Texte(ligne.Raison, texte));
        return (champs, ligne.Capture, ligne.Capture is { Length: > 0 } sha ? LaCapture(sha, ligne.Id) : null);
    }

    /// <summary>
    /// LE ROULEMENT AU PANNEAU (24/10) : la valeur que l'hote ecrira si la partie part maintenant, et l'heure locale de la
    /// suivante (« LIGHTNING CUP · jusqu'a 16:00 »). Le nom est celui du jeu, jamais traduit.
    /// </summary>
    internal static string LeRoulement(MultiplayerGame? jeu, DateTimeOffset maintenant, Func<string, string> T)
        => jeu is { Level: MultiplayerLevels.NelfePlay, Rotation: { } roulement } && roulement.A(maintenant) is { } enCours
            ? enCours.Valeur.Name + " · " + T("multiplayer.rotation.until").Replace("{time}",
                enCours.Jusqua.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            : string.Empty;

    /// <summary>
    /// Deux places : deux cartes cote a cote ; trois ou quatre : une grille 2 x 2 ; au-dela, une ligne par joueur
    /// (retour du user du 22/10).
    /// </summary>
    internal static LeaderboardOverlayService.DispositionDesJoueurs DispositionPour(int places) => places switch
    {
        2 => LeaderboardOverlayService.DispositionDesJoueurs.Colonnes,
        3 or 4 => LeaderboardOverlayService.DispositionDesJoueurs.Grille,
        _ => LeaderboardOverlayService.DispositionDesJoueurs.Liste,
    };

    /// <summary>
    /// Une carte par place, numerotee comme la manette du netplay : les joueurs dans l'ordre d'arrivee, puis les places
    /// libres jusqu'au nombre de joueurs du jeu (retour du user du 22/10).
    /// </summary>
    private List<LeaderboardOverlayService.JoueurMultiplayer> LesPlaces(MultiplayerRoom? room, int max, Func<string, string> T, bool aventure = false)
    {
        if (room is null && aventure)
        {
            return LaGrilleDUneAventureNeuve(max, T);
        }

        // ▲▼ change son propre personnage tant que la gameroom attend ou decompte : sa carte le montre par des fleches.
        var choixOuvert = room?.State is "waiting" or "countdown" && _jeu is { ChoixOuverts: true };
        var lignes = (room?.Players ?? [])
            .Select((joueur, i) => Joueur(joueur, joueur.Present ? T("multiplayer.ready") : T("multiplayer.away"), T)
                with { Place = joueur.Seat ?? i + 1, ChoixModifiable = choixOuvert && joueur.You })
            .ToList();
        if (room is null)
        {
            return lignes;
        }

        // Une place libre de la gameroom d'amis attend un ami (28/10).
        var attente = room.EntreAmis ? Texte("multiplayer.seat.waiting_friend", "waiting for a friend") : T("multiplayer.seat.waiting");
        for (var place = lignes.Count + 1; place <= max; place++)
        {
            lignes.Add(new LeaderboardOverlayService.JoueurMultiplayer(T("multiplayer.seat.free"), string.Empty, string.Empty, false, false, false,
                null, attente, Place: place, Libre: true));
        }

        return lignes;
    }

    /// <summary>
    /// LA GRILLE DE NEW ADVENTURE sans salle (04/12) : ta carte « prete », puis les places libres selon les joueurs du jeu. Ouvrir le panneau n'assoit
    /// personne : la salle ne se cree sur le site qu'a l'invitation d'un ami ou a A maintenu. Ta carte reprend ton identite vue dans une salle
    /// precedente (pseudo, avatar), « YOU » tant que la borne n'en a vu aucune.
    /// </summary>
    private List<LeaderboardOverlayService.JoueurMultiplayer> LaGrilleDUneAventureNeuve(int max, Func<string, string> T)
    {
        var moi = _connues.Values.SelectMany(r => r.Players).FirstOrDefault(j => j.You);
        var cartes = new List<LeaderboardOverlayService.JoueurMultiplayer>
        {
            moi is null
                ? new LeaderboardOverlayService.JoueurMultiplayer(Texte("adventure.new.you", "YOU"), string.Empty, CouleurDe("moi"), true, true, true, null, T("multiplayer.ready"), T("multiplayer.host"), Place: 1)
                : Joueur(moi, T("multiplayer.ready"), T) with { Place = 1, Hote = true },
        };
        for (var place = 2; place <= Math.Max(2, max); place++)
        {
            cartes.Add(new LeaderboardOverlayService.JoueurMultiplayer(T("multiplayer.seat.free"), string.Empty, string.Empty, false, false, false,
                null, Texte("multiplayer.seat.waiting_friend", "waiting for a friend"), Place: place, Libre: true));
        }

        return cartes;
    }

    /// <summary>NIVEAU NELFEPLAY : tous les personnages du jeu en portraits, le choix du joueur en avant (▲▼).</summary>
    private (IReadOnlyList<LeaderboardOverlayService.PortraitDeChoix>?, int) LaBandeDesPersonnages()
    {
        if (_jeu is not { ChoixOuverts: true, Game: { Choices: { } choix } jeu })
        {
            return (null, -1);
        }

        var premier = choix[0];
        var rang = RangDuChoix(jeu);
        var mien = _session.MesChoix(jeu).GetValueOrDefault(premier.CleDu(rang), premier.DefautDu(rang));
        // Les personnages de MA place (Title Fight : chaque ecran a ses quatre boxeurs) ; avant d'etre assis, ceux du choix.
        var valeurs = premier.ValeursDe(RoomDuJeu()?.Players.FirstOrDefault(j => j.You)?.Seat);
        var bande = valeurs.Select(valeur => new LeaderboardOverlayService.PortraitDeChoix(PortraitDu(valeur), valeur.Name)).ToList();
        return (bande, valeurs.ToList().FindIndex(valeur => valeur.Value == mien));
    }

    /// <summary>
    /// L'image d'un choix : celle du Data Pack d'abord (23/10), deja sur la borne. A defaut, le badge RetroAchievements en
    /// cache, telecharge a la premiere demande (une image publique, sans cle) ; le chemin est rendu tout de suite, le
    /// panneau dessine le portrait des qu'il est la.
    /// </summary>
    private string? PortraitDu(MultiplayerChoiceValue? valeur)
    {
        if (valeur?.CheminDeLImage(DossierDuCatalogue) is { } image && File.Exists(image))
        {
            return image;
        }

        var badge = valeur?.RaBadge;
        if (_retroAchievements?.CheminDuBadge(badge) is not { } chemin)
        {
            return null;
        }

        if (!File.Exists(chemin) && _demandes.TryAdd("badge:" + badge, true))
        {
            _ = Task.Run(async () =>
            {
                // Deux a la fois : une bande de vingt portraits demandee d'un coup se faisait limiter par le serveur, et
                // un portrait manque ne revenait plus avant un redemarrage de l'API (retour du user du 22/10). Un echec
                // se reessaie une minute plus tard, au dessin suivant.
                await _telechargementsDePortraits.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _retroAchievements.TelechargerLeBadgeAsync(badge!, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    _journal?.LogDebug(ex, "MULTIPLAYER : portrait {Badge} en echec", badge);
                }
                finally
                {
                    _telechargementsDePortraits.Release();
                }

                if (!File.Exists(chemin))
                {
                    _journal?.LogInformation("MULTIPLAYER : portrait {Badge} non telecharge (media.retroachievements.org), nouvel essai dans une minute", badge);
                    await Task.Delay(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                    _demandes.TryRemove("badge:" + badge, out _);
                }

                Rafraichir();
            });
        }

        return chemin;
    }

    /// <summary>
    /// La planche d'avatar d'un joueur : la sienne si la borne la detient, sinon demandee au relais (comme pour la foule
    /// d'un direct) ; le panneau se redessine quand elle arrive.
    /// </summary>
    private string? PlancheDe(MultiplayerAvatar? avatar)
    {
        if (_planches is null || avatar?.Sheet is not { } sha || !RetroBat.Api.Avatar.AvatarSheetStore.EstSha(sha))
        {
            return null;
        }

        if (!_planches.Has(sha) && _relaisDesPlanches is not null && _demandes.TryAdd("planche:" + sha, true))
        {
            _ = Task.Run(async () =>
            {
                await _relaisDesPlanches.RequestAsync(sha, CancellationToken.None, "avatar").ConfigureAwait(false);
                for (var essai = 0; essai < 15 && !_planches.Has(sha); essai++)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }

                Rafraichir();
            });
        }

        return _planches.ObjectPath(sha);
    }

    private LeaderboardOverlayService.ContenuMultiplayer ComposerLeResultat(Func<string, string> T)
    {
        _connues.TryGetValue(_roomDuResultat, out var connue);
        var finie = _session.Etat.Rooms.FirstOrDefault(r => r.Room == _roomDuResultat) ?? connue;
        var classique = (finie?.NiveauEffectif ?? _jeu?.Game.Level) != MultiplayerLevels.NelfePlay;
        // Classee (23/10) : une rencontre versus a fin lue, quel que soit le niveau ; sa cote et son vainqueur s'affichent.
        // Annulee sur le bilan du wrapper (22/10) : ni vainqueur, ni cote, ni ecart.
        var annulee = finie?.Ended?.Result == "void";
        // Non disputee (26/10) : un joueur n'a pas joue ; comme une rencontre annulee, ni vainqueur ni cote.
        var nonDisputee = finie?.Ended?.Result == "unplayed";
        IReadOnlyList<int> placesDeLaRencontre = finie is null ? [] : MultiplayerLaunchService.PlacesDe(finie);
        var classe = _jeu?.Game is { } jeuDuResultat && (finie is null ? jeuDuResultat.EstClasse : jeuDuResultat.ClassePour(placesDeLaRencontre))
            && !annulee && !nonDisputee;
        // NIVEAU NELFEPLAY : la place gagnante lue chez l'hote (V24-16) ; le gagnant d'abord, une defaite presentee avec
        // le meme soin (00quater.3).
        var gagnante = classe ? finie?.Ended?.WinnerSeat : null;
        // UNE FIN A PLUSIEURS (CDC Classements v1.0 §7) : le rang de chaque humain, celui du site, sinon celui lu ici.
        var rangs = classe ? RangsDuResultat(finie) : null;
        var rangDe = (int? place) => place is not null && rangs?.FirstOrDefault(r => r.Seat == place) is { } r ? r : null;
        if (rangs is not null && gagnante is null)
        {
            gagnante = MultiplayerIssue.DesRangs(rangs).Gagnante;
        }
        var elo = finie?.Ended?.Elo;
        MultiplayerEvolution? EloDe(int? place)
            => place is not null && elo is not null && elo.TryGetValue(place.Value.ToString(CultureInfo.InvariantCulture), out var e) ? e : null;
        // L'ABANDON : celui qui part prend la defaite et perd des points, l'autre ne gagne ni ne perd rien.
        var abandon = classe ? finie?.Ended?.AbandonedSeat : null;
        // UNE COOP A FIN LUE (06/11) : mission accomplie ou GAME OVER, lus ici, sinon la raison de fin que l'hote a donnee.
        var mission = MissionDuResultat(finie);
        // RANK-03 : la cote ne s'affiche qu'une fois le resultat valide, avec « Verification en cours » avant.
        var bandeauDuResultat = finie?.Ended?.Result switch
        {
            "pending" => T("multiplayer.result.pending"),
            "disputed" => T("multiplayer.result.disputed"),
            "void" => T("multiplayer.result.void_note"),
            "unplayed" => T("multiplayer.result.unplayed_note"),
            // Amicale (26/10) : une victoire deja comptee aujourd'hui contre cet adversaire ; le vainqueur reste montre.
            "friendly" => T("multiplayer.result.friendly_note"),
            _ => string.Empty,
        };
        // En cartes, P1 reste a gauche ; en liste, le gagnant d'abord.
        var joueursDuResultat = (finie?.Players ?? []).Where(j => j.Seat is not null || finie?.State != "finished").ToList();
        var disposition = DispositionPour(finie?.Max ?? joueursDuResultat.Count);
        var enListe = disposition == LeaderboardOverlayService.DispositionDesJoueurs.Liste;
        var joueurs = joueursDuResultat
            .OrderBy(j => !enListe ? 0 : rangs is not null ? rangDe(j.Seat)?.Rank ?? 99 : gagnante is not null && j.Seat == gagnante ? 0 : 1)
            .ThenBy(j => j.Seat ?? 99)
            .Select(j =>
            {
                // Le numero de la place est dans sa pastille : l'etat n'a plus a dire « P1 ».
                var ligne = Joueur(j with { Present = true }, string.Empty, T) with { Place = j.Seat };
                if (abandon is not null && j.Seat is not null)
                {
                    var perte = EloDe(j.Seat);
                    var ecart = perte is null ? 0 : (int)Math.Round(perte.After - perte.Before);
                    return ligne with
                    {
                        Issue = j.Seat == abandon ? T("multiplayer.result.abandon") : string.Empty,
                        Abandon = j.Seat == abandon,
                        Cote = perte is null ? ligne.Cote : "ELO " + Math.Round(perte.After).ToString(CultureInfo.InvariantCulture),
                        Evolution = perte is null ? string.Empty : ecart.ToString(CultureInfo.InvariantCulture),
                        Stats = StatsDe(finie, j.Seat, T),
                    };
                }

                if (gagnante is null || j.Seat is null)
                {
                    return ligne;
                }

                // La cote d'apres la rencontre, et son ecart (RANK-03 : seulement un resultat valide en porte une).
                var evolution = EloDe(j.Seat);
                var delta = evolution is null ? 0 : (int)Math.Round(evolution.After - evolution.Before);
                return ligne with
                {
                    // Le match nul (place 0, 23/10) : ni vainqueur ni vaincu. A plusieurs, chacun a son rang (« 2E PLACE »).
                    Issue = rangs is not null && rangDe(j.Seat) is { } rang
                        ? IssueDuRang(rang, rangs, gagnante, T)
                        : T(gagnante == MultiplayerResultats.MatchNul ? "multiplayer.result.draw"
                            : j.Seat == gagnante ? "multiplayer.result.victory" : "multiplayer.result.defeat"),
                    Gagnant = EstVainqueur(j.Seat, rangs, gagnante),
                    Cote = evolution is null ? ligne.Cote : "ELO " + Math.Round(evolution.After).ToString(CultureInfo.InvariantCulture),
                    Evolution = evolution is null ? string.Empty : (delta >= 0 ? "+" : "") + delta.ToString(CultureInfo.InvariantCulture),
                    Stats = StatsDe(finie, j.Seat, T),
                };
            })
            .ToList();
        var maPlace = finie?.Players.FirstOrDefault(j => j.You)?.Seat;
        var titre = annulee ? T("multiplayer.result.void")
            : nonDisputee ? T("multiplayer.result.unplayed")
            : classique && !classe ? T("multiplayer.result.classic")
            : abandon is not null && maPlace is not null ? T(maPlace == abandon ? "multiplayer.result.abandon" : "multiplayer.result.opponent_left")
            : rangs is not null && rangDe(maPlace) is { } monRang ? IssueDuRang(monRang with { Camp = null }, rangs, gagnante, T)
            : gagnante == MultiplayerResultats.MatchNul ? T("multiplayer.result.draw")
            : gagnante is not null && maPlace is not null ? T(maPlace == gagnante ? "multiplayer.result.victory" : "multiplayer.result.defeat")
            : mission is not null ? MotDeLaMission(mission)
            : T("multiplayer.result.title");
        if (abandon is not null && maPlace is not null)
        {
            // Celui qui part lit ou en est son compteur ; l'autre, que sa cote ne bouge pas.
            var conduite = _session.Etat.Conduite;
            bandeauDuResultat = maPlace == abandon
                ? _textes.Format("multiplayer.abandon.counter", Langue(),
                    ("n", (conduite?.Abandons ?? 1).ToString(CultureInfo.InvariantCulture)),
                    ("limit", (conduite?.Limit ?? 3).ToString(CultureInfo.InvariantCulture)))
                : T("multiplayer.abandon.opponent");
        }
        var duree = finie?.Ended?.DurationS ?? _dureeDuResultat;
        var info = duree is { } secondes
            ? T("multiplayer.result.playtime") + " " + TimeSpan.FromSeconds(secondes).ToString(secondes >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture)
            : string.Empty;
        // Une coop qui concourt (31/10/2026) : le classement en badge, et sa regle en note.
        var concourt = _jeu?.Game is { } jeuFini && MultiplayerScoring.Concourt(jeuFini);
        var ecranDeFin = ComposerLEcranDeFin(finie, joueursDuResultat, gagnante, EloDe,
            annulee || nonDisputee || (classique && !classe) || (abandon is not null && maPlace is not null) ? titre : null, titre,
            concourt ? MultiplayerScoring.Etiquette : classique ? T("multiplayer.badge.classic") : string.Empty,
            concourt ? Texte("multiplayer.end.onecc_note", "Each score counts up to its player's first continue.")
                : classique && !classe && !annulee && !nonDisputee ? T("multiplayer.result.classic_note") : bandeauDuResultat, duree, T, rangs,
            annulee || nonDisputee ? null : mission);

        return new LeaderboardOverlayService.ContenuMultiplayer(
            [titre],
            0,
            false,
            classique ? T("multiplayer.badge.classic") : string.Empty,
            info,
            string.Empty,
            null,
            joueurs,
            -1,
            string.Empty,
            classique && !classe && !annulee && !nonDisputee ? T("multiplayer.result.classic_note") : bandeauDuResultat,
            [new(_glypheValider, T("multiplayer.help.replay")), new(_glypheAnnuler, T("multiplayer.help.close"))],
            PartageDesDegats: classe ? LePartage(finie, T) : null,
            Disposition: disposition,
            // En plein ecran, jusqu'a OK (retour du user du 23/10) : « OK » se lit dans toutes les langues.
            PleinEcran: true,
            BoutonOk: "OK",
            GlypheOk: _glypheValider,
            Fin: ecranDeFin,
            Logo: LogoDeLaCollection());
    }

    /// <summary>
    /// L'ECRAN DE FIN v2 (CDC Ecrans v1.0) : le mot de fin du type (une rencontre annulee, un abandon ou une partie Classique
    /// gardent le titre du resultat), le vainqueur d'abord, puis chaque joueur avec son personnage, sa lettre et sa cote
    /// d'apres la rencontre, ses mesures, ses etoiles et sa distinction ; la jauge globale ; le fanart de ce jeu sur cette borne.
    /// </summary>
    private LeaderboardOverlayService.EcranDeFin ComposerLEcranDeFin(MultiplayerRoom? finie, IReadOnlyList<MultiplayerJoueur> joueurs, int? gagnante,
        Func<int?, MultiplayerEvolution?> eloDe, string? titreImpose, string titre, string badge, string note, int? duree, Func<string, string> T,
        IReadOnlyList<MultiplayerRang>? rangs = null, MultiplayerFinDeMission? mission = null)
    {
        var jeu = _jeu?.Game;
        var nul = gagnante == MultiplayerResultats.MatchNul;
        // La version du film se lit du point de vue du vainqueur (le rang 1, sinon la place gagnante) ; sans vainqueur, d'aucune
        // place : le titre du resultat.
        var maPlace = _vuDuVainqueur
            ? (nul ? null : rangs?.FirstOrDefault(r => r.Rank == 1)?.Seat ?? gagnante)
            : finie?.Players.FirstOrDefault(j => j.You)?.Seat;
        var monRang = rangs?.FirstOrDefault(r => r.Seat == maPlace);
        // A plusieurs (CDC Classements v1.0 §7) : VICTOIRE au rang 1, sinon le rang de cette borne (« 3E PLACE »).
        var mot = titreImpose
            ?? (monRang is not null && MultiplayerIssue.UnitesDe(rangs!) > 2 && monRang.Rank > 1 ? TexteDuRang(monRang.Rank, T)
                : nul ? T("multiplayer.end.draw")
                : gagnante is not null && maPlace is not null ? T(EstVainqueur(maPlace, rangs, gagnante) ? "multiplayer.end.victory" : "multiplayer.end.defeat")
                : titre);
        var vainqueur = nul ? null : gagnante;
        var assis = joueurs.Where(j => j.Seat is not null)
            .OrderBy(j => rangs?.FirstOrDefault(r => r.Seat == j.Seat)?.Rank ?? (vainqueur is not null && j.Seat == vainqueur ? 0 : 99))
            .ThenBy(j => j.Seat)
            .ToList();
        var (profil, valeurs) = ValeursDeLaRencontre(finie, assis.Select(j => j.Seat!.Value));
        var calcul = profil is not null && valeurs.Count > 0 ? MultiplayerEcranDeFin.Calculer(profil, valeurs, vainqueur, T) : null;
        var milliers = new NumberFormatInfo { NumberGroupSeparator = " ", NumberGroupSizes = [3] };
        var rang = 0;
        // UNE COOP QUI CONCOURT (31/10/2026) : le score de chaque place en premiere mesure, des qu'il arrive.
        var scores = jeu is not null && MultiplayerScoring.Concourt(jeu) ? finie?.Ended?.Scores ?? new Dictionary<string, IReadOnlyDictionary<string, MultiplayerScoreDeFin>>() : null;
        MultiplayerScoreDeFin? ScoreDe(int place, string regle)
            => scores is not null && scores.TryGetValue(place.ToString(CultureInfo.InvariantCulture), out var deLaPlace)
               && deLaPlace.TryGetValue(regle, out var score) && MultiplayerScoring.PlaceAffichee(score) is not null ? score : null;
        var meilleur = scores is null ? 0 : assis.Select(j => ScoreDe(j.Seat!.Value, "1cc-multi")?.Score ?? 0).DefaultIfEmpty(0).Max();
        var fiches = assis.Select(j =>
        {
            var place = j.Seat!.Value;
            var mesures = calcul?.Mesures.GetValueOrDefault(place) ?? [];
            if (scores is not null)
            {
                var score = ScoreDe(place, "1cc-multi");
                mesures = [new LeaderboardOverlayService.MesureDeFin("trophee", MultiplayerScoring.Etiquette, score?.Score,
                    score is null || meilleur <= 0 ? 0 : (double)score.Score / meilleur, score is not null && score.Score == meilleur && meilleur > 0,
                    Milliers: true, Suffixe: score is null ? string.Empty : MultiplayerScoring.PlaceAffichee(score)!), .. mesures.Take(2)];
            }
            var apres = eloDe(place);
            var cote = apres?.After ?? j.Rating?.Value;
            var ecart = apres is null ? 0 : (int)Math.Round(apres.After - apres.Before);
            return new LeaderboardOverlayService.JoueurDeFin(
                place,
                j.Pseudo.Length > 0 ? j.Pseudo : j.Handle,
                PersonnageDe(j),
                PortraitDeJoueur(j),
                cote is null ? string.Empty : j.Rating is { Provisional: true } ? "?" : MultiplayerCote.LettreDe(cote.Value),
                cote is null ? string.Empty : Math.Round(cote.Value).ToString("#,0", milliers),
                apres is null ? string.Empty : (ecart >= 0 ? "+" : "") + ecart.ToString(CultureInfo.InvariantCulture),
                EstVainqueur(place, rangs, vainqueur),
                rangs?.FirstOrDefault(r => r.Seat == place)?.Rank ?? (vainqueur is null ? null : ++rang),
                calcul?.Distinctions.GetValueOrDefault(place) ?? string.Empty,
                mesures,
                CoequipiersDe(j));
        }).ToList();

        // Le score de ce joueur, mis en avant a la place du vainqueur, des que le sien est arrive.
        LeaderboardOverlayService.ScoreDeFin? monScore = null;
        if (scores is not null && maPlace is { } moi && ScoreDe(moi, "1cc-multi") is { } mien)
        {
            var uneVie = ScoreDe(moi, "1lc-multi");
            var placeDuMien = MultiplayerScoring.PlaceAffichee(mien)!;
            monScore = new LeaderboardOverlayService.ScoreDeFin(
                Texte("multiplayer.end.your_score", "Your score"),
                MultiplayerScoring.Milliers(mien.Score),
                MultiplayerScoring.Etiquette + (placeDuMien.Length > 0 ? " · " + placeDuMien : string.Empty),
                uneVie is null ? string.Empty : MultiplayerScoring.EtiquetteUneVie + "  " + MultiplayerScoring.Milliers(uneVie.Score)
                    + (MultiplayerScoring.PlaceAffichee(uneVie) is { Length: > 0 } placeUneVie ? " · " + placeUneVie : string.Empty),
                mien.Status == "published" && mien.Rank == 1);
        }

        monScore = AvecLEtape(mission, monScore, Texte);
        var coop = string.Equals(jeu?.Family, "coop", StringComparison.Ordinal);
        return new LeaderboardOverlayService.EcranDeFin(
            _roomDuResultat,
            StylesDesEcrans.TypeDe(jeu?.EloType, jeu?.Family),
            mot,
            jeu?.Name ?? string.Empty,
            duree is { } s ? TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture) : string.Empty,
            FanartDuJeu(),
            fiches,
            calcul?.Jauge,
            note,
            badge,
            // En coop, REJOUER au lieu de REVANCHE (CDC Ecrans v1.0, §2.1) et sa propre phrase, des que le Data Pack a leurs
            // textes : sans eux, les mots d'avant, dans la langue de la borne.
            new(T("multiplayer.end.over"), T("multiplayer.end.winner"),
                coop ? Texte("multiplayer.end.tagline_coop", T("multiplayer.end.tagline")) : T("multiplayer.end.tagline"), T("multiplayer.end.hold"),
                coop ? Texte("multiplayer.end.replay", T("multiplayer.end.rematch")) : T("multiplayer.end.rematch"), T("multiplayer.end.quit")),
            _glypheValider,
            _glypheAnnuler,
            // E4 (26/10) : une police imposee par le catalogue l'emporte sur celle du type.
            jeu?.Ecran?.Police is { Length: > 0 } police ? police : null,
            monScore,
            Logo: LogoDeLaCollection());
    }

    /// <summary>Le logo d'ADVENTURE quand le jeu du panneau est celui d'une aventure, sinon null (le logo de MULTIPLAYER).</summary>
    private string? LogoDeLaCollection()
        => _jeu is { } jeuCourant && EnAventure(jeuCourant) ? RetroBat.Api.Adventure.AdventureCollection.Logo : null;

    /// <summary>
    /// L'issue d'une coop a fin lue : celle lue sur cette borne (avec l'etape), l'issue de l'hote l'emportant quand la
    /// plateforme l'a ; sinon celle que dit la raison de fin de l'hote ; null hors d'une coop ou sans fin lue.
    /// </summary>
    private MultiplayerFinDeMission? MissionDuResultat(MultiplayerRoom? finie)
    {
        if (_jeu?.Game is not { Family: "coop" })
        {
            return null;
        }

        MultiplayerFinDeMission? vue;
        lock (_verrou)
        {
            vue = _missionVue;
        }

        return Combiner(vue, finie?.Ended);
    }

    /// <summary>
    /// L'issue d'une coop a montrer : celle de l'hote quand la plateforme la rend avec son etape ; sinon celle lue ici,
    /// l'issue de l'hote l'emportant ; sinon la seule raison de fin de l'hote (sans etape) ; null sans rien de tout cela.
    /// </summary>
    internal static MultiplayerFinDeMission? Combiner(MultiplayerFinDeMission? vue, MultiplayerFin? fin)
    {
        var deLHote = MultiplayerFinDeMission.DeLaRaison(fin?.Reason);
        if (deLHote is not null && fin?.Stage is { Name.Length: > 0 } etape)
        {
            return new MultiplayerFinDeMission(deLHote.Accomplie, vue?.Etape, etape.Name, etape.Cleared);
        }

        return vue is not null && deLHote is not null ? vue with { Accomplie = deLHote.Accomplie } : vue ?? deLHote;
    }

    /// <summary>
    /// UNE COOP A FIN LUE (06/11, V24-18 « meilleur stage ») : l'etape de la fin en grand, a la place du vainqueur, et les
    /// etapes franchies en ruban ; une coop qui concourt garde son score, l'etape passe dans sa ligne du dessous si elle est
    /// libre. Sans etape nommee, rien ne change. <paramref name="texte"/> : la cle, et son texte par defaut.
    /// </summary>
    internal static LeaderboardOverlayService.ScoreDeFin? AvecLEtape(MultiplayerFinDeMission? mission, LeaderboardOverlayService.ScoreDeFin? monScore,
        Func<string, string, string> texte)
    {
        if (mission?.NomDeLEtape is not { Length: > 0 } etape)
        {
            return monScore;
        }

        // Le ruban ne repete pas le titre : une seule etape accomplie (une partie = une mission) n'en a pas.
        var franchies = mission.Franchies <= 0 || (mission.Accomplie && mission.Franchies == 1) ? string.Empty
            : texte("multiplayer.end.stages_cleared", "STAGES CLEARED: {n}").Replace("{n}", mission.Franchies.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        var libelle = mission.Accomplie ? texte("multiplayer.end.stage_cleared", "Stage cleared") : texte("multiplayer.end.stage_reached", "Stage reached");
        return monScore is null
            ? new LeaderboardOverlayService.ScoreDeFin(libelle, etape, franchies, string.Empty, false)
            : monScore with { Second = monScore.Second.Length > 0 ? monScore.Second : libelle.ToUpperInvariant() + "  " + etape };
    }

    /// <summary>« MEILLEUR STAGE » (CDC Ecrans v1.0, §3.2), en anglais tant que le Data Pack n'a pas son texte.</summary>
    private string MeilleurStage() => Texte("multiplayer.panel.best_stage", "BEST STAGE");

    /// <summary>Le mot de fin d'une coop : « MISSION ACCOMPLIE ! » ou « GAME OVER » (CDC Ecrans v1.0, §1.1).</summary>
    private string MotDeLaMission(MultiplayerFinDeMission mission)
        => mission.Accomplie ? Texte("multiplayer.end.mission_complete", "MISSION COMPLETE!") : Texte("multiplayer.end.game_over", "GAME OVER");

    /// <summary>Les rangs d'une fin a plusieurs : ceux que le site a recus de l'hote, sinon ceux lus sur cette borne ; null en duel.</summary>
    private IReadOnlyList<MultiplayerRang>? RangsDuResultat(MultiplayerRoom? finie)
    {
        if (_jeu?.Game.RankingEnd is null)
        {
            return null;
        }

        if (finie?.Ended?.Ranks is { Count: > 0 } duSite)
        {
            return duSite.Select(r => new MultiplayerRang(r.Seat, r.Rank, r.Camp)).ToList();
        }

        lock (_verrou)
        {
            return _rangsVus;
        }
    }

    /// <summary>Cette place a-t-elle gagne ? Son rang le dit (tout le camp vainqueur), sinon la place gagnante ; jamais un match nul.</summary>
    internal static bool EstVainqueur(int? place, IReadOnlyList<MultiplayerRang>? rangs, int? gagnante)
        => gagnante is not null && gagnante != MultiplayerResultats.MatchNul
           && (rangs?.FirstOrDefault(r => r.Seat == place) is { } rang ? rang.Rank == 1 : place == gagnante);

    /// <summary>
    /// Ce que dit la ligne d'un joueur classe : VICTOIRE au rang 1 (MATCH NUL si plusieurs y sont sans camp commun), DEFAITE entre
    /// deux joueurs ou deux camps, sinon son rang (« 3E PLACE ») ; son equipe a la suite dans un jeu en equipes.
    /// </summary>
    internal static string IssueDuRang(MultiplayerRang rang, IReadOnlyList<MultiplayerRang> rangs, int? gagnante, Func<string, string> T)
    {
        var issue = rang.Rank == 1
            ? T(gagnante == MultiplayerResultats.MatchNul ? "multiplayer.result.draw" : "multiplayer.result.victory")
            : MultiplayerIssue.UnitesDe(rangs) > 2 ? TexteDuRang(rang.Rank, T) : T("multiplayer.result.defeat");
        if (rang.Camp is not { } camp)
        {
            return issue;
        }

        var equipe = T("multiplayer.result.team");
        var numero = camp.ToString(CultureInfo.InvariantCulture);
        return issue + " · " + (equipe == "multiplayer.result.team" ? numero : equipe.Replace("{camp}", numero));
    }

    /// <summary>« 2E PLACE », « 3RD PLACE »... (cles <c>multiplayer.rank.N</c>) ; « #N » si la cle manque encore au Data Pack.</summary>
    private static string TexteDuRang(int rang, Func<string, string> T)
    {
        var cle = "multiplayer.rank." + rang.ToString(CultureInfo.InvariantCulture);
        var texte = T(cle);
        return texte == cle ? "#" + rang.ToString(CultureInfo.InvariantCulture) : texte;
    }

    private string? _cheminDuFanart;
    private string? _fanart;

    /// <summary>
    /// Le fanart du jeu sur cette borne, sinon sa capture : lu une fois par jeu dans son gamelist. Un fanart ecarte au
    /// catalogue (suggestif, Final Fight) laisse la capture seule.
    /// </summary>
    private string? FanartDuJeu()
    {
        var chemin = _jeu?.Path;
        if (chemin != _cheminDuFanart)
        {
            _cheminDuFanart = chemin;
            _fanart = _jeu?.Game.Ecran?.Fanart == false
                ? RetroBat.Api.Media.MediaDuGamelist.Resoudre(chemin, "image")
                : RetroBat.Api.Media.MediaDuGamelist.Resoudre(chemin, "fanart", "image");
        }

        return _fanart;
    }

    /// <summary>Le profil des statistiques et les valeurs de chaque place qui en a.</summary>
    private (MultiplayerStatsProfil? Profil, Dictionary<int, IReadOnlyList<MultiplayerEcranDeFin.ValeurDeFin>> Valeurs) ValeursDeLaRencontre(
        MultiplayerRoom? room, IEnumerable<int> places)
    {
        var valeurs = new Dictionary<int, IReadOnlyList<MultiplayerEcranDeFin.ValeurDeFin>>();
        var profil = _mesuresVues?.Profil ?? (_jeu?.Game is { } jeu ? MultiplayerStatsProfil.Pour(jeu, out _) : null);
        if (profil is null)
        {
            return (null, valeurs);
        }

        foreach (var place in places)
        {
            if (ValeursDe(room, profil, place) is { } lues)
            {
                valeurs[place] = lues.Select(v => new MultiplayerEcranDeFin.ValeurDeFin(v.Mesure, v.Valeur, v.Etat)).ToList();
            }
        }

        return (profil, valeurs);
    }

    /// <summary>La part des degats infliges par chaque place d'un duel, a leurs couleurs (P1 a gauche).</summary>
    private LeaderboardOverlayService.Partage? LePartage(MultiplayerRoom? room, Func<string, string> T)
    {
        if (StatsDeLaRencontre(room) is not { } stats || !stats.TryGetValue("1", out var p1) || !stats.TryGetValue("2", out var p2)
            || p1.Damage + p2.Damage <= 0)
        {
            return null;
        }

        var couleur = (int place) => room.Players.FirstOrDefault(j => j.Seat == place) is { } j ? CouleurDe(j.Handle) : "8A93A6";
        return new LeaderboardOverlayService.Partage(p1.Damage / (double)(p1.Damage + p2.Damage), couleur(1), couleur(2), T("multiplayer.result.damage"));
    }

    private LeaderboardOverlayService.JoueurMultiplayer Joueur(MultiplayerJoueur joueur, string etat, Func<string, string> T)
        => new(
            joueur.Pseudo.Length > 0 ? joueur.Pseudo : joueur.Handle,
            joueur.Country,
            CouleurDe(joueur.Handle),
            joueur.Host,
            joueur.You,
            joueur.Present,
            Barres(joueur.RttMs),
            etat,
            T("multiplayer.host"),
            PersonnageDe(joueur),
            Avatar: PlancheDe(joueur.Avatar),
            Portrait: PortraitDeJoueur(joueur),
            Portraits: PortraitsDuJoueur(joueur),
            RangCourant: joueur.You && _jeu is { Game: var jeuDuJoueur } && AuChoixDuPersonnage() is not null ? RangDuChoix(jeuDuJoueur) - 1 : -1,
            // Versus classe : la cote du joueur sur ce jeu, a la suite de son pseudo ; « provisoire » pendant ses 10
            // premieres rencontres et tant qu'il n'a pas rencontre 3 adversaires differents (RANK-03).
            // Coop qui concourt (31/10) : son meilleur 1CC MULTI et sa place, a la place de la cote.
            Cote: joueur.Rating is { } cote ? cote.Lettre + " · ELO " + Math.Round(cote.Value).ToString(CultureInfo.InvariantCulture)
                : joueur.UnCreditMulti is { } score ? MultiplayerScoring.Etiquette + " " + MultiplayerScoring.ScoreEtRang(score)
                // Coop a fin lue (06/11, V24-18) : son meilleur stage sur ce jeu.
                : joueur.BestStage is { Name.Length: > 0 } etape ? MeilleurStage() + " " + etape.Name
                : string.Empty,
            Provisoire: joueur.Rating is { Provisional: true } ? T("multiplayer.rating.provisional") : string.Empty);

    /// <summary>NIVEAU NELFEPLAY : le portrait du personnage de ce joueur.</summary>
    private string? PortraitDeJoueur(MultiplayerJoueur joueur)
    {
        if (_jeu is not { ChoixOuverts: true, Game: { Choices: { } choix } jeu })
        {
            return null;
        }

        var premier = choix[0];
        var valeur = ValeurJouee(joueur, jeu, premier);
        return PortraitDu(premier.ValeursDe(joueur.Seat).FirstOrDefault(x => x.Value == valeur));
    }

    /// <summary>Plusieurs choix par place (v1.0 §8.2) : le portrait de chaque personnage de l'equipe, dans l'ordre des choix.</summary>
    private IReadOnlyList<string?>? PortraitsDuJoueur(MultiplayerJoueur joueur)
    {
        if (_jeu is not { ChoixOuverts: true, Game: { Choices: [{ Picks: > 1 } premier, ..] } jeu } || ChoixDe(joueur, jeu, premier) < 2)
        {
            return null;
        }

        return EquipeDe(joueur, jeu, premier).Select(valeur => PortraitDu(premier.ValeursDe(joueur.Seat).FirstOrDefault(x => x.Value == valeur))).ToList();
    }

    /// <summary>Les suivants de l'equipe de ce joueur (ecrans de lancement et de fin), ou null : un seul personnage.</summary>
    private IReadOnlyList<string?>? CoequipiersDe(MultiplayerJoueur joueur)
        => PortraitsDuJoueur(joueur) is { Count: > 1 } equipe ? equipe.Skip(1).ToList() : null;

    /// <summary>L'equipe de ce joueur : la sienne tout de suite (▲▼), celle de la gameroom pour les autres.</summary>
    private IReadOnlyList<int> EquipeDe(MultiplayerJoueur joueur, MultiplayerGame jeu, MultiplayerChoice premier)
    {
        var siens = joueur.You ? _session.MesChoix(jeu) : joueur.Choices;
        return premier.Equipe(rang => siens is not null && siens.TryGetValue(premier.CleDu(rang), out var v) ? v : null, ChoixDe(joueur, jeu, premier));
    }

    /// <summary>La valeur voulue par ce joueur : la sienne tout de suite (▲▼), celle de la gameroom pour les autres.</summary>
    private int ValeurVoulue(MultiplayerJoueur joueur, MultiplayerGame jeu, MultiplayerChoice premier)
        => joueur.You ? _session.MesChoix(jeu).GetValueOrDefault(premier.Key, premier.Default)
            : joueur.Choices is not null && joueur.Choices.TryGetValue(premier.Key, out var v) ? v
            : premier.Default;

    /// <summary>
    /// La valeur que l'hote ecrira pour ce joueur : un choix distinct deja pris par une place d'avant passe a la suivante
    /// libre (le meme calcul que <see cref="MultiplayerDepartPret.Ecritures"/>), le panneau montre donc le vrai soldat.
    /// </summary>
    private int ValeurJouee(MultiplayerJoueur joueur, MultiplayerGame jeu, MultiplayerChoice premier)
    {
        if (!premier.Distinct || joueur.Seat is not { } place || RoomDuJeu() is not { } salle)
        {
            return ValeurVoulue(joueur, jeu, premier);
        }

        var retenues = premier.Departager(salle.Players
            .Where(j => j.Seat is not null)
            .GroupBy(j => j.Seat!.Value)
            .Select(g => (g.Key, ValeurVoulue(g.First(), jeu, premier))));
        return retenues.TryGetValue(place, out var valeur) ? valeur : ValeurVoulue(joueur, jeu, premier);
    }

    private async Task ChangerDePersonnageAsync(MultiplayerRoom salle, MultiplayerGame jeu, int pas)
    {
        // Le choix distinct (Metal Slug 3) saute ce que les autres joueurs ont deja pris, comme le jeu.
        var premier = jeu.Choices![0];
        var prises = salle.Players
            .Where(joueur => !joueur.You)
            .Select(joueur => joueur.Choices is not null && joueur.Choices.TryGetValue(premier.Key, out var v) ? v : premier.Default)
            .ToHashSet();
        // En manette d'equipe : ce que ses coequipiers ont pris, tous leurs choix.
        if (jeu.TeamRelay is { } equipe)
        {
            var monCamp = salle.Players.FirstOrDefault(joueur => joueur.You)?.Seat is { } maPlace ? equipe.CampDe(maPlace) : null;
            prises = salle.Players.Where(joueur => !joueur.You && joueur.Seat is { } place && monCamp?.Seats.Contains(place) == true)
                .SelectMany(joueur => EquipeDe(joueur, jeu, premier)).ToHashSet();
        }

        // Le nom change tout de suite a l'ecran ; la gameroom le recoit dans la foulee.
        var envoi = _session.ChangerDeChoixAsync(salle.Room, jeu, pas, prises: prises, rang: RangDuChoix(jeu), nombre: MesChoixDansLaSalle(jeu));
        Rafraichir();
        var refus = await envoi.ConfigureAwait(false);
        if (refus is not null)
        {
            _journal?.LogInformation("MULTIPLAYER : choix de personnage refuse ({Raison})", refus);
        }

        Rafraichir();
    }

    /// <summary>
    /// Les statistiques d'une place au resultat (ecran 10) : les trois du profil du jeu (Execution, Efficacite, Maitrise),
    /// celles de la plateforme (l'hote) d'abord, sinon celles vues ici ; a defaut, les quatre compteurs d'avant les profils.
    /// </summary>
    private IReadOnlyList<LeaderboardOverlayService.StatDuJoueur>? StatsDe(MultiplayerRoom? room, int? place, Func<string, string> T)
    {
        if (place is not null && MesuresDe(room, place.Value, T) is { } mesures)
        {
            return mesures;
        }

        if (place is null || StatsDeLaRencontre(room) is not { } stats
            || !stats.TryGetValue(place.Value.ToString(CultureInfo.InvariantCulture), out var s))
        {
            return null;
        }

        string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        return
        [
            new(T("multiplayer.stat.hits"), N(s.Hits)), new(T("multiplayer.stat.kos"), N(s.Kos)),
            new(T("multiplayer.stat.perfects"), N(s.Perfects)), new(T("multiplayer.stat.damage"), N(s.Damage)),
        ];
    }

    /// <summary>
    /// Les trois statistiques du profil pour une place, ou null sans profil ni mesure. Celles du site ne valent que pour le
    /// profil que cette borne connait (meme identifiant) : un autre profil se lirait de travers.
    /// </summary>
    private IReadOnlyList<LeaderboardOverlayService.StatDuJoueur>? MesuresDe(MultiplayerRoom? room, int place, Func<string, string> T)
    {
        var profil = _mesuresVues?.Profil ?? (_jeu?.Game is { } jeu ? MultiplayerStatsProfil.Pour(jeu, out _) : null);
        if (profil is null)
        {
            return null;
        }

        return ValeursDe(room, profil, place)?.Select(v => new LeaderboardOverlayService.StatDuJoueur(
                T("multiplayer.stat.category." + v.Mesure.Category),
                v.Etat == MultiplayerStatsValeur.Indisponible || v.Valeur is null
                    ? T("multiplayer.stat.unmeasured")
                    : v.Valeur.Value.ToString(CultureInfo.InvariantCulture) + " " + T(v.Mesure.Label).ToLowerInvariant()))
            .ToList();
    }

    /// <summary>
    /// Les valeurs du profil pour une place : celles de la plateforme (l'hote) si elles sont du meme profil, sinon celles vues
    /// ici ; null sans mesure. Une valeur que la plateforme n'a pas eue reste non mesuree.
    /// </summary>
    private IReadOnlyList<(MultiplayerStatsMesure Mesure, long? Valeur, string Etat)>? ValeursDe(MultiplayerRoom? room, MultiplayerStatsProfil profil, int place)
    {
        var cle = place.ToString(CultureInfo.InvariantCulture);
        if (room?.Ended?.Metrics is { Seats: { } sieges } envoyees && envoyees.Profile?.Id == profil.Id && sieges.TryGetValue(cle, out var parId))
        {
            return profil.Metrics.Select(m => parId.TryGetValue(m.Id, out var v) && v.State is MultiplayerStatsValeur.Mesuree or MultiplayerStatsValeur.Zero
                    ? (m, v.Value is { } d ? (long?) Math.Round(d) : null, v.State)
                    : (m, (long?) null, MultiplayerStatsValeur.Indisponible))
                .ToList();
        }

        if (_mesuresVues is { } vues && vues.Compteurs.ContainsKey(place))
        {
            return vues.MesuresDe(place).Select(v => (v.Mesure, v.Valeur, v.Etat)).ToList();
        }

        return null;
    }

    /// <summary>NIVEAU NELFEPLAY : le nom du personnage de ce joueur (le premier choix du catalogue), ou rien.</summary>
    private string PersonnageDe(MultiplayerJoueur joueur)
    {
        if (_jeu is not { ChoixOuverts: true, Game: { Choices: { } choix } jeu })
        {
            return string.Empty;
        }

        var premier = choix[0];
        // Plusieurs choix par place : l'equipe, dans l'ordre des choix.
        if (premier.Picks > 1)
        {
            return string.Join(" / ", EquipeDe(joueur, jeu, premier).Select(premier.NomDe));
        }

        // Le sien d'abord : ▲▼ le change ici avant que la gameroom le renvoie.
        return premier.NomDe(ValeurJouee(joueur, jeu, premier));
    }

    private LeaderboardOverlayService.JoueurMultiplayer Ami(MultiplayerAmi ami, Func<string, string> T)
        => new(ami.Pseudo.Length > 0 ? ami.Pseudo : ami.Handle, ami.Country, CouleurDe(ami.Handle), false, false,
            true, null, T("multiplayer.friend." + ami.State));

    private IReadOnlyList<LeaderboardOverlayService.Aide> AidesDuPanneau(Func<string, string> T)
    {
        if (_modele.Etat != MultiplayerPanelModel.Foyer.Panneau)
        {
            // Panneau affiche SANS la main (ouverture) : plus de B maintenu ici (04/12), tout quitter est a R dans le panneau.
            return [new("dpad_left", T("multiplayer.help.open")), new(_glypheAnnuler, T("multiplayer.help.close"))];
        }

        var aides = new List<LeaderboardOverlayService.Aide> { new("dpad_leftright", T("multiplayer.help.tab")) };
        if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.InviteFriends && Invitables().Count > 0)
        {
            aides.Add(new("dpad_updown", T("multiplayer.help.choose")));
            aides.Add(new(_glypheValider, T("multiplayer.help.invite")));
        }
        else if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.Heroes)
        {
            if (_modele.Ligne >= -1 && Havre is { EnCours: true, Presents.Count: > 0 })
            {
                aides.Add(new("dpad_updown", T("multiplayer.help.choose")));
                aides.Add(new(_glypheValider, Texte("haven.help.invite", "invite")));
            }
            else if (Havre is not { EnCours: true } && _heros is { Liste.Count: > 0 })
            {
                aides.Add(new("dpad_updown", T("multiplayer.help.choose")));
                aides.Add(new(_glypheValider, Texte("heroes.help.enter", "enter the haven")));
            }
        }
        else if (_modele.ListeDAventures && _modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForPlayers)
        {
            var nInvitations = _jeu is null ? 0 : InvitationsDAventureDuJeu(_jeu.Game.Id).Count;
            if (_aventures is { Contenu.Lignes.Count: > 0 } || nInvitations > 0)
            {
                aides.Add(new("dpad_updown", T("multiplayer.help.choose")));
                if (_modele.Ligne >= 0 && _modele.Ligne < nInvitations)
                {
                    // Une ligne d'invitation : A la rejoint, X la refuse (seul endroit ou l'on refuse).
                    aides.Add(new(_glypheValider, Texte("adventure.help.join", "join")));
                    aides.Add(new("x", Texte("adventure.help.decline", "DECLINE")));
                }
                else
                {
                    aides.Add(new(_glypheValider, Texte("adventure.help.select", "open")));
                    if (_aventures is { Contenu.Lignes.Count: > 0 })
                    {
                        aides.Add(new("x", Texte("adventure.duplicate", "DUPLICATE")));
                    }
                }
            }

        }
        else if (_modele.OngletCourant is MultiplayerPanelModel.Onglet.WaitingForPlayers or MultiplayerPanelModel.Onglet.WaitingForFriends
                 && _jeu is { ChoixOuverts: true })
        {
            aides.Add(new("dpad_updown", T("multiplayer.help.character")));
            if (_jeu.Game.Choices is [{ Picks: > 1 }, ..] && MesChoixDansLaSalle(_jeu.Game) > 1)
            {
                aides.Add(new(_glypheValider, Texte("multiplayer.help.next_pick", "next")));
            }
        }

        // ADVENTURE (04/12) : A maintenu PART, sur l'onglet du milieu (la grille).
        if (_modele.Etat == MultiplayerPanelModel.Foyer.Panneau && AfficheLaTouchePourPartir(_modele.ListeDAventures, _modele.OngletCourant))
        {
            aides.Add(new(_glypheValider, Texte("adventure.help.start", "hold: start")));
        }

        // X, chez l'ouvreur de la gameroom d'amis : le nombre de joueurs attendus (28/10).
        if (_modele.OngletCourant == MultiplayerPanelModel.Onglet.WaitingForFriends
            && RoomDuJeu() is { EntreAmis: true, Owner: true, GameMax: > 2, State: "waiting" or "countdown" })
        {
            aides.Add(new(_glypheX, Texte("multiplayer.help.players", "players")));
        }

        // L : le mode de la salle, pour un jeu de niveau NelfePlay (02/12). Le libelle dit ce que L va faire.
        if (_modele.OngletCourant is MultiplayerPanelModel.Onglet.WaitingForPlayers or MultiplayerPanelModel.Onglet.WaitingForFriends
            && _jeuOuvert is { } pourLeMode && _session.ProposeLesDeuxModes(pourLeMode)
            && RoomDuJeu() is not { State: not ("waiting" or "countdown") })
        {
            var enClassic = RoomDuJeu() is { } sa ? sa.EstClassic : _session.ModeVoulu(pourLeMode.Game.Id) == MultiplayerModes.Classic;
            aides.Add(new(_glypheL, Texte(enClassic ? "multiplayer.help.mode_nelfeplay" : "multiplayer.help.mode_classic", enClassic ? "NelfePlay mode" : "classic mode")));
        }

        // INVITATION MULTIPLAYER (04/12) : A maintenu la rejoint, X la refuse (quand X n'a pas deja un autre sens).
        if (_jeu is { } avecInvitation && !EnAventure(avecInvitation)
            && InvitationsCiblees.PourLePanneau(LesInvitations(), avecInvitation.Game.Id, GenreDInvitation.Multiplayer).Count > 0)
        {
            aides.Add(new(_glypheValider, Texte("multiplayer.help.join_invitation", "hold: join")));
            if (XEstLibrePourRefuser())
            {
                aides.Add(new(_glypheX, Texte("adventure.help.decline", "DECLINE")));
            }
        }

        // UN SEUL B FERME (04/12) : B ferme le panneau et rend la main, B maintenu quitte la salle du jeu, R maintenu quitte toute la selection.
        aides.Add(new(_glypheAnnuler, T("multiplayer.help.close")));
        aides.Add(new(_glypheAnnuler, T("multiplayer.help.leave")));
        if (SelectionDuPanneau(_session.Etat.Rooms, _jeu is { } affiche && EnAventure(affiche)).Any())
        {
            aides.Add(new(_glypheR, Texte("multiplayer.help.leave_all", "hold: leave all")));
        }

        return aides;
    }

    /// <summary>La latence vers le relais, en quatre barres.</summary>
    internal static int? Barres(int? rttMs) => rttMs switch
    {
        null or <= 0 => null,
        < 40 => 4,
        < 80 => 3,
        < 140 => 2,
        _ => 1,
    };

    internal static string CouleurDe(string poignee)
    {
        var somme = 0;
        foreach (var caractere in poignee)
        {
            somme = unchecked(somme * 31 + caractere);
        }

        return Couleurs[(int)((uint)somme % (uint)Couleurs.Length)];
    }

    /// <summary>
    /// LA VERSION DU FILM (decision du user du 08/11) : les cartes de la version YouTube d'une rencontre sont en anglais et
    /// vues du vainqueur (« VICTORY! » pour le gagnant), quel que soit l'hote ; le direct garde l'ecran de l'hote. Le temps
    /// d'une composition, sur ce fil seulement.
    /// </summary>
    [ThreadStatic] private static string? _langueImposee;
    [ThreadStatic] private static bool _vuDuVainqueur;

    /// <summary>Compose sur ce fil en anglais, et vu du vainqueur si demande ; l'etat d'avant revient ensuite.</summary>
    internal static TR PourLeFilm<TR>(Func<TR> composer, bool vuDuVainqueur)
    {
        var (langue, vu) = (_langueImposee, _vuDuVainqueur);
        _langueImposee = "en";
        _vuDuVainqueur = vuDuVainqueur;
        try
        {
            return composer();
        }
        finally
        {
            (_langueImposee, _vuDuVainqueur) = (langue, vu);
        }
    }

    /// <summary>L'ecran de fin de la rencontre, version du film : en anglais, vu du vainqueur.</summary>
    internal LeaderboardOverlayService.ContenuMultiplayer ComposerLaFinDuFilm() => PourLeFilm(Composer, vuDuVainqueur: true);

    private string Langue()
    {
        if (_langueImposee is { Length: > 0 } imposee)
        {
            return imposee;
        }

        if (_langue.Length > 0)
        {
            return _langue;
        }

        try
        {
            _langue = _reglages.GetScrapingSettings().Language;
        }
        catch (Exception)
        {
            _langue = "en";
        }

        return _langue;
    }

    // ── le vocal Discord (lot B, 12/11) ────────────────────────────────────────────────────────────

    private RetroBat.Api.VocalRoom.VocalRoomCoordinator? _vocal;

    /// <summary>La raison de la prochaine fermeture du resultat (<c>cancel</c>, <c>lost</c>) ; <c>ok</c> par defaut.</summary>
    private string? _raisonDeFermeture;

    /// <summary>Le vocal a-t-il deja su la fin de ce resultat ? (une fois par ecran de fin)</summary>
    private bool _vocalPrevenu;

    private DateTime? _yDepuis;

    /// <summary>
    /// LE VOCAL DISCORD DES PARTIES (CDC NelfeVoice §9.2, §10) : l'ecran de fin le tient, la touche Y le regle, la pastille
    /// en haut a droite le montre (fenetre en direct seulement). Pose au demarrage (Program.cs).
    /// </summary>
    public RetroBat.Api.VocalRoom.VocalRoomCoordinator? Vocal
    {
        get => _vocal;
        set
        {
            _vocal = value;
            if (value is null)
            {
                _overlay.VocalEnDirect = null;
                return;
            }

            _overlay.VocalEnDirect = () => VoixADessiner(value.Affichage);
            value.AffichageChange += _overlay.RedessinerLeVocal;
        }
    }

    /// <summary>L'ecran de fin se ferme : le vocal le dit au site (stats closed), une fois.</summary>
    private void FinDuResultatPourLeVocal(string raison)
    {
        string room;
        lock (_verrou)
        {
            if (_mode != Mode.Resultat || _vocalPrevenu)
            {
                return;
            }

            _vocalPrevenu = true;
            room = _roomDuResultat;
        }

        if (room.Length > 0 && Vocal is { } vocal)
        {
            _ = vocal.EcranDeFinFermeAsync(room, raison);
        }
    }

    /// <summary>
    /// LA TOUCHE Y (vocal) : courte, rejoindre le vocal propose ou couper/rouvrir le micro ; maintenue, couper/rendre le son
    /// du vocal (casque). Sans session vocale, rien.
    /// </summary>
    public void GesteVocal(bool appuye)
    {
        if (Vocal is not { } vocal)
        {
            return;
        }

        bool maintenu;
        lock (_verrou)
        {
            if (appuye)
            {
                _yDepuis = DateTime.UtcNow;
                return;
            }

            maintenu = Maintenu(_yDepuis);
            _yDepuis = null;
        }

        _ = vocal.GesteAsync(maintenu);
    }

    /// <summary>Le texte et la teinte de la pastille du vocal, dans la langue de la borne (anglais par defaut).</summary>
    private LeaderboardOverlayService.VoixADessiner? VoixADessiner(RetroBat.Api.VocalRoom.VoixAffichee? voix)
    {
        if (voix is null)
        {
            return null;
        }

        var reglages = (voix.MicroCoupe ? "  ·  " + Texte("multiplayer.voice.mic_off", "MIC OFF") : string.Empty)
            + (voix.CasqueCoupe ? "  ·  " + Texte("multiplayer.voice.sound_off", "SOUND OFF") : string.Empty);
        var aideReglages = Texte("multiplayer.voice.help_controls", "Y: MIC  ·  HOLD Y: SOUND");
        return voix.Etat switch
        {
            RetroBat.Api.VocalRoom.EtatDeLaVoix.Propose => new(Texte("multiplayer.voice.offer", "VOICE CHAT AVAILABLE"), "A98BFF",
                Texte("multiplayer.voice.help_join", "Y: JOIN VOICE CHAT")),
            RetroBat.Api.VocalRoom.EtatDeLaVoix.Connexion => new(Texte("multiplayer.voice.connecting", "VOICE: CONNECTING…") + reglages, "FFD37A", string.Empty),
            RetroBat.Api.VocalRoom.EtatDeLaVoix.Pret => new(Texte("multiplayer.voice.ready", "VOICE: READY") + reglages, "FFD37A", aideReglages),
            RetroBat.Api.VocalRoom.EtatDeLaVoix.Connecte => new(Texte("multiplayer.voice.connected", "VOICE: CONNECTED")
                + (voix.Participants > 0 ? " · " + voix.Participants.ToString(CultureInfo.InvariantCulture) : string.Empty) + reglages, "78E5A3", aideReglages),
            _ => new(Texte("multiplayer.voice.unavailable", "VOICE UNAVAILABLE"), "B8C7D9", string.Empty),
        };
    }

    /// <summary>Un texte de l'interface dans la langue d'ES, ou `parDefaut` si le dictionnaire ne l'a pas encore.</summary>
    public string Texte(string cle, string parDefaut)
    {
        var texte = _textes.Text(cle, Langue());
        return texte.Length > 0 && texte != cle ? texte : parDefaut;
    }
}

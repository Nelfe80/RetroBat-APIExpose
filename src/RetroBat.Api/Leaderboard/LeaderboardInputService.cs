using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Events;
using System.Diagnostics;
using System.Runtime.InteropServices;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Models;
using RetroBat.Domain.Services;

namespace RetroBat.Api.Leaderboard;

/// <summary>
/// Ce qui ouvre le panneau de classement et le pilote : les boutons de la borne.
///
/// L'appui LONG sur « valider » ouvre le menu de jeu d'EmulationStation ; on l'observe en
/// meme temps que lui, et on affiche notre panneau a cote. ES ne sait rien de nous, et nous ne
/// lui prenons rien : le canal panel lit la manette en direct, sans dependre du focus.
///
/// LES BOUTONS SE DESIGNENT PAR LEUR SLOT, jamais par une lettre. Le slot vient de la
/// cartographie mesuree par le wizard LedManagerSetup sur CETTE borne, et c'est aussi celui
/// qu'eclairent les LED : sur la borne de reference, le bouton « valider » remonte sous
/// l'identite `b` et le slot 1. Coder « A » en dur donnerait un panneau qui s'ouvre sur le
/// mauvais bouton d'une borne a l'autre.
///
/// Le panneau ne s'ouvre QUE dans le menu (`state == browsing`), jamais en jeu ni pendant une
/// lecture de replay : devant un score en cours, rien ne doit passer devant l'ecran.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class LeaderboardInputService : IHostedService, IDisposable
{
    /// <summary>Les slots de la cartographie de la borne, pas des lettres de manette.</summary>
    private const int SlotValider = 1;
    private const int SlotAnnuler = 2;
    private const int SlotAgir = 3;
    private const int SlotPageHaut = 5;
    private const int SlotPageBas = 6;

    private readonly IEventBus _bus;
    private readonly ApiContext _context;
    private readonly LeaderboardOverlayService _overlay;
    private readonly LeaderboardClient _client;
    private readonly NelfePlayAgentService _agent;
    private readonly NelfePlayScoringSessionService _session;
    private readonly Replay.Playback.ReplayPlaybackService _playback;
    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly InterfaceTextService _textes;
    private readonly EmulationStationSettingsService _reglages;
    private readonly NelfePlayDeviceStore _machine;
    private readonly IHttpClientFactory _httpFactory;
    private readonly Replay.Sharing.ReplayViewerSession _viewer;
    private readonly LeaderboardSocialClient _social;
    private readonly RetroBat.Api.Netplay.NetplayGuestService _invite;
    private readonly RetroBat.Api.Netplay.NetplayHostService _hote;
    private readonly Deck.DeckLaunchService? _deck;
    private readonly Multiplayer.SonDEmulationStation? _sonDEs;
    private readonly Speedrun.IPrioritesDuJeu? _priorites;
    private readonly ChallengeHudService _defi;
    private readonly Replay.Storage.ReplayStore _replays;
    private readonly LeaderboardRankHistory _historique;
    /// <summary>Les rangs de la consultation PRECEDENTE : fixes pendant toute l'ouverture du panneau.</summary>
    private IReadOnlyDictionary<string, int> _rangsPrecedents = new Dictionary<string, int>();
    private IReadOnlySet<long> _replaysEnPreparation = new HashSet<long>();
    private readonly EsControllerService _es;
    private bool _seanceArmeeParLeDefi;
    private bool _directAnnonceParLeDefi;
    private readonly IEmulationStationNotificationService _notifications;
    private readonly RetroBat.Providers.RetroArchWrapper.RetroArchWrapperProvider _wrapper;
    private string _replayLance = "";
    private readonly ILogger<LeaderboardInputService> _logger;

    private readonly LeaderboardPanelModel _modele = new();
    private readonly object _gate = new();
    private IDisposable? _abonnement;
    private CancellationTokenSource? _arret;
    private DateTime? _validerDepuis;
    private DateTime? _appuiDebut;

    /// <summary>La duree d'appui qui ouvre le menu de jeu d'ES (HOLD_TIME, MultiStateInput.cpp).</summary>
    private const int DureeDuMenuEs = 1000;

    /// <summary>Le menu de jeu d'ES est-il ouvert a cote du panneau ?</summary>
    private bool _menuEsOuvert;
    private bool _menuEsConnu;
    private System.Diagnostics.Stopwatch? _depuisLAppui;
    private IReadOnlyList<LeaderboardClient.Ligne> _monde = Array.Empty<LeaderboardClient.Ligne>();

    /// <summary>Les ecrans de depart et de bilan du World Scoring (P-D7) ; null : comme avant.</summary>
    private readonly WorldScoringEcransService? _ecransWs;
    private string _etatDuMonde = LeaderboardClient.EtatAucunScore;

    /// <summary>La regle des onglets ordinaires (« 1cc », sinon la premiere ouverte) ; vide : toutes.</summary>
    private string _reglePrincipale = "";

    /// <summary>Les parties de cette borne (passeports gardes), pour MES RECORDS.</summary>
    private readonly LocalPlaysIndex _partiesLocales = new();

    /// <summary>Les lignes de MES RECORDS : les parties du joueur courant sur ce jeu, la meilleure en haut.</summary>
    private IReadOnlyList<LeaderboardClient.Ligne> _mesParties = Array.Empty<LeaderboardClient.Ligne>();

    /// <summary>Les onglets des AUTRES regles du jeu (1CC MULTI, 1LC, les modes) et la regle de chacun.</summary>
    private IReadOnlyList<(LeaderboardPanelModel.Vue Vue, string Regle)> _ongletsDeRegle = Array.Empty<(LeaderboardPanelModel.Vue, string)>();

    /// <summary>Le classement mondial de chacune de ces regles, et les rangs de la consultation d'avant.</summary>
    private Dictionary<LeaderboardPanelModel.Vue, (IReadOnlyList<LeaderboardClient.Ligne> Lignes, string Etat)> _autresMondes = new();
    private Dictionary<LeaderboardPanelModel.Vue, IReadOnlyDictionary<string, int>> _rangsDesAutres = new();
    private string _jeuAffiche = "";
    private string _romDuPanneau = "";
    private string _systemeAffiche = "";

    /// <summary>Quand un panneau s'est ouvert : un systeme choisi dans la foulee de l'ouverture ne le ferme pas.</summary>
    private DateTime _ouvertureUtc = DateTime.MinValue;
    private static readonly TimeSpan MargeDOuverture = TimeSpan.FromSeconds(2);

    /// <summary>
    /// L'ENTREE AUTOMATIQUE (idee du user, 2026-10-26, borne de falken) : 1 s apres l'appui long, l'API joue elle-meme le
    /// « gauche » qui entre dans le panneau. Sur certaines machines (portable AMD), un panneau ne se voit que quand il est
    /// la fenetre active : il restait invisible tant qu'ES gardait la main, et paraissait au premier « gauche ». Rien si le
    /// joueur a deja bouge le DPAD (il navigue chez ES ou chez nous) ou si le panneau s'est ferme.
    /// </summary>
    private static readonly TimeSpan EntreeAutomatique = TimeSpan.FromSeconds(1);
    private DateTime? _entrerA;
    private DateTime _dernierGesteDpad = DateTime.MinValue;
    private string _romGroup = "";
    private string _maVille = "";
    private string _monPays = "";

    /// <summary>
    /// MA VILLE et MON PAYS ne s'affichent pas pour le moment (decision user 2026-10-03). Tout
    /// reste en place (PoserLesLieux, filtres) : les remettre, c'est passer ce reglage a vrai.
    /// </summary>
    private static readonly bool LieuxAffiches = false;
    private string _maSalle = "";

    public LeaderboardInputService(
        IEventBus bus,
        ApiContext context,
        LeaderboardOverlayService overlay,
        LeaderboardClient client,
        NelfePlayAgentService agent,
        NelfePlayScoringSessionService session,
        Replay.Playback.ReplayPlaybackService playback,
        IOptionsMonitor<ApiExposeOptions> options,
        InterfaceTextService textes,
        EmulationStationSettingsService reglages,
        NelfePlayDeviceStore machine,
        IHttpClientFactory httpFactory,
        Replay.Sharing.ReplayViewerSession viewer,
        LeaderboardSocialClient social,
        RetroBat.Api.Netplay.NetplayGuestService invite,
        RetroBat.Api.Netplay.NetplayHostService hote,
        ChallengeHudService defi,
        Replay.Storage.ReplayStore replays,
        LeaderboardRankHistory historique,
        EsControllerService es,
        IEmulationStationNotificationService notifications,
        RetroBat.Providers.RetroArchWrapper.RetroArchWrapperProvider wrapper,
        ILogger<LeaderboardInputService> logger,
        Infrastructure.NelfePlayScoringCollectionSyncService? collection = null,
        Infrastructure.PartieNelfePlayService? partie = null,
        Multiplayer.MultiplayerPanelService? multiplayer = null,
        Speedrun.DefisPanelService? defis = null,
        Deck.DeckLaunchService? deck = null,
        Multiplayer.SonDEmulationStation? sonDEs = null,
        Speedrun.IPrioritesDuJeu? priorites = null,
        WorldScoringEcransService? ecransWs = null,
        Infrastructure.SuiviDuSite? suivi = null,
        Infrastructure.ControleBiosFbneo? biosFbneo = null)
    {
        _biosFbneo = biosFbneo;
        _suivi = suivi;
        _ecransWs = ecransWs;
        _priorites = priorites;
        _deck = deck;
        _sonDEs = sonDEs;
        _collection = collection;
        _partie = partie;
        _multiplayer = multiplayer;
        _panneauDesDefis = defis;
        _wrapper = wrapper;
        _social = social;
        _invite = invite;
        _hote = hote;
        _defi = defi;
        _replays = replays;
        _historique = historique;
        _es = es;
        _notifications = notifications;
        _textes = textes;
        _reglages = reglages;
        _machine = machine;
        _httpFactory = httpFactory;
        _viewer = viewer;
        _bus = bus;
        _context = context;
        _overlay = overlay;
        _client = client;
        _agent = agent;
        _session = session;
        _playback = playback;
        _options = options;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.CurrentValue.Leaderboard.Enabled) return Task.CompletedTask;
        _overlay.NativeInput += EntreeNative;
        _overlay.NativeDismissed += FermerLeModeleNatif;
        _overlay.NativeFocus += FoyerNatif;
        _overlay.ClassicFocusRestored += FoyerDuRepli;
        _abonnement = _bus.Subscribe<EventEnvelope>(SurEvenement);
        _arret = new CancellationTokenSource();
        _ = Task.Run(() => ChienDeGardeAsync(_arret.Token), CancellationToken.None);
        // Les directs suivis joints au releve de l'agent (point 5 du 14/11) passent par la meme annonce que le guet.
        _suivi?.Traiter(Infrastructure.SuiviDuSite.DirectsSuivis,
            (liste, ct) => AnnoncerLesDirectsSuivisAsync(LeaderboardSocialClient.LireDirects(liste), ct));
        _ = Task.Run(() => GuetterLesDirectsSuivisAsync(_arret.Token), CancellationToken.None);
        // Les parties et les replays se lisent ici une fois : la premiere ouverture du panneau ne l'attend pas. Elle
        // bloquait le chien de garde, et un appui long tombe pendant cette lecture se perdait (30/10/2026).
        _ = Task.Run(() =>
        {
            _partiesLocales.Toutes();
            _replays.ListerSansRelire();
        }, CancellationToken.None);
        _logger.LogInformation("Classement : panneau arme (appui long sur le slot {Slot}).", SlotValider);
        // A ET B INVERSES DANS ES (2026-10-17) : le « valider » d'ES change de bouton, pas le notre. Dit au demarrage, pour
        // qu'un « le panneau ne s'ouvre pas » s'explique a la lecture du journal.
        try
        {
            if (new RetroBat.Domain.Services.EsSettingsStore().ReadAllSettings().TryGetValue("InvertButtons", out var inverse)
                && string.Equals(inverse, "true", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation("Classement : ES a les boutons A et B inverses (InvertButtons) ; le panneau s'ouvre toujours par le slot {Slot}.", SlotValider);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : reglage InvertButtons d'ES illisible.");
        }

        // Les pictogrammes se preparent maintenant, pas a la premiere ouverture : le joueur ne
        // doit jamais attendre qu'ImageMagick travaille pour voir son classement.
        _ = Task.Run(() =>
        {
            try
            {
                var style = EsMenuStyle.Lire(_logger);
                _style = style;
                _overlay.Prechauffer(style);
                PrechaufferLesSystemes();
                PreparerLaCle();
                // Le dictionnaire d'interface (16 langues) se charge maintenant, pas au moment
                // ou le joueur attend son classement.
                _textes.Text("leaderboard.tab.world", Langue());
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Classement : prechauffage impossible."); }
        });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _overlay.NativeInput -= EntreeNative;
        _overlay.NativeDismissed -= FermerLeModeleNatif;
        _overlay.NativeFocus -= FoyerNatif;
        _overlay.ClassicFocusRestored -= FoyerDuRepli;
        _arret?.Cancel();
        _abonnement?.Dispose();
        _overlay.Fermer();
        return Task.CompletedTask;
    }

    // ── Les entrees ──────────────────────────────────────────────────────────

    private void SurEvenement(EventEnvelope e)
    {
        try
        {
            // L'ECRAN DE DEPART DU PLAYERDECK EST LA (09/11) : il couvre l'ecran, aux couleurs du jeu, jusqu'a l'image du jeu.
            // La boite « Lancement de la partie » doublerait l'ecran : elle s'efface dessous.
            if (string.Equals(e.Type, "deck.card", StringComparison.Ordinal))
            {
                if (Deck.DeckStateService.Texte(e.Payload, "Kind") == "start" && Deck.DeckStateService.Texte(e.Payload, "State") == "shown"
                    && _overlay.EnAttente)
                {
                    _modele.Fermer();
                    _overlay.FermerPourLeJeu();
                    _logger.LogInformation("Classement : l'ecran de depart du Deck est la, la boite d'attente s'efface.");
                }
                return;
            }

            // Un jeu demarre : le panneau n'a plus rien a faire la, et rien ne doit passer
            // devant l'ecran de jeu.
            // SECURITE : si la selection change sous nos pieds (le joueur est ressorti dans la
            // liste, a change de systeme), le panneau ne parle plus du jeu affiche. On ferme.
            if (string.Equals(e.Type, "ui.game.selected", StringComparison.Ordinal))
            {
                // La cle du prochain classement se prepare tout de suite : a l'ouverture, il
                // sera trop tard pour faire attendre le joueur.
                PreparerLaCle();
            }
            // LE CARROUSEL DES SYSTEMES (retour du user du 22/10 : « le panneau restait ouvert meme quand on navigue dans
            // ES »). Revenir au carrousel, ou y tourner, n'emet qu'un systeme choisi, jamais un jeu choisi : le panneau
            // parlait d'un jeu qui n'etait plus a l'ecran (vu dans le journal : ouvert a 09:33:49, toujours la a 09:37
            // apres un aller-retour au carrousel). Il se ferme. Pas la presentation d'un lancement ni un resultat, ni la
            // boite d'attente d'un lancement : ES emet aussi ce signal au retour d'une partie.
            if (string.Equals(e.Type, "ui.system.selected", StringComparison.Ordinal)
                && DateTime.UtcNow - _ouvertureUtc > MargeDOuverture)
            {
                if (_multiplayer is { PanneauAffiche: true } panneauDesGamerooms)
                {
                    _logger.LogInformation("MULTIPLAYER : retour au carrousel des systemes, le panneau se ferme et la salle est quittee.");
                    panneauDesGamerooms.QuitterLePanneau("carrousel");
                }
                if (_panneauDesDefis is { Ouvert: true } defisAuCarrousel)
                {
                    _logger.LogInformation("Defis : retour au carrousel des systemes, le panneau se ferme.");
                    defisAuCarrousel.Fermer();
                }
                if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme && !_overlay.EnAttente)
                {
                    _logger.LogInformation("Classement : retour au carrousel des systemes, le panneau se ferme.");
                    Fermer();
                }
                return;
            }
            if (string.Equals(e.Type, "ui.game.selected", StringComparison.Ordinal)
                && _panneauDesDefis is { Ouvert: true } defisOuvert)
            {
                var (systemeVu, jeuVu) = JeuSelectionne();
                if (jeuVu.Length > 0 && (!string.Equals(jeuVu, _jeuAffiche, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(systemeVu, _systemeAffiche, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation("Defis : la selection a change ({Jeu}), le panneau se ferme.", jeuVu);
                    defisOuvert.Fermer();
                }
                return;
            }
            if (string.Equals(e.Type, "ui.game.selected", StringComparison.Ordinal)
                && _multiplayer is { Ouvert: true } multiplayerOuvert)
            {
                var (systemeVu, jeuVu) = JeuSelectionne();
                if (jeuVu.Length > 0 && (!string.Equals(jeuVu, _jeuAffiche, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(systemeVu, _systemeAffiche, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation("MULTIPLAYER : la selection a change ({Jeu}), le panneau se ferme et la salle est quittee.", jeuVu);
                    multiplayerOuvert.QuitterLePanneau("autre jeu");
                }
                return;
            }
            if (string.Equals(e.Type, "ui.game.selected", StringComparison.Ordinal)
                && _modele.Etat != LeaderboardPanelModel.Foyer.Ferme)
            {
                var (systemeVu, jeuVu) = JeuSelectionne();
                if (jeuVu.Length > 0 && (!string.Equals(jeuVu, _jeuAffiche, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(systemeVu, _systemeAffiche, StringComparison.OrdinalIgnoreCase)))
                {
                    _logger.LogInformation("Classement : la selection a change ({Jeu}), le panneau se ferme.", jeuVu);
                    Fermer();
                }
                return;
            }
            if (string.Equals(e.Type, "ui.game.ended", StringComparison.Ordinal))
            {
                // Une partie peut avoir change le classement : on ne ressert pas l'ancien.
                _client.Oublier();
                if (_seanceArmeeParLeDefi)
                {
                    // Desarmer, sinon la partie suivante serait comptee pour le contest.
                    _seanceArmeeParLeDefi = false;
                    _session.Clear();
                    _logger.LogInformation("Classement : fin du defi, seance de contest desarmee.");
                }
                _ = RetirerLeDirectAsync();
                return;
            }
            if (string.Equals(e.Type, "scoring.verdict", StringComparison.Ordinal))
            {
                // LE VERDICT ARRIVE APRES LA FIN DU JEU (15/11) : un panneau ouvert entre la fin de partie et le verdict
                // gardait l'ancien classement jusqu'a 30 s. Un score publie vide le cache et relit le panneau ouvert.
                if (VerdictPublie(e.Payload))
                {
                    _client.Oublier();
                    if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme)
                    {
                        _ = Task.Run(() => ChargerAsync(CancellationToken.None, relecture: true));
                    }
                }
                return;
            }
            if (string.Equals(e.Type, "ui.game.started", StringComparison.Ordinal))
            {
                // L'ECRAN DE LANCEMENT TIENT DEVANT LE JEU (28/10) : c'est lui qui s'effacera, au depart.
                if (_multiplayer is { TientLeLancement: true })
                {
                    return;
                }

                // La preparation d'une epreuve aussi : le lancement annonce le jeu bien avant sa premiere image.
                if (_panneauDesDefis is { TientLaPreparation: true })
                {
                    return;
                }

                // L'ecran de depart du World Scoring (P-D7) : c'est lui qui s'effacera, quand le jeu sera la.
                if (_ecransWs is { TientLeDepart: true })
                {
                    return;
                }

                // L'emulateur prend le premier plan : on s'efface sans le disputer a ES.
                if (_multiplayer is { Ouvert: true } panneauMultiplayer)
                {
                    // Un jeu hors MULTIPLAYER part (le sien passe par l'ecran de lancement, plus haut) : le joueur n'est plus sur le panneau, il quitte la salle.
                    panneauMultiplayer.QuitterLePanneau("lancement d'un autre jeu", pourLeJeu: true);
                }
                _panneauDesDefis?.FermerPourLeJeu();
                _modele.Fermer();
                _overlay.FermerPourLeJeu();
                return;
            }
            // Un replay lance par le panneau ne passe PAS par ES : aucun ui.game.started
            // n'arrive. C'est le lecteur de replay qui rythme : on s'efface quand l'emulateur
            // est a l'ecran, et on rend la main a ES quand la lecture est finie.
            if (string.Equals(e.Type, "replay.started", StringComparison.Ordinal) && _replayLance.Length > 0)
            {
                _ = SEffacerQuandLEmulateurEstLaAsync();
                return;
            }
            if (string.Equals(e.Type, "replay.finished", StringComparison.Ordinal) && _replayLance.Length > 0)
            {
                _replayLance = "";
                _ = RendreEsApresLeReplayAsync();
                return;
            }
            // La lecture n'aura pas lieu : le bandeau du lecteur dit pourquoi, la boite « lancement »
            // n'a plus rien a attendre (elle restait 45 s, sans un mot).
            if (string.Equals(e.Type, "replay.failed", StringComparison.Ordinal) && _replayLance.Length > 0)
            {
                _logger.LogInformation("Classement : la lecture du replay {Replay} n'aura pas lieu, le panneau se ferme.", _replayLance);
                _replayLance = "";
                Fermer();
                return;
            }

            var appuye = string.Equals(e.Type, "panel.input.pressed", StringComparison.Ordinal);
            var relache = string.Equals(e.Type, "panel.input.released", StringComparison.Ordinal);
            if (!appuye && !relache) return;
            var (identite, systeme, slot, roleEs) = LireBouton(e.Payload);
            if (_nativeCabinetButtons.Consume(_overlay.NativeOwnsInput, appuye, LireAppareil(e.Payload), identite)) return;
            // VALIDER ET REVENIR COMME DANS ES (2026-10-18) : le role du bouton dans EmulationStation (son « a », son « b »,
            // inverses s'il le faut) passe avant le slot ; un appareil qu'ES ne connait pas garde les slots 1 et 2. Un
            // joueur a la manette, « a » configure sur le bouton de droite, ne voyait jamais le panneau s'ouvrir.
            var valider = roleEs is not null ? roleEs == "valider" : slot == SlotValider;
            var annuler = roleEs is not null ? roleEs == "retour" : slot == SlotAnnuler;

            // Un ecran du World Scoring (depart, bilan) : Valider et Retour sont a lui.
            if (_ecransWs is { EnPage: true } ecranWs)
            {
                if (valider) ecranWs.ValiderSurLaPage(appuye);
                else if (annuler) ecranWs.AnnulerSurLaPage(appuye);
                return;
            }

            // Une page d'epreuve (preparation, bilan) : Valider et Retour sont a elle.
            if (_panneauDesDefis is { EnPage: true } page)
            {
                if (valider) page.ValiderSurLaPage(appuye);
                else if (annuler) page.AnnulerSurLaPage(appuye);
                return;
            }

            // Le panneau des defis ouvert : ses gestes, et rien pour le classement.
            if (_panneauDesDefis is { Ouvert: true } defis)
            {
                if (string.Equals(systeme, "DPAD", StringComparison.OrdinalIgnoreCase))
                {
                    if (appuye)
                    {
                        _dernierGesteDpad = DateTime.UtcNow;
                        defis.Direction(identite);
                    }
                }
                else if (valider)
                {
                    defis.Valider(appuye);
                }
                else if (annuler)
                {
                    defis.Annuler(appuye);
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("y"))
                {
                    defis.Defier();
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("x"))
                {
                    defis.X();
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("l"))
                {
                    defis.GroupePrecedent();
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("r"))
                {
                    defis.GroupeSuivant();
                }
                return;
            }

            // MULTIPLAYER ouvert : ses gestes, et rien pour le classement (pas d'appui long non plus).
            if (_multiplayer is { Ouvert: true } panneau)
            {
                if (string.Equals(systeme, "DPAD", StringComparison.OrdinalIgnoreCase))
                {
                    if (appuye)
                    {
                        _dernierGesteDpad = DateTime.UtcNow;
                        panneau.Direction(identite);
                    }
                }
                else if (valider)
                {
                    panneau.Valider(appuye);
                }
                else if (annuler)
                {
                    if (relache && panneau.PanneauAffiche)
                    {
                        // B pendant qu'ES a la main (04/12, Kirby 10:39:42 : ES est revenu au carrousel) : ES recoit AUSSI ce B. Il referme son menu de
                        // jeu s'il est ouvert (appui de 1000 ms ou plus) ; sinon (panneau ouvert a 600 ms, bouton relache avant) il remonte au carrousel.
                        _logger.LogInformation("MULTIPLAYER : B recu pendant qu'ES a la main, menu de jeu d'ES {Menu}",
                            _menuEsConnu ? (_menuEsOuvert ? "ouvert (appui >= 1000 ms)" : "NON ouvert (appui < 1000 ms) : ES remontera au carrousel") : "inconnu");
                    }

                    panneau.Annuler(appuye);
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("x"))
                {
                    // FOR FRIENDS : X regle le nombre de joueurs attendus (28/10) ; sur une ligne de la LISTE d'aventures, X la DUPLIQUE (v2.2).
                    panneau.Joueurs();
                }
                else if (appuye && slot is not null && slot == SlotDeLIdentite("l"))
                {
                    // LE MODE DE LA SALLE (02/12) : L passe NELFEPLAY a CLASSIC, pour un jeu de niveau NelfePlay.
                    panneau.ChangerLeMode();
                }
                else if (slot is not null && slot == SlotDeLIdentite("y"))
                {
                    // LE VOCAL (lot B, 12/11) : Y rejoint le vocal propose ou coupe le micro ; maintenu, coupe le son.
                    panneau.GesteVocal(appuye);
                }
                else if (appuye && !string.IsNullOrEmpty(identite))
                {
                    // Un bouton recu panneau ouvert et attribue a rien (04/12 : « R maintenu jamais recu ») : une ligne par appui, pour savoir
                    // quelle identite, quel slot et quel appareil la manette envoie vraiment.
                    _logger.LogInformation("MULTIPLAYER : bouton recu panneau ouvert, sans effet : identite {Identite}, slot {Slot}, systeme {Systeme}, appareil {Appareil}, role ES {Role}",
                        identite, slot?.ToString() ?? "-", systeme ?? "-", LireAppareil(e.Payload)?.ToString() ?? "-", roleEs ?? "-");
                }
                return;
            }
            if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme)
            {
                _logger.LogDebug("Classement : {Type} identite={Identite} systeme={Systeme} slot={Slot} (etat {Etat})",
                    e.Type, identite ?? "-", systeme ?? "-", slot?.ToString() ?? "-", _modele.Etat);
            }

            // Les directions arrivent par le canal DPAD, sans slot.
            if (string.Equals(systeme, "DPAD", StringComparison.OrdinalIgnoreCase))
            {
                if (appuye)
                {
                    _dernierGesteDpad = DateTime.UtcNow;
                    Direction(identite);
                }
                return;
            }
            // 04/12 : B ne refuse PLUS une invitation (ES recoit ce B pour lui : « B recu pendant qu'ES a la main » en a refuse deux). On accepte et on
            // refuse seulement dans le panneau du jeu (MULTIPLAYER : A maintenu, X ; ADVENTURE : A, X sur la ligne de l'invitation).
            if (systeme is null) NoterUnAppuiLongAilleurs(appuye, identite, slot, valider, "appareil " + (LireAppareil(e.Payload)?.ToString() ?? "-") + ", role ES " + (roleEs ?? "aucun : ES ne connait pas cet appareil ou ce bouton"));
            if (slot is null && !valider && !annuler) return;

            if (valider)
            {
                if (appuye)
                {
                    _validerDepuis = DateTime.UtcNow;
                    _appuiDebut = DateTime.UtcNow;
                    return;
                }
                // Le menu de jeu d'ES s'ouvre a HOLD_TIME = 1000 ms d'appui (MultiStateInput) :
                // l'appui qui a ouvert notre panneau l'a-t-il aussi ouvert ? Mesure au relachement,
                // parce que le chien de garde oublie `_validerDepuis` des qu'il ouvre le panneau.
                if (_appuiDebut is { } debut && _modele.Etat != LeaderboardPanelModel.Foyer.Ferme && !_menuEsConnu)
                {
                    _menuEsOuvert = (DateTime.UtcNow - debut).TotalMilliseconds >= DureeDuMenuEs;
                    _menuEsConnu = true;
                }
                _appuiDebut = null;
                // Un appui COURT sur valider, quand nous avons la main, agit sur la ligne :
                // c'est le bouton qui « choisit » partout ailleurs dans ES. L'appui long, lui,
                // ouvre le panneau (chien de garde) et ne doit pas agir en plus au relachement.
                var court = _validerDepuis is { } depuis
                    && (DateTime.UtcNow - depuis).TotalMilliseconds < Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs);
                _validerDepuis = null;
                if (court && _modele.Etat == LeaderboardPanelModel.Foyer.Panneau)
                {
                    Appliquer(_modele.Entree(EntreePanneau.Agir));
                    return;
                }

                // ES A LA MAIN ET LE JOUEUR VALIDE : le panneau s'efface.
                //
                // Dans cet etat, notre fenetre est affichee a cote du menu mais c'est ES qui
                // navigue. Valider y ouvre une fenetre d'ES - les options avancees du jeu, par
                // exemple - et notre panneau, qui est topmost, la recouvre : le joueur se
                // retrouve devant un menu invisible (signale le 2026-09-23). Ce que le joueur
                // vient de demander passe devant ce que nous montrons.
                if (court && _modele.Etat == LeaderboardPanelModel.Foyer.MenuEs)
                {
                    _logger.LogInformation("Classement : validation dans le menu d'ES, le panneau s'efface.");
                    Fermer();
                }
                return;
            }

            if (!appuye) return;
            var entree = annuler ? EntreePanneau.Annuler
                : slot == SlotDeLIdentite("y") ? EntreePanneau.Defier
                : slot == SlotDeLIdentite("x") ? EntreePanneau.Suivre
                : slot switch
                {
                    SlotPageHaut => EntreePanneau.PageHaut,
                    SlotPageBas => EntreePanneau.PageBas,
                    _ => (EntreePanneau?) null,
                };
            if (entree is not null) Appliquer(_modele.Entree(entree.Value));
        }
        catch (Exception ex)
        {
            // Une erreur ici ne doit jamais empecher la borne de repondre a sa manette.
            _logger.LogWarning(ex, "Classement : entree ignoree.");
        }
    }

    /// <summary>
    /// L'APPUI LONG SUR UN AUTRE BOUTON (2026-10-17 : « pas de leaderboard » chez un joueur a la manette, et pas une ligne
    /// dans son journal). Le panneau ne s'ouvre que par le bouton du slot 1 ; un joueur qui en tient un autre (A et B
    /// inverses dans ES, manette sans cartographie de borne) ne voyait rien s'ouvrir, et nous ne le savions pas. On le dit,
    /// une fois par bouton et par demarrage de l'API, quand ES est devant et le panneau ferme.
    /// </summary>
    private void NoterUnAppuiLongAilleurs(bool appuye, string? identite, int? slot, bool valider, string detail)
    {
        if (string.IsNullOrEmpty(identite) || valider || _modele.Etat != LeaderboardPanelModel.Foyer.Ferme)
        {
            _autreAppui = null;
            return;
        }
        if (appuye)
        {
            _autreAppui = (identite, slot, DateTime.UtcNow);
            return;
        }
        if (_autreAppui is not { } a || !string.Equals(a.Identite, identite, StringComparison.OrdinalIgnoreCase)) return;
        _autreAppui = null;
        if ((DateTime.UtcNow - a.Depuis).TotalMilliseconds < Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs)
            || !EsEstDevant() || !_appuisLongsSignales.Add(identite + "|" + detail))
        {
            return;
        }
        _logger.LogInformation(
            "Classement : appui long sur le bouton {Identite} ({Slot}) ; le panneau s'ouvre par un appui long sur le bouton « valider » d'ES (le slot {Valider} si ES ne connait pas la manette) [{Detail}].",
            identite, a.Slot is { } s ? "slot " + s : "sans slot dans la cartographie de la borne", SlotValider, detail);
    }

    private (string Identite, int? Slot, DateTime Depuis)? _autreAppui;

    /// <summary>L'appui long deja dit au journal comme pris par un ecran MULTIPLAYER : un appui, une ligne.</summary>
    private DateTime? _appuiLongMultiplayerSignale;
    private readonly HashSet<string> _appuisLongsSignales = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Le « gauche » de l'entree automatique (voir <see cref="EntreeAutomatique"/>), joue comme un vrai appui.</summary>
    private void EntrerSiLeJoueurNAPasBouge()
    {
        if (_entrerA is not { } quand || DateTime.UtcNow < quand)
        {
            return;
        }
        _entrerA = null;
        if (_dernierGesteDpad >= _ouvertureUtc)
        {
            return;
        }

        if (_panneauDesDefis is { Ouvert: true } defis)
        {
            if (defis.AttendQuOnEntre)
            {
                _logger.LogInformation("Defis : entree automatique dans le panneau (gauche joue par l'API).");
                defis.Direction("left");
            }
            return;
        }
        if (_multiplayer is { Ouvert: true } multiplayer)
        {
            // Verification et geste sous le meme verrou : un gauche du joueur arrive entre les deux ne se double plus (defaut du 04/12).
            if (multiplayer.EntrerAutomatiquement())
            {
                _logger.LogInformation("MULTIPLAYER : entree automatique dans le panneau (gauche joue par l'API).");
            }
            return;
        }
        if (_modele.Etat == LeaderboardPanelModel.Foyer.MenuEs)
        {
            _logger.LogInformation("Classement : entree automatique dans le panneau (gauche joue par l'API).");
            Direction("left");
        }
    }

    private void Direction(string? identite)
    {
        var entree = (identite ?? "").ToLowerInvariant() switch
        {
            "left" => EntreePanneau.Gauche,
            "right" => EntreePanneau.Droite,
            "up" => EntreePanneau.Haut,
            "down" => EntreePanneau.Bas,
            _ => (EntreePanneau?) null,
        };
        if (entree is null) return;
        var avant = _modele.Etat;
        var effet = _modele.Entree(entree.Value);
        _logger.LogDebug("Classement : {Entree} ({Avant} -> {Apres}) = {Effet}", entree, avant, _modele.Etat, effet);
        Appliquer(effet);
    }

    /// <summary>
    /// Le seuil d'ouverture, surveille a part : `pressed` arrive des l'appui, donc on peut ouvrir
    /// PENDANT que le bouton est encore tenu, au moment meme ou ES ouvre son menu. Attendre le
    /// relache ferait apparaitre le panneau apres coup.
    /// </summary>
    private int _toursDeLaVeilleuse;

    private async Task ChienDeGardeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(80, ct).ConfigureAwait(false);

                if (++_toursDeLaVeilleuse >= 12)
                {
                    _toursDeLaVeilleuse = 0;
                    _overlay.PoserLaVeilleuse(LeaderboardOverlayService.VeilleuseVoulue(_options.CurrentValue.Leaderboard.Veilleuse,
                        _context.Ui.State, EmulatorForeground.FenetreDEmulationStation() != IntPtr.Zero, _playback.IsBusy));
                }

                if (_overlay.NativeOwnsInput)
                {
                    _validerDepuis = null;
                    _appuiDebut = null;
                    continue;
                }

                // Le meme pour MULTIPLAYER (29/10, « a la sortie d'un jeu multiplayer, l'appui long ne fonctionne plus ») :
                // tant qu'un de ses ecrans se croit ouvert (le resultat, la presentation d'un lancement), il prend chaque
                // appui, et l'appui long n'ouvre rien. On le dit, avec ce qu'il montre et qui a le premier plan.
                if (_multiplayer is { Ouvert: true, PanneauAffiche: false } ecranMultiplayer
                    && ecranMultiplayer.ValiderTenuDepuis is { } tenuMultiplayer
                    && (DateTime.UtcNow - tenuMultiplayer).TotalMilliseconds >= Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs)
                    && _appuiLongMultiplayerSignale != tenuMultiplayer)
                {
                    _appuiLongMultiplayerSignale = tenuMultiplayer;
                    _logger.LogInformation("Classement : appui long pris par l'ecran MULTIPLAYER ({Ecran}) ; ES devant : {EsDevant}, notre fenetre devant : {Nous}.",
                        ecranMultiplayer.EcranAffiche, EsEstDevant() ? "oui" : "non", _overlay.EstAuPremierPlan() ? "oui" : "non");
                }

                // Un appui long vu alors que le panneau se croit deja ouvert ne s'ouvre pas : on le
                // dit, sinon « rien ne s'affiche » ne laisse aucune trace (2026-09-30).
                if (_validerDepuis is { } tenu
                    && _modele.Etat != LeaderboardPanelModel.Foyer.Ferme
                    && (DateTime.UtcNow - tenu).TotalMilliseconds >= Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs))
                {
                    _validerDepuis = null;
                    _logger.LogInformation("Classement : appui long ignore, le panneau est deja ouvert (etat {Etat}).", _modele.Etat);
                }

                if (_validerDepuis is { } depuis
                    && _modele.Etat == LeaderboardPanelModel.Foyer.Ferme
                    && _multiplayer is not { Ouvert: true }
                    && _panneauDesDefis is not { Ouvert: true }
                    && (DateTime.UtcNow - depuis).TotalMilliseconds >= Math.Max(200, _options.CurrentValue.Leaderboard.LongPressMs))
                {
                    _validerDepuis = null;
                    _depuisLAppui = System.Diagnostics.Stopwatch.StartNew();
                    // 04/12 : l'appui long n'accepte plus une invitation (« on accepte seulement dans le panneau du jeu ») : il ouvre le panneau du jeu,
                    // ou l'invitation est une ligne.
                    await OuvrirAsync(ct).ConfigureAwait(false);
                }

                if (_overlay.NativeOwnsInput) continue;
                EntrerSiLeJoueurNAPasBouge();

                // Le filet : si nous tenons la manette et que plus rien n'arrive, on la rend.
                //
                // 06/12 : JAMAIS pour le panneau MULTIPLAYER (cause prouvee de la « perte de focus toute seule » : au bout de 45 s sans geste, ce filet
                // passait le foyer du panneau a ES). Le joueur attend UNE salle devant l'ecran : il garde la main jusqu'a B, un autre jeu ou un depart.
                if (_multiplayer is not { PanneauAffiche: true } && _overlay.TropLongSilence())
                {
                    // On rend la main a ES sans fermer : le classement reste sous les yeux, et
                    // le joueur retrouve sa manette. Fermer coupait la lecture d'un coup.
                    _modele.RendreLaMain();
                    _multiplayer?.RendreLaMain();
                    _panneauDesDefis?.RendreLaMain();
                    Appliquer(LeaderboardPanelModel.Effet.RendreLeFocus);
                }

                // LE PANNEAU NE SURVIT PAS A LA PERTE DU PREMIER PLAN.
                //
                // Deux defauts n'en faisaient qu'un. Notre fenetre est topmost : laissee ouverte,
                // elle reste par-dessus l'application suivante. Et `RendreLaMain` fait passer le
                // modele de « Panneau » a « MenuEs », jamais a « Ferme » -- or le chien de garde
                // n'ouvre QUE depuis « Ferme ». Le panneau devenait donc definitivement sourd a
                // l'appui long, sans une ligne de journal, puisque `OuvrirAsync` n'etait meme plus
                // appele. Mesure sur borne le 2026-09-24 : ouvert a 16:59:44, plus une seule
                // ouverture jusqu'a 18:06, et aucun refus enregistre.
                //
                // L'invariant qui manquait : l'etat du modele ne survit pas a la visibilite de la
                // fenetre. Ni ES ni nous au premier plan, donc le joueur est parti ailleurs.
                //
                // Sauf quand c'est le RetroArch cache d'un rendu video qui est passe devant : le joueur n'est
                // parti nulle part. Le premier plan revient a ES, le panneau reste (retour du user du 22/10 :
                // « au bout d'un moment il se ferme tout seul », defaut commun a tous les panneaux).
                var renduDevant = EmulatorForeground.RenduEstDevant();
                if (renduDevant && (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme || _multiplayer is { Ouvert: true }))
                {
                    _logger.LogInformation("Classement : le rendu video d'un replay a pris le premier plan, il revient a ES.");
                    EmulatorForeground.FocusEmulationStation();
                }

                if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme
                    && !renduDevant
                    && !EsEstDevant()
                    && !_overlay.EstAuPremierPlan())
                {
                    _logger.LogInformation("Classement : le premier plan est parti ailleurs, le panneau se ferme.");
                    Fermer();
                }
                // MULTIPLAYER ATTEND UN JOUEUR : il ne se ferme pas parce qu'une autre fenetre passe devant (un rendu de
                // replay, l'editeur ouvert sur un autre ecran ; vu le 22/10, le panneau se fermait en 8 s). Il rend
                // seulement la main a ES. Un jeu qui demarre le ferme toujours (ui.game.started).
                if (_multiplayer is { Ouvert: true } multiplayer && !EsEstDevant() && !_overlay.EstAuPremierPlan())
                {
                    multiplayer.RendreLaMain();   // 06/12 : sans effet sur le panneau (seul l'ecran de resultat perd la manette)
                }
                if (_panneauDesDefis is { Ouvert: true } defisDevant && !renduDevant && !EsEstDevant() && !_overlay.EstAuPremierPlan())
                {
                    _logger.LogInformation("Defis : le premier plan est parti ailleurs, le panneau se ferme.");
                    defisDevant.Fermer();
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Classement : cycle de surveillance en echec.");
            }
        }
    }

    // ── Ouvrir, charger, agir ────────────────────────────────────────────────

    private async Task OuvrirAsync(CancellationToken ct)
    {
        var chronoConditions = System.Diagnostics.Stopwatch.StartNew();
        if (!PeutSOuvrir(out var systeme, out var nomDuJeu, out var cheminDuJeu))
        {
            // Une ouverture refusee doit se VOIR : sans cela, « rien ne s'affiche » ne se
            // distingue pas d'« on attend encore ».
            if (_depuisLAppui is not null)
            {
                _logger.LogInformation("Classement : ouverture refusee (conditions non reunies) apres {Ms} ms.", _depuisLAppui.ElapsedMilliseconds);
                _depuisLAppui = null;
            }
            return;
        }
        _romDuPanneau = cheminDuJeu;
        var msConditions = chronoConditions.ElapsedMilliseconds;
        if (_versDefis && _panneauDesDefis is not null)
        {
            _jeuAffiche = nomDuJeu;
            _systemeAffiche = systeme;
            _ouvertureUtc = DateTime.UtcNow;
            _entrerA = _ouvertureUtc + EntreeAutomatique;
            _panneauDesDefis.Ouvrir(cheminDuJeu, Glyphe(SlotValider), Glyphe(SlotAnnuler),
                Glyphe(SlotDeLIdentite("x")), Glyphe(SlotDeLIdentite("l")), Glyphe(SlotDeLIdentite("r")), Glyphe(SlotDeLIdentite("y")));
            return;
        }
        if (_versMultiplayer && _multiplayer is not null)
        {
            _jeuAffiche = nomDuJeu;
            _systemeAffiche = systeme;
            _ouvertureUtc = DateTime.UtcNow;
            _entrerA = _ouvertureUtc + EntreeAutomatique;
            await _multiplayer.OuvrirAsync(cheminDuJeu, Glyphe(SlotValider), Glyphe(SlotAnnuler), ct, glypheX: Glyphe(SlotDeLIdentite("x")), glypheL: Glyphe(SlotDeLIdentite("l"))).ConfigureAwait(false);
            return;
        }

        // La cle du classement est celle de la plateforme, donc celle que le WRAPPER pose sur
        // une partie : alias.json du systeme, nom normalise, repli arcade. Le slug du nom
        // affiche par ES en differait d'un emulateur a l'autre (19xx visible sous mame, muet
        // sous fbneo) alors que la plateforme n'a qu'un seul « arcade ».
        var chronoCle = System.Diagnostics.Stopwatch.StartNew();
        _romGroup = CleDuJeu(cheminDuJeu, systeme, nomDuJeu);
        var msCle = chronoCle.ElapsedMilliseconds;
        _jeuAffiche = nomDuJeu;
        _systemeAffiche = systeme;
        _ouvertureUtc = DateTime.UtcNow;
        _entrerA = _ouvertureUtc + EntreeAutomatique;
        if (_romGroup.Length == 0) return;
        _reglesDuJeu = _collection?.ReglesOuvertes(_romGroup) ?? Array.Empty<string>();
        _reglePrincipale = LeaderboardClient.ReglePrincipale(_reglesDuJeu);
        _ongletsDeRegle = OngletsDeRegle(_reglesDuJeu, _reglePrincipale);

        var session = _session.Get();
        _maSalle = session?.VenueName ?? "";
        _maVille = session?.VenueCity ?? "";
        _monPays = "";

        var chrono = System.Diagnostics.Stopwatch.StartNew();
        var style = EsMenuStyle.Lire(_logger);
        _style = style;
        var msCharte = chrono.ElapsedMilliseconds;
        lock (_gate)
        {
            _monde = Array.Empty<LeaderboardClient.Ligne>();
            _etatDuMonde = "";
            _autresMondes = new();
            _rangsDesAutres = new();
            _mesParties = Array.Empty<LeaderboardClient.Ligne>();
        }
        _menuEsOuvert = false;
        _menuEsConnu = false;
        _modele.Ouvrir(salleConnue: _maSalle.Length > 0, villeConnue: LieuxAffiches && _maVille.Length > 0, paysConnu: false, aDesRecords: true);
        MontrerLeDernierConnu();
        _ = Task.Run(async () =>
        {
            await _social.RafraichirLesSuivisAsync().ConfigureAwait(false);
            _overlay.PoserLesSuivis(_social.Suivis);
            Rafraichir();
        });
        _overlay.Ouvrir(style, Composer());
        _logger.LogInformation(
            "Classement : panneau ouvert sur {Jeu} ({Systeme}) - conditions {MsConditions} ms, cle {MsCle} ms, charte {MsCharte} ms, contenu+fenetre {MsFenetre} ms, total {MsTotal} ms.",
            _romGroup, systeme, msConditions, msCle, msCharte, chrono.ElapsedMilliseconds - msCharte,
            _depuisLAppui?.ElapsedMilliseconds ?? -1);
        _overlay.ChronometrerLePremierDessin(_depuisLAppui);

        await ChargerAsync(ct).ConfigureAwait(false);
    }

    /// <summary>La derniere raison de refus deja ecrite, pour ne pas repeter la meme ligne.</summary>
    private string _dernierRefus = "";

    /// <summary>
    /// Le dernier jeu que l'interface a annonce comme selectionne.
    ///
    /// ES efface sa selection au retour d'un jeu ou d'un replay sans la reannoncer : ce
    /// souvenir est ce qui permet de rouvrir le panneau sur la fiche que le joueur a sous les
    /// yeux, au lieu de lui demander de bouger d'un cran pour rien.
    /// </summary>
    private RetroBat.Domain.Models.GameReference? _dernierJeu;

    /// <summary>
    /// Le systeme du CARROUSEL au moment ou ce jeu a ete vu, qui n'est pas le systeme du jeu.
    ///
    /// Dans une collection - « NELFEPLAY WORLD SCORING » en est une - le carrousel affiche le
    /// nom de la collection tandis que le jeu garde le sien, « arcade ». Comparer les deux
    /// aurait fait echouer la reprise precisement la ou le joueur passe son temps.
    /// </summary>
    private string _dernierCarrousel = "";

    /// <summary>Qui sait quels jeux sont ouverts au scoring sur cette borne.</summary>
    private readonly Infrastructure.NelfePlayScoringCollectionSyncService? _collection;

    /// <summary>
    /// Le panneau MULTIPLAYER (lot M3). Dans la collection MULTIPLAYER, l'appui long ouvre SON
    /// panneau et pas celui du classement (V24-01) ; tant qu'il est ouvert, les gestes lui vont.
    /// </summary>
    private readonly Multiplayer.MultiplayerPanelService? _multiplayer;
    /// <summary>Le panneau des defis (lot P5) : l'appui long dans la collection des defis.</summary>
    private readonly Speedrun.DefisPanelService? _panneauDesDefis;
    private bool _versDefis;

    /// <summary>La derniere ouverture visait-elle la collection MULTIPLAYER ?</summary>
    private bool _versMultiplayer;
    private readonly Infrastructure.PartieNelfePlayService? _partie;
    private readonly Infrastructure.ControleBiosFbneo? _biosFbneo;

    /// <summary>Les conditions d'ouverture. Toutes doivent tenir : un panneau qui s'ouvre au mauvais moment se ferme mal.</summary>
    private bool PeutSOuvrir(out string systeme, out string nomDuJeu, out string cheminDuJeu)
    {
        cheminDuJeu = "";
        systeme = "";
        nomDuJeu = "";
        if (_playback.IsBusy) return Refus("une lecture de replay est en cours");
        // Le RetroArch cache d'un rendu video n'est pas un jeu : les panneaux restent ouvrables (22/10).
        if (EmulatorForeground.EmulateurDeJeuTourne()) return Refus("un jeu tourne");
        if (!EsEstDevant()) return Refus("EmulationStation n'est pas la fenetre active");

        var ui = _context.Ui;
        if (!string.Equals(ui.State, "browsing", StringComparison.OrdinalIgnoreCase))
        {
            return Refus($"l'interface est en etat « {ui.State} » et non « browsing »");
        }

        var jeu = ui.Selected;
        if (jeu is null)
        {
            // LA SELECTION SE PERD AU RETOUR D'UN JEU OU D'UN REPLAY.
            //
            // ES emet alors `system-selected`, qui efface la selection, et ne reemet pas
            // `game-selected` puisque la fiche affichee n'a pas change. Le joueur, lui, voit
            // toujours son jeu : un appui long ne faisait donc rien, et il fallait bouger d'un
            // cran puis revenir pour que le panneau consente a s'ouvrir (signale le 2026-09-23).
            //
            // On retient donc la derniere selection connue et on la reprend, a condition que le
            // carrousel soit reste sur le MEME systeme : changer de systeme est un vrai
            // changement de contexte, et ressortir un jeu d'un autre systeme serait faux.
            if (_dernierJeu is null && JeuDEventsIni() is { } relais)
            {
                // AU DEMARRAGE DE L'API (2026-10-04) : aucun evenement d'ES encore recu, mais ES a
                // ecrit le jeu choisi dans events.ini. Le joueur qui n'avait pas bouge depuis le
                // lancement de l'API faisait un appui long sans effet.
                jeu = relais;
                _logger.LogInformation("Classement : aucun evenement d'ES depuis le demarrage, jeu repris d'events.ini ({Jeu}).", jeu.GameName);
            }
            else if (_dernierJeu is null
                || !string.Equals(_dernierCarrousel, ui.SelectedSystem?.Name ?? "", StringComparison.OrdinalIgnoreCase))
            {
                return Refus("aucun jeu selectionne (carrousel des systemes, ou selection perdue)");
            }
            else
            {
                jeu = _dernierJeu;
                _logger.LogInformation(
                    "Classement : selection effacee par ES, reprise du dernier jeu connu ({Jeu}).",
                    jeu.GameName);
            }
        }
        else
        {
            _dernierJeu = jeu;
            _dernierCarrousel = ui.SelectedSystem?.Name ?? "";
        }

        systeme = jeu.SystemId ?? "";
        nomDuJeu = jeu.GameName ?? "";
        cheminDuJeu = jeu.GamePath ?? "";
        if (nomDuJeu.Length == 0)
        {
            return Refus("le jeu selectionne n'a pas de nom");
        }

        // DANS LA COLLECTION MULTIPLAYER, l'appui long veut dire « je veux jouer » (V24-01, V24-03) :
        // c'est son panneau qui s'ouvre, que le jeu soit ouvert au scoring ou non.
        // DANS LA COLLECTION DES DEFIS, l'appui long ouvre le panneau des defis (lot P5).
        _versDefis = _panneauDesDefis is { Actif: true, DansLaCollection: true };
        if (_versDefis)
        {
            _versMultiplayer = false;
            _logger.LogInformation("Classement : appui long sur {Jeu}, carrousel des defis : panneau des defis.", nomDuJeu);
            _dernierRefus = "";
            return true;
        }
        _versMultiplayer = _multiplayer is { Actif: true, DansLaCollection: true };
        // Le carrousel qui a decide, au journal (29/10 : « a la sortie d'un jeu multiplayer, l'appui long ne fonctionne plus »).
        _logger.LogInformation("Classement : appui long sur {Jeu}, carrousel « {Carrousel} » : {Vers}.", nomDuJeu,
            _multiplayer?.Carrousel is { Length: > 0 } carrousel ? carrousel : "(aucun)",
            _versMultiplayer ? "panneau MULTIPLAYER" : "classement");
        if (_versMultiplayer)
        {
            _dernierRefus = "";
            return true;
        }

        // LE PANNEAU EST CELUI DU SCORING MONDIAL : il n'a rien a dire d'un jeu qui n'y est pas
        // ouvert (demande user 2026-09-23). L'ouvrir ailleurs montrait un classement vide et
        // laissait croire a une panne. La liste est la collection World Scoring elle-meme ;
        // quand la borne n'en a aucune, on ne restreint pas - voir EstOuvertAuScoring.
        if (_collection?.EstOuvertAuScoring(cheminDuJeu) == false)
        {
            return Refus("ce jeu n'est pas ouvert au scoring mondial");
        }

        _dernierRefus = "";
        return true;
    }

    /// <summary>
    /// Le refus se dit. Sans cette trace, un appui long sans effet ne laissait rien dans le
    /// journal et il fallait deviner laquelle des cinq conditions avait bloque. La meme raison
    /// repetee n'est ecrite qu'une fois : le lecteur d'entrees passe ici en boucle.
    /// </summary>
    private bool Refus(string raison)
    {
        if (!string.Equals(_dernierRefus, raison, StringComparison.Ordinal))
        {
            _dernierRefus = raison;
            _logger.LogInformation("Classement : panneau non ouvert, {Raison}.", raison);
        }

        return false;
    }

    /// <summary>
    /// EmulationStation est-il la fenetre active ? Le panneau ne s'invite pas par-dessus autre
    /// chose : si le joueur est dans une autre application, l'appui long ne nous regarde pas.
    /// </summary>
    /// <summary>
    /// EmulationStation a-t-il le premier plan ? On lit le processus de la fenetre devant, sans
    /// parcourir tous les processus (voir EmulatorForeground.EmulateurTourne).
    /// </summary>
    private static bool EsEstDevant() => EmulatorForeground.DevantEst("emulationstation");

    /// <summary>
    /// Le jeu choisi qu'ES a ecrit dans events.ini depuis son propre demarrage ; null sinon. Ne
    /// sert que tant que l'API n'a recu aucune selection (voir PeutSOuvrir).
    /// </summary>
    private static GameReference? JeuDEventsIni()
    {
        DateTime? demarrageEs = null;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("emulationstation"))
        {
            try { demarrageEs = p.StartTime.ToUniversalTime(); } catch (Exception) { }
            p.Dispose();
        }
        if (demarrageEs is not { } depuis) return null;
        return RetroBat.Domain.Paths.EventsIniFile.TryReadGameSelected(RetroBat.Domain.Paths.RetroBatPaths.EventsIniPath, depuis, out var systeme, out var chemin, out var nom)
            ? new GameReference { SystemId = systeme, GamePath = chemin, GameName = nom }
            : null;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    /// <summary>
    /// Guette les directs des joueurs suivis et prevent la borne par une notification NATIVE
    /// d'EmulationStation, qui nomme le joueur, le jeu et la machine. Les directs deja en cours
    /// au demarrage sont retenus sans bruit : un redemarrage de l'API ne doit pas reannoncer ce
    /// que le joueur a deja vu.
    /// </summary>
    private async Task GuetterLesDirectsSuivisAsync(CancellationToken ct)
    {
        var echecs = 0;
        while (!ct.IsCancellationRequested)
        {
            // PAS EN PARTIE (lot 4 bis C-4, 14/11 : 7 040 appels par jour) : aucune notification ne parait pendant une
            // partie ; un direct lance pendant la partie s'annonce au tour qui suit le retour dans ES.
            // COUVERT (point 5 du 14/11) : le releve de l'agent porte deja la liste, toutes les 5 min ; le guet se tait,
            // SAUF QUAND QUELQU'UN EST DEVANT LA BORNE (decision du user du 14/11) : un direct suivi s'annonce alors en 60 s.
            if (!EnPartiePourLesDirects()
                && (_suivi?.Couvert(Infrastructure.SuiviDuSite.DirectsSuivis, DateTime.UtcNow) != true || _multiplayer?.JoueurPresent == true))
            try
            {
                await AnnoncerLesDirectsSuivisAsync(await _social.DirectsSuivisAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                echecs = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { _logger.LogDebug(ex, "Classement : guet des directs suivis en echec."); echecs++; }

            // Recul apres echec (15 min au plus) et dispersion de 10 % (C-9, 14/11).
            try { await Task.Delay(CadenceDeFond.Prochaine(TimeSpan.FromSeconds(60), echecs, TimeSpan.FromMinutes(15)), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private bool EnPartiePourLesDirects() => _context.Ui.Running is not null || EmulatorForeground.EmulateurDeJeuTourne();

    /// <summary>Le verdict d'un score publie (<c>Status = published</c>), quelle que soit la forme du message. Pur.</summary>
    internal static bool VerdictPublie(object? payload)
    {
        try
        {
            var json = payload is JsonElement el ? el : JsonSerializer.SerializeToElement(payload);
            return json.ValueKind == JsonValueKind.Object
                && (json.TryGetProperty("Status", out var s) || json.TryGetProperty("status", out s))
                && s.ValueKind == JsonValueKind.String
                && string.Equals(s.GetString(), "published", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private readonly Infrastructure.SuiviDuSite? _suivi;
    private readonly SemaphoreSlim _annonceDesDirects = new(1, 1);
    private readonly GuetDesDirectsSuivis _guetDesDirects = new();

    /// <summary>
    /// Annonce les directs suivis nouveaux, qu'ils viennent du guet ou du releve de l'agent. En partie, rien : la liste
    /// n'est pas retenue, le prochain passage apres la partie annoncera ce qui a commence pendant.
    /// </summary>
    private async Task AnnoncerLesDirectsSuivisAsync(IReadOnlyList<LeaderboardSocialClient.Direct> directs, CancellationToken ct)
    {
        if (EnPartiePourLesDirects()) return;
        await _annonceDesDirects.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var d in _guetDesDirects.Nouveaux(directs))
            {
                var message = _textes.Format("leaderboard.live_notice", Langue(),
                    ("player", d.Pseudo.Length > 0 ? d.Pseudo : d.Poignee),
                    ("game", d.NomDuJeu.Length > 0 ? d.NomDuJeu : d.Jeu),
                    ("system", NomDuSysteme(d.Systeme)));
                _logger.LogInformation("Classement : {Message}", message);
                await _notifications.NotifyAsync(message, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _annonceDesDirects.Release();
        }
    }

    private IReadOnlyList<LeaderboardSocialClient.Direct> _directs = Array.Empty<LeaderboardSocialClient.Direct>();
    /// <summary>Peut-on jouer dans chaque direct, et la place : consulte sans rien reserver.</summary>
    private Dictionary<string, LeaderboardSocialClient.EtatDuDirect?> _etatsDesDirects = new(StringComparer.Ordinal);
    /// <summary>Les regles ouvertes du jeu affiche (« 1cc », « 1cc-multi »...), relues a l'ouverture.</summary>
    private IReadOnlyList<string> _reglesDuJeu = Array.Empty<string>();
    private IReadOnlyList<LeaderboardSocialClient.Contest> _contests = Array.Empty<LeaderboardSocialClient.Contest>();

    /// <summary>Les directs et contests du jeu affiche. L'onglet n'existe que s'il y en a.</summary>
    private async Task ChargerLesEvenementsAsync(CancellationToken ct)
    {
        var jeu = _romGroup;
        var directs = await _social.DirectsDuJeuAsync(jeu, ct).ConfigureAwait(false);
        var contests = await _social.ContestsDuJeuAsync(jeu, _jeuAffiche, ct).ConfigureAwait(false);
        if (!string.Equals(jeu, _romGroup, StringComparison.Ordinal)) return;   // le joueur a change de jeu
        // Peut-on JOUER dans chaque direct ? Consulte sans rien reserver : la ligne dit JOIN ou WATCH.
        var etats = new Dictionary<string, LeaderboardSocialClient.EtatDuDirect?>(StringComparer.Ordinal);
        foreach (var d in directs.Where(d => !string.Equals(d.Type, "react", StringComparison.Ordinal)))
        {
            etats[d.Session] = await _social.EtatDuDirectAsync(d.Session, ct).ConfigureAwait(false);
        }
        lock (_gate)
        {
            _directs = directs;
            _contests = contests;
            _etatsDesDirects = etats;
        }
        if (_modele.Etat == LeaderboardPanelModel.Foyer.Ferme) return;
        if (_modele.PoserLesEvenements(directs.Count + contests.Count > 0))
        {
            _logger.LogInformation("Classement : {Directs} direct(s) et {Contests} contest(s) sur {Jeu}.", directs.Count, contests.Count, jeu);
        }
        Rafraichir();
    }

    /// <summary>Les lignes de l'onglet LIVE & CONTEST : les directs d'abord, ils ne durent pas.</summary>
    private IReadOnlyList<LeaderboardOverlayService.Evenement> Evenements(string langue)
    {
        lock (_gate)
        {
            var lignes = new List<LeaderboardOverlayService.Evenement>();
            foreach (var d in _directs)
            {
                var (joignable, raison) = Joignabilite(d);
                var detail = NomDuSysteme(d.Systeme);
                if (raison.Length > 0) detail = detail.Length > 0 ? detail + " · " + Texte(raison, langue) : Texte(raison, langue);
                IReadOnlyList<LeaderboardOverlayService.Aide> actions = string.Equals(d.Type, "react", StringComparison.Ordinal)
                    ? Array.Empty<LeaderboardOverlayService.Aide>()
                    : joignable
                        ? new[]
                        {
                            new LeaderboardOverlayService.Aide(Glyphe(SlotValider), Texte("leaderboard.join", langue)),
                            new LeaderboardOverlayService.Aide(Glyphe(SlotDeLIdentite("x")), Texte("leaderboard.watch", langue)),
                        }
                        : new[] { new LeaderboardOverlayService.Aide(Glyphe(SlotValider), Texte("leaderboard.watch", langue)) };
                lignes.Add(new(_textes.Text("leaderboard.live", langue), d.Pseudo.Length > 0 ? d.Pseudo : d.Poignee, detail, true, actions) { NativeKey = "live." + d.Session });
            }
            foreach (var c in _contests)
            {
                lignes.Add(new(c.Titre.Length > 0 ? c.Titre : _textes.Text("leaderboard.contest", langue), c.Organisateur, NomDuSysteme(_systemeAffiche), c.Statut == "live") { NativeKey = "contest." + c.Id });
            }
            return lignes;
        }
    }

    /// <summary>
    /// Peut-on JOUER dans ce direct, et sinon pourquoi (cle de texte). Sans reponse de la plateforme,
    /// on propose JOIN comme avant : c'est elle qui tranche au moment de rejoindre, et un refus fait
    /// rejoindre en spectateur avec le bandeau d'arrivee.
    /// </summary>
    private (bool Joignable, string Raison) Joignabilite(LeaderboardSocialClient.Direct d)
    {
        if (string.Equals(d.Type, "react", StringComparison.Ordinal)) return (false, "leaderboard.live.no_netplay");
        LeaderboardSocialClient.EtatDuDirect? etat;
        lock (_gate) etat = _etatsDesDirects.TryGetValue(d.Session, out var e) ? e : null;
        if (etat is null) return (true, "");
        if (etat.PeutJouer && etat.Place is "free" or "reserved" or "playing") return (true, "");
        if (etat.PeutJouer && etat.Place == "wait") return (false, "leaderboard.live.wait");
        if (etat.PeutJouer && etat.Place == "full") return (false, "leaderboard.live.full");
        if (etat.PeutJouer) return (true, "");
        return string.Equals(d.Type, "followers", StringComparison.Ordinal)
            ? (false, "leaderboard.live.followers")
            : (false, "leaderboard.live.watch_only");
    }

    /// <summary>
    /// Un texte du panneau, avec son repli anglais : les textes voyagent par le Data Pack, qui peut
    /// arriver apres le programme, et une cle manquante s'afficherait telle quelle.
    /// </summary>
    private string Texte(string cle, string langue)
    {
        var texte = _textes.Text(cle, langue);
        if (!string.Equals(texte, cle, StringComparison.Ordinal)) return texte;
        return cle switch
        {
            "leaderboard.watch" => "Watch",
            "leaderboard.join" => "Join",
            "leaderboard.live.full" => "Full",
            "leaderboard.live.wait" => "Seat pending",
            "leaderboard.live.followers" => "Followed players only",
            "leaderboard.live.watch_only" => "Watch only",
            "leaderboard.live.no_netplay" => "Reactions only",
            _ => cle,
        };
    }

    /// <summary>Le defi que le bouton CHALLENGE lance (demande user 2026-10-02).</summary>
    internal enum ModeDuDefi { Prive, Live, Multi }

    /// <summary>
    /// D'apres les reglages du joueur : sans partage en direct, un 1CC prive ; en direct, 1CC LIVE si
    /// personne ne rejoint, 1CC MULTI si ses suivis ou tout le monde peuvent jouer. Le MULTI n'existe
    /// que si le jeu a un classement 1CC MULTI : sinon un joueur arrive fermerait le 1CC solo pour un
    /// score qui ne compte nulle part. Sur l'onglet LIVE & CONTEST, le defi est toujours en direct.
    /// </summary>
    internal static ModeDuDefi ModeDuDefiPour(bool surLeLive, bool partageLive, string politique, bool jeuMulti)
    {
        if (!surLeLive && !partageLive) return ModeDuDefi.Prive;
        return politique is "followed" or "everyone" && jeuMulti ? ModeDuDefi.Multi : ModeDuDefi.Live;
    }

    private ModeDuDefi ModeCourant()
    {
        var reglages = _options.CurrentValue.Leaderboard;
        return ModeDuDefiPour(_modele.VueCourante == LeaderboardPanelModel.Vue.LiveEtContest,
            reglages.ChallengeShareLive, reglages.ChallengeJoinPolicy ?? "none", _reglesDuJeu.Contains("1cc-multi"));
    }

    /// <summary>Le libelle du mode : la regle du jeu (1CC, ou 1LC pour un jeu ouvert en 1LC), puis LIVE ou MULTI.</summary>
    internal static string LibelleDuMode(ModeDuDefi mode, IReadOnlyList<string> regles)
    {
        var regle = regles.Contains("1lc") && !regles.Contains("1cc") ? "1LC" : "1CC";
        return mode switch
        {
            ModeDuDefi.Live => regle + " LIVE",
            ModeDuDefi.Multi => regle + " MULTI",
            _ => regle,
        };
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> NomsDeSystemes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Le nom d'une machine tel qu'EmulationStation l'affiche (<c>fullname</c> de es_systems.cfg).
    /// La plateforme ne connait que l'identifiant du systeme : c'est ES qui sait le nommer.
    /// </summary>
    internal static string NomDuSysteme(string systeme)
    {
        if (string.IsNullOrWhiteSpace(systeme)) return "";
        return NomsDeSystemes.GetOrAdd(systeme, id =>
        {
            try
            {
                var fichier = Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.RetroBatRoot, "emulationstation", ".emulationstation", "es_systems.cfg");
                if (!File.Exists(fichier)) return id;
                var doc = System.Xml.Linq.XDocument.Load(fichier);
                var nom = doc.Descendants("system")
                    .FirstOrDefault(e => string.Equals((string?) e.Element("name"), id, StringComparison.OrdinalIgnoreCase))
                    ?.Element("fullname")?.Value;
                return string.IsNullOrWhiteSpace(nom) ? id : nom.Trim();
            }
            catch (Exception) { return id; }
        });
    }

    /// <summary>
    /// Les scores de CE jeu dont cette borne a enregistre le replay. Une ligne a nous, sans
    /// replay cote plateforme mais dont le score est ici, a un replay EN COURS D'ENVOI.
    /// </summary>
    private IReadOnlySet<long> ReplaysLocaux(string cheminDuJeu)
    {
        var scores = new HashSet<long>();
        if (cheminDuJeu.Length == 0) return scores;
        var cible = Path.GetFullPath(cheminDuJeu.Replace('/', '\\'));
        try
        {
            foreach (var (manifeste, meta) in _replays.ListerSansRelire())
            {
                if (meta is null || !meta.CreatedByThisDevice || meta.ScoreValue is not { } score) continue;
                var rom = meta.Launch?.RomPath ?? "";
                if (rom.Length == 0) continue;
                if (string.Equals(Path.GetFullPath(rom), cible, StringComparison.OrdinalIgnoreCase)) scores.Add(score);
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Classement : replays locaux illisibles."); }
        return scores;
    }

    /// <summary>MES RECORDS : les parties de CETTE borne, lues sur le disque (2026-10-03).</summary>
    private IReadOnlyList<LeaderboardClient.Ligne> MesPartiesLocales()
    {
        try
        {
            string chemin;
            try { chemin = _context.Ui.Selected?.GamePath ?? ""; }
            catch (Exception) { chemin = ""; }
            var langue = Langue();
            return LocalPlaysIndex.MesParties(_partiesLocales.Toutes(), _romGroup, _reglePrincipale,
                _session.Get()?.PlayerCode ?? "", ReplaysDeCeJeu(chemin), utc => DateDeLaPartie(utc, langue),
                raison => CabinetAnnounceText.Find("reason_" + raison.Replace('.', '_'), langue)
                          ?? NelfePlayScoringReporter.ReasonToText(raison));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : parties locales illisibles.");
            return Array.Empty<LeaderboardClient.Ligne>();
        }
    }

    /// <summary>
    /// Les replays enregistres par cette borne sur ce jeu, pour MES RECORDS : leur fin, leur duree
    /// (images / cadence du core) et le score que le rapporteur leur a attache a la publication.
    /// </summary>
    private IReadOnlyList<LocalPlaysIndex.ReplayLocal> ReplaysDeCeJeu(string cheminDuJeu)
    {
        var replays = new List<LocalPlaysIndex.ReplayLocal>();
        var cible = cheminDuJeu.Length > 0 ? Path.GetFullPath(cheminDuJeu.Replace('/', '\\')) : "";
        try
        {
            foreach (var (manifeste, meta) in _replays.ListerSansRelire())
            {
                if (meta is null || !meta.CreatedByThisDevice) continue;
                var rom = meta.Launch?.RomPath ?? "";
                var memeJeu = string.Equals(manifeste.Game.RomGroup, _romGroup, StringComparison.OrdinalIgnoreCase)
                    || (cible.Length > 0 && rom.Length > 0 && string.Equals(Path.GetFullPath(rom), cible, StringComparison.OrdinalIgnoreCase));
                if (!memeJeu) continue;
                var images = Math.Max(0, manifeste.Frames.ReplayEnd - manifeste.Frames.Start);
                var duree = manifeste.Frames.NominalFps > 0 ? TimeSpan.FromSeconds(images / manifeste.Frames.NominalFps) : TimeSpan.Zero;
                var fin = manifeste.CreatedAt.Kind == DateTimeKind.Local ? manifeste.CreatedAt.ToUniversalTime() : DateTime.SpecifyKind(manifeste.CreatedAt, DateTimeKind.Utc);
                replays.Add(new LocalPlaysIndex.ReplayLocal(manifeste.ReplayId, fin, duree, meta.ScoreValue));
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Classement : replays locaux illisibles."); }
        return replays;
    }

    /// <summary>La date d'une partie, a l'heure de la borne, comme la langue de la borne l'ecrit.</summary>
    private static string DateDeLaPartie(DateTime utc, string langue)
    {
        System.Globalization.CultureInfo culture;
        try { culture = System.Globalization.CultureInfo.GetCultureInfo(langue); }
        catch (System.Globalization.CultureNotFoundException) { culture = System.Globalization.CultureInfo.InvariantCulture; }
        return DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("g", culture);
    }

    private CancellationTokenSource? _relecture;

    /// <summary>
    /// Tant qu'un replay enregistre ici n'est pas encore sur la plateforme, on relit le classement
    /// toutes les 20 s : « REPLAY » passe du gris au bouton sans que le joueur ait a rouvrir.
    /// </summary>
    private void RelireTantQueLeReplayArrive()
    {
        _relecture?.Cancel();
        var jeton = new CancellationTokenSource();
        _relecture = jeton;
        var jeu = _romGroup;
        _ = Task.Run(async () =>
        {
            var limite = DateTime.UtcNow + TimeSpan.FromMinutes(10);
            while (!jeton.IsCancellationRequested && DateTime.UtcNow < limite)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(20), jeton.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (_modele.Etat == LeaderboardPanelModel.Foyer.Ferme || !string.Equals(jeu, _romGroup, StringComparison.Ordinal)) return;
                _client.Oublier();
                await ChargerAsync(jeton.Token, relecture: true).ConfigureAwait(false);
                if (!UnReplayEstEnAttente()) return;
            }
        });
    }

    private bool UnReplayEstEnAttente()
    {
        lock (_gate)
        {
            return _monde.Any(l => l.CestMoi && l.ReplayId is not { Length: > 0 } && _replaysEnPreparation.Contains(l.Valeur));
        }
    }

    /// <summary>
    /// LE DERNIER CLASSEMENT CONNU S'AFFICHE DES L'OUVERTURE (2026-10-03) : le classement frais le
    /// remplace a son arrivee. Avant, le panneau s'ouvrait vide (« chargement ») le temps de
    /// l'aller-retour au site, et restait vide apres un redemarrage de l'API ou sans reseau. Les
    /// onglets des autres regles, de la ville et du pays arrivent avec lui.
    /// </summary>
    private void MontrerLeDernierConnu()
    {
        try
        {
            if (_client.DernierConnu(_romGroup, _reglePrincipale) is not { Lignes.Count: > 0 } connu) return;
            string ville, pays;
            lock (_gate)
            {
                _monde = connu.Lignes;
                _etatDuMonde = LeaderboardClient.EtatOk;
                var mienne = _monde.FirstOrDefault(l => l.CestMoi);
                if (mienne is not null)
                {
                    if (_maVille.Length == 0) _maVille = mienne.Ville;
                    _monPays = mienne.Pays;
                }
                foreach (var (vue, regle) in _ongletsDeRegle)
                {
                    if (_client.DernierConnu(_romGroup, regle) is { Lignes.Count: > 0 } autre) _autresMondes[vue] = (autre.Lignes, LeaderboardClient.EtatOk);
                }
                ville = _maVille;
                pays = _monPays;
            }
            if (LieuxAffiches) _modele.PoserLesLieux(ville.Length > 0, pays.Length > 0);
            _modele.PoserLesRegles(_autresMondes.Keys.ToList());
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : dernier classement connu illisible.");
        }
    }

    private async Task ChargerAsync(CancellationToken ct, bool relecture = false)
    {
        // « VISIBLE N ms » ne mesure que la fenetre : ce chrono dit quand le joueur voit ses scores (30/10/2026).
        var duree = System.Diagnostics.Stopwatch.StartNew();
        if (!relecture) _ = ChargerLesEvenementsAsync(ct);
        // MES RECORDS ne depend que du disque : il s'affiche sans attendre le reseau.
        var mesParties = MesPartiesLocales();
        var disque = duree.ElapsedMilliseconds;
        lock (_gate) { _mesParties = mesParties; }
        if (!relecture && _modele.Etat != LeaderboardPanelModel.Foyer.Ferme) Rafraichir();
        var pseudo = _agent.Status.Pseudo ?? "";
        // TOUS LES CLASSEMENTS DU JEU A LA FOIS (2026-10-06) : Bubble Bobble en a huit (ses modes),
        // et les lire l'un apres l'autre faisait attendre le panneau la somme des allers-retours.
        var onglets = _ongletsDeRegle;
        var principal = _client.MondeAsync(_romGroup, pseudo, ct, _reglePrincipale);
        var lectures = onglets.Select(o => _client.MondeAsync(_romGroup, pseudo, ct, o.Regle)).ToList();
        await Task.WhenAll(lectures.Prepend(principal)).ConfigureAwait(false);
        var resultat = await principal.ConfigureAwait(false);
        if (!relecture)
        {
            // La reference des fleches : la consultation d'AVANT. On la fige pour toute cette
            // ouverture, puis on retient ce qu'on voit maintenant pour la prochaine fois.
            _rangsPrecedents = _historique.Lire(_romGroup);
            if (resultat.Etat == LeaderboardClient.EtatOk) _historique.Enregistrer(_romGroup, resultat.Lignes);
        }

        // Les autres regles du jeu, chacune son classement et son historique de rangs.
        var autres = new Dictionary<LeaderboardPanelModel.Vue, (IReadOnlyList<LeaderboardClient.Ligne> Lignes, string Etat)>();
        var rangsDesAutres = new Dictionary<LeaderboardPanelModel.Vue, IReadOnlyDictionary<string, int>>();
        for (var i = 0; i < onglets.Count; i++)
        {
            var (vue, regle) = onglets[i];
            var r = await lectures[i].ConfigureAwait(false);
            autres[vue] = (r.Lignes, r.Etat);
            var cleHistorique = _romGroup + "#" + regle;
            if (!relecture)
            {
                rangsDesAutres[vue] = _historique.Lire(cleHistorique);
                if (r.Etat == LeaderboardClient.EtatOk) _historique.Enregistrer(cleHistorique, r.Lignes);
            }
        }

        lock (_gate)
        {
            _monde = resultat.Lignes;
            _etatDuMonde = resultat.Etat;
            _autresMondes = autres;
            if (!relecture) _rangsDesAutres = rangsDesAutres;
            // On apprend sa ville et son pays de SA PROPRE ligne : la borne ne les connait pas
            // autrement, et un onglet qu'on ne peut pas remplir ne doit pas exister.
            var mienne = _monde.FirstOrDefault(l => l.CestMoi);
            if (mienne is not null)
            {
                if (_maVille.Length == 0) _maVille = mienne.Ville;
                _monPays = mienne.Pays;
            }
        }
        try
        {
            var jeu = _context.Ui.Selected;
            _replaysEnPreparation = ReplaysLocaux(jeu?.GamePath ?? "");
        }
        catch (Exception) { _replaysEnPreparation = new HashSet<long>(); }
        if (_modele.Etat == LeaderboardPanelModel.Foyer.Ferme) return;
        bool cetteBorneDistincte;
        lock (_gate)
        {
            cetteBorneDistincte = !LeaderboardClient.Tailler(_monde, LeaderboardPanelModel.Vue.CetteBorne, _maVille, _monPays, _maSalle)
                .SequenceEqual(LeaderboardClient.Tailler(_monde, LeaderboardPanelModel.Vue.MesRecords, _maVille, _monPays, _maSalle));
        }
        _modele.PoserCetteBorne(cetteBorneDistincte);
        // Ville et pays se lisent sur la ligne du joueur : leurs onglets arrivent avec elle.
        string ville, pays;
        lock (_gate) { ville = _maVille; pays = _monPays; }
        if (LieuxAffiches) _modele.PoserLesLieux(ville.Length > 0, pays.Length > 0);
        // L'onglet d'une autre regle n'existe que si son classement a des scores.
        _modele.PoserLesRegles(autres.Where(a => a.Value.Lignes.Count > 0).Select(a => a.Key).ToList());
        Rafraichir();
        if (!relecture)
        {
            _logger.LogInformation("Classement : contenu pret en {Ms} ms (disque {Disque} ms, {Regles} classement(s)).",
                duree.ElapsedMilliseconds, disque, onglets.Count + 1);
        }

        if (!relecture && UnReplayEstEnAttente()) RelireTantQueLeReplayArrive();
    }

    private void Appliquer(LeaderboardPanelModel.Effet effet)
    {
        switch (effet)
        {
            case LeaderboardPanelModel.Effet.PrendreLeFocus:
                _logger.LogInformation("Classement : le joueur entre dans le panneau.");
                if (!_overlay.PrendreLeFocus())
                {
                    // Refuse : on retourne a l'etat ou ES navigue, sinon le panneau aurait l'air
                    // actif sans repondre.
                    _modele.Entree(EntreePanneau.Droite);
                }
                Rafraichir();
                break;

            case LeaderboardPanelModel.Effet.RendreLeFocus:
                _overlay.RendreLeFocus();
                Rafraichir();
                break;

            case LeaderboardPanelModel.Effet.Fermer:
                Fermer();
                break;

            case LeaderboardPanelModel.Effet.ChargerLaVue:
                Rafraichir();
                break;

            case LeaderboardPanelModel.Effet.Defier:
                Defier();
                break;

            case LeaderboardPanelModel.Effet.BasculerLeSuivi:
                // Sur LIVE & CONTEST, X ne suit personne : il REGARDE le direct de la ligne.
                if (_modele.VueCourante == LeaderboardPanelModel.Vue.LiveEtContest) Rejoindre(regarder: true);
                else BasculerLeSuivi();
                break;

            case LeaderboardPanelModel.Effet.AgirSurLaLigne:
                Agir();
                break;

            default:
                Rafraichir();
                break;
        }
    }

    private void Fermer()
    {
        if (_modele.Etat == LeaderboardPanelModel.Foyer.Ferme && !_overlay.Affiche) return;
        _modele.Fermer();
        _overlay.Fermer();
    }

    /// <summary>
    /// Defier le jeu : on lance la partie. C'est EmulationStation qui lance, par sa propre API,
    /// avec le chemin de la ROM qu'il a lui-meme selectionnee - la borne ne recompose jamais une
    /// ligne de commande d'emulateur.
    /// </summary>
    private void Defier(LeaderboardSocialClient.Contest? contest = null)
    {
        var (_, jeu) = JeuSelectionne();
        string chemin;
        try { chemin = _context.Ui.Selected?.GamePath ?? ""; }
        catch (Exception) { chemin = ""; }
        if (chemin.Length == 0)
        {
            _logger.LogInformation("Classement : defi impossible, aucun jeu selectionne.");
            return;
        }
        // Le panneau NE DISPARAIT PAS en silence : entre l'appui et l'image du jeu il se passe
        // plusieurs secondes, et pendant ce temps un ecran qui se vide se lit comme une panne -
        // ou pire, comme si l'appui suivant avait lance la partie.
        _logger.LogInformation("Classement : defi lance sur {Jeu}.", jeu);
        // Le cartouche, arme avec le classement du monde tel que le panneau l'a charge.
        IReadOnlyList<LeaderboardClient.Ligne> monde;
        lock (_gate) monde = _monde;
        _defi.Armer(monde, _style ?? EsMenuStyle.Lire(_logger));

        // Au-dessus de « Lancement de la partie » : c'est un DEFI, et voici l'objectif.
        var langue = Langue();
        var objectif = _defi.Objectif().Cible is { } cible
            ? cible.CestMoi
                ? _textes.Format("leaderboard.challenge_goal_own", langue,
                    ("score", cible.Valeur.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)))
                : _textes.Format("leaderboard.challenge_goal", langue,
                    ("rank", cible.Rang), ("player", cible.Joueur),
                    ("score", cible.Valeur.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)))
            : _textes.Text("leaderboard.challenge_goal_top", langue);
        // L'ECRAN DE DEPART DU WORLD SCORING (P-D7, 10/11) : a la place de la boite d'attente, dans la famille des ecrans
        // MULTIPLAYER ; il tient jusqu'au jeu et dit « YOUR TURN! ». Le panneau, lui, se ferme : sa veille du premier plan
        // fermerait l'ecran quand l'emulateur passe devant.
        var ecransWs = _ecransWs is { Actifs: true } ? _ecransWs : null;
        // LA BARRE DU BAS (13/11) : les etapes reelles du defi, sur l'ecran de depart comme sur la boite d'attente.
        var progression = ProgressionDuLancement.WorldScoring("defi-" + jeu);
        if (ecransWs is not null)
        {
            _modele.Fermer();
            OuvrirLEcranDeDepart(ecransWs, chemin, jeu, monde, contest, progression);
        }
        else
        {
            _overlay.Attendre(_textes.Text("leaderboard.starting_game", langue), _textes.Text("leaderboard.challenge_title", langue), objectif, progression);
        }

        // EmulationStation doit avoir le premier plan AVANT /launch : sa requete ne lance rien
        // elle-meme, elle attend le prochain tour de sa boucle d'interface, qui ne tourne pas
        // quand c'est notre panneau qui a la main. Mesure : plus de deux minutes d'attente.
        // C'est ce que fait deja le lancement depuis le site.
        _modele.RendreLaMain();
        _overlay.RendreLeFocus();

        // Un contest rejoint : la seance de scoring porte le contest, pour que le score certifie
        // lui soit attribue. Elle sera desarmee a la fin de la partie.
        if (contest is not null) ArmerLaSeanceDuContest(contest);

        var reglages = _options.CurrentValue.Leaderboard;
        // Le mode se decide a l'APPUI : l'onglet compte (LIVE & CONTEST = toujours en direct). Un
        // contest garde les reglages du joueur : c'est LiveContest qui le diffuse, pas nous.
        var mode = contest is null
            ? ModeCourant()
            : ModeDuDefiPour(false, reglages.ChallengeShareLive, reglages.ChallengeJoinPolicy ?? "none", _reglesDuJeu.Contains("1cc-multi"));
        _logger.LogInformation("Classement : defi {Mode} ({Libelle}).", mode, LibelleDuMode(mode, _reglesDuJeu));
        if (mode == ModeDuDefi.Prive) progression.Retirer(ProgressionDuLancement.Direct);
        // Le rang en direct du Deck (H-D21) se classe dans le classement de l'onglet regarde a l'appui (1LC, un mode...),
        // sinon la regle principale ; jamais un 1CC MULTI pour un defi seul.
        var classementDuRang = ClassementDuRang();
        _ = Task.Run(async () =>
        {
            try
            {
                // Le menu de jeu d'ES se ferme AVANT tout lancement, diffuse ou non : le defi
                // diffuse lance lui aussi par `/launch` (NetplayLaunch), et sous le menu ES
                // acceptait la demande sans jamais lancer (2026-10-01, defi bloque sur
                // « Lancement de la partie », emulateur jamais apparu).
                await progression.MesurerAsync(ProgressionDuLancement.Menu, FermerLeMenuEsAsync).ConfigureAwait(false);
                // Le coeur de la collection (FBNeo pour un set qu'il connait), avant que le Deck, la diffusion ou ES ne lisent
                // la fiche du jeu (11/11).
                if (_partie is { } partie)
                {
                    await progression.MesurerAsync(ProgressionDuLancement.Coeur, () => partie.ImposerLeCoeurAsync(chemin)).ConfigureAwait(false);
                }
                progression.Finir(ProgressionDuLancement.Coeur);
                if (mode != ModeDuDefi.Prive)
                {
                    // LE DEFI DIFFUSE AVEC LE DECK (essai du user du 08/11 : 1CC LIVE est le reglage par defaut) : le decor se
                    // prepare avant l'hebergement ; le jeu part alors par l'API, netplay de l'hote compris.
                    var avecDeck = await progression.MesurerAsync(ProgressionDuLancement.Deck,
                        () => PreparerLeDeckDuDefiAsync(chemin, classementDuRang)).ConfigureAwait(false);
                    var diffuse = await progression.MesurerAsync(ProgressionDuLancement.Direct,
                        () => DiffuserLeDefiAsync(chemin, mode == ModeDuDefi.Multi ? reglages.ChallengeJoinPolicy : "none", avecDeck, progression)).ConfigureAwait(false);
                    if (diffuse)
                    {
                        // L'hebergement a lance le jeu : par l'API avec le Deck (manettes et lanceur marques), sinon lui-meme.
                        progression.Retirer(ProgressionDuLancement.Manettes);
                        progression.Finir(ProgressionDuLancement.Lanceur);
                        progression.Commencer(ProgressionDuLancement.Jeu);
                        await AttendreLeJeuPuisSEffacerAsync(avecDeck is null ? "defi en direct" : "defi en direct avec le Deck").ConfigureAwait(false);
                        return;
                    }
                    // Diffusion impossible : un defi prive, avec le meme Deck s'il est pret
                    if (avecDeck is not null && LancerLeDefiAvecLeDeck(chemin, avecDeck, [], progression))
                    {
                        progression.Commencer(ProgressionDuLancement.Jeu);
                        await AttendreLeJeuPuisSEffacerAsync("defi avec le Deck").ConfigureAwait(false);
                        return;
                    }
                    if (avecDeck is not null) _deck?.Abandonner("live_launch_failed");
                }
                // LE PLAYERDECK (H-D15, H-D20) : un jeu dont le Deck est retenu part par l'API, avec son decor. L'API d'ES ne
                // prend qu'un chemin de ROM, aucune option : seul un lancement direct porte « -bezel nelfeplay-deck -ratio custom ».
                if (mode == ModeDuDefi.Prive && await LancerAvecLeDeckAsync(chemin, classementDuRang, progression).ConfigureAwait(false))
                {
                    progression.Commencer(ProgressionDuLancement.Jeu);
                    await AttendreLeJeuPuisSEffacerAsync("defi avec le Deck").ConfigureAwait(false);
                    return;
                }
                // Par ES : il calcule ses manettes lui-meme, et le lanceur, c'est sa requete /launch.
                progression.Finir(ProgressionDuLancement.Deck);
                progression.Retirer(ProgressionDuLancement.Manettes);
                progression.Commencer(ProgressionDuLancement.Lanceur);
                EmulatorForeground.FocusEmulationStation();
                using var client = _httpFactory.CreateClient();
                client.BaseAddress = new Uri("http://127.0.0.1:1234");
                client.Timeout = TimeSpan.FromSeconds(10);
                using var corps = new StringContent(chemin, System.Text.Encoding.UTF8, "text/plain");
                // Un defi est une partie NelfePlay, meme lance depuis le systeme du jeu.
                _partie?.AnnoncerLancement("defi");
                using var reponse = await client.PostAsync("/launch", corps).ConfigureAwait(false);
                if (!reponse.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Classement : EmulationStation a refuse le lancement ({Statut}).", (int) reponse.StatusCode);
                    progression.Echouer(ProgressionDuLancement.Lanceur);
                    ecransWs?.Abandonner("lancement refuse par ES");
                    Fermer();
                    return;
                }
                progression.Finir(ProgressionDuLancement.Lanceur);
                progression.Commencer(ProgressionDuLancement.Jeu);
                // Le depart du jeu ferme le panneau par `ui.game.started` ; le filet fait le reste.
                await AttendreLeJeuPuisSEffacerAsync("defi").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Classement : le defi n'a pas demarre.");
                ecransWs?.Abandonner("defi non demarre");
                Fermer();
            }
        });
    }

    /// <summary>
    /// L'ecran de depart du World Scoring (P-D7) : le jeu, le mode, le joueur (record, place), le score a battre (la cible
    /// du cartouche du defi), les regles et l'etat de la certification, d'apres le classement que le panneau montrait.
    /// </summary>
    private void OuvrirLEcranDeDepart(WorldScoringEcransService ecrans, string chemin, string jeu, IReadOnlyList<LeaderboardClient.Ligne> monde,
        LeaderboardSocialClient.Contest? contest, ProgressionDuLancement? progression = null)
    {
        try
        {
            var reglages = _options.CurrentValue.Leaderboard;
            var mode = contest is null
                ? ModeCourant()
                : ModeDuDefiPour(false, reglages.ChallengeShareLive, reglages.ChallengeJoinPolicy ?? "none", _reglesDuJeu.Contains("1cc-multi"));
            var classement = ClassementDuRang();
            var libelle = mode == ModeDuDefi.Multi ? LibelleDuMode(mode, _reglesDuJeu) : classement?.Label ?? LibelleDuMode(ModeDuDefi.Prive, _reglesDuJeu);
            var mienne = monde.FirstOrDefault(l => l.CestMoi);
            var cible = _defi.Objectif().Cible ?? ChallengeHudService.CibleInitiale(monde);
            string? fanart = null;
            try
            {
                fanart = RetroBat.Api.Media.MediaDuGamelist.Resoudre(chemin, "fanart", "image")
                    ?? RetroBat.Api.Media.MediaDuGamelist.Resoudre(chemin, "screenshot", "image");
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "World Scoring : fanart introuvable pour {Chemin}.", chemin);
            }

            var depart = new DepartDuScore(
                DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                jeu,
                fanart,
                libelle,
                mode != ModeDuDefi.Prive,
                (mienne?.Joueur is { Length: > 0 } nom ? nom : _context.PlayerPseudo) ?? "",
                mienne?.Pays ?? "",
                mienne?.Valeur,
                mienne?.Rang,
                monde.Count,
                cible is null ? null : new CibleDuScore(cible.Rang, cible.Joueur, cible.Pays, cible.Valeur, cible.CestMoi));
            ecrans.Ouvrir(depart, monde, classement?.Ruleset ?? _reglePrincipale, Glyphe(SlotValider), Glyphe(SlotAnnuler),
                rejouer: contest is null ? () => Defier() : null, progression: progression);
        }
        catch (Exception ex)
        {
            // Jamais d'ecran plutot qu'un defi qui ne part pas : la boite d'attente d'avant.
            _logger.LogWarning(ex, "World Scoring : ecran de depart impossible, la boite d'attente le remplace.");
            ecrans.Abandonner("ecran de depart impossible");
            _overlay.Attendre(_textes.Text("leaderboard.starting_game", Langue()), _textes.Text("leaderboard.challenge_title", Langue()), progression: progression);
        }
    }

    /// <summary>
    /// LE DEFI AVEC LE PLAYERDECK. Vrai si le jeu est parti, decor pose ; faux pour tout le reste (jeu sans Deck, Deck
    /// retire par le joueur, decor impossible, lancement non resolu) : le defi part alors par ES, comme avant, et le Deck du
    /// lancement (Off, ou dessine en entier dans sa fenetre) reste rattache a la partie.
    ///
    /// Le lancement direct refait ce qu'ES aurait fait (systeme, emulateur et coeur du jeu, ceux que World Scoring impose a
    /// la fiche ; manettes calculees comme ES), sans le crochet de depart d'ES : les cles qui font refuser un score
    /// (rembobinage, run-ahead, sauvegarde auto), qu'il reposait, partent donc en arguments, comme pour le MULTIPLAYER.
    /// Le decor et le cadre sont des reglages d'affichage : ni l'empreinte des options du coeur, ni le .MEM, ni le coeur,
    /// ni le contenu ne changent ; le prevol et le passeport sont les memes.
    /// </summary>
    private async Task<bool> LancerAvecLeDeckAsync(string chemin, Deck.DeckRankBoard? classementDuRang, ProgressionDuLancement? progression = null)
    {
        var avecDeck = progression is null
            ? await PreparerLeDeckDuDefiAsync(chemin, classementDuRang).ConfigureAwait(false)
            : await progression.MesurerAsync(ProgressionDuLancement.Deck, () => PreparerLeDeckDuDefiAsync(chemin, classementDuRang)).ConfigureAwait(false);
        if (avecDeck is null) return false;
        if (LancerLeDefiAvecLeDeck(chemin, avecDeck, [], progression)) return true;
        // Le jeu part par ES, sans decor : le Deck ne doit pas s'y croire pose (charte du 08/11)
        _deck?.Abandonner("direct_launch_failed");
        return false;
    }

    /// <summary>Un defi pret a partir avec son decor : le lancement d'ES resolu et le Deck pose.</summary>
    internal sealed record DefiAvecDeck(RetroBat.Api.Netplay.EsLaunchArguments.Resolution Resolution, Deck.DeckLancement Deck);

    /// <summary>
    /// Le Deck du defi, decor pose ; null pour tout le reste (jeu sans Deck, Off, decor impossible, lancement non resolu) : le
    /// defi part alors comme avant, par ES.
    /// </summary>
    private async Task<DefiAvecDeck?> PreparerLeDeckDuDefiAsync(string chemin, Deck.DeckRankBoard? classementDuRang)
    {
        if (_deck is null) return null;
        try
        {
            var resolution = await _hote.ResoudreLancementAsync(chemin).ConfigureAwait(false);
            if (resolution is null) return null;
            // Les ecrans du World Scoring dessines par l'API (P-D7) : le Deck s'efface devant eux (Cards = api).
            var deck = _deck.Preparer(Deck.DeckModes.WorldScoring, resolution.Systeme, chemin, classement: classementDuRang,
                cartes: _ecransWs is { Actifs: true } ? Deck.DeckCartes.Api : Deck.DeckCartes.Deck);
            return deck.Status == "posed" && deck.Arguments.Count > 0 ? new DefiAvecDeck(resolution, deck) : null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Classement : Deck du defi non prepare, il part par ES.");
            return null;
        }
    }

    /// <summary>
    /// Lance le defi par l'API, decor du Deck compris ; <paramref name="netplay"/> : les arguments de l'hote d'un defi diffuse
    /// (vide pour un defi prive). Rend vrai si le lanceur est parti.
    /// </summary>
    private bool LancerLeDefiAvecLeDeck(string chemin, DefiAvecDeck defi, IReadOnlyList<string> netplay, ProgressionDuLancement? progression = null)
    {
        try
        {
            var (resolution, deck) = (defi.Resolution, defi.Deck);
            string Manettes() => RetroBat.Api.Netplay.EsManettes.PourLancer(_logger).Arguments;
            var manettes = progression is null ? Manettes() : progression.Mesurer(ProgressionDuLancement.Manettes, Manettes);
            progression?.Commencer(ProgressionDuLancement.Lanceur);
            // RETROACHIEVEMENTS VISIBLES EN WORLD SCORING (14/11) : un joueur qui a RetroAchievements garde ses succes, le reste des
            // notifications de RetroArch est coupe ; un defi diffuse (netplay de l'hote) garde tout coupe, comme l'option d'ES
            // « NOTIFICATIONS EN WORLD SCORING » a « TOUT MASQUER » (14/11).
            var succes = GarderLesSuccesDuDefi(netplay, resolution.Systeme, chemin);
            var arguments = ArgumentsDuDefiAvecLeDeck(manettes, resolution, chemin, deck.Arguments, netplay, succes,
                flash: succes && Infrastructure.NotificationsWorldScoringPreference.FlashDuRecord());
            if (arguments is null) return false;
            if (succes) Infrastructure.NotificationsRetroArch.NoterAvantLesSucces(_logger);

            // ES ne sait pas qu'un jeu tourne : sa musique se tait jusqu'a la fin du jeu (SonDEmulationStation la rend ensuite)
            _sonDEs?.Couper();
            _partie?.AnnoncerLancement("defi");
            // Le BIOS que FBNeo exige et qui manque (Rainbow Islands : cchip.zip) : le joueur est prevenu, le lancement part quand meme.
            _biosFbneo?.Verifier(chemin);
            var lanceur = Infrastructure.LancementDirect.Lancer(arguments, resolution.Systeme, chemin, _context, _bus, _logger);
            if (lanceur is null)
            {
                _sonDEs?.Rendre();
                return false;
            }

            // ES dessine son menu derriere le jeu (il ne sait pas qu'un jeu tourne) : le jeu passe devant, comme un speedrun
            // (mesure du 01/11 : 41-43 images/s sans, 52-55 avec), et ES retrouve sa priorite quand le lanceur rend la main.
            if (_priorites is { } p)
            {
                _ = p.DonnerLaMainAuJeuAsync(CancellationToken.None);
                _ = Task.Run(async () =>
                {
                    try { await lanceur.WaitForExitAsync().ConfigureAwait(false); } catch (Exception) { /* parti */ }
                    p.RendreLaMain();
                });
            }
            // LE DECK DANS LE DIRECT YOUTUBE (H-D28) : seul un defi diffuse (hote netplay) le montre dans le direct
            if (netplay.Count > 0) _deck?.MarquerLeDirect();
            _logger.LogInformation("Classement : defi lance avec le Deck {Deck} ({Systeme}, {Emulateur}, {Coeur}{Netplay}).",
                deck.DeckId, resolution.Systeme, resolution.Emulateur, resolution.Coeur, netplay.Count > 0 ? ", hote netplay" : "");
            progression?.Finir(ProgressionDuLancement.Lanceur);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Classement : defi avec le Deck non lance, il part par ES.");
            return false;
        }
    }

    /// <summary>
    /// La ligne du lanceur d'un defi avec le Deck : systeme, emulateur et coeur que World Scoring impose a la fiche, manettes
    /// comme ES, decor du Deck, fonctions qui feraient refuser le score coupees, et le netplay de l'hote s'il est diffuse. Pur.
    /// </summary>
    internal static string? ArgumentsDuDefiAvecLeDeck(string manettes, RetroBat.Api.Netplay.EsLaunchArguments.Resolution resolution, string chemin,
        IReadOnlyList<string> argumentsDuDeck, IReadOnlyList<string> netplay, bool succes = false, bool flash = false)
        => RetroBat.Api.Controllers.CommandsController.ArgumentsDuLanceur(manettes, resolution.Systeme, resolution.Emulateur,
            resolution.Coeur.Length > 0 ? resolution.Coeur : null, chemin, retroAchievements: null,
            (succes
                ? Infrastructure.NotificationsRetroArch.AjouterSaufSucces(argumentsDuDeck, flash)
                : Infrastructure.NotificationsRetroArch.Ajouter(argumentsDuDeck)).Concat(FonctionsNeutraliseesDuDefi).Concat(netplay));

    /// <summary>
    /// Le defi garde-t-il les succes de RetroAchievements ? Defi prive (pas de netplay de l'hote), joueur RetroAchievements et
    /// option d'ES « NOTIFICATIONS EN WORLD SCORING » hors « TOUT MASQUER ». <paramref name="esSettings"/> : couture des essais.
    /// </summary>
    internal static bool GarderLesSuccesDuDefi(IReadOnlyList<string> netplay, string systeme, string chemin, string? esSettings = null)
        => netplay.Count == 0 && Infrastructure.NotificationsRetroArch.GarderLesSucces(systeme, chemin, esSettings);

    /// <summary>Le classement du rang en direct : la regle de l'onglet regarde (hors 1CC MULTI), sinon la regle principale.</summary>
    private Deck.DeckRankBoard? ClassementDuRang()
    {
        if (_romGroup.Length == 0) return null;
        var regle = RegleDeLaVue(_modele.VueCourante) is { } r && FamilleEtMode(r).Famille != "1cc-multi" ? r : _reglePrincipale;
        return Deck.DeckRankBoard.DuJeu(_romGroup, regle, _reglesDuJeu);
    }

    /// <summary>Les fonctions du frontend qui feraient refuser le score, coupees pour ce lancement (meme liste que les reglages certifies).</summary>
    internal static readonly IReadOnlyList<string> FonctionsNeutraliseesDuDefi = ["-rewind", "0", "-runahead", "0", "-autosave", "0"];

    /// <summary>
    /// Rejoindre la ligne choisie. Un DIRECT passe par le service d'invite deja eprouve depuis
    /// le site : la plateforme dit ce que l'hote autorise (jouer, ou seulement regarder). Un
    /// CONTEST lance le jeu, comme « Defier ».
    /// </summary>
    private void Rejoindre(bool regarder)
    {
        LeaderboardSocialClient.Direct? direct;
        LeaderboardSocialClient.Contest? contest;
        lock (_gate)
        {
            direct = _modele.Ligne < _directs.Count ? _directs[_modele.Ligne] : null;
            contest = direct is null ? _contests.ElementAtOrDefault(_modele.Ligne - _directs.Count) : null;
        }
        if (contest is not null)
        {
            if (regarder) return;   // X sur un contest : rien a regarder
            _logger.LogInformation("Classement : contest {Contest} rejoint sur {Jeu}.", contest.Id, _jeuAffiche);
            Defier(contest);
            return;
        }
        if (direct is null) return;
        if (string.Equals(direct.Type, "react", StringComparison.Ordinal)) return;   // pas de netplay : rien a rejoindre
        // A sur une ligne ou l'on ne peut pas jouer : on regarde, un appui fait toujours quelque chose.
        if (!regarder && !Joignabilite(direct).Joignable) regarder = true;

        _logger.LogInformation("Classement : {Geste} le direct de {Joueur} ({Session}).", regarder ? "regarder" : "rejoindre en joueur", direct.Pseudo, direct.Session);
        // La barre sous la boite (13/11) : le menu ferme, la session rejointe, puis le jeu.
        var progression = ProgressionDuLancement.RejoindreUnDirect("direct-" + direct.Session);
        _overlay.Attendre(_textes.Text("leaderboard.starting_game", Langue()), progression: progression);
        _ = Task.Run(async () =>
        {
            try
            {
                // Meme raison que pour un defi : l'invite lance par `/launch`, qui attend sous le menu.
                await progression.MesurerAsync(ProgressionDuLancement.Menu, FermerLeMenuEsAsync).ConfigureAwait(false);
                progression.Commencer(ProgressionDuLancement.Session);
                var echec = await _invite.RejoindreAsync(direct.Session, hote: direct.Pseudo.Length > 0 ? direct.Pseudo : direct.Poignee, regarderSeulement: regarder).ConfigureAwait(false);
                if (echec != RetroBat.Api.Netplay.NetplayGuestService.Echec.Aucun)
                {
                    progression.Echouer(ProgressionDuLancement.Session);
                    _logger.LogWarning("Classement : impossible de rejoindre ({Raison}).", echec);
                    Fermer();
                    return;
                }
                progression.Finir(ProgressionDuLancement.Session);
                progression.Commencer(ProgressionDuLancement.Jeu);
                await AttendreLeJeuPuisSEffacerAsync("direct rejoint").ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Classement : le direct n'a pas pu etre rejoint.");
                Fermer();
            }
        });
    }

    /// <summary>
    /// Ferme le menu de jeu d'ES : ES au premier plan, puis « retour » par le controleur ES
    /// d'APIExpose. Sans cela `/launch` attend : ES ne fait avancer que le sommet de sa pile
    /// d'interface, et la transition de lancement reste figee sous le menu.
    ///
    /// « Retour » est envoye SANS CONDITION. Mesurer la duree de l'appui pour savoir si le menu
    /// s'est ouvert s'est revele faux a l'essai : ES cumule le temps de SES images (une image
    /// lente compte pour beaucoup) et franchit ses 1000 ms avant notre horloge. Or c'est sans
    /// risque pour le lancement : `/launch` part de n'importe quelle vue d'ES, la vue restant
    /// au bas de la pile ; un « retour » de trop fait seulement remonter ES d'un cran.
    /// </summary>
    private async Task FermerLeMenuEsAsync()
    {
        EmulatorForeground.FocusEmulationStation();
        await Task.Delay(150).ConfigureAwait(false);
        var resultat = await _es.TapAsync(new EsControllerTapRequest { Input = "back" }, CancellationToken.None).ConfigureAwait(false);
        _logger.LogInformation("Classement : « retour » envoye a ES avant le lancement ({Resultat} ; appui mesure {Mesure}).",
            resultat.Success ? "ok" : resultat.Reason, _menuEsConnu ? (_menuEsOuvert ? ">= 1000 ms" : "< 1000 ms") : "inconnu");
        _menuEsOuvert = false;
        // Laisser ES retirer le menu de sa pile avant de poster le lancement.
        await Task.Delay(300).ConfigureAwait(false);
    }

    /// <summary>
    /// Arme la seance de scoring pour un contest : code joueur du compte lie, monde (« stream »
    /// pour un contest de streamer, « station » pour une manche de salle), chaine, contest. Sans
    /// code joueur ou sans cle certifiee, on ne pretend rien : le defi se joue, non attribue.
    /// </summary>
    private void ArmerLaSeanceDuContest(LeaderboardSocialClient.Contest contest)
    {
        var code = _agent.Status.PlayerCode;
        if (string.IsNullOrWhiteSpace(code) || contest.CleCertifiee.Length == 0)
        {
            _logger.LogWarning("Classement : contest {Contest} non attribuable (code joueur {Code}, cle certifiee {Cle}).",
                contest.Id, string.IsNullOrWhiteSpace(code) ? "absent" : "present", contest.CleCertifiee.Length == 0 ? "absente" : "presente");
            return;
        }
        var actuelle = _session.Get();
        var monde = contest.Genre == "stream" ? "stream" : "station";
        _session.Set(code, actuelle?.VenueName, actuelle?.VenueCity, monde,
            contest.Genre == "stream" ? contest.Hote : actuelle?.Channel, contest.CleCertifiee, Langue());
        _seanceArmeeParLeDefi = true;
        _logger.LogInformation("Classement : seance armee pour le contest {Contest} ({Monde}).", contest.CleCertifiee, monde);
    }

    /// <summary>
    /// Diffuse le defi comme un direct : annonce sur la plateforme (route agent), puis
    /// hebergement netplay, le chemin du site quand on coche « Diffuser en live ». Rend faux si
    /// la diffusion n'a pas pu se faire : le defi se lance alors normalement.
    /// </summary>
    private async Task<bool> DiffuserLeDefiAsync(string chemin, string politique, DefiAvecDeck? avecDeck = null, ProgressionDuLancement? progression = null)
    {
        var join = politique is "followed" or "everyone" ? politique : "none";
        try
        {
            var credential = _machine.GetCredential();
            if (string.IsNullOrEmpty(credential)) return false;
            using var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
            using var corps = new StringContent(
                JsonSerializer.Serialize(new { game = _romGroup, system = _systemeAffiche, join }),
                System.Text.Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/live/announce", corps).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                _logger.LogWarning("Classement : direct du defi non annonce ({Statut}), defi joue sans diffusion.", (int) reponse.StatusCode);
                return false;
            }
            _directAnnonceParLeDefi = true;
            var echec = await _hote.HebergerAsync(chemin, _agent.Status.Pseudo ?? "", join != "none",
                lancementDirect: avecDeck is null ? null : netplay => LancerLeDefiAvecLeDeck(chemin, avecDeck, netplay, progression)).ConfigureAwait(false);
            if (echec != RetroBat.Api.Netplay.NetplayHostService.Echec.Aucun)
            {
                _logger.LogWarning("Classement : hebergement du defi impossible ({Raison}), defi joue sans diffusion.", echec);
                await RetirerLeDirectAsync().ConfigureAwait(false);
                return false;
            }
            _logger.LogInformation("Classement : defi diffuse en direct (qui peut rejoindre : {Politique}).", join);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Classement : diffusion du defi impossible.");
            return false;
        }
    }

    private async Task RetirerLeDirectAsync()
    {
        if (!_directAnnonceParLeDefi) return;
        _directAnnonceParLeDefi = false;
        try
        {
            var credential = _machine.GetCredential();
            if (string.IsNullOrEmpty(credential)) return;
            using var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
            using var vide = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var _ = await client.PostAsync("/api/v1/agent/live/withdraw", vide).ConfigureAwait(false);
            _logger.LogInformation("Classement : direct du defi retire.");
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Classement : retrait du direct impossible."); }
    }

    /// <summary>Suivre ou ne plus suivre le joueur de la ligne choisie.</summary>
    private void BasculerLeSuivi()
    {
        var ligne = LignesDeLaVue().ElementAtOrDefault(_modele.Ligne);
        if (ligne?.Poignee is not { Length: > 0 } poignee)
        {
            _logger.LogDebug("Classement : cette ligne n'a pas de joueur a suivre.");
            return;
        }
        _ = Task.Run(async () =>
        {
            var suivi = await _social.BasculerLeSuiviAsync(poignee).ConfigureAwait(false);
            _overlay.PoserLesSuivis(_social.Suivis);
            _logger.LogInformation("Classement : {Joueur} {Etat}.", ligne.Joueur, suivi ? "suivi" : "plus suivi");
            Rafraichir();
        });
    }

    private void Agir()
    {
        if (_modele.VueCourante == LeaderboardPanelModel.Vue.LiveEtContest)
        {
            Rejoindre(regarder: false);
            return;
        }
        var ligne = LignesDeLaVue().ElementAtOrDefault(_modele.Ligne);
        if (ligne?.ReplayId is not { Length: > 0 } replay)
        {
            return;
        }
        // Le replay se lance par le moteur, jamais par une ligne de commande recomposee : c'est
        // lui qui verifie l'identite de la ROM et qui va chercher l'objet s'il manque.
        _logger.LogInformation("Classement : lecture du replay {Replay} demandee.", replay);
        // La boite « WORKING… » d'ES, le temps que l'emulateur demarre : sans elle, le panneau
        // disparait et rien ne se passe pendant plusieurs secondes, ce qui se lit comme une panne.
        // La barre sous la boite (13/11) : la seance du spectateur, la preparation du replay, le jeu.
        var progression = ProgressionDuLancement.RegarderUnReplay("replay-" + replay);
        _overlay.Attendre(_textes.Text("leaderboard.launching", Langue()), progression: progression);
        _replayLance = replay;
        // L'onglet 1LC lit le replay jusqu'a la premiere vie perdue (2026-10-09).
        var regle = RegleDeLaVue(_modele.VueCourante);
        _ = Task.Run(async () =>
        {
            try
            {
                await progression.MesurerAsync(ProgressionDuLancement.Spectateur, () => OuvrirLaSeanceDuSpectateurAsync(replay)).ConfigureAwait(false);
                progression.Commencer(ProgressionDuLancement.Replay);
                var lecture = await _playback.PlayAsync(replay, CancellationToken.None, regle).ConfigureAwait(false);
                // Un replay a recopier d'abord se prepare encore en arriere-plan : l'etape reste en cours jusqu'au jeu.
                if (!lecture.Accepted)
                {
                    progression.Echouer(ProgressionDuLancement.Replay);
                }
                else if (!string.Equals(lecture.State, nameof(RetroBat.Api.Replay.Models.ReplayPlaybackState.Replicating), StringComparison.OrdinalIgnoreCase))
                {
                    progression.Finir(ProgressionDuLancement.Replay);
                    progression.Commencer(ProgressionDuLancement.Jeu);
                }
                // Le filet : si le lecteur n'a rien lance en 45 s, la boite ne reste pas, et
                // ES reprend la main (il n'y a pas d'emulateur a qui la disputer).
                await Task.Delay(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
                if (_overlay.EnAttente && !EmulatorForeground.EmulateurDeJeuTourne())
                {
                    _replayLance = "";
                    Fermer();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Classement : le replay {Replay} n'a pas demarre.", replay);
                _replayLance = "";
                Fermer();
            }
        });
    }

    /// <summary>
    /// LE JEU EST LA, LA BOITE S'EN VA. La boite « Lancement de la partie » ne se fermait que sur
    /// `ui.game.started` ; son filet, 45 s plus tard, ne la fermait que si AUCUN emulateur ne
    /// tournait. Un jeu lance sans que l'evenement arrive laissait donc la boite au premier plan,
    /// par-dessus la partie, pour toujours (signale le 2026-09-30 sur un defi). On guette
    /// l'emulateur : des qu'il est la, la boite s'efface, evenement ou pas. Sans emulateur au bout
    /// de 60 s, on ferme tout, comme avant.
    /// </summary>
    private async Task AttendreLeJeuPuisSEffacerAsync(string quoi)
    {
        var limite = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < limite && _overlay.EnAttente)
        {
            if (EmulatorForeground.EmulateurDeJeuTourne())
            {
                // La fenetre suit son processus, et `ui.game.started` a pu fermer entre-temps.
                await Task.Delay(1500).ConfigureAwait(false);
                if (_overlay.EnAttente)
                {
                    _modele.Fermer();
                    _overlay.FermerPourLeJeu();
                    _logger.LogInformation("Classement : {Quoi}, le jeu est la sans « partie commencee » d'ES : la boite d'attente s'efface.", quoi);
                }
                return;
            }
            await Task.Delay(500).ConfigureAwait(false);
        }

        if (_overlay.EnAttente)
        {
            _logger.LogWarning("Classement : {Quoi}, aucun jeu apres 60 s : la boite d'attente se ferme.", quoi);
            Fermer();
        }
    }

    /// <summary>La boite d'attente reste jusqu'a ce que l'emulateur soit la, puis on s'efface.</summary>
    private async Task SEffacerQuandLEmulateurEstLaAsync()
    {
        var limite = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < limite && !EmulatorForeground.EmulateurDeJeuTourne())
        {
            await Task.Delay(250).ConfigureAwait(false);
        }
        // Un instant de plus : la fenetre de l'emulateur suit son processus.
        await Task.Delay(1200).ConfigureAwait(false);
        _modele.Fermer();
        _overlay.FermerPourLeJeu();
        _logger.LogInformation("Classement : replay a l'ecran, le panneau s'efface.");
    }

    /// <summary>Apres la lecture, EmulationStation reprend la main : son menu est reste ouvert.</summary>
    private async Task RendreEsApresLeReplayAsync()
    {
        var limite = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < limite && EmulatorForeground.EmulateurDeJeuTourne())
        {
            await Task.Delay(300).ConfigureAwait(false);
        }
        _modele.Fermer();
        _overlay.FermerPourLeJeu();
        for (var essai = 0; essai < 4; essai++)
        {
            if (EmulatorForeground.FocusEmulationStation()) { _logger.LogInformation("Classement : replay termine, EmulationStation reprend la main."); return; }
            await Task.Delay(400).ConfigureAwait(false);
        }
        _logger.LogWarning("Classement : replay termine, EmulationStation n'a pas repris le premier plan.");
    }

    /// <summary>
    /// Le spectateur d'un replay lance ICI, c'est le compte lie a la borne. La plateforme lui
    /// emet un jeton opaque (comme pour un direct) ; sans compte lie, la seance s'ouvre sans
    /// spectateur et les reactions ne sont pas retenues, ce qui est la regle.
    /// </summary>
    private async Task OuvrirLaSeanceDuSpectateurAsync(string replayId)
    {
        string? jeton = null;
        try
        {
            var credential = _machine.GetCredential();
            if (!string.IsNullOrEmpty(credential))
            {
                var client = _httpFactory.CreateClient();
                client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
                client.Timeout = TimeSpan.FromSeconds(6);
                client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
                using var reponse = await client.GetAsync($"/api/v1/agent/replay/{Uri.EscapeDataString(replayId)}/viewer").ConfigureAwait(false);
                if (reponse.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await reponse.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (doc.RootElement.TryGetProperty("viewer", out var v) && v.ValueKind == JsonValueKind.String) jeton = v.GetString();
                }
                else
                {
                    _logger.LogInformation("Classement : pas de spectateur pour ce replay ({Statut}) ; les reactions ne seront pas retenues.", (int) reponse.StatusCode);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : jeton de spectateur indisponible.");
        }
        _viewer.Open(jeton);
    }

    private IReadOnlyList<LeaderboardClient.Ligne> LignesDeLaVue()
    {
        lock (_gate)
        {
            if (_modele.VueCourante == LeaderboardPanelModel.Vue.LiveEtContest) return Array.Empty<LeaderboardClient.Ligne>();
            if (_modele.VueCourante == LeaderboardPanelModel.Vue.MesRecords) return _mesParties;
            if (LeaderboardPanelModel.EstUneRegle(_modele.VueCourante))
            {
                return _autresMondes.TryGetValue(_modele.VueCourante, out var autre) ? autre.Lignes : Array.Empty<LeaderboardClient.Ligne>();
            }
            return LeaderboardClient.Tailler(_monde, _modele.VueCourante, _maVille, _monPays, _maSalle);
        }
    }

    private void Rafraichir() => _overlay.Montrer(Composer());

    private LeaderboardOverlayService.Contenu Composer()
    {
        var lignes = LignesDeLaVue();
        var surLeLive = _modele.VueCourante == LeaderboardPanelModel.Vue.LiveEtContest;
        var evenements = surLeLive ? Evenements(Langue()) : null;
        _modele.PoserLesLignes(surLeLive ? evenements!.Count : lignes.Count);
        string etat;
        IReadOnlyDictionary<string, int> rangsPrecedents;
        IReadOnlyList<LeaderboardClient.Ligne> lignesDeMaPlace;
        lock (_gate)
        {
            var vue = _modele.VueCourante;
            var mesRecords = vue == LeaderboardPanelModel.Vue.MesRecords;
            // MES RECORDS n'attend que le chargement : ses lignes sont sur le disque, et une liste
            // vide doit le DIRE plutot que laisser un panneau muet.
            var etatDeLaVue = mesRecords ? (_mesParties.Count > 0 ? LeaderboardClient.EtatOk : _etatDuMonde.Length == 0 ? "" : LeaderboardClient.EtatAucunScore)
                : !LeaderboardPanelModel.EstUneRegle(vue) ? _etatDuMonde
                : _autresMondes.TryGetValue(vue, out var autre) ? autre.Etat : "";
            etat = etatDeLaVue.Length == 0
                ? ""
                : lignes.Count > 0 ? LeaderboardClient.EtatOk : etatDeLaVue;
            // Pas de fleches de mouvement sur ses propres parties : leur rang est leur ordre.
            rangsPrecedents = mesRecords ? new Dictionary<string, int>()
                : !LeaderboardPanelModel.EstUneRegle(vue) ? _rangsPrecedents
                : _rangsDesAutres.TryGetValue(vue, out var rangs) ? rangs : new Dictionary<string, int>();
            // « Ma place » reste celle du MONDE sur MES RECORDS : la place parmi ses propres
            // parties ne dirait rien.
            lignesDeMaPlace = mesRecords ? _monde : lignes;
        }
        var langue = Langue();
        var chezNous = _modele.Etat == LeaderboardPanelModel.Foyer.Panneau;
        var ligne = lignes.Count > 0 ? lignes[Math.Clamp(_modele.Ligne, 0, lignes.Count - 1)] : null;
        return new LeaderboardOverlayService.Contenu(
            _jeuAffiche,
            NomsDesOnglets(_modele.Onglets, v => _textes.Text(Cle(v), langue)),
            _modele.IndexOnglet,
            lignes,
            _modele.Ligne,
            Message(etat, langue),
            _modele.SurLaPorte,
            chezNous,
            Aides(chezNous, langue),
            ActionsDeLaLigne(ligne, langue),
            // ES montre deja le logo du jeu en tete de son menu : notre titre dit ce que NOUS
            // sommes, comme « SCRAPER » ou « CONTENT DOWNLOADER » en tete des menus d'ES.
            _textes.Text("leaderboard.help.open", langue),
            _textes.Text("leaderboard.help.replay", langue),
            _textes.Text("leaderboard.group.podium", langue),
            _textes.Text("leaderboard.group.ranking", langue),
            new[]
            {
                _textes.Text("leaderboard.podium.first", langue),
                _textes.Text("leaderboard.podium.second", langue),
                _textes.Text("leaderboard.podium.third", langue),
            },
            _textes.Text("leaderboard.challenge", langue),
            MaPlace(lignesDeMaPlace, langue),
            _textes.Text("leaderboard.follow", langue),
            _textes.Text("leaderboard.following", langue),
            ligne?.Poignee is { Length: > 0 } p && _social.Suit(p),
            Glyphe(SlotDeLIdentite("y")),
            Glyphe(SlotDeLIdentite("x")),
            evenements,
            _textes.Text("leaderboard.join", langue),
            Glyphe(SlotValider),
            ReplaysEnPreparation: _replaysEnPreparation,
            RangsPrecedents: rangsPrecedents,
            // LE PSEUDO VIENT DU COMPTE APPAIRE, PAS DU CLASSEMENT.
            //
            // Premiere version : je le prenais sur NOTRE ligne du classement. Il ne s'affichait
            // donc que si le joueur figurait deja dans le tableau -- c'est-a-dire jamais, au
            // moment ou on en a le plus besoin. Le contexte porte le pseudo du compte depuis
            // l'appairage, quel que soit le classement.
            Pseudo: _context.PlayerPseudo ?? "",
            EnLigne: RetroBat.Api.Infrastructure.LiaisonNelfePlay.EnLigne,
            DefierMode: LibelleDuMode(ModeCourant(), _reglesDuJeu),
            // Ses propres parties ne forment pas un podium (decision user 2026-10-03).
            SansPodium: _modele.VueCourante == LeaderboardPanelModel.Vue.MesRecords,
            Pastilles: _modele.Onglets.Select(PastilleDeLOnglet).ToList())
        {
            NativeRom = _romDuPanneau,
            NativeKeys = new(Glyphe(SlotValider), Glyphe(SlotAnnuler), Glyphe(SlotDeLIdentite("x")),
                Glyphe(SlotDeLIdentite("y")), Glyphe(SlotDeLIdentite("l")), Glyphe(SlotDeLIdentite("r")))
        };
    }

    /// <summary>
    /// UN ONGLET PAR AUTRE REGLE DU JEU (2026-10-02), juste avant « Monde » : 1CC MULTI, 1LC, et
    /// depuis le 2026-10-06 les MODES (1CC-PU, 1CC MULTI-S...). Rangees par famille, de gauche a
    /// droite : 1LC, le 1CC MULTI (ses modes, puis lui), puis les modes de la regle principale,
    /// contre Monde qui est leur famille. Chacune prend une place de la rangee dans cet ordre ;
    /// plus de regles que de places, on garde les plus proches de Monde. Pur : il se teste sans
    /// panneau.
    /// </summary>
    internal static IReadOnlyList<(LeaderboardPanelModel.Vue Vue, string Regle)> OngletsDeRegle(IReadOnlyList<string> regles, string principale)
    {
        var famillePrincipale = FamilleEtMode(principale).Famille;
        var autres = regles
            .Where(r => r.Length > 0 && !string.Equals(r, principale, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select((regle, ordre) => (Regle: regle, Ordre: ordre, Lue: FamilleEtMode(regle)))
            .OrderBy(x => x.Lue.Famille == famillePrincipale ? int.MaxValue : RangDeFamille(x.Lue.Famille))
            .ThenBy(x => x.Lue.Mode.Length == 0 ? 1 : 0)
            .ThenBy(x => x.Ordre)
            .Select(x => x.Regle)
            .ToList();
        var places = LeaderboardPanelModel.PlacesDeRegle;
        return autres.Skip(Math.Max(0, autres.Count - places.Count))
            .Select((regle, i) => (places[i], regle))
            .ToList();
    }

    /// <summary>Les familles de regles, la plus longue d'abord : « 1cc-multi-super » est un 1CC MULTI.</summary>
    private static readonly string[] Familles = { "1cc-multi", "1cc", "1lc" };

    /// <summary>
    /// La famille et le mode d'une regle : « 1cc-multi-power-up » donne (1cc-multi, power-up),
    /// « 1cc » donne (1cc, vide). Une regle inconnue est sa propre famille, sans mode.
    /// </summary>
    internal static (string Famille, string Mode) FamilleEtMode(string regle)
    {
        var r = regle.Trim().ToLowerInvariant();
        foreach (var famille in Familles)
        {
            if (r == famille) return (famille, "");
            if (r.StartsWith(famille + "-", StringComparison.Ordinal)) return (famille, r[(famille.Length + 1)..]);
        }
        return (r, "");
    }

    /// <summary>Le rang d'une famille dans la rangee, de gauche a droite (la principale va contre Monde).</summary>
    private static int RangDeFamille(string famille) => famille switch
    {
        "1lc" => 1,
        "1cc-multi" => 2,
        "1cc" => 3,
        _ => 0,
    };

    /// <summary>La regle d'un onglet de regle ; null pour les onglets ordinaires.</summary>
    private string? RegleDeLaVue(LeaderboardPanelModel.Vue vue)
    {
        foreach (var (place, regle) in _ongletsDeRegle)
        {
            if (place == vue) return regle;
        }
        return null;
    }

    /// <summary>
    /// Le code d'une regle tel qu'on l'ecrit partout : « 1CC MULTI ». Jamais traduit. UN MODE NE
    /// GARDE QUE SES INITIALES (demande user 2026-10-06), pour tenir dans la rangee : 1cc-power-up
    /// s'ecrit « 1CC-PU », 1cc-multi-super « 1CC MULTI-S ». Deux modes du jeu aux memes initiales
    /// gardent chacun leur nom entier : deux pastilles pareilles ne diraient plus rien.
    /// </summary>
    /// <summary>
    /// Le nom de chaque onglet. Un onglet de regle n'a que sa pastille ; AU-DELA DE DEUX MODES
    /// AFFICHES (la pastille de Monde comprise), Monde ne garde lui aussi que la sienne (« 1CC ») :
    /// son nom « WORLD » prenait la place qui manquait a la rangee (demande user 2026-10-07).
    /// </summary>
    internal static IReadOnlyList<string> NomsDesOnglets(IReadOnlyList<LeaderboardPanelModel.Vue> onglets, Func<LeaderboardPanelModel.Vue, string> nom)
    {
        var modesAffiches = onglets.Count(LeaderboardPanelModel.EstUneRegle) + 1;
        return onglets
            .Select(v => LeaderboardPanelModel.EstUneRegle(v) || (v == LeaderboardPanelModel.Vue.Monde && modesAffiches > 2) ? "" : nom(v))
            .ToList();
    }

    internal static string LibelleDeRegle(string regle, IReadOnlyList<string>? reglesDuJeu = null)
    {
        var (famille, mode) = FamilleEtMode(regle);
        var libelle = famille.Replace('-', ' ').ToUpperInvariant();
        if (mode.Length == 0) return libelle;
        var initiales = Initiales(mode);
        var ambigu = (reglesDuJeu ?? Array.Empty<string>())
            .Select(r => FamilleEtMode(r).Mode)
            .Any(m => m.Length > 0 && m != mode && Initiales(m) == initiales);
        return libelle + "-" + (ambigu ? mode.ToUpperInvariant() : initiales);
    }

    /// <summary>« power-up » donne « PU » : la premiere lettre de chaque mot.</summary>
    private static string Initiales(string mode)
        => string.Concat(mode.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(mot => char.ToUpperInvariant(mot[0])));

    /// <summary>
    /// La pastille d'un onglet : la regle, dans un petit cadre arrondi (demande user 2026-10-02).
    /// « Monde » porte celle de la regle principale, seulement quand un onglet d'une autre regle
    /// est affiche ; sinon le panneau garde ses onglets d'avant.
    /// </summary>
    private string PastilleDeLOnglet(LeaderboardPanelModel.Vue vue)
    {
        if (RegleDeLaVue(vue) is { } regle) return LibelleDeRegle(regle, _reglesDuJeu);
        if (vue == LeaderboardPanelModel.Vue.Monde && _reglePrincipale.Length > 0
            && _modele.Onglets.Any(LeaderboardPanelModel.EstUneRegle)) return LibelleDeRegle(_reglePrincipale, _reglesDuJeu);
        return "";
    }

    /// <summary>
    /// Les actions possibles sur une ligne, avec le VRAI bouton de cette borne. Le replay ne se
    /// propose que s'il existe et qu'il est public : c'est la plateforme qui l'attache.
    /// </summary>
    private IReadOnlyList<LeaderboardOverlayService.Aide> ActionsDeLaLigne(LeaderboardClient.Ligne? ligne, string langue)
    {
        if (ligne?.ReplayId is not { Length: > 0 }) return Array.Empty<LeaderboardOverlayService.Aide>();
        return new[] { new LeaderboardOverlayService.Aide(Glyphe(SlotValider), _textes.Text("leaderboard.help.replay", langue)) };
    }

    /// <summary>
    /// Le glyphe d'ES du bouton qui occupe un slot de CETTE borne. La cartographie mesuree par
    /// LedManagerSetup fait foi : sur la borne de reference, le slot 3 est le bouton X - un
    /// « Y » code en dur aurait montre un bouton qui n'existe pas la ou le joueur regarde.
    /// </summary>
    private IReadOnlyDictionary<string, string>? _carto;

    /// <summary>
    /// Le slot qui porte cette identite sur CETTE borne, ou -1. La cartographie mesuree par
    /// LedManagerSetup fait foi : coder « Y = slot 3 » en dur donnerait la mauvaise touche
    /// d'une borne a l'autre (ici, « y » est le slot 4 et « x » le slot 3).
    /// </summary>
    private int SlotDeLIdentite(string identite)
    {
        try
        {
            _carto ??= CabinetCartographyStore.Read(1);
            foreach (var (slot, id) in _carto)
            {
                if (string.Equals(id, identite, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(slot, out var n))
                {
                    return n;
                }
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Classement : cartographie illisible."); }
        return -1;
    }

    private string Glyphe(int slot)
    {
        string identite;
        try
        {
            // La cartographie est relue une seule fois : `Read` analyse appsettings.json en
            // entier, et cette methode est appelee a chaque composition du panneau.
            _carto ??= CabinetCartographyStore.Read(1);
            identite = _carto.TryGetValue(slot.ToString(), out var id) ? id.ToLowerInvariant() : "";
        }
        catch (Exception) { identite = ""; }
        if (identite.Length == 0)
        {
            identite = slot switch { 1 => "b", 2 => "a", 3 => "y", 4 => "x", 5 => "l", 6 => "r", _ => "" };
        }
        // Le pictogramme que la barre d'aide d'ES montre pour cette identite (sous-ensemble
        // d'aide actif du theme) : le joueur reconnait la meme touche en bas de l'ecran.
        var chemin = _style?.HelpIcon(identite) ?? "";
        return chemin.Length > 0 ? chemin : "button_" + (identite.Length > 0 ? identite : "1");
    }

    private EsMenuStyle? _style;

    /// <summary>Le jeu que la façade montre en ce moment (systeme, nom).</summary>
    private (string Systeme, string Jeu) JeuSelectionne()
    {
        try
        {
            var jeu = _context.Ui.Selected;
            return (jeu?.SystemId ?? "", jeu?.GameName ?? "");
        }
        catch (Exception) { return ("", ""); }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _clesConnues = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// La cle du classement pour le jeu choisi. Elle est calculee A L'AVANCE, des que la
    /// selection change : le resolveur du wrapper charge l'index d'alias du systeme (des
    /// dizaines de milliers d'entrees) et le faire a l'ouverture coutait plus de trois
    /// secondes, pendant lesquelles le joueur ne voyait rien.
    /// </summary>
    private string CleDuJeu(string cheminDuJeu, string systeme, string nomDuJeu)
    {
        var memoire = systeme + "|" + (cheminDuJeu.Length > 0 ? cheminDuJeu : nomDuJeu);
        if (_clesConnues.TryGetValue(memoire, out var deja)) return deja;
        var cle = CalculerLaCle(cheminDuJeu, systeme, nomDuJeu);
        _clesConnues[memoire] = cle;
        return cle;
    }

    /// <summary>
    /// L'INDEX DES ALIAS DE CHAQUE SYSTEME DE LA COLLECTION, CHARGE AU DEMARRAGE (2026-10-03). La
    /// cle d'un jeu passe par l'alias.json de son systeme ; le premier jeu d'un systeme payait son
    /// chargement au moment de l'appui long (1,6 s pour Sonic sur Mega Drive). On le paie ici, en
    /// arriere-plan, une fois par systeme ouvert au scoring.
    /// </summary>
    private void PrechaufferLesSystemes()
    {
        foreach (var systeme in _collection?.SystemesOuverts() ?? Array.Empty<string>())
        {
            try { _ = _wrapper.ResolveDefinitionFor("__prechauffage__", systeme); }
            catch (Exception ex) { _logger.LogDebug(ex, "Classement : index des alias de {Systeme} non prechauffe.", systeme); }
        }
    }

    /// <summary>Prepare la cle du jeu choisi, en arriere-plan, sans bloquer personne.</summary>
    private void PreparerLaCle()
    {
        _ = Task.Run(() =>
        {
            try
            {
                var jeu = _context.Ui.Selected;
                if (jeu is null) return;
                var cle = CleDuJeu(jeu.GamePath ?? "", jeu.SystemId ?? "", jeu.GameName ?? "");
                _ = PrechargerAsync(jeu.GamePath ?? "", cle);
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Classement : cle du jeu non preparee."); }
        });
    }

    private int _prechargement;

    /// <summary>
    /// LE CLASSEMENT EST LA AVANT L'APPUI LONG. On s'arrete sur un jeu ouvert au scoring : apres
    /// 400 ms sans changer de jeu, on demande son classement ; le client le garde 30 s, et le
    /// panneau s'ouvre avec ses lignes au lieu d'attendre le site (120 a 210 ms mesures le
    /// 2026-09-30, bien plus a l'heure d'un pic). Seulement les jeux de la collection World
    /// Scoring : ceux-la seuls ont un panneau.
    /// </summary>
    private async Task PrechargerAsync(string cheminDuJeu, string cle)
    {
        try
        {
            if (cle.Length == 0 || !_options.CurrentValue.Leaderboard.Enabled) return;
            if (_collection?.EstOuvertAuScoring(cheminDuJeu) != true) return;
            var jeton = Interlocked.Increment(ref _prechargement);
            await Task.Delay(400).ConfigureAwait(false);
            if (jeton != Volatile.Read(ref _prechargement)) return;   // le joueur a continue de defiler
            if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme) return;
            await _client.MondeAsync(cle, _agent.Status.Pseudo ?? "", CancellationToken.None,
                LeaderboardClient.ReglePrincipale(_collection?.ReglesOuvertes(cle) ?? Array.Empty<string>())).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : prechargement abandonne.");
        }
    }

    private string CalculerLaCle(string cheminDuJeu, string systeme, string nomDuJeu)
    {
        try
        {
            var brut = Path.GetFileNameWithoutExtension(cheminDuJeu.Length > 0 ? cheminDuJeu : nomDuJeu);
            if (brut.Length > 0 && systeme.Length > 0)
            {
                var def = _wrapper.ResolveDefinitionFor(brut, systeme);
                if ((def.AliasMatched || def.DefinitionExists) && !string.IsNullOrWhiteSpace(def.Rom))
                {
                    return def.Rom.Trim().ToLowerInvariant();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Classement : resolveur du wrapper indisponible pour {Jeu}.", nomDuJeu);
        }
        return GamelistIdentity.Slugifier(nomDuJeu);
    }

    private string _langue = "";

    /// <summary>
    /// La langue de l'interface, celle qu'APIExpose applique deja a ses notifications. Elle est
    /// lue une fois : `GetScrapingSettings` analyse es_settings.cfg, et le panneau la demande a
    /// chaque composition.
    /// </summary>
    private string Langue()
    {
        if (_langue.Length > 0) return _langue;
        try { _langue = _reglages.GetScrapingSettings().Language; }
        catch (Exception) { _langue = "en"; }
        return _langue;
    }

    /// <summary>La cle de traduction d'une vue (voir resources/locales/interface-texts.json).</summary>
    public static string Cle(LeaderboardPanelModel.Vue vue) => vue switch
    {
        LeaderboardPanelModel.Vue.MesRecords => "leaderboard.tab.my_records",
        LeaderboardPanelModel.Vue.CetteBorne => "leaderboard.tab.this_cabinet",
        LeaderboardPanelModel.Vue.MaSalle => "leaderboard.tab.my_venue",
        LeaderboardPanelModel.Vue.MaVille => "leaderboard.tab.my_city",
        LeaderboardPanelModel.Vue.MonPays => "leaderboard.tab.my_country",
        LeaderboardPanelModel.Vue.LiveEtContest => "leaderboard.tab.live",
        _ => "leaderboard.tab.world",
    };

    /// <summary>
    /// Ma place dans la vue affichee, et ce qu'il manque pour gagner un rang. Tout se calcule
    /// sur le classement DEJA CHARGE : pas un appel de plus pour une information de coin d'ecran.
    /// </summary>
    private string MaPlace(IReadOnlyList<LeaderboardClient.Ligne> lignes, string langue)
    {
        if (lignes.Count == 0) return "";
        var moi = lignes.FirstOrDefault(l => l.CestMoi);
        if (moi is null)
        {
            return _textes.Format("leaderboard.unranked", langue, ("total", lignes.Count));
        }
        var place = _textes.Format("leaderboard.my_place", langue, ("rank", moi.Rang), ("total", lignes.Count));
        var devant = lignes.FirstOrDefault(l => l.Rang == moi.Rang - 1);
        if (devant is null) return place;
        // Pour un score, il manque des points ; pour un temps, il faut en retirer.
        var ecart = moi.PlusBasEstMieux ? moi.Valeur - devant.Valeur : devant.Valeur - moi.Valeur;
        if (ecart <= 0) return place;
        var manque = (moi.PlusBasEstMieux ? "-" : "") + ecart.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        return place + "   " + (moi.PlusBasEstMieux
            ? _textes.Format("leaderboard.to_gain_time", langue, ("points", manque), ("rank", moi.Rang - 1))
            : _textes.Format("leaderboard.to_gain", langue, ("points", manque), ("rank", moi.Rang - 1)));
    }

    private string Message(string etat, string langue) => etat switch
    {
        "" => _textes.Text("leaderboard.loading", langue),
        LeaderboardClient.EtatHorsLigne => _textes.Text("leaderboard.offline", langue),
        LeaderboardClient.EtatOk => "",
        _ => _textes.Text("leaderboard.empty", langue),
    };

    /// <summary>
    /// La ligne d'aide, avec les glyphes d'ES : elle dit ce que la manette fait ICI. Les
    /// actions d'une ligne ne s'y repetent pas : elles s'affichent SUR la ligne choisie.
    /// </summary>
    private IReadOnlyList<LeaderboardOverlayService.Aide> Aides(bool chezNous, string langue)
    {
        if (!chezNous)
        {
            return new[] { new LeaderboardOverlayService.Aide("dpad_left", _textes.Text("leaderboard.help.open", langue)) };
        }
        return new LeaderboardOverlayService.Aide[]
        {
            new("dpad_updown", _textes.Text("leaderboard.help.choose", langue)),
            new("dpad_leftright", _textes.Text("leaderboard.help.view", langue)),
            new(Glyphe(SlotAnnuler), _textes.Text("leaderboard.help.back", langue)),
        };
    }

    /// <summary>L'appareil (numero SDL) qui a envoye le bouton, pour le journal (04/12 : deux manettes, ES n'en connait qu'une).</summary>
    private static int? LireAppareil(object? payload)
    {
        try
        {
            var el = JsonSerializer.SerializeToElement(payload);
            return el.TryGetProperty("Device", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
        }
        catch
        {
            return null;
        }
    }

    private static (string? Identite, string? Systeme, int? Slot, string? RoleEs) LireBouton(object? payload)
    {
        if (payload is null) return (null, null, null, null);
        try
        {
            var el = JsonSerializer.SerializeToElement(payload);
            string? Texte(string nom) => el.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            // `TryGetInt32` LEVE une exception quand l'element n'est pas un nombre - et le slot
            // d'une DIRECTION est nul par nature. Sans ce controle de nature, l'exception faisait
            // retomber l'identite et le systeme a nul du meme coup, et le panneau restait sourd a
            // gauche/droite tout en repondant aux boutons.
            int? Nombre(string nom) => el.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetInt32(out var n) ? n : null;
            return (Texte("Identity"), Texte("System"), Nombre("Slot"), Texte("EsRole"));
        }
        catch
        {
            return (null, null, null, null);
        }
    }

    public void Dispose()
    {
        _arret?.Dispose();
        _abonnement?.Dispose();
    }
}

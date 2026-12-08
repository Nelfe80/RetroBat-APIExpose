using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using RetroBat.Api.Replay.Models;
using RetroBat.Api.Replay.Runtime;
using RetroBat.Api.Replay.Storage;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Replay.Playback;

/// <summary>
/// Player Replay (R2). Résout un replay -> vérifie le runtime -> lance RetroArch en lecture
/// (-P &lt;objet&gt;) avec le VRAI core (cores_real/, pas le wrapper de scoring, pour un playback
/// déterministe SANS armer de session de score) -> suit la frame via active_replay -> fin propre.
/// Singleton, une seule lecture active à la fois.
/// </summary>
public sealed class ReplayPlaybackService
{
    /// <summary>
    /// LE BANDEAU QUI DIT CE QUI SE PASSE, par-dessus l'écran.
    ///
    /// Un replay se télécharge, se résout, puis se lance : sans un mot, le joueur voit un écran
    /// gris puis une lecture qui s'arrête, et n'a aucun moyen de comprendre (signalé le
    /// 2026-09-23). La barre de lecture ne sait pas porter de message ; celle-ci, déjà utilisée
    /// par le prévol du scoring, s'affiche par-dessus RetroArch sans lui prendre le focus.
    ///
    /// Facultative : sans elle, la lecture se déroule comme avant, en silence.
    /// </summary>
    private readonly RetroBat.Api.Infrastructure.LiveContestOverlayService? _bandeau;

    private readonly RetroArchReplayClient _ra;
    // R7 : le lecteur ne connaît QUE des rôles. Il ignore si le replay est né ici ou est arrivé
    // d'une autre borne — c'est la condition pour que NelfeNet se branche sans le rouvrir.
    private readonly IReplayManifestStore _manifests;
    private readonly IReplayObjectStore _objects;
    private readonly IReplayMetadataStore _meta;
    private readonly IReplaySourceResolver _source;
    private readonly IReplayRuntimeResolver _resolver;
    private readonly IEventBus _bus;
    private readonly RetroBat.Api.Infrastructure.NelfePlayAgentService _agent;   // pseudo appairé = joueur de la carte
    private readonly RetroBat.Api.Infrastructure.NelfePlayDeviceStore _devices;  // credential pour le backfill carte
    private readonly IHttpClientFactory _httpFactory;
    private readonly RetroBat.Api.Replay.Sharing.ReplayManifestFetcher _manifestFetcher;
    private readonly RetroBat.Api.Replay.Sharing.ReplayNetworkStateService _network;
    private readonly ILogger<ReplayPlaybackService> _logger;

    private readonly object _gate = new();
    private ReplayPlaybackState _state = ReplayPlaybackState.Idle;
    private string? _replayId;
    private long _frame;
    private long? _runStart, _runEnd, _replayEnd;
    private double _nominalFps = 60;
    private string? _fpsSource;
    private bool _paused;
    private ReplayErrorCode _error = ReplayErrorCode.None;
    // Ce que le joueur peut corriger, en clair : quelle ROM, quel dossier, quel cœur. Le code
    // seul (« RomNotFound ») ne dit pas laquelle des trente versions d'un jeu on attendait.
    private string? _errorDetail;
    // Ce qu'on a lancé sans garantie (un autre dump du même jeu) : la page le dit, la lecture part.
    private string? _warning;
    private ReplayCard? _card;
    private Process? _process;
    private CancellationTokenSource? _monitorCts;

    /// <summary>Un texte du bandeau dans la langue de la borne.</summary>
    private string Texte(string cle) => RetroBat.Api.Infrastructure.CabinetAnnounceText.Get(cle, _locale.Langue);

    public ReplayPlaybackService(RetroArchReplayClient ra, IReplayManifestStore manifests, IReplayObjectStore objects,
        IReplayMetadataStore meta, IReplaySourceResolver source, IReplayRuntimeResolver resolver,
        IEventBus bus, RetroBat.Api.Infrastructure.NelfePlayAgentService agent,
        RetroBat.Api.Infrastructure.NelfePlayDeviceStore devices, IHttpClientFactory httpFactory,
        RetroBat.Api.Replay.Sharing.ReplayManifestFetcher manifestFetcher,
        RetroBat.Api.Replay.Sharing.ReplayNetworkStateService network,
        RetroBat.Api.Infrastructure.CabinetLocale locale,
        ILogger<ReplayPlaybackService> logger,
        RetroBat.Api.Infrastructure.LiveContestOverlayService? bandeau = null)
    {
        _bandeau = bandeau;
        _locale = locale;
        _ra = ra; _manifests = manifests; _objects = objects; _meta = meta; _source = source; _resolver = resolver;
        _bus = bus; _agent = agent; _devices = devices; _httpFactory = httpFactory; _logger = logger;
        _manifestFetcher = manifestFetcher; _network = network;
        _abonnement = _bus.Subscribe<EventEnvelope>(SurEvenement);
    }

    // ── LA PARTIE DU JOUEUR PASSE AVANT LA LECTURE (11/11, support de neogeoff) ─────────────────────────────────────
    //
    // Une lecture demandee depuis le panneau de classement telechargeait son replay (5 s) quand le joueur a lance Ketsui
    // depuis ES. Sa garde (« pas de jeu en cours ») ne regardait qu'au moment de lancer, 1,5 s apres le lancement du jeu :
    // le RetroArch du joueur ne repondait pas encore, la lecture a ouvert un second RetroArch. Pendant ces huit secondes,
    // IsBusy a fait ignorer au scoring le lancement du jeu ET l'attestation du wrapper : la partie record (1 133 103) est
    // partie avec l'identite du jeu d'avant et a ete refusee (profile.content_mismatch).
    //
    // Desormais : une partie qui commence (ES, lancement direct, MULTIPLAYER) annule la lecture qui se prepare et ferme
    // le RetroArch d'une lecture deja lancee (son propre processus, sans commande reseau : le port 55355 est celui du jeu) ;
    // aucune lecture ne part pendant une partie ni quand un autre RetroArch tourne.

    private readonly IDisposable _abonnement;

    /// <summary>Une partie du joueur est en cours (ui.game.started vu, pas encore ui.game.ended).</summary>
    private volatile bool _partieEnCours;

    /// <summary>La lecture en preparation a ete annulee par une partie : sa suite de fond ne lance plus rien.</summary>
    private bool _cedee;

    /// <summary>Vrai pendant une partie du joueur (pour le scoring : ce qui arrive alors est a lui).</summary>
    public bool PartieEnCours => _partieEnCours;

    internal void SurEvenement(EventEnvelope e)
    {
        switch (e.Type)
        {
            case "ui.game.started":
                _partieEnCours = true;
                _partieDepuis = DateTime.UtcNow;
                CederALaPartie();
                break;
            case "ui.game.ended":
                _partieEnCours = false;
                break;
        }
    }

    /// <summary>Ce qu'une partie qui commence fait d'une lecture dans cet etat. Pur.</summary>
    internal static string? DecisionALaPartie(ReplayPlaybackState etat) => etat switch
    {
        ReplayPlaybackState.Resolving or ReplayPlaybackState.Replicating or ReplayPlaybackState.Verifying
            or ReplayPlaybackState.Preparing => "annuler",
        ReplayPlaybackState.Launching or ReplayPlaybackState.Playing or ReplayPlaybackState.Paused
            or ReplayPlaybackState.Stopping => "fermer",
        _ => null,
    };

    private void CederALaPartie()
    {
        Process? proc = null;
        string? replayId;
        string? decision;
        lock (_gate)
        {
            decision = DecisionALaPartie(_state);
            if (decision is null) return;
            replayId = _replayId;
            _cedee = true;
            if (decision == "annuler")
            {
                _state = ReplayPlaybackState.Error;
                _error = ReplayErrorCode.GameAlreadyRunning;
                _errorDetail = "une partie commence";
            }
            else
            {
                proc = _process;
                _process = null;
                _state = ReplayPlaybackState.Idle;
                _replayId = null; _frame = 0; _card = null; _paused = false;
            }
        }
        _monitorCts?.Cancel();
        // Son propre processus seulement : jamais de commande reseau, elle irait au RetroArch du joueur.
        try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { /* deja parti */ }
        _logger.LogWarning("Replay : une partie commence, lecture de {ReplayId} {Decision}.", replayId,
            decision == "annuler" ? "annulee avant son lancement" : "fermee");
        _ = Publish(decision == "annuler" ? "replay.failed" : "replay.finished",
            decision == "annuler"
                ? new { ReplayId = replayId, Code = ReplayErrorCode.GameAlreadyRunning.ToString() }
                : new { replayId, reason = "game_started" });
    }

    private bool Cedee() { lock (_gate) return _cedee; }

    private DateTime _partieDepuis;

    /// <summary>
    /// Une partie est-elle vraiment en cours ? La fin d'une partie peut manquer (ES qui plante) : passe 30 s apres son
    /// annonce, sans lanceur ni RetroArch vivant, elle est finie.
    /// </summary>
    private bool PartieVivante()
    {
        if (!_partieEnCours) return false;
        if (DateTime.UtcNow - _partieDepuis < TimeSpan.FromSeconds(30)) return true;
        if (UnRetroArchTourne(RetroBat.Api.Infrastructure.EmulatorForeground.ProcessusDuRendu) || LanceurVivant()) return true;
        _partieEnCours = false;
        _logger.LogInformation("Replay : la partie annoncee n'a plus ni lanceur ni RetroArch, elle est tenue pour finie.");
        return false;
    }

    private static bool LanceurVivant()
    {
        var lanceurs = Process.GetProcessesByName("emulatorLauncher");
        foreach (var p in lanceurs) p.Dispose();
        return lanceurs.Length > 0;
    }

    /// <summary>
    /// Un RetroArch tourne deja (le jeu du joueur, un banc), hors celui du rendu video d'un film (port 55400, cache) : une
    /// lecture ne doit pas en ouvrir un second, qui partagerait le port des commandes du jeu.
    /// </summary>
    internal static bool UnRetroArchTourne(int processusDuRendu)
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.ProcessName.StartsWith("retroarch", StringComparison.OrdinalIgnoreCase) && p.Id != processusDuRendu) return true;
            }
            catch (InvalidOperationException) { /* parti entre-temps */ }
            finally { p.Dispose(); }
        }
        return false;
    }

    /// <summary>Pour les essais : pose l'etat d'une lecture sans rien lancer.</summary>
    internal void PoserEtatPourEssai(ReplayPlaybackState etat, string? replayId = null)
    {
        lock (_gate) { _state = etat; _replayId = replayId; _cedee = false; }
    }

    /// <summary>Vrai pendant qu'une lecture est en cours (le recorder s'abstient d'enregistrer).</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _state is ReplayPlaybackState.Resolving or ReplayPlaybackState.Replicating
            or ReplayPlaybackState.Verifying or ReplayPlaybackState.Preparing or ReplayPlaybackState.Launching
            or ReplayPlaybackState.Playing or ReplayPlaybackState.Paused or ReplayPlaybackState.Stopping; }
    }

    public sealed record PlayResult(bool Accepted, string State, ReplayErrorCode Error);
    public sealed record StateSnapshot(string Mode, string State, string? ReplayId, long Frame,
        long? RunStartFrame, long? RunEndFrame, long? ReplayEndFrame, bool Paused, string? Error,
        double NominalFps, string? FpsSource, ReplayCard? Card,
        RetroBat.Api.Replay.Sharing.ReplayNetworkStateService.FetchProgress? Fetch = null,
        string? ErrorDetail = null, string? Warning = null, RechercheDeRom? Recherche = null,
        // false : le replay n'a aucun point de controle, on ne peut pas y sauter ; null : on ne sait pas.
        bool? Navigable = null);

    /// <summary>Fiche « performance NelfePlay » de l'overlay (record sportif/esport). En R1
    /// seuls Game/System/Date sont réels ; Player/Score/Rank/Certified sont des emplacements
    /// (à brancher au record + au lien scoring, lot ultérieur).</summary>
    public sealed record ReplayCard(string Game, string System, string DateText, string Player,
        long? Score, int? Rank, bool Certified);

    public StateSnapshot GetState()
    {
        lock (_gate)
        {
            // Le mode « replay » est celui qui montre l'overlay : il ne commence qu'au lancement de
            // RetroArch. Avant (resolution, telechargement, verification), c'est EmulationStation
            // qui est a l'ecran, et une barre par-dessus n'aurait rien a dire. Un echec non plus :
            // l'ancienne regle (« tout sauf Idle ») posait la barre sur ES apres un refus, et rien
            // ne la retirait jamais.
            var mode = _state is ReplayPlaybackState.Launching or ReplayPlaybackState.Playing
                or ReplayPlaybackState.Paused or ReplayPlaybackState.Stopping or ReplayPlaybackState.Finished
                ? "replay" : "none";
            var fetch = _state is ReplayPlaybackState.Replicating && _objetAttendu is { } sha
                ? _network.ProgressOf(sha)
                : null;
            return new StateSnapshot(mode, _state.ToString().ToLowerInvariant(), _replayId, _frame,
                _runStart, _runEnd, _finDu1LC is null ? _replayEnd : FinDeLaLecture(), _paused,
                _error == ReplayErrorCode.None ? null : _error.ToString(),
                _nominalFps <= 0 ? 60 : _nominalFps, _fpsSource, _card, fetch,
                _error == ReplayErrorCode.None ? null : _errorDetail, _warning,
                // La recherche du jeu sur la borne se voit : sans elle, « verifying » durait des minutes sans un mot.
                _state is ReplayPlaybackState.Verifying ? _resolver.RechercheEnCours : null,
                _points is null ? null : _points.Count > 0);
        }
    }

    /// <summary>L'objet qu'on attend pendant un telechargement, pour en lire la progression.</summary>
    private string? _objetAttendu;

    /// <summary>
    /// LA LECTURE D'UN 1LC (decision user du 2026-10-09). Le 1LC partage le replay du 1CC de sa partie ;
    /// lance depuis un classement 1LC, il se lit jusqu'a la premiere vie perdue et s'y fige, avec la
    /// carte du 1LC. La frame vient de la plateforme, signee par la borne qui a joue.
    /// </summary>
    private string? _regle;

    /// <summary>La frame de la premiere vie perdue, quand la lecture est celle d'un 1LC.</summary>
    private long? _finDu1LC;

    /// <summary>
    /// Les points de controle du replay en cours, lus avant le lancement (voir <see cref="PointsDeControle"/>).
    /// Vide : aucun saut possible. null : format inconnu, et RetroArch fait comme avant.
    /// </summary>
    private IReadOnlyList<long>? _points;

    /// <summary>RetroArch a dit qu'aucun film ne joue plus : une bascule de pause relancerait le jeu en direct.</summary>
    private bool _filmArrete;

    /// <summary>Le dernier « pas d'avance rapide » affiche : un maintien de ◀/▶ redemande toutes les 350 ms.</summary>
    private DateTime _sansSautAnnonceA = DateTime.MinValue;

    /// <summary>
    /// Appele sous _gate. La fin de la lecture : celle du replay, ou la premiere vie perdue d'un 1LC. Le
    /// figeage de fin s'arme EndPauseMargin frames avant : la marge s'ajoute, pour figer sur la mort.
    /// Calculee a chaque tour, le manifeste pouvant poser _replayEnd apres l'arrivee de la carte.
    /// </summary>
    private long FinDeLaLecture()
        => _finDu1LC is { } mort
            ? Math.Min(_replayEnd ?? long.MaxValue, mort + EndPauseMargin)
            : _replayEnd ?? 0;

    public async Task<PlayResult> PlayAsync(string replayId, CancellationToken ct, string? regle = null)
    {
        // Pendant une partie du joueur, aucune lecture (11/11) : elle prendrait son ecran et ferait taire son scoring.
        if (PartieVivante())
        {
            _logger.LogInformation("Replay : lecture de {ReplayId} refusee, une partie est en cours.", replayId);
            return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);
        }
        lock (_gate)
        {
            if (IsBusy) return new PlayResult(false, _state.ToString().ToLowerInvariant(), ReplayErrorCode.ReplayAlreadyRunning);
            _cedee = false;
            _state = ReplayPlaybackState.Resolving; _replayId = replayId; _error = ReplayErrorCode.None; _errorDetail = null; _warning = null;
            _frame = 0; _paused = false; _card = null;
            _regle = RetroBat.Api.Scoring.ModesDeJeu.Est1LC(regle) ? regle : null;
            _finDu1LC = null;
            _points = null; _filmArrete = false;
        }

        var manifest = _manifests.GetManifest(replayId);
        if (manifest is null)
        {
            // Pas de manifeste ici : la plateforme le garde pour tout replay seme au miroir. On le
            // lui demande EN TACHE DE FOND, comme l'objet, et on rend la main dans l'etat
            // « replicating » : la page de lancement suit la progression par /replay/state.
            lock (_gate) { _state = ReplayPlaybackState.Replicating; _objetAttendu = null; }
            _logger.LogInformation("Replay : manifeste absent pour {ReplayId}, demande a la plateforme.", replayId);
            AnnoncerLaRecherche();
            _ = Task.Run(async () =>
            {
                try
                {
                    var recu = await _manifestFetcher.FetchAsync(replayId, CancellationToken.None).ConfigureAwait(false);
                    if (recu is null)
                    {
                        Fail(ReplayErrorCode.ReplayNotFound);
                        AnnoncerLEchec("replay_unavailable", "replay_unavailable_sub");
                        return;
                    }
                    _manifests.SaveManifest(recu);
                    if (_meta.GetMeta(replayId) is null)
                    {
                        _meta.SaveMeta(ReplayLocalMetadata.Fresh(replayId) with { CreatedByThisDevice = false });
                    }
                    await PreparerPuisLireAsync(replayId, recu, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Replay : recuperation du manifeste de {ReplayId} echouee.", replayId);
                    Fail(ReplayErrorCode.ReplayNotFound);
                    AnnoncerLEchec("replay_unavailable", "replay_unavailable_sub");
                }
            });
            return new PlayResult(true, ReplayPlaybackState.Replicating.ToString().ToLowerInvariant(), ReplayErrorCode.None);
        }
        return await PreparerPuisLireAsync(replayId, manifest, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Le manifeste en main : la carte, puis l'objet (present, ou a aller chercher en tache de
    /// fond), puis la lecture. Un seul chemin, que le manifeste ait ete local ou recu a l'instant.
    /// </summary>
    private async Task<PlayResult> PreparerPuisLireAsync(string replayId, ReplayManifest manifest, CancellationToken ct)
    {
        var meta = _meta.GetMeta(replayId);
        ReplayCard? builtCard;
        var culture = _locale.Culture;
        var joueurParDefaut = _locale.Text("replay.card.player").ToUpper(culture);
        lock (_gate) { _card = BuildCard(manifest, meta, _agent.Status.Pseudo, culture, joueurParDefaut); builtCard = _card; }
        // Backfill : replay estampillé AVANT la corrélation score → pas de score en méta.
        // On le récupère du serveur en tâche de fond ; la carte se rafraîchit via /state.
        // Une lecture de 1LC demande toujours sa carte : son score, son rang et sa frame d'arret.
        string? regle;
        lock (_gate) regle = _regle;
        if (regle is not null) { _ = BackfillCardAsync(replayId, ct, regle); }
        // Un replay venu d'une autre borne demande aussi sa carte : son joueur.
        else if (builtCard is { Score: null } || !EnregistreIci(meta)) { _ = BackfillCardAsync(replayId, ct); }
        var objectPath = _objects.ObjectPath(manifest.Object.Sha256);

        // ── LE RÉSEAU NE DOIT JAMAIS ÊTRE DANS LE CHEMIN DE RÉPONSE ──────────────
        //
        // Si l'objet n'est pas là, on va le chercher EN TÂCHE DE FOND et on rend la main tout de
        // suite, dans l'état « replicating ». La demande de lecture ne peut donc plus être
        // retardée par un pair lent, ni même par un pair qui ne répond pas du tout : il n'est plus
        // sur le chemin. C'est structurel, ça ne dépend d'aucun réglage de délai.
        //
        // Le client suit la progression par /replay/state (octets recus, temps restant), exactement
        // comme il le fait déjà pour « launching ».
        if (!_objects.HasObject(manifest.Object.Sha256))
        {
            lock (_gate) { _state = ReplayPlaybackState.Replicating; _objetAttendu = manifest.Object.Sha256; }
            _logger.LogInformation("Replay : objet absent pour {ReplayId}, récupération en tâche de fond.", replayId);
            // LE TELECHARGEMENT SE VOIT. Trente-sept megaoctets sur une borne modeste, cela fait
            // de longues secondes d'ecran gris : sans un mot, le joueur croit que rien ne se
            // passe et relance (signale le 2026-09-23).
            _ = SuivreLeTelechargementAsync(manifest.Object.Sha256, CancellationToken.None);
            _ = Task.Run(async () =>
            {
                try
                {
                    switch (await _source.FindObjectAsync(manifest, CancellationToken.None).ConfigureAwait(false))
                    {
                        case ReplayObjectSearch.Present:
                            await ContinueAfterFetchAsync(replayId, manifest, meta, CancellationToken.None).ConfigureAwait(false);
                            break;
                        case ReplayObjectSearch.DemandeAuDetenteur:
                            Fail(ReplayErrorCode.ReplayObjectUnavailable);
                            AnnoncerLEchec("replay_requested", "replay_requested_sub");
                            break;
                        default:
                            Fail(ReplayErrorCode.ReplayObjectUnavailable);
                            AnnoncerLEchec("replay_unavailable", "replay_unavailable_sub");
                            break;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Replay : récupération de fond échouée pour {ReplayId}.", replayId);
                    Fail(ReplayErrorCode.ReplayObjectUnavailable);
                    AnnoncerLEchec("replay_unavailable", "replay_unavailable_sub");
                }
            });
            return new PlayResult(true, ReplayPlaybackState.Replicating.ToString().ToLowerInvariant(), ReplayErrorCode.None);
        }
        return await ContinueAfterFetchAsync(replayId, manifest, meta, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// La suite de la séquence, une fois l'objet PRÉSENT : intégrité, résolution runtime, lancement.
    /// Appelée soit directement (objet déjà là), soit par la tâche de fond qui vient de le
    /// récupérer. Un seul chemin de vérité, quel que soit le trajet emprunté par l'objet.
    /// </summary>
    private async Task<PlayResult> ContinueAfterFetchAsync(string replayId, ReplayManifest manifest,
        ReplayLocalMetadata? meta, CancellationToken ct)
    {
        var hint = meta?.Launch;
        var objectPath = _objects.ObjectPath(manifest.Object.Sha256);
        // Une partie a commence pendant le telechargement : la lecture lui a cede, sa suite ne fait plus rien.
        if (Cedee()) return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);

        // R6 : intégrité (taille + SHA-256 == manifeste) AVANT lecture — un hash au LANCEMENT (une
        // fois), négligeable devant le démarrage RetroArch ; détecte corruption/altération.
        // Indispensable dès qu'un objet vient d'un peer (NelfeNet) ; localement (store adressé-par-
        // contenu) ça passe toujours, sauf bit rot.
        if (!await _objects.VerifyObjectAsync(manifest.Object, ct).ConfigureAwait(false))
            return Fail(ReplayErrorCode.ReplayObjectCorrupt);

        // Les points de controle, avant de lancer : ce sont eux qui disent ou l'on peut sauter.
        var points = PointsDeControle.Lire(objectPath);
        lock (_gate) _points = points;
        if (points is null) _logger.LogInformation("Replay {ReplayId} : points de contrôle illisibles, sauts laissés à RetroArch.", replayId);
        else if (points.Count == 0) _logger.LogInformation("Replay {ReplayId} : aucun point de contrôle, sauts coupés.", replayId);
        else _logger.LogInformation("Replay {ReplayId} : {Points} point(s) de contrôle.", replayId, points.Count);

        // ── vérification runtime (R2 MVP : présence ; empreintes strictes quand le manifeste les portera) ──
        lock (_gate)
        {
            if (_cedee) return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);
            _state = ReplayPlaybackState.Verifying; _replayEnd = manifest.Frames.ReplayEnd;
            _runStart = manifest.Frames.RunStart; _runEnd = manifest.Frames.RunEnd; _nominalFps = manifest.Frames.NominalFps;
            // Manifeste d'avant R3.2 : pas de provenance => la cadence n'a pas été vérifiée.
            _fpsSource = manifest.Frames.FpsSource ?? "default"; }
        // R5 : le hint local n'est qu'un ACCÉLÉRATEUR — le résolveur retrouve core+ROM depuis le
        // MANIFESTE (core par empreinte core_sha256, ROM par crc32 de contenu), pour qu'un replay
        // SANS hint (reçu d'un peer) reste jouable. Politique souple : jamais bloqué sur la version.
        var resolution = _resolver.Resolve(manifest, hint);
        if (resolution.Runtime is null) return Fail(resolution.Failure, resolution.Detail);

        // CE QUI VA SE LIRE QUAND MEME, MAIS QUI PEUT MAL FINIR.
        //
        // Le joueur doit l'apprendre AVANT que l'image disparaisse, pas apres. Le bandeau tient
        // huit secondes : le temps que RetroArch charge son coeur, donc le temps ou le joueur
        // regarde un ecran gris en se demandant ce qui se passe.
        if (resolution.Runtime.Avertissement is { Length: > 0 } avertissement)
        {
            _bandeau?.ShowTop("REPLAY", Texte("replay_uncertain"), avertissement, 8000, alerte: true);
        }
        var resolved = resolution.Runtime;
        var coreDll = resolved.CoreDll;
        lock (_gate) { _warning = resolved.Avertissement; }

        // ── pas de jeu déjà en cours (on lance notre propre RetroArch) ──
        // Le port des commandes ne suffit pas (11/11) : un jeu lance a l'instant ne repond pas encore. Une partie annoncee
        // (ui.game.started) ou un RetroArch vivant suffisent a refuser.
        if (Cedee()) return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);
        if (PartieVivante() || UnRetroArchTourne(RetroBat.Api.Infrastructure.EmulatorForeground.ProcessusDuRendu))
            return Fail(ReplayErrorCode.GameAlreadyRunning, "une partie ou un autre RetroArch tourne");
        var status = await _ra.GetStatusAsync(ct).ConfigureAwait(false);
        if (status is { ContentLoaded: true }) return Fail(ReplayErrorCode.GameAlreadyRunning);

        // ── ReplayLaunchProfile : neutralise les hotkeys gamepad de RetroArch le temps de la
        //    lecture (sinon SELECT = input_enable_hotkey, et SELECT+bouton ouvre le menu RA au
        //    lieu d'aller à notre routeur). config_save_on_exit=false => AUCUNE persistance :
        //    la config normale de l'utilisateur reste intacte. Appliqué via --appendconfig. ──
        var sessionCfg = Path.Combine(_objects.TempRoot, "replay-session.cfg");
        // UN REPLAY NE TOUCHE PAS AUX SAUVEGARDES DU JOUEUR (2026-09-25). La lecture heritait du
        // dossier de sauvegarde du dernier jeu lance : elle a ecrit une EEPROM vierge de 19xx dans
        // saves/fbneo, qui a fait refuser les parties suivantes, et elle pouvait remplacer la vraie
        // par l'etat de la partie rejouee. Elle ecrit desormais dans un dossier jetable, vide a chaque
        // lecture.
        var sauvegardesReplay = Path.Combine(_objects.TempRoot, "replay-saves");
        try
        {
            if (Directory.Exists(sauvegardesReplay)) Directory.Delete(sauvegardesReplay, recursive: true);
            Directory.CreateDirectory(sauvegardesReplay);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Replay : dossier de sauvegarde jetable non prepare"); }
        try
        {
            File.WriteAllText(sessionCfg, string.Join('\n', new[]
            {
                "config_save_on_exit = \"false\"",
                "savefile_directory = \"" + sauvegardesReplay.Replace("\"", "") + "\"",
                "sort_savefiles_enable = \"false\"",
                "sort_savefiles_by_content_enable = \"false\"",
                "savefiles_in_content_dir = \"false\"",
                // Capture PIXEL PERFECT : « false » photographie le tampon du coeur, a la
                // definition d'origine du jeu (384x224 sur CPS-1), au lieu de la sortie GPU
                // mise a l'echelle avec shaders. C'est ce qui fait de l'image du record une
                // image du JEU plutot qu'une image de cet ecran-la.
                "video_gpu_screenshot = \"false\"",
                "input_menu_toggle_btn = \"nul\"",
                "input_exit_emulator_btn = \"nul\"",
                "input_menu_toggle_gamepad_combo = \"0\"",
                "input_quit_gamepad_combo = \"0\"",
                // Un replay n'est PAS une partie : on coupe RetroAchievements (sinon le login
                // réseau + l'identification + le démarrage de session RETARDENT l'entrée en
                // lecture au-delà du timeout — l'API tuait alors RetroArch — et on débloquerait
                // en plus des succès pour un simple visionnage) et le rewind (inutile ici).
                "cheevos_enable = \"false\"",
                "rewind_enable = \"false\"",
                // La PRESENTATION du dernier jeu lance. RetroBat reecrit retroarch.cfg a chaque
                // lancement avec le decor, le cadrage et la rotation de CE jeu-la ; un replay
                // lance ensuite en heritait (constate le 2026-09-17 : le decor d'un jeu vertical
                // lance avant recouvrait le replay, rien n'etait visible). Le replay ne
                // passe pas par le lanceur de RetroBat (qui ne sait pas lancer une lecture) : on
                // repart donc d'une presentation neutre, celle que le coeur annonce.
                "input_overlay_enable = \"false\"",
                // Les notifications de RetroArch telles qu'ES les veut : une partie avec le PlayerDeck les a coupees pour
                // elle seule (-OnScreenMsg 0), et retroarch.cfg le garde jusqu'au prochain lancement par le lanceur (08/11).
                "video_font_enable = \"" + RetroBat.Api.Deck.DeckDecor.NotificationsDEs() + "\"",
                "aspect_ratio_index = \"22\"",
                "video_aspect_ratio_auto = \"true\"",
                "video_rotation = \"0\"",
                "screen_orientation = \"0\"",
                "video_allow_rotate = \"true\"",
                // R3.2, mesuré : active_replay.frame avance d'UNE unité par frame vidéo du core
                // (~59,9/s mesuré sur Genesis, qui annonce 59,92) — l'ancienne note « ~2x » était
                // fausse. La lecture se fait donc à vitesse normale, sans override de cadence.
            }) + "\n");
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Replay : écriture du profil de session échouée (hotkeys non neutralisées)"); }

        // ── lancement ──
        lock (_gate)
        {
            if (_cedee || _partieEnCours) return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);
            _state = ReplayPlaybackState.Launching;
        }
        var exe = Path.Combine(RetroBatPaths.RetroBatRoot, "emulators", "retroarch", "retroarch.exe");
        var psi = new ProcessStartInfo { FileName = exe, WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false };
        // Un replay de defi a verrous se relit par le wrapper, qui remet les memes verrous (D18).
        // Un replay enregistre touche par touche se relit par le wrapper, masque refuse (11/11).
        var modeDesEntrees = ModeDesEntrees.Lire(objectPath);
        if (modeDesEntrees == ModeDesEntrees.Mode.Touches)
            _logger.LogInformation("Replay {ReplayId} : enregistre touche par touche, relu par le wrapper sans masque.", replayId);
        var (coeurDeLecture, refusDesVerrous, romDeLecture) = LectureAvecVerrous.PreparerLaLecture(manifest, coreDll, resolved.RomPath, psi, mode: modeDesEntrees);
        if (refusDesVerrous != ReplayErrorCode.None)
        {
            _logger.LogWarning("Replay : {ReplayId} tient des verrous ({Verrous}) que le wrapper de cette borne ne sait pas poser.", replayId, manifest.Runtime.Locks);
            return Fail(refusDesVerrous);
        }
        psi.ArgumentList.Add("-L"); psi.ArgumentList.Add(coeurDeLecture);
        psi.ArgumentList.Add(romDeLecture);
        psi.ArgumentList.Add("-P"); psi.ArgumentList.Add(objectPath);
        psi.ArgumentList.Add("--config"); psi.ArgumentList.Add(RetroBatPaths.RetroArchConfigPath);
        psi.ArgumentList.Add("--appendconfig"); psi.ArgumentList.Add(sessionCfg);
        psi.ArgumentList.Add("--eof-exit");

        Process proc;
        try { proc = Process.Start(psi)!; }
        catch (Exception ex) { _logger.LogWarning(ex, "Replay : lancement RetroArch échoué"); return Fail(ReplayErrorCode.RetroArchUnavailable); }
        bool cedeeAuLancement;
        lock (_gate)
        {
            // Une partie a commence entre la garde et le demarrage : ce RetroArch-la se ferme aussitot.
            cedeeAuLancement = _cedee || _partieEnCours;
            if (!cedeeAuLancement) _process = proc;
        }
        if (cedeeAuLancement)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* deja parti */ }
            proc.Dispose();
            lock (_gate) { if (_state == ReplayPlaybackState.Launching) { _state = ReplayPlaybackState.Idle; _replayId = null; } }
            return new PlayResult(false, "error", ReplayErrorCode.GameAlreadyRunning);
        }
        LectureAvecVerrous.EffacerALaFin(manifest, proc);
        // Une lecture demandee depuis le web part derriere le navigateur : c'est lui qui a le
        // premier plan au moment ou RetroArch demarre. On le ramene devant des que sa fenetre
        // existe - elle n'existe pas encore ici, le coeur charge sa ROM.
        _ = RetroBat.Api.Infrastructure.EmulatorForeground.FocusEmulatorWhenUpAsync();
        _logger.LogInformation("Replay : lecture lancée {ReplayId} (core={Core}, rom={Rom}).", replayId, Path.GetFileName(coreDll), Path.GetFileName(resolved.RomPath));
        await Publish("replay.launching", new { replayId }).ConfigureAwait(false);

        // ── COURTE confirmation (~3 s) puis on rend la main. Sur borne faible, le handshake réseau
        //    active_replay (55355) est lent/flaky — on n'ATTEND donc PAS la lecture ici et on ne TUE
        //    JAMAIS un RetroArch vivant (c'était le bug : ReplayLaunchTimeout tuait une lecture qui
        //    démarrait). Dès que RetroArch tient, on renvoie « accepté » (état launching) et le
        //    MONITOR confirme la lecture (Launching → Playing) puis suit la frame ; il ne coupera que
        //    si le process meurt ou si la lecture n'est jamais confirmée (garde de démarrage). ──
        // Bref instant pour laisser RetroArch échouer au démarrage (args invalides, core KO…). On ne
        // SONDE PAS active_replay ici : le handshake réseau (55355) est lent/flaky sur borne faible et
        // bloquerait la réponse HTTP. Le MONITOR fait la détection et promeut Launching → Playing.
        try { await Task.Delay(1500, ct).ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (proc.HasExited) return Fail(ReplayErrorCode.RetroArchUnavailable);
        lock (_gate) { _state = ReplayPlaybackState.Launching; }

        StartMonitor();
        await Publish("replay.started", new { replayId }).ConfigureAwait(false);
        return new PlayResult(true, GetState().State, ReplayErrorCode.None);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        Process? proc;
        string? replayId;
        lock (_gate)
        {
            if (_state is ReplayPlaybackState.Idle) return;
            _state = ReplayPlaybackState.Stopping; proc = _process; replayId = _replayId;
        }
        _monitorCts?.Cancel();
        await _ra.HaltAsync(ct).ConfigureAwait(false);
        try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
        lock (_gate) { _process = null; _replayId = null; _state = ReplayPlaybackState.Idle; _frame = 0; _card = null; }
        // AVEC l'identifiant : la remontee des reactions et le flux social le lisent dans cet
        // evenement. Sans lui, aucune reaction ne quittait jamais la borne.
        await Publish("replay.finished", new { replayId, reason = "user" }).ConfigureAwait(false);
    }

    // ── commandes de contrôle (appelées par le routeur panel R3 ou l'API) ──
    public async Task PauseToggleAsync(CancellationToken ct)
    {
        if (!IsBusy) return;
        // Film arrete : RetroArch est en pause sur un jeu qui n'est plus un replay. Basculer la pause
        // rendrait la main au spectateur, en direct.
        lock (_gate) { if (_filmArrete) return; }
        await _ra.PauseToggleAsync(ct).ConfigureAwait(false); // _paused sera relu par le monitor
    }

    public async Task SeekRelativeAsync(double seconds, CancellationToken ct)
    {
        if (!IsBusy) return;
        long cur, hi; long? loRun; double fps; IReadOnlyList<long>? points;
        lock (_gate) { cur = _frame; hi = FinDeLaLecture(); loRun = _runStart; fps = _nominalFps <= 0 ? 60 : _nominalFps; points = _points; }
        if (points is not null)
        {
            await SauterAsync(PointsDeControle.Relatif(points, cur, (long)Math.Round(seconds * fps), hi), points, ct).ConfigureAwait(false);
            return;
        }
        var target = cur + (long)Math.Round(seconds * fps);
        var lo = loRun ?? 0;
        if (target < lo) target = lo;
        if (hi > 0 && target > hi) target = hi;
        var resp = await _ra.SeekAsync(target, ct).ConfigureAwait(false);
        if (resp is not null && resp.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            lock (_gate) _frame = target; // approx ; le monitor recalera sur active_replay
        else
            _logger.LogDebug("Replay : SEEK {Target} refusé ({Resp})", target, resp);
    }

    public async Task NextCheckpointAsync(CancellationToken ct)
    {
        if (!IsBusy) return;
        IReadOnlyList<long>? points; long cur, hi;
        lock (_gate) { points = _points; cur = _frame; hi = FinDeLaLecture(); }
        // NEXT_REPLAY_CHECKPOINT sans point devant parcourt le fichier jusqu'au bout et arrete le film :
        // on vise le point suivant connu, ou rien.
        if (points is not null) { await SauterAsync(PointsDeControle.Suivant(points, cur, hi), points, ct).ConfigureAwait(false); return; }
        await _ra.NextCheckpointAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Checkpoint PRÉCÉDENT (R3.5) — la commande runtime existait déjà côté client UDP,
    /// elle manquait juste au métier (donc au panel et à l'API).</summary>
    public async Task PreviousCheckpointAsync(CancellationToken ct)
    {
        if (!IsBusy) return;
        IReadOnlyList<long>? points; long cur;
        lock (_gate) { points = _points; cur = _frame; }
        if (points is not null) { await SauterAsync(PointsDeControle.Precedent(points, cur), points, ct).ConfigureAwait(false); return; }
        await _ra.PrevCheckpointAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Demande un saut qui aboutit ; sans point de controle, dit pourquoi rien ne bouge.</summary>
    private async Task SauterAsync(PointsDeControle.Saut? saut, IReadOnlyList<long> points, CancellationToken ct)
    {
        if (saut is not { } s)
        {
            if (points.Count == 0) AnnoncerSansSaut();
            return;
        }
        var resp = await _ra.SeekAsync(s.Demande, ct).ConfigureAwait(false);
        if (resp is not null && resp.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            lock (_gate) _frame = s.Arrivee; // le monitor recalera sur active_replay
        else
            _logger.LogDebug("Replay : SEEK {Demande} refusé ({Resp})", s.Demande, resp);
    }

    /// <summary>Le replay n'a aucun point de controle : un bandeau le dit, une fois par maintien.</summary>
    private void AnnoncerSansSaut()
    {
        lock (_gate)
        {
            if (DateTime.UtcNow - _sansSautAnnonceA < TimeSpan.FromSeconds(6)) return;
            _sansSautAnnonceA = DateTime.UtcNow;
        }
        _bandeau?.ShowTop("REPLAY", Texte("replay_no_seek"), Texte("replay_no_seek_sub"), 5000);
    }

    // ── seeks NOMMÉS (R3.11) : les interfaces publiques (panel, SDK, Replay Room) demandent une
    //    INTENTION, pas une durée ; c'est le serveur qui décide court=5 s / long=60 s. seek_relative
    //    reste dispo pour les outils techniques.
    public const double SeekShortSeconds = 5;
    public const double SeekLongSeconds = 60;
    public Task SeekShortBackwardAsync(CancellationToken ct) => SeekRelativeAsync(-SeekShortSeconds, ct);
    public Task SeekShortForwardAsync(CancellationToken ct) => SeekRelativeAsync(+SeekShortSeconds, ct);
    public Task SeekLongBackwardAsync(CancellationToken ct) => SeekRelativeAsync(-SeekLongSeconds, ct);
    public Task SeekLongForwardAsync(CancellationToken ct) => SeekRelativeAsync(+SeekLongSeconds, ct);

    public async Task RestartRunAsync(CancellationToken ct)
    {
        if (!IsBusy) return;
        long target; IReadOnlyList<long>? points;
        lock (_gate) { target = _runStart ?? 0; points = _points; }
        await _ra.SeekAsync(target, ct).ConfigureAwait(false);
        // RetroArch repart du dernier point avant le debut du run ; sans point, du debut du film.
        var arrivee = points is null ? target : points.LastOrDefault(p => p < target);
        lock (_gate) _frame = arrivee;
    }

    private void StartMonitor()
    {
        _monitorCts?.Cancel();
        _monitorCts = new CancellationTokenSource();
        var ct = _monitorCts.Token;
        _ = Task.Run(() => MonitorLoopAsync(ct), ct);
    }

    /// <summary>
    /// Annonce l'avancement du telechargement, tant qu'il dure.
    ///
    /// Le bandeau se reecrit toutes les deux secondes : assez pour voir bouger un pourcentage,
    /// assez peu pour ne pas clignoter. Il s'arrete des que l'objet est la ou que la lecture a
    /// quitte l'etat de replication - un message de telechargement qui survivrait au
    /// telechargement serait pire que pas de message.
    /// </summary>
    private async Task SuivreLeTelechargementAsync(string sha, CancellationToken ct)
    {
        if (_bandeau is null)
        {
            return;
        }

        try
        {
            for (var i = 0; i < 900; i++)
            {
                bool encore;
                lock (_gate) { encore = _state == ReplayPlaybackState.Replicating; }
                if (!encore)
                {
                    return;
                }

                var p = _network.ProgressOf(sha);
                if (p is not null && p.Total > 0)
                {
                    var pourcent = (int)Math.Clamp(100.0 * p.Received / p.Total, 0, 100);
                    var reste = p.EtaSeconds is { } eta && eta > 1 && eta < 3600
                        ? string.Format(Texte("replay_download_eta"), Math.Round(eta))
                        : string.Format(Texte("replay_download_size"), p.Received / (1024 * 1024), p.Total / (1024 * 1024));
                    _bandeau.ShowTop("REPLAY", string.Format(Texte("replay_download_percent"), pourcent), reste, 2500);
                }
                else
                {
                    // Rien recu encore : la borne cherche qui l'a (un voisin, une borne en ligne,
                    // le miroir), ce qui n'est pas encore telecharger.
                    _bandeau.ShowTop("REPLAY", Texte("replay_searching"), Texte("replay_searching_sub"), 2500);
                }

                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Replay : suivi du téléchargement interrompu.");
        }
    }

    private const long EndPauseMargin = 130; // on fige un peu AVANT la vraie fin (jamais l'EOF → pas de fermeture/boucle)

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        var idle = 0; var endHold = 0; long lastHoldFrame = -1; var endPauseSent = false;
        var started = false; var startWait = 0;   // lecture pas encore confirmée (garde de démarrage, borne lente)
        var filmArrete = 0;                         // réponses « aucun replay » de RetroArch, pas des silences
        while (!ct.IsCancellationRequested)
        {
            Process? proc; lock (_gate) proc = _process;
            // Fin PRIMAIRE = process fermé (l'utilisateur a quitté, ou joué au-delà du point de pause → --eof-exit).
            if (proc is null || proc.HasExited)
            {
                // A-T-ON VU LA FIN, OU LA LECTURE S'EST-ELLE ARRETEE AVANT ?
                //
                // RetroArch sort de lui-meme a la fin du journal d'entrees (--eof-exit) : nous
                // ne coupons rien. Mais il en sort AUSSI quand la lecture deraille, et les deux
                // se ressemblaient dans le journal. Un replay enregistre sur une autre version
                // du coeur finit par diverger, et le joueur voyait sa lecture disparaitre sans
                // explication (MAME 0.289 rejoue sur 0.287, 2026-09-23).
                //
                // La frame atteinte face a la frame attendue les separe, et c'est la seule
                // mesure dont on dispose ici.
                long vue, attendue;
                lock (_gate) { vue = _frame; attendue = FinDeLaLecture(); }
                var avantLaFin = started && attendue > 0 && vue < attendue - EndPauseMargin - 60;
                if (avantLaFin)
                {
                    _logger.LogWarning(
                        "Replay {ReplayId} : RetroArch a quitté à la frame {Vue} sur {Attendue} — lecture interrompue avant la fin.",
                        _replayId, vue, attendue);
                }

                Finish(avantLaFin ? "interrompu avant la fin" : "process terminé");
                return;
            }

            var active = await _ra.GetActiveReplayAsync(ct).ConfigureAwait(false);
            var status = await _ra.GetStatusAsync(ct).ConfigureAwait(false);
            var paused = status is { State: "PAUSED" };
            var nowActive = active is { Active: true };
            long frame, end;
            lock (_gate)
            {
                if (nowActive)
                {
                    _frame = active!.Frame;
                    _filmArrete = false;
                    if (_state == ReplayPlaybackState.Launching) _state = ReplayPlaybackState.Playing; // confirmation tardive
                }
                _paused = paused;
                frame = _frame; end = FinDeLaLecture();
            }
            if (nowActive && !started)
            {
                started = true;
                _logger.LogInformation("Replay {ReplayId} : lecture confirmée.", _replayId);
                // « playing », distinct de « started » : started dit que RetroArch tient, playing
                // dit que la partie DÉFILE. C'est ce second moment que le compteur public de
                // lectures attend (le reporter NelfePlay l'écoute) : un lancement qui échoue avant
                // la première image n'est pas une lecture.
                string? lu; lock (_gate) lu = _replayId;
                _ = Publish("replay.playing", new { replayId = lu });
            }

            // LE FILM S'EST ARRETE (2026-10-10). RetroArch REPOND qu'aucun replay ne joue (« 0 0 0 », qu'il
            // ne rend qu'une fois le film decharge) alors que la lecture avait demarre : un saut rate l'a
            // arrete, ou il a atteint sa fin. RetroArch 1.22.2 se met alors en pause sur le jeu, et la
            // moindre bascule de pause le relance EN DIRECT, manette en main (vu sur 1942 : le spectateur
            // pilotait l'avion). On ferme sans attendre, et rien ne bascule plus la pause.
            if (started && active is { Active: false })
            {
                lock (_gate) _filmArrete = true;
                if (++filmArrete >= 2)
                {
                    var avantLaFin = end > 0 && frame < end - EndPauseMargin - 60;
                    if (avantLaFin)
                    {
                        _logger.LogWarning("Replay {ReplayId} : le film s'est arrêté à la frame {Vue} sur {Attendue}, RetroArch fermé.",
                            _replayId, frame, end);
                    }
                    Finish(avantLaFin ? "film arrêté avant la fin" : "fin du film");
                    return;
                }
            }
            else filmArrete = 0;

            // Réarme le figeage si on a rembobiné bien avant la fin (→ re-fige si on rejoue jusqu'au bout).
            if (endPauseSent && end > 0 && frame < end - EndPauseMargin - 90) endPauseSent = false;

            // AUTO-PAUSE UNE SEULE FOIS un peu avant la fin (latch) → fige, permet de revenir en arrière (◀).
            // Seulement sur un film qui joue : sur un film arrete, RetroArch est deja en pause, et la
            // bascule relancerait le jeu.
            if (nowActive && !endPauseSent && end > 0 && frame >= end - EndPauseMargin && !paused)
            {
                await _ra.PauseToggleAsync(ct).ConfigureAwait(false);
                endPauseSent = true; paused = true;
                long? finDu1LC;
                lock (_gate) { _paused = true; finDu1LC = _finDu1LC; }
                // Le 1LC s'arrete a la premiere vie perdue : le spectateur sait pourquoi l'image se fige.
                if (finDu1LC is not null) _bandeau?.ShowTop("1LC", Texte("replay_1lc_end"), Texte("replay_1lc_end_sub"), 8000);
            }

            // Avant le PREMIER « actif », la lecture DÉMARRE (handshake réseau lent sur borne faible) :
            // on n'interprète PAS « inactif » comme une fin — on attend, tant que RetroArch vit
            // (proc.HasExited couvre sa mort). Garde : si jamais confirmée (~60 s), on abandonne proprement.
            if (!started)
            {
                if (++startWait >= 120) { _logger.LogWarning("Replay {ReplayId} : lecture jamais confirmée (~60 s) — abandon.", _replayId); Finish("démarrage non confirmé"); return; }
            }
            // Secours (APRÈS démarrage) : inactif hors pause et pas au point de fin = fin/blocage → terminé.
            else if (active is not { Active: true } && !paused && !endPauseSent) { if (++idle >= 8) { Finish("fin (inactif)"); return; } }
            else idle = 0;

            // Sécurité : figé à la fin, frame inchangée trop longtemps (~100 s) → fermeture auto.
            if (endPauseSent && paused && frame == lastHoldFrame) { if (++endHold >= 200) { Finish("fin (auto)"); return; } }
            else endHold = 0;
            lastHoldFrame = frame;

            try { await Task.Delay(750, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    private void Finish(string reason)
    {
        Process? proc;
        string? replayId;
        lock (_gate)
        {
            if (_state is ReplayPlaybackState.Idle) return;
            proc = _process; _process = null; _state = ReplayPlaybackState.Finished; _paused = false; replayId = _replayId;
        }
        try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
        _logger.LogInformation("Replay : lecture terminée ({Reason}).", reason);
        _ = Publish("replay.finished", new { replayId, reason });
        lock (_gate) { if (_state is ReplayPlaybackState.Finished) { _state = ReplayPlaybackState.Idle; _replayId = null; _frame = 0; _card = null; } }
    }

    private PlayResult Fail(ReplayErrorCode code, string? detail = null)
    {
        string? replayId;
        lock (_gate) { _state = ReplayPlaybackState.Error; _error = code; _errorDetail = detail; replayId = _replayId; }
        _logger.LogWarning("Replay : lecture refusée/échouée : {Code} {Detail}", code, detail ?? string.Empty);
        // Qui attend la lecture (le panneau de classement) l'apprend tout de suite, au lieu de
        // garder sa boite « lancement » jusqu'a son filet de 45 s.
        _ = Publish("replay.failed", new { ReplayId = replayId, Code = code.ToString() });
        // Le jeu ou son coeur manquent : le joueur le lit, c'est ici qu'il peut agir.
        if (code == ReplayErrorCode.RomNotFound) AnnoncerLEchec("replay_rom_missing", "replay_rom_missing_sub");
        else if (code is ReplayErrorCode.CoreNotFound or ReplayErrorCode.RuntimeIncompatible) AnnoncerLEchec("replay_core_missing", "replay_core_missing_sub");
        return new PlayResult(false, "error", code);
    }

    /// <summary>
    /// ON CHERCHE LE REPLAY (demande user du 2026-10-02) : il n'est pas sur cette borne, il faut le
    /// trouver avant de le telecharger. Sans un mot, le joueur croyait que rien ne se passait.
    /// </summary>
    private void AnnoncerLaRecherche()
        => _bandeau?.ShowTop("REPLAY", Texte("replay_searching"), Texte("replay_searching_sub"), 4000);

    /// <summary>La lecture n'aura pas lieu, et le joueur sait pourquoi.</summary>
    private void AnnoncerLEchec(string titre, string sousTitre)
        => _bandeau?.ShowTop("REPLAY", Texte(titre), Texte(sousTitre), 9000, alerte: true);

    private async Task Publish(string type, object payload)
    {
        try { await _bus.PublishAsync(new EventEnvelope { Type = type, Payload = payload }).ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Replay : publication event {Type} échouée", type); }
    }

    // ── fiche performance (overlay) ──
    private static readonly CultureInfo Fr = new("fr-FR");
    private static readonly HashSet<string> RegionTokens = new(StringComparer.OrdinalIgnoreCase)
    { "usa", "europe", "japan", "world", "eu", "us", "jp", "en", "fr", "de", "es", "it",
      "rev", "proto", "beta", "demo", "sample", "unl", "pd" };

    // Récupère score+rang+joueur du serveur pour un replay dont la méta ne les a pas
    // (estampillé AVANT la corrélation score↔replay), met à jour la carte affichée (via
    // /state) et estampille la méta locale (permanent : plus de fetch la fois suivante).
    // Best-effort : silencieux si non appairé / hors-ligne / replay inconnu du serveur.
    private async Task BackfillCardAsync(string replayId, CancellationToken ct, string? regle = null)
    {
        try
        {
            var credential = _devices.GetCredential();
            if (string.IsNullOrEmpty(credential)) return;

            var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(RetroBat.Api.Infrastructure.NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-NELFEPLAY-DEVICE", credential);

            using var resp = await client.GetAsync(
                $"/api/v1/agent/scores/replay-card?replay_id={Uri.EscapeDataString(replayId)}"
                + (regle is null ? "" : $"&ruleset={Uri.EscapeDataString(regle)}"), ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return;

            long? score = root.TryGetProperty("score", out var sv) && sv.TryGetInt64(out var s) ? s : (long?)null;
            int? rank = root.TryGetProperty("rank", out var rv) && rv.TryGetInt32(out var r) ? r : (int?)null;
            var player = root.TryGetProperty("player", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : null;
            if (score is null && rank is null) return;

            // Le 1LC : la lecture se fige a la premiere vie perdue (le figeage de fin s'y arme), et
            // sa carte n'ecrase pas celle du 1CC gardee sur la borne.
            long? arret = regle is not null && root.TryGetProperty("stop_frame", out var stv) && stv.TryGetInt64(out var st) && st > 0 ? st : null;
            lock (_gate)
            {
                // LE JOUEUR DU RECORD (2026-10-10) : le replay d'un autre joueur, lu sur cette borne, s'affichait au
                // nom de son proprietaire. La plateforme ne donne une carte que pour un score publie : il est certifie.
                if (_card is not null && string.Equals(_replayId, replayId, StringComparison.Ordinal))
                    _card = CompleterLaCarte(_card, score, rank, player);
                if (arret is { } f && string.Equals(_replayId, replayId, StringComparison.Ordinal)) _finDu1LC = f;
            }
            if (regle is not null)
            {
                _logger.LogInformation("Replay {Id} lu pour le 1LC : score={Score} rang={Rank} arret={Arret}", replayId, score, rank, arret);
                return;
            }
            var meta = _meta.GetMeta(replayId);
            if (meta is not null)
            {
                _meta.SaveMeta(meta with
                {
                    ScoreValue = score,
                    Rank = rank,
                    Player = string.IsNullOrWhiteSpace(player) ? meta.Player : player,
                });
            }
            _logger.LogInformation("Replay carte backfill {Id} : score={Score} rang={Rank}", replayId, score, rank);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Replay carte backfill impossible.");
        }
    }

    private readonly RetroBat.Api.Infrastructure.CabinetLocale _locale;

    /// <summary>
    /// La fiche du record. La date suit la culture de la borne (« 13 sept. 2026 » en francais,
    /// « 13 Sep 2026 » en anglais) : elle etait figee en fr-FR, sur toutes les bornes.
    /// </summary>
    private static ReplayCard BuildCard(ReplayManifest m, ReplayLocalMetadata? meta, string? pseudo, CultureInfo culture, string joueurParDefaut)
    {
        var game = PrettifyGame(m.Game);
        var system = PrettifyWords(m.Game.SystemId);
        var date = m.CreatedAt.ToLocalTime().ToString("dd MMM yyyy", culture);
        // Joueur = pseudo de la borne appairée (l'auteur du record sur CETTE machine) ;
        // « JOUEUR » seulement si non appairé. Le rang reste à brancher sur le scoring ;
        // le score existe dans ScoreLink mais reste null tant que la corrélation n'y écrit
        // pas. Certifié = replay publié (état de publication).
        // Player/score/rang viennent en priorité de la méta estampillée au scellement
        // (le vrai record) ; sinon on retombe sur le pseudo appairé (player) et le
        // snapshot du manifeste (score). Le rang n'existe que via la méta.
        var player = JoueurDeLaCarte(meta, pseudo, joueurParDefaut);
        var score = meta?.ScoreValue ?? m.ScoreLink?.ScoreValueSnapshot;
        int? rank = meta?.Rank;
        var certified = string.Equals(meta?.PublicationState, "published", StringComparison.OrdinalIgnoreCase);
        return new ReplayCard(game, system, date, player, score, rank, certified);
    }

    /// <summary>
    /// La carte completee par la plateforme : score, rang, et le joueur du record quand elle le donne. Elle ne repond
    /// que pour un score publie, d'ou « certifie ».
    /// </summary>
    internal static ReplayCard CompleterLaCarte(ReplayCard carte, long? score, int? rank, string? player)
        => carte with
        {
            Score = score ?? carte.Score,
            Rank = rank ?? carte.Rank,
            Player = string.IsNullOrWhiteSpace(player) ? carte.Player : player.Trim(),
            Certified = true,
        };

    /// <summary>
    /// Le joueur de la carte avant toute reponse de la plateforme. Le pseudo de la borne ne vaut que pour un replay
    /// enregistre ICI ; un replay venu d'ailleurs (recu a la lecture, ou replique) attend le joueur que la plateforme
    /// donne (BackfillCardAsync) : jusque-la, « JOUEUR ».
    /// </summary>
    internal static string JoueurDeLaCarte(ReplayLocalMetadata? meta, string? pseudo, string joueurParDefaut)
        => !string.IsNullOrWhiteSpace(meta?.Player) ? meta!.Player!
            : (EnregistreIci(meta) && !string.IsNullOrWhiteSpace(pseudo) ? pseudo! : joueurParDefaut);

    /// <summary>Ce replay a-t-il ete enregistre par cette borne ?</summary>
    private static bool EnregistreIci(ReplayLocalMetadata? meta) => meta is { CreatedByThisDevice: true };

    private static string PrettifyGame(ReplayGame g)
    {
        if (!string.IsNullOrWhiteSpace(g.RomGroup)) return PrettifyWords(g.RomGroup!);
        var seg = g.GameId.Contains('/') ? g.GameId[(g.GameId.LastIndexOf('/') + 1)..] : g.GameId;
        var words = seg.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(w => !RegionTokens.Contains(w));
        return PrettifyWords(string.Join(' ', words));
    }

    private static string PrettifyWords(string raw)
    {
        var s = raw.Replace('-', ' ').Replace('_', ' ').Trim();
        if (s.Length == 0) return raw;
        return Fr.TextInfo.ToTitleCase(s.ToLowerInvariant());
    }
}

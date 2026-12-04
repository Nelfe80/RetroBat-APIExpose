using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Netplay;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// La vie MULTIPLAYER de cette borne : ses gamerooms, ses invitations, et le sondage qui les tient a
/// jour (CDC MULTIPLAYER v2.5, lot M3).
///
/// Le sondage part toutes les 2 s tant que le joueur attend, decompte ou joue (l'hote qui se tait
/// deux minutes perd sa partie), toutes les 5 s dans la collection MULTIPLAYER, toutes les 10 s quand
/// quelqu'un est devant la borne, toutes les 5 min quand personne n'y est, une fois par minute pendant
/// une partie en solo ; le site peut imposer sa cadence (<c>poll_after</c>), voir <see cref="Cadence"/>. Il dit a la
/// plateforme si le joueur a appuye sur un bouton depuis le dernier sondage : une minute sans appui
/// et il ne compte plus dans ses gamerooms (V24-10).
///
/// L'etat publie sur le bus (<c>multiplayer.state</c>) ne porte JAMAIS les mots de passe netplay :
/// il part vers le WebSocket et l'UDP de l'API. Seul le lancement (lot M4) lit la session complete.
/// </summary>
public sealed class MultiplayerSessionService : BackgroundService
{
    public const string EvenementEtat = "multiplayer.state";

    internal static readonly TimeSpan PeriodeActive = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Quelqu'un est devant la borne (un geste depuis moins de <see cref="AbsenceAvantLeRepos"/>) : le site le montre « en
    /// ligne » a ses amis tant qu'il a sonde depuis moins de 30 s (GameroomRules::SILENCE_SECONDES), d'ou 10 s.
    /// </summary>
    internal static readonly TimeSpan PeriodeJoueurPresent = TimeSpan.FromSeconds(10);

    /// <summary>
    /// AU REPOS (charge du 14/11 : 98,6 % des 41 000 sondages du jour partaient toutes les 10 s d'une borne ou personne ne
    /// jouait) : personne devant la borne, ni salle ni invitation. Le premier geste reveille le sondage tout de suite :
    /// une invitation d'ami (valable 24 h) parait des que quelqu'un touche la borne.
    /// </summary>
    internal static readonly TimeSpan PeriodeAuRepos = TimeSpan.FromMinutes(5);

    /// <summary>
    /// AU REPOS, BORNE QUI N'A QUE NELFEPLAY ADVENTURE (26/11) : MULTIPLAYER cache, la collection d'aventures visible (par defaut) fait sonder
    /// la borne comme avant. Une invitation d'aventure vaut 7 jours et une aventure se reprend a la demande : un sondage toutes les 15 minutes
    /// au repos (96 par jour, trois fois moins que les 5 minutes de MULTIPLAYER) ; des qu'on est dans la collection, qu'un joueur est la ou
    /// qu'une salle existe, les cadences sont les memes.
    /// </summary>
    internal static readonly TimeSpan PeriodeAuReposAdventure = TimeSpan.FromMinutes(15);

    /// <summary>Sans geste depuis ce temps, personne n'est devant la borne.</summary>
    internal static readonly TimeSpan AbsenceAvantLeRepos = TimeSpan.FromMinutes(5);

    /// <summary>
    /// UNE PARTIE EN SOLO, sans salle : AUCUN sondage tant qu'elle dure (decision du user du 14/11, qui remplace le
    /// message d'invitation en partie du 28/10) ; la boucle ne fait que patienter a ce rythme, et sonde des la fin.
    /// </summary>
    internal static readonly TimeSpan PeriodeEnPartieSolo = TimeSpan.FromSeconds(60);

    /// <summary>
    /// UN SONDAGE AU DEPART D'UNE PARTIE SOLO (point 3 du site, 14/11) : DESACTIVE, a la decision du user (« aucun sondage
    /// pendant une partie solo »). Le site garde un ami « en partie » sur le prevol World Scoring ou la candidature au direct
    /// partage ; une partie hors World Scoring et hors direct ne lui donne aucun signal, et l'ami disparait de INVITE FRIENDS
    /// 75 s apres son dernier sondage d'ES. L'activer couterait un appel par partie : a l'evenement <c>ui.game.started</c>,
    /// un seul <c>SonderAsync</c> avec <c>playing=true</c> (la boucle ne sonde plus ensuite jusqu'a la fin de partie).
    /// Rien ne le lit pour l'instant.
    /// </summary>
    internal const bool SondageAuDepartDUnePartieSolo = false;

    /// <summary>Dans la collection MULTIPLAYER, sans salle : une proposition d'un joueur suivi arrive vite.</summary>
    internal static readonly TimeSpan PeriodeDansLaCollection = TimeSpan.FromSeconds(5);

    /// <summary>La cadence que le site peut demander (<c>poll_after</c>, en secondes) est bornee ici.</summary>
    internal static readonly TimeSpan PlancherDuSite = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan PlafondDuSite = TimeSpan.FromMinutes(10);

    /// <summary>Le recul apres des echecs : jamais plus de 20 s quand une salle attend (l'hote muet 2 min la perd).</summary>
    internal static readonly TimeSpan PlafondDuReculOccupe = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan PlafondDuRecul = TimeSpan.FromMinutes(5);

    private readonly MultiplayerClient _client;
    private readonly MultiplayerCollectionSyncService _collection;
    private readonly NetplayRelayPicker? _relais;
    private readonly IEventBus? _bus;
    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly ILogger<MultiplayerSessionService>? _journal;
    private readonly SemaphoreSlim _sondage = new(1, 1);
    private readonly object _verrou = new();
    private readonly IDisposable? _abonnement;
    private volatile bool _appui;
    private MultiplayerEtat _etat = MultiplayerEtat.Vide;
    private CancellationTokenSource _reveil = new();

    /// <summary>Le dernier geste devant la borne (appui, jeu ou systeme choisi dans ES). Au demarrage : quelqu'un vient de l'allumer.</summary>
    private long _dernierGesteTicks = DateTime.UtcNow.Ticks;

    /// <summary>La cadence demandee par le site au dernier sondage (<c>poll_after</c>), ou null.</summary>
    private TimeSpan? _cadenceDuSite;

    /// <summary>Les sondages rates d'affilee : le suivant recule.</summary>
    private int _echecs;


    public MultiplayerSessionService(
        MultiplayerClient client,
        MultiplayerCollectionSyncService collection,
        IOptionsMonitor<ApiExposeOptions> options,
        NetplayRelayPicker? relais = null,
        IEventBus? bus = null,
        ILogger<MultiplayerSessionService>? journal = null)
    {
        _client = client;
        _collection = collection;
        _options = options;
        _relais = relais;
        _bus = bus;
        _journal = journal;
        // Tout appui sur la borne compte comme presence : le joueur est la.
        _abonnement = _bus?.Subscribe<EventEnvelope>(e =>
        {
            switch (e.Type)
            {
                case "panel.input.pressed":
                    _appui = true;
                    Geste(DateTime.UtcNow);
                    break;
                case "ui.game.selected.raw" or "ui.system.selected.raw":
                    Geste(DateTime.UtcNow);
                    break;
                case "ui.game.ended":
                    // La partie finie : un sondage tout de suite, le site sait le joueur revenu.
                    _ = Task.Run(Reveiller);
                    break;
            }
        });
    }

    /// <summary>
    /// Un geste devant la borne. Si elle etait au repos (personne depuis 5 min), le sondage part tout de suite : une
    /// invitation qui attendait parait sans attendre le tic suivant.
    /// </summary>
    internal void Geste(DateTime maintenantUtc)
    {
        var avant = new DateTime(Interlocked.Exchange(ref _dernierGesteTicks, maintenantUtc.Ticks), DateTimeKind.Utc);
        if (maintenantUtc - avant >= AbsenceAvantLeRepos)
        {
            // Hors du fil du bus : le sondage ne part pas depuis le fil des manettes.
            _ = Task.Run(Reveiller);
        }
    }

    /// <summary>Quelqu'un est-il devant la borne ? Un geste depuis moins de 5 min, ou un panneau MULTIPLAYER ouvert.</summary>
    internal bool JoueurPresent(DateTime maintenantUtc)
        => PanneauOuvert || maintenantUtc - new DateTime(Interlocked.Read(ref _dernierGesteTicks), DateTimeKind.Utc) < AbsenceAvantLeRepos;

    /// <summary>Une partie tourne sur la borne (solo ou non : une salle se lit a part, par <see cref="MultiplayerEtat.Occupe"/>).</summary>
    private bool PartieEnCours() => EnPartie?.Invoke() ?? UnJeuTourne();

    /// <summary>
    /// L'ATTENTE AVANT LE PROCHAIN SONDAGE (lot 4 bis C-1, 14/11). Dans l'ordre : une partie en solo sans salle (1 par
    /// minute), la cadence demandee par le site (bornee de 2 s a 10 min), une salle (2 s), la collection MULTIPLAYER ou une
    /// invitation devant quelqu'un (5 s), quelqu'un devant la borne (10 s), personne (5 min). Apres des echecs, le recul double l'attente,
    /// jusqu'a 20 s avec une salle et 5 min sinon. Les attentes d'au moins 30 s sont dispersees de plus ou moins 10 %
    /// (<paramref name="alea"/> de 0 a 1) : les bornes ne repartent pas toutes ensemble apres une coupure du site.
    /// </summary>
    internal static TimeSpan Cadence(bool salle, bool invitation, bool enPartieSolo, bool dansLaCollection, bool joueurPresent,
        TimeSpan? duSite, int echecs, double alea, bool reposLent = false)
    {
        TimeSpan attente;
        if (enPartieSolo && !salle)
        {
            attente = PeriodeEnPartieSolo;
        }
        else if (duSite is { } demandee)
        {
            attente = demandee < PlancherDuSite ? PlancherDuSite : demandee > PlafondDuSite ? PlafondDuSite : demandee;
        }
        else
        {
            // Une invitation sans salle (une invitation d'ami vit 24 h) ne garde plus la borne a 2 s : 5 s si quelqu'un
            // est la (repondre fait partir un sondage tout de suite), le repos sinon, le premier geste reveille.
            attente = salle ? PeriodeActive
                : dansLaCollection || (invitation && joueurPresent) ? PeriodeDansLaCollection
                : joueurPresent ? PeriodeJoueurPresent
                : reposLent ? PeriodeAuReposAdventure
                : PeriodeAuRepos;
        }

        if (echecs > 0)
        {
            var plafond = salle ? PlafondDuReculOccupe : PlafondDuRecul;
            var recul = TimeSpan.FromTicks(attente.Ticks * (1L << Math.Min(echecs, 8)));
            attente = recul > plafond ? (attente > plafond ? attente : plafond) : recul;
        }

        if (attente >= TimeSpan.FromSeconds(30))
        {
            attente = TimeSpan.FromTicks((long)(attente.Ticks * (0.9 + 0.2 * Math.Clamp(alea, 0, 1))));
        }

        return attente;
    }

    /// <summary>L'etat courant, mots de passe compris : pour le panneau et le lancement, jamais pour le bus.</summary>
    public MultiplayerEtat Etat
    {
        get { lock (_verrou) return _etat; }
    }

    /// <summary>Le panneau MULTIPLAYER est-il ouvert ? Fermer le panneau veut dire attendre depuis « Votre selection ».</summary>
    public bool PanneauOuvert { get; set; }

    /// <summary>
    /// La gameroom dont le jeu demarre sur cette borne, du lancement jusqu'a l'arrivee de l'emulateur (le lanceur la pose,
    /// voir MultiplayerLaunchService) ; null sinon. Pendant ce temps, ni l'appui long ni B maintenu ne touchent a la salle :
    /// le 25/10, une salle quittee pendant un demarrage de 48 s a fait refuser la session (409), et l'invite n'a jamais pu
    /// se connecter.
    /// </summary>
    public string? LancementEnCours { get; set; }

    /// <summary>Un changement d'etat, pour le panneau.</summary>
    public event Action<MultiplayerEtat>? Change;

    /// <summary>Les propositions du dernier sondage (des joueurs suivis qui attendent), a trier par le panneau.</summary>
    public event Action<IReadOnlyList<MultiplayerProposition>>? Propositions;

    /// <summary>
    /// La borne montre-t-elle la collection MULTIPLAYER, hors partie ? Pose par le panneau, dit a chaque sondage : la
    /// plateforme ne propose un joueur, et ne propose a un joueur, que dans ce cas.
    /// </summary>
    public Func<bool>? DansLaCollection { get; set; }

    /// <summary>Un jeu tourne sur cette borne : on ne quitte rien sous les pieds du joueur.</summary>
    internal Func<bool> UnJeuTourne { get; set; } = RetroBat.Api.Infrastructure.EmulatorForeground.EmulateurDeJeuTourne;

    /// <summary>Le joueur est en partie (ou devant son ecran de fin) : le site met l'echeance de ses invitations en pause (30/10).</summary>
    public Func<bool>? EnPartie { get; set; }

    /// <summary>Le sondage tourne des qu'une des deux collections (MULTIPLAYER, NelfePlay Adventure) est allumee : les gamerooms d'aventure passent par lui.</summary>
    /// <summary>MULTIPLAYER cache et NelfePlay Adventure visible : la borne ne sonde que pour les aventures.</summary>
    private bool SeulementAdventure => _options.CurrentValue.NelfePlay is { Enabled: true, ShowMultiplayerCollection: false, ShowAdventureCollection: true };

    private bool Active => _options.CurrentValue.NelfePlay is { Enabled: true } np && (np.ShowMultiplayerCollection || np.ShowAdventureCollection);

    /// <summary>Ce que la borne se donne pour dire son depart a la plateforme, l'arret de l'API n'attend pas plus.</summary>
    private static readonly TimeSpan DelaiDuDepart = TimeSpan.FromSeconds(3);

    /// <summary>La borne attend ou joue dans cette gameroom (pas une gameroom finie, gardee pour son resultat).</summary>
    private static bool Engagee(MultiplayerRoom room) => room.State is "waiting" or "countdown" or "launching" or "playing";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var aVide = false;
            while (!stoppingToken.IsCancellationRequested)
            {
                var solo = false;
                if (Active)
                {
                    solo = Etat.Rooms.Count == 0 && PartieEnCours();
                    // JAMAIS DE SONDAGE PENDANT UNE PARTIE EN SOLO (decision du user du 14/11, remplace celle du 28/10) :
                    // le tic continue, mais rien ne part au site avant la fin de la partie, qui reveille la boucle.
                    if (!solo)
                    {
                        aVide = aVide || await RepartirAVideAsync(stoppingToken).ConfigureAwait(false);
                        if (aVide)
                        {
                            await SonderAsync(stoppingToken).ConfigureAwait(false);
                        }
                    }
                }

                // L'etat d'apres le sondage : une salle rejointe pendant la partie fait repasser a 2 s.
                var etat = Etat;
                var attente = !Active ? PeriodeJoueurPresent
                    : Cadence(etat.Rooms.Count > 0, etat.Invitations.Count > 0, solo, DansLaCollection?.Invoke() == true,
                        JoueurPresent(DateTime.UtcNow), _cadenceDuSite, _echecs, Random.Shared.NextDouble(), SeulementAdventure);
                using var lie = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _reveil.Token);
                try
                {
                    await Task.Delay(attente, lie.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Reveille par une action du joueur : on sonde tout de suite.
                    lock (_verrou)
                    {
                        _reveil.Dispose();
                        _reveil = new CancellationTokenSource();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// L'API S'ARRETE (31/10/2026) : fermer RetroBat ne disait rien a la plateforme, qui gardait le joueur dans sa gameroom
    /// et lui lancait une partie. La borne quitte ses gamerooms en partant, sauf si un jeu tourne : il
    /// continue sans elle.
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await QuitterEnPartantAsync().ConfigureAwait(false);
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task QuitterEnPartantAsync()
    {
        var rooms = Etat.Rooms.Where(Engagee).ToList();
        if (rooms.Count == 0 || UnJeuTourne())
        {
            return;
        }

        using var limite = new CancellationTokenSource(DelaiDuDepart);
        foreach (var room in rooms)
        {
            await _client.QuitterAsync(room.Room, limite.Token, "shutdown").ConfigureAwait(false);
            _journal?.LogInformation("MULTIPLAYER : gameroom {Room} quittee, l'API s'arrete", room.Room);
        }
    }

    /// <summary>
    /// L'API DEMARRE (31/10/2026) : une gameroom d'une session passee, c'est une partie que personne n'a demandee
    /// ici. Elle se lancait une seconde apres le demarrage, sur un ES a peine ouvert, sans sortie. Avant son premier etat,
    /// la borne quitte ce qui reste, sauf si un jeu tourne deja. Faux tant que la plateforme n'a pas repondu : on
    /// recommence au tour suivant, et rien ne se lance d'ici la.
    /// </summary>
    internal async Task<bool> RepartirAVideAsync(CancellationToken ct)
    {
        var reponse = await _client.SonderAsync(false, PanneauOuvert, _relais?.MeilleurTempsMs, ct, DansLaCollection?.Invoke() == true,
            EnPartie?.Invoke()).ConfigureAwait(false);
        if (reponse is null || !reponse.Ok)
        {
            _echecs++;
            Poser(Etat with { Erreur = reponse?.Reason ?? "offline" });
            return false;
        }

        _echecs = 0;
        _cadenceDuSite = CadenceDemandee(reponse);
        if (UnJeuTourne())
        {
            return true;
        }

        foreach (var room in reponse.Rooms.Where(Engagee))
        {
            await _client.QuitterAsync(room.Room, ct, "restart").ConfigureAwait(false);
            _journal?.LogInformation("MULTIPLAYER : gameroom {Room} d'une session passee quittee au demarrage", room.Room);
        }

        return true;
    }

    /// <summary>
    /// L'APPUI LONG sur un jeu de la collection : « je veux jouer a ce jeu ». Rend la raison d'un
    /// refus (<c>not_multiplayer</c>, <c>selection_full</c>, <c>offline</c>…), ou null si le joueur
    /// est dans une gameroom. <paramref name="sorte"/> (28/10) : null pour l'appui long, sinon la gameroom publique
    /// (FOR PLAYERS…) ou d'amis (FOR FRIENDS) ou passer.
    /// </summary>
    public async Task<string?> RejoindreAsync(string cheminDuJeu, CancellationToken ct = default, string? sorte = null)
    {
        var jeu = JeuDe(cheminDuJeu);
        if (jeu is null)
        {
            return "not_multiplayer";
        }

        if (EstUneAventure(jeu))
        {
            // Pas de gameroom publique ni d'amis pour une aventure : sa seance est celle du site (de sorte « friends »).
            if (sorte is not null)
            {
                return null;
            }

            if (RejoindreUneAventure is null)
            {
                return "adventure_unavailable";
            }

            _appui = true;
            var refusAventure = await RejoindreUneAventure(jeu, ct).ConfigureAwait(false);
            if (refusAventure is null)
            {
                await SonderAsync(ct).ConfigureAwait(false);
            }

            return refusAventure;
        }

        if (_relais is not null && _relais.MeilleurTempsMs is null)
        {
            // La premiere mesure du relais : l'election de l'hote en a besoin (V24-12).
            await _relais.ChoisirAsync(ct).ConfigureAwait(false);
        }

        _appui = true;
        var reponse = await _client.RejoindreAsync(jeu.Game.Id, jeu.ContentKey, _relais?.MeilleurTempsMs, PanneauOuvert, ct,
            jeu.Game.Choices is { Count: > 0 } ? MesChoix(jeu.Game) : null, sorte,
            ProposeLesDeuxModes(jeu) ? ModeVoulu(jeu.Game.Id) : null).ConfigureAwait(false);
        if (reponse is null)
        {
            return "offline";
        }

        if (!reponse.Ok)
        {
            return reponse.Reason ?? "refused";
        }

        _journal?.LogInformation("MULTIPLAYER : {Jeu} rejoint ({Room}{Sorte})", jeu.Game.Id, reponse.Room,
            reponse.Kind == MultiplayerSortes.Amis ? ", entre amis" : string.Empty);
        await SonderAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>B maintenu : le joueur quitte cette gameroom.</summary>
    public async Task<bool> QuitterAsync(string room, CancellationToken ct = default)
    {
        var reponse = await _client.QuitterAsync(room, ct).ConfigureAwait(false);
        Reveiller();
        return reponse?.Ok == true;
    }

    /// <summary>
    /// ADVENTURE (28/11) : l'ami invite dans la salle d'une aventure est aussi invite a l'aventure (voir <c>AdventureLancement.InviterALAventureAsync</c>) :
    /// sans cela il entrait dans la salle sans etre participant, et le site refusait l'activation de l'aventure.
    /// </summary>
    public Func<string, string, CancellationToken, Task<string?>>? InviterALAventure { get; set; }

    /// <summary>ADVENTURE (28/11) : celui qui entre dans la salle d'une aventure en devient participant (rend vrai s'il l'est apres l'appel).</summary>
    public Func<string, CancellationToken, Task<bool>>? DevenirParticipantDeLAventure { get; set; }

    /// <summary>ADVENTURE (28/11) : la touche X d'une salle d'aventure passe par le site d'Adventure (la seance ET la salle) ; rend (ok, raison).</summary>
    public Func<string, int, CancellationToken, Task<(bool Ok, string? Raison)>>? ReglerUneSeance { get; set; }

    /// <summary>ADVENTURE v2.2 : DUPLIQUER une aventure de la liste (le site cree la copie) ; rend (nom de la copie, raison du refus).</summary>
    public Func<string, CancellationToken, Task<(string? Nom, string? Raison)>>? DupliquerUneAventure { get; set; }

    /// <summary>INVITATIONS CIBLEES (04/12) : le nom d'une aventure invitee (notification d'ES, ligne du panneau) ; null si le site ne le dit pas.</summary>
    public Func<string, CancellationToken, Task<string?>>? NomDeLAventure { get; set; }

    private MultiplayerRoom? RoomParId(string room) => Etat.Rooms.FirstOrDefault(r => r.Room == room);

    /// <summary>FOR FRIENDS, touche X (28/10) : le nombre de joueurs que l'ouvreur attend. Rend la raison d'un refus, ou null.</summary>
    public async Task<string?> ReglerAsync(string room, int joueurs, CancellationToken ct = default)
    {
        _appui = true;
        if (RoomParId(room)?.AdventureId is { } aventure && ReglerUneSeance is { } regler)
        {
            // Une salle d'aventure : le site tient la seance (« players ») avec la salle, une seule route pour les deux.
            var (ok, raison) = await regler(aventure, joueurs, ct).ConfigureAwait(false);
            await SonderAsync(ct).ConfigureAwait(false);
            return ok ? null : raison ?? "refused";
        }

        var reponse = await _client.ReglerAsync(room, joueurs, ct).ConfigureAwait(false);
        await SonderAsync(ct).ConfigureAwait(false);
        return reponse is null ? "offline" : reponse.Ok ? null : reponse.Reason ?? "refused";
    }

    public async Task<string?> InviterAsync(string room, string poignee, CancellationToken ct = default)
    {
        if (RoomParId(room)?.AdventureId is { } aventure && InviterALAventure is { } inviter)
        {
            // Jamais bloquant : l'invitation de la salle part quand meme (l'ami peut etre deja participant, ou le site muet).
            try
            {
                await inviter(aventure, poignee, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                _journal?.LogDebug(ex, "ADVENTURE : invitation a l'aventure non posee");
            }
        }

        var reponse = await _client.InviterAsync(room, poignee, ct).ConfigureAwait(false);
        return reponse is null ? "offline" : reponse.Ok ? null : reponse.Reason ?? "refused";
    }

    public async Task<string?> RepondreAsync(string invitation, bool accepte, CancellationToken ct = default)
    {
        _appui = true;
        var aventure = accepte ? Etat.Invitations.FirstOrDefault(i => i.Invitation == invitation)?.Adventure : null;
        var reponse = await _client.RepondreAsync(invitation, accepte, _relais?.MeilleurTempsMs, ct).ConfigureAwait(false);
        Reveiller();
        if (reponse?.Ok == true && aventure is { Length: > 0 } && DevenirParticipantDeLAventure is { } devenir)
        {
            try
            {
                await devenir(aventure, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                _journal?.LogDebug(ex, "ADVENTURE : participation a l'aventure non posee");
            }
        }

        return reponse is null ? "offline" : reponse.Ok ? null : reponse.Reason ?? "refused";
    }

    public Task<IReadOnlyList<MultiplayerAmi>> AmisAsync(CancellationToken ct = default) => _client.AmisAsync(ct);

    // ── niveau NelfePlay : les choix du joueur ─────────────────────────────────────────────────

    private static string FichierDesChoix => Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, "state", "nelfeplay", "multiplayer-choix.json");

    private Dictionary<string, Dictionary<string, int>>? _choix;

    /// <summary>
    /// Les choix du joueur pour ce jeu : ceux de sa derniere partie (« le joueur est pret avec son dernier
    /// personnage », 00quater.5), gardes sur la borne ; sinon le defaut du catalogue.
    /// </summary>
    public IReadOnlyDictionary<string, int> MesChoix(MultiplayerGame jeu)
    {
        lock (_verrou)
        {
            _choix ??= LireLesChoix();
            var gardes = _choix.TryGetValue(jeu.Id, out var siens) ? siens : null;
            var choisis = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var choix in jeu.Choices ?? [])
            {
                // Plusieurs choix par place (v1.0 §8.2) : chacun sous sa cle, distincts entre eux.
                IReadOnlyList<int> equipe = choix.Picks > 1
                    ? choix.Equipe(rang => gardes is not null && gardes.TryGetValue(choix.CleDu(rang), out var v) ? v : null)
                    : [gardes is not null && gardes.TryGetValue(choix.Key, out var w) && choix.Values.Any(x => x.Value == w) ? w : choix.Default];
                for (var rang = 1; rang <= equipe.Count; rang++)
                {
                    choisis[choix.CleDu(rang)] = equipe[rang - 1];
                }
            }

            return choisis;
        }
    }

    /// <summary>
    /// ▲▼ : le choix voisin, garde sur la borne et envoye a la gameroom. <paramref name="rang"/> : lequel des choix de la place,
    /// qui en a <paramref name="nombre"/> (plusieurs choix par place, v1.0 §8.2). Rend la raison d'un refus, ou null.
    /// </summary>
    public async Task<string?> ChangerDeChoixAsync(string room, MultiplayerGame jeu, int pas, CancellationToken ct = default, IReadOnlySet<int>? prises = null,
        int rang = 1, int? nombre = null)
    {
        if (jeu.Choices is not { Count: > 0 } choix)
        {
            return "no_choice";
        }

        var actuels = MesChoix(jeu);
        var premier = choix[0];
        var nouveaux = new Dictionary<string, int>(actuels, StringComparer.Ordinal);
        if (premier.Picks > 1)
        {
            // Les autres choix de la place sont pris : une equipe n'a pas deux fois le meme personnage.
            var sesChoix = nombre ?? premier.Picks;
            rang = Math.Clamp(rang, 1, sesChoix);
            var miens = Enumerable.Range(1, sesChoix).Where(r => r != rang)
                .Select(r => actuels.TryGetValue(premier.CleDu(r), out var x) ? x : premier.DefautDu(r)).ToHashSet();
            // En manette d'equipe, un personnage pris par un coequipier est pris (le miroir entre camps reste permis).
            if (jeu.TeamRelay is not null && prises is not null)
            {
                miens.UnionWith(prises);
            }

            nouveaux[premier.CleDu(rang)] = premier.VoisineLibre(actuels.TryGetValue(premier.CleDu(rang), out var u) ? u : premier.DefautDu(rang), pas, miens);
        }
        else
        {
            nouveaux[premier.Key] = premier.Distinct && prises is { Count: > 0 }
                ? premier.VoisineLibre(actuels.TryGetValue(premier.Key, out var v) ? v : premier.Default, pas, prises)
                : premier.Voisine(actuels.TryGetValue(premier.Key, out var w) ? w : premier.Default, pas);
        }

        lock (_verrou)
        {
            _choix ??= LireLesChoix();
            _choix[jeu.Id] = nouveaux;
            EcrireLesChoix(_choix);
        }

        _appui = true;
        var reponse = await _client.ChoisirAsync(room, nouveaux, ct).ConfigureAwait(false);
        Reveiller();
        return reponse is null ? "offline" : reponse.Ok ? null : reponse.Reason ?? "refused";
    }

    private static Dictionary<string, Dictionary<string, int>> LireLesChoix()
    {
        try
        {
            return File.Exists(FichierDesChoix)
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(File.ReadAllText(FichierDesChoix)) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private void EcrireLesChoix(Dictionary<string, Dictionary<string, int>> choix)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FichierDesChoix)!);
            File.WriteAllText(FichierDesChoix, System.Text.Json.JsonSerializer.Serialize(choix), new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogDebug(ex, "MULTIPLAYER : choix non gardes");
        }
    }

    /// <summary>Le jeu MULTIPLAYER d'un fichier, tel que la collection l'a reconnu, ou null.</summary>
    public MultiplayerInstalledGame? JeuDe(string cheminDuJeu)
    {
        if (string.IsNullOrWhiteSpace(cheminDuJeu))
        {
            return null;
        }

        string cible;
        try
        {
            cible = Path.GetFullPath(cheminDuJeu.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        // UN JEU DES DEUX CATALOGUES (Lost Vikings Mega Drive, 26/11) : le fichier est le meme, c'est le CARROUSEL qui dit d'ou on le voit. Vu depuis la
        // collection Adventure, c'est le jeu d'Adventure (panneau ADVENTURE) ; vu depuis MULTIPLAYER ou son systeme, celui de MULTIPLAYER.
        var depuisAdventure = string.Equals(CarrouselCourant?.Invoke(), RetroBat.Api.Adventure.AdventureCollection.Nom, StringComparison.OrdinalIgnoreCase);
        var multiplayer = _collection.JeuxConnus();
        var adventure = JeuxSupplementaires?.Invoke() ?? [];
        return (depuisAdventure ? adventure.Concat(multiplayer) : multiplayer.Concat(adventure))
            .FirstOrDefault(jeu => string.Equals(Path.GetFullPath(jeu.Path), cible, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Le carrousel d'ES vu par l'API (<c>nelfeplay-adventure</c>, <c>nelfeplay-multiplayer</c>, un systeme...), pour savoir de quelle collection on voit un jeu.</summary>
    public Func<string?>? CarrouselCourant { get; set; }

    /// <summary>Ce jeu est-il un jeu de la collection NelfePlay Adventure (et non de MULTIPLAYER) ?</summary>
    public bool EstUneAventure(MultiplayerInstalledGame jeu) => (JeuxSupplementaires?.Invoke() ?? []).Any(j => ReferenceEquals(j, jeu))
        && !_collection.JeuxConnus().Any(j => ReferenceEquals(j, jeu));

    /// <summary>
    /// L'APPUI LONG sur un jeu de la collection NelfePlay Adventure (26/11) : ouvre ou reprend l'aventure de ce jeu et place le
    /// joueur dans la gameroom de la seance (voir <c>AdventureLancement</c>). Rend la raison d'un refus, ou null.
    /// </summary>
    public Func<MultiplayerInstalledGame, CancellationToken, Task<string?>>? RejoindreUneAventure { get; set; }

    /// <summary>Commencer une aventure de PLUS pour ce jeu (le panneau, onglet NEW ADVENTURE) ; meme forme que <see cref="RejoindreUneAventure"/>.</summary>
    public Func<MultiplayerInstalledGame, CancellationToken, Task<string?>>? NouvelleAventure { get; set; }

    /// <summary>Prendre une aventure de la liste de l'onglet NEW ADVENTURE comme aventure courante (sa seance s'ouvre) ; rend la raison d'un refus, ou null.</summary>
    public Func<MultiplayerInstalledGame, string, CancellationToken, Task<string?>>? ChoisirUneAventure { get; set; }

    /// <summary>
    /// Une aventure de la liste devient l'aventure courante : le joueur quitte la gameroom de son aventure d'avant (celle de ce jeu), puis la
    /// seance de la choisie s'ouvre. Rend la raison d'un refus, ou null.
    /// </summary>
    public async Task<string?> ChoisirAventureAsync(MultiplayerInstalledGame jeu, string aventure, CancellationToken ct = default)
    {
        if (ChoisirUneAventure is null || !EstUneAventure(jeu))
        {
            return "adventure_unavailable";
        }

        foreach (var room in Etat.Rooms.Where(r => r.AdventureId is not null && r.Game == jeu.Game.Id && r.State is "waiting" or "countdown" && r.AdventureId != aventure).ToList())
        {
            await QuitterAsync(room.Room, ct).ConfigureAwait(false);
        }

        _appui = true;
        var refus = await ChoisirUneAventure(jeu, aventure, ct).ConfigureAwait(false);
        if (refus is null)
        {
            await SonderAsync(ct).ConfigureAwait(false);
        }

        return refus;
    }

    /// <summary>Ce que l'onglet NEW ADVENTURE montre pour ce jeu (voir <c>AdventureLancement.AventuresDuJeuAsync</c>).</summary>
    public Func<MultiplayerInstalledGame, CancellationToken, Task<RetroBat.Api.Adventure.AventuresDuJeu>>? AventuresDuJeu { get; set; }

    /// <summary>
    /// NOUVELLE AVENTURE : le joueur quitte la gameroom de son aventure d'avant (celle de ce jeu), puis le site en ouvre une autre.
    /// Rend la raison d'un refus, ou null.
    /// </summary>
    public async Task<string?> NouvelleAventureAsync(MultiplayerInstalledGame jeu, CancellationToken ct = default)
    {
        if (NouvelleAventure is null || !EstUneAventure(jeu))
        {
            return "adventure_unavailable";
        }

        foreach (var room in Etat.Rooms.Where(r => r.AdventureId is not null && r.Game == jeu.Game.Id && r.State is "waiting" or "countdown").ToList())
        {
            await QuitterAsync(room.Room, ct).ConfigureAwait(false);
        }

        _appui = true;
        var refus = await NouvelleAventure(jeu, ct).ConfigureAwait(false);
        if (refus is null)
        {
            await SonderAsync(ct).ConfigureAwait(false);
        }

        return refus;
    }

    /// <summary>
    /// Les jeux d'une autre collection que les gamerooms peuvent aussi porter (NelfePlay Adventure, 26/11) : meme calcul de
    /// jeu et de contenu, un autre catalogue. Les identifiants d'Adventure ne recoupent jamais ceux de MULTIPLAYER (prefixe
    /// du jeu au catalogue Adventure, voir AdventureCatalogue).
    /// </summary>
    public Func<IReadOnlyList<MultiplayerInstalledGame>>? JeuxSupplementaires { get; set; }

    /// <summary>Les jeux d'Adventure : seulement pour une gameroom d'aventure (leurs identifiants sont ceux du site, sans prefixe).</summary>
    private IEnumerable<MultiplayerInstalledGame> Jeux(bool aventure)
        => aventure ? JeuxSupplementaires?.Invoke() ?? [] : _collection.JeuxConnus();

    private IEnumerable<MultiplayerInstalledGame> TousLesJeux()
        => _collection.JeuxConnus().Concat(JeuxSupplementaires?.Invoke() ?? []);

    /// <summary>
    /// Le jeu d'une gameroom sur cette borne : meme jeu ET meme contenu (un autre dump se desynchroniserait).
    /// Null quand la borne ne l'a pas.
    /// </summary>
    public MultiplayerInstalledGame? JeuDeLaRoom(MultiplayerRoom room)
        => Jeux(room.AdventureId is not null).FirstOrDefault(jeu => jeu.Game.Id == room.Game
            && string.Equals(jeu.ContentKey, room.Content, StringComparison.OrdinalIgnoreCase)) is { } trouve
            ? EnModeDeLaRoom(trouve, room)
            : null;

    /// <summary>
    /// LE MODE CLASSIC (02/12) : une salle CLASSIC d'un jeu MULTIPLAYER de niveau NelfePlay se joue avec le jeu tel que le niveau
    /// Classique le joue (<see cref="MultiplayerGame.EnClassic"/>) : pas de depart pret, pas d'injection, pas de roulement, pas
    /// de fin de rencontre lue donc pas d'ELO. Une salle d'aventure ou sans mode : le jeu inchange. Pur.
    /// </summary>
    internal static MultiplayerInstalledGame EnModeDeLaRoom(MultiplayerInstalledGame jeu, MultiplayerRoom room)
        => room.EstClassic && room.AdventureId is null && jeu.Game.EstNelfePlay ? jeu with { Game = jeu.Game.EnClassic() } : jeu;

    /// <summary>
    /// LE MODE QUE CE JOUEUR VEUT A L'OUVERTURE d'une salle de ce jeu (decision du user du 02/12) : <c>nelfeplay</c> par defaut,
    /// <c>classic</c> apres la touche L du panneau. Garde le temps de l'API ; seule la salle fait foi une fois ouverte.
    /// </summary>
    private readonly Dictionary<string, string> _modesVoulus = new(StringComparer.Ordinal);

    /// <summary>Le mode voulu pour ce jeu ; <c>nelfeplay</c> sans choix.</summary>
    public string ModeVoulu(string jeuId)
    {
        lock (_modesVoulus)
        {
            return _modesVoulus.TryGetValue(jeuId, out var mode) ? mode : MultiplayerModes.NelfePlay;
        }
    }

    /// <summary>Le mode voulu change : NELFEPLAY devient CLASSIC et inversement. Rend le nouveau mode.</summary>
    public string BasculerLeMode(string jeuId)
    {
        lock (_modesVoulus)
        {
            var suivant = _modesVoulus.TryGetValue(jeuId, out var actuel) && actuel == MultiplayerModes.Classic
                ? MultiplayerModes.NelfePlay
                : MultiplayerModes.Classic;
            _modesVoulus[jeuId] = suivant;
            return suivant;
        }
    }

    /// <summary>
    /// Ce jeu propose-t-il les deux modes ? Un jeu MULTIPLAYER de niveau NelfePlay avec son depart pret, hors Adventure : les jeux de
    /// niveau Classique ont toujours leurs succes en hardcore, sans choix.
    /// </summary>
    public bool ProposeLesDeuxModes(MultiplayerInstalledGame jeu) => !EstUneAventure(jeu) && jeu.Game.EstNelfePlay;

    /// <summary>Le jeu installe sur cette borne avec ce jeu ET ce contenu, ou null : rejoindre se desynchroniserait.</summary>
    public MultiplayerInstalledGame? JeuCompatible(string jeu, string contenu, bool aventure = false)
        => Jeux(aventure).FirstOrDefault(installe => installe.Game.Id == jeu
            && string.Equals(installe.ContentKey, contenu, StringComparison.OrdinalIgnoreCase));

    /// <summary>Le nom d'un jeu du catalogue, jamais traduit ; son identifiant s'il n'est pas sur cette borne.</summary>
    public string NomDuJeu(string id)
        => TousLesJeux().FirstOrDefault(jeu => jeu.Game.Id == id)?.Game.Name ?? id;

    /// <summary>Les places d'un jeu du catalogue (0 s'il n'est pas sur cette borne).</summary>
    public int PlacesDuJeu(string id)
        => TousLesJeux().FirstOrDefault(jeu => jeu.Game.Id == id)?.Game.Players ?? 0;

    /// <summary>Ce jeu concourt-il au 1CC MULTI (MultiplayerScoring.Concourt) ? Faux pour un jeu que la borne ne connait pas.</summary>
    public bool Concourt(string id)
        => _collection.JeuxConnus().FirstOrDefault(jeu => jeu.Game.Id == id) is { } connu && MultiplayerScoring.Concourt(connu.Game);

    /// <summary>Un sondage, tout de suite. Un seul a la fois.</summary>
    internal async Task SonderAsync(CancellationToken ct)
    {
        if (!await _sondage.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var appui = _appui;
            _appui = false;
            var reponse = await _client.SonderAsync(appui, PanneauOuvert, _relais?.MeilleurTempsMs, ct, DansLaCollection?.Invoke() == true,
                EnPartie?.Invoke()).ConfigureAwait(false);
            if (reponse is null || !reponse.Ok)
            {
                // L'appui n'est pas perdu : il partira au sondage suivant.
                _appui = _appui || appui;
                _echecs++;
                Poser(Etat with { Erreur = reponse?.Reason ?? "offline" });
                return;
            }

            _echecs = 0;
            _cadenceDuSite = CadenceDemandee(reponse);
            Poser(new MultiplayerEtat(reponse.Rooms, reponse.Invitations, null, DateTime.UtcNow, reponse.Conduct,
                reponse.Conduct is { SuspendedMs: > 0 } c ? DateTime.UtcNow.AddMilliseconds(c.SuspendedMs) : null));
            if (reponse.Proposals.Count > 0)
            {
                Propositions?.Invoke(reponse.Proposals);
            }
        }
        finally
        {
            _sondage.Release();
        }
    }

    /// <summary>La cadence que le site demande (<c>poll_after</c>, en secondes), ou null s'il n'en dit rien ou une valeur absurde.</summary>
    internal static TimeSpan? CadenceDemandee(MultiplayerReponse reponse)
        => reponse.PollAfter is { } secondes && double.IsFinite(secondes) && secondes > 0 ? TimeSpan.FromSeconds(Math.Min(secondes, 86400)) : null;

    /// <summary>Pour les tests : la cadence retenue du dernier sondage et le nombre d'echecs d'affilee.</summary>
    internal (TimeSpan? DuSite, int Echecs) EtatDuSondage => (_cadenceDuSite, _echecs);

    private void Poser(MultiplayerEtat etat)
    {
        bool change;
        lock (_verrou)
        {
            change = !etat.MemeAffichage(_etat);
            _etat = etat;
        }

        if (!change)
        {
            return;
        }

        Change?.Invoke(etat);
        _ = _bus?.PublishAsync(new EventEnvelope { Type = EvenementEtat, Payload = etat.SansSecrets() });
    }

    private void Reveiller()
    {
        lock (_verrou)
        {
            _reveil.Cancel();
        }
    }

    public override void Dispose()
    {
        _abonnement?.Dispose();
        _reveil.Dispose();
        _sondage.Dispose();
        base.Dispose();
    }
}

/// <summary>Ce que la borne sait de ses gamerooms et de ses invitations.</summary>
public sealed record MultiplayerEtat(
    IReadOnlyList<MultiplayerRoom> Rooms,
    IReadOnlyList<MultiplayerInvitation> Invitations,
    string? Erreur,
    DateTime? MisAJourUtc,
    MultiplayerConduite? Conduite = null,
    DateTime? SuspenduJusquaUtc = null)
{
    public static MultiplayerEtat Vide => new([], [], null, null);

    /// <summary>Le joueur attend, decompte, joue, ou a une invitation : le sondage va vite.</summary>
    public bool Occupe => Rooms.Count > 0 || Invitations.Count > 0;

    /// <summary>
    /// La forme publiable : la session netplay de l'hote est remplacee par le seul fait qu'elle
    /// existe. Le bus part vers le WebSocket et l'UDP : aucun mot de passe n'y passe.
    /// </summary>
    public object SansSecrets() => new
    {
        rooms = Rooms.Select(room => new
        {
            room = room.Room,
            game = room.Game,
            level = room.Level,
            max = room.Max,
            state = room.State,
            countdown_ms = room.CountdownMs,
            players = room.Players,
            launch = room.Launch is null ? null : new
            {
                role = room.Launch.Role,
                seat = room.Launch.Seat,
                players = room.Launch.Players,
                netplay_ready = room.Launch.Netplay is not null,
            },
            ended = room.Ended,
        }).ToList(),
        invitations = Invitations,
        error = Erreur,
    };

    /// <summary>Meme chose a l'ecran ? Le decompte compte : il change a chaque sondage.</summary>
    public bool MemeAffichage(MultiplayerEtat autre)
        => Erreur == autre.Erreur
           && System.Text.Json.JsonSerializer.Serialize(Rooms) == System.Text.Json.JsonSerializer.Serialize(autre.Rooms)
           && System.Text.Json.JsonSerializer.Serialize(Invitations) == System.Text.Json.JsonSerializer.Serialize(autre.Invitations);
}

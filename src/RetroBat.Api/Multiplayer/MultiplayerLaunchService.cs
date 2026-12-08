using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using RetroBat.Api.Controllers;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Netplay;
using ProgressionDuLancement = RetroBat.Api.Leaderboard.ProgressionDuLancement;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Models;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// LE LANCEMENT D'UNE PARTIE MULTIPLAYER (CDC MULTIPLAYER v2.5, lot M4), sur l'ordre de la plateforme :
///
///   - la borne elue HOTE (la mieux connectee, V24-12) lance le jeu en hote, attend que sa session
///     paraisse au lobby, et la publie a la gameroom ;
///   - chaque INVITE attend cette session, puis rejoint a sa place ; la borne tape pour lui le mot de
///     passe que RetroArch demande a l'ecran.
///
/// Le coeur et ses options sont imposes par le catalogue, la place N est la manette N du netplay, et
/// RetroAchievements est coupe pour la seance. Tout ce qui est pose dans la configuration de RetroArch
/// est rendu a la fin de la partie, et au demarrage suivant si l'API s'est arretee entre-temps.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MultiplayerLaunchService : IHostedService
{
    /// <summary>La plateforme rend la gameroom a l'attente au bout de 90 s sans session : on publie avant.</summary>
    private static readonly TimeSpan PatienceLobby = TimeSpan.FromSeconds(85);

    /// <summary>
    /// Le depart pret en pause attend les invites au plus ce temps apres la publication de la session (un lancement a pris
    /// 48 s sur une borne, le 25/10) ; au-dela, il reprend comme avant.
    /// </summary>
    private static readonly TimeSpan PatienceDesInvites = TimeSpan.FromSeconds(90);

    /// <summary>
    /// L'attente de l'arrivee REELLE de l'invite (journal de RetroArch : « a rejoint ... joueur N »), du jeu a l'hote jusqu'ici : la meme que la tenue de
    /// l'ecran de lancement (150 s). Au-dela, la rencontre est annulee (06/12).
    /// </summary>
    internal static readonly TimeSpan PatienceDeLArrivee = TimeSpan.FromSeconds(150);

    private readonly MultiplayerSessionService _session;
    private readonly MultiplayerClient _client;
    private readonly MultiplayerPanelService _panneau;
    private readonly NetplayRelayPicker _relais;
    private readonly NetplayLobbyClient _lobby;
    private readonly ApiContext _contexte;
    private readonly IEventBus _bus;
    private readonly IOptionsMonitor<ApiExposeOptions>? _options;
    private readonly NativeMultiplayerLaunch _native;

    /// <summary>ES se tait pendant la partie : il ne sait pas qu'un jeu tourne (retour du user du 26/10).</summary>
    private readonly SonDEmulationStation? _sonDEs;

    /// <summary>Sort de son paquet le jeu d'un fichier d'attente, qu'ES aurait extrait a son lancement (26/10).</summary>
    private readonly RetroBat.Api.Media.RomPackInstallerService? _gestionnaireDeRoms;

    /// <summary>Le bilan de fin de partie du wrapper : une rencontre classee s'annule sur triche (22/10).</summary>
    private readonly MultiplayerBilanDuWrapper _bilans;
    private readonly ILogger<MultiplayerLaunchService> _journal;
    private readonly object _verrou = new();
    private readonly HashSet<string> _lancees = new(StringComparer.Ordinal);
    private readonly MultiplayerDepartPret _depart;
    private readonly MultiplayerFinDeRencontre _fin;

    /// <summary>Les options de coeur retenues d'un lancement a l'autre (bloc <c>remember</c> du catalogue).</summary>
    private readonly MultiplayerOptionsRetenues _optionsRetenues;
    private readonly MultiplayerStatsMoteur _moteurDesStats;

    /// <summary>Le suivi des statistiques de la rencontre chez l'hote (profil du jeu) ; il rend ce qu'il a vu quand le guet s'arrete.</summary>
    private MultiplayerStatsSuivi? _suiviDesStats;

    /// <summary>Le meme suivi chez l'invite, pour son ecran de fin et son rapport.</summary>
    private MultiplayerStatsSuivi? _suiviDesStatsInvite;
    private string? _enCours;

    /// <summary>Le guet de la fin d'une rencontre NelfePlay, et la place gagnante qu'il a vue.</summary>
    private CancellationTokenSource? _guet;

    /// <summary>Le depart pret au ralenti jusqu'a l'arrivee des invites, puis garde a vitesse normale jusqu'a la fin (27/10).</summary>
    private readonly MultiplayerAttenteDesInvites _attente;
    private CancellationTokenSource? _gardeDeVitesse;
    private CancellationTokenSource? _annonceDuDepart;
    private long? _corrections;
    private CancellationTokenSource? _boucleDuDepart;
    private CancellationTokenSource? _suiviDesInvites;

    /// <summary>La manette passee au joueur courant d'un jeu a tour (v1.0 §8.3), chez l'hote comme chez l'invite.</summary>
    private readonly MultiplayerRelaisDeLaManette _manette;

    /// <summary>Le message de la manette d'equipe sans traduction.</summary>
    internal const string MessageDeLaMainParDefaut = "Your turn!";
    private CancellationTokenSource? _relaisDeLaManette;
    /// <summary>L'issue que le guet a lue : la place gagnante, et le rang de chaque humain pour une fin a plusieurs.</summary>
    private MultiplayerIssue? _issue;

    /// <summary>La meme, lue chez l'invite : son ecran de fin classe les joueurs avant que le site reponde.</summary>
    private MultiplayerIssue? _issueInvite;

    /// <summary>L'issue d'une coop a fin lue (mission accomplie ou GAME OVER), chez l'hote puis chez l'invite.</summary>
    private MultiplayerFinDeMission? _mission;

    private MultiplayerFinDeMission? _missionInvite;

    /// <summary>L'issue dite au journal : « la place 2 gagne », « match nul », ou les rangs (« 1:1 3:2 2:3 »).</summary>
    private static string DireLIssue(MultiplayerIssue issue)
        => issue.Rangs.Count > 0
            ? "rangs " + string.Join(' ', issue.Rangs.Select(r => r.Seat + ":" + r.Rank + (r.Camp is { } c ? "/camp " + c : string.Empty)))
            : issue.Gagnante == MultiplayerResultats.MatchNul ? "match nul" : "la place " + issue.Gagnante + " gagne";

    /// <summary>L'etat d'un depart pret pose dans l'emplacement reserve de RetroArch, retire a la fin de la partie.</summary>
    private string? _etatPose;

    /// <summary>La sortie du lanceur de la derniere partie : ses reglages se rendent alors (voir AttendreLaFinAsync).</summary>
    private Task? _sortie;

    public MultiplayerLaunchService(
        MultiplayerSessionService session,
        MultiplayerClient client,
        MultiplayerPanelService panneau,
        NetplayRelayPicker relais,
        NetplayLobbyClient lobby,
        ApiContext contexte,
        IEventBus bus,
        ILogger<MultiplayerLaunchService> journal,
        SonDEmulationStation? sonDEs = null,
        RetroBat.Api.Media.RomPackInstallerService? gestionnaireDeRoms = null,
        IOptionsMonitor<ApiExposeOptions>? options = null)
    {
        _options = options;
        _native = new NativeMultiplayerLaunch(journal);
        _sonDEs = sonDEs;
        _gestionnaireDeRoms = gestionnaireDeRoms;
        _session = session;
        _client = client;
        _panneau = panneau;
        _relais = relais;
        _lobby = lobby;
        _contexte = contexte;
        _bus = bus;
        _journal = journal;
        _bilans = new MultiplayerBilanDuWrapper(bus);
        _depart = new MultiplayerDepartPret(new CommandesRetroArchUdp());
        _attente = new MultiplayerAttenteDesInvites(new CommandesRetroArchUdp());
        _fin = new MultiplayerFinDeRencontre(new CommandesRetroArchUdp());
        _optionsRetenues = new MultiplayerOptionsRetenues(MultiplayerOptionsRetenues.CheminParDefaut, journal);
        _manette = new MultiplayerRelaisDeLaManette(new CommandesRetroArchUdp(), journal);
        _moteurDesStats = new MultiplayerStatsMoteur(new CommandesRetroArchUdp());
        _panneau.RencontreClasseeEnCours = () => RencontreClasseeEnCours;
    }

    private static string RacineRetroArch => Path.Combine(RetroBatPaths.RetroBatRoot, "emulators", "retroarch");

    private static string ConfigRetroArch => Path.Combine(RacineRetroArch, "retroarch.cfg");

    private static string OptionsDesCoeurs => Path.Combine(RacineRetroArch, "retroarch-core-options.cfg");

    private static string Journal => Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "multiplayer-lancement.json");

    /// <summary>Une partie MULTIPLAYER tourne-t-elle sur cette borne ?</summary>
    public bool EnPartie
    {
        get { lock (_verrou) return _enCours is not null; }
    }

    /// <summary>
    /// Une rencontre classee (ELO) tourne-t-elle sur cette borne ? Une invitation recue n'y parait pas : elle attend le retour
    /// dans ES (decision du user du 28/10).
    /// </summary>
    public bool RencontreClasseeEnCours
    {
        get
        {
            string? room;
            lock (_verrou)
            {
                room = _enCours;
            }

            return room is not null && _session.Etat.Rooms.FirstOrDefault(r => r.Room == room) is { } salle
                && _session.JeuDeLaRoom(salle)?.Game.ClassePour(PlacesDe(salle)) == true;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // A queued command may still be owned by ES after APIExpose restarts.
        try
        {
            if (_native.ReadOwner() is { } owner)
            {
                lock (_verrou)
                {
                    _enCours = owner.Room;
                    _lancees.Add(owner.Room);
                }
                _session.Change += SurChangement;
                _ = ReprendreApresLeLanceurAsync(owner);
                return Task.CompletedTask;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            _journal.LogError(ex, "MULTIPLAYER : journal de session native illisible, réglages conservés");
            return Task.CompletedTask;
        }

        RendreAuDemarrage();
        _session.Change += SurChangement;
        return Task.CompletedTask;
    }

    private async Task ReprendreApresLeLanceurAsync(NativeMultiplayerLaunch.Owner owner)
    {
        try
        {
            using var process = await _native.TrackAsync(owner.SessionId, null, TimeSpan.Zero).ConfigureAwait(false);
            if (process is not null) await process.WaitForExitAsync().ConfigureAwait(false);
            RendreAuDemarrage();
            _native.Clean(owner.SessionId);
            lock (_verrou) _enCours = null;
            SurChangement(_session.Etat);
        }
        catch (Exception ex)
        {
            _journal.LogError(ex, "MULTIPLAYER : reprise de la session {Session} interrompue", owner.SessionId);
        }
    }

    private void RendreAuDemarrage()
    {
        try
        {
            // Une partie interrompue par l'arret de l'API a laisse ses reglages : on les rend.
            var rendus = RetroArchConfigEdit.RendreLeJournal(Journal);
            if (rendus > 0)
            {
                _journal.LogInformation("MULTIPLAYER : reglages d'une partie interrompue rendus ({Fichiers} fichiers)", rendus);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : reglages d'une partie interrompue non rendus");
        }

    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _session.Change -= SurChangement;
        return Task.CompletedTask;
    }

    private void SurChangement(MultiplayerEtat etat)
    {
        foreach (var room in etat.Rooms)
        {
            if (room.Launch is not { } lancement)
            {
                continue;
            }

            var hote = lancement.Role == "host" && room.State == "launching";
            var invite = lancement.Role == "guest" && room.State == "playing" && lancement.Netplay is not null;
            if (!hote && !invite)
            {
                continue;
            }

            lock (_verrou)
            {
                if (_enCours is not null || !_lancees.Add(room.Room))
                {
                    continue;
                }

                _enCours = room.Room;
            }

            _ = Task.Run(() => hote ? HebergerAsync(room) : RejoindreAsync(room));
            return;
        }
    }

    private async Task HebergerAsync(MultiplayerRoom room)
    {
        int? dureeJouee = null;
        try
        {
            var jeu = _session.JeuDeLaRoom(room);
            if (jeu is null)
            {
                _journal.LogWarning("MULTIPLAYER : {Jeu} n'est plus sur cette borne, la gameroom {Room} est quittee", room.Game, room.Room);
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // La barre du bas du VS (13/11) : chaque etape de l'hote la fait avancer a sa fin.
            var progression = _panneau.NouvelleProgression(room);
            if (!await progression.MesurerAsync(ProgressionDuLancement.Paquet, () => SortirDuPaquetAsync(jeu)).ConfigureAwait(false))
            {
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // NELFEPLAY ADVENTURE : la derniere version, l'etat ou la sauvegarde de la cartouche prets AVANT le lancement ; sans eux, une
            // reprise ne repart pas d'une partie neuve en faisant croire qu'elle reprend.
            if (Aventure is { } aventure && aventure.EstUneAventure(room)
                && !await aventure.PreparerAsync(room, jeu, CancellationToken.None).ConfigureAwait(false))
            {
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // LES HEROS PERSONNELS (Diablo en Adventure) : poses pour le coeur avant le lancement ; lignes de plus pour player.ini.
            var lignesDesHeros = Aventure is { } herosHote && herosHote.EstUneAventure(room)
                ? await herosHote.PreparerLesHerosAsync(room, jeu, CancellationToken.None).ConfigureAwait(false)
                : string.Empty;

            // Un jeu qui numerote ses joueurs dans l'ordre du netplay (l'hote d'abord) : ses places remises dans celles de la
            // plateforme, pour toute la partie (MultiplayerOrdreNetplay).
            jeu = MultiplayerOrdreNetplay.PourLaRoom(jeu, room);
            var relais = await progression.MesurerAsync(ProgressionDuLancement.Relais, () => _relais.ChoisirAsync()).ConfigureAwait(false);
            var jeton = Hex(4);
            var motJoueur = Hex(4);
            var motSpectateur = Hex(4);
            var pseudo = MultiplayerLaunchPlan.Pseudo(MonPseudo(room), jeton);
            // Les consoles reliees : la capture attendra le spectateur cache de l'hote (MultiplayerSpectateur).
            // Seulement si la borne peut passer a l'antenne (l'exe du direct est la) : sinon il ne servirait a rien.
            if (jeu.Core?.Spectator is not null && RetroBat.Api.Replay.Video.LanceurDuDirect.Chemin(AppContext.BaseDirectory) is not null)
            {
                MultiplayerSpectateur.Prevoir();
            }
            var partie = await LancerAsync(room, jeu, MultiplayerLaunchPlan.ArgumentsHote(pseudo, motJoueur, motSpectateur, relais), progression, lignesDesHeros).ConfigureAwait(false);
            if (partie is null)
            {
                MultiplayerSpectateur.Arreter();
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // Une partie ouverte a d'autres joueurs n'entre pas au classement solo (charte de la partie certifiee).
            NetplayHostService.NoterOuverteAuxJoueurs();
            Aventure?.Demarree(room, jeu);
            _ = Task.Run(() => PublierLaSessionAsync(room, jeu, jeton, motJoueur, motSpectateur, progression));
            RelayerLaManette(jeu.Game, room.Launch!.Seat, PlacesDe(room));
            var duree = await AttendreLaFinAsync(partie).ConfigureAwait(false);
            dureeJouee = duree;
            RetirerLEtatPose();
            MultiplayerIssue? issue;
            MultiplayerFinDeMission? mission;
            MultiplayerStatsSuivi? suivi;
            lock (_verrou)
            {
                _guet?.Cancel();
                _guet = null;
                _gardeDeVitesse?.Cancel();
                _gardeDeVitesse = null;
                _boucleDuDepart?.Cancel();
                _boucleDuDepart = null;
                _annonceDuDepart?.Cancel();
                _annonceDuDepart = null;
                _suiviDesInvites?.Cancel();
                _suiviDesInvites = null;
                _relaisDeLaManette?.Cancel();
                _relaisDeLaManette = null;
                issue = _issue;
                _issue = null;
                mission = _mission;
                _mission = null;
                suivi = _suiviDesStats;
                _suiviDesStats = null;
            }

            var mesures = suivi is null ? null : await suivi.Fin.ConfigureAwait(false);
            var stats = mesures?.AncienDesPlaces();
            // Le depart pret charge un etat chez l'hote : c'est le seul chargement permis.
            if (await JugerLeBilanAsync(room, jeu.Game, partie.Debut, DepartDeLaRoom(room, jeu) is null ? 0 : 1).ConfigureAwait(false) is { } motif)
            {
                await _client.TerminerAsync(room.Room, "voided", duree, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                // Une coop a fin lue (06/11) : « mission_cleared » ou « game_over », que la plateforme garde comme raison de fin.
                await _client.TerminerAsync(room.Room, issue is not null ? "match_over" : mission?.Raison ?? "game_closed", duree, CancellationToken.None,
                    issue?.Gagnante, issue is null ? null : stats, issue is null ? null : mesures?.PourLeSite(), issue?.Rangs, mission).ConfigureAwait(false);
            }

            _panneau.MontrerLeResultat(room.Room, duree, stats, mesures, issue?.Rangs, mission, partie.EsGame);
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : hebergement de {Room} interrompu", room.Room);
        }
        finally
        {
            FinDuLancement(room.Room);
            await AttendreLaSortieAsync().ConfigureAwait(false);
            if (Aventure is { } fin)
            {
                await fin.TermineeAsync(room).ConfigureAwait(false);
            }

            NoterLaPartie(room, dureeJouee);
            // Le decor des panneaux en jeu s'efface une fois la partie finie : il n'apparait pas parmi les decors d'ES.
            MultiplayerDecor.Effacer();
            lock (_verrou)
            {
                _enCours = null;
            }
        }
    }

    /// <summary>La session parait au lobby une quarantaine de secondes apres le lancement : on la publie a la gameroom.</summary>
    private async Task PublierLaSessionAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, string jeton, string motJoueur, string motSpectateur,
        ProgressionDuLancement? progression = null)
    {
        // La session au lobby (une quarantaine de secondes), le depart pret, la publication : « Opening the session… ».
        progression?.Commencer(ProgressionDuLancement.Session);
        // La plateforme rend la gameroom a l'attente 90 s apres le lancement sans session publiee : le spectateur cache, lance
        // avant la publication (D-M9), ne doit jamais la faire attendre au-dela.
        var limiteDePublication = DateTime.UtcNow + PatienceLobby;
        try
        {
            var session = await _lobby.AttendreAsync(jeton, PatienceLobby).ConfigureAwait(false);
            if (session is null)
            {
                // Sans session, personne ne rejoindra : l'hote ne joue pas seul en croyant qu'on va venir. La partie
                // se ferme, la gameroom est quittee, et les autres retrouvent l'attente.
                progression?.Echouer(ProgressionDuLancement.Session);
                _journal.LogWarning("MULTIPLAYER : aucune session au lobby pour {Room} : la partie se ferme", room.Room);
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
                return;
            }

            // NIVEAU NELFEPLAY : le depart pret, AVANT que la session parte et que quiconque se connecte. Les invites
            // recevront l'etat de l'hote, choix compris ; un depart qui ne se verifie pas ne part pas du tout. Sans etat
            // pour ce contenu (Mario Kart Europe, l'etat est fait sur l'USA), la partie se joue en classique.
            var depart = DepartDeLaRoom(room, jeu);
            if (depart is null && jeu.Game.EstNelfePlay)
            {
                _journal.LogInformation("MULTIPLAYER : pas de depart pret de {Jeu} pour ce contenu a {Joueurs} joueurs : partie classique ({Room})",
                    jeu.Game.Id, JoueursDeLaRoom(room), room.Room);
            }

            if (depart is not null && !await PreparerLeDepartAsync(room, jeu, depart).ConfigureAwait(false))
            {
                progression?.Echouer(ProgressionDuLancement.Session);
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
                return;
            }

            // LE DEPART ATTEND TOUT LE MONDE (27/10) : le match ne commence pas avant que les invites soient la. Le jeu passe au
            // ralenti x30 jusqu'a leur arrivee (la pause, elle, figeait l'invite : MultiplayerAttenteDesInvites).
            var auRalenti = depart is not null && MultiplayerAttenteDesInvites.EnService
                && await _attente.MettreAuRalentiAsync(CancellationToken.None).ConfigureAwait(false);
            if (depart is not null && MultiplayerAttenteDesInvites.EnService)
            {
                _journal.LogInformation(auRalenti
                    ? "MULTIPLAYER : depart pret de {Jeu} au ralenti jusqu'a l'arrivee des invites ({Room})"
                    : "MULTIPLAYER : depart pret de {Jeu} sans ralenti, RetroArch n'a pas ralenti ({Room})", jeu.Game.Id, room.Room);
            }

            // Le mot de passe que RetroArch applique, relu dans sa configuration (voir NetplayHostService).
            var config = File.Exists(ConfigRetroArch) ? await File.ReadAllTextAsync(ConfigRetroArch).ConfigureAwait(false) : string.Empty;
            var (joueurReel, spectateurReel) = NetplayHostService.LireMotsDePasse(config);
            var publiee = new MultiplayerSessionNetplay
            {
                Relay = session.RelayHote,
                Port = session.RelayPort,
                Session = session.Id,
                PlayerPassword = joueurReel is { Length: > 0 } ? joueurReel : motJoueur,
                SpectatePassword = spectateurReel is { Length: > 0 } ? spectateurReel : motSpectateur,
                Core = jeu.Core?.Core ?? string.Empty,
                CoreVersion = session.VersionCoeur,
                Crc = NetplayContent.Empreinte(jeu.Fichier),
            };
            // LE SPECTATEUR AVANT LES INVITES (D-M9, 08/11) : sur des consoles reliees, le spectateur cache rejoint la session
            // et la capture prend son film AVANT que la session parte a la gameroom. Les invites ne la recoivent qu'ensuite :
            // le vrai depart tombe dans son film. Les lignes du journal ecrites jusque-la (son tunnel) ne sont pas des invites.
            var spectateurAvant = SpectateurAvantLesInvites(MultiplayerSpectateur.Prevu, jeu.Core?.Spectator is not null,
                MultiplayerSpectateur.AvantLesInvites);
            var lignesDuSpectateur = 0;
            if (spectateurAvant)
            {
                await PrendreLeSpectateurAvantLesInvitesAsync(room, jeu, publiee, limiteDePublication).ConfigureAwait(false);
                lignesDuSpectateur = MultiplayerAttenteDesInvites.NombreDeLignes(MultiplayerAttenteDesInvites.CheminDuJournal);
            }

            // La plateforme rend le meme 409 pour une salle quittee et pour une base occupee un instant : trois essais avant de
            // conclure au refus.
            var reponse = await _client.PublierNetplayAsync(room.Room, publiee, CancellationToken.None).ConfigureAwait(false);
            for (var essai = 2; essai <= 3 && reponse?.Ok != true; essai++)
            {
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                reponse = await _client.PublierNetplayAsync(room.Room, publiee, CancellationToken.None).ConfigureAwait(false);
            }

            _journal.LogInformation("MULTIPLAYER : session {Session} publiee pour {Room} ({Statut})", session.Id, room.Room,
                reponse?.Ok == true ? "ok" : reponse is null ? "injoignable" : "refusee" + (reponse.Reason is { Length: > 0 } r ? " : " + r : string.Empty));
            if (reponse is { Ok: false })
            {
                // La plateforme refuse la session : la salle n'est plus en lancement (quittee, abandonnee). Personne ne pourra
                // rejoindre (25/10 : l'hote restait seul sur l'ecran des bolides, START sans effet). Comme sans session au
                // lobby, la partie se ferme.
                progression?.Echouer(ProgressionDuLancement.Session);
                _journal.LogWarning("MULTIPLAYER : la plateforme refuse la session de {Room} : la partie se ferme", room.Room);
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
                return;
            }
            // La session est a la gameroom : reste l'arrivee des invites, que le depart donne termine.
            progression?.Finir(ProgressionDuLancement.Session);
            progression?.Commencer(ProgressionDuLancement.Joueurs);
            // Les liens des invites au relais : leur arrivee et leur depart vus par le reseau, quelle que soit la langue du
            // journal de RetroArch (27/10, deux bornes de langues differentes).
            // Le spectateur cache ajoute deux connexions au relais : elles ne comptent jamais pour des invites.
            var liens = MultiplayerSpectateur.Corriger(await RetroArchInvite.LiensDesInvitesAsync(publiee.Relay, publiee.Port).ConfigureAwait(false));
            if (reponse?.Ok == true && jeu.Core?.Spectator is not null && MultiplayerSpectateur.Prevu && !spectateurAvant)
            {
                _ = Task.Run(() => LancerLeSpectateurAsync(room, jeu, publiee, liens));
            }
            if (auRalenti)
            {
                _ = Task.Run(() => LibererLeDepartAsync(room, jeu.Game, liens));
            }
            else if (depart is { } departPose && reponse?.Ok == true && MultiplayerAttenteDesInvites.BoucleEnService)
            {
                _ = Task.Run(() => BouclerLeDepartAsync(room, jeu.Game, liens, departPose, lignesDuSpectateur));
            }
            else
            {
                _panneau.DonnerLeDepart();
            }

            if (reponse?.Ok == true)
            {
                _ = Task.Run(() => FermerQuandLesInvitesSontPartisAsync(room, liens));
                _ = Task.Run(() => AnnoncerLeVraiDepartAsync(room, liens));
            }

            // Une rencontre classee (fin lue + type versus, 23/10), quel que soit le niveau : l'hote guette sa fin. Une fin a
            // plusieurs ne classe qu'a deux humains au moins, face a face en equipes (29/10) : sinon, une partie libre.
            if (reponse?.Ok == true && jeu.Game.ClassePour(PlacesDe(room)))
            {
                _ = Task.Run(() => GuetterLaFinAsync(room, jeu.Game));
            }
            else if (reponse?.Ok == true && jeu.Game.MissionEnd is not null)
            {
                // Une coop a fin lue (V24-16, 06/11) : l'hote ferme le jeu a la mission accomplie ou au GAME OVER.
                _ = Task.Run(() => GuetterLaMissionAsync(room, jeu.Game));
            }
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : publication de la session de {Room} interrompue", room.Room);
        }
    }

    /// <summary>
    /// LE VRAI DEPART (31/10/2026) : tous les invites sont a leur place, la rencontre commence. La plateforme le note : partir
    /// avant, ou juste apres, n'est pas un abandon. Sans cette annonce (un invite jamais arrive), elle compte a partir du
    /// lancement.
    /// </summary>
    private async Task AnnoncerLeVraiDepartAsync(MultiplayerRoom room, Func<int?> liens)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _annonceDuDepart?.Cancel();
            _annonceDuDepart = new CancellationTokenSource();
            jeton = _annonceDuDepart.Token;
        }

        try
        {
            var attendus = Math.Max(1, room.Players.Count(joueur => joueur.Seat is not null) - 1);
            var vus = await _attente.AttendreLesInvitesAsync(MultiplayerAttenteDesInvites.CheminDuJournal, attendus, PatienceDeLArrivee, liens, jeton)
                .ConfigureAwait(false);
            if (vus >= attendus)
            {
                // L'heure du vrai depart, prise avant l'appel a la plateforme : son « guests_in_at » tombe juste apres.
                var vraiDepart = DateTime.UtcNow;
                await _client.CommenceeAsync(room.Room, jeton).ConfigureAwait(false);
                _journal.LogInformation("MULTIPLAYER : les {Attendus} invite(s) de {Room} sont a leur place, la rencontre commence", attendus, room.Room);
                // LE FILM DE LA RENCONTRE (CDC films MULTIPLAYER, 08/11) : la capture note le vrai depart dans son film.
                await _bus.PublishAsync(new EventEnvelope
                {
                    Type = EvenementRencontreCommencee,
                    Payload = new { room.Room, Invites = vus, Utc = vraiDepart },
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // La partie est finie avant l'arrivee des invites.
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : vrai depart de {Room} non annonce", room.Room);
        }
    }

    /// <summary>
    /// LES INVITES PARTIS (27/10 au soir, Title Fight puis SF2CE) : quand le dernier invite s'en va, RetroArch continue la
    /// partie de l'hote en local, et l'hote se croyait encore en ligne. Le journal de RetroArch dit chaque arrivee et chaque
    /// depart : plus aucun invite a sa place, la partie se ferme, comme chez l'invite quand l'hote part.
    /// </summary>
    private async Task FermerQuandLesInvitesSontPartisAsync(MultiplayerRoom room, Func<int?> liens)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _suiviDesInvites?.Cancel();
            _suiviDesInvites = new CancellationTokenSource();
            jeton = _suiviDesInvites.Token;
        }

        try
        {
            await _attente.AttendreLeDepartDesInvitesAsync(MultiplayerAttenteDesInvites.CheminDuJournal, liens, TimeSpan.FromSeconds(1), jeton)
                .ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : les invites de {Room} sont partis, la partie se ferme", room.Room);
            // NELFEPLAY ADVENTURE : la version de fin de seance se prend AVANT de fermer le jeu.
            if (Aventure is { } aventure)
            {
                await aventure.AvantDeFermerAsync(room).ConfigureAwait(false);
            }

            await _panneau.FonduAuNoirAsync().ConfigureAwait(false);
            await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // La partie s'est finie avant.
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : suivi des invites de {Room} interrompu", room.Room);
        }
    }

    /// <summary>
    /// Le depart pret au ralenti repart a vitesse normale quand chaque invite a rejoint sa place dans le journal de RetroArch
    /// (au plus <see cref="PatienceDesInvites"/>), puis la partie reste a vitesse normale jusqu'a sa fin : une bascule perdue
    /// ne laisse pas le match au ralenti.
    /// </summary>
    private async Task LibererLeDepartAsync(MultiplayerRoom room, MultiplayerGame jeu, Func<int?> liens)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _gardeDeVitesse?.Cancel();
            _gardeDeVitesse = new CancellationTokenSource();
            jeton = _gardeDeVitesse.Token;
        }

        try
        {
            var attendus = Math.Max(1, room.Players.Count(joueur => joueur.Seat is not null) - 1);
            var debut = DateTime.UtcNow;
            var vus = await _attente.AttendreLesInvitesAsync(MultiplayerAttenteDesInvites.CheminDuJournal, attendus, PatienceDesInvites, liens, jeton)
                .ConfigureAwait(false);
            // L'etat que RetroArch envoie a l'arrivee d'un invite se charge chez lui : un instant avant de repartir.
            await Task.Delay(TimeSpan.FromSeconds(1), jeton).ConfigureAwait(false);
            var repris = await _attente.RetrouverLaVitesseAsync(jeton).ConfigureAwait(false);
            if (repris)
            {
                _journal.LogInformation("MULTIPLAYER : {Jeu}, {Vus}/{Attendus} invite(s) a leur place en {Secondes:F0} s : le depart pret repart a vitesse normale ({Room})",
                    jeu.Id, vus, attendus, (DateTime.UtcNow - debut).TotalSeconds, room.Room);
            }
            else
            {
                _journal.LogWarning("MULTIPLAYER : {Jeu}, {Vus}/{Attendus} invite(s) a leur place en {Secondes:F0} s : le depart pret reste au ralenti ({Room})",
                    jeu.Id, vus, attendus, (DateTime.UtcNow - debut).TotalSeconds, room.Room);
            }

            var levees = await _attente.GarderLaVitesseAsync(TimeSpan.FromSeconds(3), jeton).ConfigureAwait(false);
            if (levees > 0)
            {
                _journal.LogInformation("MULTIPLAYER : {Jeu}, {Levees} ralenti(s) leve(s) pendant la partie ({Room})", jeu.Id, levees, room.Room);
            }
        }
        catch (OperationCanceledException)
        {
            // La partie est finie avant l'arrivee des invites.
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : reprise du depart pret de {Room} interrompue", room.Room);
        }
    }

    /// <summary>
    /// V24-16 : au niveau NelfePlay, la rencontre finie, la plateforme ferme le jeu (sans cela, le gagnant d'un SF2
    /// continuerait seul contre l'ordinateur). Le delai du catalogue laisse voir le vainqueur.
    /// </summary>
    private async Task GuetterLaFinAsync(MultiplayerRoom room, MultiplayerGame jeu)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _guet?.Cancel();
            _guet = new CancellationTokenSource();
            jeton = _guet.Token;
        }

        var places = room.Players.Where(joueur => joueur.Seat is not null).Select(joueur => joueur.Seat!.Value).Distinct().ToList();
        if (ProfilDesStats(jeu) is { } profil)
        {
            lock (_verrou)
            {
                _suiviDesStats = _moteurDesStats.Suivre(profil, places, jeton);
            }
        }

        GarderLesOptions(jeu, jeton);
        var issue = await _fin.AttendreLIssueAsync(jeu, places, jeton).ConfigureAwait(false);
        if (issue is null)
        {
            return;
        }

        lock (_verrou)
        {
            _issue = issue;
            _suiviDesStats?.Figer();
            // La rencontre finie, le combattant actif ne veut plus rien dire (MvC : l'octet revient au premier a la victoire).
            _relaisDeLaManette?.Cancel();
            _relaisDeLaManette = null;
        }

        _journal.LogInformation("MULTIPLAYER : rencontre de {Jeu} finie, {Issue} ; le jeu se ferme dans {Delai} s",
            jeu.Id, DireLIssue(issue), jeu.DelaiDeFermeture);
        // La fin lue : le film garde encore l'ecran de victoire du jeu, jusqu'a la fermeture.
        await PublierLaFinAsync(room, DireLIssue(issue), coop: false, jeu.DelaiDeFermeture).ConfigureAwait(false);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(jeu.DelaiDeFermeture), jeton).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;   // la partie s'est fermee avant
        }

        // Le noir monte sur le jeu, puis RetroArch se ferme : l'ecran de fin sortira du noir (retour du user du 23/10).
        await _panneau.FonduAuNoirAsync().ConfigureAwait(false);
        await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// LA FIN D'UNE COOP, CHEZ L'HOTE (V24-16, V24-18 ; 06/11) : mission accomplie ou GAME OVER, lus par le catalogue
    /// (<c>mission_end</c>) ; le jeu se ferme quelques secondes plus tard, comme a la fin d'une rencontre, et l'ecran de fin
    /// dit l'issue et l'etape atteinte.
    /// </summary>
    private async Task GuetterLaMissionAsync(MultiplayerRoom room, MultiplayerGame jeu)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _guet?.Cancel();
            _guet = new CancellationTokenSource();
            jeton = _guet.Token;
        }

        var places = room.Players.Where(joueur => joueur.Seat is not null).Select(joueur => joueur.Seat!.Value).Distinct().ToList();
        var mission = await _fin.AttendreLaMissionAsync(jeu.MissionEnd!, places, jeton).ConfigureAwait(false);
        if (mission is null)
        {
            return;
        }

        lock (_verrou)
        {
            _mission = mission;
        }

        _journal.LogInformation("MULTIPLAYER : coop de {Jeu} finie, {Issue} ; le jeu se ferme dans {Delai} s", jeu.Id, mission, jeu.MissionEnd!.CloseAfterS);
        await PublierLaFinAsync(room, mission.Raison, coop: true, jeu.MissionEnd.CloseAfterS).ConfigureAwait(false);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(jeu.MissionEnd.CloseAfterS), jeton).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;   // la partie s'est fermee avant
        }

        await _panneau.FonduAuNoirAsync().ConfigureAwait(false);
        await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// La fin d'une coop vue chez l'invite, pour son propre ecran de fin : l'etape atteinte n'est pas envoyee a la plateforme,
    /// qui ne garde que la raison de fin de l'hote. Le guet attend que l'etat de l'hote soit arrive (sa demo d'abord).
    /// </summary>
    private async Task SuivreLaMissionEnInviteAsync(MultiplayerRoom room, MultiplayerGame jeu, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var places = room.Players.Where(joueur => joueur.Seat is not null).Select(joueur => joueur.Seat!.Value).Distinct().ToList();
            var mission = await _fin.AttendreLaMissionAsync(jeu.MissionEnd!, places, ct).ConfigureAwait(false);
            if (mission is null)
            {
                return;
            }

            lock (_verrou)
            {
                _missionInvite = mission;
            }

            _journal.LogInformation("MULTIPLAYER : coop de {Jeu} vue finie chez l'invite, {Issue}", jeu.Id, mission);
        }
        catch (OperationCanceledException)
        {
            // La partie s'est fermee avant.
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : fin de la coop de {Room} non suivie chez l'invite", room.Room);
        }
    }

    /// <summary>
    /// Chez l'invite : le meme guet que l'hote, une fois sa partie lancee, puis le rapport de la place gagnante. Le guet
    /// attend d'avoir vu les compteurs au depart : avant de recevoir l'etat de l'hote, l'invite tourne sa propre demo.
    /// </summary>
    private async Task RapporterEnInviteAsync(MultiplayerRoom room, MultiplayerGame jeu, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var places = room.Players.Where(joueur => joueur.Seat is not null).Select(joueur => joueur.Seat!.Value).Distinct().ToList();
            // L'invite joue la meme partie : il compte les memes coups que l'hote, pour son propre ecran de fin (l'hote
            // d'une version plus ancienne n'en envoie pas, et celui qui part avant la fin n'envoie rien).
            MultiplayerStatsSuivi? suiviInvite = null;
            if (ProfilDesStats(jeu) is { } profil)
            {
                suiviInvite = _moteurDesStats.Suivre(profil, places, ct);
                lock (_verrou)
                {
                    _suiviDesStatsInvite = suiviInvite;
                }
            }

            GarderLesOptions(jeu, ct);
            var issue = await _fin.AttendreLIssueAsync(jeu, places, ct).ConfigureAwait(false);
            if (issue is null)
            {
                return;
            }

            suiviInvite?.Figer();
            lock (_verrou)
            {
                _issueInvite = issue;
                _relaisDeLaManette?.Cancel();
                _relaisDeLaManette = null;
            }

            // Ses statistiques partent avec son rapport : le site les compare a celles de l'hote (ecart journalise, sans suite en V1).
            var reponse = await _client.RapporterAsync(room.Room, issue.Gagnante, CancellationToken.None,
                suiviInvite?.Instantane().PourLeSite(), issue.Rangs).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : rencontre de {Jeu} vue finie chez l'invite, {Issue} rapportee ({Statut})",
                jeu.Id, DireLIssue(issue), reponse?.Ok == true ? "ok" : reponse?.Reason ?? "injoignable");
            // Le noir monte en meme temps que chez l'hote, qui ferme le jeu au meme delai (retour du user du 23/10).
            await Task.Delay(TimeSpan.FromSeconds(jeu.DelaiDeFermeture), ct).ConfigureAwait(false);
            await _panneau.FonduAuNoirAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// LES OPTIONS RETENUES (01/12, « l'API retient les regles ») : pendant la rencontre, relit les options que le catalogue
    /// declare (<c>remember</c>), les garde par jeu ; le lancement suivant les repose (<see cref="Lancer"/>). Le guet de
    /// l'hote suffit (c'est P1 qui regle), celui de l'invite garde la meme valeur pour le jour ou il sera hote.
    /// </summary>
    private void GarderLesOptions(MultiplayerGame jeu, CancellationToken jeton)
    {
        var regles = MultiplayerReglesRetenues.Valides(jeu, out var raison);
        if (raison is not null)
        {
            _journal.LogWarning("MULTIPLAYER : options a retenir de {Jeu} ecartees ({Raison})", jeu.Id, raison);
        }

        if (regles.Count == 0)
        {
            return;
        }

        _ = Task.Run(() => _fin.SuivreLesOptionsAsync(regles, (regle, valeur) =>
        {
            var texte = valeur.ToString(CultureInfo.InvariantCulture);
            if (_optionsRetenues.Retenir(jeu.Id, regle.Option, texte))
            {
                _journal.LogInformation("MULTIPLAYER : {Jeu}, option {Option} retenue pour le prochain lancement : {Valeur}", jeu.Id, regle.Option, texte);
            }
        }, jeton), jeton);
    }

    /// <summary>Le profil de statistiques du jeu (son fichier, sinon son bloc <c>stats.life</c>), ou null : rien a mesurer.</summary>
    private MultiplayerStatsProfil? ProfilDesStats(MultiplayerGame jeu)
    {
        var profil = MultiplayerStatsProfil.Pour(jeu, out var erreur);
        if (erreur is not null)
        {
            _journal.LogWarning("MULTIPLAYER : profil de statistiques de {Jeu} refuse ({Erreur}), repli sur son bloc de vie", jeu.Id, erreur);
        }
        return profil is null ? null : MultiplayerOrdreNetplay.Permuter(profil, jeu.PlacesDuNetplay);
    }

    /// <summary>
    /// UN JEU A TOUR (v1.0 §8.3, Worms) : la manette unique passe a la borne dont c'est le tour. UN JEU D'EQUIPE (Marvel vs.
    /// Capcom) : les joueurs d'un camp partagent son port, et celui dont c'est le tour est prevenu. Jusqu'a la fin de la partie.
    /// </summary>
    private void RelayerLaManette(MultiplayerGame jeu, int place, IReadOnlyList<int> humains)
    {
        if (jeu.TurnRelay is null && jeu.TeamRelay is null)
        {
            return;
        }

        CancellationToken jeton;
        lock (_verrou)
        {
            _relaisDeLaManette?.Cancel();
            _relaisDeLaManette = new CancellationTokenSource();
            jeton = _relaisDeLaManette.Token;
        }

        if (jeu.TurnRelay is { } relais)
        {
            _journal.LogInformation("MULTIPLAYER : relais de la manette de {Jeu} pour la place {Place} (port {Port})", jeu.Id, place, relais.Port);
            _ = Task.Run(() => _manette.RelayerAsync(relais, place, MultiplayerAttenteDesInvites.CheminDuJournal, jeton));
        }

        if (jeu.TeamRelay is { } equipe)
        {
            var message = _panneau.Texte("multiplayer.relay.your_turn", MessageDeLaMainParDefaut);
            _journal.LogInformation("MULTIPLAYER : manette d'equipe de {Jeu} pour la place {Place} (port {Port}, humains {Humains})",
                jeu.Id, place, equipe.CampDe(place)?.Port, string.Join(',', humains));
            _ = Task.Run(() => _manette.AnnoncerLaMainAsync(equipe, place, humains, message, jeton));
        }
    }

    /// <summary>Les places humaines de la partie : celles des joueurs de la gameroom.</summary>
    internal static IReadOnlyList<int> PlacesDe(MultiplayerRoom room)
        => room.Players.Where(joueur => joueur.Seat is not null).Select(joueur => joueur.Seat!.Value).Distinct().ToList();

    /// <summary>Le nombre de joueurs de la partie, celui des options du coeur (Lancer) : l'etat a autant de consoles que lui.</summary>
    private static int JoueursDeLaRoom(MultiplayerRoom room) => Math.Max(2, room.Launch?.Players ?? 0);

    /// <summary>Le depart pret de cette partie (niveau NelfePlay, nombre de joueurs, contenu), ou null : partie classique.</summary>
    private MultiplayerStart? DepartDeLaRoom(MultiplayerRoom room, MultiplayerInstalledGame jeu)
        => Aventure is { } aventure && aventure.EstUneAventure(room) ? aventure.DepartDe(room) : jeu.DepartPour(JoueursDeLaRoom(room));

    /// <summary>
    /// NELFEPLAY ADVENTURE (26/11) : la reprise, les sauvegardes et la fin d'une gameroom d'aventure. Pose par le demarrage de
    /// l'API ; null (ou une gameroom qui n'est pas une aventure) : aucun effet, MULTIPLAYER se lance comme avant.
    /// </summary>
    public RetroBat.Api.Adventure.IAdventureHote? Aventure { get; set; }

    /// <summary>Charge l'etat, ecrit le choix de chaque place, relit. Faux quand le depart ne se verifie pas.</summary>
    private async Task<bool> PreparerLeDepartAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, MultiplayerStart depart)
    {
        var etat = Path.Combine(RetroBatPaths.PluginRoot, "resources", "multiplayer", depart.State.Replace('/', Path.DirectorySeparatorChar));
        var (choixParPlace, pseudos) = ChoixEtPseudos(room);
        var resultat = await _depart.PreparerAsync(jeu.Game, etat, Path.GetFileNameWithoutExtension(jeu.Path), choixParPlace, CancellationToken.None, depart,
                pseudos)
            .ConfigureAwait(false);
        lock (_verrou)
        {
            _etatPose = resultat.Fichier;
        }

        if (!resultat.Ok)
        {
            _journal.LogWarning("MULTIPLAYER : depart pret de {Jeu} annule pour {Room} : {Raison}", jeu.Game.Id, room.Room, resultat.Raison);
            RetirerLEtatPose();
            return false;
        }

        _journal.LogInformation("MULTIPLAYER : depart pret de {Jeu} pose et verifie ({Places} places)", jeu.Game.Id, choixParPlace.Count);
        return true;
    }

    /// <summary>
    /// Le choix de chaque place, et son pseudo, ecrit dans le jeu quand le catalogue sait ou (F-Zero) ; le nom de compte a
    /// defaut.
    /// </summary>
    private static (Dictionary<int, IReadOnlyDictionary<string, int>?> Choix, Dictionary<int, string> Pseudos) ChoixEtPseudos(MultiplayerRoom room)
    {
        var places = room.Players.Where(joueur => joueur.Seat is not null).GroupBy(joueur => joueur.Seat!.Value).ToList();
        return (places.ToDictionary(groupe => groupe.Key, groupe => groupe.First().Choices),
            places.ToDictionary(groupe => groupe.Key, groupe => groupe.First() is var j && j.Pseudo.Length > 0 ? j.Pseudo : j.Handle));
    }

    /// <summary>
    /// LA PLACE DE L'HOTE, PROUVEE AU JOURNAL (06/12) : l'hote demande son port par <c>netplay_request_device_pN</c> (RetroArch 1.22.2, netplay_frontend.c
    /// netplay_cmd_mode : l'hote le fait comme un client). Chez Lorenzo (hote en place 2) RetroArch a pourtant dit « joueur 1 » et l'invite, qui demandait
    /// le port 1, a ete refuse. Cause NON prouvee (la cle est ecrite, le lanceur ne la touche pas) ; cette ligne la prouvera : le port demande, le port donne.
    /// </summary>
    private void VerifierLaPlaceDeLHote(MultiplayerRoom room, MultiplayerGame jeu)
    {
        var place = room.Players.FirstOrDefault(j => j.You)?.Seat;
        if (place is null)
        {
            return;
        }

        var demandes = jeu.PortsDeLaPlace(place.Value);
        var donnee = MultiplayerAttenteDesInvites.PlaceDonneeALHoteDuJournal(MultiplayerAttenteDesInvites.CheminDuJournal);
        if (donnee is null)
        {
            _journal.LogInformation("MULTIPLAYER : place de l'hote {Room} : port(s) demande(s) {Demandes}, RetroArch ne dit pas le port pris", room.Room, string.Join(",", demandes));
        }
        else if (!demandes.Contains(donnee.Value))
        {
            _journal.LogWarning("MULTIPLAYER : place de l'hote {Room} : RetroArch a donne le port {Donne} alors que le(s) port(s) {Demandes} etai(en)t demande(s) (place {Place}) : l'invite de la place 1 sera refuse",
                room.Room, donnee, string.Join(",", demandes), place);
        }
        else
        {
            _journal.LogInformation("MULTIPLAYER : place de l'hote {Room} : port {Donne} pris comme demande (place {Place})", room.Room, donnee, place);
        }
    }

    /// <summary>
    /// LA BOUCLE DU DEPART (1.9.112) : tant qu'aucun invite ne se connecte, l'hote reprend son depart pret, choix compris
    /// (MultiplayerAttenteDesInvites.BouclerLeDepartAsync) ; le match ne file pas avant l'arrivee du premier invite.
    /// </summary>
    private async Task BouclerLeDepartAsync(MultiplayerRoom room, MultiplayerGame jeu, Func<int?> liens, MultiplayerStart depart,
        int depuisLaLigne = 0)
    {
        CancellationToken jeton;
        lock (_verrou)
        {
            _boucleDuDepart?.Cancel();
            _boucleDuDepart = new CancellationTokenSource();
            jeton = _boucleDuDepart.Token;
        }

        try
        {
            var (choix, pseudos) = ChoixEtPseudos(room);
            var debut = DateTime.UtcNow;
            VerifierLaPlaceDeLHote(room, jeu);
            var tours = await _attente.BouclerLeDepartAsync(ct => _depart.ReappliquerAsync(jeu, choix, ct, pseudos, depart),
                MultiplayerAttenteDesInvites.CheminDuJournal, liens, PatienceDesInvites, jeton, depuisLaLigne).ConfigureAwait(false);
            _journal.LogInformation("MULTIPLAYER : depart pret de {Jeu} repris {Tours} fois en {Secondes:F0} s en attendant le premier invite ({Room})",
                jeu.Id, tours, (DateTime.UtcNow - debut).TotalSeconds, room.Room);
            // LE DEPART N'EST DONNE QUE QUAND L'INVITE A VRAIMENT REJOINT (06/12) : la fin de la boucle (premier signe, lien au relais, ou
            // 90 s) n'est pas son arrivee. Le journal de RetroArch dit « a rejoint ... joueur N » ; jusque-la l'ecran de lancement reste
            // (« On attend <pseudo>... »), 150 s au plus depuis le jeu. Sans invite alors, la rencontre est annulee, jamais jouee seul.
            var attendus = Math.Max(1, room.Players.Count(joueur => joueur.Seat is not null) - 1);
            var reste = TimeSpan.FromTicks(Math.Min((PatienceDeLArrivee - (DateTime.UtcNow - debut)).Ticks, _panneau.TempsAvantLAnnulation().Ticks));
            var vus = await _attente.AttendreLesInvitesAsync(MultiplayerAttenteDesInvites.CheminDuJournal, attendus,
                reste > TimeSpan.Zero ? reste : TimeSpan.Zero, null, jeton, depuisLaLigne).ConfigureAwait(false);
            if (vus >= attendus)
            {
                _journal.LogInformation("MULTIPLAYER : {Vus}/{Attendus} invite(s) de {Room} ont rejoint la partie en ligne apres {Secondes:F0} s : le depart se donne",
                    vus, attendus, room.Room, (DateTime.UtcNow - debut).TotalSeconds);
                _panneau.DonnerLeDepart();
            }
            else
            {
                _journal.LogWarning("MULTIPLAYER : {Vus}/{Attendus} invite(s) de {Room} ont rejoint apres {Secondes:F0} s : la rencontre est annulee",
                    vus, attendus, room.Room, (DateTime.UtcNow - debut).TotalSeconds);
                _panneau.AnnulerLeDepartSansInvite();
            }
        }
        catch (OperationCanceledException)
        {
            // La partie est finie avant l'arrivee des invites.
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : boucle du depart pret de {Room} interrompue", room.Room);
            _panneau.DonnerLeDepart();
        }
    }

    private void RetirerLEtatPose()
    {
        string? fichier;
        lock (_verrou)
        {
            fichier = _etatPose;
            _etatPose = null;
        }

        if (fichier is null)
        {
            return;
        }

        try
        {
            File.Delete(fichier);
            File.Delete(fichier + ".png");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogDebug(ex, "MULTIPLAYER : etat du depart pret non retire ({Fichier})", fichier);
        }
    }

    /// <summary>
    /// LE JEU RESTE DANS SON PAQUET (26/10) : le gestionnaire de ROM n'en laisse qu'un fichier d'attente, et ne l'extrait qu'a
    /// sa selection ou a son lancement par ES ; une partie MULTIPLAYER ne passe pas par ES. Il sort donc ici, avant RetroArch,
    /// et le gestionnaire le remet en attente a la fin de la partie, comme apres un jeu lance par ES. Faux s'il n'a pas pu sortir.
    /// </summary>
    private async Task<bool> SortirDuPaquetAsync(MultiplayerInstalledGame jeu)
    {
        if (_gestionnaireDeRoms is null || !RetroBat.Api.Media.RomPackInstallerService.EstUnTemoin(jeu.Path))
        {
            return true;
        }

        _journal.LogInformation("MULTIPLAYER : {Jeu} sort de son paquet avant la partie", jeu.Game.Id);
        var resultat = await _gestionnaireDeRoms.PreparerPourUnePartieAsync(jeu.Path, jeu.Game.Name).ConfigureAwait(false);
        var pret = File.Exists(jeu.Path) && !RetroBat.Api.Media.RomPackInstallerService.EstUnTemoin(jeu.Path);
        if (!pret)
        {
            _journal.LogWarning("MULTIPLAYER : {Jeu} n'a pas pu sortir de son paquet ({Etat}, {Raison}) : la gameroom est quittee",
                jeu.Game.Id, resultat.Status, resultat.Reason);
        }

        return pret;
    }

    private async Task RejoindreAsync(MultiplayerRoom room)
    {
        int? dureeJouee = null;
        try
        {
            var jeu = _session.JeuDeLaRoom(room);
            var session = room.Launch!.Netplay!;
            if (jeu is null)
            {
                _journal.LogWarning("MULTIPLAYER : {Jeu} n'est plus sur cette borne, la gameroom {Room} est quittee", room.Game, room.Room);
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // La barre du bas du VS (13/11) : la session de l'hote est la, l'invite prepare son jeu.
            var progression = _panneau.NouvelleProgression(room);
            progression.Finir(ProgressionDuLancement.Session);
            if (!await progression.MesurerAsync(ProgressionDuLancement.Paquet, () => SortirDuPaquetAsync(jeu)).ConfigureAwait(false))
            {
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            jeu = MultiplayerOrdreNetplay.PourLaRoom(jeu, room);
            // ADVENTURE v2.1 : l'invite garde lui aussi une copie locale (inventaire a l'entree, relais, suivi de sa sauvegarde) ; sans effet hors Adventure
            // et pour une aventure en stockage 1.
            if (Aventure is { } aventureInvite && aventureInvite.EstUneAventure(room))
            {
                await aventureInvite.PreparerInviteAsync(room, jeu, CancellationToken.None).ConfigureAwait(false);
            }

            // LES HEROS PERSONNELS de l'invite (Diablo en Adventure) : poses pour son coeur, comme chez l'hote.
            var lignesDesHerosInvite = Aventure is { } herosInvite && herosInvite.EstUneAventure(room)
                ? await herosInvite.PreparerLesHerosAsync(room, jeu, CancellationToken.None).ConfigureAwait(false)
                : string.Empty;

            // La borne invitee joue la partie de l'hote : le rapporteur ne soumettra pas le score du P1 sous son nom.
            NetplayGuestService.NoterInviteMultiplayer(room.Launch.Seat);
            var pseudo = MultiplayerLaunchPlan.Pseudo(MonPseudo(room), Hex(2));
            var partie = await LancerAsync(room, jeu, MultiplayerLaunchPlan.ArgumentsInvite(pseudo, session), progression, lignesDesHerosInvite).ConfigureAwait(false);
            if (partie is null)
            {
                NetplayGuestService.OublierInviteMultiplayer();
                await _client.QuitterAsync(room.Room, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            Aventure?.DemarreeInvite(room, jeu);
            // NIVEAU NELFEPLAY : l'invite joue la meme partie que l'hote ; il guette les memes compteurs et rapporte la place
            // gagnante. Le resultat n'est valide, et la cote ne bouge, que si les deux concordent.
            using var guetInvite = new CancellationTokenSource();
            if (jeu.Game.ClassePour(PlacesDe(room)))
            {
                _ = Task.Run(() => RapporterEnInviteAsync(room, jeu.Game, guetInvite.Token));
            }
            else if (jeu.Game.MissionEnd is not null)
            {
                _ = Task.Run(() => SuivreLaMissionEnInviteAsync(room, jeu.Game, guetInvite.Token));
            }

            // RetroArch demande le mot de passe a l'ecran : la borne le tape. Si l'hote part, la partie se ferme.
            var hoteParti = false;
            _ = Task.Run(() => RetroArchInvite.SuivreAsync(session.Relay, session.Port, session.PlayerPassword,
                async () =>
                {
                    hoteParti = true;
                    _journal.LogInformation("MULTIPLAYER : l'hote de {Room} est parti, la partie se ferme", room.Room);
                    // ADVENTURE v2.1 : la derniere copie locale de l'invite se prend avant de fermer le jeu.
                    if (Aventure is { } avantFermeture)
                    {
                        await avantFermeture.AvantDeFermerInviteAsync(room).ConfigureAwait(false);
                    }

                    await _panneau.FonduAuNoirAsync().ConfigureAwait(false);
                    await RetroArchInvite.FermerPourDeBonAsync().ConfigureAwait(false);
                }, _journal, CancellationToken.None, _panneau.InviteARejoint));
            RelayerLaManette(jeu.Game, room.Launch.Seat, PlacesDe(room));
            var duree = await AttendreLaFinAsync(partie).ConfigureAwait(false);
            dureeJouee = duree;
            guetInvite.Cancel();
            lock (_verrou)
            {
                _relaisDeLaManette?.Cancel();
                _relaisDeLaManette = null;
            }

            NetplayGuestService.OublierInviteMultiplayer();
            // Un chargement d'etat fait ici se propage a l'hote sans y etre compte : l'invite juge son propre bilan.
            if (await JugerLeBilanAsync(room, jeu.Game, partie.Debut, 0).ConfigureAwait(false) is { } motif)
            {
                await _client.AnnulerAsync(room.Room, motif, CancellationToken.None).ConfigureAwait(false);
            }

            // En Classique, la partie finit quand tous les invites sont partis : la plateforme doit le savoir. Parti derriere
            // l'hote, cette borne le dit : elle parle parfois avant lui, et prenait alors l'abandon a sa place (26/10).
            await _client.QuitterAsync(room.Room, CancellationToken.None, hoteParti ? "host_gone" : null).ConfigureAwait(false);
            MultiplayerStatsSuivi? suiviInvite;
            MultiplayerIssue? issueInvite;
            MultiplayerFinDeMission? missionInvite;
            lock (_verrou)
            {
                suiviInvite = _suiviDesStatsInvite;
                _suiviDesStatsInvite = null;
                issueInvite = _issueInvite;
                _issueInvite = null;
                missionInvite = _missionInvite;
                _missionInvite = null;
            }

            guetInvite.Cancel();
            // Sans le rapport de l'invite, le resultat de l'hote reste en attente, sans points : le dire dans les rapports de support.
            if (issueInvite is null && jeu.Game.ClassePour(PlacesDe(room)))
            {
                _journal.LogInformation("MULTIPLAYER : fin de {Jeu} non vue chez l'invite, rien de rapporte pour {Room}{Detail}", jeu.Game.Id, room.Room,
                    hoteParti ? " (hote parti)" : string.Empty);
            }

            var mesuresInvite = suiviInvite is null ? null : await suiviInvite.Fin.ConfigureAwait(false);
            _panneau.MontrerLeResultat(room.Room, duree, mesuresInvite?.AncienDesPlaces(), mesuresInvite, issueInvite?.Rangs, missionInvite, partie.EsGame);
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : arrivee dans {Room} interrompue", room.Room);
        }
        finally
        {
            FinDuLancement(room.Room);
            await AttendreLaSortieAsync().ConfigureAwait(false);
            if (Aventure is { } finInvite)
            {
                await finInvite.TermineeInviteAsync(room).ConfigureAwait(false);
            }

            NoterLaPartie(room, dureeJouee);
            // Le decor des panneaux en jeu s'efface une fois la partie finie : il n'apparait pas parmi les decors d'ES.
            MultiplayerDecor.Effacer();
            lock (_verrou)
            {
                _enCours = null;
            }
        }
    }

    private sealed record Partie(Process Lanceur, Dictionary<string, Dictionary<string, string?>> ARendre, DateTime Debut, GameReference Jeu,
        string? DepartDuCoeur = null, string? NativeSessionId = null, Leaderboard.EsReturnedGame? EsGame = null);

    /// <summary>Le lancement avec le PlayerDeck (pose par Program.cs : pas de changement du constructeur).</summary>
    public RetroBat.Api.Deck.DeckLaunchService? Deck { get; set; }

    /// <summary>
    /// Dessine les panneaux des joueurs (pseudo, personnage choisi, lettre et cote, ping) et les ecrit comme un decor de
    /// RetroBat ; rend le nom du decor a passer au lanceur, ou null (jeu non concerne, ecran sans bandes, echec). Jamais
    /// bloquant : une partie sans panneaux reste une partie.
    /// </summary>
    private string? PoserLesPanneaux(MultiplayerRoom room, MultiplayerInstalledGame jeu, string systeme, int joueurs)
    {
        try
        {
            var place = room.Launch!.Seat;
            if (!MultiplayerDecor.Concerne(jeu.Game) || jeu.Game.VueDeLaPlace(place, joueurs) is not null
                || MultiplayerLaunchPlan.ShaderDeLaPlace(jeu.Game, place, joueurs) is not null)
            {
                return null;
            }

            var ecran = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
            if (RetroBat.Api.Leaderboard.PanneauxEnJeu.Calculer(ecran.Width, ecran.Height, jeu.Game.Format) is not { } bandes)
            {
                _journal.LogInformation("MULTIPLAYER : pas de panneaux en jeu, l'ecran {Largeur} x {Hauteur} n'a pas de bandes pour un jeu en {Format}",
                    ecran.Width, ecran.Height, jeu.Game.Aspect ?? "4:3");
                return null;
            }

            var assis = room.Players.Where(j => j.Seat is not null).ToList();
            var personnages = PersonnagesDesPlaces(jeu, assis);
            var fiches = assis.Select(j =>
            {
                var siege = j.Seat!.Value;
                var (nom, image) = personnages.TryGetValue(siege, out var p) ? p : (string.Empty, null);
                var cote = j.Rating;
                return new RetroBat.Api.Leaderboard.PanneauxEnJeu.Joueur(
                    siege,
                    j.Pseudo.Length > 0 ? j.Pseudo : j.Handle,
                    nom,
                    image,
                    cote is null ? string.Empty : cote.Lettre,
                    cote is null ? string.Empty : MultiplayerDecor.Cote(cote.Value),
                    cote is null || cote.Provisional ? null : MultiplayerDecor.Palier(cote.Value),
                    j.RttMs,
                    cote?.Wins,
                    cote?.Streak);
            }).ToList();
            var type = RetroBat.Api.Leaderboard.StylesDesEcrans.TypeDe(jeu.Game.EloType, jeu.Game.Family);
            // Un fanart ecarte au catalogue (suggestif) ne sert pas : les bandes restent sur leur fond (E4, 26/10).
            var fanart = jeu.Game.Ecran?.Fanart == false ? null : RetroBat.Api.Media.MediaDuGamelist.Resoudre(jeu.Path, "fanart", "image");
            var mots = new RetroBat.Api.Leaderboard.PanneauxEnJeu.MotsDesPanneaux(
                _panneau.Texte("multiplayer.panel.wins", "WINS"), _panneau.Texte("multiplayer.panel.streak", "STREAK"));
            using var image = RetroBat.Api.Leaderboard.PanneauxEnJeu.Dessiner(ecran.Width, ecran.Height, bandes, type, fanart, fiches, mots,
                jeu.Game.Ecran?.Police, jeu.Game.Ecran?.RegardeAGauche == true,
                fichierDuLogo: Aventure is { } enAventure && enAventure.EstUneAventure(room) ? RetroBat.Api.Adventure.AdventureCollection.Logo : null);
            // Le decor porte le nom de ce que le lanceur charge (-rom) : pour un dossier « .game », le fichier qu'il contient.
            if (!MultiplayerDecor.Ecrire(systeme, jeu.Fichier, image, bandes))
            {
                return null;
            }

            _journal.LogInformation("MULTIPLAYER : panneaux en jeu poses (decor {Decor}, bandes {Gauche} et {Droite} pixels, {Joueurs} joueurs, fanart {Fanart})",
                MultiplayerDecor.Nom, bandes.Gauche, bandes.Droite, fiches.Count, fanart is null ? "absent" : "present");
            return MultiplayerDecor.Nom;
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : panneaux en jeu non poses");
            return null;
        }
    }

    /// <summary>
    /// NIVEAU NELFEPLAY : le personnage de chaque place (le premier choix du catalogue) et son image du Data Pack ; un choix
    /// distinct deja pris par une place d'avant passe au suivant libre, comme le depart pret l'ecrit.
    /// </summary>
    private static IReadOnlyDictionary<int, (string Nom, string? Image)> PersonnagesDesPlaces(MultiplayerInstalledGame jeu, IReadOnlyList<MultiplayerJoueur> assis)
    {
        var resultat = new Dictionary<int, (string, string?)>();
        if (!jeu.ChoixOuverts || jeu.Game.Choices is not { Count: > 0 } choix)
        {
            return resultat;
        }

        var premier = choix[0];
        var voulues = assis.GroupBy(j => j.Seat!.Value)
            .Select(g => (Place: g.Key, Valeur: g.First().Choices is { } c && c.TryGetValue(premier.Key, out var v) ? v : premier.Default))
            .ToList();
        IReadOnlyDictionary<int, int> retenues = premier.Distinct ? premier.Departager(voulues) : voulues.ToDictionary(v => v.Place, v => v.Valeur);
        foreach (var (place, valeur) in retenues)
        {
            var valeurDuChoix = premier.ValeursDe(place).FirstOrDefault(x => x.Value == valeur);
            var image = valeurDuChoix?.CheminDeLImage(MultiplayerStatsProfil.DossierDuCatalogue);
            resultat[place] = (valeurDuChoix?.Name ?? string.Empty, image is not null && File.Exists(image) ? image : null);
        }

        return resultat;
    }

    /// <summary>Pose les reglages, lance, et annonce la partie quand l'emulateur est la.</summary>
    private async Task<Partie?> LancerAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, IReadOnlyList<string> netplay, ProgressionDuLancement? progression = null, string? lignesDuJoueur = null)
    {
        var lancement = room.Launch!;
        var systeme = MultiplayerCollectionSyncService.SystemeDuLancement(jeu.Game.System,
            NetplayHostService.SystemeDuChemin(jeu.Path, RetroBatPaths.RomsRoot));
        var coeur = jeu.Core?.Core ?? string.Empty;
        // Sans ES, les manettes se calculent comme ES le ferait : le lanceur n'en cherche aucune lui-meme (EsManettes).
        progression?.Commencer(ProgressionDuLancement.Manettes);
        var choix = EsManettes.PourLancer(_journal);
        progression?.Finir(ProgressionDuLancement.Manettes);
        // Le joueur 1 de la borne est une vraie manette : un vJoy passe derriere (27/10).
        var manettes = EsManettes.VirtuellesEnDernier(choix.Arguments);
        if (manettes != choix.Arguments)
        {
            _journal.LogInformation("MULTIPLAYER : manette virtuelle (vJoy) rangee apres les vraies");
        }
        // En netplay, chaque borne joue avec SON joueur 1 de RetroArch, quelle que soit sa place : si le panel n'y est pas,
        // ses commandes ne repondent pas (vu le 22/10 sur la seconde borne). Le journal dit donc qui est le joueur 1.
        _journal.LogInformation("MULTIPLAYER : manettes transmises au lanceur ({Source}) : {Manettes}", choix.Source, MultiplayerLaunchPlan.NomsDesManettes(manettes));
        var joueurs = Math.Max(2, lancement.Players);
        // Les panneaux en jeu (CDC Ecrans v1.0, lot E3) : un decor que RetroArch affiche lui-meme, dans les bandes.
        // PAS DE PLAYERDECK EN MULTIPLAYER (decision du user du 09/11, remplace H-D17) : les panneaux des joueurs, toujours. Un
        // lancement prepare plus tot avec un Deck ne se rattache pas a la room.
        Deck?.Retirer("multiplayer");
        progression?.Commencer(ProgressionDuLancement.Panneaux);
        var decor = PoserLesPanneaux(room, jeu, systeme, joueurs);
        progression?.Finir(ProgressionDuLancement.Panneaux);
        // Le depart par place, les reglages de la place, le lanceur : jusqu'au demarrage de RetroArch.
        progression?.Commencer(ProgressionDuLancement.Lanceur);
        // NELFEPLAY ADVENTURE : le jeu tel que cette place le lance (l'invite ne sauve jamais l'etat de sortie de l'hote).
        var jeuLance = Aventure is { } enAventurePlace && enAventurePlace.EstUneAventure(room)
            ? enAventurePlace.JeuPourLaPlace(room, jeu.Game, lancement.Role == "host")
            : jeu.Game;
        var reglagesDuLanceur = Aventure is { } pourLeLanceur && pourLeLanceur.EstUneAventure(room)
            ? pourLeLanceur.ReglagesDuLanceur(room, lancement.Role == "host")
            : null;
        // L'IDENTITE DU JOUEUR (Diablo, 03/12) : player.ini ecrit avant CHAQUE lancement, hote comme invite, dans le dossier de sauvegardes de
        // la partie (celui de l'aventure, ou le dossier propre du jeu en partie libre). Sans lui le coeur prend le nom d'utilisateur de RetroArch.
        if (jeu.Game.IdentityFile is { Length: > 0 })
        {
            reglagesDuLanceur ??= MultiplayerIdentiteDuJoueur.ReglagesDuLanceur(jeu.Game);
            if (reglagesDuLanceur is not null && reglagesDuLanceur.TryGetValue("retroarch.savefile_directory", out var dossierDesSauvegardes))
            {
                var ecrit = MultiplayerIdentiteDuJoueur.Poser(jeu.Game, room, dossierDesSauvegardes, lignesDuJoueur);
                _journal.LogInformation("MULTIPLAYER : {Jeu}, identite du joueur {Etat} ({Room})", jeu.Game.Id, ecrit is null ? "NON ecrite (le coeur prendra le nom d'utilisateur de RetroArch)" : "ecrite", room.Room);
            }
        }

        // LES SUCCES (02/12, revise V24-24) : hardcore quand aucun etat n'est charge, hors hardcore avec un depart pret, coupes en aventure.
        var succes = MultiplayerLaunchPlan.SuccesDeLaPartie(Aventure is { } pourLesSucces && pourLesSucces.EstUneAventure(room), DepartDeLaRoom(room, jeu) is not null);
        _journal.LogInformation("MULTIPLAYER : {Jeu}, succes RetroAchievements {Succes} ({Room})", jeu.Game.Id, succes, room.Room);
        var options = MultiplayerLaunchPlan.OptionsDuLancement(jeuLance, lancement.Seat, netplay, joueurs, decor, reglagesDuLanceur, succes);
        if (options is null || !CommandsController.NomDeLanceur(systeme) || !CommandsController.NomDeLanceur(coeur))
        {
            progression?.Echouer(ProgressionDuLancement.Lanceur);
            _journal.LogWarning("MULTIPLAYER : lancement de {Jeu} refuse (systeme « {Systeme} », coeur « {Coeur} »)", jeu.Game.Id, systeme, coeur);
            return null;
        }

        var arguments = MultiplayerLaunchPlan.ArgumentsAvecOptions(manettes, systeme, coeur, jeu.Fichier, options);
        // V1 is restricted to a physical ROM, the ordinary controller order and profiles fully represented by the descriptor.
        MultiplayerManifest? manifest = null;
        if (NativeMultiplayerLaunch.Enabled(_options?.CurrentValue, lancement.Players) && File.Exists(jeu.Path) &&
            string.Equals(jeu.Path, jeu.Fichier, StringComparison.OrdinalIgnoreCase) && manettes == choix.Arguments &&
            !jeu.Game.TwinStick && jeu.Game.SeatRemap is not { Count: > 0 } && jeu.Game.LauncherOptions is not { Count: > 0 } &&
            jeu.Game.IdentityFile is not { Length: > 0 } && Aventure?.EstUneAventure(room) != true &&
            jeu.Game.CoreStart is null && lancement.Role is ("host" or "guest"))
        {
            manifest = MultiplayerManifest.FromPlan(systeme, jeu.Fichier, coeur, lancement.Role == "host" ? "host" : "client",
                jeu.Game.PortsDeLaPlace(lancement.Seat), options, jeu.Game.ClassePour(PlacesDe(room)) || MultiplayerScoring.Concourt(jeu.Game));
        }

        // LE DEPART PAR PLACE (29/10) : l'etat de cette place, la ou le coeur le cherche ; sans lui, la borne ne part pas
        // (elle demarrerait au menu pendant que les autres jouent).
        var departDuCoeur = MultiplayerDepartDuCoeur.Poser(jeu, joueurs, lancement.Seat,
            Path.Combine(RetroBatPaths.PluginRoot, "resources", "multiplayer"), MultiplayerDepartDuCoeur.DossierSysteme);
        if (!departDuCoeur.Ok)
        {
            progression?.Echouer(ProgressionDuLancement.Lanceur);
            _journal.LogWarning("MULTIPLAYER : depart par place de {Jeu} non pose ({Raison}) : lancement annule", jeu.Game.Id, departDuCoeur.Raison);
            return null;
        }
        if (departDuCoeur.Fichier is not null)
        {
            _journal.LogInformation("MULTIPLAYER : depart par place de {Jeu} pose pour la place {Place}", jeu.Game.Id, lancement.Seat);
        }
        else if (departDuCoeur.Raison is not null)
        {
            _journal.LogInformation("MULTIPLAYER : {Jeu} sans depart par place ({Raison})", jeu.Game.Id, departDuCoeur.Raison);
        }

        // L'ECRAN DE LANCEMENT TIENT DEVANT LE JEU (28/10) : chez l'hote d'un depart pret, tant que la boucle du depart le
        // fige (rien ne bouge dessous) ; chez un invite, le temps de sa connexion. Sans boucle, il s'efface a l'arrivee du jeu.
        var tenir = lancement.Role == "host"
            ? DepartDeLaRoom(room, jeu) is not null && MultiplayerAttenteDesInvites.BoucleEnService
            : lancement.Role == "guest";
        _panneau.AnnoncerLeLancement(room, jeu, tenir);

        var imposees = new Dictionary<string, string>(MultiplayerLaunchPlan.OptionsDuCoeur(jeu.Core, Math.Max(2, lancement.Players), lancement.Seat), StringComparer.Ordinal);
        // LES REGLES RETENUES (01/12) : l'option declaree par le catalogue (`remember`) prend la valeur gardee, ou son defaut,
        // chez l'hote comme chez l'invite ; le spectateur cache copie ces options. Toujours posee : le fichier est global.
        foreach (var (cle, valeur) in MultiplayerReglesRetenues.OptionsAPoser(jeu.Game, _optionsRetenues))
        {
            imposees[cle] = valeur;
            _journal.LogInformation("MULTIPLAYER : {Jeu}, option retenue {Option} = {Valeur}", jeu.Game.Id, cle, valeur);
        }

        var optionsAvant = RetroArchConfigEdit.Poser(OptionsDesCoeurs, imposees);
        // Les DIP du jeu que le catalogue ne fixe pas reprennent la valeur par defaut du coeur, la meme sur toutes les
        // bornes : le netplay ne synchronise pas les options, et une difficulte ou un nombre de vies changes sur une
        // seule borne desynchroniseraient la partie. Les reglages du joueur sont rendus a la fin.
        if (MultiplayerLaunchPlan.PrefixeDesDip(jeu.Game, coeur) is { } prefixe)
        {
            foreach (var (cle, valeur) in RetroArchConfigEdit.Retirer(OptionsDesCoeurs,
                         cle => cle.StartsWith(prefixe, StringComparison.Ordinal) && !imposees.ContainsKey(cle)))
            {
                optionsAvant.TryAdd(cle, valeur);
            }
        }

        // L'ecran partage : la vue de cette place, a son format (« -ratio config » sur la ligne du lanceur).
        var vue = jeu.Game.VueDeLaPlace(lancement.Seat, joueurs);
        var reglagesDeLaPlace = new Dictionary<string, string>(MultiplayerLaunchPlan.Place(jeu.Game.PortsDeLaPlace(lancement.Seat)), StringComparer.Ordinal);
        foreach (var (cle, valeur) in MultiplayerLaunchPlan.ReglagesDesSucces(succes))
        {
            reglagesDeLaPlace[cle] = valeur;
        }

        if (jeu.Game.TeamRelay is not null)
        {
            foreach (var (cle, valeur) in MultiplayerLaunchPlan.PartageDesPorts)
            {
                reglagesDeLaPlace[cle] = valeur;
            }
        }

        // REPLAY EN NETPLAY (lot 3) : le controle des images arreterait l'enregistrement a la premiere resynchronisation.
        foreach (var (cle, valeur) in MultiplayerLaunchPlan.ReglagesDuReplayEnNetplay(
                     RetroBat.Api.Replay.Recording.ReplayRecorderService.RetroArchNelfePlayNetplay()))
        {
            reglagesDeLaPlace[cle] = valeur;
        }

        // NELFEPLAY ADVENTURE : les sauvegardes du jeu vont dans le dossier de l'aventure, jamais dans celles du joueur.
        // L'INVITE AUSSI (26/11) : sa sauvegarde personnelle n'est jamais touchee, il ecrit dans le dossier de l'aventure comme l'hote.
        if (Aventure is { } enAventure && enAventure.EstUneAventure(room))
        {
            foreach (var (cle, valeur) in lancement.Role == "host" ? enAventure.ReglagesDeLaPlace(room) : enAventure.ReglagesDeLInvite(room))
            {
                reglagesDeLaPlace[cle] = valeur;
            }
        }

        if (vue is not null)
        {
            reglagesDeLaPlace["video_aspect_ratio"] = MultiplayerLaunchPlan.FormatPourRetroArch(jeu.Game, vue);
        }

        if (lancement.Role == "host")
        {
            reglagesDeLaPlace["netplay_max_connections"] = MultiplayerLaunchPlan.ConnexionsDeLHote(joueurs, MultiplayerSpectateur.Prevu)
                .ToString(CultureInfo.InvariantCulture);
        }

        // LE DEPART ATTEND TOUT LE MONDE (27/10) : l'hote d'un depart pret passe au ralenti x30 en attendant ses invites ; son
        // journal (celui du lanceur) dit l'arrivee de chaque invite (MultiplayerAttenteDesInvites).
        if (MultiplayerAttenteDesInvites.EnService && lancement.Role == "host" && DepartDeLaRoom(room, jeu) is not null)
        {
            foreach (var (cle, valeur) in MultiplayerAttenteDesInvites.Reglages)
            {
                reglagesDeLaPlace[cle] = valeur;
            }
        }

        var aRendre = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase)
        {
            [OptionsDesCoeurs] = optionsAvant,
            [ConfigRetroArch] = RetroArchConfigEdit.Poser(ConfigRetroArch, reglagesDeLaPlace),
        };
        // LE REMAPPAGE DE LA PARTIE (Title Fight, 27/10) : tout le fichier du jeu, rendu tel quel apres la partie.
        var deuxSticksArcade = MultiplayerLaunchPlan.DeuxSticksArcade(manettes);
        if (MultiplayerLaunchPlan.Remappage(jeu.Game, lancement.Seat, joueurs, deuxSticksArcade) is { } remappage
            && MultiplayerLaunchPlan.CheminDuRemappage(RacineRetroArch, coeur, jeu.Path) is { } cheminDuRemappage)
        {
            try
            {
                aRendre[cheminDuRemappage] = RetroArchConfigEdit.Remplacer(cheminDuRemappage, remappage);
                _journal.LogInformation("MULTIPLAYER : remappage de {Jeu} pose pour la place {Place} ({Sticks})", jeu.Game.Id, lancement.Seat,
                    deuxSticksArcade ? "deux sticks arcade" : "une manette, deux sticks ou boutons");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journal.LogWarning(ex, "MULTIPLAYER : remappage de {Jeu} non pose", jeu.Game.Id);
            }
        }

        RetroArchConfigEdit.Noter(Journal, aRendre);
        if (vue is not null)
        {
            PoserLesFichiersDeShader(MultiplayerLaunchPlan.FichiersDeLaVue(vue));
        }
        else if (jeu.Game.Screens > 1)
        {
            PoserLeShader(jeu.Game.EcranDeLaPlace(lancement.Seat), jeu.Game.Screens);
        }

        _journal.LogInformation("MULTIPLAYER : {Jeu} lance en {Role}, place {Place} sur {Joueurs}, coeur {Coeur}",
            jeu.Game.Id, lancement.Role, lancement.Seat, lancement.Players, coeur);
        // Jusqu'a l'arrivee de l'emulateur, la salle ne se quitte pas et le panneau ne se rouvre pas (voir LancementEnCours).
        var lanceA = DateTime.Now;
        _session.LancementEnCours = room.Room;
        PoserLaPartieQuiConcourt(room, jeu, lancement);
        var native = manifest is null ? null : await _native.TryStartAsync(manifest, room.Room,
            () => NetplayLaunch.PreparerLeLancement(arguments, _journal),
            (window, pid) => _panneau.CederLaPresentationAuLancement(room.Room, window, pid),
            observeGame: _options is not null && NativePresentationPolicy.Allows(_options.CurrentValue, "scenes")).ConfigureAwait(false);
        Process? lanceur;
        if (native is null)
        {
            _sonDEs?.Couper();
            lanceur = NetplayLaunch.DemarrerDirectement(arguments, _journal);
        }
        else
        {
            lanceur = native.Launcher;
            if (lanceur is not null) NotificationsRetroArch.Suivre(arguments, lanceur, _journal);
        }
        if (lanceur is null)
        {
            progression?.Echouer(ProgressionDuLancement.Lanceur);
            MultiplayerScoring.Oublier();
            if (native is null) _sonDEs?.Rendre();
            FinDuLancement(room.Room);
            Rendre(aRendre);
            if (native is not null) _native.Clean(manifest!.SessionId);
            MultiplayerDepartDuCoeur.Retirer(departDuCoeur.Fichier);
            _panneau.Fermer();
            return null;
        }

        progression?.Finir(ProgressionDuLancement.Lanceur);
        progression?.Commencer(ProgressionDuLancement.Jeu);
        var reference = new GameReference { SystemId = systeme, GamePath = jeu.Path, GameName = jeu.Game.Name };
        var finNative = native is null ? null : lanceur.WaitForExitAsync();
        _ = Task.Run(() => AnnoncerQuandLEmulateurEstLaAsync(reference, room.Room, lanceA, sansManette: native is null && manettes.Length == 0, finNative: finNative,
            hote: lancement.Role == "host" ? (room, jeu) : null, progression: progression));
        return new Partie(lanceur, aRendre, DateTime.UtcNow, reference, departDuCoeur.Fichier, native is null ? null : manifest!.SessionId, native?.EsGame);
    }

    /// <summary>
    /// UNE COOP CONCOURT DE BASE (decision user du 2026-10-31) : le rapporteur prend cette partie au debut du jeu et soumet a
    /// la fin le 1CC MULTI et le 1LC MULTI de cette place, si le site les a ouverts pour le jeu. Le depart est celui que
    /// l'hote charge (l'etat du catalogue et les choix des joueurs), le meme pour chaque borne ; l'hote seul le charge.
    /// </summary>
    private void PoserLaPartieQuiConcourt(MultiplayerRoom room, MultiplayerInstalledGame jeu, MultiplayerLancement lancement)
    {
        if (!MultiplayerScoring.Concourt(jeu.Game))
        {
            MultiplayerScoring.Oublier();
            return;
        }

        var depart = DepartDeLaRoom(room, jeu);
        var empreinte = depart is { Sha256.Length: > 0 } ? depart.Sha256.ToLowerInvariant() : null;
        IReadOnlyList<ChoixDuDepart> choix = empreinte is null ? [] : MultiplayerScoring.ChoixEcrits(jeu.Game, ChoixEtPseudos(room).Choix);
        var hote = string.Equals(lancement.Role, "host", StringComparison.Ordinal);
        var partie = new PartieMultiplayerCertifiee(room.Room, lancement.Seat, jeu.Game.PlaceDuJeu(lancement.Seat), Math.Max(2, lancement.Players),
            jeu.Path, empreinte, choix, hote && empreinte is not null ? 1 : 0);
        MultiplayerScoring.Poser(partie, DateTime.UtcNow);
        _journal.LogInformation("MULTIPLAYER : {Jeu} concourt (1CC MULTI, 1LC MULTI), place {Place}, {Depart}", jeu.Game.Id, lancement.Seat,
            empreinte is null ? "demarrage a froid" : "depart " + empreinte[..12] + (choix.Count > 0 ? ", " + choix.Count + " choix" : string.Empty));
    }

    /// <summary>Le lancement de cette salle est fini (l'emulateur est la, ou la partie n'a pas pu partir).</summary>
    private void FinDuLancement(string room)
    {
        if (_session.LancementEnCours == room)
        {
            _session.LancementEnCours = null;
        }
    }

    /// <summary>
    /// SANS EMULATIONSTATION, PERSONNE NE DIT QUEL JEU TOURNE (voir le lancement a moteur impose). On pose le jeu
    /// nous-memes et on annonce son debut quand l'emulateur parait : avant, l'annonce fermerait la presentation
    /// « Les joueurs se synchronisent… » pendant que RetroArch charge encore. Seul compte un emulateur demarre apres ce
    /// lancement : un RetroArch deja ouvert (un banc, le 25/10) effacait la presentation 48 s avant le vrai jeu.
    /// </summary>
    private async Task AnnoncerQuandLEmulateurEstLaAsync(GameReference jeu, string room, DateTime lanceA, bool sansManette, Task? finNative,
        (MultiplayerRoom Room, MultiplayerInstalledGame Jeu)? hote = null, ProgressionDuLancement? progression = null)
    {
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < limite && finNative?.IsCompleted != true && !EmulatorForeground.EmulateurDeJeuTourne(lanceA.AddSeconds(-1)))
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }

        var parEs = finNative is not null;
        if (parEs && (finNative!.IsCompleted || !EmulatorForeground.EmulateurDeJeuTourne(lanceA.AddSeconds(-1))))
        {
            FinDuLancement(room);
            progression?.Echouer(ProgressionDuLancement.Jeu);
            return;
        }

        // L'emulateur est la (ou le delai passe) ; l'invite rejoint alors l'hote, que le depart donne termine.
        progression?.Finir(ProgressionDuLancement.Jeu);
        if (hote is null) progression?.Commencer(ProgressionDuLancement.Hote);
        if (progression is not null)
        {
            _journal.LogInformation("MULTIPLAYER : le jeu est la ({Etapes})", progression.Resume());
        }

        FinDuLancement(room);
        _panneau.EffacerPourLeJeu();
        if (!parEs)
        {
            jeu.LaunchId ??= LaunchIdentity.Open(jeu.GamePath);   // ECR-08
            _contexte.Ui.Running = jeu;
            _contexte.Ui.State = "playing";
            await _bus.PublishAsync(new EventEnvelope
            {
                Type = "ui.game.started",
                Payload = new { Source = "multiplayer", jeu.SystemId, jeu.GamePath, jeu.GameName, Direct = true, jeu.LaunchId },
            }).ConfigureAwait(false);
        }
        // LE DIRECT D'UNE PARTIE MULTIPLAYER (27/10) : l'hote voit toute la partie ; sa borne la filme et se porte candidate
        // au direct partage, avec les joueurs de chaque place (voir DirectPartageService).
        if (hote is { } h)
        {
            await _bus.PublishAsync(new EventEnvelope
            {
                Type = EvenementPartieDeLHote,
                Payload = PartieDeLHote(h.Room, h.Jeu),
            }).ConfigureAwait(false);
        }

        if (!parEs) _ = EmulatorForeground.FocusEmulatorWhenUpAsync();
        if (sansManette)
        {
            await PrevenirSansManetteAsync().ConfigureAwait(false);
        }
    }

    /// <summary>La partie MULTIPLAYER de cette borne, qui l'heberge, a commence : son direct peut partir.</summary>
    public const string EvenementPartieDeLHote = "multiplayer.host.started";

    /// <summary>
    /// Tous les invites sont a leur place : la rencontre commence (repere du film de la rencontre, CDC films MULTIPLAYER du
    /// 08/11). Charge : <c>Room</c>, <c>Invites</c>, <c>Utc</c> (l'heure du vrai depart).
    /// </summary>
    public const string EvenementRencontreCommencee = "multiplayer.match.started";

    /// <summary>
    /// La fin de la rencontre (ou de la coop) est lue ; le jeu se ferme dans <c>FermetureS</c> secondes. Charge : <c>Room</c>,
    /// <c>Issue</c>, <c>Coop</c>, <c>FermetureS</c>, <c>Utc</c> (l'heure de la fin lue).
    /// </summary>
    public const string EvenementRencontreFinie = "multiplayer.match.ended";

    /// <summary>La fin lue, sur le bus : la capture borne le film de la rencontre (fin lue plus le delai de fermeture).</summary>
    private async Task PublierLaFinAsync(MultiplayerRoom room, string issue, bool coop, int fermetureS)
    {
        try
        {
            await _bus.PublishAsync(new EventEnvelope
            {
                Type = EvenementRencontreFinie,
                Payload = new { room.Room, Issue = issue, Coop = coop, FermetureS = fermetureS, Utc = DateTime.UtcNow },
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _journal.LogDebug(ex, "MULTIPLAYER : fin de {Room} non publiee sur le bus", room.Room);
        }
    }

    /// <summary>
    /// Le spectateur cache passe-t-il avant les invites (D-M9) ? Une partie de consoles reliees (bloc <c>spectator</c> du
    /// coeur) dont l'hote l'a prevu, l'interrupteur en service. Pur.
    /// </summary>
    internal static bool SpectateurAvantLesInvites(bool prevu, bool vueDuSpectateur, bool enService)
        => prevu && vueDuSpectateur && enService;

    /// <summary>Le temps laisse au spectateur pour se connecter, au plus (comme MultiplayerSpectateur.LancerAsync).</summary>
    internal static readonly TimeSpan ConnexionDuSpectateurAuPlus = TimeSpan.FromSeconds(60);

    /// <summary>Le temps laisse a la capture pour prendre son film une fois le spectateur connecte (elle attend 3 s).</summary>
    internal static readonly TimeSpan FilmDuSpectateurAuPlus = TimeSpan.FromSeconds(15);

    /// <summary>La marge gardee avant la limite de publication de la plateforme.</summary>
    internal static readonly TimeSpan MargeDePublication = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Le temps que le spectateur peut prendre avant la publication de la session : 60 s au plus, et jamais au-dela de la
    /// limite de la plateforme moins 5 s ; zero si elle est deja passee. Pur.
    /// </summary>
    internal static TimeSpan AttenteDuSpectateur(DateTime maintenant, DateTime limiteDePublication)
    {
        var reste = limiteDePublication - MargeDePublication - maintenant;
        if (reste <= TimeSpan.Zero) return TimeSpan.Zero;
        return reste < ConnexionDuSpectateurAuPlus + FilmDuSpectateurAuPlus ? reste : ConnexionDuSpectateurAuPlus + FilmDuSpectateurAuPlus;
    }

    /// <summary>
    /// LE SPECTATEUR AVANT LES INVITES (D-M9, 08/11) : l'hote lance son spectateur cache sur la session du lobby, attend qu'il ait
    /// rejoint la partie, puis que la capture ait pris son film (MultiplayerSpectateur.Filme). Borne par la limite de publication
    /// de la plateforme. Sans connexion a temps, le spectateur s'arrete : la capture filme alors l'hote, comme avant. Les invites
    /// recoivent la session ensuite seulement.
    /// </summary>
    private async Task PrendreLeSpectateurAvantLesInvitesAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu,
        MultiplayerSessionNetplay session, DateTime limiteDePublication)
    {
        if (jeu.Core is not { Spectator: { } vue } coeur) return;
        var attente = AttenteDuSpectateur(DateTime.UtcNow, limiteDePublication);
        var debut = DateTime.UtcNow;
        using var delai = new CancellationTokenSource(attente);
        var connecte = false;
        try
        {
            if (attente > TimeSpan.Zero)
            {
                var joueurs = Math.Max(2, room.Players.Count(j => j.Seat is not null));
                var options = MultiplayerSpectateur.OptionsDuSpectateur(coeur, vue, joueurs);
                connecte = await MultiplayerSpectateur.LancerAsync(session, coeur.Core, jeu.Fichier, options, _journal, delai.Token)
                    .ConfigureAwait(false);
            }
            // Connecte : la capture prend son film 3 s plus tard ; une capture coupee (reglage, borne modeste) ne fait pas
            // attendre les invites plus de 15 s.
            var connecteA = DateTime.UtcNow;
            while (connecte && !MultiplayerSpectateur.Filme && DateTime.UtcNow - connecteA < FilmDuSpectateurAuPlus
                   && DateTime.UtcNow - debut < attente)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), delai.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // La limite de publication : la session part sans attendre davantage.
        }
        catch (Exception ex)
        {
            _journal.LogInformation("Spectateur : lancement avant les invites interrompu ({Message}).", ex.Message);
        }

        if (!MultiplayerSpectateur.Connecte)
        {
            // Jamais connecte : il s'arrete, la capture filme l'hote (sa console seule), et la session part.
            MultiplayerSpectateur.Arreter();
            _journal.LogInformation("Spectateur : pas connecte en {Secondes:F0} s, la session de {Room} part sans lui ; l'hote filme sa console",
                (DateTime.UtcNow - debut).TotalSeconds, room.Room);
            return;
        }

        _journal.LogInformation(MultiplayerSpectateur.Filme
                ? "Spectateur : connecte et filme en {Secondes:F0} s, la session de {Room} part aux invites"
                : "Spectateur : connecte en {Secondes:F0} s, film pas encore pris ; la session de {Room} part aux invites",
            (DateTime.UtcNow - debut).TotalSeconds, room.Room);
    }

    /// <summary>
    /// Ce que le direct d'une partie MULTIPLAYER a besoin d'en savoir : la gameroom (le site verifie que cette borne
    /// l'heberge), le jeu, et chaque place avec son joueur et sa cote. Pur.
    /// </summary>
    internal static MultiplayerPartieDeLHote PartieDeLHote(MultiplayerRoom room, MultiplayerInstalledGame jeu)
    {
        var places = room.Players.Where(j => j.Seat is not null).OrderBy(j => j.Seat)
            .Select(j => new MultiplayerPlaceDuDirect(j.Seat!.Value, j.Pseudo.Length > 0 ? j.Pseudo : j.Handle,
                j.Rating is { } c ? c.Lettre : null, j.Rating?.Value))
            .ToList();
        // La grille du spectateur cache (consoles reliees), si le direct filme le sien.
        (int, int)? grille = jeu.Core?.Spectator is { } vue ? MultiplayerSpectateur.Grille(vue.Grid, Math.Max(2, places.Count)) : null;
        return new(room.Room, jeu.Game.Id, jeu.Game.Name, jeu.Game.System, places, jeu.Game.Family, Math.Max(1, jeu.Game.Screens),
            jeu.Game.SeatScreens, grille?.Item1, grille?.Item2);
    }

    private const string MessageSansManetteParDefaut =
        "No controller found for this game: only the keyboard responds. Plug in a controller, set it up in EmulationStation, then start the game again.";

    /// <summary>
    /// AUCUNE MANETTE POUR CETTE PARTIE (decision du user du 26/10 : « utilise les messages retroarch ») : ni ES, ni le
    /// calcul, ni les journaux n'en donnent une, et le lanceur n'en cherche pas. Le joueur l'apprend dans RetroArch, le
    /// jeu charge, trois fois : RetroArch ne tient un message que trois secondes.
    /// </summary>
    private async Task PrevenirSansManetteAsync()
    {
        var commandes = new CommandesRetroArchUdp();
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < limite)
        {
            var statut = await commandes.DemanderAsync("GET_STATUS", CancellationToken.None).ConfigureAwait(false);
            if (statut is not null && (statut.Contains("PLAYING", StringComparison.Ordinal) || statut.Contains("PAUSED", StringComparison.Ordinal)))
            {
                break;
            }
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }

        var texte = _panneau.Texte("multiplayer.no_controller", MessageSansManetteParDefaut);
        // Le Deck pose : la plaque de ses rails le dit (une fois, elle reste plus longtemps que RetroArch)
        if (RetroBat.Api.Deck.DeckSilence.DireSiPose(RetroBat.Api.Deck.DeckNotices.Message("multiplayer.no_controller", RetroBat.Api.Deck.DeckSeverity.Alert,
                "NO PAD", "CHECK YOUR CONTROLLER", "multiplayer", RetroBat.Api.Deck.DeckNotices.Long)))
        {
            _journal.LogWarning("MULTIPLAYER : aucune manette pour cette partie, le joueur est prevenu dans le Deck");
            return;
        }
        // RetroArch muet pour la partie (11/11) : le bandeau de l'API, une fois, tenu plus longtemps que RetroArch
        if (NotificationsRetroArch.AuBandeau("MULTIPLAYER", texte, 10000, alerte: true))
        {
            _journal.LogWarning("MULTIPLAYER : aucune manette pour cette partie, le joueur est prevenu par le bandeau");
            return;
        }
        _journal.LogWarning("MULTIPLAYER : aucune manette pour cette partie, le joueur est prevenu dans RetroArch");
        for (var i = 0; i < 3; i++)
        {
            await commandes.EnvoyerAsync("SHOW_MSG " + texte.ReplaceLineEndings(" ").Trim(), CancellationToken.None).ConfigureAwait(false);
            await Task.Delay(3200).ConfigureAwait(false);
        }
    }

    /// <summary>Attend que le lanceur rende la main, rend les reglages et annonce la fin. Rend la duree, en secondes.</summary>
    /// <summary>
    /// Le bilan du wrapper de cette partie, attendu 4 s apres sa fin et journalise. Rend le motif d'annulation d'une
    /// rencontre classee (triche, retour arriere, avance rapide, execution anticipee, chargement d'etat en trop), ou null.
    /// </summary>
    private async Task<string?> JugerLeBilanAsync(MultiplayerRoom room, MultiplayerGame jeu, DateTime debut, int chargementsPermis)
    {
        var bilan = await _bilans.AttendreAsync(debut, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        _corrections = bilan is { } lu && lu.TryGetProperty("netplay_rollbacks", out var corrections) && corrections.TryGetInt64(out var nombre) ? nombre : null;
        if (bilan is not { } b)
        {
            _journal.LogInformation("MULTIPLAYER : pas de bilan du wrapper pour {Room} ({Jeu})", room.Room, jeu.Id);
            return null;
        }

        var (annulee, motif) = MultiplayerBilanDuWrapper.Juger(b, chargementsPermis);
        _journal.LogInformation("MULTIPLAYER : bilan du wrapper pour {Jeu} : {Bilan}{Verdict}", jeu.Id, MultiplayerBilanDuWrapper.Resume(b),
            annulee ? " ; rencontre annulee (" + motif + ")" : string.Empty);
        return annulee && jeu.EstClasse ? motif : null;
    }

    /// <summary>
    /// Le releve de la partie, une fois RetroArch sorti et avant qu'un autre lancement n'ecrase son journal : dans le journal de
    /// l'API pour les rapports de support, et au site. Rien ici ne retient la suite, ni ne la fait tomber.
    /// </summary>
    private void NoterLaPartie(MultiplayerRoom room, int? duree)
    {
        if (duree is not { } secondes)
        {
            return;
        }

        var corrections = _corrections;
        _corrections = null;
        try
        {
            var journal = MultiplayerAttenteDesInvites.CheminDuJournal;
            var lignes = MultiplayerQualite.Lire(journal);
            var ping = MultiplayerQualite.PingDe(lignes);
            foreach (var ligne in MultiplayerQualite.LignesDuNetplay(lignes))
            {
                _journal.LogInformation("MULTIPLAYER : RetroArch dit : {Ligne}", ligne);
            }

            _journal.LogInformation("MULTIPLAYER : releve de {Room} : ping {Ping} ms, {Corrections} corrections en {Duree} s", room.Room,
                ping?.ToString(CultureInfo.InvariantCulture) ?? "?", corrections?.ToString(CultureInfo.InvariantCulture) ?? "?", secondes);
            MultiplayerQualite.Garder(journal, Path.Combine(RetroBatPaths.PluginRoot, ".log", "multiplayer"),
                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + room.Room[..Math.Min(8, room.Room.Length)] + ".log");
            _ = _client.QualiteAsync(room.Room, ping, corrections, secondes, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogDebug(ex, "MULTIPLAYER : releve de {Room} incomplet", room.Room);
        }
    }

    /// <summary>
    /// LA PARTIE EST FINIE QUAND LE COEUR EST DECHARGE (retour du user du 23/10 : « j'etais devant ES pendant 10 secondes
    /// avec netplay disconnected »). RetroArch rend alors son bilan au wrapper, puis plante en sortant (0xC0000005) et ne
    /// rend la main au lanceur qu'une dizaine de secondes plus tard. Le resultat n'attend plus cette sortie ; les reglages
    /// se rendent, et la fin du jeu s'annonce, quand le lanceur est vraiment sorti (RetroArch ecrit encore en partant).
    /// </summary>
    private async Task<int> AttendreLaFinAsync(Partie partie)
    {
        var sortie = SortirAsync(partie);
        lock (_verrou)
        {
            _sortie = sortie;
        }

        using var arret = new CancellationTokenSource();
        var coeurDecharge = _bilans.AttendreAsync(partie.Debut, Timeout.InfiniteTimeSpan, arret.Token);
        await Task.WhenAny(sortie, coeurDecharge).ConfigureAwait(false);
        arret.Cancel();
        if (!sortie.IsCompleted && (partie.NativeSessionId is not null || EmulatorForeground.RenduEnCours))
        {
            // Le RetroArch cache d'un rendu video a peut-etre rendu ce bilan : seule la sortie du lanceur fait foi.
            await sortie.ConfigureAwait(false);
        }

        var duree = (int)Math.Max(0, (DateTime.UtcNow - partie.Debut).TotalSeconds);
        _journal.LogInformation("MULTIPLAYER : partie de {Jeu} finie apres {Duree} s{Detail}", partie.Jeu.GameName, duree,
            sortie.IsCompleted ? string.Empty : " (coeur decharge, RetroArch pas encore sorti)");
        // Le spectateur cache s'arrete apres la capture, qui ferme d'abord son film.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            MultiplayerSpectateur.Arreter();
        });
        return duree;
    }

    /// <summary>
    /// LE SPECTATEUR CACHE (28/10) : une fois les invites arrives (au plus 150 s), l'hote lance son spectateur sur sa propre
    /// session, avec les options de la partie et la vue de toutes les consoles. Il vient apres le depart : sa connexion ne
    /// passe jamais pour l'arrivee d'un invite. Depuis D-M9 (08/11), seulement quand MultiplayerSpectateur.AvantLesInvites est
    /// hors service : sinon il passe avant les invites (PrendreLeSpectateurAvantLesInvitesAsync).
    /// </summary>
    private async Task LancerLeSpectateurAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, MultiplayerSessionNetplay session,
        Func<int?> liens)
    {
        try
        {
            if (jeu.Core is not { Spectator: { } vue } coeur) return;
            var joueurs = Math.Max(2, room.Players.Count(j => j.Seat is not null));
            var limite = DateTime.UtcNow.AddSeconds(150);
            while (DateTime.UtcNow < limite && (liens() ?? 0) < joueurs - 1 && MultiplayerSpectateur.Prevu)
            {
                await Task.Delay(1000).ConfigureAwait(false);
            }
            if (!MultiplayerSpectateur.Prevu) return;
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var options = MultiplayerSpectateur.OptionsDuSpectateur(coeur, vue, joueurs);
            await MultiplayerSpectateur.LancerAsync(session, coeur.Core, jeu.Fichier, options, _journal, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _journal.LogInformation("Spectateur : lancement interrompu ({Message}).", ex.Message);
        }
    }

    private async Task SortirAsync(Partie partie)
    {
        try
        {
            await partie.Lanceur.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Le lanceur a deja disparu.
        }

        // Le son d'ES revient au premier appui : cet appui le sort aussi de son ecran de veille.
        if (partie.NativeSessionId is null) _sonDEs?.RendreAuProchainAppui();
        Rendre(partie.ARendre);
        MultiplayerDepartDuCoeur.Retirer(partie.DepartDuCoeur);
        if (partie.NativeSessionId is { } nativeId)
        {
            _native.Clean(nativeId);
            partie.Lanceur.Dispose();
            return;
        }
        if (ReferenceEquals(_contexte.Ui.Running, partie.Jeu))
        {
            _contexte.Ui.Running = null;
            _contexte.Ui.State = "browsing";
        }
        if (partie.Jeu.LaunchId is { } lancement && LaunchIdentity.Current == lancement) LaunchIdentity.Close();

        await _bus.PublishAsync(new EventEnvelope
        {
            Type = "ui.game.ended",
            Payload = new { Source = "multiplayer", partie.Jeu.SystemId, partie.Jeu.GamePath, partie.Jeu.GameName, Direct = true, partie.Jeu.LaunchId },
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// La sortie du lanceur de la derniere partie, attendue avant de liberer la borne : une partie suivante poserait ses
    /// reglages, et la sortie en retard y remettrait ceux d'avant.
    /// </summary>
    private async Task AttendreLaSortieAsync()
    {
        Task? sortie;
        lock (_verrou)
        {
            sortie = _sortie;
        }

        if (sortie is null)
        {
            return;
        }

        try
        {
            await sortie.WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _journal.LogWarning("MULTIPLAYER : le lanceur n'est pas sorti 60 s apres la partie, la borne se libere quand meme");
        }
        catch (Exception ex)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : sortie du lanceur en echec");
        }
    }

    private void Rendre(Dictionary<string, Dictionary<string, string?>> aRendre)
    {
        foreach (var (fichier, avant) in aRendre)
        {
            try
            {
                RetroArchConfigEdit.Rendre(fichier, avant);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journal.LogWarning(ex, "MULTIPLAYER : reglages de {Fichier} non rendus", Path.GetFileName(fichier));
                return;   // le journal reste : le prochain demarrage reessaiera
            }
        }

        try
        {
            File.Delete(Journal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Le shader de recadrage, ecrit une fois sous les shaders de RetroBat (dossier nelfeplay).</summary>
    private void PoserLeShader(int ecran, int ecrans) => PoserLesFichiersDeShader(MultiplayerLaunchPlan.FichiersDeShader(ecran, ecrans));

    private void PoserLesFichiersDeShader(IReadOnlyDictionary<string, string> fichiers)
    {
        var dossier = Path.Combine(RetroBatPaths.RetroBatRoot, "system", "shaders", MultiplayerLaunchPlan.DossierShaders);
        try
        {
            Directory.CreateDirectory(dossier);
            foreach (var (nom, contenu) in fichiers)
            {
                var chemin = Path.Combine(dossier, nom);
                if (!File.Exists(chemin) || File.ReadAllText(chemin) != contenu)
                {
                    File.WriteAllText(chemin, contenu);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogWarning(ex, "MULTIPLAYER : shader de recadrage non ecrit, la borne affichera les deux ecrans");
        }
    }

    private static string MonPseudo(MultiplayerRoom room)
        => room.Players.FirstOrDefault(joueur => joueur.You)?.Pseudo ?? string.Empty;

    private static string Hex(int octets) => Convert.ToHexString(RandomNumberGenerator.GetBytes(octets)).ToLowerInvariant();
}

/// <summary>
/// La partie MULTIPLAYER que cette borne heberge, pour son direct (evenement multiplayer.host.started) ; sa famille
/// (coop, duel, equipes...) dit sur la bande si les joueurs s'affrontent ; ses ecrans et l'ecran de chaque place (Title
/// Fight : deux) font la grille que le cadre 16:9 du direct alterne.
/// </summary>
public sealed record MultiplayerPartieDeLHote(string Room, string Game, string Name, string System,
    IReadOnlyList<MultiplayerPlaceDuDirect> Players, string? Family = null, int Screens = 1, IReadOnlyList<int>? SeatScreens = null,
    int? SpectatorColumns = null, int? SpectatorRows = null);

/// <summary>Une place de la partie : son joueur, sa lettre et sa cote sur ce jeu (null hors classement).</summary>
public sealed record MultiplayerPlaceDuDirect(int Seat, string Pseudo, string? Letter, double? Rating);

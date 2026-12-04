using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Models;

namespace RetroBat.Api.Replay.Video;

/// <summary>
/// LE DIRECT PARTAGE (CDC video V2.1, §5.2 ; decisions du 15 octobre 2026). Une seule borne a l'antenne a la fois,
/// choisie par le site : la borne qui joue une partie NelfePlay se porte candidate et redemande toutes les 10 secondes.
/// <list type="bullet">
/// <item>A l'antenne, elle envoie la partie que RetroArch enregistre deja, par l'exe du direct, a 3 Mbit/s, avec la
/// bande sous le jeu (joueur, jeu, systeme, mode, record a battre) ; d'office (decision du user : debit reduit).</item>
/// <item>A la fin de la partie, l'exe joue sa fin de passage (clip de transition verifie par son empreinte, carte
/// « UP NEXT » avec la borne suivante que le site a elue) et s'arrete quand le site le dit : la suivante est alors a
/// l'antenne, le flux ne coupe jamais sur les lecteurs du site.</item>
/// <item>Une alert de record sur cette borne termine son passage : elle ne peut pas alimenter deux directs.</item>
/// </list>
/// L'adresse d'entree ne se journalise jamais. Un essai (route locale <c>shared-test</c>, jusqu'au redemarrage) passe
/// en directs d'essai non repertories.
/// </summary>
public sealed class DirectPartageService : IHostedService
{
    private readonly IEventBus _bus;
    private readonly ApiContext _contexte;
    private readonly LeaderboardClient _classement;
    private readonly NelfePlayAgentService _agent;
    private readonly RetroBat.Providers.RetroArchWrapper.RetroArchWrapperProvider _wrapper;
    private readonly NelfePlayScoringCollectionSyncService? _collection;
    private readonly PartieNelfePlayService? _partie;
    private readonly ReplayCaptureService _capture;
    private readonly ReplayVideoPublisher _site;
    private readonly ILogger<DirectPartageService> _journal;
    private readonly bool _actif;
    private volatile bool _essai;
    private IDisposable? _abonnement;
    private readonly NelfePlayScoringReporter? _rapporteur;
    private readonly RetroBat.Api.Speedrun.SpeedrunSessionService? _epreuves;
    private readonly RetroBat.Api.Speedrun.ClassementsDesDefis? _tableaux;
    // Les cartes d'une rencontre (lot M4, 08/11) : l'ecran de lancement avant le jeu, l'ecran de fin apres.
    private readonly RetroBat.Api.Multiplayer.MultiplayerCartesDuFilm? _cartes;
    // LE DECK DANS LE DIRECT (H-D28) : le lancement en cours dit si ce CHALLENGE diffuse montre le Deck du joueur.
    private readonly RetroBat.Api.Deck.DeckLaunchService? _deck;

    /// <summary>La partie en cours, et ce que son passage en sait.</summary>
    private sealed class Partie
    {
        public volatile bool Finie;
        public volatile bool Alert;
        // La partie certifiee s'est fermee (un continue, l'arrivee d'un joueur) : elle cede l'antenne a qui la demande.
        public volatile bool NonCertifiable;
        /// <summary>L'emission a patine : la borne a rendu l'antenne pour ce passage (14/11).</summary>
        public string? RaisonDeCeder;
        public long MeilleurScore;
        // Le record a battre (rang 1 du classement du mode joue), quand plus haut est mieux : rien sinon, ni quand le mode
        // d'un jeu a modes n'est pas connu.
        public long? Record;
        // LE MODE JOUE (2026-10-18) : le classement dont la bande montre le record, et ce texte. Null : mode inconnu.
        public string? RegleDuRecord;
        public string RecordTexte = "";
        // La bande sous le jeu, telle que le site l'a donnee au passage : relue pour la reecrire quand le mode change.
        public string? BandeJoueur, BandeJeu, BandeSysteme, BandeRegleParDefaut;
        // LA GREFFE (18 octobre 2026) : le classement du mode joue (la carte de fin d'un record tombe sur la chaine), et la
        // bande « RECORD ALERT » pendant que la partie approche le record.
        public IReadOnlyList<LeaderboardClient.Ligne> Lignes = Array.Empty<LeaderboardClient.Ligne>();
        public volatile bool AlerteRecord;
        public bool CarteEcrite;
        // Une epreuve recale son debut sur le chargement de son etat de depart (voir AttendreLeDepartAsync).
        public DateTime Debut = DateTime.UtcNow;
        // LE RELAIS (2026-10-18) : la cle de la partie, pour que le site distingue deux parties de la borne (l'ancienne
        // finit sa fin de passage pendant que la nouvelle se presente pour reprendre le meme direct).
        public readonly string Cle = Guid.NewGuid().ToString("N");
        // LE DIRECT D'UNE PARTIE MULTIPLAYER (27/10) : la gameroom que cette borne heberge, ses joueurs sur la bande.
        public RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote? Multi;
        // LE VRAI DEPART DE LA RENCONTRE (multiplayer.match.started, lot M4 du 08/11) : dit au site (guests_in), qui garde le
        // direct d'une rencontre dont les invites n'arrivent pas et la fait passer devant une partie solo.
        public volatile bool InvitesArrives;
        // LE DIRECT D'UNE EPREUVE (demande du user, 02/11) : un speedrun ou un defi se classe au temps, sans score ; la bande
        // dit l'epreuve et son meilleur temps.
        public string? ModeImpose;
    }

    private Partie? _enCours;
    private readonly object _verrou = new();
    // L'exe qui envoie, et la partie a qui il appartient : elle seule ecrit la commande qu'il lit.
    private Partie? _aLAntenne;
    private Task<LanceurDuDirect.Rapport>? _exeCourant;
    private CancellationTokenSource? _secoursCourant;

    public DirectPartageService(IEventBus bus, ApiContext contexte, LeaderboardClient classement, NelfePlayAgentService agent,
        RetroBat.Providers.RetroArchWrapper.RetroArchWrapperProvider wrapper, ReplayCaptureService capture,
        ReplayVideoPublisher site, IConfiguration configuration, ILogger<DirectPartageService> journal,
        NelfePlayScoringCollectionSyncService? collection = null, PartieNelfePlayService? partie = null,
        NelfePlayScoringReporter? rapporteur = null, RetroBat.Api.Speedrun.SpeedrunSessionService? epreuves = null,
        RetroBat.Api.Speedrun.ClassementsDesDefis? tableaux = null, RetroBat.Api.Multiplayer.MultiplayerCartesDuFilm? cartes = null,
        RetroBat.Api.Deck.DeckLaunchService? deck = null)
    {
        _deck = deck;
        _cartes = cartes;
        _epreuves = epreuves;
        _tableaux = tableaux;
        _bus = bus;
        _contexte = contexte;
        _classement = classement;
        _agent = agent;
        _wrapper = wrapper;
        _capture = capture;
        _site = site;
        _journal = journal;
        _collection = collection;
        _partie = partie;
        _rapporteur = rapporteur;
        _actif = configuration.GetValue("Video:Shared:Enabled", true);
        _essai = configuration.GetValue("Video:Shared:Test", false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_actif)
        {
            _journal.LogInformation("Direct partage : desactive (Video:Shared:Enabled).");
            return Task.CompletedTask;
        }
        _abonnement = _bus.Subscribe<EventEnvelope>(SurEvenement);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _abonnement?.Dispose();
        lock (_verrou) if (_enCours is not null) _enCours.Finie = true;
        return Task.CompletedTask;
    }

    /// <summary>L'essai, jusqu'au prochain demarrage : passages d'essai, non repertories, entre bornes en essai.</summary>
    public void Essayer(bool actif)
    {
        _essai = actif;
        _journal.LogInformation("Direct partage : essai {Etat}.", actif ? "arme" : "desarme");
    }

    /// <summary>Les fichiers que l'API ecrit pour l'exe : la commande (fin, suivante, arret) et la bande sous le jeu.</summary>
    private static string Dossier => Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, "state", "nelfenet", "replay");
    internal static string CheminDeLaCommande => Path.Combine(Dossier, "partage-commande.json");
    internal static string CheminDuBandeau => Path.Combine(Dossier, "partage-bandeau.json");
    // Les cartes d'un direct MULTIPLAYER (lot M4) : l'ecran de lancement, lu par l'exe a son lancement, et l'ecran de fin, lu a
    // la fin du jeu (ecrit quand il parait).
    internal static string CheminDeLaCarteAvant => Path.Combine(Dossier, "partage-vs.png");
    internal static string CheminDeLaCarteApres => Path.Combine(Dossier, "partage-fin.png");

    /// <summary>
    /// Un clip livre par le Data Pack (resources/live) : seulement un nom de fichier, jamais un chemin, et seulement un
    /// MP4. Null sinon. Pur.
    /// </summary>
    /// <summary>
    /// L'annonce jouee avant le jeu au debut d'un passage, et son empreinte : « New Record » (live_clips.record) quand le
    /// site met un record a l'antenne ; sinon, pour une partie MULTIPLAYER (demande du user, 28/10), « MULTIPLAYER LIVE »
    /// (live_clips.multiplayer, Multiplayer_Live.mp4 du Data Pack). Rien sans fichier livre ni empreinte.
    /// </summary>
    internal static (string? Chemin, string? Empreinte) AnnonceDuPassage(JsonObject? clips, bool record, bool multiplayer, string racine)
    {
        (string?, string?) Clip(string cle)
        {
            var clip = clips?[cle] as JsonObject;
            var chemin = CheminDuClip(racine, (string?)clip?["file"]);
            var empreinte = (string?)clip?["sha256"];
            return chemin is not null && File.Exists(chemin) && !string.IsNullOrWhiteSpace(empreinte) ? (chemin, empreinte) : (null, null);
        }
        if (record && Clip("record") is { Item1: not null } nouveauRecord) return nouveauRecord;
        return multiplayer ? Clip("multiplayer") : (null, null);
    }

    internal static string? CheminDuClip(string racine, string? fichier)
    {
        if (string.IsNullOrWhiteSpace(fichier)) return null;
        var nom = Path.GetFileName(fichier.Trim());
        if (nom != fichier.Trim() || !nom.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) return null;
        return Path.Combine(racine, "resources", "live", nom);
    }

    /// <summary>
    /// Les options de l'exe pour un passage : debit, commande, clip de transition et son empreinte (sans empreinte, pas de
    /// clip), bande sous le jeu. Pur.
    /// </summary>
    internal static IReadOnlyList<string> OptionsDuPassage(int debitKbps, string commande, string? clip, string? empreinte, string bandeau,
        string? applaudissements = null, string? empreinteApplaudissements = null, string? relance = null, string? empreinteRelance = null,
        string? champion = null, string? empreinteChampion = null, string? empreinteAnnonce = null)
    {
        var o = new List<string> { "--debit", Math.Clamp(debitKbps, 500, 9000).ToString(CultureInfo.InvariantCulture), "--commande", commande,
            "--attente-max", "90", "--bandeau", bandeau };
        if (clip is not null && !string.IsNullOrWhiteSpace(empreinte)) o.AddRange(["--clip", clip, "--clip-sha256", empreinte.Trim()]);
        // Les applaudissements d'un record tombe pendant le passage (18 octobre 2026), joues avant la transition.
        if (applaudissements is not null && !string.IsNullOrWhiteSpace(empreinteApplaudissements))
            o.AddRange(["--applaudissements", applaudissements, "--applaudissements-sha256", empreinteApplaudissements.Trim()]);
        // « Try again », a la place de la transition quand le joueur relance une partie ratee (18 octobre 2026).
        if (relance is not null && !string.IsNullOrWhiteSpace(empreinteRelance))
            o.AddRange(["--relance", relance, "--relance-sha256", empreinteRelance.Trim()]);
        // La greffe : le nouveau champion d'un record tombe sur la chaine, et l'empreinte de « New Record » (le chemin de
        // l'annonce part a part, par LanceurDuDirect).
        if (champion is not null && !string.IsNullOrWhiteSpace(empreinteChampion))
            o.AddRange(["--champion", champion, "--champion-sha256", empreinteChampion.Trim()]);
        if (!string.IsNullOrWhiteSpace(empreinteAnnonce)) o.AddRange(["--annonce-sha256", empreinteAnnonce.Trim()]);
        return o;
    }

    /// <summary>Une partie plus courte que ca, sans autre joueur annonce, est une partie ratee que le joueur relance.</summary>
    internal static readonly TimeSpan DureeDUneRelance = TimeSpan.FromMinutes(2);

    /// <summary>
    /// LE JOUEUR RELANCE (demande du user, 18 octobre 2026) : AshTaste92 relancait Bomb Jack toutes les 30 a 60 s apres un
    /// depart rate, et chaque fin de partie rejouait la transition de la chaine, en boucle. Une partie courte, ou suivie
    /// d'une nouvelle partie deja lancee sur la borne, finit sur « try again », sauf si un autre joueur est annonce ou qu'un
    /// direct de record prend le relais. Pur.
    /// </summary>
    internal static bool EstUneRelance(TimeSpan duree, string? joueurAnnonce, string? joueur, bool nouvellePartieLancee, bool alert)
    {
        if (alert) return false;
        var autreJoueur = !string.IsNullOrWhiteSpace(joueurAnnonce)
            && !string.Equals(joueurAnnonce.Trim(), (joueur ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        return !autreJoueur && (nouvellePartieLancee || duree < DureeDUneRelance);
    }

    /// <summary>
    /// Le record est-il tombe pendant le passage ? Seulement une partie restee certifiable, sans direct de record pour le
    /// prendre (l'alert joue ses propres applaudissements), qui a depasse un record connu. Pur.
    /// </summary>
    internal static bool RecordBattu(long meilleurScore, long? record, bool nonCertifiable, bool alert)
        => !nonCertifiable && !alert && record is long r && r > 0 && meilleurScore > r;

    /// <summary>La regle d'un direct MULTIPLAYER : la bande dit « MULTIPLAYER », le site la reconnait.</summary>
    internal const string RegleMultiplayer = "multiplayer";

    /// <summary>
    /// Le jeu d'un direct MULTIPLAYER pour le site : « mp. » puis l'identifiant du catalogue (arcade/sf2ce donne
    /// mp.arcade.sf2ce), jamais confondu avec un classement de score. Pur.
    /// </summary>
    internal static string RomGroupMultiplayer(string jeu)
        => "mp." + jeu.Trim().ToLowerInvariant().Replace('/', '.');

    /// <summary>
    /// QUI CONTRE QUI, sur la bande d'une partie MULTIPLAYER (demande du user, 28/10) : « Falken (1500) vs Nelfe80 (1500) »,
    /// la cote de chacun entre parentheses quand le jeu est classe. Une coop reunit ses joueurs (« A & B »), un jeu en
    /// equipes oppose les places impaires aux paires (« A & C vs B & D »), les autres jeux opposent chaque joueur. Pur.
    /// </summary>
    internal static string TexteDeLaBande(IEnumerable<RetroBat.Api.Multiplayer.MultiplayerPlaceDuDirect> places, string? famille)
    {
        static string Joueur(RetroBat.Api.Multiplayer.MultiplayerPlaceDuDirect j) => NomSurLaBande(j);
        var assis = places.Where(j => !string.IsNullOrWhiteSpace(j.Pseudo)).OrderBy(j => j.Seat).ToList();
        return famille?.Trim().ToLowerInvariant() switch
        {
            "coop" => string.Join(" & ", assis.Select(Joueur)),
            "equipes" when assis.Count > 2 => string.Join(" & ", assis.Where(j => j.Seat % 2 == 1).Select(Joueur)) + " vs "
                + string.Join(" & ", assis.Where(j => j.Seat % 2 == 0).Select(Joueur)),
            _ => string.Join(" vs ", assis.Select(Joueur)),
        };
    }

    /// <summary>Le record a battre, sur la bande : « RECORD 523 400 · player ». Vide sans record. Pur.</summary>
    internal static string TexteDuRecord(long? valeur, string? joueur)
        => valeur is long v && v > 0
            ? "RECORD " + v.ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ') + (string.IsNullOrWhiteSpace(joueur) ? "" : " · " + joueur.Trim())
            : "";

    private void SurEvenement(EventEnvelope e)
    {
        try
        {
            switch (e.Type)
            {
                case "ui.game.started":
                    var partie = new Partie();
                    lock (_verrou)
                    {
                        if (_enCours is not null) _enCours.Finie = true;
                        _enCours = partie;
                    }
                    _ = Task.Run(() => DeroulerAsync(partie));
                    break;
                case RetroBat.Api.Multiplayer.MultiplayerLaunchService.EvenementPartieDeLHote:
                    if (PartieMultiplayer(e.Payload) is not { } mp) return;
                    var duel = new Partie { Multi = mp };
                    lock (_verrou)
                    {
                        // La partie que ui.game.started venait d'ouvrir est celle-ci : elle laisse la place.
                        if (_enCours is not null) _enCours.Finie = true;
                        _enCours = duel;
                    }
                    _ = Task.Run(() => DeroulerLaPartieMultiplayerAsync(duel, mp));
                    break;
                case "score.live.changed":
                    if (Nombre(e.Payload, "Score") is not { } score || (Nombre(e.Payload, "Player") ?? 1) != 1) return;
                    lock (_verrou) if (_enCours is { } p) p.MeilleurScore = Math.Max(p.MeilleurScore, score);
                    break;
                case RetroBat.Api.Multiplayer.MultiplayerLaunchService.EvenementRencontreCommencee:
                    var salleCommencee = Chaine(e.Payload, "Room");
                    lock (_verrou)
                        if (_enCours is { Multi: { } rencontre } enCours
                            && string.Equals(rencontre.Room, salleCommencee, StringComparison.OrdinalIgnoreCase))
                            enCours.InvitesArrives = true;
                    break;
                case "video.live.record.started":
                    // L'alert de cette borne prend le relais : son passage partage se termine.
                    lock (_verrou) if (_enCours is { } a) a.Alert = true;
                    break;
                case "ui.game.ended":
                    lock (_verrou) if (_enCours is { } f) f.Finie = true;
                    break;
                case "scoring.run.ended":
                    // L'ANTENNE AUX PARTIES QUI COMPTENT (demande user, 2026-10-16) : un joueur qui remet des credits
                    // n'est plus certifiable, et la regie le fait sortir des qu'une autre borne attend.
                    lock (_verrou) if (_enCours is { } c) c.NonCertifiable = true;
                    break;
            }
        }
        catch (Exception ex)
        {
            _journal.LogDebug(ex, "Direct partage : evenement {Type} ignore.", e.Type);
        }
    }

    /// <summary>Une partie : candidature, passage a l'antenne s'il vient, fin de passage, arret.</summary>
    private async Task DeroulerAsync(Partie p)
    {
        try
        {
            // La partie NelfePlay se decide au lancement, en quelques secondes.
            for (var i = 0; i < 30 && _partie?.EstNelfePlay != true && !p.Finie; i++) await Task.Delay(500).ConfigureAwait(false);
            if (_partie?.EstNelfePlay != true || p.Finie) return;
            // LA PARTIE D'UN AUTRE (2026-10-16) : une borne spectatrice d'un netplay s'etait portee candidate sous son
            // propre nom, avec la partie de l'hote. Ni spectatrice ni invitee ne se presentent.
            if (!RetroBat.Api.Netplay.NetplayGuestService.PartieALaBorne)
            {
                _journal.LogInformation("Direct partage : partie de l'hote (netplay), la borne ne se porte pas candidate.");
                return;
            }
            // PAS DE CANDIDATURE SANS L'EXE DU DIRECT (2026-10-16) : elue, la borne recevait l'adresse d'envoi,
            // constatait l'absence de l'exe et se taisait ; la diffusion YouTube restait « planifiee », sans image,
            // jusqu'a l'entretien du site. L'exe arrive par outils.json.
            if (LanceurDuDirect.Chemin(AppContext.BaseDirectory) is null)
            {
                _journal.LogInformation("Direct partage : l'exe du direct manque, la borne ne se porte pas candidate.");
                return;
            }
            // PAS DE CANDIDATURE SANS FILM POSSIBLE (14/11) : capture coupee ici ; le refus d'une partie par le controle
            // d'avant le film arrete l'attente du film plus loin.
            if (!PeutFilmer()) return;
            if (_contexte.Ui.Running is not { } jeu) return;
            var brut = Path.GetFileNameWithoutExtension(jeu.GamePath.Length > 0 ? jeu.GamePath : jeu.GameName);
            if (brut.Length == 0 || jeu.SystemId.Length == 0) return;
            var def = _wrapper.ResolveDefinitionFor(brut, jeu.SystemId);
            if (!(def.AliasMatched || def.DefinitionExists) || string.IsNullOrWhiteSpace(def.Rom)) return;
            var romGroup = def.Rom.Trim().ToLowerInvariant();
            if (_epreuves?.EpreuveEnCours is { } epreuve)
            {
                // L'ENTRAINEMENT (14/11) ne passe pas a l'antenne : rien n'y est classe, aucun film d'epreuve n'en sort
                if (epreuve.EstUnEntrainement)
                {
                    _journal.LogInformation("Direct partage : entrainement {Defi}, la borne ne se porte pas candidate.", epreuve.ChallengeId);
                    return;
                }

                // L'ANTENNE EN 3 SECONDES (essai du user, 02/11 22:56) : elue 3 s apres le lancement par ES, la partie n'avait
                // ni film ni etat de depart (RetroArch demarrait encore) et le passage tombait aussitot (« aucun film ne
                // tourne »). Une epreuve ne se presente qu'une fois le film lance et son etat de depart charge, et ses 3
                // secondes comptent de la.
                if (!await AttendreLeDepartAsync(p, epreuve).ConfigureAwait(false)) return;
                // L'EPREUVE (02/11) : son classement (ch-...), sa bande, son meilleur temps ; jamais le score du jeu.
                p.ModeImpose = LibelleDeLEpreuve(epreuve.Kind, epreuve.Titre("en"));
                p.RegleDuRecord = epreuve.Ruleset;
                p.RecordTexte = await RecordDeLEpreuveAsync(epreuve).ConfigureAwait(false);
                _journal.LogInformation("Direct partage : epreuve {Defi}, la borne se porte candidate.", epreuve.ChallengeId);
                await PasserAsync(p, romGroup, epreuve.Ruleset, (def.SystemId ?? "").Trim().ToLowerInvariant(), aModes: false)
                    .ConfigureAwait(false);
                return;
            }
            // LE FILM D'ABORD, EN WORLD SCORING AUSSI (14/11) : la borne du user se presentait des le lancement ; elue, « aucun
            // film ne tourne : pas de passage », la place a l'antenne etait perdue. Comme une epreuve (02/11), la partie ne se
            // presente qu'une fois son film lance ; elle ne se presente pas du tout si le controle d'avant le film la refuse.
            if (!await AttendreLeFilmAsync(p, sansLimite: true).ConfigureAwait(false))
            {
                if (!p.Finie) _journal.LogInformation("Direct partage : {Jeu} sans film, pas de candidature.", romGroup);
                return;
            }
            var regles = _collection?.ReglesOuvertes(romGroup) ?? Array.Empty<string>();
            var regle = LeaderboardClient.ReglePrincipale(regles);
            if (regle.Length == 0) regle = "1cc";
            // UN JEU A MODES (2026-10-18) : le record de la bande et des applaudissements est celui du mode joue, que le
            // rapporteur lit pendant la partie. Le 18 octobre, la bande d'AshTaste92 montrait le record du 1CC normal de
            // Bubble Bobble (1 013 700) quel que soit son mode (ORIGINAL : 1 333 090). Mode inconnu : ni record ni bravo.
            var aModes = !DirectDuRecordService.SansModes(regles);
            await MettreAJourLeRecordAsync(p, romGroup, aModes ? _rapporteur?.RegleDuModeEnCours(romGroup) : regle).ConfigureAwait(false);
            // Le systeme du classement : le dossier de la definition (arcade, megadrive, mastersystem...), jamais celui d'ES
            // (fbneo, mame). Le site le devinait depuis le 17 octobre 2026 ; le titre du direct disait « (Arcade) » pour un
            // jeu Master System quand il manquait.
            var systeme = (def.SystemId ?? "").Trim().ToLowerInvariant();
            await PasserAsync(p, romGroup, regle, systeme, aModes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _journal.LogInformation("Direct partage : passage interrompu ({Type} : {Message}).", ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>
    /// UNE PARTIE MULTIPLAYER (demande du user, 27/10) : la borne qui heberge la gameroom voit toute la partie, la filme
    /// (ReplayCaptureService) et se porte candidate. Le site verifie qu'elle heberge bien cette gameroom en cours ; la
    /// bande montre les joueurs de chaque cote, sans record a battre.
    /// </summary>
    private async Task DeroulerLaPartieMultiplayerAsync(Partie p, RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote mp)
    {
        try
        {
            if (LanceurDuDirect.Chemin(AppContext.BaseDirectory) is null)
            {
                _journal.LogInformation("Direct partage : l'exe du direct manque, la borne ne se porte pas candidate.");
                return;
            }
            // PAS DE CANDIDATURE SANS FILM POSSIBLE (14/11) : capture coupee ici ; le refus d'une partie par le controle
            // d'avant le film arrete l'attente du film plus loin.
            if (!PeutFilmer()) return;
            // Les joueurs a gauche ; a droite, nelfeplay.com (pas de record a battre).
            p.BandeJoueur = TexteDeLaBande(mp.Players, mp.Family);
            p.RecordTexte = "";
            // LE FILM D'ABORD (B.2, lot M4 du 08/11, comme une epreuve le 02/11) : le site elit une rencontre 3 s apres sa
            // candidature, pour que son test de connexion tourne pendant le depart pret ; elue sans film, elle perdait son passage
            // (« aucun film ne tourne »). Le spectateur cache (consoles reliees) enregistre tard. Le debut de la partie, pour le
            // site, est celui du film.
            if (!await AttendreLeFilmAsync(p).ConfigureAwait(false))
            {
                _journal.LogInformation("Direct partage : partie MULTIPLAYER {Jeu} sans film, pas de candidature.", mp.Game);
                return;
            }
            _journal.LogInformation("Direct partage : partie MULTIPLAYER {Jeu} ({Room}), la borne se porte candidate.", mp.Game, mp.Room);
            await PasserAsync(p, RomGroupMultiplayer(mp.Game), RegleMultiplayer, mp.System.Trim().ToLowerInvariant(), aModes: false)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _journal.LogInformation("Direct partage : passage MULTIPLAYER interrompu ({Type} : {Message}).", ex.GetType().Name, ex.Message);
        }
    }

    /// <summary>La partie MULTIPLAYER annoncee par le lancement (l'objet lui-meme sur le bus, ou sa forme JSON).</summary>
    internal static RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote? PartieMultiplayer(object? payload)
    {
        try
        {
            var mp = payload as RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote
                ?? (payload is JsonElement j ? j.Deserialize<RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote>() : null);
            return mp is { Room.Length: > 0, Game.Length: > 0 } ? mp : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Le record du classement <paramref name="regle"/>, pour la bande et les applaudissements. Rien sans classement ni
    /// quand le mode joue est inconnu (null) : la bande dit alors nelfeplay.com.
    /// </summary>
    private async Task MettreAJourLeRecordAsync(Partie p, string romGroup, string? regle)
    {
        p.RegleDuRecord = regle;
        p.Record = null;
        p.RecordTexte = "";
        p.Lignes = Array.Empty<LeaderboardClient.Ligne>();
        if (regle is null) return;
        try
        {
            var classement = await _classement.MondeAsync(romGroup, _agent.Status.Pseudo ?? "", CancellationToken.None, regle)
                .ConfigureAwait(false);
            p.Lignes = classement.Lignes;
            if (classement.Lignes.OrderBy(l => l.Rang).FirstOrDefault() is { } tete)
            {
                p.RecordTexte = TexteDuRecord(tete.Valeur, tete.Joueur);
                // Un contre-la-montre ne se compare pas au score : pas d'applaudissements a sa fin.
                if (!tete.PlusBasEstMieux) p.Record = tete.Valeur;
            }
        }
        catch (Exception)
        {
            // Sans classement, la bande dit nelfeplay.com.
        }
    }

    /// <summary>
    /// LA CADENCE DU PARTAGE (lot 4 bis C-5, 14/11 : 4 031 appels par jour) : celle que le site donne (<c>poll_after</c>,
    /// bornee de 3 a 60 s) ; sans elle, 30 s au lieu de 10 ; le site muet <paramref name="sansReponse"/> fois d'affilee,
    /// l'attente double jusqu'a 60 s. Pur.
    /// </summary>
    internal static TimeSpan AttenteDuPartage(int? pollAfter, int sansReponse)
    {
        if (pollAfter is { } s) return TimeSpan.FromSeconds(Math.Clamp(s, 3, 60));
        var secondes = sansReponse <= 1 ? 30 : 60;
        return TimeSpan.FromSeconds(secondes);
    }

    /// <summary>Le <c>poll_after</c> d'une reponse du site, entier ou decimal ; null s'il manque ou ne se lit pas. Pur.</summary>
    internal static int? PollAfter(JsonObject? reponse)
    {
        if (reponse?["poll_after"] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var entier)) return entier;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)Math.Round(d) : null;
    }

    /// <summary>Faux, avec sa raison au journal, quand la borne ne filmera pas la partie : sans film, pas de passage.</summary>
    private bool PeutFilmer()
    {
        if (_capture.PourquoiPasDeFilm() is not { } raison) return true;
        _journal.LogInformation("Direct partage : {Raison}, la borne ne se porte pas candidate.", raison);
        return false;
    }

    /// <summary>Le plus long qu'on attende le film et l'etat de depart d'une epreuve : un lancement de RetroArch, avec marge.</summary>
    internal static readonly TimeSpan AttenteDuDepart = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Attend le film d'une rencontre (AttenteDuDepart au plus) ; le debut de la partie se recale sur lui. Faux si la partie
    /// finit avant, ou sans film.
    /// </summary>
    private async Task<bool> AttendreLeFilmAsync(Partie p, bool sansLimite = false)
    {
        var limite = DateTime.UtcNow + AttenteDuDepart;
        while (!p.Finie && (sansLimite || DateTime.UtcNow < limite))
        {
            if (_capture.FilmEnCours() is not null)
            {
                p.Debut = DateTime.UtcNow;
                return true;
            }
            if (PartieSansFilm()) return false;
            await Task.Delay(500).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>La capture a refuse de filmer cette partie (controle d'avant le film) : inutile d'attendre son film.</summary>
    private bool PartieSansFilm()
    {
        if (_capture.PourquoiPasDeFilm() is not { } raison) return false;
        _journal.LogInformation("Direct partage : pas de film pour cette partie ({Raison}), pas de candidature.", raison);
        return true;
    }

    /// <summary>
    /// Attend que l'epreuve puisse passer a l'antenne : le film tourne et, si elle part d'un etat, cet etat est charge. Le
    /// debut de la partie se recale alors sur cet instant. Faux si la partie finit avant, ou au-dela d'AttenteDuDepart.
    /// </summary>
    private async Task<bool> AttendreLeDepartAsync(Partie p, RetroBat.Api.Speedrun.Reglement epreuve)
    {
        var limite = DateTime.UtcNow + AttenteDuDepart;
        while (!p.Finie && DateTime.UtcNow < limite)
        {
            if (PretPourLAntenne(_capture.FilmEnCours() is not null, epreuve.Etat is not null, _epreuves?.EtatChargeUtc))
            {
                p.Debut = DateTime.UtcNow;
                return true;
            }
            if (PartieSansFilm()) return false;
            await Task.Delay(500).ConfigureAwait(false);
        }
        _journal.LogInformation("Direct partage : epreuve {Defi} sans film ou sans etat de depart, pas de candidature.", epreuve.ChallengeId);
        return false;
    }

    /// <summary>Une epreuve peut-elle se presenter : un film tourne, et son etat de depart est charge quand elle en a un. Pur.</summary>
    internal static bool PretPourLAntenne(bool filmEnCours, bool partDUnEtat, DateTime? etatCharge)
        => filmEnCours && (!partDUnEtat || etatCharge is not null);

    /// <summary>
    /// L'epreuve sur la bande : « SPEEDRUN MARBLE ZONE · ACT 1 », « CHALLENGE MY ### AND MY KNIFE ». Le titre se coupe a
    /// 40 caracteres : la bande tient sur une ligne. Pur.
    /// </summary>
    internal static string LibelleDeLEpreuve(string kind, string titre)
    {
        var famille = kind.StartsWith("speedrun", StringComparison.OrdinalIgnoreCase) ? "SPEEDRUN" : "CHALLENGE";
        var t = (titre ?? "").Trim().ToUpperInvariant();
        if (t.Length > 40) t = t[..39].TrimEnd() + "…";
        return t.Length == 0 ? famille : famille + " " + t;
    }

    /// <summary>« RECORD 0:34.84 · Nelfe80 » : le premier temps du classement de l'epreuve ; rien sans temps publie.</summary>
    private async Task<string> RecordDeLEpreuveAsync(RetroBat.Api.Speedrun.Reglement epreuve)
    {
        if (_tableaux is null) return "";
        try
        {
            var tableaux = await _tableaux.ChargerAsync(new[] { epreuve.Ruleset }, CancellationToken.None).ConfigureAwait(false);
            return tableaux.TryGetValue(epreuve.Ruleset, out var c) && c.Lignes.OrderBy(l => l.Rang).FirstOrDefault() is { } tete
                ? TexteDuTempsRecord(RetroBat.Api.Speedrun.Chronometrage.Afficher(tete.Valeur, epreuve.Cadence), tete.Joueur)
                : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>« RECORD 0:34.84 · Nelfe80 ». Pur.</summary>
    internal static string TexteDuTempsRecord(string temps, string? joueur)
        => "RECORD " + temps + (string.IsNullOrWhiteSpace(joueur) ? "" : " · " + joueur.Trim());

    /// <summary>Le mode sur la bande : « 1CC POWER-UP » pour le classement 1cc-power-up. Pur.</summary>
    internal static string LibelleDuMode(string regle)
    {
        // Seul le premier tiret separe la categorie du mode : « power-up » garde le sien.
        var libelle = regle.Trim().ToUpperInvariant();
        var i = libelle.IndexOf('-');
        return i > 0 ? libelle[..i] + " " + libelle[(i + 1)..] : libelle;
    }

    private async Task PasserAsync(Partie p, string romGroup, string regleParDefaut, string systeme, bool aModes)
    {
        Task<LanceurDuDirect.Rapport>? exe = null;
        CancellationTokenSource? secours = null;
        var finAnnoncee = false;
        var essai = _essai;
        // B.4 (lot M4) : l'exe de cette borne lit-il le film jusqu'au bout a la fin d'une partie (0.7.2) ? Le site ne tient
        // alors la fin de passage 40 s que pour lui ; un exe plus ancien garde ses 14 a 20 s.
        var exeFinitLeFilm = LanceurDuDirect.SaitLesCartes(LanceurDuDirect.Chemin(AppContext.BaseDirectory));
        var sansReponse = 0;
        // Les coupures de cette partie (emission qui patine) : chacune la fait se representer apres sa cloture (04/12).
        var coupures = 0;
        // LA CONNEXION SUR L'INSTANT (14/11) : sans reseau, ou le site trop lent a joindre, cette partie ne se presente pas ;
        // la suivante se verifie a nouveau.
        if (!essai && await ControleAvantFilm.VerifierLaConnexionAsync(NelfePlayAgentService.BaseUrl, CancellationToken.None)
                .ConfigureAwait(false) is { } connexion)
        {
            _journal.LogInformation("Direct partage : pas de candidature pour cette partie : {Raison}.", connexion);
            return;
        }
        try
        {
            while (true)
            {
                // Le code d'un mode se tape a l'ecran titre : le mode joue se relit a chaque tour, la bande suit.
                if (aModes && !p.Finie && _rapporteur?.RegleDuModeEnCours(romGroup) is var duMode && duMode != p.RegleDuRecord)
                {
                    await MettreAJourLeRecordAsync(p, romGroup, duMode).ConfigureAwait(false);
                    _journal.LogInformation("Direct partage : {Jeu}, mode joue {Regle}, record a battre {Record}.", romGroup,
                        duMode ?? "inconnu", p.Record?.ToString(CultureInfo.InvariantCulture) ?? "aucun");
                    EcrireLaBande(p);
                }
                var regle = p.RegleDuRecord ?? regleParDefaut;
                // Un role de netplay repris tard (jeu demarre hors ES) retire aussi la candidature.
                var finie = p.Finie || p.Alert || !RetroBat.Api.Netplay.NetplayGuestService.PartieALaBorne;
                // La coupure vue AU MOMENT de la demande : c'est celle que cette demande annonce au site.
                var coupeeALaDemande = p.RaisonDeCeder;
                var demande = new JsonObject
                {
                    // Une epreuve se classe au temps : son score ne se compare a rien.
                    ["rom_group"] = romGroup, ["ruleset"] = regle, ["system_id"] = systeme,
                    ["score"] = p.ModeImpose is null ? Interlocked.Read(ref p.MeilleurScore) : null,
                    ["state"] = finie || coupeeALaDemande is not null ? "ended" : "playing", ["elapsed_s"] = (int)(DateTime.UtcNow - p.Debut).TotalSeconds, ["test"] = essai,
                    // Sans envoi en cours, le site redonne l'adresse d'entree d'un passage ouvert : sa premiere reponse a pu
                    // se perdre.
                    ["sending"] = exe is not null,
                    ["certifiable"] = !p.NonCertifiable,
                    ["game_key"] = p.Cle,
                    // Le film de la partie tourne : elle peut reprendre tout de suite le direct de la precedente.
                    ["film"] = _capture.FilmEnCours() is not null,
                    ["finishes_film"] = exeFinitLeFilm,
                };
                // L'emission a patine : le site peut clore le passage sans fin de passage (aucune image n'en partirait).
                if (coupeeALaDemande is { } cede) demande["yield_reason"] = "emission : " + cede;
                // Apres une coupure la partie se represente (candidate d'un nouveau passage) ; le site n'elit que sans direct en
                // cours et apres un bon test de connexion.
                RepriseApresCoupure.AjouterAuxChamps(demande, coupures, enAttenteDAntenne: exe is null);

                // Le site verifie que cette borne heberge la gameroom, et que la partie s'y joue encore. Le vrai depart (B.2) :
                // un site plus ancien ignore le champ ; un site recent elit une rencontre qui le dit 3 s apres sa candidature.
                if (p.Multi is { } mp)
                {
                    demande["multiplayer_room"] = mp.Room;
                    demande["guests_in"] = p.InvitesArrives;
                }
                var r = await _site.SonderLePartageAsync(demande, CancellationToken.None).ConfigureAwait(false);
                var role = (string?)r?["role"];
                sansReponse = r is null ? sansReponse + 1 : 0;
                var attente = RepriseApresCoupure.Attente(r, sansReponse);
                // LA CLOTURE D'UNE COUPURE : le site a recu la fin du passage (yield_reason) ; l'exe est arrete, la partie reste
                // en cours et se represente sans delai (le site juge, et repond d'attendre si la connexion n'est pas bonne).
                if (RepriseApresCoupure.Apres(finie, coupeeALaDemande is not null, r is not null) == RepriseApresCoupure.Suite.SeRepresenter)
                {
                    await ArreterLExeCoupeAsync(exe, secours, romGroup).ConfigureAwait(false);
                    exe = null;
                    secours = null;
                    lock (_verrou) { p.RaisonDeCeder = null; p.AlerteRecord = false; }
                    coupures++;
                    finAnnoncee = false;
                    _journal.LogInformation("Direct partage : {Jeu}, passage coupe ({Coupures} fois), la borne se represente pour la meme partie.", romGroup, coupures);
                    continue;
                }
                // LA GREFFE : la partie approche le record, la bande sous le jeu le dit (l'exe la relit toutes les 2 s).
                if (role == "on_air" && ((bool?)r!["record_alert"] == true) != p.AlerteRecord)
                {
                    p.AlerteRecord = (bool?)r["record_alert"] == true;
                    EcrireLaBande(p);
                }

                if (role == "on_air" && exe is null && !finie && (string?)r!["ingest"] is { Length: > 0 } adresse)
                {
                    exe = Lancer(p, r, adresse, regleParDefaut, out secours);
                    if (exe is null)
                    {
                        // ELUE SANS POUVOIR ENVOYER (2026-10-16) : la borne se taisait, et la sortante tenait son clip de fin
                        // en attendant une suivante qui ne venait pas. Le site l'apprend tout de suite (partie finie) et
                        // abandonne le passage.
                        p.Finie = true;
                        continue;
                    }
                    _journal.LogInformation("Direct partage : {Jeu} a l'antenne (passage {Passage}).", romGroup, (string?)r["passage_id"]);
                }
                else if (role == "outro")
                {
                    if (!finAnnoncee) _journal.LogInformation("Direct partage : fin du passage de {Jeu}.", romGroup);
                    finAnnoncee = true;
                    var suivante = r!["next"] as JsonObject;
                    bool nouvellePartie;
                    lock (_verrou) nouvellePartie = _enCours is not null && _enCours != p;
                    // Une rencontre courte n'est pas une partie ratee : jamais « try again » en MULTIPLAYER.
                    var relance = p.Multi is null
                        && EstUneRelance(DateTime.UtcNow - p.Debut, (string?)suivante?["player"], p.BandeJoueur, nouvellePartie, p.Alert);
                    var recordBattu = RecordBattu(Interlocked.Read(ref p.MeilleurScore), p.Record, p.NonCertifiable, p.Alert);
                    // Le classement mis a jour, que l'exe montre apres le nouveau champion : ecrit avant la commande qui
                    // ouvre la fin de passage.
                    if (recordBattu && !p.CarteEcrite)
                    {
                        p.CarteEcrite = true;
                        EcrireLaCarte(p, romGroup);
                    }
                    // LA FIN QUI NE COUPE PAS (B.4, lot M4 du 08/11 ; Bomberman du 29/10, 30 s de fin jamais parties) : la partie
                    // finie, l'exe 0.7.2 lit d'abord le film deja ecrit (30 s au plus). Jamais quand le passage cede l'antenne en
                    // pleine partie : le film grandirait encore. Reecrit a chaque relecture, le champ reste.
                    EcrireLaCommande(p, fin: true, arret: false, (string?)suivante?["player"], (string?)suivante?["game"],
                        recordBattu, relance, (bool?)suivante?["record"] == true, FinirLeFilm(p.Finie, p.Alert));
                }
                else if (exe is null && RepriseApresCoupure.AttenteApresTestRate(r, enReprise: coupures > 0) is { } apresTest)
                {
                    // LE TEST DE CONNEXION A ECHOUE (site de950f4, partie normale comme reprise) : aucun repos, la borne se represente apres le delai.
                    _journal.LogInformation("Direct partage : {Jeu}, test de reprise non concluant, nouvelle candidature dans {Secondes:F0} s.", romGroup, apresTest.TotalSeconds);
                    await Task.Delay(apresTest).ConfigureAwait(false);
                    continue;
                }
                else if (role == "stop" || (role == "none" && exe is not null))
                {
                    EcrireLaCommande(p, fin: true, arret: true, null, null);
                    _journal.LogInformation("Direct partage : {Jeu}, arret demande par le site.", romGroup);
                    return;
                }
                else if (role is "none" or "wait" && finie)
                {
                    // Dit pourquoi aucun direct (et donc aucun Deck dans le direct) n'a eu lieu (25/11) : une seule borne est a l'antenne a la fois.
                    if (!finAnnoncee && exe is null)
                        _journal.LogInformation("Direct partage : {Jeu} s'est presentee (reponse du site : {Role}) mais n'a jamais ete elue avant la fin de la partie : pas de direct pour cette partie, donc pas de Deck dans le direct.", romGroup, role);
                    return;
                }
                else if (r is null && finie && exe is null)
                {
                    return;
                }
                // L'exe est sorti seul (film perdu, connexion coupee) : le passage se termine aupres du site.
                if (exe is { IsCompleted: true } && !finie) p.Finie = true;
                await Task.Delay(attente).ConfigureAwait(false);
            }
        }
        finally
        {
            if (p.Multi is { } rencontre) _cartes?.OublierLeDirect(rencontre.Room);
            if (exe is not null)
            {
                // L'exe s'arrete sur l'ordre ecrit ; au-dela de deux minutes, on l'arrete.
                if (await Task.WhenAny(exe, Task.Delay(TimeSpan.FromMinutes(2))).ConfigureAwait(false) != exe) secours?.Cancel();
                try
                {
                    var rapport = await exe.ConfigureAwait(false);
                    _journal.LogInformation("Direct partage : passage fini ({Fin}, code {Code}, {Secondes:F0} s).", rapport.Fin, rapport.Code,
                        rapport.Duree.TotalSeconds);
                }
                catch (Exception ex)
                {
                    _journal.LogInformation("Direct partage : l'exe du passage a echoue ({Message}).", ex.Message);
                }
            }
            secours?.Dispose();
        }
    }

    /// <summary>Attend l'arret de l'exe d'un passage coupe (20 s au plus, puis on l'arrete) et libere son jeton.</summary>
    private async Task ArreterLExeCoupeAsync(Task<LanceurDuDirect.Rapport>? exe, CancellationTokenSource? secours, string romGroup)
    {
        if (exe is not null)
        {
            if (await Task.WhenAny(exe, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false) != exe)
            {
                try { secours?.Cancel(); } catch (ObjectDisposedException) { /* deja fini */ }
            }
            try
            {
                var rapport = await exe.ConfigureAwait(false);
                _journal.LogInformation("Direct partage : passage coupe fini ({Fin}, code {Code}, {Secondes:F0} s).", rapport.Fin, rapport.Code, rapport.Duree.TotalSeconds);
            }
            catch (Exception ex)
            {
                _journal.LogInformation("Direct partage : l'exe du passage coupe a echoue ({Message}).", ex.Message);
            }
        }
        secours?.Dispose();
    }

    /// <summary>
    /// Lance l'exe du passage sur le film en cours ; null s'il n'y a ni film ni exe. L'exe d'une partie precedente qui
    /// envoie encore (sa fin de passage, quand la nouvelle partie reprend le meme direct) s'arrete d'abord : une seule
    /// connexion par adresse d'entree, une seule commande.
    /// </summary>
    private Task<LanceurDuDirect.Rapport>? Lancer(Partie p, JsonObject r, string adresse, string regleParDefaut, out CancellationTokenSource? secours)
    {
        secours = null;
        var exe = LanceurDuDirect.Chemin(AppContext.BaseDirectory);
        if (_capture.FilmEnCours() is not { } film || exe is null)
        {
            _journal.LogInformation("Direct partage : a l'antenne, mais {Manque} : pas de passage.", exe is null ? "l'exe du direct manque" : "aucun film ne tourne");
            EcrireLaCommande(p, fin: true, arret: true, null, null);
            return null;
        }
        Task<LanceurDuDirect.Rapport>? precedent;
        CancellationTokenSource? secoursPrecedent;
        lock (_verrou)
        {
            precedent = _exeCourant is { IsCompleted: false } enCours && _aLAntenne != p ? enCours : null;
            secoursPrecedent = _secoursCourant;
            _aLAntenne = p;
        }
        var relais = (bool?)r["relay"] == true;
        var banniere = r["banner"] as JsonObject;
        // En MULTIPLAYER, la bande garde les joueurs de chaque cote (le site dit « A vs B », trop long a gauche).
        if (p.Multi is null) p.BandeJoueur = (string?)banniere?["player"] ?? _agent.Status.Pseudo;
        p.BandeJeu = (string?)banniere?["game"] ?? p.Multi?.Name;
        p.BandeSysteme = (string?)banniere?["system"];
        p.BandeRegleParDefaut = regleParDefaut;
        var transition = (r["clips"] as JsonObject)?["transition"] as JsonObject;
        var clip = CheminDuClip(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, (string?)transition?["file"]);
        if (clip is not null && !File.Exists(clip)) clip = null;
        var bravo = (r["clips"] as JsonObject)?["applause"] as JsonObject;
        var applaudissements = CheminDuClip(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, (string?)bravo?["file"]);
        if (applaudissements is not null && !File.Exists(applaudissements)) applaudissements = null;
        // LA GREFFE (18 octobre 2026) : une partie qui prend la chaine pour un record s'ouvre par « New Record » ; un record
        // tombe finit sur « New Champion » et le classement mis a jour. Une partie MULTIPLAYER s'ouvre par « MULTIPLAYER LIVE ».
        var (annonce, empreinteDeLAnnonce) = AnnonceDuPassage(r["clips"] as JsonObject, (bool?)r["record"] == true, p.Multi is not null,
            RetroBat.Domain.Paths.RetroBatPaths.PluginRoot);
        var clipChampion = (r["clips"] as JsonObject)?["champion"] as JsonObject;
        var champion = CheminDuClip(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, (string?)clipChampion?["file"]);
        if (champion is not null && !File.Exists(champion)) champion = null;
        var essai = (r["clips"] as JsonObject)?["relaunch"] as JsonObject;
        var relanceClip = CheminDuClip(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, (string?)essai?["file"]);
        if (relanceClip is not null && !File.Exists(relanceClip)) relanceClip = null;
        var options = OptionsDuPassage((int?)r["bitrate_kbps"] ?? 3000, CheminDeLaCommande, clip, (string?)transition?["sha256"], CheminDuBandeau,
            applaudissements, (string?)bravo?["sha256"], relanceClip, (string?)essai?["sha256"], champion, (string?)clipChampion?["sha256"],
            empreinteDeLAnnonce);
        secours = new CancellationTokenSource();
        var jeton = secours.Token;
        // LA SANTE DE L'EMISSION (14/11) : une emission qui patine durablement coupe sa transmission et rend l'antenne.
        var sante = new SanteDeLEmission();
        var horloge = System.Diagnostics.Stopwatch.StartNew();
        var coupure = secours;
        void SurLigne(string ligne)
        {
            if (sante.Observer(horloge.Elapsed.TotalSeconds, ligne) is { } raison) RendreLAntenne(p, raison, coupure);
        }
        var tache = Task.Run(async () =>
        {
            if (precedent is not null)
            {
                // LA FIN DE LA PARTIE PRECEDENTE (2026-10-18, Lorenzolamas sur Tetris TGM2) : sa nouvelle partie tournait deja
                // quand l'ancienne est passee en fin de passage, et le relais arrivait une seconde apres. L'ordre d'arret
                // ecrit aussitot remplacait la commande de fin que l'exe precedent n'avait pas encore lue (il la lit une fois
                // par seconde) : il s'arretait net, sans « try again ». La commande dit d'abord de finir sur « try again » (le
                // record fete d'abord, s'il est tombe) ; l'ordre d'arret ne vient qu'une fois qu'elle a ete lue, et l'attente
                // couvre la fete d'un record. Au-dela, son lanceur l'arrete.
                var recordFete = RecordFeteDansLaCommande(LireLaCommande());
                var (finir, arreter) = CommandesDuRelais(recordFete);
                Ecrire(CheminDeLaCommande, finir);
                await Task.Delay(LectureDeLaCommande).ConfigureAwait(false);
                Ecrire(CheminDeLaCommande, arreter);
                if (await Task.WhenAny(precedent, Task.Delay(PatienceDuRelais(recordFete))).ConfigureAwait(false) != precedent)
                {
                    try { secoursPrecedent?.Cancel(); } catch (ObjectDisposedException) { /* deja fini */ }
                    await Task.WhenAny(precedent, Task.Delay(TimeSpan.FromSeconds(12))).ConfigureAwait(false);
                }
                _journal.LogInformation("Direct partage : l'exe de la partie precedente s'est arrete, la nouvelle partie {Mode}.",
                    relais ? "reprend le meme direct" : "prend l'antenne");
            }
            EcrireLeBandeau(p, ModeDeLaBande(p, regleParDefaut));
            // La carte d'un passage precedent ne se montre jamais : elle s'ecrit au moment ou le record tombe.
            try { File.Delete(CheminDeLaCarte); } catch (Exception) { /* absente */ }
            var cartes = CartesDuDirect(p, exe);
            Ecrire(CheminDeLaCommande, CommandeJson(fin: false, arret: false, null, null, false, false));
            // LE DECK DU JOUEUR (H-D28) : un CHALLENGE diffuse en LIVE, Deck pose, le montre ; jamais une partie MULTIPLAYER
            // tenu jusqu'a la fin de l'exe : la fin de la partie n'arrete pas le Deck que ce direct montre encore (19/11)
            using var bailDuDeck = p.Multi is null ? _deck?.TenirPourLeDirect(exe) ?? RetroBat.Api.Deck.BailDuDirect.Aucun : RetroBat.Api.Deck.BailDuDirect.Aucun;
            var deckDuDirect = bailDuDeck.Options;
            if (deckDuDirect.Count > 0) _journal.LogInformation("Direct partage : le PlayerDeck du joueur est dans le direct.");
            return await LanceurDuDirect.DiffuserAsync(exe, film.Fichier, adresse, film.Rotation ?? 0, _journal, jeton,
                annonce: annonce, classement: CheminDeLaCarte,
                options: [.. options, .. cartes, .. deckDuDirect], delaiDeFin: TimeSpan.FromSeconds(10),
                forme: film.Forme, fond: film.Fond, crt: film.Crt, surLigne: SurLigne).ConfigureAwait(false);
        });
        lock (_verrou)
        {
            _exeCourant = tache;
            _secoursCourant = secours;
        }
        return tache;
    }

    /// <summary>
    /// L'emission patine durablement (<see cref="SanteDeLEmission"/>) : l'exe recoit l'ordre d'arret (son lanceur l'arrete
    /// 10 s plus tard s'il ne l'a pas lu), et la prochaine demande dit « ended » avec <c>yield_reason</c> : le site clot le passage
    /// et elit la suivante. La partie elle-meme reste en cours : elle se represente ensuite (04/12, decision du user), sur le
    /// film qui tourne toujours, en candidate d'un nouveau passage.
    /// </summary>
    private void RendreLAntenne(Partie p, string raison, CancellationTokenSource? coupure)
    {
        lock (_verrou)
        {
            if (p.RaisonDeCeder is not null) return;
            p.RaisonDeCeder = raison;
        }
        _journal.LogInformation("Direct partage : l'emission patine ({Raison}), la borne coupe sa transmission et rend l'antenne.", raison);
        EcrireLaCommande(p, fin: true, arret: true, null, null);
        // La partie n'est PAS finie (04/12) : seul ce passage se clot, la borne se represente ensuite (PasserAsync).
        try { coupure?.Cancel(); } catch (ObjectDisposedException) { /* deja fini */ }
    }

    /// <summary>
    /// LES CARTES D'UN DIRECT MULTIPLAYER (D-M4, lot M4 du 08/11, exe 0.7.2) : l'ecran de lancement avant le jeu, seulement si
    /// l'exe part avant le vrai depart (sinon il retarderait le direct de 3 s en pleine rencontre) ; l'ecran de fin apres le
    /// jeu, ecrit quand il parait (le jeu ferme). Celles d'un passage precedent s'effacent. Rien pour une partie solo, ni pour
    /// un exe plus ancien.
    /// </summary>
    private IReadOnlyList<string> CartesDuDirect(Partie p, string exe)
    {
        if (p.Multi is not { } mp || _cartes is null || !LanceurDuDirect.SaitLesCartes(exe)) return [];
        foreach (var ancienne in new[] { CheminDeLaCarteAvant, CheminDeLaCarteApres })
        {
            try { File.Delete(ancienne); } catch (Exception) { /* absente */ }
        }
        var avant = !p.InvitesArrives && _cartes.RendreLeLancementDuDirect(mp.Room, CheminDeLaCarteAvant);
        _cartes.AttendreLaFinPourLeDirect(mp.Room, CheminDeLaCarteApres);
        return OptionsDesCartes(avant, p.InvitesArrives);
    }

    /// <summary>
    /// Les options des cartes d'un direct MULTIPLAYER : l'ecran de lancement quand il est rendu et que les invites ne sont pas
    /// encore la, l'ecran de fin toujours (absent a la fin du jeu, l'exe finit sans lui). Pur.
    /// </summary>
    internal static IReadOnlyList<string> OptionsDesCartes(bool carteAvantRendue, bool invitesArrives)
        => LanceurDuDirect.Cartes(carteAvantRendue && !invitesArrives ? CheminDeLaCarteAvant : null,
            RetroBat.Api.Multiplayer.MultiplayerCartesDuFilm.DureeAvantS, CheminDeLaCarteApres,
            RetroBat.Api.Multiplayer.MultiplayerCartesDuFilm.DureeApresS).ToList();

    /// <summary>
    /// L'exe lit-il le film jusqu'au bout avant sa fin de passage (B.4) ? Seulement pour une partie finie, et pas quand un
    /// direct de record la prend (son passage cede l'antenne). Pur.
    /// </summary>
    internal static bool FinirLeFilm(bool finie, bool alert) => finie && !alert;

    /// <summary>L'exe relit la commande au plus une fois par seconde : la fin d'un relais tient un peu plus avant l'arret.</summary>
    internal static readonly TimeSpan LectureDeLaCommande = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// Les deux commandes d'un relais, pour l'exe de la partie precedente : finir sur « try again » (apres le nouveau
    /// champion, le classement et les applaudissements si le record est tombe), puis s'arreter (la carte « STAY TUNED »
    /// ne tient pas). Pur.
    /// </summary>
    internal static (string Finir, string Arreter) CommandesDuRelais(bool recordFete)
        => (CommandeJson(fin: true, arret: false, null, null, recordFete, relance: true),
            CommandeJson(fin: true, arret: true, null, null, recordFete, relance: true));

    /// <summary>
    /// Le temps laisse a l'exe precedent pour finir : « try again » et la fin de la carte, ou toute la fete d'un record
    /// (nouveau champion, classement de 8 s, applaudissements, puis « try again »). Pur.
    /// </summary>
    internal static TimeSpan PatienceDuRelais(bool recordFete) => TimeSpan.FromSeconds(recordFete ? 45 : 15);

    /// <summary>Le record tombe que dit une commande (celle de la partie precedente) ; faux si elle est illisible. Pur.</summary>
    internal static bool RecordFeteDansLaCommande(string? commande)
    {
        if (string.IsNullOrWhiteSpace(commande)) return false;
        try
        {
            return JsonNode.Parse(commande)?["recordBattu"] is JsonValue v && v.TryGetValue<bool>(out var battu) && battu;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string? LireLaCommande()
    {
        try { return File.ReadAllText(CheminDeLaCommande); }
        catch (Exception) { return null; }
    }

    /// <summary>La commande de l'exe ; seule la partie a qui l'exe appartient l'ecrit (une ancienne partie se tait).</summary>
    private void EcrireLaCommande(Partie p, bool fin, bool arret, string? joueur, string? jeu, bool recordBattu = false, bool relance = false,
        bool suivanteRecord = false, bool finirLeFilm = false)
    {
        lock (_verrou) if (_aLAntenne != p) return;
        Ecrire(CheminDeLaCommande, CommandeJson(fin, arret, joueur, jeu, recordBattu, relance, suivanteRecord, finirLeFilm));
    }

    internal static string CommandeJson(bool fin, bool arret, string? joueur, string? jeu, bool recordBattu, bool relance,
        bool suivanteRecord = false, bool finirLeFilm = false)
    {
        var commande = new JsonObject
        {
            ["fin"] = fin, ["arret"] = arret,
            // « record » : la partie suivante approche le record, la carte de fin dit RECORD ALERT (greffe).
            ["suivant"] = joueur is null && jeu is null ? null : new JsonObject { ["joueur"] = joueur, ["jeu"] = jeu, ["record"] = suivanteRecord },
            ["recordBattu"] = recordBattu,
            ["relance"] = relance,
        };
        // B.4 (exe 0.7.2) : la fin de passage d'une partie finie laisse partir le film deja ecrit ; un exe 0.7.1 ignore le champ.
        if (finirLeFilm) commande["finirLeFilm"] = true;
        return commande.ToJsonString();
    }

    /// <summary>La bande d'une partie a l'antenne, reecrite (l'exe la relit toutes les deux secondes) ; une autre se tait.</summary>
    private void EcrireLaBande(Partie p)
    {
        lock (_verrou) if (_aLAntenne != p || p.BandeRegleParDefaut is null) return;
        EcrireLeBandeau(p, ModeDeLaBande(p, p.BandeRegleParDefaut));
    }

    /// <summary>Le mode sur la bande : « RECORD ALERT » pendant que la partie approche le record, sinon son classement.</summary>
    private static string ModeDeLaBande(Partie p, string regleParDefaut)
        => p.ModeImpose ?? (p.AlerteRecord ? "RECORD ALERT" : LibelleDuMode(p.RegleDuRecord ?? regleParDefaut));

    /// <summary>La carte de fin d'un passage : le classement mis a jour quand le record est tombe sur la chaine.</summary>
    internal static string CheminDeLaCarte => Path.Combine(Dossier, "partage-classement.json");

    /// <summary>Ecrit la carte du classement mis a jour, au format que lit l'exe (CarteDuClassement).</summary>
    private void EcrireLaCarte(Partie p, string romGroup)
    {
        try
        {
            var joueur = string.IsNullOrWhiteSpace(p.BandeJoueur) ? _agent.Status.Pseudo ?? "player" : p.BandeJoueur!;
            var carte = new JsonObject
            {
                ["jeu"] = string.IsNullOrWhiteSpace(p.BandeJeu) ? romGroup : p.BandeJeu,
                ["regle"] = p.RegleDuRecord ?? p.BandeRegleParDefaut ?? "1cc",
                ["lignes"] = new JsonArray(DirectDuRecordService.ClassementMisAJour(p.Lignes, joueur, Interlocked.Read(ref p.MeilleurScore))
                    .Select(l => (JsonNode)new JsonObject { ["rang"] = l.Rang, ["joueur"] = l.Joueur, ["score"] = l.Score, ["nouveau"] = l.Nouveau })
                    .ToArray()),
            };
            Ecrire(CheminDeLaCarte, carte.ToJsonString());
            _journal.LogInformation("Direct partage : {Jeu}, record tombe, carte du classement ecrite.", romGroup);
        }
        catch (Exception ex)
        {
            _journal.LogDebug(ex, "Direct partage : carte du classement non ecrite.");
        }
    }

    private void EcrireLeBandeau(Partie p, string mode)
        => Ecrire(CheminDuBandeau, DonneesDeLaBande(p.BandeJoueur, p.BandeJeu, p.BandeSysteme, mode, p.RecordTexte,
            p.Multi is { } mp ? GrilleDuDirect(mp, _capture.FilmEnCours()?.DuSpectateur == true) : null).ToJsonString());

    /// <summary>
    /// Ce que lit l'exe : la bande, et la grille d'un jeu a plusieurs ecrans (colonnes, lignes, et le joueur de chaque case
    /// dans l'ordre des cases), que le cadre 16:9 alterne avec chaque ecran en plein cadre (exe 0.6.0). Pur.
    /// </summary>
    internal static JsonObject DonneesDeLaBande(string? joueur, string? jeu, string? systeme, string mode, string record,
        (int Colonnes, int Lignes, IReadOnlyList<(string Nom, int Place)> Cases)? grille)
    {
        var bande = new JsonObject
        {
            ["joueur"] = joueur, ["jeu"] = jeu, ["systeme"] = systeme, ["mode"] = mode, ["record"] = record.Length > 0 ? record : null,
        };
        if (grille is { } g)
        {
            bande["colonnes"] = g.Colonnes;
            bande["lignes"] = g.Lignes;
            bande["cases"] = new JsonArray(g.Cases.Select(c => (JsonNode)new JsonObject { ["nom"] = c.Nom, ["place"] = c.Place }).ToArray());
        }
        return bande;
    }

    /// <summary>
    /// LA GRILLE D'UN JEU A PLUSIEURS ECRANS (demande du user, 28/10) : Title Fight montre ses deux ecrans cote a cote dans
    /// l'image de l'hote. Une case par ecran, de gauche a droite, avec les joueurs de ses places (« A & B » quand un ecran
    /// en a plusieurs) et la couleur de la premiere. Rien pour un jeu a un ecran. Pur.
    /// </summary>
    internal static (int Colonnes, int Lignes, IReadOnlyList<(string Nom, int Place)> Cases)? GrilleDuDirect(
        RetroBat.Api.Multiplayer.MultiplayerPartieDeLHote mp, bool duSpectateur = false)
    {
        // LE FILM DU SPECTATEUR CACHE (consoles reliees, 28/10) : une case par console, dans l'ordre des places.
        if (duSpectateur && mp.SpectatorColumns is int colonnes && mp.SpectatorRows is int lignes)
        {
            var parPlace = mp.Players.Where(j => !string.IsNullOrWhiteSpace(j.Pseudo)).OrderBy(j => j.Seat)
                .Take(colonnes * lignes).Select(j => (NomSurLaBande(j), j.Seat)).ToList();
            return parPlace.Count > 1 ? (colonnes, lignes, parPlace) : null;
        }
        if (mp.Screens < 2) return null;
        int EcranDe(int place) => mp.SeatScreens is { } e && place >= 1 && place <= e.Count ? e[place - 1] : (place - 1) % mp.Screens + 1;
        var cases = new List<(string, int)>();
        for (var ecran = 1; ecran <= mp.Screens; ecran++)
        {
            var assis = mp.Players.Where(j => !string.IsNullOrWhiteSpace(j.Pseudo) && EcranDe(j.Seat) == ecran).OrderBy(j => j.Seat).ToList();
            cases.Add((string.Join(" & ", assis.Select(NomSurLaBande)), assis.Count > 0 ? assis[0].Seat : ecran));
        }
        return (mp.Screens, 1, cases);
    }

    /// <summary>Un joueur sur la bande : son pseudo, et sa cote entre parentheses quand le jeu est classe. Pur.</summary>
    private static string NomSurLaBande(RetroBat.Api.Multiplayer.MultiplayerPlaceDuDirect j)
        => j.Pseudo.Trim() + (j.Rating is double cote
            ? " (" + Math.Round(cote, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + ")"
            : "");

    /// <summary>Ecriture atomique : l'exe ne lit jamais un fichier a moitie ecrit.</summary>
    private void Ecrire(string chemin, string texte)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
            File.WriteAllText(chemin + ".tmp", texte);
            File.Move(chemin + ".tmp", chemin, overwrite: true);
        }
        catch (Exception ex)
        {
            _journal.LogDebug(ex, "Direct partage : {Fichier} non ecrit.", Path.GetFileName(chemin));
        }
    }

    private static string? Chaine(object? payload, string nom)
    {
        try
        {
            var el = payload is JsonElement j ? j : JsonSerializer.SerializeToElement(payload);
            return el.ValueKind == JsonValueKind.Object && el.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long? Nombre(object? payload, string nom)
    {

        try
        {
            var el = payload is JsonElement j ? j : JsonSerializer.SerializeToElement(payload);
            return el.ValueKind == JsonValueKind.Object && el.TryGetProperty(nom, out var v) && v.TryGetInt64(out var n) ? n : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

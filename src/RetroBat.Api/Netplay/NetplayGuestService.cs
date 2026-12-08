using System.Runtime.Versioning;
using System.Text.Json;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Media;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Netplay;

/// <summary>
/// Rejoindre la partie de quelqu'un, en spectateur ou en joueur.
///
/// La borne demande elle-meme a NelfePlay de quoi rejoindre, authentifiee comme machine. Elle
/// ne le recoit PAS du navigateur : la reponse contient des mots de passe, et dans une URL ils
/// finiraient dans l'historique, dans les journaux du serveur et dans le referer.
///
/// C'est aussi la plateforme qui decide si le mot de passe JOUEUR sort, selon ce que l'hote a
/// autorise. Cette borne n'a donc rien a arbitrer : elle joue avec ce qu'on lui donne, et
/// RetroArch refusera la manette si elle n'a que le mot de passe des spectateurs.
///
/// AVANT de lancer, elle verifie le triplet que la poignee de main netplay exige identique des
/// deux cotes — coeur, version, empreinte du contenu. Une connexion qui echoue apres coup ne
/// dit rien au joueur ; un refus explique lui dit quoi faire.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetplayGuestService
{
    private readonly NelfePlayDeviceStore _machine;
    private readonly IHttpClientFactory _httpFactory;
    private readonly RomCanonicalResolver _canonical;
    private readonly LiveSpectateState _seance;
    private readonly NetplayHostService _hote;
    private readonly LiveContestOverlayService? _bandeau;
    private readonly RetroBat.Domain.Interfaces.IEsSettingsStore? _esSettings;
    private readonly RetroBat.Domain.Interfaces.IEventBus? _eventBus;
    private readonly ILogger<NetplayGuestService> _logger;

    public NetplayGuestService(
        NelfePlayDeviceStore machine,
        IHttpClientFactory httpFactory,
        RomCanonicalResolver canonical,
        LiveSpectateState seance,
        NetplayHostService hote,
        ILogger<NetplayGuestService> logger,
        LiveContestOverlayService? bandeau = null,
        RetroBat.Domain.Interfaces.IEsSettingsStore? esSettings = null,
        RetroBat.Domain.Interfaces.IEventBus? eventBus = null)
    {
        _machine = machine;
        _httpFactory = httpFactory;
        _canonical = canonical;
        _seance = seance;
        _hote = hote;
        _bandeau = bandeau;
        _esSettings = esSettings;
        _eventBus = eventBus;
        _logger = logger;
    }

    /// <summary>Pourquoi on n'a pas pu rejoindre. Chaque cas se dit differemment au joueur.</summary>
    public enum Echec
    {
        Aucun,
        /// <summary>Machine non appairee : on ne peut pas demander a qui l'on a droit.</summary>
        NonAppairee,
        /// <summary>La plateforme ne connait pas cette session, ou elle est finie.</summary>
        SessionInconnue,
        /// <summary>Ce jeu n'est pas sur cette borne.</summary>
        JeuAbsent,
        /// <summary>Le jeu est la, mais ES ne l'a jamais lance : on ne sait pas avec quoi.</summary>
        JamaisLance,
        /// <summary>Meme jeu, mais pas le meme DUMP : la poignee de main echouerait.</summary>
        DumpDifferent,
        /// <summary>Meme jeu, mais pas le meme coeur : la poignee de main echouerait.</summary>
        CoeurDifferent,
        LancementRefuse,
    }

    /// <summary>Ce que fait cette borne dans la partie qu'elle a rejointe.</summary>
    public enum Role
    {
        Aucun,
        Spectateur,
        Joueur,
    }

    private static readonly object VerrouRejointe = new();
    private static (DateTime Quand, Role Role)? _rejointe;
    private static int? _place;
    private static string? _seancePlace;

    /// <summary>La seance (identifiant du direct) ou cette borne tient sa place de joueur, ou null.</summary>
    public static string? SeanceDeLaPlace
    {
        get { lock (VerrouRejointe) { return _seancePlace; } }
    }

    /// <summary>
    /// La place de joueur que la plateforme a donnee a cette borne pour la partie rejointe (2 a 4 ;
    /// l'hote tient la 1), ou null en spectateur. Le 1CC MULTI certifie le joueur de cette place.
    /// </summary>
    public static int? PlaceDeJoueur
    {
        get { lock (VerrouRejointe) { return _place; } }
    }

    /// <summary>
    /// LA BORNE QUI REJOINT NE JOUE PAS SA PROPRE PARTIE (charte de la partie certifiee,
    /// 2026-09-30). Son emulateur lit la meme memoire que celui de l'hote : sans ce marqueur, le
    /// reporter soumettait le score du joueur 1 sous le nom du spectateur, ou de l'invite, comme
    /// un 1CC solo. Pose AVANT le lancement (le jeu peut demarrer avant que le lancement rende la
    /// main), repris une seule fois par le reporter au debut de la partie.
    /// </summary>
    public static Role PrendreRejointe(TimeSpan fenetre)
    {
        lock (VerrouRejointe)
        {
            if (_rejointe is not { } r) return Role.Aucun;
            _rejointe = null;
            return DateTime.UtcNow - r.Quand <= fenetre ? r.Role : Role.Aucun;
        }
    }

    private static Role _roleDeLaPartie;

    /// <summary>
    /// LE ROLE DE CETTE BORNE DANS LA PARTIE EN COURS (2026-10-16), pose par le reporter quand il reprend le marqueur au
    /// debut de la partie, remis a Aucun a la suivante. Une borne qui regarde (ou rejoint) la partie d'un autre ne
    /// l'enregistre pas en replay, ne la filme pas et ne la propose a aucun direct : c'est la partie de l'hote. Vu le
    /// 16/10 : une borne spectatrice s'est portee candidate au direct partage sous son propre nom.
    /// </summary>
    public static Role RoleDeLaPartie
    {
        get { lock (VerrouRejointe) { return _roleDeLaPartie; } }
    }

    internal static void NoterRoleDeLaPartie(Role role)
    {
        lock (VerrouRejointe) { _roleDeLaPartie = role; }
    }

    /// <summary>Cette borne joue sa propre partie (ni spectatrice ni invitee d'une partie en netplay).</summary>
    public static bool PartieALaBorne => RoleDeLaPartie == Role.Aucun;

    /// <summary>
    /// MULTIPLAYER (lot M4) : la borne invitee d'une gameroom joue la partie de l'hote, a sa place. Meme marqueur que
    /// le Join, pose avant le lancement : le rapporteur ne soumettra pas le score du joueur 1 sous son nom.
    /// </summary>
    internal static void NoterInviteMultiplayer(int place)
    {
        MarquerRejointe(Role.Joueur);
        lock (VerrouRejointe)
        {
            _place = place;
            _seancePlace = null;
        }
    }

    /// <summary>La partie MULTIPLAYER de l'invite est finie : sa place se libere.</summary>
    internal static void OublierInviteMultiplayer()
    {
        lock (VerrouRejointe)
        {
            _place = null;
            _seancePlace = null;
        }
    }

    private static void MarquerRejointe(Role role)
    {
        lock (VerrouRejointe)
        {
            _rejointe = role == Role.Aucun ? null : (DateTime.UtcNow, role);
        }
    }

    /// <summary>
    /// Rejoint la session. Spectateur par defaut ; joueur seulement si la plateforme a donne le
    /// mot de passe correspondant, ce qu'elle ne fait que si l'hote l'a autorise.
    /// </summary>
    public async Task<Echec> RejoindreAsync(string sessionId, CancellationToken ct = default, string hote = "", bool regarderSeulement = false)
    {
        var credential = _machine.GetCredential();
        if (string.IsNullOrEmpty(credential))
        {
            return Echec.NonAppairee;
        }

        // WATCH (2026-10-02) : la plateforme ne reserve pas de place et ne livre pas le mot de passe
        // joueur ; la borne rejoint en spectateur, meme si elle aurait pu jouer.
        var infos = await DemanderAsync(sessionId, credential, ct, regarderSeulement).ConfigureAwait(false);
        if (infos is null)
        {
            return Echec.SessionInconnue;
        }
        if (regarderSeulement && infos.Value.PeutJouer)
        {
            infos = infos.Value with { PeutJouer = false, MotDePasse = infos.Value.MotDePasseSpectateur, Place = null };
        }

        var rom = TrouverRom(infos.Value.Systeme, infos.Value.Jeu);
        if (rom is null)
        {
            return Echec.JeuAbsent;
        }

        var resolution = await _hote.ResoudreLancementAsync(rom, ct).ConfigureAwait(false);
        if (resolution is null)
        {
            return Echec.JamaisLance;
        }

        // ── La verification qui evite un echec muet ──────────────────────────
        //
        // Le netplay exige le MEME coeur et le MEME contenu des deux cotes. NelfePlay, lui,
        // identifie les jeux par leur identite de SCORING, qui accepte volontiers deux dumps
        // differents du meme jeu. Deux personnes qui possedent « Sonic » peuvent donc tres bien
        // ne pas pouvoir jouer ensemble — et il vaut mieux le dire ici que laisser la connexion
        // tomber sans explication.
        // On compare des noms COURTS de coeur (« fbneo »), ceux des lignes de lancement d'ES.
        // Une borne restee sur une version anterieure rapporte encore le nom d'AFFICHAGE que
        // publie le lobby (« FinalBurn Neo ») : les deux conventions ne se comparent pas, et le
        // faire refusait le meme coeur. Dans ce cas on ne compare PAS, et le journal le dit :
        // l'empreinte du contenu reste la garantie, et un coeur reellement different,
        // RetroArch le refusera de lui-meme.
        var coeurHote = infos.Value.Coeur;
        if (coeurHote.Length > 0 && coeurHote.Contains(' '))
        {
            _logger.LogInformation(
                "Netplay : nom de coeur incomparable (hote {Hote}, ici {Ici}), on s'en remet a l'empreinte.",
                coeurHote, resolution.Coeur);
        }
        else if (coeurHote.Length > 0
            && !string.Equals(resolution.Coeur, coeurHote, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "Netplay : coeur different (hote {Hote}, ici {Ici}).", coeurHote, resolution.Coeur);
            return Echec.CoeurDifferent;
        }

        var crcLocal = NetplayContent.Empreinte(rom);
        if (infos.Value.Crc.Length > 0 && crcLocal.Length > 0
            && !string.Equals(crcLocal, infos.Value.Crc, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogInformation(
                "Netplay : dump different (hote {Hote}, ici {Ici}).", infos.Value.Crc, crcLocal);
            return Echec.DumpDifferent;
        }

        // Sans place de joueur (une autre attend encore sa confirmation, ou tout est pris), la
        // plateforme n'a pas donne le mot de passe joueur : on regarde, et le journal dit pourquoi.
        if (!infos.Value.PeutJouer && infos.Value.EtatPlace is "wait" or "full")
        {
            _logger.LogInformation(
                "Netplay : pas de place de joueur ({Etat}), la borne rejoint en spectateur.",
                infos.Value.EtatPlace == "wait" ? "une place attend encore son joueur" : "toutes les places sont prises");
        }

        // « spectator » et non « client » quand on n'a pas le droit de jouer : le mode dit
        // l'intention, et le mot de passe la fait respecter. Les deux vont ensemble.
        var mode = infos.Value.PeutJouer ? "client" : "spectator";
        NetplaySettings.PoserRejoindre(
            mode, infos.Value.Relais, infos.Value.Port, infos.Value.Session, infos.Value.MotDePasse, _logger);

        // Par ES de preference : lui seul cesse de dessiner pendant la partie (voir NetplayLaunch).
        // Le canal d'affichage du Deck reste coupe chez un client netplay (wrapper 0.349 : sans la cle de l'hote).
        RetroBat.Api.Deck.Canal.CanalDuDeck.InterdireLeNetplay();
        MarquerRejointe(infos.Value.PeutJouer ? Role.Joueur : Role.Spectateur);
        lock (VerrouRejointe)
        {
            _place = infos.Value.PeutJouer ? infos.Value.Place : null;
            _seancePlace = _place is null ? null : sessionId;
        }
        var lancement = await NetplayLaunch.LancerAsync(
            rom, () => Arguments(resolution, rom, mode, infos.Value, EsManettes.PourLancer(_logger).Arguments), _httpFactory, _logger, ct).ConfigureAwait(false);
        if (!lancement.Ok)
        {
            MarquerRejointe(Role.Aucun);
            return Echec.LancementRefuse;
        }
        // Un spectateur regarde : son ecran ne score rien, donc l'emulateur peut passer devant
        // sans precaution particuliere.
        _ = EmulatorForeground.FocusEmulatorWhenUpAsync();

        // La partie suivie depuis sa connexion au relais (RetroArchInvite) : RetroArch demande le mot
        // de passe A L'ECRAN, la borne le tape a la place du joueur ; et quand l'hote part, la
        // partie en ligne est finie, la borne le dit et ferme le jeu.
        var suivie = infos.Value;
        _ = Task.Run(() => RetroArchInvite.SuivreAsync(suivie.Relais, suivie.Port, suivie.MotDePasse,
                () => HotePartiAsync(hote), _logger),
            CancellationToken.None);

        // La seance s'OUVRE seulement quand la partie est lancee. L'ouvrir avant laisserait la
        // facade croire qu'il y a quelque chose a quoi reagir alors qu'aucun jeu ne tourne.
        _seance.Ouvrir(infos.Value.Session, infos.Value.Jeton, infos.Value.PeutJouer);
        var place = infos.Value.PeutJouer ? infos.Value.Place : null;
        var joueur = infos.Value.PeutJouer;
        _ = Task.Run(() => FermerQuandLaPartieFinitAsync(sessionId, credential, place, joueur, hote), CancellationToken.None);
        return Echec.Aucun;
    }

    /// <summary>
    /// Dit a l'arrivee ce qu'on fait dans la partie : on JOUE, ou on REGARDE, et chez qui (demande
    /// user 2026-10-02). Sans lui, rien ne distinguait les deux a l'ecran ; un joueur se croyait
    /// spectateur, ou l'inverse.
    /// </summary>
    private void AnnoncerLArrivee(bool joueur, string hote)
    {
        if (_bandeau is null) return;
        var code = LangueDeLaBorne();
        var qui = hote.Trim().Length > 0 ? hote.Trim() : CabinetAnnounceText.Get("netplay_this_live", code);
        var cle = joueur ? "netplay_player" : "netplay_spectator";
        _bandeau.ShowTop(
            "NETPLAY",
            string.Format(System.Globalization.CultureInfo.InvariantCulture, CabinetAnnounceText.Get(cle + "_title", code), qui),
            CabinetAnnounceText.Get(cle + "_sub", code),
            7000);
        _logger.LogInformation("Netplay : arrivee annoncee ({Role} chez {Hote}).", joueur ? "joueur" : "spectateur", qui);
    }

    private string LangueDeLaBorne()
    {
        string? es = null;
        try
        {
            if (_esSettings is not null && _esSettings.ReadAllSettings().TryGetValue("Language", out var langue)) es = langue;
        }
        catch (Exception)
        {
            // Des reglages illisibles : l'anglais.
        }
        return CabinetAnnounceText.Resolve(null, es);
    }

    /// <summary>
    /// L'HOTE EST PARTI (2026-10-02) : sa partie fermee, RetroArch continuait le jeu en local chez
    /// l'invite, le personnage de l'hote immobile. La partie en ligne est finie : le joueur le lit,
    /// son score s'arrete la (le rapporteur coupe la trajectoire de sa place), et le jeu se ferme.
    /// </summary>
    private async Task HotePartiAsync(string hote)
    {
        if (_eventBus is not null)
        {
            await _eventBus.PublishAsync(new RetroBat.Domain.Events.EventEnvelope
            {
                Type = "netplay.guest.host_left",
                Payload = new { Hote = hote },
            }).ConfigureAwait(false);
        }
        if (_bandeau is not null)
        {
            var code = LangueDeLaBorne();
            var qui = hote.Trim().Length > 0 ? hote.Trim() : CabinetAnnounceText.Get("netplay_the_host", code);
            _bandeau.ShowTop(
                "NETPLAY",
                string.Format(System.Globalization.CultureInfo.InvariantCulture, CabinetAnnounceText.Get("netplay_host_left_title", code), qui),
                CabinetAnnounceText.Get("netplay_host_left_sub", code),
                9000, alerte: true);
        }
        // RetroArch met une dizaine de secondes a sortir d'une partie dont l'hote est parti
        // (mesure du 2026-10-02) : la fermeture part tout de suite, le bandeau la couvre.
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        await RetroArchInvite.FermerAsync().ConfigureAwait(false);
        _logger.LogInformation("Netplay : l'hote ({Hote}) est parti, la partie de l'invite est fermee.", hote);
    }

    /// <summary>
    /// Ferme la seance quand la partie se ferme.
    ///
    /// Meme guet que le retrait d'annonce cote hote, et pour la meme raison : une seance qui
    /// survit a la partie laisse la facade envoyer des reactions dans le vide, et le budget de
    /// cinq se depenserait sur un direct qu'on ne regarde plus.
    /// </summary>
    private async Task FermerQuandLaPartieFinitAsync(string sessionId, string credential, int? place, bool joueur, string hote)
    {
        try
        {
            var apparu = false;
            var apparition = DateTime.UtcNow.AddSeconds(60);
            while (!apparu && DateTime.UtcNow < apparition)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                apparu = EmulatorForeground.EmulateurDeJeuTourne();
            }
            if (!apparu)
            {
                _seance.Fermer();
                return;
            }

            // L'image du jeu d'abord, le bandeau ensuite : pose trop tot, il passerait sous l'emulateur.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None).ConfigureAwait(false);
                AnnoncerLArrivee(joueur, hote);
            });

            // LA PARTIE TOURNE : la place est confirmee, et la plateforme peut donner la suivante.
            // RetroArch numerote les joueurs dans l'ordre ou ils passent en joueur ; confirmer
            // avant, c'etait risquer qu'un second invite passe devant.
            if (place is not null)
            {
                await PlaceAsync(sessionId, credential, "confirm").ConfigureAwait(false);
            }

            var limite = DateTime.UtcNow.AddHours(4);
            while (DateTime.UtcNow < limite && EmulatorForeground.EmulateurDeJeuTourne())
            {
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Netplay : guet de fin de seance interrompu.");
        }
        finally
        {
            // Dans TOUS les cas : une seance laissee ouverte par une exception serait pire que
            // pas de seance du tout. La place de joueur se libere avec.
            _seance.Fermer();
            if (place is not null)
            {
                await PlaceAsync(sessionId, credential, "release").ConfigureAwait(false);
                lock (VerrouRejointe) { _place = null; _seancePlace = null; }
            }
            _logger.LogInformation("Netplay : seance de spectateur fermee.");
        }
    }

    /// <summary>Confirme (« confirm ») ou libere (« release ») la place de joueur de cette borne.</summary>
    private async Task PlaceAsync(string sessionId, string credential, string geste)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
            using var reponse = await client
                .PostAsync($"/api/v1/agent/live/{Uri.EscapeDataString(sessionId)}/seat/{geste}", new StringContent(""))
                .ConfigureAwait(false);
            _logger.LogInformation("Netplay : place de joueur, {Geste} : HTTP {Code}.", geste, (int)reponse.StatusCode);
        }
        catch (Exception ex)
        {
            // Une place non confirmee se libere seule au bout de 90 s ; une place non liberee, a la
            // fin de la seance. Rien a rattraper ici.
            _logger.LogWarning(ex, "Netplay : place de joueur, {Geste} impossible.", geste);
        }
    }

    /// <summary>
    /// Le jeton de spectateur pour un direct, sans rien lancer.
    ///
    /// Sert a la simulation d'overlay : on veut l'etat de seance, pas la partie. Le jeton
    /// vient du chemin NORMAL, authentifie comme machine, donc rien n'est fabrique.
    /// </summary>
    public async Task<string> JetonSpectateurAsync(string sessionId, CancellationToken ct = default)
    {
        var credential = _machine.GetCredential();
        if (string.IsNullOrEmpty(credential))
        {
            return "";
        }
        var infos = await DemanderAsync(sessionId, credential, ct).ConfigureAwait(false);
        return infos?.Jeton ?? "";
    }

    /// <summary>Ce que la plateforme nous accorde pour cette session.</summary>
    private readonly record struct Infos(
        string Jeu,
        string Systeme,
        string Relais,
        int Port,
        string Session,
        string MotDePasse,
        bool PeutJouer,
        string Coeur,
        string Crc,
        string Jeton,
        int? Place,
        string EtatPlace,
        string MotDePasseSpectateur);

    private async Task<Infos?> DemanderAsync(string sessionId, string credential, CancellationToken ct, bool regarder = false)
    {
        try
        {
            var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);

            using var reponse = await client
                .GetAsync($"/api/v1/agent/live/{Uri.EscapeDataString(sessionId)}/join" + (regarder ? "?watch=1" : ""), ct)
                .ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(
                await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var r = doc.RootElement;

            // Le JETON DE SPECTATEUR, opaque : il rendra les reactions attribuables sans que
            // cette borne manipule jamais une identite de compte.
            var jeton = Texte(r, "viewer");

            var motJoueur = Texte(r, "player_password");
            var peutJouer = r.TryGetProperty("can_play", out var cp)
                && cp.ValueKind == JsonValueKind.True
                && motJoueur.Length > 0;
            // La place de joueur (1CC MULTI) : reservee par la plateforme quand la borne rejoint.
            int? place = peutJouer && r.TryGetProperty("seat", out var s) && s.TryGetInt32(out var n) && n >= 2 ? n : null;

            return new Infos(
                Texte(r, "game"),
                Texte(r, "system"),
                Texte(r, "relay"),
                r.TryGetProperty("port", out var p) && p.TryGetInt32(out var port) ? port : 55435,
                Texte(r, "session"),
                // Le mot de passe JOUEUR s'il nous a ete donne, celui des spectateurs sinon.
                // RetroArch refusera la manette avec le second : c'est LUI qui applique, et
                // c'est ce qui rend la regle infranchissable.
                peutJouer ? motJoueur : Texte(r, "spectate_password"),
                peutJouer,
                Texte(r, "core"),
                Texte(r, "crc"),
                jeton,
                place,
                Texte(r, "seat_state"),
                Texte(r, "spectate_password"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Netplay : de quoi rejoindre, indisponible.");
            return null;
        }
    }

    private static string Texte(JsonElement racine, string nom)
        => racine.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    /// <summary>
    /// La ROM locale de ce jeu, par son identite de SCORING — la meme resolution que le
    /// lancement ordinaire, pour que « le meme jeu » veuille dire la meme chose partout.
    /// </summary>
    private string? TrouverRom(string systeme, string romGroup)
    {
        var cible = romGroup.Trim().ToLowerInvariant();
        var sys = systeme.Trim().ToLowerInvariant();
        // L'arcade est UN systeme cote scoring et PLUSIEURS dossiers cote RetroBat.
        string[] dossiers = sys is "arcade"
            ? ["fbneo", "mame", "mame64", "fba", "arcade"]
            : [sys];

        foreach (var dossier in dossiers)
        {
            if (dossier.Length == 0 || !string.Equals(Path.GetFileName(dossier), dossier, StringComparison.Ordinal))
            {
                continue;
            }
            var racine = Path.Combine(RetroBatPaths.RomsRoot, dossier);
            if (!Directory.Exists(racine))
            {
                continue;
            }
            foreach (var fichier in Directory.EnumerateFiles(racine))
            {
                var nom = Path.GetFileName(fichier);
                var slug = _canonical.ResolveScoreSlug(dossier, nom, null, null);
                if (slug is not null && string.Equals(slug, cible, StringComparison.OrdinalIgnoreCase))
                {
                    return fichier;
                }
            }
        }
        return null;
    }

    /// <summary>Les arguments du lanceur pour rejoindre : le REPLI quand ES ne repond pas.</summary>
    private static string Arguments(EsLaunchArguments.Resolution r, string rom, string mode, Infos infos, string manettes)
        => string.Join(' ', new[]
        {
            manettes,
            "-system", r.Systeme,
            "-emulator", r.Emulateur,
            "-core", r.Coeur,
            "-rom", EntreGuillemets(rom),
            "-netplaymode", mode,
            "-netplayip", AdresseSure(infos.Relais),
            "-netplayport", infos.Port.ToString(),
            "-netplaysession", EntreGuillemets(infos.Session),
            "-netplaypass", EntreGuillemets(infos.MotDePasse),
            // Le repli direct d'une partie NelfePlay : notifications de RetroArch coupees (11/11)
            "-OnScreenMsg", "0",
        }.Where(x => x.Length > 0));

    /// <summary>
    /// Une valeur venue de la plateforme ou de l'hote, en UN argument : sans guillemet ni caractere de controle, et
    /// les barres obliques inverses de fin doublees (sinon elles echapperaient le guillemet fermant). Pur.
    /// </summary>
    internal static string EntreGuillemets(string? valeur)
    {
        var propre = new string((valeur ?? string.Empty).Where(c => c != '"' && !char.IsControl(c)).ToArray());
        var fin = propre.Length - propre.TrimEnd('\\').Length;
        return '"' + propre + new string('\\', fin) + '"';
    }

    /// <summary>L'adresse du relais : lettres, chiffres, « . », « - », « : », crochets ; le reste est retire. Pur.</summary>
    internal static string AdresseSure(string? adresse)
        => new((adresse ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']').ToArray());
}

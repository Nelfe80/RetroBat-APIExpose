using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Paths;
using RetroBat.Domain.Services;

namespace RetroBat.Api.Netplay;

/// <summary>
/// Heberger une partie en netplay, et savoir sous quelle session.
///
/// Chaque piece a ete prouvee separement ; celle-ci les enchaine :
///
///   1. ce qu'ES a RESOLU pour ce jeu (emulateur, coeur, manettes) — relu dans son journal ;
///      un jeu absent du journal se reconstitue comme ES le ferait (voir ReconstituerAsync) ;
///   2. le relais le plus proche — MESURE, pas deduit de la geographie ;
///   3. les reglages d'hebergement — poses dans es_settings.cfg, avec copie de cote ;
///   4. le lancement — la commande d'ES, plus `-netplaymode host` ;
///   5. l'identifiant de session — relu AU LOBBY, seul endroit ou RetroArch le transmet.
///
/// Chacune peut echouer d'une facon qui se DIT. Un hebergement qui ne demarre pas doit
/// l'annoncer, jamais laisser croire qu'une partie attend des spectateurs qui n'arriveront pas.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NetplayHostService
{
    /// <summary>
    /// Le temps qu'on laisse a la chaine : demarrage de RetroArch, montage du tunnel, annonce.
    /// Mesure sur borne : l'entree apparait vers 40 s. On prend de la marge sans etre infini.
    /// </summary>
    private static readonly TimeSpan PatienceLobby = TimeSpan.FromSeconds(90);

    private const int PortNetplay = 55435;

    private readonly NetplayRelayPicker _relais;
    private readonly NetplayLobbyClient _lobby;
    private readonly NelfePlayDeviceStore _machine;
    private readonly IHttpClientFactory _httpFactory;
    private readonly EmulationStationSystemConfigService _systemes;
    private readonly EmulationStationSettingsService _reglages;
    private readonly ILogger<NetplayHostService> _logger;

    public NetplayHostService(
        NetplayRelayPicker relais,
        NetplayLobbyClient lobby,
        NelfePlayDeviceStore machine,
        IHttpClientFactory httpFactory,
        EmulationStationSystemConfigService systemes,
        EmulationStationSettingsService reglages,
        ILogger<NetplayHostService> logger)
    {
        _relais = relais;
        _lobby = lobby;
        _machine = machine;
        _httpFactory = httpFactory;
        _systemes = systemes;
        _reglages = reglages;
        _logger = logger;
    }

    /// <summary>Pourquoi un hebergement n'a pas abouti. Chaque cas se dit differemment.</summary>
    public enum Echec
    {
        Aucun,
        /// <summary>Le jeu n'a jamais ete lance sur cette borne : ES n'a donc rien resolu pour lui.</summary>
        JamaisLance,
        /// <summary>es_settings.cfg illisible : on n'ecrit pas par-dessus ce qu'on n'a pas compris.</summary>
        ReglagesRefuses,
        /// <summary>Le lanceur n'a pas demarre.</summary>
        LancementRefuse,
        /// <summary>La partie tourne, mais aucune entree n'est apparue au lobby : pas de session a partager.</summary>
        PasDeSession,
    }

    /// <summary>
    /// Lance ce jeu en hote.
    ///
    /// EN DEUX TEMPS, et c'est deliberé. Ce qui se sait TOUT DE SUITE — le jeu est-il connu
    /// d'ES, les reglages ont-ils pu etre poses, le lanceur a-t-il demarre — est rendu a
    /// l'appelant, parce qu'une navigation de navigateur attend une reponse. L'identifiant de
    /// session, lui, n'existe qu'apres le demarrage de RetroArch et le montage du tunnel : il
    /// arrive une minute plus tard, et c'est la PLATEFORME qui l'apprend, pas l'appelant.
    ///
    /// Faire attendre la fenetre quatre-vingt-dix secondes pour lui rendre une valeur dont elle
    /// n'a pas l'usage serait la bloquer pour rien.
    ///
    /// <paramref name="autoriserAJouer"/> decide si le mot de passe JOUEUR est rapporte. Les
    /// deux sont poses sur la borne dans tous les cas : c'est RetroArch qui applique la
    /// difference, pas notre interface. Ne pas le publier suffit donc a rendre la partie
    /// regardable sans etre jouable.
    /// </summary>
    /// <summary>
    /// Le dernier hebergement ouvert aux JOUEURS (pas seulement aux spectateurs). Une partie ouverte
    /// a un second joueur n'entre pas au classement solo (charte de la partie certifiee) : le
    /// reporter le demande a la fin de la session.
    /// </summary>
    private static DateTime? _ouverteAuxJoueurs;

    /// <summary>
    /// Vrai si un hebergement ouvert aux joueurs a ete lance pour cette session : dans les cinq
    /// minutes qui precedent son debut, ou pendant qu'elle se jouait.
    /// </summary>
    /// <summary>Vrai si un hebergement ouvert aux joueurs a ete lance depuis cette date.</summary>
    public static bool OuverteAuxJoueursDepuis(DateTime depuis)
        => _ouverteAuxJoueurs is { } ouverte && ouverte >= depuis;

    /// <summary>MULTIPLAYER (lot M4) : l'hote d'une gameroom ouvre sa partie a d'autres joueurs, comme un Join.</summary>
    internal static void NoterOuverteAuxJoueurs() => _ouverteAuxJoueurs = DateTime.UtcNow;

    public static bool OuverteAuxJoueursPendant(string? sessionJson)
    {
        if (_ouverteAuxJoueurs is not { } ouverte) return false;
        long duree = 0;
        try
        {
            duree = (long?)(System.Text.Json.Nodes.JsonNode.Parse(sessionJson ?? "{}")?["monotonic_ms"]) ?? 0;
        }
        catch
        {
            // Une session illisible ne dit rien de sa duree : on prend l'heure de fin seule.
        }
        var fin = DateTime.UtcNow;
        var debut = fin - TimeSpan.FromMilliseconds(duree);
        return ouverte >= debut - TimeSpan.FromMinutes(5) && ouverte <= fin;
    }

    /// <param name="lancementDirect">
    /// LE DEFI DIFFUSE AVEC LE PLAYERDECK (08/11) : le lancement se fait par l'API, decor du Deck compris, au lieu d'ES (dont
    /// l'API ne prend aucune option). Recoit les arguments netplay de l'hote (« -netplaymode host ») a ajouter a la ligne du
    /// lanceur ; rend vrai si le jeu est parti. Les reglages d'hebergement (pseudo, mots de passe, relais) restent dans
    /// es_settings.cfg, ou le lanceur les lit comme pour le repli direct d'avant. Null : par ES, comme avant.
    /// </param>
    public async Task<Echec> HebergerAsync(
        string cheminRom,
        string pseudoJoueur,
        bool autoriserAJouer,
        CancellationToken ct = default,
        Func<IReadOnlyList<string>, bool>? lancementDirect = null)
    {
        var resolution = await ResoudreLancementAsync(cheminRom, ct).ConfigureAwait(false);
        if (resolution is null)
        {
            _logger.LogInformation("Netplay : {Rom} n'a jamais ete lance ici, rien a reprendre.",
                Path.GetFileName(cheminRom));
            return Echec.JamaisLance;
        }

        var preparation = await PreparerAsync(pseudoJoueur, ct).ConfigureAwait(false);
        var reglages = preparation.Reglages;

        if (!NetplaySettings.Poser(reglages, _logger) || !NetplaySettings.PoserHebergement(_logger))
        {
            return Echec.ReglagesRefuses;
        }

        // Par ES de preference : lui seul cesse de dessiner pendant la partie (voir NetplayLaunch). Avec le Deck, par l'API : les
        // cles de lancement d'ES ne servent pas, la ligne porte tout (comme le repli direct de NetplayLaunch).
        // LE CANAL D'AFFICHAGE DU DECK A L'HOTE (1.9.211, wrapper 0.349) : un hebergement d'ici n'est jamais une partie MULTIPLAYER
        // a plusieurs (elle passe par MultiplayerLaunchService) ; c'est un defi diffuse en LIVE ou un direct par le site. Le canal y
        // vit comme hors netplay (cle canal.netplay=hote, posee seulement si un Deck demande le canal pour cette ROM).
        PreparerLeCanalDuDeck(cheminRom);

        NetplayLaunch.Resultat lancement;
        if (lancementDirect is not null)
        {
            NetplaySettings.EffacerLancement(_logger);
            lancement = new NetplayLaunch.Resultat(lancementDirect(ArgumentsDeLHote), false);
        }
        else
        {
            lancement = await NetplayLaunch.LancerAsync(
                cheminRom, () => Arguments(resolution, cheminRom, EsManettes.PourLancer(_logger).Arguments), _httpFactory, _logger, ct).ConfigureAwait(false);
        }

        if (!lancement.Ok)
        {
            return Echec.LancementRefuse;
        }

        if (autoriserAJouer)
        {
            _ouverteAuxJoueurs = DateTime.UtcNow;
        }

        // L'emulateur devant, sans attendre : la reponse HTTP n'a pas a patienter le temps
        // qu'un coeur charge sa ROM.
        _ = EmulatorForeground.FocusEmulatorWhenUpAsync();

        SuivreLaSession(preparation, cheminRom, resolution.Coeur, autoriserAJouer);

        return Echec.Aucun;
    }

    /// <summary>
    /// LOT 2b : ce que la preparation d'un hebergement produit (relais mesure, jeton, deux mots de passe), separee de la pose
    /// dans es_settings.cfg et du lancement pour que l'hebergement automatique la reutilise sans la dupliquer.
    /// </summary>
    public sealed record Preparation(NetplaySettings.Hebergement Reglages, string Jeton);

    /// <summary>Relais le plus proche (mesure puis cache de 24 h : instantane apres le premier), jeton et mots de passe tires au hasard.</summary>
    public async Task<Preparation> PreparerAsync(string pseudoJoueur, CancellationToken ct = default)
    {
        var relais = await _relais.ChoisirAsync(ct).ConfigureAwait(false);
        var jeton = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var mdpJoueur = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var mdpSpectateur = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        return new Preparation(
            new NetplaySettings.Hebergement(NetplaySettings.ComposerPseudo(pseudoJoueur, jeton), mdpJoueur, mdpSpectateur, relais, PortNetplay),
            jeton);
    }

    /// <summary>
    /// LE CANAL D'AFFICHAGE DU DECK A L'HOTE (1.9.211, wrapper 0.349) : un hebergement d'ici n'est jamais une partie MULTIPLAYER
    /// a plusieurs (elle passe par MultiplayerLaunchService). Le canal y vit comme hors netplay (cle canal.netplay=hote, posee
    /// seulement si un Deck demande le canal pour cette ROM).
    /// </summary>
    public void PreparerLeCanalDuDeck(string cheminRom)
    {
        var rom = Path.GetFileNameWithoutExtension(cheminRom);
        Deck.Canal.CanalDuDeck.PermettreLHoteNetplay(rom);
        if (Deck.Canal.CanalDuDeck.HoteNetplayAdmis(rom))
        {
            try { CertifiedSettingsService.PoserLesVerrous(rom); }
            catch (Exception ex) { _logger.LogDebug(ex, "Netplay : cle du canal de l'hote non posee."); }
        }
    }

    /// <summary>
    /// SECOND ET TROISIEME TEMPS, detaches (voir <see cref="HebergerAsync"/>) : rapporter la session des qu'elle parait au lobby,
    /// la retirer quand la partie finit. <paramref name="encoreLaDerniere"/> (lot 2b) : faux, le retrait est laisse a l'hebergement
    /// plus recent (deux parties qui s'enchainent : la fin de la premiere ne retire pas l'annonce de la seconde).
    /// </summary>
    public void SuivreLaSession(Preparation preparation, string cheminRom, string coeurLocal, bool autoriserAJouer, Func<bool>? encoreLaDerniere = null)
    {
        // On emporte le nom COURT du coeur et l'empreinte du contenu, calcules ICI. Le lobby publie, lui, le nom d'AFFICHAGE
        // du coeur et son propre CRC : rapporter ces valeurs faisait comparer au client deux choses fabriquees differemment.
        var empreinte = NetplayContent.Empreinte(cheminRom);
        var jeton = preparation.Jeton;
        var mdpJoueur = preparation.Reglages.MotDePasseJoueur;
        var mdpSpectateur = preparation.Reglages.MotDePasseSpectateur;

        // On ne passe PAS le jeton d'annulation de la requete HTTP : elle sera terminee bien avant, et annuler ce travail avec elle
        // laisserait une partie hebergee que personne ne pourrait rejoindre.
        _ = Task.Run(
            () => AttendreEtRapporterAsync(jeton, mdpSpectateur, autoriserAJouer ? mdpJoueur : "", coeurLocal, empreinte),
            CancellationToken.None);

        // Le direct doit CESSER quand la partie cesse : sans lui, l'annonce vit jusqu'a sa peremption et la fiche du joueur continue
        // d'inviter a rejoindre une partie fermee.
        _ = Task.Run(() => RetirerQuandLaPartieFinitAsync(encoreLaDerniere), CancellationToken.None);
    }

    /// <summary>
    /// Attend que la session paraisse au lobby, puis la rapporte a la plateforme.
    ///
    /// Si elle ne parait jamais, la partie TOURNE quand meme — on ne la coupe pas. Elle n'est
    /// simplement pas rejoignable, et le journal le dit : laisser croire que des spectateurs
    /// peuvent venir serait pire que de jouer seul.
    /// </summary>
    private async Task AttendreEtRapporterAsync(
        string jeton,
        string motDePasseSpectateur,
        string motDePasseJoueur,
        string coeurLocal,
        string empreinte)
    {
        try
        {
            var session = await _lobby.AttendreAsync(jeton, PatienceLobby).ConfigureAwait(false);
            if (session is null)
            {
                _logger.LogWarning(
                    "Netplay : partie lancee, mais aucune session au lobby (jeton {Jeton}).", jeton);
                return;
            }

            _logger.LogInformation("Netplay : session {Session} sur {Relais}.", session.Id, session.RelayHote);

            // LE MOT DE PASSE QUE RETROARCH APPLIQUE, pas celui qu'on a voulu poser (2026-10-02).
            // ES reecrit es_settings.cfg avec les valeurs qu'il a en memoire : celles qu'on pose
            // pour l'hebergement (global.netplay.password, des reglages qu'ES connait) peuvent etre
            // remplacees par les anciennes avant que le lanceur ne les lise. L'hote hebergeait alors
            // avec un ancien mot de passe et annoncait le nouveau : l'invite restait sur la demande
            // de mot de passe. Le lanceur ecrit dans retroarch.cfg ce qu'il a lu ; c'est ce que
            // RetroArch applique, donc ce qu'on annonce.
            var (joueurReel, spectateurReel) = LireMotsDePasse(LireConfigRetroArch());
            if (joueurReel is not null && motDePasseJoueur.Length > 0 && !string.Equals(joueurReel, motDePasseJoueur, StringComparison.Ordinal))
            {
                _logger.LogWarning("Netplay : RetroArch heberge avec un autre mot de passe joueur que celui pose (es_settings reecrit par ES) : on annonce celui de RetroArch.");
                motDePasseJoueur = joueurReel;
            }
            if (spectateurReel is not null && !string.Equals(spectateurReel, motDePasseSpectateur, StringComparison.Ordinal))
            {
                _logger.LogWarning("Netplay : RetroArch heberge avec un autre mot de passe spectateur que celui pose : on annonce celui de RetroArch.");
                motDePasseSpectateur = spectateurReel;
            }

            await RapporterAsync(
                    session,
                    motDePasseSpectateur,
                    motDePasseJoueur,
                    coeurLocal,
                    empreinte,
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Netplay : attente de la session interrompue.");
        }
    }

    /// <summary>
    /// Attend la fin de la partie, puis retire l'annonce.
    ///
    /// Par SONDAGE et non par evenement : c'est ainsi que le module de replay constate deja
    /// la fin d'une partie, et un second mecanisme pour la meme question ferait deux verites a
    /// maintenir.
    ///
    /// On attend d'abord que l'emulateur PARAISSE. Il vient d'etre lance et peut ne pas encore
    /// avoir de processus : conclure « deja fini » retirerait l'annonce dans la seconde.
    /// </summary>
    private async Task RetirerQuandLaPartieFinitAsync(Func<bool>? encoreLaDerniere = null)
    {
        try
        {
            // Une minute pour paraitre. Au-dela, le lancement a echoue autrement, et il n'y a
            // rien a retirer : c'est le navigateur qui annonce, et seulement sur confirmation.
            var apparu = false;
            var apparition = DateTime.UtcNow.AddSeconds(60);
            while (!apparu && DateTime.UtcNow < apparition)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                apparu = EmulatorForeground.EmulateurDeJeuTourne();
            }
            if (!apparu)
            {
                _logger.LogInformation("Netplay : aucun emulateur apparu, pas d'annonce a retirer.");
                return;
            }

            // La borne d'un joueur reste allumee : on ne guette pas indefiniment. Deux heures,
            // c'est exactement la peremption de l'annonce, donc au-dela il n'y a plus rien a
            // retirer de toute facon.
            var limite = DateTime.UtcNow.AddHours(2);
            while (DateTime.UtcNow < limite && EmulatorForeground.EmulateurDeJeuTourne())
            {
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }

            if (encoreLaDerniere is not null && !encoreLaDerniere())
            {
                _logger.LogInformation("Netplay : une partie plus recente a repris l'annonce, la fin de celle-ci ne la retire pas.");
                return;
            }
            await RetirerAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Netplay : guet de la fin de partie interrompu.");
        }
    }

    /// <summary>
    /// Retire l'annonce, authentifie comme MACHINE.
    ///
    /// La borne ne connait pas l'identifiant de session cote plateforme : le lien
    /// machine -> compte suffit, comme pour le rapport de la session netplay.
    /// </summary>
    private async Task RetirerAsync(CancellationToken ct)
    {
        var credential = _machine.GetCredential();
        if (string.IsNullOrEmpty(credential))
        {
            return;
        }
        try
        {
            var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);

            using var contenu = new StringContent("{}", Encoding.UTF8, "application/json");
            using var reponse = await client
                .PostAsync("/api/v1/agent/live/withdraw", contenu, ct)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Netplay : partie finie, annonce retiree (HTTP {Code}).", (int) reponse.StatusCode);
        }
        catch (Exception ex)
        {
            // Un retrait manque n'est pas grave au point de meriter une alerte : la peremption
            // de deux heures reste le filet. Mais il doit se LIRE, sinon on cherchera ailleurs.
            _logger.LogWarning(ex, "Netplay : retrait de l'annonce en echec.");
        }
    }

    /// <summary>
    /// Rapporte la session a NelfePlay, authentifie comme MACHINE.
    ///
    /// La borne ne connait pas l'identifiant de session cote plateforme : le lien
    /// machine -> compte suffit a retrouver l'annonce en cours. Un couplage de moins.
    ///
    /// Le mot de passe JOUEUR n'est envoye que si l'hote a autorise a jouer. Ce qui n'est pas
    /// envoye ne peut pas fuiter d'une base ou d'un journal.
    /// </summary>
    private async Task RapporterAsync(
        NetplayLobbyClient.Session session,
        string motDePasseSpectateur,
        string motDePasseJoueur,
        string coeurLocal,
        string empreinte,
        CancellationToken ct)
    {
        var credential = _machine.GetCredential();
        if (string.IsNullOrEmpty(credential))
        {
            _logger.LogInformation("Netplay : machine non appairee, session non rapportee.");
            return;
        }

        try
        {
            var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(10);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);

            var corps = new JsonObject
            {
                ["relay"] = session.RelayHote,
                ["port"] = session.RelayPort,
                ["session"] = session.Id,
                ["spectate_password"] = motDePasseSpectateur,
                ["player_password"] = motDePasseJoueur,
                // Le nom COURT du coeur (« fbneo »), celui de la ligne de lancement d'ES, et
                // non celui que publie le lobby (« FinalBurn Neo »). Le client ne connait que
                // le nom court, tire de sa propre ligne de lancement : comparer les deux
                // conventions faisait refuser le MEME coeur, ce qui est arrive en test.
                ["core"] = coeurLocal.Length > 0 ? coeurLocal : session.Coeur,
                // La version reste celle du lobby : elle n'entre dans aucune comparaison, elle
                // ne sert qu'a expliquer un refus.
                ["core_version"] = session.VersionCoeur,
                // L'empreinte du contenu calculee par NOTRE code, pour que le client compare
                // deux valeurs produites de la meme facon. Le CRC du lobby est celui de
                // RetroArch, obtenu autrement, donc incomparable au notre.
                ["crc"] = empreinte.Length > 0 ? empreinte : session.Crc,
            };
            using var contenu = new StringContent(corps.ToJsonString(), Encoding.UTF8, "application/json");
            using var reponse = await client
                .PostAsync("/api/v1/agent/live/netplay", contenu, ct)
                .ConfigureAwait(false);

            if (!reponse.IsSuccessStatusCode)
            {
                // 409 = aucune annonce en cours : la partie a ete lancee sans « Diffuser en
                // live ». Ce n'est pas une panne, c'est le cas normal quand on joue seul.
                _logger.LogInformation("Netplay : session non rapportee (HTTP {Code}).", (int)reponse.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Netplay : remontee de la session impossible.");
        }
    }

    /// <summary>
    /// La commande d'ES, avec le netplay en plus : le REPLI quand ES ne repond pas.
    ///
    /// Les arguments de manette sont repris MOT POUR MOT : les recalculer perdrait le reglage du
    /// joueur. `-gameinfo` n'est pas repris — il pointe un temporaire qu'ES reecrit et supprime.
    /// </summary>
    /// <summary>
    /// Ce qu'il faut pour lancer ce jeu comme ES : relu dans son journal, sinon reconstitue. Sert a
    /// l'hote et a l'invite, qui avait le meme defaut (« jamais lance ici » sur une borne dont ES
    /// n'ecrit pas ses lancements).
    /// </summary>
    public async Task<EsLaunchArguments.Resolution?> ResoudreLancementAsync(string cheminRom, CancellationToken ct = default)
    {
        var resolution = EsLaunchArguments.PourRom(cheminRom) ?? await ReconstituerAsync(cheminRom, ct).ConfigureAwait(false);
        if (resolution is null) return null;
        var dossier = SystemeDuChemin(cheminRom, RetroBatPaths.RomsRoot);
        var corrigee = FbneoPourUnJeuQueFbneoConnait(resolution,
            WorldScoringLancementService.FbneoConnaitLeSet(Path.GetFileNameWithoutExtension(cheminRom)),
            dossier, dossier.Length > 0 && _systemes.GetEmulatorCores(dossier).Any(e =>
                e.Emulator.Equals("libretro", StringComparison.OrdinalIgnoreCase) && e.Core.Equals("fbneo", StringComparison.OrdinalIgnoreCase)));
        if (!ReferenceEquals(corrigee, resolution))
        {
            _logger.LogInformation("Lancement : {Rom} sous {SystemeLu}, {Emulateur}, {Coeur} d'apres le journal du lanceur, impose sous FBNeo ({Systeme}, libretro, fbneo) : jamais de MAME pour une partie classee quand FBNeo connait le set.",
                Path.GetFileName(cheminRom), resolution.Systeme, resolution.Emulateur, resolution.Coeur.Length > 0 ? resolution.Coeur : "-", corrigee.Systeme);
        }

        return corrigee;
    }

    /// <summary>Les emulateurs MAME autonomes de RetroBat (meme liste que CoeursObservables, plus « mame »).</summary>
    private static readonly HashSet<string> MameAutonome = new(StringComparer.OrdinalIgnoreCase) { "mame", "mame64", "groovymame" };

    /// <summary>
    /// (25/11) FBNEO D'ABORD, MEME QUAND LE SYSTEME LE DECLARE. Blazing Star de roms\neogeo partait par Defier sous MAME, partie
    /// non certifiable (« classee sous FBNeo seulement »). CAUSE (journal du lanceur de la borne) : <see cref="EsLaunchArguments.PourRom"/>
    /// reconnait une ROM a son seul NOM DE FICHIER, lancements directs de l'API compris (ils portent -gameinfo depuis la
    /// 1.9.210) : le lancement par ES de roms\mame\blazstar.zip (24/11, -system mame -core mame) a ete repris pour
    /// roms\neogeo\blazstar.zip (le systeme neogeo, lui, a FBNeo pour premier coeur). Et FbneoPourUnSetMame (collection) ne
    /// regarde pas ce chemin-la. Un lancement par l'API (Defier, hote et invite du netplay) d'un set que FBNeo connait part
    /// donc sous libretro/fbneo quand il etait resolu sous MAME (coeur libretro « mame* » ou MAME autonome) ; le systeme
    /// devient celui du dossier de la ROM s'il declare FBNeo (neogeo : ses reglages de BIOS), sinon il reste. Un lancement
    /// deja sous FBNeo mais repris d'un autre dossier (systeme mame pour une ROM de roms\neogeo) retrouve aussi le systeme de
    /// son dossier (relecture de l'integrateur, 1.9.219). Un set que FBNeo ne connait pas, un coeur de console : rien. Pur.
    /// </summary>
    internal static EsLaunchArguments.Resolution FbneoPourUnJeuQueFbneoConnait(
        EsLaunchArguments.Resolution resolution, bool fbneoConnaitLeSet, string systemeDuDossier, bool dossierDeclareFbneo)
    {
        if (!fbneoConnaitLeSet)
        {
            return resolution;
        }

        var libretro = resolution.Emulateur.Equals("libretro", StringComparison.OrdinalIgnoreCase);
        var sousMame = (libretro && resolution.Coeur.StartsWith("mame", StringComparison.OrdinalIgnoreCase))
            || MameAutonome.Contains(resolution.Emulateur);
        var sousFbneo = libretro && resolution.Coeur.Equals("fbneo", StringComparison.OrdinalIgnoreCase);
        if (!sousMame && !sousFbneo)
        {
            return resolution;
        }

        var systeme = dossierDeclareFbneo && systemeDuDossier.Length > 0 ? systemeDuDossier : resolution.Systeme;
        if (sousFbneo && string.Equals(systeme, resolution.Systeme, StringComparison.OrdinalIgnoreCase))
        {
            return resolution;
        }

        return new EsLaunchArguments.Resolution(systeme, "libretro", "fbneo");
    }

    /// <summary>
    /// Le lancement d'un jeu absent des journaux d'ES, reconstitue comme ES le ferait.
    ///
    /// Le journal ne garde que les cinq derniers demarrages d'ES : un jeu qui n'y a pas ete lance
    /// depuis ne pouvait pas etre heberge, et le defi partait sans direct ni message (Metal Slug 3,
    /// 2026-10-01, sur une borne ou il avait deja ete joue). On refait donc ce qu'ES decide : le
    /// systeme est le dossier de la ROM, l'emulateur et le coeur viennent de la fiche du jeu, puis
    /// des reglages du systeme, puis de son defaut. Les manettes se calculent au lancement (EsManettes).
    /// C'est la meme resolution que celle de la collection World Scoring.
    /// </summary>
    private async Task<EsLaunchArguments.Resolution?> ReconstituerAsync(string cheminRom, CancellationToken ct)
    {
        var systeme = SystemeDuChemin(cheminRom, RetroBatPaths.RomsRoot);
        if (systeme.Length == 0)
        {
            return null;
        }

        var (emulateurDuJeu, coeurDuJeu) = await FicheDuJeuAsync(systeme, cheminRom, ct).ConfigureAwait(false);
        var (lancement, _) = _systemes.ResolveGameLaunchConfig(systeme, emulateurDuJeu, coeurDuJeu, _reglages.GetAllSettings());
        if (lancement.Emulator.Length == 0)
        {
            return null;
        }

        _logger.LogInformation(
            "Netplay : {Rom} absent du journal d'ES, lancement reconstitue ({Systeme}, {Emulateur}, {Coeur}).",
            Path.GetFileName(cheminRom), systeme, lancement.Emulator, lancement.Core.Length > 0 ? lancement.Core : "-");
        return new EsLaunchArguments.Resolution(systeme, lancement.Emulator, lancement.Core);
    }

    /// <summary>
    /// Le systeme d'une ROM : le premier dossier sous roms. Vide si la ROM est ailleurs, ou posee a
    /// la racine de roms : sans systeme, ES ne saurait pas la lancer non plus.
    /// </summary>
    internal static string SystemeDuChemin(string cheminRom, string racineRoms)
    {
        if (string.IsNullOrWhiteSpace(cheminRom) || string.IsNullOrWhiteSpace(racineRoms))
        {
            return string.Empty;
        }

        var relatif = Path.GetRelativePath(Path.GetFullPath(racineRoms), Path.GetFullPath(cheminRom.Trim('"')));
        if (relatif.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relatif))
        {
            return string.Empty;
        }

        var morceaux = relatif.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        return morceaux.Length >= 2 ? morceaux[0] : string.Empty;
    }

    /// <summary>
    /// L'emulateur et le coeur choisis pour ce jeu dans sa fiche ES. ES absent ou fiche introuvable :
    /// rien, et le choix du systeme s'applique.
    /// </summary>
    private async Task<(string? Emulateur, string? Coeur)> FicheDuJeuAsync(string systeme, string cheminRom, CancellationToken ct)
    {
        try
        {
            using var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri("http://127.0.0.1:1234");
            client.Timeout = TimeSpan.FromSeconds(10);
            using var reponse = await client.GetAsync($"/systems/{Uri.EscapeDataString(systeme)}/games", ct).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                return (null, null);
            }

            using var doc = JsonDocument.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return FicheDans(doc.RootElement, cheminRom);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (null, null);
        }
    }

    /// <summary>La fiche d'une ROM dans la liste des jeux d'un systeme, telle qu'ES la rend.</summary>
    internal static (string? Emulateur, string? Coeur) FicheDans(JsonElement jeux, string cheminRom)
    {
        if (jeux.ValueKind != JsonValueKind.Array)
        {
            return (null, null);
        }

        var fichier = Path.GetFileName(cheminRom.Trim('"').Replace('/', Path.DirectorySeparatorChar));
        foreach (var jeu in jeux.EnumerateArray())
        {
            var chemin = jeu.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(chemin)
                || !string.Equals(Path.GetFileName(chemin.Replace('/', Path.DirectorySeparatorChar)), fichier, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? Texte(string nom) => jeu.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Texte("emulator"), Texte("core"));
        }

        return (null, null);
    }

    /// <summary>retroarch.cfg tel que le lanceur l'a ecrit pour cette partie, ou rien.</summary>
    private string LireConfigRetroArch()
    {
        try
        {
            var chemin = Path.Combine(RetroBatPaths.RetroBatRoot, "emulators", "retroarch", "retroarch.cfg");
            return File.Exists(chemin) ? File.ReadAllText(chemin) : string.Empty;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Netplay : retroarch.cfg illisible, on annonce les mots de passe poses.");
            return string.Empty;
        }
    }

    /// <summary>
    /// Les mots de passe netplay d'un retroarch.cfg : joueurs, spectateurs. Null quand la cle
    /// manque ; une valeur vide est une valeur (pas de mot de passe).
    /// </summary>
    internal static (string? Joueur, string? Spectateur) LireMotsDePasse(string config)
    {
        string? Valeur(string cle)
        {
            var m = System.Text.RegularExpressions.Regex.Match(config,
                "^" + System.Text.RegularExpressions.Regex.Escape(cle) + "\\s*=\\s*\"([^\"]*)\"",
                System.Text.RegularExpressions.RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : null;
        }
        return (Valeur("netplay_password"), Valeur("netplay_spectate_password"));
    }

    /// <summary>Les arguments netplay de l'hote, a ajouter a la ligne d'un lancement direct.</summary>
    public static readonly IReadOnlyList<string> ArgumentsDeLHote = ["-netplaymode", "host"];

    private static string Arguments(EsLaunchArguments.Resolution r, string cheminRom, string manettes)
        => string.Join(' ', new[]
        {
            manettes,
            "-system", r.Systeme,
            "-emulator", r.Emulateur,
            "-core", r.Coeur,
            "-rom", Guillemets(cheminRom),
            "-netplaymode", "host",
            // Le repli direct d'une partie NelfePlay : notifications de RetroArch coupees (11/11)
            "-OnScreenMsg", "0",
        }.Where(x => x.Length > 0));

    /// <summary>Un chemin contient des espaces : sans guillemets, le lanceur ne recoit qu'un morceau.</summary>
    private static string Guillemets(string valeur)
        => valeur.StartsWith('"') ? valeur : '"' + valeur.Replace("\"", "") + '"';
}

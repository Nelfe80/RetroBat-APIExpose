using System.Collections.Concurrent;
using System.IO.Compression;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Media;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Models;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// Tient a jour la collection EmulationStation « NELFEPLAY MULTIPLAYER » : les jeux du catalogue
/// MULTIPLAYER que cette borne possede.
///
/// Deux autorites : le Data Pack dit quels jeux passent le netplay et avec quel coeur, la borne
/// dit ce qu'elle possede. Rien ne remonte, rien n'est telecharge ici : le catalogue arrive par
/// la synchronisation du Data Pack.
///
/// Un jeu d'arcade entre par le nom de son set, dans le premier dossier d'arcade qui l'a (fbneo
/// d'abord : MULTIPLAYER joue l'arcade sous FBNeo). Un jeu console entre par son contenu, jamais
/// par son nom de fichier : deux dumps differents se desynchronisent en netplay, et RetroArch ne
/// fait qu'avertir quand les CRC different.
/// </summary>
public sealed class MultiplayerCollectionSyncService : BackgroundService
{
    public const string CollectionName = "nelfeplay-multiplayer";

    /// <summary>Le logo livre par le Data Pack (<c>theme/images</c>), dessine le 21/10.</summary>
    public const string LogoFile = "nelfeplay-multiplayer.png";

    /// <summary>Le fond de World Scoring : meme univers visuel (globe, hexagones, orbite).</summary>
    public const string FondFile = "nelfeplay-worldscoring-bg.jpg";

    /// <summary>
    /// L'ordre de recherche d'un set. FBNeo d'abord ; puis les dossiers d'arcade generiques ; puis
    /// ceux d'une seule carte, que RetroBat lance deja sous FBNeo.
    /// </summary>
    internal static readonly string[] DossiersArcade = ["fbneo", "arcade", "fba", "mame", "mame64", "neogeo", "cps1", "cps2", "cps3"];

    private static readonly string[] ExtensionsArcade = [".zip", ".7z"];
    private static readonly TimeSpan PremierDelai = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Periode = TimeSpan.FromSeconds(300);
    /// <summary>
    /// Le plus gros contenu reconnu : un disque (29/10, Bomberman PSP : 110 Mo, un UMD va jusqu'a 1,8 Go). Seul un fichier
    /// dont le CRC et la taille correspondent deja au catalogue est lu en entier pour son md5, une fois par lancement.
    /// </summary>
    internal const long PlafondContenu = 4L * 1024 * 1024 * 1024;

    /// <summary>Le prefiltre d'un fichier, garde tant qu'il ne change pas : CRC de l'entree unique d'un zip, ou taille.</summary>
    private static readonly ConcurrentDictionary<string, (string? Crc, long Taille)> Prefiltres = new(StringComparer.OrdinalIgnoreCase);

    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly MultiplayerCatalogueStore _store;
    private readonly InstalledGameCatalog _catalog;
    private readonly EsCustomCollectionWriter _writer;
    private readonly EsCollectionThemeAssets _assets;
    private readonly MediaRuntimeState _runtimeState;
    private readonly IEsSettingsChangeBus? _settingsChangeBus;
    private readonly IEventBus? _bus;
    private readonly ILogger<MultiplayerCollectionSyncService>? _logger;
    private readonly string _romsRoot;
    private readonly Func<bool> _emulateurTourne;
    private readonly Func<string, string?> _md5DuContenu;
    private readonly Func<string?, bool> _coeurPose;
    private bool _inscriptionsFaites;
    private readonly SemaphoreSlim _porte = new(1, 1);

    /// <summary>Combien un panneau attend le calcul des jeux avant de passer son chemin.</summary>
    private static readonly TimeSpan AttenteDuCalcul = TimeSpan.FromMilliseconds(150);
    private readonly object _verrouDuCalcul = new();
    private Task<IReadOnlyList<MultiplayerInstalledGame>>? _calcul;
    private bool _calculFini;

    /// <summary>Ou se garde la liste de la derniere passe. Null : aucune trace (les essais qui ne le demandent pas).</summary>
    internal string? FichierDesJeux { get; set; }
    private IDisposable? _abonnementReglages;
    private IDisposable? _abonnementBus;
    private bool _derniereVisibilite;
    private MultiplayerCollectionStatus _statut = MultiplayerCollectionStatus.Initial;
    private readonly DataPackSyncService? _dataPack;
    private DateTime _dernierRattrapageUtc = DateTime.MinValue;

    /// <summary>Les jeux restes dans les paquets du gestionnaire de ROM, reconnus a leur contenu (26/10).</summary>
    private readonly MultiplayerContenusDesPaquets? _paquets;

    /// <summary>
    /// Ce qui distingue une collection d'une autre quand le meme calcul sert deux catalogues (NelfePlay Adventure, 26/11) : son
    /// nom d'ES, son logo, l'option qui l'allume et le fichier ou se garde sa derniere passe. Defaut : MULTIPLAYER.
    /// </summary>
    public sealed record ProfilDeCollection(string Nom, string Logo, Func<RetroBat.Api.Infrastructure.NelfePlayOptions, bool> Visible, string Trace, bool ToutesLesVersions = false,
        Func<IReadOnlyList<MultiplayerInstalledGame>, IReadOnlyList<MultiplayerInstalledGame>>? Affichees = null)
    {
        public static ProfilDeCollection Multiplayer { get; } = new(CollectionName, LogoFile, np => np.ShowMultiplayerCollection, "multiplayer-jeux.json");
    }

    private readonly ProfilDeCollection _profil;

    public MultiplayerCollectionSyncService(
        IOptionsMonitor<ApiExposeOptions> options,
        MultiplayerCatalogueStore store,
        InstalledGameCatalog catalog,
        EsCustomCollectionWriter writer,
        EsCollectionThemeAssets assets,
        MediaRuntimeState runtimeState,
        IEsSettingsChangeBus? settingsChangeBus = null,
        IEventBus? bus = null,
        ILogger<MultiplayerCollectionSyncService>? logger = null,
        string? romsRoot = null,
        Func<bool>? emulateurTourne = null,
        Func<string, string?>? md5DuContenu = null,
        GamelistUpdateService? gamelists = null,
        Func<string?, bool>? coeurPose = null,
        DataPackSyncService? dataPack = null,
        MultiplayerContenusDesPaquets? paquets = null,
        ProfilDeCollection? profil = null)
    {
        _profil = profil ?? ProfilDeCollection.Multiplayer;
        _paquets = paquets;
        _dataPack = dataPack;
        _options = options;
        _store = store;
        _catalog = catalog;
        _writer = writer;
        _assets = assets;
        _runtimeState = runtimeState;
        _settingsChangeBus = settingsChangeBus;
        _bus = bus;
        _logger = logger;
        _romsRoot = romsRoot ?? RetroBatPaths.RomsRoot;
        FichierDesJeux = romsRoot is null ? Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", _profil.Trace) : null;
        _emulateurTourne = emulateurTourne ?? EmulatorForeground.EmulateurTourne;
        _md5DuContenu = md5DuContenu ?? (chemin => NelfePlayScoringCollectionSyncService.Md5DuContenu(chemin, PlafondContenu));
        _coeurPose = coeurPose ?? (coeur => MultiplayerCoeursService.EstPose(coeur, _options.CurrentValue));
        Declarer = gamelists is null ? null : (systeme, jeux) => gamelists.DeclarerJeuxAbsents(systeme, jeux);
    }

    /// <summary>Inscrit dans la gamelist d'un systeme les jeux qu'elle ne nomme pas (voir <see cref="InscrireLesJeuxInconnusDEs"/>).</summary>
    internal Func<string, IReadOnlyList<(string CheminAbsolu, string Nom)>, int>? Declarer { get; set; }

    /// <summary>Le dernier etat connu.</summary>
    public MultiplayerCollectionStatus Status => _statut;

    /// <summary>
    /// Les jeux MULTIPLAYER de la derniere passe, par chemin : c'est ce que le panneau et le
    /// lancement liront pour savoir qu'un jeu est MULTIPLAYER, a quel niveau et avec quel coeur.
    /// </summary>
    public IReadOnlyList<MultiplayerInstalledGame> Games { get; private set; } = [];

    private bool Visible => _options.CurrentValue.NelfePlay is { Enabled: true } np && _profil.Visible(np);

    /// <summary>
    /// Les jeux MULTIPLAYER de la borne, calcules tout de suite s'ils ne le sont pas encore : juste apres le
    /// demarrage de l'API, la premiere passe n'arrive qu'au bout d'une minute, et l'appui long repondait « pas un
    /// jeu de la collection » (vu le 22/10). Le calcul ne touche ni a la collection d'ES ni aux themes.
    /// </summary>
    public IReadOnlyList<MultiplayerInstalledGame> JeuxConnus()
    {
        if (Games.Count > 0 || !Visible || _calculFini)
        {
            return Games;
        }

        var catalogue = _store.Lire(out _);
        if (catalogue is null)
        {
            return Games;
        }

        // LE CALCUL NE BLOQUE PLUS LE PANNEAU (30/10/2026, 3 min sans aucun panneau apres un demarrage de l'API, joue dans
        // l'appui long lui-meme). La derniere passe repart du disque ; sinon le calcul tourne a cote, et on ne l'attend qu'un
        // instant : un jeu pas encore connu vaut mieux que des panneaux figes.
        var repris = Reprendre(catalogue);
        if (repris.Count > 0)
        {
            Games = repris;
            return Games;
        }

        Task<IReadOnlyList<MultiplayerInstalledGame>> calcul;
        lock (_verrouDuCalcul)
        {
            calcul = _calcul ??= Task.Run(() => Intersecter(catalogue));
        }

        try
        {
            if (calcul.Wait(AttenteDuCalcul))
            {
                _calculFini = true;
                if (Games.Count == 0)
                {
                    Games = calcul.Result;
                }
            }
        }
        catch (AggregateException ex)
        {
            _calculFini = true;
            _logger?.LogWarning(ex, "Collection MULTIPLAYER : calcul des jeux en echec");
        }

        return Games;
    }

    /// <summary>La liste de la derniere passe : le jeu, son fichier, sa cle de contenu. Rien qui demande de relire une ROM.</summary>
    private sealed record JeuDeLaTrace(string Id, string Chemin, string Cle);

    private void GarderLaTrace(IReadOnlyList<MultiplayerInstalledGame> jeux)
    {
        if (FichierDesJeux is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FichierDesJeux)!);
            File.WriteAllText(FichierDesJeux, System.Text.Json.JsonSerializer.Serialize(
                jeux.Select(jeu => new JeuDeLaTrace(jeu.Game.Id, jeu.Path, jeu.ContentKey)).ToList()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Collection MULTIPLAYER : liste non gardee");
        }
    }

    /// <summary>
    /// La derniere passe, relue du disque sans mesurer une seule ROM. Elle se reverifie sur ce qui se voit tout de suite (le
    /// jeu au catalogue, son fichier, son coeur) ; la passe suivante reste juge de son contenu.
    /// </summary>
    private List<MultiplayerInstalledGame> Reprendre(MultiplayerCatalogue catalogue)
    {
        var retenus = new List<MultiplayerInstalledGame>();
        if (FichierDesJeux is null || !File.Exists(FichierDesJeux))
        {
            return retenus;
        }

        try
        {
            foreach (var trace in System.Text.Json.JsonSerializer.Deserialize<List<JeuDeLaTrace>>(File.ReadAllText(FichierDesJeux)) ?? [])
            {
                var jeu = catalogue.Games.FirstOrDefault(entree => entree.Id == trace.Id);
                if (jeu is null || !(File.Exists(trace.Chemin) || RetroBat.Api.Media.ContenuDuDossierGame.Fichier(trace.Chemin) is not null))
                {
                    continue;
                }

                var coeur = catalogue.CoreOf(jeu);
                if (_coeurPose(coeur?.Core) && jeu.AdmisPar(VersionDeLApi))
                {
                    retenus.Add(new MultiplayerInstalledGame(jeu.PourLeContenu(trace.Cle), trace.Chemin, coeur, trace.Cle));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger?.LogDebug(ex, "Collection MULTIPLAYER : liste gardee illisible");
            retenus.Clear();
        }

        return retenus;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _derniereVisibilite = Visible;
        // Couper l'option fait disparaitre la collection tout de suite, pas au tic suivant.
        _abonnementReglages = _settingsChangeBus?.Subscribe(async (_, token) =>
        {
            if (Visible == _derniereVisibilite)
            {
                return;
            }

            _derniereVisibilite = Visible;
            await SynchroniserAsync("option", token);
        });

        // Comme World Scoring : rien ne bouge pendant une partie, la passe suit donc la fin de partie.
        _abonnementBus = _bus?.Subscribe<EventEnvelope>(e =>
        {
            if (!string.Equals(e.Type, "ui.game.ended", StringComparison.Ordinal))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
                    await SynchroniserAsync("fin de partie", stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Collection MULTIPLAYER : passe de fin de partie en echec");
                }
            }, stoppingToken);
        });

        try
        {
            await Task.Delay(PremierDelai, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await SynchroniserAsync("periodique", stoppingToken);
                await Task.Delay(Periode, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _abonnementReglages?.Dispose();
            _abonnementBus?.Dispose();
        }
    }

    /// <summary>
    /// LE CATALOGUE QUI MANQUE SE RATTRAPE TOUT DE SUITE (25/10), comme la definition en retard de World Scoring : une
    /// borne ne relit le Data Pack qu'a son demarrage puis toutes les 24 h. Une installation neuve, synchronisee d'abord par
    /// une version qui ne suivait pas « multiplayer », restait sans collection jusqu'au lendemain. Au plus une fois toutes
    /// les 4 minutes (<see cref="NelfePlayScoringCollectionSyncService.RattrapageAutorise"/>). Vrai si des fichiers sont arrives.
    /// </summary>
    private async Task<bool> RattraperLeDataPackAsync(string? erreur, string declencheur, CancellationToken cancellationToken)
    {
        if (_dataPack is null || !_options.CurrentValue.DataPack.Enabled)
        {
            return false;
        }

        var maintenant = DateTime.UtcNow;
        if (!NelfePlayScoringCollectionSyncService.RattrapageAutorise(_dernierRattrapageUtc, maintenant))
        {
            return false;
        }

        _dernierRattrapageUtc = maintenant;
        _logger?.LogInformation("Collection MULTIPLAYER : {Erreur}, synchronisation du Data Pack ({Declencheur})", erreur, declencheur);
        try
        {
            var bilan = await _dataPack.SyncNowAsync(cancellationToken).ConfigureAwait(false);
            return bilan.Added + bilan.Updated > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Collection MULTIPLAYER : rattrapage du Data Pack en echec");
            return false;
        }
    }

    /// <summary>Une passe : catalogue, inventaire, intersection, ecriture.</summary>
    public async Task<MultiplayerCollectionStatus> SynchroniserAsync(string declencheur, CancellationToken cancellationToken)
    {
        if (!await _porte.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken))
        {
            return _statut;
        }

        try
        {
            if (!Visible)
            {
                return _statut = Desactiver();
            }

            // Pendant une partie, rien ne doit bouger devant le joueur.
            if (_emulateurTourne())
            {
                return _statut;
            }

            var catalogue = _store.Lire(out var erreur);
            // Comme World Scoring pour un .MEM en retard : le catalogue qui manque se demande au Data Pack tout de suite,
            // puis la passe continue avec lui (25/10, borne neuve : « catalogue absent » jusqu'a la synchro du lendemain).
            if (catalogue == null && await RattraperLeDataPackAsync(erreur, declencheur, cancellationToken).ConfigureAwait(false))
            {
                catalogue = _store.Lire(out erreur);
            }

            if (catalogue == null)
            {
                // Un catalogue absent ou refuse n'est pas une liste vide : la collection reste telle quelle.
                _logger?.LogInformation("Collection MULTIPLAYER inchangee : {Erreur} (declencheur {Declencheur})", erreur, declencheur);
                return _statut = _statut with { State = "stale", LastError = erreur, LastAttemptUtc = DateTime.UtcNow };
            }

            var jeux = Intersecter(catalogue);
            // Ce que la collection d'ES MONTRE peut etre un sous-ensemble de ce que la borne POSSEDE (Adventure : les versions de la langue de la
            // borne) ; Games garde tout ce qui est possede : une invitation ou une reprise vers une version cachee fonctionne toujours.
            var affichees = _profil.Affichees is { } filtre ? filtre(jeux) : jeux;
            var chemins = affichees.Select(jeu => jeu.Path).ToList();
            var resultat = _writer.Apply(_profil.Nom, chemins);
            var visuel = chemins.Count > 0 ? _assets.Install(_profil.Nom, _profil.Logo, FondFile) : _assets.Remove(_profil.Nom);
            if (visuel.Changed)
            {
                PhysicalMediaWebSocketProjectionService.InvalidateThemeArt();
            }

            Games = jeux;
            GarderLaTrace(jeux);
            LireLesPaquetsEnAttente(catalogue, cancellationToken);
            var inscrits = resultat.Changed || !_inscriptionsFaites ? InscrireLesJeuxInconnusDEs(affichees) : 0;
            if (resultat.Changed || visuel.Changed || inscrits > 0)
            {
                _logger?.LogInformation(
                    "Collection MULTIPLAYER : {Entrees} jeux sur {Catalogue} au catalogue, revision {Revision}",
                    chemins.Count, catalogue.Games.Count, catalogue.Revision);
                // Une collection qui apparait, change ou disparait est un nouveau systeme pour ES.
                _runtimeState.TryRequestReloadGamesBypassingLastGameSelected(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8), silencieux: true);
            }

            var maintenant = DateTime.UtcNow;
            return _statut = new MultiplayerCollectionStatus(
                Enabled: true,
                State: "ok",
                Revision: catalogue.Revision,
                CatalogueGames: catalogue.Games.Count,
                LocalGames: chemins.Count,
                Missing: catalogue.Games.Where(jeu => jeux.All(local => local.Game.Id != jeu.Id)).Select(jeu => jeu.Id).ToList(),
                LastSuccessUtc: maintenant,
                LastAttemptUtc: maintenant,
                LastError: null);
        }
        catch (OperationCanceledException)
        {
            return _statut;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Collection MULTIPLAYER : passe interrompue");
            return _statut = _statut with { State = "stale", LastError = ex.GetType().Name, LastAttemptUtc = DateTime.UtcNow };
        }
        finally
        {
            _porte.Release();
        }
    }

    /// <summary>
    /// UN JEU DE LA COLLECTION DOIT EXISTER POUR EMULATIONSTATION (comme World Scoring, 26/09). Avec ParseGamelistOnly,
    /// ES ne charge que les jeux que leur gamelist nomme, et n'affiche dans une collection que les jeux qu'il a charges :
    /// Mario Kart: Super Circuit manquait a la collection (23/10), le catalogue preferant la version USA quand la gamelist
    /// ne nommait que l'europeenne. Chaque jeu retenu y est inscrit s'il n'y est pas ; a la premiere passe et quand la
    /// collection change, pas a chaque tic : une gamelist d'arcade se relit cher.
    /// </summary>
    private int InscrireLesJeuxInconnusDEs(IReadOnlyList<MultiplayerInstalledGame> jeux)
    {
        _inscriptionsFaites = true;
        if (Declarer is null || jeux.Count == 0)
        {
            return 0;
        }

        var total = 0;
        foreach (var systeme in jeux.GroupBy(jeu => Path.GetFileName(Path.GetDirectoryName(jeu.Path)) ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            if (systeme.Key.Length == 0)
            {
                continue;
            }

            var entrees = systeme
                .Select(jeu => (jeu.Path, GamelistIdentity.DeclaredName(systeme.Key, jeu.Game.Name, Path.GetFileNameWithoutExtension(jeu.Path)) ?? jeu.Game.Name))
                .ToList();
            try
            {
                total += Declarer(systeme.Key, entrees);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
            {
                _logger?.LogWarning(ex, "Collection MULTIPLAYER : gamelist de {Systeme} non completee", systeme.Key);
            }
        }

        if (total > 0)
        {
            _logger?.LogInformation("Collection MULTIPLAYER : {Nombre} jeu(x) inscrit(s) dans leur gamelist pour qu'EmulationStation les charge", total);
        }

        return total;
    }

    private MultiplayerCollectionStatus Desactiver()
    {
        Games = [];
        var resultat = _writer.Remove(_profil.Nom);
        if (_assets.Remove(_profil.Nom).Changed)
        {
            PhysicalMediaWebSocketProjectionService.InvalidateThemeArt();
        }

        if (resultat.Changed)
        {
            _logger?.LogInformation("Collection MULTIPLAYER retiree (option coupee)");
            _runtimeState.TryRequestReloadGamesBypassingLastGameSelected(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8), silencieux: true);
        }

        return MultiplayerCollectionStatus.Initial with { Enabled = false, State = "disabled" };
    }

    /// <summary>
    /// Un fichier par jeu du catalogue que la borne possede, dans l'ordre du catalogue. Le jeu d'un coeur que NelfePlay livre
    /// (NGP Link, mGBA Splitscreen) attend que ce coeur soit pose : sans lui, RetroArch ne lancerait rien.
    /// </summary>
    /// <summary>La version de cette API, pour <see cref="MultiplayerGame.MinApi"/> (« 1.9.97 », sans le suffixe de build).</summary>
    internal Version VersionDeLApi { get; set; } =
        Version.TryParse(ApiExposeVersion.Current.Split('+')[0], out var version) ? version : new Version(0, 0);

    internal IReadOnlyList<MultiplayerInstalledGame> Intersecter(MultiplayerCatalogue catalogue)
    {
        var inventaires = new Dictionary<string, IReadOnlyList<InstalledGame>>(StringComparer.OrdinalIgnoreCase);
        var retenus = new List<MultiplayerInstalledGame>();
        foreach (var jeu in catalogue.Games)
        {
            var coeur = catalogue.CoreOf(jeu);
            if (!_coeurPose(coeur?.Core) || !jeu.AdmisPar(VersionDeLApi))
            {
                continue;
            }

            string? chemin;
            string? cle;
            if (jeu.EstArcade)
            {
                chemin = TrouverSet(jeu.Set!);
                cle = jeu.Set!;
            }
            else
            {
                if (!inventaires.TryGetValue(jeu.System, out var inventaire))
                {
                    // Le chemin et le md5 suffisent ici : le groupe de score couterait deux minutes a chaque demarrage.
                    inventaires[jeu.System] = inventaire = _catalog.Enumerate(SystemesDuContenu(jeu.System), avecGroupe: false);
                }

                if (_profil.ToutesLesVersions)
                {
                    // NELFEPLAY ADVENTURE (26/11, decision du user : toutes les versions localisees) : chaque version du jeu que la borne
                    // possede est une entree, dans l'ordre de preference du catalogue. Deux fichiers au meme contenu n'en font qu'une.
                    foreach (var (cheminDeLaVersion, cleDeLaVersion) in TrouverTousLesContenus(jeu.Content!, inventaire))
                    {
                        retenus.Add(new MultiplayerInstalledGame(jeu.PourLeContenu(cleDeLaVersion), cheminDeLaVersion, coeur, cleDeLaVersion));
                    }

                    continue;
                }

                (chemin, cle) = TrouverContenu(jeu.Content!, inventaire);
            }

            if (chemin != null && cle != null)
            {
                // La fin de CE contenu (une fin par contenu, v1.1 §7, n° 9) : la session, le panneau et le guet n'en voient pas d'autre.
                retenus.Add(new MultiplayerInstalledGame(jeu.PourLeContenu(cle), chemin, coeur, cle));
            }
        }

        return retenus;
    }

    /// <summary>
    /// Les paquets du gestionnaire de ROM d'un systeme console du catalogue, pas encore lus : leur lecture part en arriere-plan
    /// (aucune partie ne tourne), puis la collection se refait avec les jeux qu'elle a reconnus.
    /// </summary>
    private void LireLesPaquetsEnAttente(MultiplayerCatalogue catalogue, CancellationToken cancellationToken)
    {
        if (_paquets is null)
        {
            return;
        }

        // Les cartouches seulement : un paquet de disques (PSP, 29/10) se compte en dizaines de Go, et ce lecteur l'extrairait
        // en entier pour en reconnaitre un seul jeu.
        var systemes = catalogue.Games.Where(j => !j.EstArcade && SystemeACartouches(j)).Select(j => j.System).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_paquets.ALire(systemes).Count == 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (await _paquets.LireAsync(systemes, _emulateurTourne, cancellationToken).ConfigureAwait(false))
                {
                    await SynchroniserAsync("paquets lus", cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Collection MULTIPLAYER : lecture des paquets du gestionnaire de ROM en echec");
            }
        }, cancellationToken);
    }

    private const string SuffixeADeux = "2players";

    /// <summary>
    /// Les systemes ou chercher un jeu console : le sien, puis, pour un systeme « a deux » de RetroBat (gbc2players,
    /// gb2players), le systeme de base, ou le user range aussi ses cartouches (28/10 : Super Mario Bros. Deluxe, deplace de
    /// gbc2players vers gbc, sortait de la collection). Pur.
    /// </summary>
    internal static IReadOnlyList<string> SystemesDuContenu(string systeme)
        => systeme.Length > SuffixeADeux.Length && systeme.EndsWith(SuffixeADeux, StringComparison.OrdinalIgnoreCase)
            ? [systeme, systeme[..^SuffixeADeux.Length]]
            : [systeme];

    /// <summary>
    /// Le systeme donne au lanceur : celui du dossier de la ROM (fbneo ou mame pour l'arcade), sauf pour un systeme « a
    /// deux » du catalogue : le lanceur de RetroBat ne branche le cable de TGBDual qu'en gb2players et gbc2players (en gbc,
    /// il pose tgbdual_gblink_enable = disabled), ou que soit rangee la cartouche. Pur.
    /// </summary>
    internal static string SystemeDuLancement(string systemeDuCatalogue, string systemeDuDossier)
        => SystemesDuContenu(systemeDuCatalogue).Count > 1
           && SystemesDuContenu(systemeDuCatalogue).Contains(systemeDuDossier, StringComparer.OrdinalIgnoreCase)
            ? systemeDuCatalogue
            : systemeDuDossier;

    private string? TrouverSet(string set)
    {
        foreach (var dossier in DossiersArcade)
        {
            foreach (var extension in ExtensionsArcade)
            {
                var chemin = Path.Combine(_romsRoot, dossier, set + extension);
                if (File.Exists(chemin))
                {
                    return chemin;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Le dump installe dont le CONTENU est accepte, dans l'ordre de preference du catalogue (la
    /// version USA avant celle qui demande sa langue au demarrage). Le md5 de la gamelist suffit
    /// quand il correspond ; sinon le contenu est mesure, mais seulement pour un fichier qui passe
    /// le prefiltre : on ne hache pas un dossier de deux mille cartouches a chaque passe.
    /// </summary>
    private (string? Chemin, string? Md5) TrouverContenu(MultiplayerContent contenu, IReadOnlyList<InstalledGame> inventaire)
    {
        var trouves = ContenusTrouves(contenu, inventaire);
        foreach (var prefere in contenu.Md5)
        {
            if (trouves.TryGetValue(prefere, out var chemin))
            {
                return (chemin, prefere);
            }
        }

        return (null, null);
    }

    /// <summary>Tous les contenus du catalogue que la borne possede, dans l'ordre de preference du catalogue (un fichier par contenu).</summary>
    private IReadOnlyList<(string Chemin, string Md5)> TrouverTousLesContenus(MultiplayerContent contenu, IReadOnlyList<InstalledGame> inventaire)
    {
        var trouves = ContenusTrouves(contenu, inventaire);
        return contenu.Md5.Distinct(StringComparer.OrdinalIgnoreCase).Where(trouves.ContainsKey).Select(md5 => (trouves[md5], md5)).ToList();
    }

    private Dictionary<string, string> ContenusTrouves(MultiplayerContent contenu, IReadOnlyList<InstalledGame> inventaire)
    {
        var md5 = contenu.Md5.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var trouves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var installe in inventaire)
        {
            if (installe.Md5 is { Length: > 0 } declare && md5.Contains(declare))
            {
                trouves.TryAdd(declare, installe.AbsolutePath);
            }
        }

        foreach (var installe in inventaire)
        {
            if (trouves.Count == md5.Count)
            {
                break;
            }

            // Un fichier d'attente du gestionnaire de ROM : son contenu est celui du paquet, deja lu (26/10).
            if (_paquets?.Md5DuTemoin(installe.AbsolutePath) is { } duPaquet)
            {
                if (md5.Contains(duPaquet))
                {
                    trouves.TryAdd(duPaquet, installe.AbsolutePath);
                }

                continue;
            }

            // Un dossier « .game » (Diablo) : le contenu est le fichier qu'il contient, le jeu reste le dossier.
            var aMesurer = RetroBat.Api.Media.ContenuDuDossierGame.Contenu(installe.AbsolutePath);
            if (PassePrefiltre(aMesurer, contenu) && _md5DuContenu(aMesurer) is { } mesure && md5.Contains(mesure))
            {
                trouves.TryAdd(mesure, installe.AbsolutePath);
            }
        }

        return trouves;
    }

    /// <summary>Un jeu sur cartouche : tous ses contenus connus tiennent sous le plafond d'une cartouche (64 Mo).</summary>
    internal static bool SystemeACartouches(MultiplayerGame jeu) => (jeu.Content?.Size ?? []).All(taille => taille <= PlafondCartouche);

    private const long PlafondCartouche = 64L * 1024 * 1024;

    internal static bool PassePrefiltre(string chemin, MultiplayerContent contenu)
    {
        var (crc, taille) = Prefiltre(chemin);
        if (taille <= 0 || taille > PlafondContenu)
        {
            return false;
        }

        if (crc != null)
        {
            return contenu.Crc.Count == 0 || contenu.Crc.Contains(crc, StringComparer.OrdinalIgnoreCase);
        }

        return contenu.Size.Count == 0 || contenu.Size.Contains(taille);
    }

    /// <summary>
    /// Ce qu'on sait d'un fichier sans le lire en entier : pour un zip, le CRC et la taille de son
    /// entree unique, ecrits dans son repertoire central ; pour un fichier nu, sa taille.
    /// </summary>
    private static (string? Crc, long Taille) Prefiltre(string chemin)
    {
        try
        {
            var info = new FileInfo(chemin);
            if (!info.Exists)
            {
                return (null, 0);
            }

            var cle = info.FullName + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
            if (Prefiltres.TryGetValue(cle, out var connu))
            {
                return connu;
            }

            (string? Crc, long Taille) resultat = (null, info.Length);
            if (string.Equals(info.Extension, ".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(info.FullName);
                var fichiers = zip.Entries.Where(entree => entree.Length > 0).ToList();
                // Plusieurs fichiers : ce n'est pas une cartouche zippee, le md5 du contenu n'existe pas.
                resultat = fichiers.Count == 1 ? (fichiers[0].Crc32.ToString("x8"), fichiers[0].Length) : (null, 0);
            }

            Prefiltres[cle] = resultat;
            return resultat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (null, 0);
        }
    }
}

/// <summary>
/// Un jeu du catalogue, le fichier qui le porte sur cette borne, son coeur, et la cle de contenu
/// que la plateforme compare (le set en arcade, le md5 en console) : une gameroom ne reunit que la meme.
/// </summary>
public sealed record MultiplayerInstalledGame(MultiplayerGame Game, string Path, MultiplayerCore? Core, string ContentKey)
{
    /// <summary>
    /// Le FICHIER du jeu : celui que le lanceur charge (<c>-rom</c>), que le netplay empreinte et que le coeur lit. C'est
    /// <see cref="Path"/> pour une ROM ordinaire ; pour un jeu en dossier « .game » (Diablo), le fichier de contenu du dossier
    /// (<c>DIABDAT.MPQ</c>), alors que <see cref="Path"/> reste le dossier qu'EmulationStation connait (collection, gamelist).
    /// </summary>
    public string Fichier => RetroBat.Api.Media.ContenuDuDossierGame.Contenu(Path);

    /// <summary>Le panneau propose les choix du niveau NelfePlay quand un depart pret existe pour ce contenu.</summary>
    public bool ChoixOuverts => Game.EstNelfePlay && Game.Choices is { Count: > 0 } && Game.ADesDepartsPour(ContentKey, EmpreinteDuCoeur());

    /// <summary>
    /// DEUX JEUX D'ETATS (22/11) : l'empreinte de la dll du coeur installe, lue seulement quand le jeu a des etats propres a un
    /// coeur (le fichier fait 60 Mo ; l'empreinte est memorisee tant qu'il ne change pas). Null sinon : tout etat vaut.
    /// </summary>
    internal string? EmpreinteDuCoeur()
        => Game.ADesEtatsParCoeur ? RetroBat.Api.Speedrun.EtatsParCoeur.EmpreinteDuCoeurInstalle(Core?.Core) : null;

    /// <summary>Le depart pret d'une partie a <paramref name="joueurs"/> sur ce contenu ; null : elle se joue en classique.</summary>
    public MultiplayerStart? DepartPour(int joueurs) => Game.EstNelfePlay ? Game.DepartPour(joueurs, ContentKey, EmpreinteDuCoeur()) : null;

    /// <summary>Le depart par place d'une partie a <paramref name="joueurs"/> sur ce contenu, ou null.</summary>
    public MultiplayerCoreStart? DepartDuCoeurPour(int joueurs) => Game.CoreStart is { } depart && depart.VautPour(joueurs, ContentKey) ? depart : null;
}

public sealed record MultiplayerCollectionStatus(
    bool Enabled,
    string State,
    string? Revision,
    int CatalogueGames,
    int LocalGames,
    IReadOnlyList<string> Missing,
    DateTime? LastSuccessUtc,
    DateTime? LastAttemptUtc,
    string? LastError)
{
    public static MultiplayerCollectionStatus Initial => new(true, "pending", null, 0, 0, [], null, null, null);
}

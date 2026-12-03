using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// Un coeur que NelfePlay compile et livre lui-meme : son systeme d'EmulationStation, son nom de coeur, ses bibliotheques
/// (la premiere est le coeur, les suivantes vont a cote d'elle) et sa fiche <c>.info</c>.
/// </summary>
public sealed record MultiplayerCoeurLivre(string Systeme, string Nom, IReadOnlyList<string> Bibliotheques, string Fiche, string Ajout,
    IReadOnlyList<string>? AutresSystemes = null, IReadOnlyList<string>? Annexes = null, bool AjouterLibretro = false,
    string? ArchiveDAssets = null, string? DossierDesAssets = null)
{
    /// <summary>Ou outils.json depose chaque fichier, relatif au dossier d'APIExpose.</summary>
    public IEnumerable<string> CheminsDesOutils => Bibliotheques.Append(Fiche).Concat(Annexes ?? []).Select(fichier => "tools/cores/" + fichier);

    /// <summary>Les systemes d'EmulationStation qui recoivent ce coeur (TGBDual Multi : gb2players et gbc2players).</summary>
    public IEnumerable<string> SesSystemes => (AutresSystemes ?? []).Prepend(Systeme);

    /// <summary>
    /// Le dossier des assets du coeur chez RetroBat (<c>bios/devilutionx/assets</c>), ou null : un coeur sans assets. Il se remplit
    /// depuis <see cref="ArchiveDAssets"/>, livree par le meme outils.json que le coeur (la meme compilation, jamais un decalage).
    /// </summary>
    public string? DossierDesAssetsChezRetroBat
        => DossierDesAssets is { Length: > 0 } dossier ? Path.Combine(RetroBatPaths.RetroBatRoot, dossier.Replace('/', Path.DirectorySeparatorChar)) : null;
}

/// <summary>
/// LES COEURS DE MULTIPLAYER SUR CHAQUE BORNE (CDC MULTIPLAYER 00quater.9, point 2 ; 23/10, NGPC le 25/10). Certains jeux se
/// jouent a plusieurs dans un seul coeur que NelfePlay compile : mGBA Splitscreen (2 a 4 GBA reliees) et NGP Link (deux Neo
/// Geo Pocket reliees par le cable, Card Fighters' Clash). D'autres demandent un coeur corrige : FBNeo Multi 32 (27/10).
/// Ni RetroBat ni le serveur de libretro ne les distribuent : ils arrivent par outils.json dans <c>tools/cores/</c>, et ce
/// service les pose chez RetroArch.
///
/// Pour chaque coeur, chaque fichier est repris s'il manque ou differe : ses bibliotheques (dans <c>cores/</c>, ou
/// <c>cores_real/</c> si le wrapper y range deja le vrai coeur ; les suivantes a cote de la premiere), sa fiche <c>.info</c> (son <c>systemid</c> evite le plantage de GET_STATUS sous RetroArch 1.22.2), et
/// <c>es_systems_nelfeplay.cfg</c>, qui ajoute chaque coeur a son systeme d'EmulationStation sans toucher au fichier de
/// RetroBat. Seulement quand la collection MULTIPLAYER est affichee, et jamais pendant une partie : un coeur charge ne se
/// remplace pas.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class MultiplayerCoeursService : BackgroundService
{
    /// <summary>Le seul coeur qui a une table de verrous (choix tenus, roulement, verrous du depart).</summary>
    public const string MgbaSplitscreen = "mgba_splitscreen";

    public static readonly IReadOnlyList<MultiplayerCoeurLivre> Coeurs =
    [
        new("gba", MgbaSplitscreen, ["mgba_splitscreen_libretro.dll"], "mgba_splitscreen_libretro.info",
            "le coeur libretro mgba_splitscreen (2 a 4 GBA reliees dans un seul coeur, pour le netplay de MULTIPLAYER), en "
            + "dernier : mgba reste le coeur des parties solo"),
        // NGP LINK (25/10) : deux copies du moteur Beetle NGP liees dans le meme fichier, chacune avec ses variables.
        new("ngpc", "mednafen_ngp_link", ["mednafen_ngp_link_libretro.dll"], "mednafen_ngp_link_libretro.info",
            "le coeur libretro mednafen_ngp_link (deux Neo Geo Pocket reliees par le cable dans un seul coeur, pour le netplay "
            + "de MULTIPLAYER), en dernier : mednafen_ngp reste le coeur des parties solo"),
        // FBNEO MULTI 32 (27/10) : FBNeo mettait dans ses etats les adresses de la puce son MultiPCM, propres au processus ;
        // l'invite d'un netplay plantait des le premier son (Title Fight, Hard Dunk, OutRunners, Stadium Cross). Cette
        // compilation les reconstruit au chargement (finalburnneo/FBNeo#2838). Un coeur a part : fbneo_libretro.dll garde
        // l'empreinte que le scoring certifie. Sa licence (non commerciale) le suit, a cote de lui.
        new("fbneo", "fbneo_multi32", ["fbneo_multi32_libretro.dll", "fbneo_multi32_license.txt"], "fbneo_multi32_libretro.info",
            "le coeur libretro fbneo_multi32 (FBNeo aux etats portables, pour le netplay des jeux Sega Multi 32 de "
            + "MULTIPLAYER), en dernier : fbneo reste le coeur des parties solo"),
        // PPSSPP NETPLAY (29/10, coeur remplace en 1.9.201 le 19/11) : le multijoueur ad hoc de la PSP par le netplay de
        // RetroArch. Depuis la 1.9.201 : branche nelfeplay-netpacket-resume du fork (Nelfe80/ppsspp, coeur 579eee2784), sur le
        // transport Netpacket propose en amont (PR hrydgard/ppsspp #23107, en brouillon) ; les points de reprise (enveloppes
        // NLFPSSP1 du depart par place, liees au binaire, a l'ISO et a 4 options) sont propres au fork. Un etat de depart ne
        // vaut que pour CE binaire. Un coeur a part : le PPSSPP de RetroBat reste celui des parties solo. Sa licence (GPL,
        // avec l'adresse des sources) le suit, a cote de lui.
        new("psp", "ppsspp_netplay", ["ppsspp_netplay_libretro.dll", "ppsspp_netplay_license.txt"], "ppsspp_netplay_libretro.info",
            "le coeur libretro ppsspp_netplay (PPSSPP au multijoueur ad hoc par le netplay de RetroArch, pour MULTIPLAYER), "
            + "en dernier : ppsspp reste le coeur des parties solo"),
        // TGBDUAL MULTI (CDC Classements v1.1 §4, 29/10) : TGBDual qui declare la carte memoire des DEUX Game Boy (la seconde a
        // +0x10000000, comme mGBA Splitscreen) ; celui de RetroBat n'expose que la premiere, et la fin ou les statistiques de
        // la seconde ne se lisaient pas (MGS Ghost Babel, Faceball 2000). Memes images, memes etats, meme netplay. Un coeur a
        // part : tgbdual_libretro.dll reste celui des parties solo. Sa licence (GPL v2) le suit, a cote de lui.
        new("gb2players", "tgbdual_multi", ["tgbdual_multi_libretro.dll", "tgbdual_multi_license.txt"], "tgbdual_multi_libretro.info",
            "le coeur libretro tgbdual_multi (deux Game Boy reliees dont la memoire se lit, pour MULTIPLAYER), en dernier : "
            + "tgbdual reste le coeur des parties solo", ["gbc2players"]),
        // FCEUMM GHOSTS (MASS RUN, 04/11) : le coeur hote des fantomes et de MASS RUN ; il charge le fceumm de la borne pour la
        // partie du joueur (inchange) et dessine les autres coureurs. Jamais classe (NelfePlayScoringReporter).
        new("nes", "fceumm_ghosts", ["fceumm_ghosts_libretro.dll"], "fceumm_ghosts_libretro.info",
            "le coeur libretro fceumm_ghosts (fantomes et MASS RUN de NelfePlay), en dernier : fceumm reste le coeur des parties "
            + "solo"),
        new("snes", "snes9x_ghosts", ["snes9x_ghosts_libretro.dll"], "snes9x_ghosts_libretro.info",
            "le coeur libretro snes9x_ghosts (fantomes des speedruns de NelfePlay), en dernier : snes9x reste le coeur des parties "
            + "solo"),
        new("megadrive", "genesis_plus_gx_ghosts", ["genesis_plus_gx_ghosts_libretro.dll"], "genesis_plus_gx_ghosts_libretro.info",
            "le coeur libretro genesis_plus_gx_ghosts (fantomes des speedruns de NelfePlay), en dernier : genesis_plus_gx reste le "
            + "coeur des parties solo"),
        // FBNEO GHOSTS (26/11, mode TRAINING des shmups d'arcade) : UNE seule DLL, notre FBNeo patche et le code des fantomes ;
        // le joueur joue dessus et les fantomes tournent sur des copies d'elle-meme (plus de fbneo_fantome ni de fbneo officiel
        // requis a cote). Jamais classe : le lancement TRAINING part sous l'origine speedrun d'un point d'entrainement.
        new("fbneo", "fbneo_ghosts", ["fbneo_ghosts_libretro.dll"], "fbneo_ghosts_libretro.info",
            "le coeur libretro fbneo_ghosts (fantomes du mode TRAINING des shmups d'arcade de NelfePlay), en dernier : fbneo reste "
            + "le coeur des parties"),
        // GENESIS PLUS GX NELFELINK (28/11, Extend Mode) : Genesis Plus GX qui relie plusieurs Mega Drive dans un seul coeur
        // (une vue par place), pour les ROMs derivees par un patch (Dune II Multiplayer). Un coeur a part : genesis_plus_gx reste
        // celui des parties solo. La ROM qu'il joue n'est jamais livree : ExtendRomsService la derive de celle du joueur.
        new("megadrive", "genesis_plus_gx_nelfelink", ["genesis_plus_gx_nelfelink_libretro.dll"], "genesis_plus_gx_nelfelink_libretro.info",
            "le coeur libretro genesis_plus_gx_nelfelink (plusieurs Mega Drive reliees dans un seul coeur, pour les ROMs derivees "
            + "de l'Extend Mode), en dernier : genesis_plus_gx reste le coeur des parties solo"),
        // DEVILUTIONX NELFEPLAY (03/12, Diablo a 2 a 4 bornes, MULTIPLAYER et ADVENTURE) : le fork du user de DevilutionX en coeur libretro
        // (nelfeplay.5). Licence Sustainable Use : livre GRATUITEMENT, jamais dans une offre payante ; le texte de licence, l'avis de
        // modification et les notices tierces sont dans le fichier a cote de la dll, les sources sont jointes a la release. Les
        // 155 assets (11 Mo) viennent dans la meme release et se posent sous bios/devilutionx/assets (MultiplayerAssetsDuCoeur) : un
        // coeur sans ses assets de la meme compilation ne demarre pas, il n'est donc « pose » qu'avec eux. Le systeme d'ES
        // `devilutionx` n'a que l'exe autonome de RetroBat : on lui AJOUTE l'emulateur libretro, en dernier (l'exe reste le
        // choix par defaut du joueur hors NelfePlay). Le jeu du joueur n'est jamais livre (DIABDAT.MPQ).
        new("devilutionx", "devilutionx_nelfeplay", ["devilutionx_nelfeplay_libretro.dll", "devilutionx_nelfeplay_license.txt"],
            "devilutionx_nelfeplay_libretro.info",
            "le coeur libretro devilutionx_nelfeplay (Diablo a 2 a 4 bornes par le netplay de RetroArch, pour MULTIPLAYER et ADVENTURE), "
            + "en dernier : l'exe autonome devilutionx de RetroBat reste le choix par defaut hors NelfePlay",
            Annexes: [DevilutionxAssets], AjouterLibretro: true, ArchiveDAssets: DevilutionxAssets, DossierDesAssets: "bios/devilutionx/assets"),
    ];

    /// <summary>L'archive des assets du coeur Diablo (zip, avec son manifeste SHA256SUMS), livree par outils.json avec la dll.</summary>
    public const string DevilutionxAssets = "devilutionx_nelfeplay_assets.zip";

    /// <summary>Le coeur Diablo : le seul dont le jeu se range en dossier « .game » et qui garde l'identite du joueur (player.ini).</summary>
    public const string DevilutionxNelfePlay = "devilutionx_nelfeplay";

    public const string FichierEs = "es_systems_nelfeplay.cfg";

    private static readonly TimeSpan PremierDelai = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Periode = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Tant qu'un coeur livre n'est pas pose, la passe suivante vient vite (27/10 : fbneo_multi32, 66 Mo, arrivait apres la
    /// premiere passe, et ses jeux restaient caches une demi-heure).
    /// </summary>
    private static readonly TimeSpan PeriodeEnAttente = TimeSpan.FromMinutes(2);

    internal static TimeSpan ProchainePasse(bool toutEstPose) => toutEstPose ? Periode : PeriodeEnAttente;

    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly RetroArchWrapperDeploymentService _wrapper;
    private readonly IEventBus? _bus;
    private readonly ILogger<MultiplayerCoeursService>? _logger;
    private readonly SemaphoreSlim _porte = new(1, 1);
    private IDisposable? _abonnement;

    public MultiplayerCoeursService(IOptionsMonitor<ApiExposeOptions> options, RetroArchWrapperDeploymentService wrapper,
        IEventBus? bus = null, ILogger<MultiplayerCoeursService>? logger = null)
    {
        _options = options;
        _wrapper = wrapper;
        _bus = bus;
        _logger = logger;
    }

    private bool Visible => _options.CurrentValue.NelfePlay is { Enabled: true, ShowMultiplayerCollection: true };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Un coeur remis pendant une partie se pose apres elle.
        _abonnement = _bus?.Subscribe<EventEnvelope>(e =>
        {
            if (!string.Equals(e.Type, "ui.game.ended", StringComparison.Ordinal))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken).ConfigureAwait(false);
                    await VerifierAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }, stoppingToken);
        });

        try
        {
            await Task.Delay(PremierDelai, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await VerifierAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(ProchainePasse(Coeurs.All(c => EstPose(c.Nom, _options.CurrentValue))), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _abonnement?.Dispose();
        }
    }

    /// <summary>Une passe : rien a faire le plus souvent (quelques empreintes comparees).</summary>
    public async Task VerifierAsync(CancellationToken ct)
    {
        if (!Visible || !await _porte.WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (UnePartieTourne())
            {
                return;
            }

            var deploiement = _options.CurrentValue.RetroArchWrapperDeployment;
            var cores = CheminDeLaBorne(deploiement.CoresPath);
            var coresReal = CheminDeLaBorne(deploiement.RealCoresPath);
            var livres = new List<MultiplayerCoeurLivre>();
            var unCoeurAChange = false;
            foreach (var coeur in Coeurs)
            {
                var sources = coeur.CheminsDesOutils.Select(SourceDansLesOutils).ToList();
                if (!sources.All(File.Exists))
                {
                    continue;
                }

                livres.Add(coeur);
                var fiche = Path.Combine(Path.GetDirectoryName(cores) ?? cores, "info", coeur.Fiche);
                if (Poser(SourceDansLesOutils("tools/cores/" + coeur.Fiche), fiche))
                {
                    _logger?.LogInformation("MULTIPLAYER : fiche du coeur {Coeur} posee ({Chemin})", coeur.Nom, fiche);
                }

                var dossier = Path.GetDirectoryName(OuEstLeVraiCoeur(cores, coresReal, coeur.Bibliotheques[0]))!;
                foreach (var bibliotheque in coeur.Bibliotheques)
                {
                    var cible = Path.Combine(dossier, bibliotheque);
                    if (Poser(SourceDansLesOutils("tools/cores/" + bibliotheque), cible))
                    {
                        _logger?.LogInformation("MULTIPLAYER : {Bibliotheque} du coeur {Coeur} posee ({Chemin})", bibliotheque, coeur.Nom, cible);
                        unCoeurAChange = true;
                    }
                }

                // LES ASSETS DU COEUR (Diablo, 03/12) : l'archive livree avec lui se pose sous bios, verifiee fichier par fichier ;
                // une autre version (autre empreinte d'archive) refait le dossier en entier, sans reste de l'ancienne.
                if (coeur.ArchiveDAssets is { Length: > 0 } archive && coeur.DossierDesAssetsChezRetroBat is { } dossierDesAssets)
                {
                    try
                    {
                        var resultat = MultiplayerAssetsDuCoeur.Poser(SourceDansLesOutils("tools/cores/" + archive), dossierDesAssets);
                        if (resultat.Pose)
                        {
                            _logger?.LogInformation("MULTIPLAYER : assets du coeur {Coeur} poses ({Fichiers} fichiers, {Dossier})", coeur.Nom, resultat.Fichiers, dossierDesAssets);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                    {
                        // Archive refusee ou dossier tenu : l'ancien dossier reste, le coeur n'est pas dit pose, la passe suivante reessaie.
                        _logger?.LogWarning(ex, "MULTIPLAYER : assets du coeur {Coeur} non poses", coeur.Nom);
                    }
                }
            }

            if (unCoeurAChange)
            {
                // Le wrapper le relie (core_proxy) ou le range (cores_real) : la partie suivante passe par lui, comme les autres.
                await _wrapper.DeployAsync(dryRun: false, ct).ConfigureAwait(false);
            }

            var esSystems = Path.Combine(RetroBatPaths.EmulationStationConfigRoot, "es_systems.cfg");
            var esNelfePlay = Path.Combine(RetroBatPaths.EmulationStationConfigRoot, FichierEs);
            if (livres.Count > 0 && File.Exists(esSystems)
                && EsSystemsNelfePlay(await File.ReadAllTextAsync(esSystems, ct).ConfigureAwait(false), livres) is { } contenu
                && (!File.Exists(esNelfePlay) || await File.ReadAllTextAsync(esNelfePlay, ct).ConfigureAwait(false) != contenu))
            {
                EcrireAtomique(esNelfePlay, System.Text.Encoding.UTF8.GetBytes(contenu));
                _logger?.LogInformation("MULTIPLAYER : {Fichier} ecrit, EmulationStation connait {Coeurs} au prochain demarrage",
                    FichierEs, string.Join(", ", livres.SelectMany(c => c.SesSystemes.Select(s => s + "/" + c.Nom))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            // Un coeur ouvert, un dossier en lecture seule : la passe suivante reessaie.
            _logger?.LogDebug(ex, "MULTIPLAYER : coeurs pas poses cette fois");
        }
        finally
        {
            _porte.Release();
        }
    }

    private static string SourceDansLesOutils(string chemin)
        => Path.Combine(RetroBatPaths.PluginRoot, chemin.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>RetroArch, ou le lanceur de RetroBat, qui vit toute la partie et la precede.</summary>
    internal static bool UnePartieTourne()
    {
        if (EmulatorForeground.EmulateurTourne())
        {
            return true;
        }

        var lanceurs = System.Diagnostics.Process.GetProcessesByName("emulatorLauncher");
        foreach (var p in lanceurs)
        {
            p.Dispose();
        }

        return lanceurs.Length > 0;
    }

    /// <summary>
    /// Un coeur que NelfePlay livre est-il pose chez RetroArch (dans <c>cores/</c> ou <c>cores_real/</c>) ? Un autre coeur
    /// n'est pas juge ici : vrai. La collection MULTIPLAYER cache le jeu d'un coeur livre pas encore pose (25/10).
    /// </summary>
    public static bool EstPose(string? coeur, ApiExposeOptions options)
    {
        var livre = Coeurs.FirstOrDefault(c => string.Equals(c.Nom, coeur, StringComparison.OrdinalIgnoreCase));
        if (livre is null)
        {
            return true;
        }

        var deploiement = options.RetroArchWrapperDeployment;
        return File.Exists(OuEstLeVraiCoeur(CheminDeLaBorne(deploiement.CoresPath), CheminDeLaBorne(deploiement.RealCoresPath), livre.Bibliotheques[0]))
               // Un coeur a assets (Diablo) n'est pose qu'avec eux : sans, il ne demarre pas.
               && (livre.DossierDesAssetsChezRetroBat is not { } assets || MultiplayerAssetsDuCoeur.EstPose(assets));
    }

    private static string CheminDeLaBorne(string configure)
        => Path.IsPathRooted(configure)
            ? Path.GetFullPath(configure)
            : Path.GetFullPath(Path.Combine(RetroBatPaths.PluginRoot, configure));

    /// <summary>
    /// Le fichier du vrai coeur : dans <c>cores_real/</c> si l'ancien montage du wrapper l'y a deja range (<c>cores/</c> porte
    /// alors le wrapper, qu'on ne remplace pas), sinon dans <c>cores/</c>, d'ou le deploiement du wrapper le prend.
    /// </summary>
    internal static string OuEstLeVraiCoeur(string cores, string coresReal, string coeur)
        => File.Exists(Path.Combine(coresReal, coeur)) ? Path.Combine(coresReal, coeur) : Path.Combine(cores, coeur);

    /// <summary>Copie la source sur la cible si elle manque ou differe. Vrai quand la cible a change.</summary>
    internal static bool Poser(string source, string cible)
    {
        if (File.Exists(cible) && string.Equals(Empreinte(source), Empreinte(cible), StringComparison.Ordinal))
        {
            return false;
        }

        EcrireAtomique(cible, File.ReadAllBytes(source));
        return true;
    }

    private static string Empreinte(string chemin)
    {
        using var flux = File.OpenRead(chemin);
        return Convert.ToHexString(SHA256.HashData(flux));
    }

    private static void EcrireAtomique(string cible, byte[] octets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(cible)!);
        var temporaire = cible + ".nelfeplay-tmp";
        File.WriteAllBytes(temporaire, octets);
        File.Move(temporaire, cible, overwrite: true);
    }

    /// <summary>
    /// Le <c>es_systems_nelfeplay.cfg</c> tire des systemes de RetroBat : pour chaque coeur livre, les emulateurs de son
    /// systeme tels quels, et le coeur en dernier parmi les coeurs libretro (celui de RetroBat reste celui des parties solo).
    /// EmulationStation fusionne ce fichier, la balise <c>emulators</c> d'un systeme remplace la sienne ; la reprendre de
    /// RetroBat a chaque passe evite de masquer un emulateur qu'une mise a jour de RetroBat ajouterait. Un systeme absent ou
    /// sans libretro est saute ; null si aucun ne reste.
    /// </summary>
    internal static string? EsSystemsNelfePlay(string esSystemsDeRetroBat, IReadOnlyList<MultiplayerCoeurLivre> coeurs)
    {
        var doc = XDocument.Parse(esSystemsDeRetroBat);
        var systemes = new List<XElement>();
        var ajouts = new List<string>();
        foreach (var (coeur, nom) in coeurs.SelectMany(c => c.SesSystemes.Select(s => (c, s))))
        {
            var systeme = doc.Root?.Elements("system").FirstOrDefault(s => string.Equals((string?) s.Element("name"), nom, StringComparison.OrdinalIgnoreCase));
            if (systeme?.Element("emulators") is not { } emulateurs)
            {
                continue;
            }

            // DEUX COEURS LIVRES SUR LE MEME SYSTEME (fbneo_multi32 puis fbneo_ghosts, 26/11) : un seul <system>, qui prend les deux
            var dejaFait = systemes.FirstOrDefault(s => string.Equals((string?) s.Element("name"), nom, StringComparison.OrdinalIgnoreCase));
            var copie = dejaFait?.Element("emulators") ?? new XElement(emulateurs);
            var libretro = copie.Elements("emulator").FirstOrDefault(e => string.Equals((string?) e.Attribute("name"), "libretro", StringComparison.OrdinalIgnoreCase));
            if (libretro is null && coeur.AjouterLibretro)
            {
                // Un systeme sans libretro (devilutionx : l'exe autonome seul) : l'emulateur libretro s'ajoute APRES les siens, que
                // le joueur garde (l'exe reste le premier, donc le choix par defaut). Jamais ajoute a un systeme qui l'a deja.
                libretro = new XElement("emulator", new XAttribute("name", "libretro"), new XElement("cores"));
                copie.Add(libretro);
            }

            if (libretro is null)
            {
                continue;
            }

            var liste = libretro.Element("cores");
            if (liste is null)
            {
                liste = new XElement("cores");
                libretro.Add(liste);
            }

            if (!liste.Elements("core").Any(c => string.Equals(c.Value.Trim(), coeur.Nom, StringComparison.OrdinalIgnoreCase)))
            {
                liste.Add(new XElement("core", coeur.Nom));
            }

            if (dejaFait is null) systemes.Add(new XElement("system", new XElement("name", nom), copie));
            ajouts.Add($"systeme {nom} : {coeur.Ajout}");
        }

        if (systemes.Count == 0)
        {
            return null;
        }

        var sortie = new XDocument(
            new XComment(" NelfePlay : complete des systemes de RetroBat sans modifier es_systems.cfg (ecrit par APIExpose, repris "
                + "de RetroBat a chaque passe). EmulationStation fusionne ce fichier : la balise <emulators> de chaque systeme "
                + "ci-dessous remplace la sienne. Ajouts : " + string.Join(" ; ", ajouts) + ". "),
            new XElement("systemList", systemes));
        return "<?xml version=\"1.0\"?>\n" + sortie.ToString().Replace("\r\n", "\n") + "\n";
    }
}

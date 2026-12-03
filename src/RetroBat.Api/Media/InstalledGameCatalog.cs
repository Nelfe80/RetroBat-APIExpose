using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Media;

/// <summary>
/// Ce que la borne possede REELLEMENT, vu du scoring : les jeux presents sur le disque, avec
/// leur identite canonique et la definition <c>.MEM</c> qui va avec.
///
/// La presence ne depend pas d'une gamelist : quand un systeme n'en a pas encore, les fichiers
/// du dossier font foi. Un chemin inscrit dans une gamelist mais absent du disque, lui, ne
/// compte pas : une collection qui pointe un fichier disparu donne une tuile qui ne se lance
/// pas.
///
/// Rien de ce qui est lu ici ne sort de la machine.
/// </summary>
public sealed class InstalledGameCatalog
{
    private static readonly HashSet<string> RomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".chd", ".cue", ".iso", ".bin", ".rom", ".nes", ".sfc", ".smc", ".md", ".gen",
        ".gb", ".gbc", ".gba", ".n64", ".z64", ".v64", ".nds", ".pce", ".sms", ".gg", ".a26", ".col",
        ".int", ".lnx", ".ws", ".wsc", ".ngp", ".ngc", ".vec", ".d64", ".tap", ".adf", ".dsk", ".st",
        ".m3u", ".cdi", ".gdi", ".pbp", ".rvz", ".wbfs", ".gcm", ".nsp", ".xci", ".32x", ".sc", ".sg",
    };

    private readonly IScoreSlugResolver _canonical;
    private readonly ILogger<InstalledGameCatalog>? _logger;
    private readonly string _romsRoot;
    private readonly string _ramRoot;

    public InstalledGameCatalog(
        IScoreSlugResolver canonical,
        ILogger<InstalledGameCatalog>? logger = null,
        string? romsRoot = null,
        string? ramRoot = null)
    {
        _canonical = canonical;
        _logger = logger;
        _romsRoot = romsRoot ?? RetroBatPaths.RomsRoot;
        _ramRoot = ramRoot ?? RetroBatPaths.RamResourcesRoot;
    }

    /// <summary>
    /// Les jeux installes des systemes demandes (identifiants CANONIQUES de scoring, par
    /// exemple <c>arcade</c> ou <c>megadrive</c>). Limiter le parcours a ce que le serveur
    /// annonce evite de scanner cent systemes pour en retenir trois.
    /// Sans systeme demande, tout ce qui est present est parcouru.
    /// <paramref name="avecGroupe"/> a faux : pas de groupe de score. Le trouver ouvre tous les .MEM du systeme et son
    /// alias.json (5 500 fichiers pour les consoles de MULTIPLAYER, 2 min 30 a chaque demarrage de l'API, 30/10/2026) :
    /// qui ne lit que le chemin et le md5 s'en passe.
    /// </summary>
    public IReadOnlyList<InstalledGame> Enumerate(IEnumerable<string>? canonicalSystemIds = null, bool avecGroupe = true)
    {
        if (!Directory.Exists(_romsRoot))
        {
            return [];
        }

        var voulus = canonicalSystemIds?
            .SelectMany(RomCanonicalResolver.FrontendSystemsFor)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var jeux = new List<InstalledGame>();
        foreach (var dossier in Directory
                     .EnumerateDirectories(_romsRoot)
                     .OrderBy(chemin => chemin, StringComparer.OrdinalIgnoreCase))
        {
            var frontend = Path.GetFileName(dossier);
            if (string.IsNullOrWhiteSpace(frontend) || frontend.StartsWith('.'))
            {
                continue;
            }

            if (voulus != null && !voulus.Contains(frontend))
            {
                continue;
            }

            try
            {
                jeux.AddRange(EnumerateSystem(frontend, dossier, avecGroupe));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogDebug(ex, "Systeme illisible pendant l'inventaire : {Systeme}", frontend);
            }
        }

        return jeux;
    }

    private IEnumerable<InstalledGame> EnumerateSystem(string frontendSystemId, string systemRoot, bool avecGroupe)
    {
        var canonique = RomCanonicalResolver.CanonicalScoringSystem(frontendSystemId);
        var gamelist = Path.Combine(systemRoot, "gamelist.xml");
        var vus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jeux = new List<InstalledGame>();

        if (File.Exists(gamelist))
        {
            foreach (var noeud in ReadGamelist(gamelist))
            {
                var brut = noeud.Path;
                if (string.IsNullOrWhiteSpace(brut))
                {
                    continue;
                }

                var chemin = ResolveAbsolutePath(systemRoot, brut);
                if (chemin.Length == 0 || !Exists(chemin) || !vus.Add(chemin))
                {
                    continue;
                }

                jeux.Add(Build(
                    frontendSystemId,
                    canonique,
                    chemin,
                    noeud.Name,
                    noeud.Md5,
                    noeud.Hash,
                    fromGamelist: true,
                    // Le choix d'emulateur fait POUR CE JEU dans EmulationStation : c'est une
                    // metadonnee de la fiche, pas un reglage d'es_settings.
                    emulateur: noeud.Emulator,
                    coeur: noeud.Core,
                    avecGroupe: avecGroupe));
            }
        }

        // Aussi les fichiers que la gamelist ne connait pas encore : un jeu vient parfois
        // d'etre copie et la gamelist ne sera regeneree qu'apres.
        foreach (var chemin in EnumerateRomFiles(systemRoot))
        {
            if (vus.Add(chemin))
            {
                jeux.Add(Build(frontendSystemId, canonique, chemin, null, null, null, fromGamelist: false, avecGroupe: avecGroupe));
            }
        }

        return jeux;
    }

    private InstalledGame Build(
        string frontendSystemId,
        string canonicalSystemId,
        string absolutePath,
        string? displayName,
        string? md5,
        string? cheevosHash,
        bool fromGamelist,
        string? emulateur = null,
        string? coeur = null,
        bool avecGroupe = true)
    {
        var fichier = Path.GetFileName(absolutePath);
        var groupe = avecGroupe ? _canonical.ResolveScoreSlug(frontendSystemId, fichier, md5, cheevosHash) : null;
        return new InstalledGame(
            frontendSystemId,
            canonicalSystemId,
            groupe ?? string.Empty,
            absolutePath,
            string.IsNullOrWhiteSpace(displayName) ? Path.GetFileNameWithoutExtension(absolutePath) : displayName.Trim(),
            Normalize(md5),
            Normalize(cheevosHash),
            fromGamelist,
            groupe is { Length: > 0 } ? OfficialDefinitionPath(canonicalSystemId, groupe) : null,
            string.IsNullOrWhiteSpace(emulateur) ? null : emulateur.Trim(),
            string.IsNullOrWhiteSpace(coeur) ? null : coeur.Trim());
    }

    /// <summary>
    /// La definition OFFICIELLE du jeu, jamais la perso ni celle d'un concours : c'est elle
    /// que le profil de scoring homologue, et donc elle seule qui peut porter l'empreinte
    /// attendue.
    /// </summary>
    public string OfficialDefinitionPath(string canonicalSystemId, string romGroup)
        => Path.Combine(_ramRoot, canonicalSystemId, romGroup + ".MEM");

    /// <summary>
    /// L'empreinte de la definition officielle, ou une chaine vide si elle manque. Le profil
    /// publie la sienne : sans egalite, un score serait refuse a la fin de la partie.
    /// </summary>
    public string OfficialDefinitionSha256(string canonicalSystemId, string romGroup)
    {
        var chemin = OfficialDefinitionPath(canonicalSystemId, romGroup);
        try
        {
            if (!File.Exists(chemin))
            {
                return string.Empty;
            }

            using var flux = File.Open(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(flux)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Definition .MEM illisible : {Chemin}", chemin);
            return string.Empty;
        }
    }

    /// <summary>
    /// Le groupe de scoring d'UN fichier installe, resolu comme la collection le resout (md5
    /// et hash de la gamelist quand elle le connait, alias du .MEM, nom). Null quand aucune
    /// definition ne le connait. Sert au replay : le manifeste emporte l'identite du JEU, pas
    /// seulement l'empreinte d'un fichier, pour qu'une autre borne retrouve son propre dump.
    /// </summary>
    public string? RomGroupOf(string frontendSystemId, string absolutePath)
    {
        if (string.IsNullOrWhiteSpace(frontendSystemId) || string.IsNullOrWhiteSpace(absolutePath))
        {
            return null;
        }

        string? md5 = null, cheevos = null;
        // La gamelist vit a la racine du systeme : celle du dossier du fichier d'abord (ROM
        // rangee a la racine), puis celle du dossier roms standard (ROM dans un sous-dossier).
        foreach (var racine in new[] { Path.GetDirectoryName(absolutePath), Path.Combine(_romsRoot, frontendSystemId) })
        {
            if (string.IsNullOrEmpty(racine))
            {
                continue;
            }

            var gamelist = Path.Combine(racine, "gamelist.xml");
            if (!File.Exists(gamelist))
            {
                continue;
            }

            foreach (var noeud in ReadGamelist(gamelist))
            {
                var brut = noeud.Path;
                if (string.IsNullOrWhiteSpace(brut))
                {
                    continue;
                }

                if (string.Equals(ResolveAbsolutePath(racine, brut), absolutePath, StringComparison.OrdinalIgnoreCase))
                {
                    md5 = noeud.Md5;
                    cheevos = noeud.Hash;
                    break;
                }
            }

            if (md5 is not null || cheevos is not null)
            {
                break;
            }
        }

        return _canonical.ResolveScoreSlug(frontendSystemId, Path.GetFileName(absolutePath), md5, cheevos);
    }

    /// <summary>
    /// Les dumps installes d'un groupe, tous dossiers frontend du systeme canonique confondus
    /// (un jeu d'arcade vit sous mame comme sous fbneo). Vide quand la borne n'a pas ce jeu.
    /// </summary>
    public IReadOnlyList<InstalledGame> DumpsOf(string canonicalSystemId, string romGroup)
    {
        if (string.IsNullOrWhiteSpace(canonicalSystemId) || string.IsNullOrWhiteSpace(romGroup))
        {
            return [];
        }

        return Enumerate([canonicalSystemId])
            .Where(jeu => string.Equals(jeu.RomGroup, romGroup.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Les dumps installes d'un jeu ouvert aux SEULS SPEEDRUNS (05/11, Super Metroid « ROM absente ») : son .MEM n'a pas de
    /// score, l'inventaire ne lui donne donc pas de groupe. Ils sont reconnus ici par leur .MEM, avec ou sans score.
    /// </summary>
    public IReadOnlyList<InstalledGame> DumpsPourLesSpeedruns(string canonicalSystemId, string romGroup)
    {
        if (string.IsNullOrWhiteSpace(canonicalSystemId) || string.IsNullOrWhiteSpace(romGroup))
        {
            return [];
        }

        var groupe = romGroup.Trim();
        return Enumerate([canonicalSystemId], avecGroupe: false)
            .Where(jeu => string.Equals(_canonical.ResolveDefinitionSlug(jeu.FrontendSystemId, Path.GetFileName(jeu.AbsolutePath),
                jeu.Md5, jeu.CheevosHash), groupe, StringComparison.OrdinalIgnoreCase))
            .Select(jeu => jeu with { RomGroup = groupe, OfficialDefinitionPath = OfficialDefinitionPath(jeu.CanonicalSystemId, groupe) })
            .ToList();
    }

    /// <summary>
    /// (10/11) Les dumps d'arcade que le .MEM officiel NOMME dans ses empreintes (<c>label = "ddpdojblka.zip &lt;...&gt;"</c>) :
    /// un set d'exception (DaiOuJou Black Label) n'est rattache au jeu ni par la gamelist ni par son nom ; l'appelant confirme
    /// ensuite son contenu. Vide sans .MEM ou sans set nomme present sur la machine.
    /// </summary>
    public IReadOnlyList<InstalledGame> DumpsNommesParLeMem(string canonicalSystemId, string romGroup)
    {
        if (string.IsNullOrWhiteSpace(canonicalSystemId) || string.IsNullOrWhiteSpace(romGroup)) return [];
        var groupe = romGroup.Trim();
        string texte;
        try
        {
            var chemin = OfficialDefinitionPath(canonicalSystemId, groupe);
            if (!File.Exists(chemin)) return [];
            texte = File.ReadAllText(chemin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var noms = System.Text.RegularExpressions.Regex.Matches(texte, @"label\s*=\s*""([A-Za-z0-9_.\-]+\.(?:zip|7z))")
            .Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (noms.Count == 0 || !Directory.Exists(_romsRoot)) return [];
        // Le fichier lui-meme, dans chaque dossier du systeme : l'inventaire ne voit que ce que la gamelist nomme.
        var trouves = new List<InstalledGame>();
        foreach (var frontend in RomCanonicalResolver.FrontendSystemsFor(canonicalSystemId).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var nom in noms)
            {
                var chemin = Path.Combine(_romsRoot, frontend, nom);
                if (!File.Exists(chemin)) continue;
                trouves.Add(new InstalledGame(frontend, RomCanonicalResolver.CanonicalScoringSystem(frontend), groupe, chemin,
                    Path.GetFileNameWithoutExtension(nom), null, null, false, OfficialDefinitionPath(canonicalSystemId, groupe)));
            }
        }

        return trouves;
    }

    /// <summary>Ce que l'inventaire retient d'un jeu d'une gamelist (les champs sont deja nettoyes).</summary>
    internal sealed record EntreeDeGamelist(string? Path, string? Name, string? Md5, string? Hash, string? Emulator, string? Core);

    // Nettoyage disque 1.9.239 : les gamelists (9,4 Mo en tout) etaient analysees en XML a chaque passe de 5 min par trois services.
    // On garde la projection utile (pas l'arbre XML), par (chemin, taille, date) : une gamelist qui change est relue.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Taille, long Ticks, IReadOnlyList<EntreeDeGamelist> Entrees)> Gamelists
        = new(StringComparer.OrdinalIgnoreCase);

    private const int GamelistsGardeesAuPlus = 32;

    /// <summary>Nombre d'analyses XML reellement faites (pour les tests).</summary>
    internal static int GamelistsAnalysees;

    internal static void OublierLesGamelists() { Gamelists.Clear(); GamelistsAnalysees = 0; }

    internal static IReadOnlyList<EntreeDeGamelist> ReadGamelist(string path)
    {
        try
        {
            var info = new FileInfo(path);
            var taille = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;
            var cle = System.IO.Path.GetFullPath(path);
            if (Gamelists.TryGetValue(cle, out var vue) && vue.Taille == taille && vue.Ticks == ticks) return vue.Entrees;
            using var flux = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entrees = (XDocument.Load(flux).Root?.Elements("game") ?? [])
                .Select(n => new EntreeDeGamelist(n.Element("path")?.Value?.Trim(), n.Element("name")?.Value?.Trim(), Text(n, "md5"),
                    Text(n, "cheevosHash") ?? Text(n, "hash"), Text(n, "emulator"), Text(n, "core")))
                .ToList();
            Interlocked.Increment(ref GamelistsAnalysees);
            // Un fichier qui a bouge pendant la lecture ne se retient pas.
            var apres = new FileInfo(path);
            if (apres.Length == taille && apres.LastWriteTimeUtc.Ticks == ticks)
            {
                if (Gamelists.Count >= GamelistsGardeesAuPlus) Gamelists.Clear();
                Gamelists[cle] = (taille, ticks, entrees);
            }

            return entrees;
        }
        catch (Exception)
        {
            // Gamelist en cours d'ecriture : les fichiers du dossier prennent le relais.
            return [];
        }
    }

    private IEnumerable<string> EnumerateRomFiles(string systemRoot)
    {
        IEnumerable<string> fichiers;
        try
        {
            fichiers = Directory.EnumerateFiles(systemRoot, "*.*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogDebug(ex, "Dossier roms illisible : {Dossier}", systemRoot);
            yield break;
        }

        foreach (var fichier in fichiers.OrderBy(chemin => chemin, StringComparer.OrdinalIgnoreCase))
        {
            if (RomExtensions.Contains(Path.GetExtension(fichier)))
            {
                yield return fichier;
            }
        }

        // UN JEU EN DOSSIER « .game » (Diablo, 03/12) : seulement s'il contient un fichier de contenu connu, jamais un dossier
        // quelconque ; son chemin est le dossier (c'est le jeu d'EmulationStation), son contenu se mesure dans le dossier.
        IEnumerable<string> dossiers;
        try
        {
            dossiers = Directory.EnumerateDirectories(systemRoot, "*" + ContenuDuDossierGame.Extension, SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var dossier in dossiers.OrderBy(chemin => chemin, StringComparer.OrdinalIgnoreCase))
        {
            if (ContenuDuDossierGame.Fichier(dossier) is not null)
            {
                yield return dossier;
            }
        }
    }

    private static bool Exists(string path)
    {
        try
        {
            return File.Exists(path) || Directory.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static string ResolveAbsolutePath(string systemRoot, string rawPath)
    {
        var propre = rawPath.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (propre.StartsWith("." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            propre = propre[2..];
        }

        try
        {
            return Path.GetFullPath(Path.IsPathRooted(propre) ? propre : Path.Combine(systemRoot, propre));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static string? Text(XElement node, string name)
    {
        var valeur = node.Element(name)?.Value?.Trim();
        return string.IsNullOrWhiteSpace(valeur) ? null : valeur;
    }

    private static string? Normalize(string? hash)
    {
        var propre = (hash ?? string.Empty).Trim().ToLowerInvariant();
        return propre.Length == 0 ? null : propre;
    }
}

/// <summary>
/// Le service qui sait dire quelle definition de score correspond a un dump.
/// <see cref="RomCanonicalResolver"/> l'implemente ; l'interface existe pour que l'inventaire
/// se teste sans referentiel sur disque.
/// </summary>
public interface IScoreSlugResolver
{
    string? ResolveScoreSlug(string systemId, string? romFileName, string? md5, string? cheevosHash);

    /// <summary>Le slug du .MEM de ce dump, avec ou sans score (jeu ouvert aux seuls speedruns). Par defaut : celui du score.</summary>
    string? ResolveDefinitionSlug(string systemId, string? romFileName, string? md5, string? cheevosHash)
        => ResolveScoreSlug(systemId, romFileName, md5, cheevosHash);
}

/// <summary>
/// Un jeu present sur la machine. <see cref="RomGroup"/> vide signifie « aucune definition de
/// score locale » : le jeu existe, mais rien ne peut y etre mesure.
/// </summary>
public sealed record InstalledGame(
    string FrontendSystemId,
    string CanonicalSystemId,
    string RomGroup,
    string AbsolutePath,
    string DisplayName,
    string? Md5,
    string? CheevosHash,
    bool FromGamelist,
    string? OfficialDefinitionPath,
    string? Emulator = null,
    string? Core = null)
{
    public bool ScorableLocal => RomGroup.Length > 0;
}

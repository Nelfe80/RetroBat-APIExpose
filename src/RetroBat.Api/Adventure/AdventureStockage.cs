using System.Security.Cryptography;
using System.Text.Json;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Adventure;

/// <summary>
/// LA COPIE LOCALE DES VERSIONS, chez l'hote (CDC v1.0 §2, point 5) : dans le dossier de l'API
/// (<c>state\nelfeplay\adventure</c>), jamais dans les sauvegardes personnelles du joueur. Les objets (etat, sauvegarde de la
/// cartouche, capture) sont rangés par leur empreinte SHA-256, comme sur le site et comme les replays ; une version est un
/// petit fichier JSON qui les nomme.
///
/// <code>
/// adventure\objects\&lt;sha256&gt;          les octets
/// adventure\&lt;aventure&gt;\&lt;version&gt;.json  la version
/// adventure\saves\&lt;aventure&gt;\          le dossier de sauvegardes de RetroArch pour cette aventure (savefile_directory)
/// adventure\envoi.json                 la file d'envoi (AdventureFileDEnvoi)
/// </code>
/// </summary>
public sealed class AdventureStockage
{
    private static readonly JsonSerializerOptions Ecriture = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _verrou = new();

    public AdventureStockage(string? racine = null)
    {
        Racine = racine ?? Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "adventure");
    }

    public string Racine { get; }

    public string DossierDesObjets => Path.Combine(Racine, "objects");

    /// <summary>Un identifiant venu du site ou d'un fichier : jamais un chemin (pas de separateur, pas de « .. »).</summary>
    public static bool NomSur(string? nom)
        => !string.IsNullOrEmpty(nom) && nom.Length <= 80 && nom.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !nom.Contains("..", StringComparison.Ordinal);

    public static string Empreinte(ReadOnlySpan<byte> octets) => Convert.ToHexString(SHA256.HashData(octets)).ToLowerInvariant();

    private static bool EmpreinteSure(string? sha) => sha is { Length: 64 } && sha.All(char.IsAsciiHexDigit);

    /// <summary>Le dossier de sauvegardes de RetroArch propre a cette aventure : celles du joueur n'y sont jamais.</summary>
    public string DossierDesSauvegardes(string aventure)
        => NomSur(aventure) ? Path.Combine(Racine, "saves", aventure) : throw new ArgumentException("identifiant d'aventure refuse", nameof(aventure));

    /// <summary>
    /// Le dossier des ETATS de RetroArch pour cette aventure (<c>savestate_directory</c> de la seance) : <c>SAVE_STATE</c> y ecrit
    /// <c>&lt;rom&gt;.state</c>, l'autosave <c>&lt;rom&gt;.state.auto</c>, le depart pret <c>&lt;rom&gt;.state97</c> ; jamais les etats du joueur.
    /// </summary>
    public string DossierDesEtats(string aventure)
        => NomSur(aventure) ? Path.Combine(Racine, "states", aventure) : throw new ArgumentException("identifiant d'aventure refuse", nameof(aventure));

    /// <summary>Range des octets sous leur empreinte (une fois) et la rend.</summary>
    public string PoserObjet(byte[] octets)
    {
        var sha = Empreinte(octets);
        var chemin = Path.Combine(DossierDesObjets, sha);
        lock (_verrou)
        {
            if (!File.Exists(chemin) || new FileInfo(chemin).Length != octets.Length)
            {
                Directory.CreateDirectory(DossierDesObjets);
                var temp = chemin + ".tmp";
                File.WriteAllBytes(temp, octets);
                File.Move(temp, chemin, overwrite: true);
            }
        }

        return sha;
    }

    /// <summary>Les octets d'un objet, relus et verifies contre leur empreinte ; null s'il manque ou ne correspond plus.</summary>
    public byte[]? LireObjet(string? sha)
    {
        if (!EmpreinteSure(sha))
        {
            return null;
        }

        var chemin = Path.Combine(DossierDesObjets, sha!.ToLowerInvariant());
        try
        {
            if (!File.Exists(chemin))
            {
                return null;
            }

            var octets = File.ReadAllBytes(chemin);
            return string.Equals(Empreinte(octets), sha, StringComparison.OrdinalIgnoreCase) ? octets : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool ADejaObjet(string? sha) => EmpreinteSure(sha) && File.Exists(Path.Combine(DossierDesObjets, sha!.ToLowerInvariant()));

    public void GarderVersion(AdventureVersion version)
    {
        if (!NomSur(version.Adventure) || !NomSur(version.Id))
        {
            throw new ArgumentException("identifiant refuse");
        }

        var dossier = Path.Combine(Racine, version.Adventure);
        lock (_verrou)
        {
            Directory.CreateDirectory(dossier);
            var chemin = Path.Combine(dossier, version.Id + ".json");
            File.WriteAllText(chemin + ".tmp", JsonSerializer.Serialize(version, Ecriture));
            File.Move(chemin + ".tmp", chemin, overwrite: true);
        }
    }

    /// <summary>Les versions gardees d'une aventure, la plus recente d'abord.</summary>
    public IReadOnlyList<AdventureVersion> Versions(string aventure)
    {
        if (!NomSur(aventure))
        {
            return [];
        }

        var dossier = Path.Combine(Racine, aventure);
        if (!Directory.Exists(dossier))
        {
            return [];
        }

        var versions = new List<AdventureVersion>();
        foreach (var fichier in Directory.EnumerateFiles(dossier, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<AdventureVersion>(File.ReadAllText(fichier), Ecriture) is { } v)
                {
                    versions.Add(v);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Une version illisible n'arrete rien : les autres restent.
            }
        }

        return versions.OrderByDescending(v => v.CreatedUtc).ToList();
    }

    public AdventureVersion? Derniere(string aventure) => Versions(aventure).FirstOrDefault();

    /// <summary>
    /// UNE COPIE D'AVENTURE reprend le meme <c>version_ref</c> que l'originale (v2.2) : la version locale de l'originale est rangee aussi dans le dossier de la
    /// copie (<c>Adventure</c> = la copie), sans copier un seul objet (ils sont par empreinte). Rend vrai si la copie a maintenant cette version.
    /// </summary>
    public bool AdopterDeLaParente(string copie, string? parente, string? versionRef)
    {
        if (!NomSur(copie) || !NomSur(parente) || !NomSur(versionRef) || copie == parente)
        {
            return false;
        }

        if (Versions(copie).Any(v => v.Id == versionRef && v.Source != "twin"))
        {
            return true;
        }

        var origine = Versions(parente!).FirstOrDefault(v => v.Id == versionRef && v.Source != "twin");
        if (origine is null)
        {
            return false;
        }

        GarderVersion(origine with { Adventure = copie });
        return true;
    }

    // ── STOCKAGE LOCAL ET PARTAGE (v2.1, lot C) : registre des copies, rotation, objets partages ────────────────────────────

    private static readonly HashSet<string> DossiersReserves = new(StringComparer.OrdinalIgnoreCase) { "objects", "saves", "states", "departs" };

    /// <summary>Les aventures dont cette borne garde au moins un dossier de versions.</summary>
    public IReadOnlyList<string> Aventures()
    {
        try
        {
            return Directory.Exists(Racine)
                ? Directory.EnumerateDirectories(Racine).Select(Path.GetFileName).OfType<string>().Where(n => !DossiersReserves.Contains(n) && NomSur(n)).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Le dossier ou RetroArch range le <c>.srm</c> d'un CLIENT netplay : <c>&lt;savefile_directory&gt;\.netplay\&lt;contenu&gt;.srm</c> (<c>runloop.c</c>, prouve au banc du lot H).</summary>
    public string DossierNetplayDesSauvegardes(string aventure) => Path.Combine(DossierDesSauvegardes(aventure), ".netplay");

    /// <summary>Les empreintes des trois objets d'une version sont-elles sur le disque (etat obligatoire) ?</summary>
    public bool ALesObjets(AdventureVersion v)
        => ADejaObjet(v.StateSha256) && (string.IsNullOrEmpty(v.SaveSha256) || ADejaObjet(v.SaveSha256));

    /// <summary>La taille, sur le disque, des objets d'une version (une taille connue par objet, jamais lue deux fois).</summary>
    public long TailleDeLaVersion(AdventureVersion v)
    {
        long total = 0;
        foreach (var sha in v.Objets().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var chemin = Path.Combine(DossierDesObjets, sha.ToLowerInvariant());
                total += File.Exists(chemin) ? new FileInfo(chemin).Length : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Un objet qui ne se mesure pas ne compte pas.
            }
        }

        return total;
    }

    public void SupprimerVersion(string aventure, string id)
    {
        if (!NomSur(aventure) || !NomSur(id))
        {
            return;
        }

        try
        {
            lock (_verrou)
            {
                File.Delete(Path.Combine(Racine, aventure, id + ".json"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Une version qui ne s'efface pas sera reprise a la prochaine rotation.
        }
    }

    /// <summary>Les versions a garder que le site a rendues (<c>pins</c> de l'inventaire), gardees chez la borne : la rotation ne les efface pas, meme hors ligne.</summary>
    public IReadOnlySet<string> Pins(string aventure)
    {
        try
        {
            var chemin = Path.Combine(Racine, aventure, "pins.txt");
            return NomSur(aventure) && File.Exists(chemin)
                ? File.ReadAllLines(chemin).Select(l => l.Trim()).Where(NomSur).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    public void PoserLesPins(string aventure, IEnumerable<string> pins)
    {
        if (!NomSur(aventure))
        {
            return;
        }

        try
        {
            lock (_verrou)
            {
                Directory.CreateDirectory(Path.Combine(Racine, aventure));
                File.WriteAllLines(Path.Combine(Racine, aventure, "pins.txt"), pins.Where(NomSur));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Les pins se redemanderont a l'inventaire suivant.
        }
    }

    /// <summary>
    /// LA ROTATION (v2.1 §V6) d'une aventure : applique <see cref="AdventureRotation"/> aux versions gardees, supprime ce qu'elle designe, puis
    /// retire les objets que plus aucune version de TOUTES les aventures ne reference (comptes par references : un objet partage par empreinte reste
    /// sous la version qui le garde). Rend le nombre de versions supprimees.
    /// </summary>
    public int Tourner(string aventure, DateTime maintenantUtc, IReadOnlyCollection<string>? enFile = null)
    {
        var versions = Versions(aventure);
        var aEffacer = AdventureRotation.AEffacer(versions, Pins(aventure), maintenantUtc, TailleDeLaVersion);
        foreach (var id in aEffacer)
        {
            SupprimerVersion(aventure, id);
        }

        // Les objets orphelins se purgent a chaque tour, meme sans version effacee : une purge interrompue (objet tenu, coupure) ne restait
        // sinon jamais reprise tant qu'aucune autre version ne tombait (nettoyage disque 1.9.239).
        PurgerLesObjets(maintenantUtc, enFile);

        return aEffacer.Count;
    }

    /// <summary>
    /// Efface les objets de <c>objects\</c> qu'aucune version (de toutes les aventures de la borne) ni aucune entree de la file d'envoi ne nomme, et qui
    /// ont plus d'une heure (un objet pose juste avant sa version n'est jamais retire). Rend le nombre d'objets effaces.
    /// </summary>
    public int PurgerLesObjets(DateTime maintenantUtc, IReadOnlyCollection<string>? enFile = null)
    {
        var references = new HashSet<string>(enFile ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var aventure in Aventures())
        {
            foreach (var v in Versions(aventure))
            {
                foreach (var sha in v.Objets())
                {
                    references.Add(sha);
                }
            }
        }

        var effaces = 0;
        try
        {
            if (!Directory.Exists(DossierDesObjets))
            {
                return 0;
            }

            foreach (var chemin in Directory.EnumerateFiles(DossierDesObjets))
            {
                var nom = Path.GetFileName(chemin);
                if (nom.EndsWith(".tmp", StringComparison.Ordinal) || references.Contains(nom) || maintenantUtc - File.GetLastWriteTimeUtc(chemin) < TimeSpan.FromHours(1))
                {
                    continue;
                }

                File.Delete(chemin);
                effaces++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // La purge reprend au tour suivant.
        }

        return effaces;
    }

    /// <summary>
    /// LA LANGUE DE L'AVENTURE gardee chez l'hote (<c>adventure\&lt;aventure&gt;\langue.txt</c>, un code de langue) : le site peut ne pas la garder.
    /// Null : jamais fixee (ou illisible).
    /// </summary>
    public string? Langue(string aventure)
    {
        if (!NomSur(aventure))
        {
            return null;
        }

        try
        {
            var chemin = Path.Combine(Racine, aventure, "langue.txt");
            return File.Exists(chemin) ? AdventureLangues.Normaliser(File.ReadAllText(chemin)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Fixe la langue de l'aventure, une fois : une langue deja gardee n'est jamais remplacee.</summary>
    public void FixerLaLangue(string aventure, string? langue)
    {
        if (!NomSur(aventure) || AdventureLangues.Normaliser(langue) is not { } code || Langue(aventure) is not null)
        {
            return;
        }

        try
        {
            lock (_verrou)
            {
                Directory.CreateDirectory(Path.Combine(Racine, aventure));
                File.WriteAllText(Path.Combine(Racine, aventure, "langue.txt"), code);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // La langue ne se garde pas : la prochaine seance la choisira de nouveau.
        }
    }

    /// <summary>
    /// Un identifiant de version : 32 hex minuscules (le format du site). C'est aussi le <c>version_ref</c> du depot : le meme a chaque
    /// essai, donc jamais deux versions pour une meme prise, et l'ordre des versions se lit a leur date, pas a leur nom.
    /// </summary>
    public static string NouvelIdentifiant() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}

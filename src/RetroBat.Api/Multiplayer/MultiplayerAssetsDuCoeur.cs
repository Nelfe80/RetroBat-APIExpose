using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace RetroBat.Api.Multiplayer;

/// <summary>Ce que la pose des assets d'un coeur a fait : <c>Pose</c> faux = deja a jour, rien ecrit.</summary>
public sealed record AssetsPoses(bool Pose, int Fichiers);

/// <summary>
/// LES ASSETS D'UN COEUR LIVRE (03/12/2026, DevilutionX NelfePlay : 155 fichiers, 11 Mo, polices, scripts Lua, textes, images) :
/// ils arrivent dans UNE archive zip de la meme release que la dll (outils.json est plat, un nom de fichier par actif, et un
/// asset de version differente ne doit jamais accompagner une dll : le coeur le refuse), avec son manifeste <c>SHA256SUMS</c>.
/// Ils se posent sous <c>bios\devilutionx\assets</c> (le dossier systeme de RetroArch chez RetroBat).
///
/// <list type="bullet">
/// <item>Reprise sur l'empreinte de l'ARCHIVE (<c>.nelfeplay-assets</c> dans le dossier) : rien a faire quand elle est deja posee.</item>
/// <item>Version changee : le dossier est REFAIT en entier (extraction dans un dossier voisin, verification de chaque fichier contre le
/// manifeste, puis echange) ; un fichier de l'ancienne version ne reste jamais, une extraction interrompue non plus.</item>
/// <item>Jamais un chemin hors du dossier (zip slip), ni de chemin absolu ou de lecteur ; plafonds sur le nombre et la taille.</item>
/// <item>Appele hors partie seulement (<see cref="MultiplayerCoeursService"/>).</item>
/// </list>
/// </summary>
public static class MultiplayerAssetsDuCoeur
{
    public const string Marque = ".nelfeplay-assets";
    public const string Manifeste = "SHA256SUMS";
    internal const int MaxFichiers = 2000;
    internal const long MaxOctets = 256L * 1024 * 1024;

    /// <summary>Le dossier est-il pose (marque presente) ? Cheap : la verification d'empreinte est celle de <see cref="Poser"/>.</summary>
    public static bool EstPose(string dossier) => File.Exists(Path.Combine(dossier, Marque));

    /// <summary>
    /// Un nom d'entree de l'archive devient un chemin relatif sur, ou null : separateurs « / », pas de « .. », pas de chemin absolu,
    /// de lecteur (« : »), de segment vide, de caractere de controle ni de nom reserve de Windows. Pur.
    /// </summary>
    public static string? CheminSur(string? entree)
    {
        if (string.IsNullOrEmpty(entree) || entree.Length > 240)
        {
            return null;
        }

        var nom = entree.Replace('\\', '/');
        if (nom.StartsWith('/') || nom.EndsWith('/') || nom.Contains(':') || nom.Any(c => c < ' '))
        {
            return null;
        }

        var segments = nom.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' ') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            return null;
        }

        return string.Join('/', segments);
    }

    /// <summary>Le manifeste : des lignes « sha256 + deux espaces (ou un espace et « * ») + chemin ». Chemin refuse = null (tout le manifeste). Pur.</summary>
    public static IReadOnlyDictionary<string, string>? LireLeManifeste(string texte)
    {
        var fichiers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ligne in texte.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var l = ligne.TrimEnd('\r');
            if (l.Length < 67 || l.Trim().Length == 0)
            {
                return null;
            }

            var sha = l[..64].ToLowerInvariant();
            var reste = l[64..];
            var chemin = reste.StartsWith("  ", StringComparison.Ordinal) ? reste[2..] : reste.StartsWith(" *", StringComparison.Ordinal) ? reste[2..] : null;
            if (chemin is null || !sha.All(char.IsAsciiHexDigit) || CheminSur(chemin.StartsWith("./", StringComparison.Ordinal) ? chemin[2..] : chemin) is not { } sur)
            {
                return null;
            }

            fichiers[sur] = sha;
        }

        return fichiers.Count == 0 ? null : fichiers;
    }

    /// <summary>
    /// Pose l'archive sous <paramref name="dossier"/> si elle n'y est pas deja (empreinte d'archive). Leve
    /// <see cref="InvalidDataException"/> si l'archive est refusee (chemin, plafond, manifeste absent ou faux) : rien n'est change.
    /// </summary>
    public static AssetsPoses Poser(string archive, string dossier)
    {
        var empreinte = EmpreinteDuFichier(archive);
        var marque = Path.Combine(dossier, Marque);
        if (File.Exists(marque) && string.Equals(File.ReadAllText(marque).Trim(), empreinte, StringComparison.OrdinalIgnoreCase))
        {
            return new AssetsPoses(false, 0);
        }

        var voisin = dossier.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var temporaire = voisin + ".nelfeplay-tmp";
        var ancien = voisin + ".nelfeplay-old";
        SupprimerSiPresent(temporaire);
        SupprimerSiPresent(ancien);
        Directory.CreateDirectory(temporaire);
        try
        {
            var fichiers = Extraire(archive, temporaire);
            File.WriteAllText(Path.Combine(temporaire, Marque), empreinte);
            if (Directory.Exists(voisin))
            {
                Directory.Move(voisin, ancien);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(voisin)!);
            }

            try
            {
                Directory.Move(temporaire, voisin);
            }
            catch
            {
                if (Directory.Exists(ancien) && !Directory.Exists(voisin))
                {
                    Directory.Move(ancien, voisin);
                }

                throw;
            }

            SupprimerSiPresent(ancien);
            return new AssetsPoses(true, fichiers);
        }
        finally
        {
            SupprimerSiPresent(temporaire);
        }
    }

    /// <summary>Extrait et verifie dans <paramref name="cible"/> (vide) ; rend le nombre de fichiers (le manifeste n'est pas gardé).</summary>
    internal static int Extraire(string archive, string cible)
    {
        var racine = Path.GetFullPath(cible).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(archive);
        var entrees = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name) || e.Length > 0).ToList();
        if (entrees.Count == 0 || entrees.Count > MaxFichiers || entrees.Sum(e => e.Length) > MaxOctets)
        {
            throw new InvalidDataException("archive d'assets : nombre ou taille hors des plafonds");
        }

        var entreeDuManifeste = entrees.FirstOrDefault(e => string.Equals(e.FullName, Manifeste, StringComparison.Ordinal))
            ?? throw new InvalidDataException("archive d'assets sans " + Manifeste);
        string texteDuManifeste;
        using (var lecteur = new StreamReader(entreeDuManifeste.Open(), new UTF8Encoding(false)))
        {
            texteDuManifeste = lecteur.ReadToEnd();
        }

        var manifeste = LireLeManifeste(texteDuManifeste) ?? throw new InvalidDataException("manifeste des assets illisible");
        var vus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entree in entrees.Where(e => !ReferenceEquals(e, entreeDuManifeste)))
        {
            var relatif = CheminSur(entree.FullName) ?? throw new InvalidDataException("chemin refuse dans l'archive : " + entree.FullName);
            var destination = Path.GetFullPath(Path.Combine(racine, relatif.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(racine, StringComparison.OrdinalIgnoreCase) || !vus.Add(relatif))
            {
                throw new InvalidDataException("chemin refuse dans l'archive : " + entree.FullName);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using (var entrant = entree.Open())
            using (var sortant = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                entrant.CopyTo(sortant);
            }

            if (!manifeste.TryGetValue(relatif, out var attendu) || !string.Equals(EmpreinteDuFichier(destination), attendu, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("fichier absent du manifeste ou d'empreinte differente : " + relatif);
            }
        }

        if (manifeste.Keys.Any(k => !vus.Contains(k)))
        {
            throw new InvalidDataException("le manifeste nomme un fichier absent de l'archive");
        }

        return vus.Count;
    }

    internal static string EmpreinteDuFichier(string chemin)
    {
        using var flux = File.OpenRead(chemin);
        return Convert.ToHexString(SHA256.HashData(flux)).ToLowerInvariant();
    }

    private static void SupprimerSiPresent(string dossier)
    {
        try
        {
            if (Directory.Exists(dossier))
            {
                Directory.Delete(dossier, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tenu par un autre processus : la passe suivante reessaie.
        }
    }
}

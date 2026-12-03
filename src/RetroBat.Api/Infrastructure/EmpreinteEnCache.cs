using System.Collections.Concurrent;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// SHA-256 d'un fichier, mis en cache en memoire par (chemin, taille, date de modification) : le fichier n'est relu que
/// quand il a change (audit disque du 03/12 : deux exe de 19 Mo hachés toutes les 5 min). USAGE : contrôle d'un exe
/// que l'on pose ou reconnait, jamais une preuve de certification (un fichier peut changer en gardant taille et date :
/// les chemins qui certifient calculent pour de bon).
/// </summary>
public static class EmpreinteEnCache
{
    private static readonly ConcurrentDictionary<string, (long Taille, long Ticks, string Sha)> Memoire = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nombre de lectures reelles faites (pour les tests).</summary>
    internal static int Lectures;

    public static string Sha256De(string chemin)
    {
        var info = new FileInfo(chemin);
        var taille = info.Length;
        var ticks = info.LastWriteTimeUtc.Ticks;
        var cle = Path.GetFullPath(chemin);
        if (Memoire.TryGetValue(cle, out var v) && v.Taille == taille && v.Ticks == ticks) return v.Sha;
        string sha;
        using (var flux = File.Open(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(flux)).ToLowerInvariant();
        Interlocked.Increment(ref Lectures);
        // Si le fichier a bougé pendant la lecture, on ne mémorise pas.
        var apres = new FileInfo(chemin);
        if (apres.Length == taille && apres.LastWriteTimeUtc.Ticks == ticks) Memoire[cle] = (taille, ticks, sha);
        return sha;
    }

    internal static void Oublier() { Memoire.Clear(); Lectures = 0; }
}

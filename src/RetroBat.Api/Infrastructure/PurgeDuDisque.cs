using RetroBat.Api.Replay.Video;

namespace RetroBat.Api.Infrastructure;

/// <summary>Ce qu'une purge a efface (<see cref="Fichiers"/>, <see cref="Octets"/>) et ce qu'elle a laisse faute de preuve (<see cref="Gardes"/>).</summary>
public readonly record struct BilanDePurge(int Fichiers, long Octets, int Gardes)
{
    public static BilanDePurge operator +(BilanDePurge a, BilanDePurge b) => new(a.Fichiers + b.Fichiers, a.Octets + b.Octets, a.Gardes + b.Gardes);

    public string Texte => $"{Fichiers} efface(s), {Octets / 1_000_000.0:F1} Mo";
}

/// <summary>
/// LA PURGE PRUDENTE DES RESTES (nettoyage disque 1.9.239, audit du 03/12). Calculs sur des dossiers passes en parametre, sans
/// horloge ni processus : un fichier n'est efface que s'il est assez ancien ET si rien de vivant ne le reference. Chaque
/// effacement est un <c>File.Delete</c> isole : une coupure en plein tour ne laisse rien d'a moitie fait, le tour suivant reprend.
/// Aucune purge ne sort de l'arbre qu'on lui donne (<see cref="DansLArbre"/>).
/// </summary>
public static class PurgeDuDisque
{
    /// <summary>L'age minimal d'un reste avant d'etre efface (« quelques jours » : jamais un film du jour ni de la veille).</summary>
    public static readonly TimeSpan AgeMinimal = TimeSpan.FromDays(3);

    /// <summary>Les sauvegardes de mise a jour gardees (les deux plus recentes).</summary>
    public const int SauvegardesGardees = 2;

    /// <summary>Le profil H.264 que laissent les films de la borne (High 4:4:4 Predictive, <see cref="EnteteVideo.Origine"/>) : ce qui les distingue d'un film du joueur.</summary>
    public const int ProfilDesFilmsDeLaBorne = 244;

    /// <summary>Ce chemin est-il strictement sous cette racine ? Pur (sans lecture du disque).</summary>
    public static bool DansLArbre(string chemin, string racine)
    {
        if (string.IsNullOrWhiteSpace(chemin) || string.IsNullOrWhiteSpace(racine)) return false;
        var c = Path.GetFullPath(chemin).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var r = Path.GetFullPath(racine).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return c.Length > r.Length && c.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Un film de cet en-tete est-il de la borne ? (profil 4:4:4 : le reglage que l'API pose a RetroArch pour ses films.)</summary>
    public static bool FilmDeLaBorne(string chemin) => MatroskaEntete.Lire(chemin)?.Profil == ProfilDesFilmsDeLaBorne;

    /// <summary>
    /// Les films orphelins du dossier de films de RetroArch (<c>records\output</c>). Un film est efface seulement s'il est un .mkv de la
    /// borne (<paramref name="estDeLaBorne"/>), modifie il y a plus de <paramref name="ageMin"/>, hors du film en cours
    /// (<paramref name="estEnCours"/>) et nomme par AUCUNE fiche de <paramref name="dossierDesFiches"/> (film en attente d'envoi,
    /// rattache a un record ou a un score pas encore accepte). Un dossier de films d'un autre arbre que <paramref name="racine"/> est ignore.
    /// </summary>
    public static BilanDePurge FilmsOrphelins(string dossierFilms, string dossierDesFiches, string racine, DateTime maintenantUtc, TimeSpan ageMin,
        Func<string, bool> estEnCours, Func<string, bool>? estDeLaBorne = null)
    {
        estDeLaBorne ??= FilmDeLaBorne;
        if (!DansLArbre(dossierFilms, racine) || !Directory.Exists(dossierFilms)) return default;
        var fiches = TexteDesFiches(dossierDesFiches);
        if (fiches is null) return default; // fiches illisibles : on ne sait pas ce qui est reference
        int efface = 0, gardes = 0;
        long octets = 0;
        foreach (var film in Directory.EnumerateFiles(dossierFilms, "*.mkv"))
        {
            try
            {
                var info = new FileInfo(film);
                if (maintenantUtc - info.LastWriteTimeUtc < ageMin || estEnCours(film)
                    || fiches.Contains(info.Name, StringComparison.OrdinalIgnoreCase) || !estDeLaBorne(film))
                {
                    gardes++;
                    continue;
                }

                var taille = info.Length;
                File.Delete(film);
                efface++;
                octets += taille;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                gardes++; // tenu par un autre processus : repris au prochain tour
            }
        }

        return new BilanDePurge(efface, octets, gardes);
    }

    /// <summary>Le texte de toutes les fiches de films (une fiche cite le chemin du film qu'elle garde).</summary>
    private static string? TexteDesFiches(string dossier)
    {
        try
        {
            if (!Directory.Exists(dossier)) return "";
            var sb = new System.Text.StringBuilder();
            foreach (var f in Directory.EnumerateFiles(dossier, "*.json")) sb.Append(File.ReadAllText(f)).Append('\n');
            return sb.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fiches illisibles : on ne sait pas ce qui est reference, on ne peut rien effacer ce tour-ci.
            return null;
        }
    }

    /// <summary>
    /// Les dossiers de rendu de films (<c>state\nelfenet\replay\temp\video\rp_*</c>) laisses par un rendu interrompu. Un dossier est efface
    /// seulement si rien dedans (ni lui-meme) n'a ete modifie depuis <paramref name="ageMin"/> et si son replay n'est pas en rendu
    /// (<paramref name="rendEnCours"/>).
    /// </summary>
    public static BilanDePurge RendusAbandonnes(string dossierVideo, string racine, DateTime maintenantUtc, TimeSpan ageMin, Func<string, bool> rendEnCours)
    {
        if (!DansLArbre(dossierVideo, racine) || !Directory.Exists(dossierVideo)) return default;
        int efface = 0, gardes = 0;
        long octets = 0;
        foreach (var dossier in Directory.EnumerateDirectories(dossierVideo))
        {
            try
            {
                var nom = Path.GetFileName(dossier);
                var recent = RecenceDuDossier(dossier);
                if (maintenantUtc - recent < ageMin || rendEnCours(nom))
                {
                    gardes++;
                    continue;
                }

                var taille = TailleDuDossier(dossier);
                Directory.Delete(dossier, recursive: true);
                efface++;
                octets += taille;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                gardes++;
            }
        }

        return new BilanDePurge(efface, octets, gardes);
    }

    /// <summary>
    /// Les sauvegardes de mise a jour (<c>.archive\update-backup-*</c>) : on garde les <paramref name="garder"/> plus recentes (date du nom,
    /// sinon date du dossier), on efface le reste. Les autres dossiers de <c>.archive</c> ne sont jamais touches.
    /// </summary>
    public static BilanDePurge SauvegardesDeMiseAJour(string dossierArchive, string racine, int garder = SauvegardesGardees)
    {
        if (!DansLArbre(dossierArchive, racine) || !Directory.Exists(dossierArchive)) return default;
        var sauvegardes = Directory.EnumerateDirectories(dossierArchive, "update-backup-*")
            .Select(d => (Dossier: d, Date: DateDeLaSauvegarde(d)))
            .OrderByDescending(x => x.Date).ThenByDescending(x => x.Dossier, StringComparer.OrdinalIgnoreCase)
            .ToList();
        int efface = 0;
        long octets = 0;
        foreach (var (dossier, _) in sauvegardes.Skip(Math.Max(0, garder)))
        {
            try
            {
                var taille = TailleDuDossier(dossier);
                Directory.Delete(dossier, recursive: true);
                efface++;
                octets += taille;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // reprise au prochain tour
            }
        }

        return new BilanDePurge(efface, octets, Math.Min(garder, sauvegardes.Count));
    }

    /// <summary>La date d'une sauvegarde : le suffixe <c>yyyyMMdd-HHmmss</c> de son nom, sinon la date du dossier. Pur sur le nom.</summary>
    internal static DateTime DateDeLaSauvegarde(string dossier)
    {
        var nom = Path.GetFileName(dossier);
        if (nom.Length >= 15 && DateTime.TryParseExact(nom[^15..], "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
        {
            return date.ToUniversalTime();
        }

        return Directory.GetCreationTimeUtc(dossier);
    }

    private static DateTime RecenceDuDossier(string dossier)
    {
        var plus = Directory.GetLastWriteTimeUtc(dossier);
        foreach (var f in Directory.EnumerateFileSystemEntries(dossier, "*", SearchOption.AllDirectories))
        {
            var t = File.GetLastWriteTimeUtc(f);
            if (t > plus) plus = t;
        }

        return plus;
    }

    private static long TailleDuDossier(string dossier)
    {
        long total = 0;
        try { foreach (var f in new DirectoryInfo(dossier).EnumerateFiles("*", SearchOption.AllDirectories)) total += f.Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return total;
    }
}

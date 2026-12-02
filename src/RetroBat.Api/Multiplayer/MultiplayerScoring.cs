namespace RetroBat.Api.Multiplayer;

/// <summary>Un choix ecrit au depart pret : la place, la cle du catalogue (machine, character...) et sa valeur.</summary>
public sealed record ChoixDuDepart(int Place, string Cle, int Valeur);

/// <summary>
/// Une partie MULTIPLAYER qui concourt : la gameroom, la place de cette borne et le joueur du jeu qu'elle tient (ses lignes
/// du .MEM, son port), le nombre de joueurs, le depart (l'empreinte de l'etat du catalogue et les choix ecrits, null pour
/// un demarrage a froid) et les chargements d'etat que ce depart explique.
/// </summary>
public sealed record PartieMultiplayerCertifiee(
    string Gameroom, int Place, int JoueurDuJeu, int Joueurs, string Chemin, string? EtatDeDepart, IReadOnlyList<ChoixDuDepart> Choix,
    int ChargementsPermis);

/// <summary>
/// UNE COOP DE MULTIPLAYER CONCOURT DE BASE (decision user du 2026-10-31) : chaque place de la partie a son 1CC MULTI et son
/// 1LC MULTI, sans mode a choisir. Le lancement pose la partie juste avant de demarrer le jeu, le rapporteur la prend au
/// debut de la partie (ui.game.started) et s'en sert a la fin. Elle n'en fait pas une partie NelfePlay complete : ni
/// enregistreur de replay en netplay, ni bandeau en partie.
///
/// Une partie posee qui n'a pas demarre se perd au bout de <see cref="Validite"/>, ou a la fin du lancement : jamais un
/// jeu lance ensuite hors MULTIPLAYER ne la prend.
/// </summary>
public static class MultiplayerScoring
{
    /// <summary>Le temps qu'a le jeu pour demarrer apres la pose.</summary>
    public static readonly TimeSpan Validite = TimeSpan.FromMinutes(3);

    private static readonly object Verrou = new();
    private static (PartieMultiplayerCertifiee Partie, DateTime Quand)? _posee;

    /// <summary>
    /// Une coop que le catalogue fait concourir (sa sortie au World Scoring l'a dit) ; son classement s'ouvre ou non au site
    /// (profils 1cc-multi, 1lc-multi).
    /// </summary>
    public static bool Concourt(MultiplayerGame jeu)
        => string.Equals(jeu.Family, "coop", StringComparison.Ordinal) && jeu.Scoring is { RomGroup.Length: > 0 };

    /// <summary>Le nom du classement, jamais traduit, comme le sigle que la borne et le site affichent.</summary>
    public const string Etiquette = "1CC MULTI";

    /// <summary>Le classement du 1LC MULTI, jamais traduit.</summary>
    public const string EtiquetteUneVie = "1LC MULTI";

    /// <summary>« 120 000 » : un score, milliers separes par une espace.</summary>
    public static string Milliers(long score)
        => score.ToString("#,0", new System.Globalization.NumberFormatInfo { NumberGroupSeparator = " ", NumberGroupSizes = [3] });

    /// <summary>
    /// Ce qu'un score de fin dit de sa place : « #2 » publie, « ? » en attente (un emulateur ou des reglages a reconnaitre),
    /// rien sinon. Null quand le score ne compte pas (refuse, signale) : l'ecran montre « - ».
    /// </summary>
    public static string? PlaceAffichee(MultiplayerScoreDeFin score) => score.Status switch
    {
        "published" => score.Rank is { } rang ? "#" + rang.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty,
        "quarantined" => "?",
        _ => null,
    };

    /// <summary>« 120 000 · #2 » : le meilleur score d'un joueur et sa place, milliers separes par une espace.</summary>
    public static string ScoreEtRang(MultiplayerUnCreditMulti score)
        => score.Score.ToString("#,0", new System.Globalization.NumberFormatInfo { NumberGroupSeparator = " ", NumberGroupSizes = [3] })
           + " · #" + score.Rank.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>La taille au-dela de laquelle le wrapper ne mesure plus le md5 d'un fichier (wrapper.cpp, 256 Mo).</summary>
    private const long TailleMaxMd5 = 256L * 1024 * 1024;

    /// <summary>
    /// LE JEU CHARGE EST-IL CELUI DE LA SALLE ? (02/12, defaut de Bubble Bobble). L'ancien controle comparait le champ
    /// <c>Rom</c> de l'attestation au NOM DE FICHIER de la salle : or <c>Rom</c> est le nom du groupe apres alias
    /// (« bubble-bobble » pour bublbobl.zip), sans extension, donc jamais egal a « bublbobl.zip » : toute partie etait oubliee.
    /// On compare le meme CONTENU : le fichier lance (<c>ContentPath</c>, chemin complet) est celui de la salle, ou, a defaut,
    /// le md5 que le wrapper a mesure est celui du fichier de la salle. Sans l'un ni l'autre, on ne sait pas : faux, jamais
    /// de porte ouverte a un autre jeu.
    /// </summary>
    /// <param name="chemin">Le fichier du jeu de la salle (<see cref="PartieMultiplayerCertifiee.Chemin"/>).</param>
    /// <param name="cheminLance">Le fichier lance d'apres l'attestation, ou null.</param>
    /// <param name="md5DuWrapper">Le md5 du contenu mesure par le wrapper, ou null.</param>
    /// <param name="md5DuFichier">Le md5 d'un fichier (null si illisible) ; injecte pour les tests.</param>
    public static bool MemeJeuQueLaSalle(string chemin, string? cheminLance, string? md5DuWrapper, Func<string, string?>? md5DuFichier = null)
    {
        if (string.IsNullOrWhiteSpace(chemin)) return false;
        if (!string.IsNullOrWhiteSpace(cheminLance) && MemeChemin(chemin, cheminLance)) return true;
        if (string.IsNullOrWhiteSpace(md5DuWrapper)) return false;
        var md5 = (md5DuFichier ?? Md5DuFichier)(chemin);
        return md5 is not null && string.Equals(md5, md5DuWrapper.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool MemeChemin(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string? Md5DuFichier(string chemin)
    {
        try
        {
            var info = new FileInfo(chemin);
            if (!info.Exists || info.Length == 0 || info.Length > TailleMaxMd5) return null;
            using var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(System.Security.Cryptography.MD5.HashData(flux)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Poser(PartieMultiplayerCertifiee partie, DateTime maintenant)
    {
        lock (Verrou)
        {
            _posee = (partie, maintenant);
            _derniereMiseEnPlace = maintenant;
        }
    }

    private static DateTime? _derniereMiseEnPlace;

    /// <summary>
    /// Ce moment (l'arrivee d'une attestation du wrapper) est-il apres la derniere pose de partie, donc d'apres le lancement
    /// de la salle ? Une attestation d'avant la pose est celle d'un autre jeu.
    /// </summary>
    public static bool PoseeAvant(DateTime moment)
    {
        lock (Verrou)
        {
            return _derniereMiseEnPlace is { } pose && moment >= pose;
        }
    }

    public static void Oublier()
    {
        lock (Verrou)
        {
            _posee = null;
        }
    }

    /// <summary>La partie posee pour ce lancement, une seule fois ; null si rien n'est pose ou si la pose est trop ancienne.</summary>
    public static PartieMultiplayerCertifiee? Prendre(DateTime maintenant)
    {
        lock (Verrou)
        {
            if (_posee is not { } posee)
            {
                return null;
            }

            _posee = null;
            return maintenant - posee.Quand <= Validite ? posee.Partie : null;
        }
    }

    /// <summary>
    /// Les choix que le depart pret ecrit : ceux des joueurs assis, pour les cles que le catalogue sait ecrire. Un joueur
    /// sans choix garde la valeur de l'etat, qui n'est pas un choix ecrit.
    /// </summary>
    public static IReadOnlyList<ChoixDuDepart> ChoixEcrits(MultiplayerGame jeu, IReadOnlyDictionary<int, IReadOnlyDictionary<string, int>?> choixParPlace)
    {
        var cles = new HashSet<string>((jeu.Choices ?? []).Select(c => c.Key), StringComparer.Ordinal);
        return choixParPlace.OrderBy(p => p.Key)
            .SelectMany(p => (p.Value ?? new Dictionary<string, int>())
                .Where(c => cles.Contains(c.Key))
                .OrderBy(c => c.Key, StringComparer.Ordinal)
                .Select(c => new ChoixDuDepart(p.Key, c.Key, c.Value)))
            .ToList();
    }
}

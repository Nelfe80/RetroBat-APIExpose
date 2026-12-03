namespace RetroBat.Api.Media;

/// <summary>
/// UN JEU RANGE EN DOSSIER « .game » (03/12/2026, Diablo par le coeur DevilutionX NelfePlay) : a la mode de RetroBat, le jeu du
/// joueur est le dossier <c>roms\devilutionx\diablo.game</c> qui contient <c>DIABDAT.MPQ</c>. Pour EmulationStation le jeu est le
/// dossier ; pour le catalogue MULTIPLAYER / ADVENTURE, son CONTENU est le fichier que le dossier contient (md5 de
/// <c>DIABDAT.MPQ</c>) ; pour RetroArch, <c>-rom</c> est ce fichier (le coeur accepte aussi le dossier, mais le fichier evite
/// tout doute du lanceur). Une seule regle, ici, que l'inventaire, le catalogue et le lancement reprennent.
/// </summary>
public static class ContenuDuDossierGame
{
    /// <summary>Les fichiers de contenu reconnus dans un dossier « .game », dans l'ordre de recherche du coeur (Diablo seul : pas Hellfire).</summary>
    public static readonly IReadOnlyList<string> NomsDeContenu = ["DIABDAT.MPQ", "spawn.mpq"];

    public const string Extension = ".game";

    /// <summary>Le chemin est-il, par son nom, celui d'un dossier « .game » ? Pur (le disque n'est pas lu).</summary>
    public static bool EstUnNomDeDossierGame(string? chemin)
        => !string.IsNullOrWhiteSpace(chemin)
           && Path.TrimEndingDirectorySeparator(chemin).EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Le fichier de contenu d'un dossier « .game » (casse du nom indifferente, comme le coeur), ou null : le chemin n'est pas un
    /// dossier de ce genre, ou il ne contient aucun des fichiers connus.
    /// </summary>
    public static string? Fichier(string? chemin)
    {
        if (!EstUnNomDeDossierGame(chemin))
        {
            return null;
        }

        try
        {
            if (!Directory.Exists(chemin))
            {
                return null;
            }

            foreach (var nom in NomsDeContenu)
            {
                var trouve = Directory.EnumerateFiles(chemin!, "*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), nom, StringComparison.OrdinalIgnoreCase));
                if (trouve is not null)
                {
                    return trouve;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Un dossier illisible n'est pas un jeu reconnu.
        }

        return null;
    }

    /// <summary>
    /// Le chemin qu'on passe au lanceur et qu'on mesure : le fichier de contenu d'un dossier « .game », sinon le chemin tel quel
    /// (un fichier de ROM ordinaire ne change jamais).
    /// </summary>
    public static string Contenu(string chemin) => Fichier(chemin) ?? chemin;
}

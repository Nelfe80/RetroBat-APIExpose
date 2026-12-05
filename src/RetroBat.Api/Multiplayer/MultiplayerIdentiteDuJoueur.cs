using System.Text;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// L'IDENTITE DU JOUEUR POUR UN COEUR QUI GARDE LES HEROS (Diablo, DevilutionX NelfePlay nelfeplay.5, CONTRAT_COEUR_API.md §2). Aucune option
/// du coeur ne peut porter un texte libre (RetroArch n'admet que les valeurs listees) : l'API ECRIT, avant CHAQUE lancement et sur CHAQUE
/// borne (hote et invites), un fichier <c>player.ini</c> dans le dossier de sauvegardes de la partie :
/// <code>
/// id=&lt;poignee du compte du joueur de cette borne&gt;
/// name=&lt;pseudo du joueur&gt;
/// </code>
/// <c>id</c> est l'identite STABLE : c'est elle qui rend a chacun sa place et son heros d'une seance a l'autre, quel que soit l'hote ou
/// l'ordre de connexion ; jamais le pseudo, qui peut changer. <c>name</c> est le nom du heros d'un joueur NEUF. Le catalogue designe le
/// fichier (<c>identity_file</c> du jeu, relatif au dossier de sauvegardes). Hors Adventure (MULTIPLAYER en partie libre), le dossier de
/// sauvegardes est propre au jeu (<c>state\nelfeplay\multiplayer\saves\&lt;jeu&gt;</c>) : les heros d'une partie libre s'y gardent d'une
/// partie a l'autre, sans toucher aux sauvegardes ordinaires du joueur (ni a celles de l'exe autonome de DevilutionX).
/// </summary>
public static class MultiplayerIdentiteDuJoueur
{
    /// <summary>Les limites du coeur : 64 octets pour l'identite, 15 caracteres latins de base pour le nom du heros.</summary>
    internal const int IdentiteMax = 64;

    internal const int NomMax = 15;

    private const string NomParDefaut = "player";

    /// <summary>Le dossier de sauvegardes d'un jeu en partie libre (MULTIPLAYER). Pur.</summary>
    public static string DossierDesSauvegardes(MultiplayerGame jeu)
        => Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "multiplayer", "saves", NomDeDossier(jeu.Id));

    /// <summary>L'identifiant d'un jeu devient un nom de dossier : lettres, chiffres, « - », « _ » et « . » seulement. Pur.</summary>
    internal static string NomDeDossier(string id)
    {
        var nom = new string((id ?? string.Empty).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('.', '-');
        return nom.Length == 0 || nom.Contains("..", StringComparison.Ordinal) ? "jeu" : nom;
    }

    /// <summary>
    /// Les reglages du lanceur d'une partie LIBRE d'un jeu qui garde l'identite du joueur : ses sauvegardes dans son dossier propre, sans
    /// tri par coeur ni par contenu (le chemin de <c>player.ini</c> est alors connu). Null : le jeu n'a pas de fichier d'identite.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ReglagesDuLanceur(MultiplayerGame jeu)
        => jeu.IdentityFile is { Length: > 0 }
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["retroarch.savefile_directory"] = DossierDesSauvegardes(jeu),
                ["retroarch.sort_savefiles_enable"] = "false",
                ["retroarch.sort_savefiles_by_content_enable"] = "false",
            }
            : null;

    /// <summary>
    /// Le nom du heros tel que le coeur le garde : lettres latines de base, chiffres et <c>_ - . ! ' ( ) [ ]</c>, 15 au plus ; vide ou refuse,
    /// « player ». Pur.
    /// </summary>
    public static string NomDuHeros(string? pseudo)
    {
        var propre = new string((pseudo ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || "_-.!'()[]".Contains(c)).Take(NomMax).ToArray());
        return propre.Length == 0 ? NomParDefaut : propre;
    }

    /// <summary>
    /// L'identite stable : la poignee du compte, sans saut de ligne ni caractere de controle, 64 octets au plus ; sans poignee, le pseudo.
    /// Pur.
    /// </summary>
    public static string Identite(string? poignee, string? pseudo)
    {
        var retenue = Nettoyer(poignee);
        return retenue.Length > 0 ? retenue : Nettoyer(pseudo) is { Length: > 0 } duPseudo ? duPseudo : NomParDefaut;
    }

    private static string Nettoyer(string? texte)
    {
        var sain = new string((texte ?? string.Empty).Where(c => c >= ' ' && c != '\u007f').ToArray()).Trim();
        while (Encoding.UTF8.GetByteCount(sain) > IdentiteMax)
        {
            sain = sain[..^1];
        }

        return sain;
    }

    /// <summary>Le contenu de <c>player.ini</c> (UTF-8, lignes terminees par « \n »). Pur.</summary>
    public static string Contenu(string? poignee, string? pseudo)
        => "id=" + Identite(poignee, pseudo) + "\nname=" + NomDuHeros(pseudo) + "\n";

    /// <summary>
    /// <c>player.ini</c> d'une aventure en BRANCHES (nelfeplay.6, v2.1 §V3.3) : <c>id</c> et <c>name</c> comme ci-dessus, plus <c>seat</c> (la place stable du
    /// joueur dans la branche), <c>takes_over</c> (le heros d'un absent qu'il reprend), <c>branch</c> et <c>parent_branch</c>. Sans plan definitif ou sans sa
    /// place, rien de plus (le coeur retombe sur l'identite puis sur la place de salle). Pur.
    /// </summary>
    public static string Contenu(string? poignee, string? pseudo, RetroBat.Api.Adventure.AdventurePlan? plan)
        => Contenu(poignee, pseudo) + RetroBat.Api.Adventure.AdventureDiabloBranches.LignesDeLaBranche(plan, poignee);

    /// <summary>Le chemin d'un fichier sous un dossier, ou null s'il en sortirait (le nom vient du Data Pack). Pur.</summary>
    internal static string? CheminSous(string dossier, string? relatif)
    {
        if (!Adventure.AdventureGroupe.RelatifSur(relatif))
        {
            return null;
        }

        var racine = Path.GetFullPath(dossier).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var chemin = Path.GetFullPath(Path.Combine(racine, relatif!.Replace('/', Path.DirectorySeparatorChar)));
        return chemin.StartsWith(racine, StringComparison.OrdinalIgnoreCase) ? chemin : null;
    }

    /// <summary>
    /// Ecrit <c>player.ini</c> du joueur de cette borne (la place « You » de la gameroom) sous le dossier de sauvegardes. Rend le chemin
    /// ecrit, ou null : fichier refuse par le catalogue ou disque en defaut. Un echec n'empeche pas la partie : le coeur retombe alors sur
    /// le nom d'utilisateur de RetroArch (le pseudo de la borne) et sur la place de la gameroom.
    /// </summary>
    public static string? Poser(MultiplayerGame jeu, MultiplayerRoom room, string dossierDesSauvegardes, string? lignesEnPlus = null)
    {
        var chemin = CheminSous(dossierDesSauvegardes, jeu.IdentityFile);
        if (chemin is null)
        {
            return null;
        }

        var moi = room.Players.FirstOrDefault(j => j.You);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
            var temporaire = chemin + ".nelfeplay-tmp";
            // Les heros personnels (Diablo en Adventure) : hero_class= et start_level= viennent de la preparation des heros.
            File.WriteAllText(temporaire, Contenu(moi?.Handle, moi?.Pseudo, room.Adventure?.Plan) + (lignesEnPlus ?? string.Empty), new UTF8Encoding(false));
            File.Move(temporaire, chemin, overwrite: true);
            return chemin;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

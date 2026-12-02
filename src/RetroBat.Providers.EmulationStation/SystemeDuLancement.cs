using RetroBat.Domain.Models;

namespace RetroBat.Providers.EmulationStation;

/// <summary>
/// Le systeme de la partie qui demarre. Il vient du LANCEMENT (l'argument <c>-system</c> d'emulatorLauncher, puis le dossier
/// <c>roms\&lt;systeme&gt;</c> du chemin de la ROM), jamais d'abord de la derniere selection d'ES : un jeu lance depuis une
/// collection, par l'API ou par un defi n'est pas celui que le menu montrait. Speedbull, 01/12 : Chase H.Q. lance 3 s apres
/// la selection de Tetris (<c>gb</c>) etait vu sous <c>gb</c>, les reglages certifies n'ont pas ete poses et le site a refuse
/// le record (<c>settings.game_changed</c>). La selection ne sert qu'a defaut de tout autre indice.
/// </summary>
public static class SystemeDuLancement
{
    public const string Inconnu = "unknown";

    public static string Resoudre(string? selection, LaunchDetails? lancement, string? cheminRom, string? racineRoms)
    {
        if (!string.IsNullOrWhiteSpace(lancement?.System)) return lancement!.System.Trim();

        var dossier = DuChemin(cheminRom, racineRoms);
        if (dossier.Length > 0) return dossier;

        return string.IsNullOrWhiteSpace(selection) ? Inconnu : selection.Trim();
    }

    /// <summary>Le premier dossier sous la racine des ROMs, ou vide quand le chemin n'y est pas (ou n'a pas de sous-dossier).</summary>
    public static string DuChemin(string? cheminRom, string? racineRoms)
    {
        if (string.IsNullOrWhiteSpace(cheminRom) || string.IsNullOrWhiteSpace(racineRoms)) return string.Empty;
        try
        {
            var racine = Path.GetFullPath(racineRoms)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var complet = Path.GetFullPath(cheminRom);
            if (!complet.StartsWith(racine, StringComparison.OrdinalIgnoreCase)) return string.Empty;
            var parts = complet[racine.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return parts.Length > 1 ? parts[0] : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}

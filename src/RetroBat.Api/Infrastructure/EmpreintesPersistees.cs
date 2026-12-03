using System.Collections.Concurrent;
using System.Text.Json;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// LES EMPREINTES DE ROM GARDEES SUR LE DISQUE, POUR LES LISTES SEULEMENT (nettoyage disque 1.9.239). Au demarrage de l'API, tout ce qui
/// est sous 64 Mo etait relu en entier pour reconnaitre les jeux des collections. Ici, la valeur est retrouvee par (chemin, taille, date,
/// plafond, regle) : un fichier qui change de taille ou de date est relu.
///
/// PERIMETRE : identification et listes (collections World Scoring, MULTIPLAYER, Adventure) uniquement. Un fichier peut changer en gardant sa
/// taille et sa date : tout chemin qui CERTIFIE (passeport, attestation, defis, fantomes, temoins) appelle
/// <c>EmpreintesDuContenu</c> et calcule pour de bon ; il ne lit jamais cette table.
/// </summary>
internal static class EmpreintesPersistees
{
    internal static string Chemin { get; set; } = Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay", "empreintes-des-roms.json");

    private const int Plafond = 30000;
    private static readonly TimeSpan IntervalleMini = TimeSpan.FromSeconds(60);
    private static readonly object Verrou = new();
    private static ConcurrentDictionary<string, (string? Md5, string? SansEnTete)>? _table;
    private static bool _sale;
    private static DateTime _dernierEnregistrement = DateTime.MinValue;

    private sealed class Ligne { public string? M { get; set; } public string? S { get; set; } }

    private static ConcurrentDictionary<string, (string? Md5, string? SansEnTete)> Table()
    {
        if (_table is { } t) return t;
        lock (Verrou)
        {
            if (_table is { } deja) return deja;
            var table = new ConcurrentDictionary<string, (string? Md5, string? SansEnTete)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(Chemin) && JsonSerializer.Deserialize<Dictionary<string, Ligne>>(File.ReadAllText(Chemin)) is { } lues)
                    foreach (var (cle, l) in lues)
                        if (!string.IsNullOrEmpty(l.M)) table[cle] = (l.M, l.S);
            }
            catch (Exception) { /* table illisible : on repart de zero, les empreintes se recalculent */ }
            _table = table;
            return table;
        }
    }

    internal static bool TryGet(string cle, out (string? Md5, string? SansEnTete) valeur) => Table().TryGetValue(cle, out valeur);

    /// <summary>Retient une empreinte (jamais un resultat vide : un fichier tenu ou illisible ne s'ecrit pas) et ecrit si assez de temps a passe.</summary>
    internal static void Poser(string cle, (string? Md5, string? SansEnTete) valeur)
    {
        if (string.IsNullOrEmpty(valeur.Md5)) return;
        var table = Table();
        if (table.TryGetValue(cle, out var avant) && avant == valeur) return;
        table[cle] = valeur;
        lock (Verrou) { _sale = true; }
        Enregistrer(false);
    }

    /// <summary>Ecrit la table (tmp puis remplacement) si elle a change ; au plus une fois par minute sauf <paramref name="force"/>. Les fichiers disparus s'oublient.</summary>
    internal static void Enregistrer(bool force)
    {
        try
        {
            Dictionary<string, Ligne> aEcrire;
            lock (Verrou)
            {
                if (!_sale || _table is null) return;
                if (!force && DateTime.UtcNow - _dernierEnregistrement < IntervalleMini) return;
                _dernierEnregistrement = DateTime.UtcNow;
                _sale = false;
                aEcrire = new Dictionary<string, Ligne>(StringComparer.OrdinalIgnoreCase);
                foreach (var (cle, v) in _table)
                {
                    var fichier = cle.Split('|')[0];
                    if (aEcrire.Count < Plafond && File.Exists(fichier)) aEcrire[cle] = new Ligne { M = v.Md5, S = v.SansEnTete };
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Chemin)!);
            var tmp = Chemin + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(aEcrire));
            File.Move(tmp, Chemin, overwrite: true);
        }
        catch (Exception)
        {
            // Table au mieux : elle se reecrira a la prochaine empreinte.
            lock (Verrou) { _sale = true; }
        }
    }

    /// <summary>Pour les essais : oublie la table en memoire (pas le fichier).</summary>
    internal static void Oublier()
    {
        lock (Verrou) { _table = null; _sale = false; _dernierEnregistrement = DateTime.MinValue; }
    }
}

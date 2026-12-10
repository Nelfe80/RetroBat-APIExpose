using System.Globalization;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Un heros pose pour une seance, tel que la marque de depart le garde (de quoi le deposer meme apres un arret de l'API).</summary>
public sealed record HerosMarque(string HeroId, string Classe, string Nom, string Sha256In, int Niveau);

/// <summary>
/// LA MARQUE DE DEPART D'UNE SEANCE AVEC HEROS (10/12, <c>depot_attendu.json</c> dans le dossier <c>adventure</c> du coeur) : posee au depart, retiree quand le
/// depot est consomme (depose, inchange, range dans <c>perdus</c>). Elle reste si le site est injoignable ou si l'API s'arrete pendant la seance : le rattrapage
/// (<see cref="HerosDeSeance.RattraperAsync"/>) la relit, ainsi la sauvegarde du heros joue n'est jamais oubliee.
/// </summary>
public sealed record MarqueDeDepart(string Seance, string Univers, DateTime DebutUtc, IReadOnlyList<HerosMarque> Heros);

/// <summary>Le heros joue tel que la fin de seance le retrouve : l'archive native, le niveau connu, d'ou il vient.</summary>
public sealed record HerosRetrouve(byte[] Octets, int Niveau, string Source, int? Experience = null, int? Or = null);

/// <summary>La fin d'une seance avec heros : qui a joue, d'ou elle partait, combien de temps, ce que le depot a rendu, ce que l'on sait du heros apres (null : archive opaque).</summary>
public sealed record ExpeditionFinie(string Cle, string Univers, string? HeroId, string? Nom, string? Classe, bool DepuisLeHavre, DateTime DebutUtc, DateTime FinUtc, string Suite,
    int? NiveauApres, int? ExperienceApres, int? OrApres, string DossierDuCoeur);

/// <summary>CALCULS PURS du depot du heros apres une expedition (aucun disque, reseau ni horloge, hors <see cref="LireLaMarque"/> qui ne lit que du texte).</summary>
public static class ExpeditionDepotPur
{
    public const string NomDeLaMarque = "depot_attendu.json";

    /// <summary>Le fichier de sauvegarde du heros que le coeur ecrit : <c>multi_N.sv</c> (archive native du heros local, meme forme que <c>hero.out</c>). Pur.</summary>
    public static bool EstUneSauvegardeDeHeros(string nom)
        => nom.StartsWith("multi_", StringComparison.OrdinalIgnoreCase) && nom.EndsWith(".sv", StringComparison.OrdinalIgnoreCase)
           && nom.Length > 9 && nom[6..^3].All(char.IsAsciiDigit);

    /// <summary>La plus recente des sauvegardes ecrites depuis le depart de la seance (une marge d'une minute avant), ou null. Pur.</summary>
    public static string? ChoisirLaSauvegarde(IEnumerable<(string Chemin, DateTime EcritUtc)> fichiers, DateTime debutUtc)
        => fichiers.Where(f => f.EcritUtc >= debutUtc - TimeSpan.FromMinutes(1)).OrderByDescending(f => f.EcritUtc).Select(f => f.Chemin).FirstOrDefault();

    /// <summary>Le niveau a deposer : jamais moins que celui du depart, ni que celui que <c>hero.json</c> annonce. Pur.</summary>
    public static int NiveauDuDepot(int niveauDeDepart, int? niveauLu) => Math.Max(Math.Max(1, niveauDeDepart), niveauLu ?? 0);

    /// <summary>
    /// Quel heros vaut la version suivante : le <c>hero.out</c> du dernier enregistrement de groupe, sauf si la sauvegarde du heros est PLUS RECENTE de plus de
    /// 5 s (le joueur a joue apres, jusqu'a la sortie). Pur : renvoie vrai quand c'est la sauvegarde qui l'emporte.
    /// </summary>
    public static bool LaSauvegardeEmporte(DateTime? heroOutUtc, DateTime? sauvegardeUtc)
        => sauvegardeUtc is { } s && (heroOutUtc is not { } h || s > h + TimeSpan.FromSeconds(5));

    public static string EcrireLaMarque(MarqueDeDepart marque)
    {
        var heros = new JsonArray();
        foreach (var h in marque.Heros)
        {
            heros.Add(new JsonObject { ["hero_id"] = h.HeroId, ["class"] = h.Classe, ["name"] = h.Nom, ["sha256_in"] = h.Sha256In, ["level"] = h.Niveau });
        }

        return new JsonObject
        {
            ["v"] = 1,
            ["session"] = marque.Seance,
            ["universe"] = marque.Univers,
            ["start"] = marque.DebutUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["heroes"] = heros,
        }.ToJsonString();
    }

    public static MarqueDeDepart? LireLaMarque(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o || o["start"]?.GetValue<string>() is not { } debut
                || !DateTime.TryParse(debut, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var quand)
                || o["heroes"] is not JsonArray liste)
            {
                return null;
            }

            var heros = new List<HerosMarque>();
            foreach (var n in liste.OfType<JsonObject>())
            {
                if (n["hero_id"]?.GetValue<string>() is { } id && n["class"]?.GetValue<string>() is { } classe && n["sha256_in"]?.GetValue<string>() is { } sha)
                {
                    heros.Add(new HerosMarque(id, classe, n["name"]?.GetValue<string>() ?? string.Empty, sha, n["level"]?.GetValue<int>() ?? 1));
                }
            }

            return new MarqueDeDepart(o["session"]?.GetValue<string>() ?? string.Empty, o["universe"]?.GetValue<string>() ?? string.Empty, quand, heros);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

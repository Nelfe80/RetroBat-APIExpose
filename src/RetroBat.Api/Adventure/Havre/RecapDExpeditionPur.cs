using System.Globalization;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Le heros tel que le havre l'a laisse en partant (<c>hero.json</c> de la sortie) : le « avant » du recapitulatif d'une expedition.</summary>
public sealed record SortieDuHavre(string Univers, string HeroId, string Nom, string Classe, int Niveau, int? Experience, int? Or, DateTime QuandUtc);

/// <summary>
/// LE RECAPITULATIF D'UNE EXPEDITION (<c>recap.json</c>, 10/12) : ecrit par l'API dans le dossier d'echange du havre AVANT la relance, lu et affiche par le coeur a l'arrivee
/// (le coeur le supprime ensuite, l'API l'efface a la sortie du havre). Format v1, tout champ inconnu vaut <c>null</c> (jamais une valeur inventee) :
/// <code>
/// {"v":1,"t":ms,"universe":"diablo","session":"&lt;salle&gt;","hero":{"id","name","class"},"duration_s":1480,
///  "before":{"level","experience","gold"},"after":{"level","experience","gold"}|null,"gained":{"levels","experience","gold"}|null,
///  "depth":9|null,"kills":null,"items_new":null,"quests":{"completed":["lazarus","fleshdoom"]},"deposit":"personal"}
/// </code>
/// <c>after</c> et <c>gained</c> ne sont donnes que si l'API lit le heros d'apres (<c>hero.json</c> d'un enregistrement de groupe) : sinon le coeur compare <c>before</c> a son heros charge
/// (l'archive native reste opaque pour l'API). <c>kills</c>, <c>items_new</c> et <c>depth</c> : recopies du <c>hero.json</c> du coeur d'aventure (solo relance) quand il les donne, sinon null (le coeur cache la ligne). Calculs PURS.
/// </summary>
public static class RecapDExpeditionPur
{
    public const string NomDuFichier = "recap.json";

    /// <summary>Le recapitulatif de l'expedition <paramref name="fin"/>, <paramref name="avant"/> etant le heros a la sortie du havre (null : inconnu), <paramref name="progression"/> le <c>progress.json</c> du coeur.</summary>
    public static string Composer(ExpeditionFinie fin, SortieDuHavre? avant, string? progression, DateTime maintenantUtc, string? heroJsonDeLAventure = null)
    {
        // Aventure solo RELANCEE : le coeur d'aventure ecrit kills, items_new et deepest dans son hero.json (10/12) ; l'API les recopie (rien d'invente si absents).
        var (tues, objets, objetsEnPlus, plusProfond) = ExpeditionSurPlacePur.DuHeroJsonDeLAventure(heroJsonDeLAventure);
        int? profondeur = null;
        var faites = new JsonArray();
        try
        {
            if (!string.IsNullOrWhiteSpace(progression) && JsonNode.Parse(progression) is JsonObject p)
            {
                profondeur = p["depth"] is JsonValue d && d.TryGetValue<int>(out var etage) && etage is >= 0 and <= HavreEtatPur.ProfondeurMax ? etage : null;
                foreach (var nom in new[] { "lazarus", "fleshdoom" })
                {
                    if (p[nom] is JsonValue v && v.TryGetValue<string>(out var etat) && etat == "tue")
                    {
                        faites.Add(nom);
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        var niveauAvant = avant?.Niveau;
        JsonNode? apres = null;
        JsonNode? gagne = null;
        if (fin.NiveauApres is { } niveauApres)
        {
            apres = new JsonObject { ["level"] = niveauApres, ["experience"] = fin.ExperienceApres, ["gold"] = fin.OrApres };
            gagne = new JsonObject
            {
                ["levels"] = niveauAvant is { } n ? Math.Max(0, niveauApres - n) : null,
                ["experience"] = avant?.Experience is { } xa && fin.ExperienceApres is { } xb ? Math.Max(0, xb - xa) : null,
                ["gold"] = avant?.Or is { } oa && fin.OrApres is { } ob ? ob - oa : null,
            };
        }

        if (plusProfond is { } profond)
        {
            profondeur = Math.Max(profondeur ?? 0, profond);
        }

        var recap = new JsonObject
        {
            ["v"] = 1,
            ["t"] = new DateTimeOffset(DateTime.SpecifyKind(maintenantUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(),
            ["universe"] = fin.Univers,
            ["session"] = fin.Cle,
            ["hero"] = new JsonObject { ["id"] = fin.HeroId, ["name"] = fin.Nom ?? avant?.Nom, ["class"] = fin.Classe ?? avant?.Classe },
            ["duration_s"] = Math.Max(0, (int) (fin.FinUtc - fin.DebutUtc).TotalSeconds),
            ["before"] = avant is null ? null : new JsonObject { ["level"] = avant.Niveau, ["experience"] = avant.Experience, ["gold"] = avant.Or },
            ["after"] = apres,
            ["gained"] = gagne,
            ["depth"] = profondeur,
            ["kills"] = tues,
            ["items_new"] = objets,
            ["quests"] = new JsonObject { ["completed"] = faites },
            ["deposit"] = fin.Suite,
        };
        if (objetsEnPlus is { } enPlus && objets is not null)
        {
            recap["items_more"] = enPlus;
        }

        return recap.ToJsonString();
    }

    /// <summary>La sortie du havre lue dans <c>hero.json</c> (avant son effacement) ; null si le heros ou son fichier est inconnu. Pur.</summary>
    public static SortieDuHavre? DepuisLaSortie(string univers, string heroId, string nomRepli, string classeRepli, int niveauRepli, string? heroJson, DateTime quandUtc)
    {
        var meta = HavrePur.LireHeroJson(heroJson);
        return meta is null
            ? new SortieDuHavre(univers, heroId, nomRepli, classeRepli, niveauRepli, null, null, quandUtc)
            : new SortieDuHavre(univers, heroId, string.IsNullOrEmpty(meta.Nom) ? nomRepli : meta.Nom, meta.Classe, meta.Niveau, meta.Experience, meta.Or, quandUtc);
    }

    internal static string Nombre(int n) => n.ToString(CultureInfo.InvariantCulture);
}

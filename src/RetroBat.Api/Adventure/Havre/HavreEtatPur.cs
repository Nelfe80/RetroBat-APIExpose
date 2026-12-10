using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Le resultat d'une fusion : l'ensemble fusionne, les cles ecartees (nom ou valeur invalide), et <c>TropGros</c> (plus de 2 Ko : rien n'est retenu).</summary>
public sealed record FusionDeLEtat(IReadOnlyDictionary<string, string> Cles, IReadOnlyList<string> Ecartees, bool TropGros);

/// <summary>L'etat du havre d'un joueur tel que le site le rend.</summary>
public sealed record EtatDuHavre(int Rev, IReadOnlyDictionary<string, string> Cles);

/// <summary>
/// L'ETAT DU HAVRE GARDE PAR JOUEUR ET PAR UNIVERS (lot 10a des quetes de Tremain ; <c>CONTRAT_ETAT_HAVRE.md</c> §3, §4, §5, §8). Calculs PURS (aucun disque, reseau ni
/// horloge) : filtre des cles, fusion MONOTONE (un fait ne se defait jamais), lecture de ce que le coeur emet, lignes de <c>player.ini</c>. Les memes regles sont
/// celles du site (<c>haven/state/put</c>) ; les deux testent <c>vecteurs_etat.json</c>.
/// </summary>
public static class HavreEtatPur
{
    /// <summary>La taille maximale de l'ensemble serialise (objet JSON plat), en octets.</summary>
    public const int TailleMax = 2048;

    public const int ProfondeurMax = 16;

    private const string Tremain = "tremain";
    private const string Dites = "tremain.dites";
    private const string Profondeur = "profondeur";
    private const string Etape = "gillian.etape";
    private const string Approche = "gillian.approche";
    private const string Capitaines = "gillian.capitaines";
    private const string Cathedrale = "state.cathedral";
    private const string ApresTremain = "apres_tremain";

    /// <summary>Le nom d'une cle : minuscules, chiffres, « _ » et « . », 1 a 40 caracteres. Pur.</summary>
    public static bool NomValide(string? nom) => nom is { Length: >= 1 and <= 40 } && nom.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.');

    /// <summary>Une valeur : minuscules, chiffres, « _ », « , » et « . », 64 caracteres au plus (jamais de saut de ligne). Pur.</summary>
    public static bool ValeurValide(string? valeur) => valeur is { Length: <= 64 } && valeur.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or ',' or '.');

    /// <summary>Une cle que l'API sait traiter : une de la liste ou un <c>state.*</c>. Les autres sont ignorees sans bruit. Pur.</summary>
    public static bool Connue(string nom) => nom is Tremain or Dites or "fleshdoom" or "lazarus" or Profondeur or "lightforge" or Etape or Approche or Capitaines or "shadowfang" || nom.StartsWith("state.", StringComparison.Ordinal) && nom.Length > 6;

    /// <summary>Les entiers 1 a 9 d'une liste « 1,5,4 » (les autres morceaux sont ecartes), sans doublon. Pur.</summary>
    internal static SortedSet<int> Repliques(string? liste)
    {
        var ensemble = new SortedSet<int>();
        foreach (var morceau in (liste ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(morceau, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 9)
            {
                ensemble.Add(n);
            }
        }

        return ensemble;
    }

    /// <summary>
    /// Fusionne <paramref name="depose"/> dans <paramref name="stocke"/> (CONTRAT §8, regles du §3) : <c>tremain</c> mort, <c>fleshdoom</c>/<c>lazarus</c> tue,
    /// <c>lightforge</c> donnee et <c>state.cathedral</c> apres_tremain sont definitifs ; <c>tremain.dites</c> en union ; <c>profondeur</c> au maximum ; les autres
    /// <c>state.*</c> au dernier ecrit ; une autre cle est ignoree. Commutative pour les cles monotones, idempotente. Pur.
    /// </summary>
    public static FusionDeLEtat Fusionner(IReadOnlyDictionary<string, string>? stocke, IReadOnlyDictionary<string, string>? depose)
    {
        var resultat = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (cle, valeur) in stocke ?? new Dictionary<string, string>())
        {
            if (NomValide(cle) && ValeurValide(valeur) && Connue(cle))
            {
                resultat[cle] = valeur;
            }
        }

        var ecartees = new List<string>();
        foreach (var (cle, valeur) in depose ?? new Dictionary<string, string>())
        {
            if (!NomValide(cle) || !ValeurValide(valeur))
            {
                ecartees.Add(cle);
                continue;
            }

            if (!Connue(cle))
            {
                continue;
            }

            resultat.TryGetValue(cle, out var avant);
            switch (cle)
            {
                case Tremain:
                    if (valeur == "mort")
                    {
                        resultat[cle] = "mort";
                    }

                    break;
                case "fleshdoom" or "lazarus":
                    if (valeur == "tue")
                    {
                        resultat[cle] = "tue";
                    }

                    break;
                case "lightforge":
                    if (valeur == "donnee")
                    {
                        resultat[cle] = "donnee";
                    }

                    break;
                case "shadowfang":
                    // Fait acquis : l'epee est portee par le heros ; toute autre valeur est sans effet (comme les drapeaux).
                    if (valeur == "porte")
                    {
                        resultat[cle] = "porte";
                    }

                    break;
                case Approche:
                    // Choix de Gillian (quiet ou answer) : le premier garde ; une autre valeur est ecartee.
                    if (valeur is not ("quiet" or "answer"))
                    {
                        ecartees.Add(cle);
                    }
                    else if (string.IsNullOrEmpty(avant))
                    {
                        resultat[cle] = valeur;
                    }

                    break;
                case Etape or Capitaines:
                    // Etape de l'histoire de Gillian (au plus 10) et capitaines de la galerie (0 a 10) : jamais en arriere, comme la profondeur.
                    if (!CompteurValide(valeur, 10, out var compte))
                    {
                        ecartees.Add(cle);
                    }
                    else if (!CompteurValide(avant, 10, out var ancienCompte) || compte > ancienCompte)
                    {
                        resultat[cle] = compte.ToString(CultureInfo.InvariantCulture);
                    }

                    break;
                case Dites:
                    var union = Repliques(avant);
                    union.UnionWith(Repliques(valeur));
                    if (union.Count > 0)
                    {
                        resultat[cle] = string.Join(',', union);
                    }

                    break;
                case Profondeur:
                    if (!ProfondeurValide(valeur, out var n))
                    {
                        ecartees.Add(cle);
                    }
                    else if (!ProfondeurValide(avant, out var ancien) || n > ancien)
                    {
                        resultat[cle] = n.ToString(CultureInfo.InvariantCulture);
                    }

                    break;
                case Cathedrale:
                    if (avant != ApresTremain)
                    {
                        resultat[cle] = valeur;
                    }

                    break;
                default:
                    resultat[cle] = valeur;
                    break;
            }
        }

        return new FusionDeLEtat(resultat, ecartees, Encoding.UTF8.GetByteCount(Serialiser(resultat)) > TailleMax);
    }

    /// <summary>Une profondeur : 1 ou 2 chiffres (jamais « 016 »), 16 au plus (comme le site : <c>^[0-9]{1,2}$</c>). Pur.</summary>
    internal static bool ProfondeurValide(string? texte, out int n)
    {
        n = 0;
        return texte is { Length: 1 or 2 } && texte.All(char.IsAsciiDigit) && int.TryParse(texte, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n <= ProfondeurMax;
    }

    /// <summary>Un compteur : 1 ou 2 chiffres (jamais « 05 »), au plus <paramref name="max"/>. Pur.</summary>
    internal static bool CompteurValide(string? texte, int max, out int n)
    {
        n = 0;
        return texte is { Length: 1 or 2 } && texte.All(char.IsAsciiDigit) && (texte.Length == 1 || texte[0] != '0') && int.TryParse(texte, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n <= max;
    }

    /// <summary>Les deux ensembles sont-ils les memes ? Pur.</summary>
    public static bool Egaux(IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b)
        => a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var v) && v == p.Value);

    /// <summary>L'ensemble en objet JSON plat, cles triees. Pur.</summary>
    public static string Serialiser(IReadOnlyDictionary<string, string> cles)
    {
        var o = new JsonObject();
        foreach (var (cle, valeur) in cles.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            o[cle] = valeur;
        }

        return o.ToJsonString();
    }

    /// <summary>
    /// Un objet JSON plat (comme le site : un texte est gardé, un ENTIER est rendu en texte, <c>12</c> -> <c>"12"</c> ; un tableau, un objet, <c>null</c>,
    /// un booleen ou un nombre non entier sont ECARTES et leur cle rendue dans <paramref name="ecartees"/>). Vide si illisible. Pur.
    /// </summary>
    public static Dictionary<string, string> LireClesEtEcartees(JsonNode? noeud, List<string> ecartees)
    {
        var cles = new Dictionary<string, string>(StringComparer.Ordinal);
        if (noeud is JsonObject o)
        {
            foreach (var (cle, valeur) in o)
            {
                if (valeur is JsonValue v && v.TryGetValue<string>(out var s))
                {
                    cles[cle] = s;
                }
                else if (valeur is JsonValue n && n.GetValueKind() == JsonValueKind.Number && n.TryGetValue<long>(out var l))
                {
                    cles[cle] = l.ToString(CultureInfo.InvariantCulture);
                }
                else
                {
                    ecartees.Add(cle);
                }
            }
        }

        return cles;
    }

    /// <summary>Un objet JSON plat de textes (voir <see cref="LireClesEtEcartees"/>), sans les cles ecartees. Pur.</summary>
    public static Dictionary<string, string> LireCles(JsonNode? noeud) => LireClesEtEcartees(noeud, []);

    /// <summary>Le fichier d'etat enregistre sur disque (<c>{"v":1,...,"cles":{}}</c>) ; vide s'il est illisible. Pur.</summary>
    public static Dictionary<string, string> LireLeFichier(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) ? [] : LireCles((JsonNode.Parse(json) as JsonObject)?["cles"]);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Le contenu du fichier d'etat local. Pur.</summary>
    public static string EcrireLeFichier(string univers, string joueur, IReadOnlyDictionary<string, string> cles, DateTime maintenantUtc, int rev)
        => new JsonObject
        {
            ["v"] = 1,
            ["univers"] = univers,
            ["joueur"] = joueur,
            ["rev"] = rev,
            ["maj"] = maintenantUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            ["cles"] = JsonNode.Parse(Serialiser(cles)),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Le numero de revision d'un fichier d'etat local ; 0 si absent. Pur.</summary>
    public static int RevDuFichier(string? json)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(json) && JsonNode.Parse(json) is JsonObject o && o["rev"] is JsonValue v && v.TryGetValue<int>(out var rev) ? rev : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary><c>haven\state.out.json</c> du coeur (<c>{"t","keys":{}}</c>) : <c>t</c> et les cles ; null s'il est illisible ou sans <c>t</c>. Pur.</summary>
    public static (long T, Dictionary<string, string> Cles)? LireLaSortieDuHavre(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o || o["t"] is not JsonValue t || !t.TryGetValue<long>(out var ms))
            {
                return null;
            }

            return (ms, LireCles(o["keys"]));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>adventure\progress.json</c> du coeur (<c>{"t","depth","lazarus","fleshdoom"}</c>, lot 10b) : les cles d'etat qu'il porte (<c>profondeur</c>, <c>lazarus</c>,
    /// <c>fleshdoom</c>) ; vide s'il est absent ou illisible. Pur.
    /// </summary>
    public static Dictionary<string, string> LaProgressionDeLAventure(string? json)
    {
        var cles = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o)
            {
                return cles;
            }

            if (o["depth"] is JsonValue d && d.TryGetValue<int>(out var profondeur) && profondeur is >= 0 and <= ProfondeurMax)
            {
                cles[Profondeur] = profondeur.ToString(CultureInfo.InvariantCulture);
            }

            foreach (var nom in new[] { "lazarus", "fleshdoom" })
            {
                if (o[nom] is JsonValue v && v.TryGetValue<string>(out var etat) && etat == "tue")
                {
                    cles[nom] = "tue";
                }
            }
        }
        catch (JsonException)
        {
        }

        return cles;
    }

    /// <summary>Les lignes de <c>player.ini</c> d'un etat : « cle=valeur », cles triees, valides et connues seulement (jamais <c>id</c>, <c>name</c>...). Pur.</summary>
    public static string Lignes(IReadOnlyDictionary<string, string>? cles)
    {
        var texte = new StringBuilder();
        foreach (var (cle, valeur) in (cles ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (NomValide(cle) && ValeurValide(valeur) && Connue(cle))
            {
                texte.Append(cle).Append('=').Append(valeur).Append('\n');
            }
        }

        return texte.ToString();
    }
}

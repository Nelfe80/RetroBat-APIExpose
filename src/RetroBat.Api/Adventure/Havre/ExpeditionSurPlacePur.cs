using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Les etats d'une expedition sur place (<c>expedition.json</c> du coeur).</summary>
public enum EtatDeLExpedition
{
    Inconnu,

    /// <summary>La porte est franchie, le niveau se charge.</summary>
    Descend,

    /// <summary>Le heros est dans le donjon.</summary>
    EnCours,

    /// <summary>Revenu au havre (portail de ville, escalier ou mort).</summary>
    Revenu,

    /// <summary>Le jeu s'est ferme pendant l'expedition.</summary>
    Abandonnee,
}

/// <summary><c>expedition.json</c> lu : <paramref name="Seq"/> = numero de l'expedition dans la seance du havre, <paramref name="Recap"/> = le recapitulatif du coeur (sous <c>revenu</c> et <c>abandonnee</c>), recopie tel quel.</summary>
public sealed record ExpeditionDuCoeur(long T, int Seq, EtatDeLExpedition Etat, string? Porte, int EtageDeDepart, int Etage, int LePlusProfond, long DebutMs, string? Recap)
{
    /// <summary>Le heros est hors du havre (porte franchie, ou dans le donjon).</summary>
    public bool Dehors => Etat is EtatDeLExpedition.Descend or EtatDeLExpedition.EnCours;
}

/// <summary>
/// L'EXPEDITION SOLO SANS RELANCE (decision du user du 10/12, etude <c>transition\ETUDE.md</c> §3) : le heros descend dans le donjon DANS la partie du havre ; l'API ne
/// lance rien, ne ferme rien, ne depose rien avant la sortie du havre. Calculs PURS : le drapeau de <c>player.ini</c>, la lecture de <c>expedition.json</c>, le lieu,
/// le garde-fou du depot et la copie du <c>hero.json</c> d'une aventure relancee dans <c>recap.json</c>.
/// </summary>
public static class ExpeditionSurPlacePur
{
    public const string NomDuFichier = "expedition.json";

    /// <summary>La ligne de <c>player.ini</c> qui dit au coeur « l'API suit une expedition sans relance » ; un coeur qui ne la connait pas l'ignore (ancien chemin, <c>portal.json</c>).</summary>
    public const string LigneDuDrapeau = "expedition=inplace\n";

    /// <summary>Le havre est-il joue SEUL ? Vrai sans groupe ou avec un groupe d'un seul heros ; faux des qu'un autre membre est la (le groupe relance sous le rideau). Pur.</summary>
    public static bool HavreSeul(InstantaneDuGroupe? groupe) => groupe is null || groupe.Membres.Count <= 1;

    /// <summary>Les lignes a ajouter a <c>player.ini</c> du havre : le drapeau seulement quand le havre est seul. Pur.</summary>
    public static string LignesDuHavre(InstantaneDuGroupe? groupe) => HavreSeul(groupe) ? LigneDuDrapeau : string.Empty;

    /// <summary><c>expedition.json</c> ; null s'il est absent, illisible ou sans <c>seq</c>/<c>state</c> valides (etat inconnu : on ne decide rien). Pur.</summary>
    public static ExpeditionDuCoeur? Lire(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o)
            {
                return null;
            }

            var etat = Texte(o["state"]) switch
            {
                "descending" => EtatDeLExpedition.Descend,
                "underway" => EtatDeLExpedition.EnCours,
                "returned" => EtatDeLExpedition.Revenu,
                "abandoned" => EtatDeLExpedition.Abandonnee,
                _ => EtatDeLExpedition.Inconnu,
            };
            if (etat == EtatDeLExpedition.Inconnu || Entier(o["seq"]) is not { } seq || seq < 1)
            {
                return null;
            }

            return new ExpeditionDuCoeur(Long(o["t"]), seq, etat, Texte(o["door"]), Math.Max(0, Entier(o["start_level"]) ?? 0), Math.Max(0, Entier(o["level"]) ?? 0),
                Math.Max(0, Entier(o["deepest"]) ?? 0), Long(o["started_t"]), o["recap"] is JsonObject r ? r.ToJsonString() : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Le lieu du heros pour le site et le panneau : « expedition » tant qu'il est dehors, « town » sinon. Pur.</summary>
    public static string Lieu(ExpeditionDuCoeur? expedition) => expedition is { Dehors: true } ? "expedition" : "town";

    /// <summary>
    /// Faut-il envoyer la position de <c>me.json</c> au site ? Non pendant l'expedition : ce sont des coordonnees du donjon, les autres bornes dessineraient un fantome
    /// a ce point de LA VILLE. Pur.
    /// </summary>
    public static bool PositionAEnvoyer(ExpeditionDuCoeur? expedition) => expedition is not { Dehors: true };

    /// <summary>
    /// Le coeur a-t-il pris l'expedition en charge (il a ecrit <c>expedition.json</c> pendant CETTE seance, <paramref name="seanceDebutMs"/> = l'entree) ? Alors un
    /// <c>portal.json</c> eventuel n'est plus un depart a relancer. Pur.
    /// </summary>
    public static bool LeCoeurSEnOccupe(bool drapeauPose, ExpeditionDuCoeur? expedition, long seanceDebutMs) => drapeauPose && expedition is { } e && e.T >= seanceDebutMs - 1000;

    /// <summary>
    /// Le depot de la sortie est-il admis ? Jamais un heros d'un niveau INFERIEUR a celui de l'entree (un <c>hero.out</c> d'avant l'expedition, un reste) : il se range
    /// dans <c>perdus</c>. Niveau inconnu : admis (le depot d'avant). Pur.
    /// </summary>
    public static bool DepotAdmis(int niveauALEntree, int? niveauDeLaSortie) => niveauDeLaSortie is not { } n || n >= niveauALEntree;

    /// <summary>
    /// Une aventure solo RELANCEE (ancien chemin) : les champs que le coeur d'aventure ecrit dans son <c>hero.json</c> (<c>kills</c>, <c>items_new</c>, <c>items_more</c>,
    /// <c>deepest</c>), a recopier dans <c>recap.json</c>. Tout champ absent ou invalide vaut null. Pur.
    /// </summary>
    public static (int? Tues, JsonArray? Objets, int? ObjetsEnPlus, int? LePlusProfond) DuHeroJsonDeLAventure(string? heroJson)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(heroJson) || JsonNode.Parse(heroJson) is not JsonObject o)
            {
                return (null, null, null, null);
            }

            var tues = Entier(o["kills"]) is { } k and >= 0 ? k : (int?) null;
            var enPlus = Entier(o["items_more"]) is { } m and >= 0 ? m : (int?) null;
            var profond = Entier(o["deepest"]) is { } d and >= 0 and <= HavreEtatPur.ProfondeurMax ? d : (int?) null;
            JsonArray? objets = null;
            if (o["items_new"] is JsonArray liste)
            {
                objets = new JsonArray();
                foreach (var n in liste.Take(8))
                {
                    if (n is JsonObject objet && Texte(objet["name"]) is { Length: > 0 } nom)
                    {
                        objets.Add(new JsonObject { ["name"] = nom, ["quality"] = Texte(objet["quality"]) ?? "normal" });
                    }
                    else if (n is JsonValue v && v.TryGetValue<string>(out var texte) && texte.Length > 0)
                    {
                        objets.Add(texte);
                    }
                }
            }

            return (tues, objets, enPlus, profond);
        }
        catch (JsonException)
        {
            return (null, null, null, null);
        }
    }

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;

    private static int? Entier(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
}

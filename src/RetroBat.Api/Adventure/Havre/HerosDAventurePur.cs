using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// Ce que le coeur dit du heros qu'il a installe au depart d'une aventure (<c>adventure\heroes\installed.json</c>, nelfeplay heros) :
/// <c>source</c> = <c>personal</c> (le heros personnel pose en <c>&lt;classe&gt;.in</c>), <c>same</c> (monde exact garde : le heros du monde EST le heros
/// personnel, inchange), <c>adventure</c> (le heros de l'aventure, aucun heros personnel de cette classe), <c>new</c> (un heros neuf, choix de classe en jeu).
/// </summary>
public sealed record HeroInstalle(string Source, string Classe, string Nom, int Niveau, string? Sha256In, bool Exact, int EtageDeDepart)
{
    /// <summary>Le heros joue EST le heros personnel : sa fin de seance en est la version suivante, sans condition de niveau.</summary>
    public bool EstLePersonnel => Source is "personal" or "same";
}

/// <summary>Un depart en aventure DEPUIS LE HAVRE : le jeu, la classe du heros que le joueur y avait, l'etage du portail franchi (0 : la ville).</summary>
public sealed record DepartDuHavre(string Jeu, string Classe, int Niveau, DateTime Quand);

/// <summary>
/// LES DEPARTS DU HAVRE EN ATTENTE (05/12) : le panneau note, au moment ou le havre se ferme pour une aventure (portail du chef, decompte de la salle,
/// A maintenu), la classe du heros du havre et l'etage du portail ; la preparation de l'aventure qui suit les prend (une fois) pour poser
/// <c>hero_class=</c> et <c>start_level=</c> dans <c>player.ini</c>. Passe ce delai, la note est oubliee (une aventure lancee bien plus tard ne part pas
/// a l'etage d'un vieux portail).
/// </summary>
public sealed class DepartsDuHavre
{
    public static readonly TimeSpan Validite = TimeSpan.FromMinutes(15);

    private readonly object _verrou = new();
    private DepartDuHavre? _dernier;

    /// <summary>Note un depart. Un second depart du meme jeu sans etage (decompte de la salle) ne remplace pas l'etage d'un portail note juste avant.</summary>
    public void Noter(string jeu, string classe, int niveau, DateTime maintenant)
    {
        lock (_verrou)
        {
            if (niveau == 0 && _dernier is { } avant && avant.Jeu == jeu && maintenant - avant.Quand < Validite)
            {
                niveau = avant.Niveau;
            }

            _dernier = new DepartDuHavre(jeu, classe, niveau, maintenant);
        }
    }

    /// <summary>Oublie la note de ce jeu (un depart qui n'a pas pu se faire : la note ne doit pas coller a une aventure lancee plus tard).</summary>
    public void Oublier(string jeu)
    {
        lock (_verrou)
        {
            if (_dernier?.Jeu == jeu)
            {
                _dernier = null;
            }
        }
    }

    /// <summary>Le depart note pour ce jeu, une seule fois, s'il n'est pas perime.</summary>
    public DepartDuHavre? Prendre(string jeu, DateTime maintenant)
    {
        lock (_verrou)
        {
            var d = _dernier;
            if (d is null || d.Jeu != jeu)
            {
                return null;
            }

            _dernier = null;
            return maintenant - d.Quand < Validite ? d : null;
        }
    }
}

/// <summary>LES HEROS PERSONNELS EN AVENTURE, CALCULS PURS (nelfeplay heros, contrat du havre, ajout du 05/12 « etage et heros »).</summary>
public static class HerosDAventurePur
{
    /// <summary>Les etages ou une partie neuve peut commencer (entrees du donjon de Diablo : cathedrale, catacombes, cavernes, enfer).</summary>
    public static readonly int[] EtagesDeDepart = [1, 5, 9, 13];

    /// <summary>
    /// Les lignes que <c>player.ini</c> ajoute pour le coeur : <c>hero_class=</c> (le heros du havre, si son fichier est pose) et <c>start_level=</c> (l'etage du
    /// portail, si c'est une entree du donjon). Vide : rien a ajouter. Pur.
    /// </summary>
    public static string Lignes(string? classeVoulue, int etage)
    {
        var lignes = string.Empty;
        if (HavrePur.ClasseConnue(classeVoulue) is { } classe)
        {
            lignes += "hero_class=" + classe + "\n";
        }

        if (EtagesDeDepart.Contains(etage))
        {
            lignes += "start_level=" + etage.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n";
        }

        return lignes;
    }

    /// <summary>Le nom du fichier du heros personnel d'une classe, que le coeur cherche dans <c>adventure\heroes\</c>. Null : classe inconnue. Pur.</summary>
    public static string? FichierDeLaClasse(string? classe) => HavrePur.ClasseConnue(classe) is { } c ? c + ".in" : null;

    /// <summary><c>installed.json</c> du coeur ; null s'il est illisible. Pur.</summary>
    public static HeroInstalle? LireInstalle(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || Texte(o, "source") is not { } source || source is not ("personal" or "same" or "adventure" or "new")
                || HavrePur.ClasseConnue(Texte(o, "class")) is not { } classe)
            {
                return null;
            }

            var sha = Texte(o, "sha256_in");
            return new HeroInstalle(source, classe, Texte(o, "name") ?? string.Empty, Entier(o["level"]) ?? 0, string.IsNullOrEmpty(sha) ? null : sha.ToLowerInvariant(),
                o["exact"] is JsonValue e && e.TryGetValue<bool>(out var exact) && exact, Entier(o["start_level"]) ?? 0);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Les heros que la borne garde (verrouilles) apres le depart : seul le heros personnel installe (meme empreinte que son fichier pose) ; tous les autres se
    /// rendent. Sans <c>installed.json</c> lisible (coeur d'avant), rien n'est garde. Pur.
    /// </summary>
    public static bool AGarder(HeroInstalle? installe, string empreinteDuFichierPose)
        => installe is { EstLePersonnel: true, Sha256In: { } sha } && string.Equals(sha, empreinteDuFichierPose, StringComparison.OrdinalIgnoreCase);

    private static string? Texte(JsonObject o, string cle) => o[cle] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;

    private static int? Entier(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}

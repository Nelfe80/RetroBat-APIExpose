namespace RetroBat.Api.Adventure;

/// <summary>
/// CE QUE LA REPRISE VA FAIRE QUAND LE GROUPE CHANGE (04/12 nuit, demande du user) : le panneau le dit avant le depart. Lu de ce que la borne sait deja
/// de la derniere version (la ligne de l'aventure : nombre de joueurs, pseudos par place) et du plan du site (places, <c>hero_of</c>). Pur, sans route neuve.
/// Diablo (coeur <c>devilutionx_nelfeplay</c>, cartes DevilutionX §5 a §7) : memes joueurs aux memes places = monde exact (rien a dire) ; un remplacant = monde
/// exact et le heros de l'absent ; un autre nombre = monde neuf, heros gardes ; un joueur en plus = heros neuf de niveau 1. Jeu sur cartouche (CDC Adventure
/// §4) : un autre nombre de joueurs = la console redemarre et charge la sauvegarde du jeu.
/// </summary>
public static class AdventureGroupeMessage
{
    /// <summary>Un message : la cle du Data Pack, son repli anglais, les valeurs a mettre. Null : rien a dire.</summary>
    public sealed record Texte(string Cle, string Repli, IReadOnlyDictionary<string, string> Valeurs);

    public static bool EstDiablo(string? coeur) => coeur is not null && coeur.Contains("devilutionx", StringComparison.OrdinalIgnoreCase);

    /// <param name="diablo">Le jeu garde des heros par joueur (coeur devilutionx_nelfeplay).</param>
    /// <param name="avant">Joueurs de la derniere version (0 : aucune, rien a comparer).</param>
    /// <param name="pseudosAvant">Qui tenait chaque place (index = place - 1), vide si inconnu.</param>
    /// <param name="maintenant">Joueurs prevus (places du plan, sinon places attendues de la salle).</param>
    /// <param name="maPlace">Ma place du plan (numero, ou null sans plan) et le heros que j'y joue (<c>hero_of</c>, null : le mien).</param>
    public static IReadOnlyList<Texte> Choisir(bool diablo, int avant, IReadOnlyList<string>? pseudosAvant, int maintenant, string? monPseudo,
        int? maPlace, string? heroDe)
    {
        var messages = new List<Texte>();
        if (avant <= 0 || maintenant <= 0)
        {
            return messages;
        }

        var valeurs = new Dictionary<string, string> { ["%avant%"] = avant.ToString(System.Globalization.CultureInfo.InvariantCulture), ["%apres%"] = maintenant.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        if (avant != maintenant)
        {
            messages.Add(diablo
                ? new Texte("adventure.group.new_world", "Last time: %avant% players. With %apres%: new world, heroes kept.", valeurs)
                : new Texte("adventure.group.restart_save", "Last time: %avant% players. With %apres%: restarts from the game save.", valeurs));
        }

        if (!diablo)
        {
            return messages;
        }

        var etaitLa = !string.IsNullOrWhiteSpace(monPseudo) && pseudosAvant is not null
            && pseudosAvant.Any(p => string.Equals(p, monPseudo, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(heroDe) && maPlace is { } place)
        {
            var ancien = pseudosAvant is not null && place >= 1 && place <= pseudosAvant.Count && !string.IsNullOrWhiteSpace(pseudosAvant[place - 1]) ? pseudosAvant[place - 1] : heroDe;
            messages.Insert(0, new Texte("adventure.group.takes_over", "You take %nom%'s place: you play his hero.", new Dictionary<string, string> { ["%nom%"] = ancien }));
        }
        else if (!etaitLa && pseudosAvant is { Count: > 0 } && maintenant > avant)
        {
            // Un joueur EN PLUS, qui ne remplace personne : un heros neuf. Montre a SA borne, devant la ligne du groupe.
            messages.Insert(0, new Texte("adventure.group.new_hero", "You join with a new level 1 hero.", new Dictionary<string, string>()));
        }

        return messages;
    }

    /// <summary>Le texte affiche : les messages mis bout a bout (ils tiennent sur une ligne de notice), valeurs remplacees.</summary>
    public static string Dire(IReadOnlyList<Texte> messages, Func<string, string, string> texte)
        => string.Join(" ", messages.Select(m => m.Valeurs.Aggregate(texte(m.Cle, m.Repli), (t, v) => t.Replace(v.Key, v.Value, StringComparison.Ordinal))));
}

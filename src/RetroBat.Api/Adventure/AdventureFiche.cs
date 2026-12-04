using System.Globalization;
using RetroBat.Api.Leaderboard;

namespace RetroBat.Api.Adventure;

/// <summary>
/// LA FICHE DE L'AVENTURE CHOISIE (04/12) : sous la liste de l'onglet MES AVENTURES du panneau, la capture du dernier arret a gauche et, a droite,
/// des champs etiquette / valeur comme la fiche des defis. Tout est PUR : seuls les champs qui ont une valeur existent, jamais une valeur inventee.
/// </summary>
public static class AdventureFiche
{
    private static bool Empreinte(string? sha) => sha is { Length: 64 } && sha.All(char.IsAsciiHexDigit);

    /// <summary>
    /// La capture a montrer : parmi celle que le site donne pour la derniere version et celle de la derniere version gardee sur la borne
    /// (peut etre plus recente, pas encore envoyee), la plus RECENTE qui porte une empreinte valide ; a date egale ou inconnue, la locale
    /// (deja sur le disque). Null : aucune capture connue.
    /// </summary>
    public static string? ChoisirLaCapture(string? shaDuSite, DateTime? dateDuSite, string? shaLocal, DateTime? dateLocale)
    {
        var site = Empreinte(shaDuSite) ? shaDuSite!.ToLowerInvariant() : null;
        var local = Empreinte(shaLocal) ? shaLocal!.ToLowerInvariant() : null;
        if (site is null || local is null)
        {
            return site ?? local;
        }

        return dateDuSite is { } s && dateLocale is { } l && s > l ? site : local;
    }

    /// <summary>
    /// Le pseudo de chaque place a la derniere sauvegarde (index 0 = place 1). Une place porte la POIGNEE de son joueur : son pseudo se lit
    /// dans <paramref name="noms"/>, dans l'ordre de <paramref name="poignees"/> (les participants du site). Jamais une poignee quand le pseudo
    /// n'est pas connu : la case reste vide.
    /// </summary>
    public static IReadOnlyList<string> PseudosParPlace(IReadOnlyList<AdventurePlace>? places, IReadOnlyList<string> poignees, IReadOnlyList<string> noms)
    {
        if (places is not { Count: > 0 })
        {
            return [];
        }

        var parNumero = places.Where(p => p.Seat > 0).GroupBy(p => p.Seat).ToDictionary(g => g.Key, g => g.First());
        var dernier = parNumero.Count == 0 ? 0 : parNumero.Keys.Max();
        var liste = new List<string>();
        for (var numero = 1; numero <= dernier; numero++)
        {
            var pseudo = string.Empty;
            if (parNumero.TryGetValue(numero, out var place) && place.Handle is { Length: > 0 } poignee)
            {
                var index = -1;
                for (var i = 0; i < poignees.Count; i++)
                {
                    if (string.Equals(poignees[i], poignee, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
                }

                pseudo = index >= 0 && index < noms.Count ? noms[index] : string.Empty;
            }

            liste.Add(pseudo);
        }

        return liste.Any(p => p.Length > 0) ? liste : [];
    }

    /// <summary>
    /// Une duree jouee : « 3 h 20 » (une heure ou plus), « 45 min » (moins). Null : 0 ou inconnue (rien plutot qu'un faux « 0 min »).
    /// Cles : <c>adventure.sheet.duration_hm</c> (« {h} h {m} »), <c>adventure.sheet.duration_m</c> (« {m} min »).
    /// </summary>
    public static string? Duree(long secondes, Func<string, string, string> texte)
    {
        if (secondes <= 0)
        {
            return null;
        }

        var minutes = Math.Max(1, (int)((secondes + 30) / 60));
        if (minutes < 60)
        {
            return texte("adventure.sheet.duration_m", "{m} min").Replace("{m}", minutes.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        return texte("adventure.sheet.duration_hm", "{h} h {m}")
            .Replace("{h}", (minutes / 60).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{m}", (minutes % 60).ToString("00", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>Le nombre de seances : « 1 session » / « 7 sessions » (<c>adventure.sheet.session_one</c> / <c>adventure.sheet.sessions</c>). Null si inconnu.</summary>
    public static string? Seances(int? nombre, Func<string, string, string> texte)
        => nombre is > 0 and var n
            ? texte(n == 1 ? "adventure.sheet.session_one" : "adventure.sheet.sessions", n == 1 ? "{n} session" : "{n} sessions").Replace("{n}", n.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            : null;

    /// <summary>
    /// Les champs de la fiche de cette aventure, dans l'ordre : NIVEAU (le releve du jeu, quand il existe), CREEE PAR, VERSION, TEMPS DE JEU,
    /// SEANCES, DERNIERE PARTIE, COPIE DE, MANETTES (champ large, une rangee entiere : les pseudos des 4 places), et pour une aventure que cette borne ne peut pas jouer, sa raison (<paramref name="raison"/>).
    /// Un champ sans valeur n'existe pas.
    /// </summary>
    public static List<LeaderboardOverlayService.ChampDeFiche> Champs(AventureLigne l, Func<string, string, string> texte, string raison = "")
    {
        var champs = new List<LeaderboardOverlayService.ChampDeFiche>();
        void Ajouter(string cle, string repli, string? valeur, bool large = false)
        {
            if (!string.IsNullOrWhiteSpace(valeur))
            {
                champs.Add(new(texte(cle, repli), valeur.Trim(), large));
            }
        }

        Ajouter("adventure.sheet.level", "Level", l.Niveau);

        var creee = l.Creee is { } c && c > DateTime.MinValue ? c.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : string.Empty;
        Ajouter("adventure.sheet.created_by", "Created by", string.Join(" · ", new[] { l.Createur, creee }.Where(t => t.Length > 0)));

        var langue = l.Langue.Length > 0 ? l.Langue.ToUpperInvariant() : string.Empty;
        Ajouter("adventure.sheet.version", "Version", string.Join(" · ", new[] { l.Version, langue }.Where(t => t.Length > 0)));

        Ajouter("adventure.sheet.play_time", "Play time", Duree(l.DureeS, texte));
        Ajouter("adventure.sheet.sessions_label", "Sessions", Seances(l.Seances, texte));
        Ajouter("adventure.sheet.last_played", "Last played", l.Date is { } d ? d.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) : null);
        Ajouter("adventure.sheet.copy_of", "Copy of", l.CopieDe);
        // Les manettes : « P1 alice · P2 bob » ; une place dont le pseudo n'est pas connu est sautee (jamais une poignee).
        var manettes = l.PseudosParPlace is { Count: > 0 } pseudos
            ? string.Join(" · ", pseudos.Select((p, i) => p.Length > 0 ? "P" + (i + 1).ToString(CultureInfo.InvariantCulture) + " " + p : string.Empty).Where(t => t.Length > 0))
            : string.Empty;
        Ajouter("adventure.sheet.controllers", "Controllers", manettes, large: true);

        if (!l.Jouable)
        {
            Ajouter("adventure.sheet.unplayable", "Cannot be played", raison, large: true);
        }

        return champs;
    }
}

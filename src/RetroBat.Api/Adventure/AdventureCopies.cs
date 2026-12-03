namespace RetroBat.Api.Adventure;

public enum GenreDeCopie
{
    /// <summary>La version du registre, octet pour octet.</summary>
    Exacte,

    /// <summary>L'etat PROPRE de cette borne, pris a son moment (V8.a), proche de la version choisie.</summary>
    Jumelle,

    /// <summary>Rien d'assez bon ici : la version voyage par le relais.</summary>
    Relais,

    /// <summary>Pas de version a reprendre (aventure neuve).</summary>
    Aucune,
}

/// <summary>La copie que cette borne prefere pour reprendre, et pourquoi (pour le journal et les tests).</summary>
public sealed record ChoixDeCopie(GenreDeCopie Genre, AdventureVersion? Version, string Raison);

/// <summary>
/// LES COPIES LOCALES D'UNE AVENTURE (v2.1, lot C), calculs PURS : quelle copie reprendre, quelle jumelle declarer, quel inventaire envoyer au
/// site. Regles du banc du lot H (<c>BANC_LOT_H.md</c>, « Quelle copie preferer ») et du contrat v2.1 §V8.a : la copie EXACTE du registre d'abord,
/// puis la jumelle la plus recente a moins de 300 s de la version choisie (jeu dont le catalogue dit <c>twin_states:"proven"</c>), sinon le relais.
/// </summary>
public static class AdventureCopies
{
    /// <summary>L'ecart au-dela duquel une jumelle ne remplace pas la version choisie pour REPRENDRE (300 s).</summary>
    public const int EcartMaxPourReprendre = 300;

    /// <summary>L'ecart au-dela duquel une jumelle ne vaut pas copie de la version de FIN de seance (120 s) : le joueur la recoit alors par le relais.</summary>
    public const int EcartMaxPourLaFin = 120;

    /// <summary>La version locale est-elle une jumelle ? (copie propre d'un joueur, jamais une version du registre)</summary>
    public static bool EstUneJumelle(AdventureVersion v) => string.Equals(v.Source, "twin", StringComparison.Ordinal);

    /// <summary>
    /// La copie que cette borne prefere pour reprendre <paramref name="versionChoisie"/> (le <c>version_ref</c> du plan du site). Pur.
    /// <paramref name="aLesObjets"/> dit si les fichiers de la version sont bien sur le disque (une version dont l'etat manque ne compte pas).
    /// <paramref name="jumellesAdmises"/> : le catalogue du jeu dit <c>twin_states:"proven"</c> ; sinon les jumelles sont ignorees pour reprendre.
    /// </summary>
    public static ChoixDeCopie Choisir(string? versionChoisie, IEnumerable<AdventureVersion> locales, Func<AdventureVersion, bool> aLesObjets, bool jumellesAdmises)
    {
        if (string.IsNullOrEmpty(versionChoisie))
        {
            return new ChoixDeCopie(GenreDeCopie.Aucune, null, "aucune version choisie : partie neuve");
        }

        var liste = locales.ToList();
        var exacte = liste.FirstOrDefault(v => !EstUneJumelle(v) && string.Equals(v.Id, versionChoisie, StringComparison.Ordinal) && aLesObjets(v));
        if (exacte is not null)
        {
            return new ChoixDeCopie(GenreDeCopie.Exacte, exacte, "copie exacte du registre");
        }

        if (jumellesAdmises)
        {
            var jumelle = liste.Where(v => EstUneJumelle(v) && string.Equals(v.TwinOf, versionChoisie, StringComparison.Ordinal)
                                           && v.DeltaS is { } ecart && ecart <= EcartMaxPourReprendre && aLesObjets(v))
                .OrderByDescending(v => v.CreatedUtc).FirstOrDefault();
            if (jumelle is not null)
            {
                return new ChoixDeCopie(GenreDeCopie.Jumelle, jumelle, $"copie jumelle a {jumelle.DeltaS} s de la version choisie");
            }
        }

        return new ChoixDeCopie(GenreDeCopie.Relais, null, "ni copie exacte ni jumelle assez proche : relais");
    }

    /// <summary>
    /// La version de l'hote la plus proche, dans le temps, de l'instant ou ce joueur a pris son etat : sa voisine (<c>twin_of</c>) et l'ecart en
    /// secondes. Null : aucune version de l'hote connue, ou la plus proche est a plus de <paramref name="ecartMax"/> (une jumelle trop loin ne se
    /// declare pas). Pur.
    /// </summary>
    public static (string Version, int EcartS)? Voisine(DateTime priseUtc, IEnumerable<(string Ref, DateTime CreeeUtc)> versionsDeLHote, int ecartMax = 3600)
    {
        (string Ref, int Ecart)? meilleure = null;
        foreach (var (reference, creee) in versionsDeLHote)
        {
            var ecart = (int)Math.Min(int.MaxValue, Math.Abs((priseUtc - creee).TotalSeconds));
            if (meilleure is null || ecart < meilleure.Value.Ecart)
            {
                meilleure = (reference, ecart);
            }
        }

        return meilleure is { } m && m.Ecart <= ecartMax ? (m.Ref, m.Ecart) : null;
    }

    /// <summary>
    /// Cette borne a-t-elle de quoi reprendre la version de FIN de seance ? Copie exacte, ou jumelle a 120 s au plus (V8.a). Sinon elle la recevra
    /// par le relais (<c>purpose share</c>). Pur.
    /// </summary>
    public static bool AUneCopieDeLaFin(string versionDeFin, IEnumerable<AdventureVersion> locales, Func<AdventureVersion, bool> aLesObjets, bool jumellesAdmises)
        => locales.Any(v => aLesObjets(v) && ((!EstUneJumelle(v) && v.Id == versionDeFin)
                                              || (jumellesAdmises && EstUneJumelle(v) && v.TwinOf == versionDeFin && v.DeltaS is { } e && e <= EcartMaxPourLaFin)));

    /// <summary>
    /// L'INVENTAIRE envoye au site (<c>POST {id}/copies</c>, REMPLACE l'etat connu de la borne) : une ligne par version du registre dont cette borne a
    /// les fichiers, plus une ligne <c>twin</c> par copie jumelle. <paramref name="registre"/> : les versions que le site connait (leur
    /// <c>version_ref</c> et l'empreinte de leur etat), pour rattacher un fichier recu (Diablo : le coeur le depose chez chaque joueur) a sa version.
    /// Pur.
    /// </summary>
    public static IReadOnlyList<AdventureExemplaire> Inventaire(IEnumerable<AdventureVersion> locales, IReadOnlyCollection<AdventureVersion>? registre,
        Func<string?, bool> aObjet, IReadOnlySet<string>? pins)
    {
        var exemplaires = new Dictionary<string, AdventureExemplaire>(StringComparer.Ordinal);
        var jumelles = new List<AdventureExemplaire>();
        foreach (var v in locales)
        {
            if (EstUneJumelle(v))
            {
                if (!string.IsNullOrEmpty(v.TwinOf) && v.StateSha256 is { Length: 64 } && aObjet(v.StateSha256))
                {
                    jumelles.Add(new AdventureExemplaire(v.TwinOf, true, !string.IsNullOrEmpty(v.SaveSha256) && aObjet(v.SaveSha256), false, false,
                        new AdventureJumelle { TwinOf = v.TwinOf, StateSha256 = v.StateSha256, SaveSha256 = v.SaveSha256, CapturedAt = v.CreatedUtc, DeltaS = v.DeltaS ?? 86400 }));
                }

                continue;
            }

            // Une copie dont l'identite n'est pas celle du registre (recue par le coeur) est rattachee par l'empreinte de son etat.
            var reference = v.Id;
            if (registre is { Count: > 0 } && !registre.Any(r => r.Id == v.Id))
            {
                reference = registre.FirstOrDefault(r => !string.IsNullOrEmpty(r.StateSha256) && string.Equals(r.StateSha256, v.StateSha256, StringComparison.OrdinalIgnoreCase))?.Id ?? string.Empty;
            }

            if (reference.Length == 0 || !aObjet(v.StateSha256))
            {
                continue;
            }

            exemplaires[reference] = new AdventureExemplaire(reference, true, !string.IsNullOrEmpty(v.SaveSha256) && aObjet(v.SaveSha256),
                !string.IsNullOrEmpty(v.CaptureSha256) && aObjet(v.CaptureSha256), pins?.Contains(reference) == true);
        }

        // Une jumelle d'une version dont cette borne a deja la copie exacte n'apporte rien : une seule ligne par version.
        return [.. exemplaires.Values, .. jumelles.Where(j => !exemplaires.ContainsKey(j.Version))];
    }
}

/// <summary>
/// LA ROTATION LOCALE (v2.1 §V6, lot C), calcul PUR. Regle proposee et documentee : ne sont JAMAIS purgees la tete de chaque branche, chaque version
/// parente d'une autre (ou d'une branche), chaque version <c>end</c>, chaque version que le site demande de garder (<c>pins</c>) et la plus recente
/// de l'aventure ; parmi le reste (intermediaires <c>regular</c> et <c>game_save</c>) on garde les 3 dernieres de l'aventure, puis on supprime
/// celles de plus de 90 jours, et, au-dela de 2 Go par aventure, les plus anciennes d'abord. Les objets se comptent par references entre TOUTES les
/// versions de toutes les aventures de la borne (<see cref="AdventureStockage.PurgerLesObjets"/>) : un objet partage n'est jamais retire sous une
/// version qui le garde.
/// </summary>
public static class AdventureRotation
{
    public const int IntermediairesGardees = 3;
    public static readonly TimeSpan AgeMax = TimeSpan.FromDays(90);
    public const long TailleMaxParAventure = 2L * 1024 * 1024 * 1024;

    /// <summary>Les identifiants des versions a supprimer localement. <paramref name="taille"/> : la taille des fichiers d'une version (octets).</summary>
    public static IReadOnlyList<string> AEffacer(IReadOnlyCollection<AdventureVersion> versions, IReadOnlySet<string>? pins, DateTime maintenantUtc,
        Func<AdventureVersion, long>? taille = null, long tailleMax = TailleMaxParAventure)
    {
        if (versions.Count == 0)
        {
            return [];
        }

        var parents = versions.Select(v => v.ParentVersionId).Where(p => !string.IsNullOrEmpty(p)).ToHashSet(StringComparer.Ordinal);
        var plusRecente = versions.OrderByDescending(v => v.CreatedUtc).First().Id;
        // Nettoyage disque 1.9.239 : la jumelle la plus recente d'une version a garder (pin du site) est gardee tant que cette borne n'a pas la
        // copie exacte : sans elle, la borne n'aurait plus de quoi reprendre cette version que par le relais (V8.a).
        var jumellesGardees = new HashSet<string>(StringComparer.Ordinal);
        foreach (var groupe in versions.Where(AdventureCopies.EstUneJumelle).Where(v => !string.IsNullOrEmpty(v.TwinOf) && pins?.Contains(v.TwinOf!) == true)
                     .GroupBy(v => v.TwinOf!, StringComparer.Ordinal))
        {
            if (versions.Any(v => !AdventureCopies.EstUneJumelle(v) && v.Id == groupe.Key))
            {
                continue;
            }

            jumellesGardees.Add(groupe.OrderByDescending(v => v.CreatedUtc).First().Id);
        }

        bool Protegee(AdventureVersion v)
            => v.Id == plusRecente || parents.Contains(v.Id) || v.Reason == AdventureRaisons.Fin || pins?.Contains(v.Id) == true
               || jumellesGardees.Contains(v.Id);

        // v2.2 : une aventure = une suite de versions (la lignee d'une copie est une AUTRE aventure, rangee dans son propre dossier).
        var candidates = versions.OrderByDescending(v => v.CreatedUtc).Where(v => !Protegee(v)).Skip(IntermediairesGardees).ToList();

        var aEffacer = new HashSet<string>(candidates.Where(v => maintenantUtc - v.CreatedUtc > AgeMax).Select(v => v.Id), StringComparer.Ordinal);
        if (taille is not null)
        {
            var restantes = versions.Where(v => !aEffacer.Contains(v.Id)).ToList();
            var total = restantes.Sum(taille);
            foreach (var ancienne in candidates.Where(v => !aEffacer.Contains(v.Id)).OrderBy(v => v.CreatedUtc))
            {
                if (total <= tailleMax)
                {
                    break;
                }

                aEffacer.Add(ancienne.Id);
                total -= taille(ancienne);
            }
        }

        return aEffacer.ToList();
    }
}

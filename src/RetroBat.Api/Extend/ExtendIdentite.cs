using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Extend;

/// <summary>Ce qu'on demande a ScreenScraper pour un jeu derive : la ROM D'ORIGINE (noms, taille, md5, crc), jamais la ROM patchee.</summary>
public sealed record ExtendRecherche(IReadOnlyList<string> NomsDeRom, long Taille, string? Md5, string? Crc);

/// <summary>
/// EXTEND MODE, MEDIAS (28/11) : un jeu derive EMPRUNTE l'identite de son jeu d'origine pour ses medias (ScreenScraper ne connait pas
/// la ROM patchee) mais GARDE son nom, sa fiche et son md5 : le md5 de l'origine ne va jamais dans la gamelist du jeu derive (il sert
/// a reconnaitre le jeu ailleurs : MULTIPLAYER, scoring, Adventure). Calculs PURS.
/// </summary>
public static class ExtendIdentite
{
    /// <summary>
    /// La fiche de conversion dont ce jeu est la ROM derivee : meme systeme ET (md5 du resultat, ou nom du fichier du resultat). Null sinon.
    /// Le nom seul suffit parce que NOUS ecrivons ce fichier (jamais ecrase s'il n'est pas de nous) ; le md5 couvre un fichier renomme.
    /// </summary>
    public static ExtendConversion? Reconnaitre(IEnumerable<ExtendConversion>? fiches, string? systeme, string? cheminDuJeu, string? md5)
    {
        if (fiches is null || string.IsNullOrWhiteSpace(systeme))
        {
            return null;
        }

        var fichier = string.IsNullOrWhiteSpace(cheminDuJeu) ? null : Path.GetFileName(cheminDuJeu.Replace('\\', '/'));
        var empreinte = md5?.Trim().ToLowerInvariant();
        foreach (var f in fiches)
        {
            if (f?.Result is null || !string.Equals(f.System, systeme, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (fichier is not null && string.Equals(f.Result.File, fichier, StringComparison.OrdinalIgnoreCase))
            {
                return f;
            }

            if (!string.IsNullOrEmpty(empreinte) && string.Equals(f.Result.Md5, empreinte, StringComparison.OrdinalIgnoreCase))
            {
                return f;
            }
        }

        return null;
    }

    /// <summary>
    /// La requete ScreenScraper d'un jeu derive : le libelle de la ROM d'origine (avec l'extension du resultat, puis sans), sa taille, son md5
    /// et son crc. Null si la fiche ne dit pas assez (pas de libelle ni de md5 : on ne devine pas).
    /// </summary>
    public static ExtendRecherche? Origine(ExtendConversion? f)
    {
        var source = f?.Source;
        if (source is null || source.Size <= 0)
        {
            return null;
        }

        var noms = new List<string>();
        if (!string.IsNullOrWhiteSpace(source.Label))
        {
            var extension = Path.GetExtension(f!.Result?.File ?? string.Empty);
            if (extension.Length > 1)
            {
                noms.Add(source.Label.Trim() + extension);
            }

            noms.Add(source.Label.Trim());
        }

        var md5 = string.IsNullOrWhiteSpace(source.Md5) ? null : source.Md5.Trim().ToLowerInvariant();
        var crc = string.IsNullOrWhiteSpace(source.Crc) ? null : source.Crc.Trim().ToLowerInvariant();
        if (noms.Count == 0 && md5 is null)
        {
            return null;
        }

        if (noms.Count == 0)
        {
            noms.Add(f!.Result?.File ?? "rom");
        }

        return new ExtendRecherche(noms, source.Size, md5, crc);
    }

    /// <summary>Le nom affiche d'un jeu derive : <c>fiche.title</c>, sinon le <c>title</c> de la conversion.</summary>
    public static string? Nom(ExtendConversion? f)
        => !string.IsNullOrWhiteSpace(f?.Fiche?.Title) ? f!.Fiche!.Title!.Trim() : string.IsNullOrWhiteSpace(f?.Title) ? null : f!.Title!.Trim();

    /// <summary>La region de medias preferee de la fiche (« eu »), minuscule, ou null.</summary>
    public static string? RegionDesMedias(ExtendConversion? f)
        => string.IsNullOrWhiteSpace(f?.Fiche?.MediaRegion) ? null : f!.Fiche!.MediaRegion!.Trim().ToLowerInvariant();

    /// <summary>Les regions de medias a essayer : celle de la fiche d'abord (sans doublon), puis la preference de la borne.</summary>
    public static IReadOnlyList<string> RegionsAvecPreferee(IReadOnlyList<string> priorite, string? regionDeLaFiche)
        => string.IsNullOrWhiteSpace(regionDeLaFiche)
            ? priorite
            : new[] { regionDeLaFiche }.Concat(priorite.Where(r => !string.Equals(r, regionDeLaFiche, StringComparison.OrdinalIgnoreCase))).ToList();

    /// <summary>
    /// Les types de medias a demander, ceux de la region de la fiche EN TETE pour chaque type de base : « wheel(eu) », « wheel-hd(eu) »,
    /// puis la liste d'origine. Sans cela, « wheel » sans region (l'americain) passait avant « wheel-hd(eu) » : ScreenScraper n'a le
    /// logo europeen de Dune II qu'en HD (28/11, meme correctif que le site 225cb1b).
    /// </summary>
    public static IReadOnlyList<string> TypesRegionDeLaFicheDabord(IReadOnlyList<string> types, IReadOnlyList<string> typesDeBase, string? regionDeLaFiche)
    {
        if (string.IsNullOrWhiteSpace(regionDeLaFiche) || typesDeBase.Count == 0)
        {
            return types;
        }

        var tete = typesDeBase.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => $"{t}({regionDeLaFiche})").ToList();
        return tete.Concat(types.Where(t => !tete.Contains(t, StringComparer.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Le nombre de joueurs de la fiche (« 2-4 », ou « 2 » si min = max), ou null.</summary>
    public static string? Joueurs(ExtendFiche? fiche)
    {
        var j = fiche?.Players;
        if (j is null || j.Min <= 0 || j.Max < j.Min)
        {
            return null;
        }

        return j.Min == j.Max ? j.Min.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : j.Min.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + j.Max.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Le resume de la fiche dans la langue de la borne (<see cref="CabinetLocale.LangueDesJeux"/> : profil de langue de l'API, puis ES, puis
    /// « en », la meme que NelfePlay Adventure), sinon en anglais, sinon la premiere langue disponible (ordre alphabetique, stable). Null sans resume.
    /// </summary>
    public static string? Description(ExtendFiche? fiche, string? langue)
    {
        var resume = fiche?.Summary;
        if (resume is null || resume.Count == 0)
        {
            return null;
        }

        var parCode = resume.Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .GroupBy(p => Code(p.Key), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.Ordinal);
        foreach (var candidate in new[] { Code(langue), "en" })
        {
            if (candidate.Length > 0 && parCode.TryGetValue(candidate, out var texte))
            {
                return texte;
            }
        }

        return parCode.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value).FirstOrDefault();
    }

    /// <summary>Les resumes de la fiche par langue a deux lettres (pour le magasin de textes localises).</summary>
    public static IReadOnlyDictionary<string, string> Resumes(ExtendFiche? fiche)
        => (fiche?.Summary ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p.Value) && Code(p.Key).Length == 2)
            .GroupBy(p => Code(p.Key), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value.Trim(), StringComparer.Ordinal);

    private static string Code(string? langue)
    {
        var texte = (langue ?? string.Empty).Trim().ToLowerInvariant();
        return texte.Length >= 2 ? texte[..2] : string.Empty;
    }
}

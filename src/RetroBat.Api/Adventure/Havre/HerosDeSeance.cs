using Microsoft.Extensions.Logging;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// LE HEROS NAIT D'UNE AVENTURE (Heroes v0.2, decision 10 ; CONTRAT.md) : a la fin d'une seance d'Adventure d'un jeu a heros, le heros que le joueur vient de
/// jouer devient son heros personnel s'il n'en a pas de cette classe (<c>birth</c>), sinon une version de plus (<c>release</c>, sous verrou). L'API lit la
/// liste des heros de <c>group.npa</c> (<see cref="GroupeDesHeros"/>) : l'entree dont le joueur est le proprietaire, JAMAIS celle d'un absent qu'il a reprise.
/// Les octets sont l'archive native du heros, la meme que <c>hero.in</c>. Sans <c>group.npa</c> lisible, rien ne se passe. Jamais bloquant pour la fin de la seance.
/// L'INSTALLATION du heros personnel en DEBUT de seance n'est PAS faite : elle reecrirait <c>group.npa</c> (heros d'une place du plan de groupe) sans que le coeur
/// l'offre (CONTRAT.md, « si le coeur le permet sans risque »).
/// </summary>
public sealed class HerosDeSeance
{
    private readonly IHavreSite _site;
    private readonly ILogger? _journal;

    public HerosDeSeance(IHavreSite site, ILogger<HerosDeSeance>? journal = null)
    {
        _site = site;
        _journal = journal;
    }

    /// <summary>Le dossier ou le coeur range <c>hero.out</c> en aventure : sous le dossier de sauvegardes de la seance. Pur.</summary>
    public static string DossierDuCoeur(string dossierDeSauvegardes, string univers) => Path.Combine(dossierDeSauvegardes, "devilutionx-nelfeplay", univers, "adventure");

    /// <summary>Le fichier de groupe du coeur, sous le dossier de sauvegardes de la seance. Pur.</summary>
    public static string GroupeDuCoeur(string dossierDeSauvegardes, string univers) => Path.Combine(DossierDuCoeur(dossierDeSauvegardes, univers), "group.npa");

    /// <summary>Pur : le heros d'une aventure devient une version du heros personnel seulement s'il est strictement plus avance (niveau).</summary>
    public static bool MeritUneVersion(int niveauDeLAventure, int niveauDuSite) => niveauDeLAventure > niveauDuSite;

    /// <summary>Rend ce qui s'est passe (<c>birth</c>, <c>release</c>, <c>none</c>, ou la raison d'un refus), pour le journal.</summary>
    public async Task<string> FinDeSeanceAsync(string univers, string dossierDeSauvegardes, string? poignee, string? seance, CancellationToken ct)
    {
        HerosDuGroupe? joue;
        try
        {
            var chemin = GroupeDuCoeur(dossierDeSauvegardes, univers);
            joue = File.Exists(chemin) ? GroupeDesHeros.DuJoueur(GroupeDesHeros.Lire(File.ReadAllBytes(chemin)), poignee) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "none";
        }

        if (joue is null || joue.Niveau < 1)
        {
            _journal?.LogInformation("HEROS : aucun heros du joueur dans le groupe de la seance, rien a deposer");
            return "none";
        }

        var liste = await _site.ListerAsync(univers, ct).ConfigureAwait(false);
        if (!liste.Ok || liste.Valeur is null)
        {
            return liste.Raison ?? "offline";
        }

        switch (HavrePur.ChoixDuDepot(joue.Classe, liste.Valeur))
        {
            case DepotDuHeros.Naissance:
                var ne = await _site.NaitreAsync(univers, joue.Classe, joue.Niveau, joue.Octets, seance, ct).ConfigureAwait(false);
                _journal?.LogInformation("HEROS : naissance d'un heros {Classe} niveau {Niveau} ({Statut})", joue.Classe, joue.Niveau, ne.Ok ? ne.Valeur?.Nom : ne.Raison);
                return ne.Ok ? "birth" : ne.Raison ?? "other";
            default:
                var existant = HavrePur.HerosDeLaClasse(joue.Classe, liste.Valeur)!;
                if (existant.Verrouille)
                {
                    return "locked";
                }

                // PRUDENCE : le heros personnel n'est pas installe au debut de la seance (le coeur ne le permet pas sans risque) : celui de l'aventure est un
                // autre fil. Il ne remplace le heros personnel que s'il est allé plus loin ; jamais un retour en arriere (objets et or du havre perdus).
                if (!MeritUneVersion(joue.Niveau, existant.Niveau))
                {
                    _journal?.LogInformation("HEROS : le heros {Heros} de l'aventure (niveau {Niveau}) n'est pas plus avance que celui du site (niveau {Site}), aucune version", existant.Nom, joue.Niveau, existant.Niveau);
                    return "older";
                }

                var verrou = await _site.VerrouillerAsync(existant.Id, ct).ConfigureAwait(false);
                if (!verrou.Ok || verrou.Valeur is null)
                {
                    return verrou.Raison ?? "locked";
                }

                var depot = await _site.DeposerAsync(existant.Id, verrou.Valeur.Jeton, verrou.Valeur.Generation, joue.Octets, joue.Niveau, seance, ct).ConfigureAwait(false);
                if (!depot.Ok)
                {
                    await _site.DeverrouillerAsync(existant.Id, verrou.Valeur.Jeton, CancellationToken.None).ConfigureAwait(false);
                }

                _journal?.LogInformation("HEROS : version {Seq} du heros {Heros} ({Statut})", depot.Valeur, existant.Nom, depot.Ok ? "ok" : depot.Raison);
                return depot.Ok ? "release" : depot.Raison ?? "other";
        }
    }
}

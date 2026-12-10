using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RetroBat.Api.Multiplayer;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// LE GARDIEN DE L'ETAT DU HAVRE (lot 10a, <c>CONTRAT_ETAT_HAVRE.md</c> §5 et §8) : un fichier local par joueur, par univers ET PAR HEROS (decision du user du 10/12, contrat §9)
/// (<c>state\nelfeplay\haven\&lt;univers&gt;\etat\&lt;poignee&gt;\&lt;id du heros&gt;.json</c>) avec son historique ajoute seulement (<c>.historique.jsonl</c>, la base du retour arriere de
/// l'atelier), et la copie du site (<c>haven/state/get</c> et <c>put</c>) tenue a jour au mieux. Le site injoignable ne bloque jamais : l'etat local fait foi et
/// le depot se refait a la fois suivante. Les regles de fusion sont celles de <see cref="HavreEtatPur"/> (monotones : jamais de retour en arriere).
/// </summary>
public sealed class HavreEtatService
{
    private readonly IHavreSite _site;
    private readonly string _racine;
    private readonly ILogger? _journal;
    private readonly Func<DateTime> _maintenant;
    private readonly object _verrou = new();

    public HavreEtatService(IHavreSite site, string racine, ILogger? journal = null, Func<DateTime>? maintenant = null)
    {
        _site = site;
        _racine = racine;
        _journal = journal;
        _maintenant = maintenant ?? (() => DateTime.UtcNow);
    }

    /// <summary>Le fichier d'etat local d'un heros d'un joueur ; null sans poignee ni identifiant de heros (pas d'identite, pas d'etat). Pur.</summary>
    public static string? FichierDe(string racine, string univers, string? poignee, string? heroId)
    {
        var joueur = (poignee ?? string.Empty).Trim().ToLowerInvariant();
        var heros = (heroId ?? string.Empty).Trim().ToLowerInvariant();
        return joueur.Length == 0 || heros.Length == 0
            ? null
            : Path.Combine(racine, "state", "nelfeplay", "haven", MultiplayerIdentiteDuJoueur.NomDeDossier(univers), "etat", MultiplayerIdentiteDuJoueur.NomDeDossier(joueur),
                MultiplayerIdentiteDuJoueur.NomDeDossier(heros) + ".json");
    }

    /// <summary>L'etat local courant d'un joueur (vide s'il n'y en a pas).</summary>
    public IReadOnlyDictionary<string, string> EtatLocal(string? poignee, string? heroId, string univers)
    {
        lock (_verrou)
        {
            return Charger(FichierDe(_racine, univers, poignee, heroId)).Cles;
        }
    }

    /// <summary>Les lignes de <c>player.ini</c> de l'etat LOCAL seul (repli quand le site ou le delai manque).</summary>
    public string LignesLocales(string? poignee, string? heroId, string univers) => HavreEtatPur.Lignes(EtatLocal(poignee, heroId, univers));

    private static (Dictionary<string, string> Cles, int Rev) Charger(string? fichier)
    {
        try
        {
            if (fichier is not null && File.Exists(fichier))
            {
                var texte = File.ReadAllText(fichier);
                return (HavreEtatPur.LireLeFichier(texte), HavreEtatPur.RevDuFichier(texte));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return ([], 0);
    }

    /// <summary>
    /// AVANT UN LANCEMENT (havre ou aventure, sur chaque borne) : lit la copie du site, la fusionne a l'etat local, rend au site ce qu'il ignore, et rend les LIGNES a
    /// ajouter a <c>player.ini</c> (<see cref="HavreEtatPur.Lignes"/>). Jamais bloquant : sans site, l'etat local seul ; sans poignee, rien.
    /// </summary>
    public async Task<string> LignesPourLancerAsync(string? poignee, string? heroId, string univers, CancellationToken ct)
    {
        if (FichierDe(_racine, univers, poignee, heroId) is null)
        {
            return string.Empty;
        }

        try
        {
            var lu = await _site.LireEtatAsync(univers, heroId!, ct).ConfigureAwait(false);
            if (lu.Ok && lu.Valeur is { } duSite)
            {
                await NoterAsync(poignee, heroId, univers, duSite.Cles, "site", null, ct, deposerAuSite: false).ConfigureAwait(false);
                if (!HavreEtatPur.Egaux(HavreEtatPur.Fusionner(duSite.Cles, EtatLocal(poignee, heroId, univers)).Cles, duSite.Cles))
                {
                    await DeposerAuSiteAsync(poignee, heroId, univers, null, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            _journal?.LogDebug(ex, "HAVRE : etat du site non lu, l'etat local fait foi");
        }

        return HavreEtatPur.Lignes(EtatLocal(poignee, heroId, univers));
    }

    /// <summary>
    /// Fusionne des faits dans l'etat local (fichier et historique ecrits tout de suite, de facon synchrone) puis, si quelque chose a change, les rend au site.
    /// Rend vrai si l'etat local a change.
    /// </summary>
    public async Task<bool> NoterAsync(string? poignee, string? heroId, string univers, IReadOnlyDictionary<string, string> faits, string source, string? seance, CancellationToken ct,
        bool deposerAuSite = true)
    {
        var change = NoterLocalement(poignee, heroId, univers, faits, source, seance);
        if (change && deposerAuSite)
        {
            await DeposerAuSiteAsync(poignee, heroId, univers, seance, ct).ConfigureAwait(false);
        }

        return change;
    }

    private bool NoterLocalement(string? poignee, string? heroId, string univers, IReadOnlyDictionary<string, string> faits, string source, string? seance)
    {
        if (FichierDe(_racine, univers, poignee, heroId) is not { } fichier || faits.Count == 0)
        {
            return false;
        }

        lock (_verrou)
        {
            var (avant, rev) = Charger(fichier);
            var fusion = HavreEtatPur.Fusionner(avant, faits);
            if (fusion.TropGros)
            {
                _journal?.LogWarning("HAVRE : etat de {Univers} trop gros (plus de {Max} octets), rien retenu", univers, HavreEtatPur.TailleMax);
                return false;
            }

            if (HavreEtatPur.Egaux(avant, fusion.Cles))
            {
                return false;
            }

            try
            {
                var maintenant = _maintenant();
                HavrePur.EcrireAtomique(fichier, HavreEtatPur.EcrireLeFichier(univers, (poignee ?? string.Empty).Trim().ToLowerInvariant(), fusion.Cles, maintenant, rev + 1));
                var historique = Path.ChangeExtension(fichier, ".historique.jsonl");
                var lignes = new System.Text.StringBuilder();
                foreach (var (cle, valeur) in fusion.Cles)
                {
                    if (!avant.TryGetValue(cle, out var ancien) || ancien != valeur)
                    {
                        lignes.Append(new JsonObject
                        {
                            ["t"] = maintenant.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                            ["source"] = source,
                            ["cle"] = cle,
                            ["avant"] = avant.TryGetValue(cle, out var a) ? a : null,
                            ["apres"] = valeur,
                            ["heros"] = heroId,
                            ["session"] = seance,
                        }.ToJsonString()).Append('\n');
                    }
                }

                File.AppendAllText(historique, lignes.ToString());
                _journal?.LogInformation("HAVRE : etat de {Univers} mis a jour ({Source}) : {Cles}", univers, source,
                    string.Join(", ", fusion.Cles.Where(p => !avant.TryGetValue(p.Key, out var v) || v != p.Value).Select(p => p.Key + "=" + p.Value)));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journal?.LogWarning(ex, "HAVRE : etat de {Univers} non ecrit", univers);
                return false;
            }
        }
    }

    /// <summary>Rend l'etat local au site (<c>haven/state/put</c>, qui fusionne a son tour) et reprend l'ensemble fusionne. Jamais bloquant.</summary>
    private async Task DeposerAuSiteAsync(string? poignee, string? heroId, string univers, string? seance, CancellationToken ct)
    {
        try
        {
            var reponse = await _site.DeposerEtatAsync(univers, heroId!, EtatLocal(poignee, heroId, univers), seance, ct).ConfigureAwait(false);
            if (reponse.Ok && reponse.Valeur is { } fusionne)
            {
                // Ce que le site connaissait en plus (une autre borne) revient ici ; rien n'est redepose.
                NoterLocalement(poignee, heroId, univers, fusionne.Cles, "site", seance);
            }
            else if (!reponse.Ok && reponse.Raison is not ("offline" or "unauthorized" or "unavailable"))
            {
                // 400 (bad_universe, bad_request) et 413 (too_large) : un defaut a voir. 401 et 503 : site muet, l'etat local fait foi.
                _journal?.LogWarning("HAVRE : depot de l'etat refuse par le site ({Raison})", reponse.Raison);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            _journal?.LogDebug(ex, "HAVRE : etat non depose au site, il le sera a la fois suivante");
        }
    }

    /// <summary>La sortie du havre (<c>haven\state.out.json</c>) : rend son <c>t</c> et note ses faits. <paramref name="dejaVu"/> = le <c>t</c> deja traite (0 : aucun).</summary>
    public async Task<long> NoterLaSortieDuHavreAsync(string? poignee, string? heroId, string univers, string? json, long dejaVu, string? seance, CancellationToken ct, bool attendreLeSite = false)
    {
        if (HavreEtatPur.LireLaSortieDuHavre(json) is not { } sortie || sortie.T == dejaVu)
        {
            return dejaVu;
        }

        if (attendreLeSite)
        {
            await NoterAsync(poignee, heroId, univers, sortie.Cles, "haven", seance, ct).ConfigureAwait(false);
        }
        else
        {
            // Dans la boucle du havre : le local tout de suite, le depot au site sans retenir les fantomes.
            var change = NoterLocalement(poignee, heroId, univers, sortie.Cles, "haven", seance);
            if (change)
            {
                _ = DeposerAuSiteAsync(poignee, heroId, univers, seance, CancellationToken.None);
            }
        }

        return sortie.T;
    }

    /// <summary>La fin d'une seance d'aventure : la progression du coeur (<c>adventure\progress.json</c>) est creditee au joueur de CETTE borne. Rend vrai si l'etat a change.</summary>
    public async Task<bool> NoterLaProgressionAsync(string? poignee, string? heroId, string univers, string dossierDuCoeur, string? seance, CancellationToken ct)
    {
        string? json = null;
        try
        {
            var chemin = Path.Combine(dossierDuCoeur, "progress.json");
            json = File.Exists(chemin) ? File.ReadAllText(chemin) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return await NoterAsync(poignee, heroId, univers, HavreEtatPur.LaProgressionDeLAventure(json), "aventure", seance, ct).ConfigureAwait(false);
    }

    /// <summary>Efface la progression d'une seance d'avant (jamais creditee deux fois a une autre seance). Jamais bloquant.</summary>
    public static void EffacerLaProgression(string dossierDuCoeur)
    {
        try
        {
            File.Delete(Path.Combine(dossierDuCoeur, "progress.json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

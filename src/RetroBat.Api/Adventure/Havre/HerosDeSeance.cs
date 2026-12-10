using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// LE HEROS PERSONNEL EN AVENTURE (Heroes v0.2, decisions 3, 4, 10 ; CONTRAT.md, ajout « etage et heros » du 05/12).
/// <para>DEPART (<see cref="PreparerAsync"/>, chaque borne, hote comme invite) : chaque heros personnel du joueur que le site donne et qu'aucune autre borne ne
/// tient est VERROUILLE, recupere (empreinte verifiee) et pose en <c>adventure\heroes\&lt;classe&gt;.in</c> ; le coeur (nelfeplay heros) installe celui de la
/// classe que le joueur joue (celle de son heros dans l'aventure, celle choisie en jeu pour un nouveau venu, ou <c>hero_class=</c> pour le heros du havre). Il dit
/// lequel dans <c>heroes\installed.json</c> : la borne rend aussitot les autres verrous et bat celui du heros joue toutes les 60 s.</para>
/// <para>FIN (<see cref="FinDeSeanceAsync"/>) : le heros joue EST le heros personnel (<c>personal</c>, ou <c>same</c> quand le monde exact a ete garde) : sa
/// version suivante est le <c>hero.out</c> que le coeur a ecrit a la derniere sauvegarde de groupe de CETTE seance (sans sauvegarde, rien n'est depose : jamais de
/// retour en arriere). Sinon, la regle d'avant (lecture de <c>group.npa</c>) : naissance du premier heros de sa classe, ou version de plus seulement si le heros de
/// l'aventure est strictement plus avance. Jamais bloquant pour la seance.</para>
/// </summary>
public sealed class HerosDeSeance
{
    private readonly IHavreSite _site;
    private readonly ILogger? _journal;
    private readonly Func<DateTime> _maintenant;
    private readonly TimeSpan _periode;
    private readonly ConcurrentDictionary<string, Preparation> _preparations = new(StringComparer.Ordinal);

    public HerosDeSeance(IHavreSite site, ILogger<HerosDeSeance>? journal = null) : this(site, journal, null, null)
    {
    }

    internal HerosDeSeance(IHavreSite site, ILogger? journal, Func<DateTime>? maintenant, TimeSpan? periode)
    {
        _site = site;
        _journal = journal;
        _maintenant = maintenant ?? (() => DateTime.UtcNow);
        _periode = periode ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>Les departs du havre en attente (classe du heros du havre, etage du portail) ; partages avec le service du havre.</summary>
    public DepartsDuHavre Departs { get; init; } = new();

    /// <summary>Un heros personnel verrouille par cette borne pour la seance, et l'empreinte du fichier pose.</summary>
    internal sealed record HeroPret(HeroDuJoueur Hero, string Jeton, long Generation, string Sha256);

    private sealed class Preparation
    {
        public required string DossierDuCoeur { get; init; }
        public required List<HeroPret> Prets { get; init; }
        public required CancellationTokenSource Arret { get; init; }
        public required string Seance { get; init; }
        public bool DepuisLeHavre { get; init; }
        public required string Univers { get; init; }
        public required DateTime DebutUtc { get; init; }
        public HeroInstalle? Installe { get; set; }
        public string? HeroEtat { get; set; }
        public readonly object Verrou = new();
    }

    /// <summary>Le dossier ou le coeur range <c>hero.out</c> en aventure : sous le dossier de sauvegardes de la seance. Pur.</summary>
    public static string DossierDuCoeur(string dossierDeSauvegardes, string univers) => Path.Combine(dossierDeSauvegardes, "devilutionx-nelfeplay", univers, "adventure");

    /// <summary>Le fichier de groupe du coeur, sous le dossier de sauvegardes de la seance. Pur.</summary>
    public static string GroupeDuCoeur(string dossierDeSauvegardes, string univers) => Path.Combine(DossierDuCoeur(dossierDeSauvegardes, univers), "group.npa");

    /// <summary>Le dossier des heros personnels poses pour le coeur (<c>adventure\heroes\</c>). Pur.</summary>
    public static string DossierDesHeros(string dossierDeSauvegardes, string univers) => Path.Combine(DossierDuCoeur(dossierDeSauvegardes, univers), "heroes");

    /// <summary>Pur : le heros d'une aventure devient une version du heros personnel seulement s'il est strictement plus avance (niveau).</summary>
    public static bool MeritUneVersion(int niveauDeLAventure, int niveauDuSite) => niveauDeLAventure > niveauDuSite;

    /// <summary>Le heros installe par le coeur pour cette seance, s'il l'a deja dit (journal, tests).</summary>
    /// <summary>LE HEROS DONT L'ETAT DE QUETES S'APPLIQUE a cette seance (10/12, par heros) : celui de la classe du havre, a defaut l'unique heros pose, puis celui que le coeur dit jouer. Null : inconnu (aucun etat n'est pose).</summary>
    public string? HeroDEtatDe(string cle) => _preparations.TryGetValue(cle, out var p) ? p.HeroEtat : _herosDeFin.TryGetValue(cle, out var fin) ? fin : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _herosDeFin = new(StringComparer.Ordinal);

    /// <summary>La seance part-elle d'une expedition du havre (le havre a note son depart) ? Vrai tant que sa preparation existe.</summary>
    public bool DepartDuHavre(string cle) => _preparations.TryGetValue(cle, out var p) && p.DepuisLeHavre;

    private readonly ConcurrentDictionary<string, ExpeditionFinie> _expeditions = new(StringComparer.Ordinal);

    /// <summary>Ce que la fin de la seance a decide (une fois <see cref="FinDeSeanceAsync"/> passee) : de quoi ecrire le recapitulatif et revenir au havre.</summary>
    public ExpeditionFinie? ExpeditionDe(string cle) => _expeditions.TryGetValue(cle, out var e) ? e : null;

    internal HeroInstalle? InstalleDe(string cle) => _preparations.TryGetValue(cle, out var p) ? p.Installe : null;

    /// <summary>Les heros encore verrouilles par cette borne pour cette seance (tests).</summary>
    internal IReadOnlyList<HeroPret> PretsDe(string cle)
    {
        if (!_preparations.TryGetValue(cle, out var p))
        {
            return [];
        }

        lock (p.Verrou)
        {
            return p.Prets.ToList();
        }
    }

    /// <summary>
    /// Pose les heros personnels du joueur pour le coeur et rend les lignes a ajouter a <c>player.ini</c> (<c>hero_class=</c>, <c>start_level=</c>). Site muet :
    /// aucun heros pose, le coeur joue comme avant. <paramref name="cle"/> = la salle (une preparation par seance).
    /// </summary>
    public async Task<string> PreparerAsync(string cle, string univers, string dossierDeSauvegardes, string? classeVoulue, int etage, CancellationToken ct, bool depuisLeHavre = false)
    {
        await AbandonnerAsync(cle).ConfigureAwait(false);
        var coeur = DossierDuCoeur(dossierDeSauvegardes, univers);
        var dossier = DossierDesHeros(dossierDeSauvegardes, univers);
        // Rien d'une seance d'avant : ni heros pose, ni ce que le coeur a dit ou exporte (la fin ne deposerait pas un vieux heros).
        try
        {
            if (Directory.Exists(dossier))
            {
                foreach (var vieux in Directory.EnumerateFiles(dossier))
                {
                    File.Delete(vieux);
                }
            }

            foreach (var vieux in new[] { "hero.out", "hero.json" })
            {
                var chemin = Path.Combine(coeur, vieux);
                if (File.Exists(chemin))
                {
                    File.Delete(chemin);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HEROS : dossier des heros de l'aventure non nettoye, aucun heros pose");
            return HerosDAventurePur.Lignes(null, etage);
        }

        var prets = new List<HeroPret>();
        var liste = await _site.ListerAsync(univers, ct).ConfigureAwait(false);
        if (liste.Ok && liste.Valeur is { } mesHeros)
        {
            foreach (var hero in mesHeros.Where(h => !h.Verrouille && HerosDAventurePur.FichierDeLaClasse(h.Classe) is not null)
                         .GroupBy(h => h.Classe.ToLowerInvariant()).Select(g => g.First()))
            {
                if (await PoserUnHerosAsync(hero, dossier, ct).ConfigureAwait(false) is { } pret)
                {
                    prets.Add(pret);
                }
            }
        }
        else
        {
            _journal?.LogInformation("HEROS : liste des heros indisponible ({Raison}), l'aventure part avec ses propres heros", liste.Raison);
        }

        var classe = HavrePur.ClasseConnue(classeVoulue) is { } voulue && prets.Any(p => string.Equals(p.Hero.Classe, voulue, StringComparison.OrdinalIgnoreCase)) ? voulue : null;
        var preparation = new Preparation { DossierDuCoeur = coeur, Prets = prets, Arret = new CancellationTokenSource(), Seance = cle, Univers = univers, DebutUtc = _maintenant(), DepuisLeHavre = depuisLeHavre };
        preparation.HeroEtat = classe is not null ? prets.FirstOrDefault(p => string.Equals(p.Hero.Classe, classe, StringComparison.OrdinalIgnoreCase))?.Hero.Id : prets.Count == 1 ? prets[0].Hero.Id : null;
        _preparations[cle] = preparation;
        if (prets.Count > 0)
        {
            PoserLaMarque(preparation);
            _ = Task.Run(() => SuivreAsync(preparation, preparation.Arret.Token));
        }

        _journal?.LogInformation("HEROS : {Nombre} heros personnel(s) pose(s) pour l'aventure ({Classes}){Voulue}{Etage}", prets.Count,
            string.Join(", ", prets.Select(p => p.Hero.Classe + " " + p.Hero.Nom)), classe is null ? string.Empty : ", heros du havre : " + classe,
            HerosDAventurePur.EtagesDeDepart.Contains(etage) ? ", depart a l'etage " + etage : string.Empty);
        return HerosDAventurePur.Lignes(classe, etage);
    }

    private async Task<HeroPret?> PoserUnHerosAsync(HeroDuJoueur hero, string dossier, CancellationToken ct)
    {
        var pris = await _site.VerrouillerAsync(hero.Id, ct).ConfigureAwait(false);
        if (!pris.Ok || pris.Valeur is null)
        {
            _journal?.LogInformation("HEROS : heros {Heros} non verrouille ({Raison}), il ne part pas", hero.Nom, pris.Raison);
            return null;
        }

        var recu = await _site.RecupererAsync(hero.Id, ct).ConfigureAwait(false);
        if (!recu.Ok || recu.Valeur is null || !string.Equals(HavrePur.Hex(recu.Valeur.Octets), recu.Valeur.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            await _site.DeverrouillerAsync(hero.Id, pris.Valeur.Jeton, CancellationToken.None).ConfigureAwait(false);
            _journal?.LogWarning("HEROS : heros {Heros} non recupere ({Raison})", hero.Nom, recu.Raison ?? "empreinte fausse");
            return null;
        }

        try
        {
            HavrePur.EcrireAtomique(Path.Combine(dossier, HerosDAventurePur.FichierDeLaClasse(hero.Classe)!), recu.Valeur.Octets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await _site.DeverrouillerAsync(hero.Id, pris.Valeur.Jeton, CancellationToken.None).ConfigureAwait(false);
            _journal?.LogWarning(ex, "HEROS : heros {Heros} non pose", hero.Nom);
            return null;
        }

        return new HeroPret(hero, pris.Valeur.Jeton, pris.Valeur.Generation, recu.Valeur.Sha256.ToLowerInvariant());
    }

    /// <summary>
    /// Pendant la seance : des que le coeur a dit quel heros il a installe, les autres verrous sont rendus ; celui du heros joue est battu toutes les 60 s.
    /// </summary>
    private async Task SuivreAsync(Preparation p, CancellationToken ct)
    {
        var dernierBattement = _maintenant();
        var limite = _maintenant() + TimeSpan.FromHours(12);
        try
        {
            while (!ct.IsCancellationRequested && _maintenant() < limite)
            {
                await Task.Delay(_periode, ct).ConfigureAwait(false);
                if (p.Installe is null && LireInstalle(p.DossierDuCoeur) is { } installe)
                {
                    p.Installe = installe;
                    List<HeroPret> rendus;
                    lock (p.Verrou)
                    {
                        p.HeroEtat = p.Prets.FirstOrDefault(h => HerosDAventurePur.AGarder(installe, h.Sha256))?.Hero.Id ?? p.HeroEtat;
                        rendus = p.Prets.Where(h => !HerosDAventurePur.AGarder(installe, h.Sha256)).ToList();
                        p.Prets.RemoveAll(rendus.Contains);
                    }

                    _journal?.LogInformation("HEROS : le coeur joue {Nom} ({Classe}, niveau {Niveau}, source {Source}{Exact}) ; {Rendus} verrou(s) rendu(s)",
                        installe.Nom, installe.Classe, installe.Niveau, installe.Source, installe.Exact ? ", monde exact" : string.Empty, rendus.Count);
                    foreach (var h in rendus)
                    {
                        await _site.DeverrouillerAsync(h.Hero.Id, h.Jeton, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                if (_maintenant() - dernierBattement >= HavrePur.Battement)
                {
                    dernierBattement = _maintenant();
                    List<HeroPret> tenus;
                    lock (p.Verrou)
                    {
                        tenus = p.Prets.ToList();
                    }

                    foreach (var h in tenus)
                    {
                        var battu = await _site.BattreAsync(h.Hero.Id, h.Jeton, CancellationToken.None).ConfigureAwait(false);
                        if (!battu.Ok && battu.Raison == "lock_lost")
                        {
                            _journal?.LogWarning("HEROS : verrou du heros {Heros} perdu pendant l'aventure, sa version ne sera pas deposee", h.Hero.Nom);
                            lock (p.Verrou)
                            {
                                p.Prets.Remove(h);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static HeroInstalle? LireInstalle(string dossierDuCoeur)
    {
        try
        {
            var chemin = Path.Combine(dossierDuCoeur, "heroes", "installed.json");
            return File.Exists(chemin) ? HerosDAventurePur.LireInstalle(File.ReadAllText(chemin)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Rend les verrous d'une preparation d'avant (seance qui n'a pas abouti).</summary>
    private async Task AbandonnerAsync(string cle)
    {
        if (!_preparations.TryRemove(cle, out var p))
        {
            return;
        }

        p.Arret.Cancel();
        List<HeroPret> tenus;
        lock (p.Verrou)
        {
            tenus = p.Prets.ToList();
            p.Prets.Clear();
        }

        foreach (var h in tenus)
        {
            await _site.DeverrouillerAsync(h.Hero.Id, h.Jeton, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Rend ce qui s'est passe (<c>birth</c>, <c>release</c>, <c>personal</c>, <c>none</c>, ou la raison d'un refus), pour le journal.</summary>
    public async Task<string> FinDeSeanceAsync(string cle, string univers, string dossierDeSauvegardes, string? poignee, string? seance, CancellationToken ct)
    {
        HeroPret? joue = null;
        HeroInstalle? installe = null;
        var debut = DateTime.MinValue;
        var depuisLeHavre = false;
        string? marque = null;
        var tenus = new List<HeroPret>();
        if (_preparations.TryRemove(cle, out var preparation))
        {
            debut = preparation.DebutUtc;
            depuisLeHavre = preparation.DepuisLeHavre;
            marque = Path.Combine(preparation.DossierDuCoeur, ExpeditionDepotPur.NomDeLaMarque);
            preparation.Arret.Cancel();
            installe = preparation.Installe ?? LireInstalle(preparation.DossierDuCoeur);
            lock (preparation.Verrou)
            {
                tenus = preparation.Prets.ToList();
                preparation.Prets.Clear();
            }

            joue = tenus.FirstOrDefault(h => HerosDAventurePur.AGarder(installe, h.Sha256));
            _herosDeFin[cle] = joue?.Hero.Id ?? preparation.HeroEtat;
        }

        // Les heros qui n'ont pas joue se rendent d'abord (la regle d'avant relit la liste et ne doit pas les voir tenus).
        foreach (var h in tenus.Where(h => !ReferenceEquals(h, joue)))
        {
            await _site.DeverrouillerAsync(h.Hero.Id, h.Jeton, CancellationToken.None).ConfigureAwait(false);
        }

        string suite;
        HerosRetrouve? vu = null;
        if (joue is not null)
        {
            suite = await DeposerLePersonnelAsync(joue, installe!, dossierDeSauvegardes, univers, debut, seance, ct, r => vu = r).ConfigureAwait(false);
        }
        else
        {
            suite = await DeposerLeHerosDuGroupeAsync(univers, dossierDeSauvegardes, poignee, seance, ct).ConfigureAwait(false);
        }

        _expeditions[cle] = new ExpeditionFinie(cle, univers, joue?.Hero.Id ?? (preparation is { } pr ? pr.HeroEtat : null), joue?.Hero.Nom, joue?.Hero.Classe, depuisLeHavre, debut, _maintenant(), suite,
            vu?.Niveau, vu?.Experience, vu?.Or, DossierDuCoeur(dossierDeSauvegardes, univers));

        // La marque reste tant que le depot n'a pas pu se faire (site injoignable) : le rattrapage le reprend.
        if (marque is not null && suite != "offline")
        {
            Retirer(marque);
        }

        return suite;
    }

    private void PoserLaMarque(Preparation p)
    {
        try
        {
            var marque = new MarqueDeDepart(p.Seance, p.Univers, p.DebutUtc, p.Prets.Select(h => new HerosMarque(h.Hero.Id, h.Hero.Classe, h.Hero.Nom, h.Sha256, h.Hero.Niveau)).ToList());
            HavrePur.EcrireAtomique(Path.Combine(p.DossierDuCoeur, ExpeditionDepotPur.NomDeLaMarque), ExpeditionDepotPur.EcrireLaMarque(marque));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HEROS : marque de depart non ecrite, le rattrapage d'un arret de l'API ne sera pas possible");
        }
    }

    private static void Retirer(string chemin)
    {
        try
        {
            File.Delete(chemin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Le heros joue tel que la fin de seance le retrouve : le <c>hero.out</c> du dernier enregistrement de groupe (<c>hero.json</c> concordant, meme classe), ou la
    /// sauvegarde <c>multi_N.sv</c> du heros local ecrite depuis le depart de la seance si elle est plus recente (une expedition solo n'enregistre aucun groupe :
    /// le coeur n'ecrit alors que cette sauvegarde, a la sortie). Null : rien de lisible.
    /// </summary>
    internal static HerosRetrouve? RetrouverLeHeros(string dossierDeSauvegardes, string univers, string classe, int niveauDeDepart, DateTime debutUtc)
    {
        byte[]? octetsOut = null;
        HeroJson? meta = null;
        DateTime? ecritOut = null;
        string? sauvegarde = null;
        try
        {
            var coeur = DossierDuCoeur(dossierDeSauvegardes, univers);
            var cheminMeta = Path.Combine(coeur, "hero.json");
            var cheminOut = Path.Combine(coeur, "hero.out");
            if (File.Exists(cheminMeta) && File.Exists(cheminOut))
            {
                meta = HavrePur.LireHeroJson(File.ReadAllText(cheminMeta));
                octetsOut = File.ReadAllBytes(cheminOut);
                ecritOut = File.GetLastWriteTimeUtc(cheminOut);
            }

            var dossierDuJeu = Path.Combine(dossierDeSauvegardes, "devilutionx-nelfeplay", univers);
            if (Directory.Exists(dossierDuJeu))
            {
                sauvegarde = ExpeditionDepotPur.ChoisirLaSauvegarde(Directory.EnumerateFiles(dossierDuJeu).Where(f => ExpeditionDepotPur.EstUneSauvegardeDeHeros(Path.GetFileName(f)))
                    .Select(f => (f, File.GetLastWriteTimeUtc(f))), debutUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var outValide = octetsOut is not null && meta is not null && string.Equals(meta.Sha256, HavrePur.Hex(octetsOut), StringComparison.OrdinalIgnoreCase)
            && string.Equals(meta.Classe, classe, StringComparison.OrdinalIgnoreCase);
        if (sauvegarde is not null && ExpeditionDepotPur.LaSauvegardeEmporte(outValide ? ecritOut : null, File.GetLastWriteTimeUtc(sauvegarde)))
        {
            try
            {
                var octets = File.ReadAllBytes(sauvegarde);
                if (octets.Length > 0)
                {
                    return new HerosRetrouve(octets, ExpeditionDepotPur.NiveauDuDepot(niveauDeDepart, outValide ? meta!.Niveau : null), "sauvegarde " + Path.GetFileName(sauvegarde));   // experience et or : inconnus (archive opaque)
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return outValide ? new HerosRetrouve(octetsOut!, ExpeditionDepotPur.NiveauDuDepot(niveauDeDepart, meta!.Niveau), "hero.out", meta.Experience, meta.Or) : null;
    }

    /// <summary>
    /// RATTRAPAGE (10/12) : une seance avec heros dont la marque de depart est restee (API arretee pendant la seance, site injoignable a la fin, ancienne version
    /// qui ne savait pas lire la sauvegarde) : le heros joue est retrouve, le verrou repris et la version deposee ; si le verrou ne se reprend pas, l'archive est
    /// rangee dans <paramref name="perdus"/> (jamais effacee). <paramref name="racineDesSauvegardes"/> = <c>...\adventure\saves</c>. Rend le nombre de marques traitees.
    /// </summary>
    public async Task<int> RattraperAsync(string racineDesSauvegardes, Func<string, string> perdus, CancellationToken ct)
    {
        if (!Directory.Exists(racineDesSauvegardes))
        {
            return 0;
        }

        var traitees = 0;
        foreach (var marquePath in Directory.EnumerateFiles(racineDesSauvegardes, ExpeditionDepotPur.NomDeLaMarque, SearchOption.AllDirectories).ToList())
        {
            string? texte;
            try
            {
                texte = File.ReadAllText(marquePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (ExpeditionDepotPur.LireLaMarque(texte) is not { } marque || _preparations.ContainsKey(marque.Seance))
            {
                continue;
            }

            // marquePath = <sauvegardes>\devilutionx-nelfeplay\<univers>\adventure\depot_attendu.json
            var dossierDeSauvegardes = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(marquePath)!, "..", "..", ".."));
            var coeur = Path.GetDirectoryName(marquePath)!;
            var installe = LireInstalle(coeur);
            var joue = marque.Heros.FirstOrDefault(h => HerosDAventurePur.AGarder(installe, h.Sha256In));
            if (installe is null || joue is null)
            {
                _journal?.LogInformation("HEROS : marque de depart de {Seance} sans heros joue lisible, retiree", marque.Seance);
                Retirer(marquePath);
                continue;
            }

            var retrouve = RetrouverLeHeros(dossierDeSauvegardes, marque.Univers, joue.Classe, joue.Niveau, marque.DebutUtc);
            if (retrouve is null || string.Equals(HavrePur.Hex(retrouve.Octets), joue.Sha256In, StringComparison.OrdinalIgnoreCase))
            {
                _journal?.LogInformation("HEROS : rattrapage de {Seance} : {Heros} sans sauvegarde nouvelle, rien a deposer", marque.Seance, joue.Nom);
                Retirer(marquePath);
                continue;
            }

            if (joue.HeroId.Length == 0)
            {
                // Marque posee a la main (seance d'avant la marque) : le heros est retrouve par son nom et sa classe.
                var liste = await _site.ListerAsync(marque.Univers, ct).ConfigureAwait(false);
                if (!liste.Ok || liste.Valeur is null)
                {
                    return traitees;
                }

                var trouve = liste.Valeur.FirstOrDefault(h => string.Equals(h.Nom, joue.Nom, StringComparison.Ordinal) && string.Equals(h.Classe, joue.Classe, StringComparison.OrdinalIgnoreCase));
                if (trouve is null)
                {
                    _journal?.LogWarning("HEROS : rattrapage de {Seance} : heros {Heros} introuvable sur le site", marque.Seance, joue.Nom);
                    RangerDansPerdus(perdus(marque.Univers), "inconnu", retrouve.Octets);
                    Retirer(marquePath);
                    traitees++;
                    continue;
                }

                joue = joue with { HeroId = trouve.Id };
            }

            var verrou = await _site.VerrouillerAsync(joue.HeroId, ct).ConfigureAwait(false);
            if (!verrou.Ok || verrou.Valeur is null)
            {
                if (verrou.Raison == "offline")
                {
                    return traitees;
                }

                RangerDansPerdus(perdus(marque.Univers), joue.HeroId, retrouve.Octets);
                _journal?.LogWarning("HEROS : rattrapage de {Seance} : verrou de {Heros} non repris ({Raison}), archive rangee dans perdus", marque.Seance, joue.Nom, verrou.Raison);
                Retirer(marquePath);
                traitees++;
                continue;
            }

            var depot = await _site.DeposerAsync(joue.HeroId, verrou.Valeur.Jeton, verrou.Valeur.Generation, retrouve.Octets, retrouve.Niveau, marque.Seance, ct).ConfigureAwait(false);
            if (!depot.Ok)
            {
                await _site.DeverrouillerAsync(joue.HeroId, verrou.Valeur.Jeton, CancellationToken.None).ConfigureAwait(false);
                if (depot.Raison == "offline")
                {
                    return traitees;
                }

                RangerDansPerdus(perdus(marque.Univers), joue.HeroId, retrouve.Octets);
            }

            _journal?.LogInformation("HEROS : rattrapage de {Seance} : version {Seq} de {Heros} ({Source}, niveau {Niveau}) ({Statut})", marque.Seance, depot.Valeur, joue.Nom, retrouve.Source, retrouve.Niveau, depot.Ok ? "ok" : depot.Raison + ", rangee dans perdus");
            Retirer(marquePath);
            traitees++;
        }

        return traitees;
    }

    private void RangerDansPerdus(string dossier, string heroId, byte[] octets)
    {
        try
        {
            Directory.CreateDirectory(dossier);
            HavrePur.EcrireAtomique(Path.Combine(dossier, heroId + "-" + _maintenant().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".hero"), octets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HEROS : archive non rangee dans perdus");
        }
    }

    /// <summary>
    /// Le heros personnel a joue : sa version suivante est le <c>hero.out</c> de la derniere sauvegarde de groupe de la seance (<c>hero.json</c> concordant, meme
    /// classe). Sans sauvegarde dans la seance : aucune version, le verrou est rendu.
    /// </summary>
    private async Task<string> DeposerLePersonnelAsync(HeroPret joue, HeroInstalle installe, string dossierDeSauvegardes, string univers, DateTime debutUtc, string? seance, CancellationToken ct, Action<HerosRetrouve>? vu = null)
    {
        var retrouve = RetrouverLeHeros(dossierDeSauvegardes, univers, joue.Hero.Classe, Math.Max(joue.Hero.Niveau, installe.Niveau), debutUtc);
        if (retrouve is null)
        {
            await _site.DeverrouillerAsync(joue.Hero.Id, joue.Jeton, CancellationToken.None).ConfigureAwait(false);
            _journal?.LogInformation("HEROS : {Heros} a joue l'aventure sans sauvegarde lisible (ni hero.out de groupe, ni multi_N.sv de la seance), aucune version (verrou rendu)", joue.Hero.Nom);
            return "no_save";
        }

        vu?.Invoke(retrouve);
        var octets = retrouve.Octets;
        var meta = new HeroJson(joue.Hero.Nom, joue.Hero.Classe, retrouve.Niveau, HavrePur.Hex(octets), null);
        if (string.Equals(HavrePur.Hex(octets), joue.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            await _site.DeverrouillerAsync(joue.Hero.Id, joue.Jeton, CancellationToken.None).ConfigureAwait(false);
            return "unchanged";
        }

        var depot = await _site.DeposerAsync(joue.Hero.Id, joue.Jeton, joue.Generation, octets, meta.Niveau, seance, ct).ConfigureAwait(false);
        if (!depot.Ok)
        {
            await _site.DeverrouillerAsync(joue.Hero.Id, joue.Jeton, CancellationToken.None).ConfigureAwait(false);
        }

        _journal?.LogInformation("HEROS : version {Seq} du heros personnel {Heros} apres l'aventure ({Source}, niveau {Niveau}) ({Statut})", depot.Valeur, joue.Hero.Nom,
            installe.Source + ", " + retrouve.Source, meta.Niveau, depot.Ok ? "ok" : depot.Raison);
        return depot.Ok ? "personal" : depot.Raison ?? "other";
    }

    /// <summary>La regle d'avant : le heros du joueur dans <c>group.npa</c> nait, ou devient une version s'il est strictement plus avance.</summary>
    private async Task<string> DeposerLeHerosDuGroupeAsync(string univers, string dossierDeSauvegardes, string? poignee, string? seance, CancellationToken ct)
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

                // Le heros personnel de cette classe n'a pas joue cette seance (pas pose : verrouille ailleurs, site muet, coeur d'avant) : celui de l'aventure est
                // un autre fil. Il ne remplace le heros personnel que s'il est alle plus loin ; jamais un retour en arriere (objets et or du havre perdus).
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

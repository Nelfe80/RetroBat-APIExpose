using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using RetroBat.Api.Multiplayer;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Les dossiers du havre d'un univers : sauvegardes de RetroArch et dossier d'echange du coeur (CONTRAT.md, « Dossier d'echange »).</summary>
public sealed record HavreChemins(string DossierDeSauvegardes, string Echange)
{
    public static HavreChemins Pour(string racine, string univers)
    {
        var sauvegardes = Path.Combine(racine, "state", "nelfeplay", "haven", univers);
        return new HavreChemins(sauvegardes, Path.Combine(sauvegardes, "devilutionx-nelfeplay", univers, "haven"));
    }

    public string HeroIn => Path.Combine(Echange, "hero.in");

    public string HeroOut => Path.Combine(Echange, "hero.out");

    public string HeroMeta => Path.Combine(Echange, "hero.json");

    public string PlayerIni => Path.Combine(Echange, "player.ini");

    public string Moi => Path.Combine(Echange, "me.json");

    public string Fantomes => Path.Combine(Echange, "ghosts.json");

    public string Portail => Path.Combine(Echange, "portal.json");

    public string Interaction => Path.Combine(Echange, "interact.json");

    /// <summary>Les faits du havre emis par le coeur (lot 10a, CONTRAT_ETAT_HAVRE.md §4.1) : <c>{"t","keys":{...}}</c>, cumulatif.</summary>
    /// <summary>Le recapitulatif de la derniere expedition (<c>recap.json</c>, ecrit par l'API avant la relance, lu puis supprime par le coeur).</summary>
    public string Recap => Path.Combine(Echange, "recap.json");

    public string SortieEtat => Path.Combine(Echange, "state.out.json");

    /// <summary>L'expedition sur place, ecrite par le coeur (<see cref="ExpeditionSurPlacePur"/>) : jamais effacee pendant la seance, rangee a l'entree suivante.</summary>
    public string Expedition => Path.Combine(Echange, ExpeditionSurPlacePur.NomDuFichier);

    public string EnAttente => Path.Combine(DossierDeSauvegardes, "en_attente");

    public string Perdus => Path.Combine(DossierDeSauvegardes, "perdus");
}

/// <summary>Ce que le lanceur reçoit : le jeu installe et les dossiers, deja prepares.</summary>
public sealed record HavreLancement(MultiplayerInstalledGame Jeu, string Univers, HavreChemins Chemins);

/// <summary>Le Diablo du havre une fois lance : sa fin, et la demande de fermeture douce.</summary>
public interface IHavreSession
{
    Task Sortie { get; }

    /// <summary>Le processus du lanceur est-il termine (<c>HasExited</c>, relu a chaque tour) ? Par defaut non (sessions sans processus).</summary>
    bool ProcessusTermine => false;

    void DemanderLaFermeture();
}

/// <summary>Lance le jeu en mode havre (lancement direct, sans salle ni netplay). Null : refuse.</summary>
public interface IHavreLanceur
{
    Task<IHavreSession?> LancerAsync(HavreLancement lancement, CancellationToken ct);
}

/// <summary>
/// LE HAVRE (05/12, CONTRAT.md « Havre de Diablo ») : entrer avec son heros, tenir son verrou, relayer les positions par le site, deposer le heros a la
/// sortie. Une seule entree a la fois. Les pannes sont rangees : site injoignable (le depot attend dans <c>en_attente</c>, les fantomes se vident),
/// coeur ferme brutalement (le dernier <c>hero.out</c> fait foi), verrou perdu (le heros joue reste dans <c>perdus</c>, jamais depose).
/// </summary>
public sealed class HavreService
{
    private readonly IHavreSite _site;
    private readonly IHavreLanceur _lanceur;
    private readonly ILogger? _journal;
    private readonly Func<DateTime> _maintenant;
    private readonly Func<TimeSpan, CancellationToken, Task> _attendre;
    private readonly string _racine;
    private readonly Func<bool> _retroArchTourne;
    private readonly object _verrou = new();
    private Entree? _entree;

    public HavreService(IHavreSite site, IHavreLanceur lanceur, string racine, ILogger? journal = null, Func<DateTime>? maintenant = null,
        Func<TimeSpan, CancellationToken, Task>? attendre = null, Func<bool>? retroArchTourne = null)
    {
        _retroArchTourne = retroArchTourne ?? RetroArchTourneVraiment;
        _site = site;
        _lanceur = lanceur;
        _racine = racine;
        _journal = journal;
        _maintenant = maintenant ?? (() => DateTime.UtcNow);
        _attendre = attendre ?? ((duree, ct) => Task.Delay(duree, ct));
    }

    private static bool RetroArchTourneVraiment()
    {
        var tous = RetroBat.Api.Infrastructure.RetroArchProcessus.Tous();
        var oui = tous.Length > 0;
        foreach (var p in tous)
        {
            p.Dispose();
        }

        return oui;
    }

    private sealed class Entree
    {
        /// <summary>L'instant de l'entree (horloge du service) : <c>status.json</c> doit etre plus recent.</summary>
        public DateTime Debut { get; init; }

        public DateTime? SansRetroArchDepuis { get; set; }

        public string? PositionVue { get; set; }

        public DateTime FigeeDepuis { get; set; }

        public required HeroDuJoueur Hero { get; init; }

        public required string Univers { get; init; }

        public string JeuId { get; init; } = string.Empty;

        public required HavreChemins Chemins { get; init; }

        public required string EmpreinteDEntree { get; init; }

        public VerrouDuHeros? Verrou { get; set; }

        public IHavreSession? Session { get; set; }

        public IReadOnlyList<HeroPresent> Presents { get; set; } = [];

        public IReadOnlyList<HeroPresent> BrutDuSite { get; set; } = [];

        public bool VerrouPerdu { get; set; }

        public long PortailTraite { get; set; }

        public long InteractionTraitee { get; set; }

        public long EtatTraite { get; set; }

        /// <summary>Le drapeau <c>expedition=inplace</c> est pose dans <c>player.ini</c> de cette entree (havre seul).</summary>
        public bool SurPlace { get; init; }

        /// <summary>La derniere ligne d'<c>expedition.json</c> vue ; son <c>seq</c> et son etat servent a ne journaliser que les changements.</summary>
        public ExpeditionDuCoeur? Expedition { get; set; }

        public string? Poignee { get; init; }

        public HavreGroupeSession? Groupe { get; set; }

        public string SeanceId { get; } = Guid.NewGuid().ToString("N");
    }

    /// <summary>Le havre change (entree, presents, sortie) : le panneau se redessine.</summary>
    public event Action? Change;

    /// <summary>Un portail est franchi dans le havre (<c>portal.json</c> neuf) : le panneau decide du depart (<see cref="HavrePur.DecisionDuPortail"/>).</summary>
    public event Action<PortailFranchi>? QuandUnPortailEstFranchi;

    /// <summary>Le joueur agit sur un fantome dans le jeu (<c>interact.json</c> : inviter, ou accepter son invitation).</summary>
    public event Action<InteractionDuHavre>? QuandOnInteragit;

    /// <summary>Les poignees (minuscules) des heros qui ont invite le joueur, et celles du groupe du havre : posees par le panneau, lues a chaque tour pour marquer les fantomes.</summary>
    public Func<IReadOnlySet<string>>? InvitantsDuMoment { get; set; }

    public Func<IReadOnlySet<string>>? GroupeDuMoment { get; set; }

    public bool EnCours { get { lock (_verrou) return _entree is not null; } }

    public HeroDuJoueur? HerosDuHavre { get { lock (_verrou) return _entree?.Hero; } }

    /// <summary>L'identifiant du jeu du havre en cours (<c>devilutionx/diablo</c>) ; null hors havre.</summary>
    public string? JeuDuHavre { get { lock (_verrou) return _entree?.JeuId; } }

    public string? UniversDuHavre { get { lock (_verrou) return _entree?.Univers; } }

    /// <summary>L'expedition sur place en cours ou la derniere de la seance (<c>expedition.json</c>) ; null hors havre, sans drapeau ou avec un coeur qui ne l'ecrit pas.</summary>
    public ExpeditionDuCoeur? ExpeditionSurPlace { get { lock (_verrou) return _entree?.Expedition; } }

    /// <summary>Le lieu du heros pour le panneau, le site et ES : « expedition » tant qu'il est dans le donjon du havre, « town » sinon (<see cref="ExpeditionSurPlacePur.Lieu"/>).</summary>
    public string LieuDuHeros { get { lock (_verrou) return ExpeditionSurPlacePur.Lieu(_entree?.Expedition); } }

    public IReadOnlyList<HeroPresent> Presents { get { lock (_verrou) return _entree?.Presents ?? []; } }

    /// <summary>Entre dans le havre avec ce heros. Rend la raison d'un refus (<c>busy</c>, <c>locked</c>, <c>offline</c>, <c>hero_unavailable</c>, <c>launch_failed</c>...) ou null.</summary>
    public async Task<string?> EntrerAsync(MultiplayerInstalledGame jeu, string univers, HeroDuJoueur hero, string? poignee, CancellationToken ct)
    {
        var chemins = HavreChemins.Pour(_racine, univers);
        lock (_verrou)
        {
            if (_entree is not null)
            {
                return "busy";
            }

            // Une reservation vide : la seconde entree attend la premiere.
            _entree = new Entree { Hero = hero, Univers = univers, JeuId = jeu.Game.Id, Chemins = chemins, EmpreinteDEntree = string.Empty };
        }

        try
        {
            await RetenterLesDepotsAsync(ct).ConfigureAwait(false);
            await RattraperLesExpeditionsAsync(ct).ConfigureAwait(false);
            var verrou = await _site.VerrouillerAsync(hero.Id, ct).ConfigureAwait(false);
            if (!verrou.Ok || verrou.Valeur is null)
            {
                _journal?.LogInformation("HAVRE : heros {Heros} non verrouille ({Raison})", hero.Nom, verrou.Raison);
                return verrou.Raison ?? "hero_unavailable";
            }

            var maintenant = _maintenant();
            var pris = new VerrouDuHeros(hero.Id, verrou.Valeur.Jeton, verrou.Valeur.Generation, maintenant, maintenant, maintenant);
            var recu = await _site.RecupererAsync(hero.Id, ct).ConfigureAwait(false);
            if (!recu.Ok || recu.Valeur is null || !string.Equals(HavrePur.Hex(recu.Valeur.Octets), recu.Valeur.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                await _site.DeverrouillerAsync(hero.Id, pris.Jeton, CancellationToken.None).ConfigureAwait(false);
                _journal?.LogWarning("HAVRE : heros {Heros} non recupere ({Raison})", hero.Nom, recu.Raison ?? "empreinte fausse");
                return recu.Ok ? "bad_hash" : recu.Raison ?? "offline";
            }

            // L'etat du joueur (site puis local) : les cles de quete reecrites dans player.ini que le coeur lit a chaque visite.
            var lignesDEtat = Etat is null ? string.Empty : await Etat.LignesPourLancerAsync(poignee, hero.Id, univers, ct).ConfigureAwait(false);
            // Havre SEUL : le coeur peut descendre dans le donjon sans relance (drapeau). Un groupe de plus d'un heros garde la relance sous le rideau.
            var surPlace = ExpeditionSurPlacePur.HavreSeul(Groupe?.Instantane());
            if (!Preparer(chemins, univers, recu.Valeur.Octets, poignee, hero with { Nom = recu.Valeur.RenameTo ?? hero.Nom }, lignesDEtat, surPlace))
            {
                await _site.DeverrouillerAsync(hero.Id, pris.Jeton, CancellationToken.None).ConfigureAwait(false);
                return "disk";
            }

            var entree = new Entree { Hero = hero, Univers = univers, JeuId = jeu.Game.Id, Chemins = chemins, EmpreinteDEntree = HavrePur.Hex(recu.Valeur.Octets), Verrou = pris, Poignee = poignee, Debut = _maintenant(), FigeeDepuis = _maintenant(), SurPlace = surPlace };
            if (Groupe is { } contexte)
            {
                entree.Groupe = new HavreGroupeSession(_site, chemins, univers, hero, poignee, contexte, _racine, _journal);
            }

            var session = await _lanceur.LancerAsync(new HavreLancement(jeu, univers, chemins), ct).ConfigureAwait(false);
            if (session is null)
            {
                await _site.DeverrouillerAsync(hero.Id, pris.Jeton, CancellationToken.None).ConfigureAwait(false);
                return "launch_failed";
            }

            entree.Session = session;
            lock (_verrou)
            {
                _entree = entree;
            }

            _journal?.LogInformation("HAVRE : {Heros} entre dans le havre de {Univers}", hero.Nom, univers);
            Change?.Invoke();
            _ = Task.Run(() => TournerAsync(entree));
            return null;
        }
        finally
        {
            lock (_verrou)
            {
                if (_entree is { Session: null })
                {
                    _entree = null;
                }
            }
        }
    }

    /// <summary>Les departs du havre en aventure (classe du heros, etage du portail), lus par la preparation de l'aventure qui suit (<see cref="HerosDeSeance"/>).</summary>
    public DepartsDuHavre Departs { get; init; } = new();

    /// <summary>L'etat du havre garde par joueur (lot 10a) : relu a l'entree pour <c>player.ini</c>, nourri par <c>state.out.json</c>. Absent : comme avant.</summary>
    public HavreEtatService? Etat { get; init; }

    /// <summary>Le groupe et le chat du havre (CONTRAT_GROUPE_HAVRE.md) : fourni par le panneau MULTIPLAYER (la salle d'aventure fait le groupe). Absent : le havre reste solo, <c>portal.json</c> comme avant.</summary>
    public HavreGroupeContexte? Groupe { get; set; }

    /// <summary>
    /// LE HAVRE SE FERME POUR UNE AVENTURE (portail du chef, decompte de la salle, A maintenu) : la classe du heros du havre et l'etage du portail (0 : la ville)
    /// sont notes ; l'aventure qui suit part avec CE heros (<c>hero_class=</c>) et, pour une partie neuve, a cet etage (<c>start_level=</c>).
    /// </summary>
    public void NoterLeDepartEnAventure(int etage)
    {
        lock (_verrou)
        {
            if (_entree is { } entree)
            {
                Departs.Noter(entree.JeuId, entree.Hero.Classe, etage, _maintenant());
                _journal?.LogInformation("HAVRE : depart en aventure avec {Heros} ({Classe}){Etage}", entree.Hero.Nom, entree.Hero.Classe, etage > 0 ? ", etage " + etage : string.Empty);
            }
        }
    }

    /// <summary>Demande la sortie du havre (fermeture douce du jeu) ; le depot se fait quand il est sorti. Rend quand c'est fini ou apres 90 s.</summary>
    public async Task QuitterAsync()
    {
        Entree? entree;
        lock (_verrou)
        {
            entree = _entree;
        }

        if (entree?.Session is not { } session)
        {
            return;
        }

        session.DemanderLaFermeture();
        try
        {
            await session.Sortie.WaitAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private bool Preparer(HavreChemins chemins, string univers, byte[] octets, string? poignee, HeroDuJoueur hero, string lignesDEtat, bool surPlace = false)
    {
        try
        {
            Directory.CreateDirectory(chemins.Echange);
            // Un hero.out reste d'une seance jamais deposee (API relancee, sortie en panne) : range AVANT d'etre efface, jamais perdu.
            RangerLeRestant(chemins);
            foreach (var vieux in new[] { chemins.HeroOut, chemins.HeroMeta, chemins.Moi, chemins.Fantomes, chemins.Portail, chemins.Interaction, chemins.SortieEtat, chemins.Expedition }
                .Concat(new[] { "status.json", "party.json", "party_cmd.json", "vote.json", "vote_cmd.json", "chat_in.json", "chat_out.json", "inspect.json" }.Select(n => Path.Combine(chemins.Echange, n))))
            {
                File.Delete(vieux);
            }

            HavrePur.EcrireAtomique(chemins.HeroIn, octets);
            // recap.json n'est JAMAIS efface ici : le coeur l'affiche a l'arrivee (retour d'une aventure relancee).
            var ini = HavrePur.PlayerIni(poignee, hero.Nom) + lignesDEtat;
            HavrePur.EcrireAtomique(chemins.PlayerIni, ini + (surPlace ? ExpeditionSurPlacePur.LigneDuDrapeau : string.Empty));
            // Le coeur lit l'identite la ou l'aventure la pose (identity_file du catalogue) : le meme fichier y est aussi range.
            HavrePur.EcrireAtomique(Path.Combine(chemins.DossierDeSauvegardes, "devilutionx-nelfeplay", univers, "adventure", "player.ini"), ini);
            HavrePur.EcrireAtomique(chemins.Fantomes, HavrePur.FantomesJson(_maintenant().Ticks / TimeSpan.TicksPerMillisecond, [], null));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HAVRE : dossier d'echange non prepare");
            return false;
        }
    }

    private async Task TournerAsync(Entree entree)
    {
        var chemins = entree.Chemins;
        var echecs = 0;
        var dernierSucces = _maintenant();
        var fantomesVides = false;
        MaPosition? precedente = null;
        var auRepos = false;
        using var arret = new CancellationTokenSource();
        var fin = entree.Session!.Sortie;
        try
        {
            while (true)
            {
                var maintenant = _maintenant();
                var cause = ConstaterLaFin(entree, fin, maintenant);
                if (cause != CauseDeFinDuHavre.Aucune)
                {
                    _journal?.LogInformation("HAVRE : fin constatee par {Cause} ({Heros})", NomDeLaCause(cause), entree.Hero.Nom);
                    break;
                }

                var position = HavrePur.LirePosition(Lire(chemins.Moi));
                auRepos = position is not null && precedente is not null && position.X == precedente.X && position.Y == precedente.Y && !position.Marche;
                precedente = position ?? precedente;

                if (entree.Verrou is { } verrou && !entree.VerrouPerdu)
                {
                    switch (HavrePur.ConduiteDuVerrou(verrou, maintenant))
                    {
                        case SuiteDuVerrou.Battre:
                            var battement = await _site.BattreAsync(verrou.HeroId, verrou.Jeton, CancellationToken.None).ConfigureAwait(false);
                            entree.Verrou = verrou with { DernierEssai = maintenant, DernierBattementReussi = battement.Ok ? maintenant : verrou.DernierBattementReussi };
                            if (!battement.Ok && battement.Raison == "lock_lost")
                            {
                                entree.VerrouPerdu = true;
                            }

                            break;
                        case SuiteDuVerrou.Perdu:
                            entree.VerrouPerdu = true;
                            _journal?.LogWarning("HAVRE : verrou de {Heros} perdu (aucun battement reussi)", entree.Hero.Nom);
                            break;
                    }
                }

                if (entree.SurPlace)
                {
                    SuivreLExpedition(entree, Lire(chemins.Expedition));
                }

                // Dans le donjon (expedition sur place) me.json porte des coordonnees du donjon : rien n'est envoye au site, qui dessinerait un fantome en ville. Le verrou, lui, est battu.
                if (position is not null && entree.Verrou is { } v2 && ExpeditionSurPlacePur.PositionAEnvoyer(entree.Expedition))
                {
                    var reponse = await _site.SonderAsync(entree.Univers, v2.HeroId, v2.Jeton, position, CancellationToken.None).ConfigureAwait(false);
                    if (reponse.Ok && reponse.Valeur is { } autres)
                    {
                        echecs = 0;
                        dernierSucces = maintenant;
                        fantomesVides = false;
                        // Le site ne rend jamais soi-meme ; garde de plus : le heros local n'est ni un fantome ni une ligne a inviter.
                        entree.BrutDuSite = autres.Where(h => !string.Equals(h.HeroId, entree.Hero.Id, StringComparison.Ordinal)).ToList();
                        entree.Presents = HavrePur.Marquer(entree.BrutDuSite, InvitantsDuMoment?.Invoke(), GroupeDuMoment?.Invoke());
                        Ecrire(chemins.Fantomes, HavrePur.FantomesJson(Ms(maintenant), entree.Presents, null));
                        Change?.Invoke();
                    }
                    else if (reponse.Raison == "no_lock" && !entree.VerrouPerdu)
                    {
                        // Le site ne reconnait plus le verrou (echu, ou repris) : un nouveau verrou, sinon le heros est tenu pour perdu.
                        var neuf = await _site.VerrouillerAsync(v2.HeroId, CancellationToken.None).ConfigureAwait(false);
                        if (neuf.Ok && neuf.Valeur is not null)
                        {
                            entree.Verrou = v2 with { Jeton = neuf.Valeur.Jeton, Generation = neuf.Valeur.Generation, DernierBattementReussi = maintenant, DernierEssai = maintenant };
                        }
                        else if (neuf.Raison != "offline")
                        {
                            entree.VerrouPerdu = true;
                        }

                        echecs++;
                    }
                    else
                    {
                        echecs++;
                        if (!fantomesVides && maintenant - dernierSucces >= HavrePur.PeremptionDesFantomes)
                        {
                            fantomesVides = true;
                            entree.Presents = [];
                            Ecrire(chemins.Fantomes, HavrePur.FantomesJson(Ms(maintenant), [], null));
                            Change?.Invoke();
                        }
                    }
                }

                // Les reperes du coeur (qui m'invite, qui est du groupe) suivent l'etat des invitations a chaque tour, meme entre deux sondages.
                if (entree.BrutDuSite.Count > 0)
                {
                    var marques = HavrePur.Marquer(entree.BrutDuSite, InvitantsDuMoment?.Invoke(), GroupeDuMoment?.Invoke());
                    if (!marques.SequenceEqual(entree.Presents))
                    {
                        entree.Presents = marques;
                        Ecrire(chemins.Fantomes, HavrePur.FantomesJson(Ms(maintenant), marques, null));
                        Change?.Invoke();
                    }
                }

                if (HavrePur.LireInteraction(Lire(chemins.Interaction)) is { } interaction && interaction.T != entree.InteractionTraitee)
                {
                    entree.InteractionTraitee = interaction.T;
                    QuandOnInteragit?.Invoke(interaction);
                }

                if (Etat is not null)
                {
                    entree.EtatTraite = await Etat.NoterLaSortieDuHavreAsync(entree.Poignee, entree.Hero.Id, entree.Univers, Lire(chemins.SortieEtat), entree.EtatTraite, entree.SeanceId, CancellationToken.None).ConfigureAwait(false);
                }

                if (entree.Groupe is { } groupe)
                {
                    try
                    {
                        await groupe.TournerAsync(maintenant, entree.Presents, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _journal?.LogDebug(ex, "HAVRE : tour du groupe en erreur");
                    }
                }

                if (HavrePur.LirePortail(Lire(chemins.Portail)) is { } portail && portail.T != entree.PortailTraite)
                {
                    entree.PortailTraite = portail.T;
                    if (ExpeditionSurPlacePur.LeCoeurSEnOccupe(entree.SurPlace, entree.Expedition, Ms(entree.Debut)))
                    {
                        // Le coeur mene l'expedition sur place : jamais de PartirSeulAsync ni de relance (un portal.json d'avant ou de trop est ignore).
                        _journal?.LogInformation("HAVRE : portal.json ignore, l'expedition se joue sur place (seq {Seq})", entree.Expedition?.Seq);
                    }
                    else if (HavreGroupePur.PortailDirectAutorise(Groupe?.Instantane()))
                    {
                        // Ecart A : avec un groupe (meme d'un seul), le portail ne part plus seul : le chef choisit puis lance (party_cmd), l'API enchaine.
                        QuandUnPortailEstFranchi?.Invoke(portail);
                    }
                }

                try
                {
                    await Task.WhenAny(fin, _attendre(HavrePur.CadenceDuSondage(echecs, auRepos), arret.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        catch (Exception ex)
        {
            _journal?.LogWarning(ex, "HAVRE : boucle du havre interrompue");
        }

        try
        {
            // La sortie est bornee : un site qui ne repond pas ne garde pas le havre « en cours » (le hero.out restant est range a l'entree suivante).
            await FinirAsync(entree).WaitAsync(DelaiMaxDeLaSortie).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _journal?.LogWarning("HAVRE : sortie du havre trop longue (> {Delai} s), le hero.out restant sera range a la prochaine entree", (int) DelaiMaxDeLaSortie.TotalSeconds);
        }
        catch (Exception ex)
        {
            _journal?.LogWarning(ex, "HAVRE : sortie du havre en erreur");
        }
        finally
        {
            lock (_verrou)
            {
                _entree = null;
            }

            Change?.Invoke();
        }
    }

    /// <summary>
    /// Suit <c>expedition.json</c> du coeur : ne journalise et ne signale (panneau, site) que les CHANGEMENTS (seq, etat, etage). Aucun lancement, aucun depot : le heros n'est
    /// depose qu'une fois, a la sortie du havre (<see cref="FinirAsync"/>).
    /// </summary>
    private void SuivreLExpedition(Entree entree, string? json)
    {
        var lue = ExpeditionSurPlacePur.Lire(json);
        if (lue is null || lue == entree.Expedition)
        {
            return;
        }

        var avant = entree.Expedition;
        lock (_verrou)
        {
            entree.Expedition = lue;
        }

        if (avant is null || avant.Seq != lue.Seq || avant.Etat != lue.Etat)
        {
            _journal?.LogInformation("HAVRE : expedition {Seq} sur place, {Etat} (porte {Porte}, etage {Etage}, le plus profond {Profond}) pour {Heros}", lue.Seq, lue.Etat, lue.Porte, lue.Etage, lue.LePlusProfond, entree.Hero.Nom);
        }

        Change?.Invoke();
    }

    /// <summary>La duree maximale de la sortie (depot, deverrouillage) une fois la fin constatee.</summary>
    internal TimeSpan DelaiMaxDeLaSortie { get; init; } = TimeSpan.FromSeconds(120);

    private static string NomDeLaCause(CauseDeFinDuHavre c) => c switch
    {
        CauseDeFinDuHavre.Sortie => "la sortie du lanceur",
        CauseDeFinDuHavre.ProcessusTermine => "HasExited du processus",
        CauseDeFinDuHavre.StatutExited => "status.json (exited) et plus aucun RetroArch",
        CauseDeFinDuHavre.PositionFigee => "position figee et plus aucun RetroArch depuis 60 s",
        _ => "?",
    };

    /// <summary>Releve a chaque tour : la sortie du lanceur, HasExited, status.json du coeur, puis le filet (me.json fige, plus de RetroArch).</summary>
    private CauseDeFinDuHavre ConstaterLaFin(Entree entree, Task fin, DateTime maintenant)
    {
        var c = entree.Chemins;
        var sortie = fin.IsCompleted;
        bool termine;
        try
        {
            termine = entree.Session!.ProcessusTermine;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            termine = false;
        }

        if (sortie || termine)
        {
            return HavreFinPure.Constater(sortie, termine, false, null, null);
        }

        bool tourne;
        try
        {
            tourne = _retroArchTourne();
        }
        catch (Exception)
        {
            tourne = true;
        }

        entree.SansRetroArchDepuis = tourne ? null : entree.SansRetroArchDepuis ?? maintenant;
        var moi = Lire(c.Moi);
        if (!string.Equals(moi, entree.PositionVue, StringComparison.Ordinal))
        {
            entree.PositionVue = moi;
            entree.FigeeDepuis = maintenant;
        }

        var sans = entree.SansRetroArchDepuis is { } depuis ? maintenant - depuis : (TimeSpan?) null;
        var statut = sans is not null && HavreFinPure.StatutExited(Lire(Path.Combine(c.Echange, "status.json")), Ms(entree.Debut));
        return HavreFinPure.Constater(false, false, statut, sans, moi is null ? null : maintenant - entree.FigeeDepuis);
    }

    /// <summary>Une ecriture de la boucle : un fichier que le coeur est en train de lire (partage refuse) se reessaie au tour suivant, jamais la fin du havre.</summary>
    private void Ecrire(string chemin, string texte)
    {
        try
        {
            HavrePur.EcrireAtomique(chemin, texte);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogDebug(ex, "HAVRE : {Fichier} non ecrit ce tour-ci", Path.GetFileName(chemin));
        }
    }

    private static long Ms(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private byte[]? LireLesOctets(string chemin)
    {
        try
        {
            return File.Exists(chemin) ? File.ReadAllBytes(chemin) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HAVRE : {Fichier} illisible", Path.GetFileName(chemin));
            return null;
        }
    }

    private static string? Lire(string chemin)
    {
        try
        {
            return File.Exists(chemin) ? File.ReadAllText(chemin) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A la sortie : le dernier <c>hero.out</c> (s'il a change) est depose, puis le verrou est rendu. Les pannes se rangent, rien ne se perd.</summary>
    private async Task FinirAsync(Entree entree)
    {
        var c = entree.Chemins;
        if (Etat is not null)
        {
            // Une derniere lecture des faits du havre, le site attendu (le coeur a pu ecrire juste avant de sortir).
            try
            {
                using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                entree.EtatTraite = await Etat.NoterLaSortieDuHavreAsync(entree.Poignee, entree.Hero.Id, entree.Univers, Lire(c.SortieEtat), entree.EtatTraite, entree.SeanceId, limite.Token, attendreLeSite: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
            {
                _journal?.LogDebug(ex, "HAVRE : etat de la sortie non depose au site");
            }
        }

        var octets = LireLesOctets(c.HeroOut);

        var meta = HavrePur.LireHeroJson(Lire(c.HeroMeta));
        // Le « avant » du recapitulatif d'expedition : le heros tel que la sortie du havre le laisse (hero.json est efface plus bas).
        DerniereSortie = RecapDExpeditionPur.DepuisLaSortie(entree.Univers, entree.Hero.Id, entree.Hero.Nom, entree.Hero.Classe, entree.Hero.Niveau, Lire(c.HeroMeta), _maintenant());
        var empreinte = octets is { Length: > 0 } ? HavrePur.Hex(octets) : null;
        // Le couple hero.json + hero.out ne vaut que si l'empreinte annoncee est celle du fichier (sinon le coeur l'ecrivait encore) : sans cela, rien ne se depose.
        var coherent = meta is null || empreinte is null || string.Equals(meta.Sha256, empreinte, StringComparison.OrdinalIgnoreCase);
        // Expedition sur place : le coeur ecrit hero.out au plus toutes les 10 s et le jeu vient de se fermer ; le dernier export (reason exit) arrive en quelques secondes.
        for (var essai = 0; !coherent && entree.SurPlace && essai < 10; essai++)
        {
            await _attendre(TimeSpan.FromMilliseconds(500), CancellationToken.None).ConfigureAwait(false);
            octets = LireLesOctets(c.HeroOut);
            meta = HavrePur.LireHeroJson(Lire(c.HeroMeta));
            empreinte = octets is { Length: > 0 } ? HavrePur.Hex(octets) : null;
            coherent = meta is null || empreinte is null || string.Equals(meta.Sha256, empreinte, StringComparison.OrdinalIgnoreCase);
        }

        if (!coherent)
        {
            _journal?.LogWarning("HAVRE : hero.out et hero.json ne concordent pas, aucun depot pour {Heros}", entree.Hero.Nom);
            if (entree.SurPlace && octets is { Length: > 0 } && !string.Equals(empreinte, entree.EmpreinteDEntree, StringComparison.OrdinalIgnoreCase))
            {
                // Rien ne se perd : la copie est rangee dans perdus (le depot attendrait un export complet).
                Ranger(c.Perdus, entree.Hero.Id, octets, null);
            }
        }

        var change = coherent && empreinte is not null && !string.Equals(empreinte, entree.EmpreinteDEntree, StringComparison.OrdinalIgnoreCase);
        var niveau = meta?.Niveau ?? entree.Hero.Niveau;
        if (change && entree.SurPlace && !ExpeditionSurPlacePur.DepotAdmis(entree.Hero.Niveau, meta?.Niveau))
        {
            // Jamais un depot d'un niveau inferieur a celui de l'entree.
            _journal?.LogWarning("HAVRE : hero.out de niveau {Niveau} < {Entree} a l'entree, range sans depot pour {Heros}", meta?.Niveau, entree.Hero.Niveau, entree.Hero.Nom);
            Ranger(c.Perdus, entree.Hero.Id, octets!, null);
            change = false;
        }

        var verrou = entree.Verrou;
        if (verrou is null)
        {
            return;
        }

        if (change && octets is not null)
        {
            if (entree.VerrouPerdu)
            {
                Ranger(c.Perdus, entree.Hero.Id, octets, null);
                _journal?.LogWarning("HAVRE : verrou perdu, le heros {Heros} de la sortie est range sans depot", entree.Hero.Nom);
                return;
            }

            var depot = await _site.DeposerAsync(verrou.HeroId, verrou.Jeton, verrou.Generation, octets, niveau, entree.SeanceId, CancellationToken.None).ConfigureAwait(false);
            if (depot.Ok)
            {
                _journal?.LogInformation("HAVRE : heros {Heros} depose (version {Seq})", entree.Hero.Nom, depot.Valeur);
            }
            else if (depot.Raison == "offline")
            {
                Ranger(c.EnAttente, entree.Hero.Id, octets, new JsonObject { ["hero_id"] = verrou.HeroId, ["token"] = verrou.Jeton, ["generation"] = verrou.Generation, ["level"] = niveau, ["session"] = entree.SeanceId });
                _journal?.LogWarning("HAVRE : site injoignable, le depot de {Heros} attend", entree.Hero.Nom);
                return;
            }
            else
            {
                Ranger(c.Perdus, entree.Hero.Id, octets, null);
                _journal?.LogWarning("HAVRE : depot de {Heros} refuse ({Raison}), le heros est range", entree.Hero.Nom, depot.Raison);
            }
        }

        if (!entree.VerrouPerdu)
        {
            await _site.DeverrouillerAsync(verrou.HeroId, verrou.Jeton, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var f in new[] { c.HeroIn, c.HeroOut, c.HeroMeta, c.Moi, c.Fantomes, c.Portail, c.Interaction, c.SortieEtat, c.Recap })
        {
            try
            {
                File.Delete(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Rattrapage (10/12) : un <c>hero.out</c> reste dans le dossier d'echange (seance non finie : API arretee, sortie trop longue) et different de
    /// <c>hero.in</c> est RANGE dans <c>perdus</c> (copie, jamais efface sans copie). Le verrou et le jeton d'alors sont perdus : pas de depot automatique,
    /// le fichier se rejoue a la main. Rend vrai si une copie a ete rangee.
    /// </summary>
    internal bool RangerLeRestant(HavreChemins c)
    {
        try
        {
            if (!File.Exists(c.HeroOut))
            {
                return false;
            }

            var octets = File.ReadAllBytes(c.HeroOut);
            if (octets.Length == 0)
            {
                return false;
            }

            var empreinte = HavrePur.Hex(octets);
            if (File.Exists(c.HeroIn) && string.Equals(HavrePur.Hex(File.ReadAllBytes(c.HeroIn)), empreinte, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var meta = HavrePur.LireHeroJson(Lire(c.HeroMeta));
            var coherent = meta is null || string.Equals(meta.Sha256, empreinte, StringComparison.OrdinalIgnoreCase);
            Ranger(c.Perdus, "restant", octets, null);
            _journal?.LogWarning("HAVRE : hero.out d'une seance non deposee range dans {Dossier} (empreinte {Empreinte}, {Etat})", c.Perdus, empreinte[..12], coherent ? "coherent" : "hero.json different");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HAVRE : hero.out restant non range");
            return false;
        }
    }

    /// <summary>Au demarrage de l'API : le rattrapage de <see cref="RangerLeRestant"/> pour chaque havre du disque, hors havre en cours.</summary>
    public int RattraperLesSeancesPerdues()
    {
        var dossier = Path.Combine(_racine, "state", "nelfeplay", "haven");
        if (!Directory.Exists(dossier))
        {
            return 0;
        }

        var rangees = 0;
        foreach (var univers in Directory.EnumerateDirectories(dossier))
        {
            lock (_verrou)
            {
                if (_entree is not null)
                {
                    return rangees;
                }
            }

            var chemins = HavreChemins.Pour(_racine, Path.GetFileName(univers));
            if (RangerLeRestant(chemins))
            {
                // Rangee : le fichier restant n'est plus a rattraper (un hero.out efface laisse hero.json orphelin : on l'enleve aussi).
                try
                {
                    File.Delete(chemins.HeroOut);
                    File.Delete(chemins.HeroMeta);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                rangees++;
            }
        }

        return rangees;
    }

    /// <summary>Le heros tel que le dernier havre l'a laisse (niveau, experience, or) : le « avant » du recapitulatif de l'expedition qui suit.</summary>
    public SortieDuHavre? DerniereSortie { get; private set; }

    /// <summary>Le rattrapage des expeditions dont le heros n'a pas ete depose (<see cref="HerosDeSeance.RattraperAsync"/>), branche par Program ; avant chaque entree et au demarrage.</summary>
    public Func<CancellationToken, Task>? RattrapageDesExpeditions { get; set; }

    internal async Task RattraperLesExpeditionsAsync(CancellationToken ct)
    {
        if (RattrapageDesExpeditions is not { } rattrapage)
        {
            return;
        }

        try
        {
            await rattrapage(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            _journal?.LogWarning(ex, "HAVRE : rattrapage des expeditions interrompu");
        }
    }

    private void Ranger(string dossier, string heroId, byte[] octets, JsonObject? meta)
    {
        try
        {
            var nom = heroId + "-" + _maintenant().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            Directory.CreateDirectory(dossier);
            HavrePur.EcrireAtomique(Path.Combine(dossier, nom + ".hero"), octets);
            if (meta is not null)
            {
                HavrePur.EcrireAtomique(Path.Combine(dossier, nom + ".json"), meta.ToJsonString());
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "HAVRE : heros non range");
        }
    }

    /// <summary>Les depots qui attendaient un site joignable (a l'entree suivante) : deposes, ou ranges dans <c>perdus</c> si le site refuse.</summary>
    internal async Task RetenterLesDepotsAsync(CancellationToken ct)
    {
        var dossier = Path.Combine(_racine, "state", "nelfeplay", "haven");
        if (!Directory.Exists(dossier))
        {
            return;
        }

        foreach (var meta in Directory.EnumerateFiles(dossier, "*.json", SearchOption.AllDirectories).Where(f => f.Contains(Path.DirectorySeparatorChar + "en_attente" + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToList())
        {
            try
            {
                var octets = File.ReadAllBytes(Path.ChangeExtension(meta, ".hero"));
                if (JsonNode.Parse(File.ReadAllText(meta)) is not JsonObject o)
                {
                    continue;
                }

                var depot = await _site.DeposerAsync(o["hero_id"]!.GetValue<string>(), o["token"]!.GetValue<string>(), o["generation"]!.GetValue<long>(), octets,
                    o["level"]!.GetValue<int>(), o["session"]?.GetValue<string>(), ct).ConfigureAwait(false);
                if (depot.Raison == "offline")
                {
                    return;
                }

                if (!depot.Ok)
                {
                    var perdus = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(meta))!, "perdus");
                    Directory.CreateDirectory(perdus);
                    File.Move(Path.ChangeExtension(meta, ".hero"), Path.Combine(perdus, Path.GetFileName(Path.ChangeExtension(meta, ".hero"))), overwrite: true);
                }
                else
                {
                    File.Delete(Path.ChangeExtension(meta, ".hero"));
                }

                File.Delete(meta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException or NullReferenceException or FormatException)
            {
                _journal?.LogWarning(ex, "HAVRE : depot en attente illisible ({Fichier})", Path.GetFileName(meta));
            }
        }
    }
}

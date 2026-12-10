using System.Collections.Concurrent;
using System.Globalization;
using RetroBat.Api.Multiplayer;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Adventure;

/// <summary>
/// CE QUE <see cref="MultiplayerLaunchService"/> DEMANDE A ADVENTURE (une gameroom d'aventure se lance comme toutes les
/// gamerooms : meme hote, meme depart, meme netplay). Chaque point d'entree ne fait rien pour une gameroom qui n'est pas une
/// aventure, et ne fait jamais echouer une partie qui a deja commence.
/// </summary>
public interface IAdventureHote
{
    /// <summary>La gameroom est-elle celle d'une aventure ?</summary>
    bool EstUneAventure(MultiplayerRoom room);

    /// <summary>
    /// AVANT le lancement : l'aventure, sa derniere version, la decision de reprise, l'etat ou la sauvegarde de la cartouche
    /// prets sur le disque. Faux : la reprise ne peut pas se faire (objet introuvable, empreinte differente) et la gameroom est quittee.
    /// </summary>
    Task<bool> PreparerAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct);

    /// <summary>L'etat a charger AVANT que les invites se connectent (le depart pret d'une reprise a l'etat), ou null.</summary>
    MultiplayerStart? DepartDe(MultiplayerRoom room);

    /// <summary>Les reglages de RetroArch propres a l'aventure (dossier de sauvegardes de l'aventure), rendus a la fin de la partie.</summary>
    IReadOnlyDictionary<string, string> ReglagesDeLaPlace(MultiplayerRoom room);

    /// <summary>
    /// Les reglages de RetroArch de l'INVITE : ses sauvegardes vont aussi dans le dossier de l'aventure (la sauvegarde personnelle du
    /// joueur n'est jamais ecrasee), sans autosave d'intervalle. L'etat qu'il joue lui vient de l'hote par le netplay.
    /// </summary>
    IReadOnlyDictionary<string, string> ReglagesDeLInvite(MultiplayerRoom room);

    /// <summary>
    /// Les reglages que le LANCEUR ne laisse pas passer par retroarch.cfg (il les reecrit) : des paires <c>retroarch.&lt;cle&gt;</c> pour sa ligne de
    /// commande (<see cref="MultiplayerLaunchPlan.ReglagesRetroArch"/>). Hote : sauvegardes, etats, indexation des etats. Invite : ses sauvegardes.
    /// </summary>
    IReadOnlyDictionary<string, string> ReglagesDuLanceur(MultiplayerRoom room, bool hote);

    /// <summary>
    /// Le jeu tel que cette place le lance : l'invite ne garde jamais l'<c>autosave</c> du catalogue (il chargerait a son depart un etat
    /// de sortie qui n'est pas celui de la partie) ; l'hote le garde, pour la fin de seance quand le joueur ferme lui-meme.
    /// </summary>
    MultiplayerGame JeuPourLaPlace(MultiplayerRoom room, MultiplayerGame jeu, bool hote);

    /// <summary>L'emulateur est la : le suivi demarre (toutes les 5 minutes, et quand le jeu ecrit sa sauvegarde).</summary>
    void Demarree(MultiplayerRoom room, MultiplayerInstalledGame jeu);

    /// <summary>La borne va fermer le jeu : la version de fin de seance (SAVE_STATE avant de fermer).</summary>
    Task AvantDeFermerAsync(MultiplayerRoom room);

    /// <summary>Le jeu est ferme : la version de sortie si RetroArch en a ecrit une, l'envoi, la fin de la seance au site.</summary>
    Task TermineeAsync(MultiplayerRoom room);

    // ── v2.1 (03/12, lot C) : l'INVITE garde lui aussi sa sauvegarde locale (stockage 2). Corps par defaut : rien (aventure en stockage 1, ou
    //    simulateur d'avant) : le comportement de la 1.9.237 est inchange. ──────────────────────────────────────────────────────────────

    /// <summary>AVANT le lancement de l'invite : son inventaire, ce qui l'attend au relais, le suivi de sa copie locale (et le fichier de groupe de Diablo).</summary>
    Task PreparerInviteAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct) => Task.CompletedTask;

    /// <summary>L'emulateur de l'invite est la : sa sauvegarde locale demarre (toutes les 5 minutes, et quand le jeu ecrit sa sauvegarde).</summary>
    void DemarreeInvite(MultiplayerRoom room, MultiplayerInstalledGame jeu)
    {
    }

    /// <summary>L'hote est parti, le jeu de l'invite va se fermer : sa derniere copie locale se prend avant.</summary>
    Task AvantDeFermerInviteAsync(MultiplayerRoom room) => Task.CompletedTask;

    /// <summary>Le jeu de l'invite est ferme : inventaire, relais, rotation.</summary>
    Task TermineeInviteAsync(MultiplayerRoom room) => Task.CompletedTask;

    /// <summary>
    /// LES HEROS PERSONNELS (jeu a heros, Diablo ; hote ET invite, AVANT le lancement) : les heros du joueur poses pour le coeur, et les lignes a ajouter a
    /// <c>player.ini</c> (<c>hero_class=</c>, <c>start_level=</c>). Vide : rien a ajouter (jeu sans heros, site muet, simulateur).
    /// </summary>
    Task<string> PreparerLesHerosAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct) => Task.FromResult(string.Empty);
}

/// <summary>
/// LA SEANCE D'AVENTURE, chez l'hote (CDC v1.0 §2) : reprise, sauvegardes, envoi, fin. Ne redeveloppe rien de MULTIPLAYER : le
/// depart est un <see cref="MultiplayerStart"/> que <see cref="MultiplayerDepartPret"/> pose avant les invites, comme un depart
/// pret, avec un etat qui est celui de l'aventure.
/// </summary>
public sealed partial class AdventureSeanceService : BackgroundService, IAdventureHote
{
    /// <summary>Le pas du suivi : le jeu a-t-il ecrit sa sauvegarde ? la periode de 5 minutes est-elle echue ?</summary>
    internal static readonly TimeSpan PasDuSuivi = TimeSpan.FromSeconds(10);

    /// <summary>Un chargement (le jeu demarre, l'etat se pose, les invites arrivent) : pas de sauvegarde reguliere pendant ce temps.</summary>
    internal static readonly TimeSpan DelaiDeChargement = TimeSpan.FromSeconds(120);

    /// <summary>Le jeu a ecrit sa sauvegarde : on laisse le temps d'ecrire entierement avant de prendre l'etat.</summary>
    private static readonly TimeSpan SilenceApresUneEcriture = TimeSpan.FromSeconds(2);

    private readonly AdventureCatalogueStore? _catalogue;
    private readonly IAdventureSite _site;
    private readonly AdventureStockage _stockage;
    private readonly AdventureFileDEnvoi _file;
    private readonly Func<ICommandesRetroArch> _commandes;
    private readonly Func<string?, string?> _empreinteDuCoeur;
    private readonly Func<DateTime> _maintenant;
    private readonly Func<string?> _langueDeLaBorne;
    private readonly ILogger<AdventureSeanceService>? _journal;

    /// <summary>LE HEROS NAIT D'UNE AVENTURE (05/12) : a la fin de la seance d'un jeu a heros, naissance ou version de plus du heros joue. Pose par Program.cs ; absent : rien.</summary>
    public Havre.HerosDeSeance? Heros { get; set; }

    /// <summary>L'ETAT DU HAVRE GARDE PAR JOUEUR (lot 10a) : ses cles dans <c>player.ini</c> au depart, la progression du coeur creditee a la fin. Pose par Program.cs ; absent : rien.</summary>
    public Havre.HavreEtatService? Etat { get; set; }

    private readonly ConcurrentDictionary<string, Seance> _seances = new(StringComparer.Ordinal);

    internal sealed class Seance
    {
        public required AdventureInfo Aventure { get; init; }
        public required AdventureSauveur Sauveur { get; init; }
        public required DecisionDeReprise Decision { get; init; }
        public MultiplayerStart? Depart { get; init; }

        /// <summary>
        /// La sauvegarde de groupe portee par le coeur (Diablo) : non null, la seance ne passe ni par les etats de RetroArch ni par la
        /// sauvegarde d'une cartouche. Le suivi et la fin de seance lisent et demandent ce fichier.
        /// </summary>
        public AdventureSuiviDuGroupe? Groupe { get; init; }

        /// <summary>La langue du depart choisi (« fr »), ou null : depart a froid ou version sans langue nommee.</summary>
        public string? Langue { get; init; }
        public required string DossierDesSauvegardes { get; init; }
        public required string NomDeLaRom { get; init; }

        /// <summary>v2.1 : le plan du site applique par cette seance (null : stockage 1, ou site d'avant).</summary>
        public AdventurePlan? Plan { get; init; }

        /// <summary>Stockage 2 : les fichiers restent chez les bornes, le depot ne porte que la version.</summary>
        public bool Local { get; init; }

        /// <summary>Cette borne est une INVITEE : elle garde sa copie locale (etat propre + .srm de .netplay), ne depose jamais au registre.</summary>
        public bool Invite { get; init; }

        public DateTime Ouverte { get; init; }
        public CancellationTokenSource? Suivi { get; set; }
        public bool Fermee { get; set; }
    }

    public AdventureSeanceService(IAdventureSite site, AdventureStockage stockage, AdventureFileDEnvoi file,
        Func<ICommandesRetroArch>? commandes = null, Func<string?, string?>? empreinteDuCoeur = null, Func<DateTime>? maintenant = null,
        ILogger<AdventureSeanceService>? journal = null, AdventureCatalogueStore? catalogue = null, Func<string?>? langueDeLaBorne = null)
    {
        _langueDeLaBorne = langueDeLaBorne ?? (() => null);
        _catalogue = catalogue;
        _site = site;
        _stockage = stockage;
        _file = file;
        _commandes = commandes ?? (() => new CommandesRetroArchUdp());
        _empreinteDuCoeur = empreinteDuCoeur ?? (coeur => RetroBat.Api.Speedrun.EtatsParCoeur.EmpreinteDuCoeurInstalle(coeur));
        _maintenant = maintenant ?? (() => DateTime.UtcNow);
        _journal = journal;
    }

    public bool EstUneAventure(MultiplayerRoom room) => room.AdventureId is not null;

    internal Seance? De(string room) => _seances.TryGetValue(room, out var seance) ? seance : null;

    // ── l'envoi : toujours, hors partie comme en partie ────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_file.EnAttente.Count > 0)
                {
                    var parties = await _file.EnvoyerAsync(_site, _maintenant(), stoppingToken).ConfigureAwait(false);
                    if (parties > 0)
                    {
                        _journal?.LogInformation("ADVENTURE : {Versions} version(s) envoyee(s) au site", parties);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // L'envoi ne fait jamais tomber l'API ni la partie ; la file garde tout.
                _journal?.LogWarning(ex, "ADVENTURE : tour d'envoi en erreur");
            }
        }
    }

    // ── avant le lancement ─────────────────────────────────────────────────────────────────────────

    public async Task<bool> PreparerAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct)
    {
        if (!EstUneAventure(room))
        {
            return true;
        }

        var id = room.AdventureId!;
        if (!AdventureStockage.NomSur(id))
        {
            _journal?.LogWarning("ADVENTURE : identifiant d'aventure refuse pour {Room}", room.Room);
            return false;
        }

        // Un jeu a havre (Diablo) peut partir a UN joueur : l'expedition solo du havre (ExpeditionSoloPur).
        var joueurs = Havre.ExpeditionSoloPur.Joueurs(room.Launch?.Players ?? 0, UniversDesHeros(room) is not null);
        var aventure = await _site.DetailAsync(id, ct).ConfigureAwait(false);
        // STOCKAGE 2 (v2.1) : le site a calcule le plan quand la salle s'est completee ; l'API l'applique (branche, version retenue).
        var local = AdventurePreparation.EstEnStockage2(room.Adventure?.Storage);
        var plan = local && room.Adventure?.Plan is { Definitif: true } definitif ? definitif : null;
        AdventureVersion? version;
        if (plan is not null)
        {
            // La copie que cette borne prefere : exacte du registre, puis jumelle proche, sinon le relais (deja pris par la barriere) ou l'adoption.
            // UNE COPIE reprend le meme version_ref que l'originale (v2.2) : la version locale de l'originale est rangee aussi sous la copie (memes objets).
            _stockage.AdopterDeLaParente(id, AdventureDiabloBranches.ParenteDe(plan.Adventure), plan.Chosen?.Version);
            var copie = AdventureCopies.Choisir(plan.Chosen?.Version, _stockage.Versions(id), _stockage.ALesObjets, JumellesDuJeu(room.Game));
            if (copie.Genre == GenreDeCopie.Relais && Stockage is { } adoption && plan.Chosen is { } choisie)
            {
                await adoption.AdopterAsync(id, choisie.Version, ct).ConfigureAwait(false);
                copie = AdventureCopies.Choisir(plan.Chosen?.Version, _stockage.Versions(id), _stockage.ALesObjets, JumellesDuJeu(room.Game));
            }

            if (copie.Genre == GenreDeCopie.Relais)
            {
                _journal?.LogWarning("ADVENTURE : la version {Version} choisie par le site n'est pas arrivee chez l'hote de {Aventure}", plan.Chosen?.Version, id);
                return false;
            }

            version = copie.Version;
            _journal?.LogInformation("ADVENTURE : {Aventure}{Copie}, {Raison}", id, plan.EstUneCopie ? " (copie de " + plan.Adventure!.ParentId + ")" : string.Empty, copie.Raison);
        }
        else
        {
            // Hors ligne, l'aventure se reprend de la copie locale : rien n'est perdu, l'envoi rattrapera.
            var locale = _stockage.Derniere(id);
            var distante = (await _site.DerniereAsync(id, joueurs, ct).ConfigureAwait(false))?.Version ?? aventure?.Latest;
            version = distante is not null && (locale is null || distante.CreatedUtc >= locale.CreatedUtc) ? distante : locale ?? distante;
        }

        aventure ??= new AdventureInfo { Id = id, Game = room.Game, Content = room.Content, Seats = joueurs };

        var coeur = _empreinteDuCoeur(jeu.Core?.Core);
        // Le coeur de l'aventure est fige a sa creation : une version sans empreinte de coeur (le site ne la redonne pas) vaut pour lui.
        var decision = AdventureReprise.Decider(version is null ? null : version with { CoreSha256 = version.CoreSha256 ?? aventure.CoreSha256 }, joueurs, coeur);
        var nomDeLaRom = Path.GetFileNameWithoutExtension(jeu.Path);
        var dossier = _stockage.DossierDesSauvegardes(id);
        var specification = Specification(jeu);
        // UN JEU A SAUVEGARDE DE GROUPE PORTEE PAR LE COEUR (Diablo) : son propre chemin, le reste d'Adventure est inchange.
        if (specification.GroupSave is { } sauvegardeDeGroupe)
        {
            return await PreparerLeGroupeAsync(room, id, joueurs, aventure, version, coeur, nomDeLaRom, dossier, sauvegardeDeGroupe, plan, local, ct, jeu.Core?.Core).ConfigureAwait(false);
        }

        // La langue de l'aventure : celle que le site garde, sinon celle que cette borne a gardee a la premiere seance.
        var langueDeLAventure = aventure.Language ?? _stockage.Langue(id);
        string? langueDuDepart = null;
        var fichier = FichierDeLaCartouche(specification, nomDeLaRom);
        if (fichier is null)
        {
            _journal?.LogWarning("ADVENTURE : nom de sauvegarde refuse pour {Jeu}", jeu.Game.Id);
            return false;
        }

        Directory.CreateDirectory(dossier);
        var sansFichier = fichier.Length == 0;
        var cartouche = sansFichier ? string.Empty : Path.Combine(dossier, fichier);
        // L'etat de sortie d'une seance d'avant ne se charge jamais a ce depart (autosave du catalogue : RetroArch le rechargerait).
        EffacerLEtatDeSortie(id, nomDeLaRom);
        MultiplayerStart? depart = null;
        switch (decision.Mode)
        {
            case ModeDeReprise.Etat:
            {
                var etat = await ObjetAsync(id, version!.StateSha256, ct).ConfigureAwait(false);
                if (etat is null)
                {
                    _journal?.LogWarning("ADVENTURE : l'etat de la version {Version} n'a pas pu etre retrouve", version.Id);
                    return false;
                }

                depart = new MultiplayerStart
                {
                    State = Path.Combine(_stockage.DossierDesObjets, version.StateSha256!.ToLowerInvariant()),
                    Sha256 = version.StateSha256!,
                    Players = joueurs,
                };
                // L'etat porte la sauvegarde de chaque console : celle de la cartouche est posee aussi, pour la relecture du jeu.
                if (!sansFichier && await ObjetAsync(id, version.SaveSha256, ct).ConfigureAwait(false) is { } sauvegarde)
                {
                    File.WriteAllBytes(cartouche, sauvegarde);
                }

                break;
            }
            case ModeDeReprise.NeufAvecSauvegarde:
            {
                var sauvegarde = await ObjetAsync(id, version!.SaveSha256, ct).ConfigureAwait(false);
                if (sauvegarde is null)
                {
                    _journal?.LogWarning("ADVENTURE : la sauvegarde de la version {Version} n'a pas pu etre retrouvee", version.Id);
                    return false;
                }

                if (!sansFichier)
                {
                    File.WriteAllBytes(cartouche, sauvegarde);
                }

                (depart, langueDuDepart) = DepartDuCatalogue(jeu, joueurs, room, langueDeLAventure);
                // CHARGER UN ETAT RESTAURE SON SAVEDATA (prouve au banc le 26/11 : la sauvegarde posee est ecrasee) : la sauvegarde de
                // l'aventure est placee DANS le depart pret avant qu'on le charge. Impossible (autre cœur, format inconnu) : pas de depart
                // pret, un depart a froid, et le jeu relit le .srm pose.
                if (depart is not null && !sansFichier)
                {
                    depart = DepartAvecLaSauvegarde(depart, sauvegarde, id, specification);
                }

                break;
            }
            default:
                // Consoles vierges : aucune sauvegarde ne traine d'une seance d'avant.
                if (!sansFichier)
                {
                    SupprimerSiPresent(cartouche);
                }

                (depart, langueDuDepart) = DepartDuCatalogue(jeu, joueurs, room, langueDeLAventure);
                break;
        }

        // Une aventure garde la langue de sa creation : fixee a la premiere partie neuve, jamais remplacee.
        if (decision.Mode != ModeDeReprise.Etat && depart is not null)
        {
            _stockage.FixerLaLangue(id, langueDuDepart);
        }

        var sauveur = new AdventureSauveur(_commandes(), _stockage, _file,
            new AdventureSauvegarde(id, nomDeLaRom, fichier, joueurs, AdventureReprise.CoeurDuDepot(aventure.CoreSha256, coeur), version?.DurationS ?? 0, () => PlacesDe(room, plan), plan?.Chosen?.Seq ?? version?.Seq, room.Adventure?.Session,
                plan?.Chosen?.Version ?? version?.Id, local),
            _maintenant);
        sauveur.NoterLeDepart();
        _seances[room.Room] = new Seance
        {
            Aventure = aventure,
            Sauveur = sauveur,
            Decision = decision,
            Depart = depart,
            Plan = plan,
            Local = local,
            Langue = langueDuDepart ?? langueDeLAventure,
            DossierDesSauvegardes = dossier,
            NomDeLaRom = nomDeLaRom,
            Ouverte = _maintenant(),
        };
        _journal?.LogInformation("ADVENTURE : seance de {Aventure} sur {Room} : {Raison}", id, room.Room, decision.Raison);
        return true;
    }

    /// <summary>
    /// LA PREPARATION D'UNE AVENTURE A SAUVEGARDE DE GROUPE (Diablo, CONTRAT_COEUR_API.md §4.1) : le fichier de la derniere version est
    /// pose tel quel chez l'hote, SANS regle de reprise de l'API (le coeur decide : meme groupe = monde exact, sinon heros seuls) ; sans
    /// version, un fichier d'une aventure d'avant est retire. Pas d'etat RetroArch, pas de depart pret, pas de sauvegarde de cartouche.
    /// Faux : le fichier de la version n'a pas pu etre retrouve (la reprise ne repart pas d'une partie neuve en faisant croire qu'elle reprend).
    /// </summary>
    private async Task<bool> PreparerLeGroupeAsync(MultiplayerRoom room, string id, int joueurs, AdventureInfo aventure, AdventureVersion? version,
        string? coeur, string nomDeLaRom, string dossier, AdventureGroupSave spec, AdventurePlan? plan, bool local, CancellationToken ct, string? nomDuCoeur = null)
    {
        var chemins = AdventureGroupe.Chemins(dossier, spec);
        if (chemins is null)
        {
            _journal?.LogWarning("ADVENTURE : sauvegarde de groupe de {Aventure} refusee (chemins du catalogue)", id);
            return false;
        }

        Directory.CreateDirectory(dossier);
        byte[]? octets = null;
        if (version is not null && !string.IsNullOrEmpty(version.StateSha256))
        {
            octets = await ObjetAsync(id, version.StateSha256, ct).ConfigureAwait(false);
            if (octets is null || !AdventureGroupe.EstUnGroupe(octets))
            {
                _journal?.LogWarning("ADVENTURE : le fichier de groupe de la version {Version} n'a pas pu etre retrouve", version.Id);
                return false;
            }
        }

        var suivi = new AdventureSuiviDuGroupe(chemins, AdventureGroupe.AttenteDeLaFin(spec), null);
        suivi.EffacerLesTemoins();
        try
        {
            suivi.EmpreinteVue = suivi.Poser(octets);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : fichier de groupe de {Aventure} non pose", id);
            return false;
        }

        var decision = new DecisionDeReprise(ModeDeReprise.Groupe,
            octets is null ? "aucune version : partie neuve, le coeur cree le groupe" : $"version {version!.Seq} posee telle quelle : le coeur decide (monde exact ou heros seuls)");
        var sauveur = new AdventureSauveur(_commandes(), _stockage, _file,
            // Le coeur relit lui-meme son fichier de groupe : toutes ses versions (meme nom) deposent sous l'empreinte de l'aventure (sinon 409 core_mismatch).
            new AdventureSauvegarde(id, nomDeLaRom, string.Empty, joueurs,
                AdventureReprise.CoeurDuDepot(aventure.CoreSha256, coeur, AdventureReprise.FamilleParLeNom(spec.Kind, aventure.Core, nomDuCoeur)), version?.DurationS ?? 0, () => PlacesDe(room, plan), plan?.Chosen?.Seq ?? version?.Seq, room.Adventure?.Session,
                plan?.Chosen?.Version ?? version?.Id, local),
            _maintenant);
        // LE ROSTER (nelfeplay.6, v2.1 §V3.3) : chez l'hote, les places occupees (et le heros repris) et les places absentes ; le coeur y lit le nombre de joueurs.
        if (plan is not null)
        {
            EcrireLeRoster(chemins, id, plan, room);
        }

        _seances[room.Room] = new Seance
        {
            Aventure = aventure,
            Sauveur = sauveur,
            Decision = decision,
            Depart = null,
            Plan = plan,
            Local = local,
            Groupe = suivi,
            Langue = aventure.Language ?? _stockage.Langue(id),
            DossierDesSauvegardes = dossier,
            NomDeLaRom = nomDeLaRom,
            Ouverte = _maintenant(),
        };
        _journal?.LogInformation("ADVENTURE : seance de {Aventure} sur {Room} : {Raison}", id, room.Room, decision.Raison);
        return true;
    }

    private async Task<byte[]?> ObjetAsync(string aventure, string? empreinte, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(empreinte))
        {
            return null;
        }

        if (_stockage.LireObjet(empreinte) is { } local)
        {
            return local;
        }

        var telecharge = await _site.TelechargerObjetAsync(aventure, empreinte, ct).ConfigureAwait(false);
        // Un objet qui ne correspond pas a son empreinte n'est jamais garde : on ne charge pas ce qu'on n'a pas verifie.
        if (telecharge is null || !string.Equals(AdventureStockage.Empreinte(telecharge), empreinte, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        _stockage.PoserObjet(telecharge);
        return telecharge;
    }

    /// <summary>La part d'Adventure du jeu, pour CE contenu : sa version localisee peut surcharger la sauvegarde de la cartouche.</summary>
    private AdventureSpec Specification(MultiplayerInstalledGame jeu)
        => (_catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == jeu.Game.Id)?.Spec ?? SpecificationParDefaut).PourLeContenu(jeu.ContentKey);

    private static readonly AdventureSpec SpecificationParDefaut = new() { Cartridge = new AdventureCartridge() };

    /// <summary>Le nom du fichier de la cartouche : un nom seul, jamais un chemin (la valeur vient du Data Pack).</summary>
    internal static string? FichierDeLaCartouche(AdventureSpec spec, string nomDeLaRom)
    {
        var cartouche = spec.Cartridge ?? new AdventureCartridge();
        // Un jeu a mot de passe (Lost Vikings) n'a aucun fichier : la reprise se fait par l'etat, rien n'est pose ni relu.
        if (cartouche.SansFichier)
        {
            return string.Empty;
        }

        var modele = cartouche.File!.Replace("{rom}", nomDeLaRom, StringComparison.Ordinal);
        return modele.Length > 0 && modele == Path.GetFileName(modele) && !modele.Contains("..", StringComparison.Ordinal)
               && modele.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? modele
            : null;
    }

    /// <summary>
    /// LE DEPART PRET DU CATALOGUE pour ce nombre de joueurs ET ce contenu (la version localisee du jeu) : une partie neuve repart de
    /// l'etat « en jeu » fabrique au banc, pas de l'ecran titre. Son chemin est rendu absolu (dossier du catalogue Adventure) : la
    /// pose de MULTIPLAYER le lit tel quel et verifie son empreinte. Null : le jeu n'en a pas pour ce nombre, partie neuve a l'ecran titre.
    /// </summary>
    private (MultiplayerStart? Depart, string? Langue) DepartDuCatalogue(MultiplayerInstalledGame jeu, int joueurs, MultiplayerRoom room, string? langueDeLAventure)
    {
        if (!jeu.Game.EstNelfePlay)
        {
            return (null, null);
        }

        // LA LANGUE (1.9.223) : la version du contenu lance choisit son depart selon la langue des joueurs (CDC §0, langues melees).
        var version = (_catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == jeu.Game.Id)?.Spec ?? SpecificationParDefaut).VersionDuContenu(jeu.ContentKey);
        var choix = AdventureLangues.ChoisirLeDepart(version, jeu.Game, joueurs, jeu.ContentKey, jeu.EmpreinteDuCoeur(), JoueursDeLaSeance(room), langueDeLAventure);
        _journal?.LogInformation("ADVENTURE : depart de {Jeu} a {Joueurs} joueurs : {Raison}", jeu.Game.Id, joueurs, choix.Raison);
        if (choix.Depart is not { } depart || string.IsNullOrWhiteSpace(depart.State) || Path.IsPathRooted(depart.State))
        {
            return (null, null);
        }

        var dossier = _catalogue is null ? Path.Combine(RetroBatPaths.PluginRoot, "resources", "adventure") : Path.GetDirectoryName(_catalogue.Path)!;
        var chemin = Path.GetFullPath(Path.Combine(dossier, depart.State.Replace('/', Path.DirectorySeparatorChar)));
        return chemin.StartsWith(Path.GetFullPath(dossier), StringComparison.OrdinalIgnoreCase) ? (depart with { State = chemin }, choix.Langue) : (null, null);
    }

    /// <summary>
    /// Les joueurs de la seance et ce qu'ils lisent : le joueur de CETTE borne (<c>You</c>, l'hote qui prepare) par la langue d'ES et de l'API,
    /// les autres par ce que le site rend de leur entree (<c>language</c>) ; une langue inconnue ne bloque aucun choix.
    /// </summary>
    internal IReadOnlyList<AdventureJoueurLangue> JoueursDeLaSeance(MultiplayerRoom room)
        => room.Players.Where(j => j.Seat is not null || j.You || j.Host).Select(j => new AdventureJoueurLangue(
            j.Seat,
            j.You || (j.Host && !room.Players.Any(p => p.You)),
            j.You ? AdventureLangues.LanguesDe(_langueDeLaBorne(), j.Languages) : AdventureLangues.LanguesDe(j.Language, j.Languages))).ToList();

    /// <summary>
    /// Le depart pret dont le SAVEDATA de la console de la cartouche est celui de l'aventure : un fichier derive, range dans le dossier
    /// d'Adventure (<c>departs\</c>), son empreinte a lui. Seulement pour le .srm de mGBA Splitscreen (<c>gba_srm_slots</c>) ; null sinon.
    /// </summary>
    private MultiplayerStart? DepartAvecLaSauvegarde(MultiplayerStart depart, byte[] sauvegarde, string aventure, AdventureSpec spec)
    {
        if (spec.Cartridge?.EstUnSrmGba != true)
        {
            _journal?.LogInformation("ADVENTURE : sauvegarde de {Aventure} non placee dans le depart (format {Format}) : depart a froid", aventure, spec.Cartridge?.Kind ?? "inconnu");
            return null;
        }

        try
        {
            var retouche = AdventureEtat.PoserLaSauvegarde(File.ReadAllBytes(depart.State), sauvegarde, spec.Cartridge!.Console, tronquer: true);
            if (retouche is null)
            {
                _journal?.LogWarning("ADVENTURE : sauvegarde de {Aventure} non placee dans l'etat de depart : depart a froid", aventure);
                return null;
            }

            var sha = AdventureStockage.Empreinte(retouche);
            var dossier = Path.Combine(_stockage.Racine, "departs");
            Directory.CreateDirectory(dossier);
            var chemin = Path.Combine(dossier, sha + ".state");
            if (!File.Exists(chemin))
            {
                File.WriteAllBytes(chemin, retouche);
            }

            return depart with { State = chemin, Sha256 = sha };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : depart de {Aventure} non retouche : depart a froid", aventure);
            return null;
        }
    }

    /// <summary>Efface l'etat de sortie (<c>&lt;rom&gt;.state.auto</c>) d'une seance d'avant : dans le dossier des etats de RetroArch et ses sous-dossiers directs.</summary>
    private void EffacerLEtatDeSortie(string aventure, string nomDeLaRom)
    {
        try
        {
            // Le dossier des etats est celui de l'AVENTURE (reglage de la seance) : RetroArch y ecrit l'etat de sortie a la fermeture (prouve au
            // banc) et le RECHARGE tout seul au lancement suivant tant que l'autosave est allume : on l'efface avant chaque lancement.
            var dossier = _stockage.DossierDesEtats(aventure);
            Directory.CreateDirectory(dossier);
            foreach (var auto in Directory.EnumerateFiles(dossier, nomDeLaRom + ".state.auto*"))
            {
                File.Delete(auto);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : etat de sortie d'avant non efface");
        }
    }

    private static void SupprimerSiPresent(string chemin)
    {
        try
        {
            File.Delete(chemin);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // La partie neuve partira quand meme : le jeu relit ce qu'il trouve.
        }
    }

    /// <summary>
    /// Les places de la version. Avec un plan (v2.1) : celles de la BRANCHE (la place d'un joueur est stable d'une seance a l'autre, <c>takes_over</c> dit le
    /// heros repris), sinon l'ordre d'arrivee de la salle comme en 1.9.237.
    /// </summary>
    private static IReadOnlyList<AdventurePlace> PlacesDe(MultiplayerRoom room, AdventurePlan? plan = null)
        => plan?.Seats is { Count: > 0 } places
            ? places.Where(p => !string.IsNullOrEmpty(p.Handle)).OrderBy(p => p.Seat)
                .Select(p => new AdventurePlace { Seat = p.Seat, Handle = p.Handle, TakesOver = !string.IsNullOrEmpty(p.HeroOf) && p.HeroOf != p.Handle ? p.HeroOf : null }).ToList()
            : room.Players.Where(j => j.Seat is not null).GroupBy(j => j.Seat!.Value)
                .Select(g => new AdventurePlace { Seat = g.Key, Handle = g.First().Handle }).OrderBy(p => p.Seat).ToList();

    /// <summary>Le service du stockage local et partage (adoption, inventaire, relais) ; pose par le demarrage (Program.cs). Null : rien de v2.1.</summary>
    public AdventureStockageService? Stockage { get; set; }

    private bool JumellesDuJeu(string? jeu)
        => _catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == jeu)?.Spec.JumellesAdmises == true;

    private void EcrireLeRoster(AdventureGroupeChemins chemins, string aventure, AdventurePlan plan, MultiplayerRoom room)
    {
        try
        {
            Directory.CreateDirectory(chemins.Dossier);
            var json = AdventureDiabloBranches.Roster(aventure, plan, h => room.Players.FirstOrDefault(p => p.Handle == h)?.Pseudo);
            var chemin = Path.Combine(chemins.Dossier, "roster.json");
            File.WriteAllText(chemin + ".nelfeplay-tmp", json, new System.Text.UTF8Encoding(false));
            File.Move(chemin + ".nelfeplay-tmp", chemin, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sans roster le coeur retombe sur l'option « players » : la partie part quand meme.
            _journal?.LogWarning(ex, "ADVENTURE : roster.json de {Aventure} non ecrit", aventure);
        }
    }

    public MultiplayerStart? DepartDe(MultiplayerRoom room) => De(room.Room)?.Depart;

    /// <summary>
    /// Les reglages de RetroArch de la seance : les sauvegardes du jeu vont dans le dossier de l'aventure (jamais celles du joueur),
    /// sans tri par coeur ni par contenu (le chemin du fichier de la cartouche est alors connu), et RetroArch les ecrit
    /// regulierement (10 s) pour que le jeu qui sauve se voie.
    /// </summary>
    public IReadOnlyDictionary<string, string> ReglagesDeLaPlace(MultiplayerRoom room)
        => De(room.Room) is { } seance
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // Seul ce que le lanceur ne reecrit pas passe par retroarch.cfg ; les dossiers passent par sa ligne de commande (ReglagesDuLanceur).
                ["autosave_interval"] = "10",
            }
            : new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> ReglagesDeLInvite(MultiplayerRoom room) => new Dictionary<string, string>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> ReglagesDuLanceur(MultiplayerRoom room, bool hote)
    {
        if (room.AdventureId is not { } id || !AdventureStockage.NomSur(id))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var reglages = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["retroarch.savefile_directory"] = EnsureDir(_stockage.DossierDesSauvegardes(id)),
            ["retroarch.sort_savefiles_enable"] = "false",
            ["retroarch.sort_savefiles_by_content_enable"] = "false",
        };
        // Un groupe porte par le coeur (Diablo) n'a aucun etat RetroArch : SAVE_STATE et LOAD_STATE sont refuses par le coeur en multijoueur.
        var groupe = De(room.Room)?.Groupe is not null || _catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == room.Game)?.Spec.GroupSave is not null;
        // L'INVITE EN STOCKAGE 2 sauve lui aussi son etat dans le dossier d'etats de l'aventure (banc du lot H : « poser aussi chez l'invite
        // savestate_directory, savestate_auto_index=false, state_slot=0 ») ; l'etat de sortie reste reserve a l'hote.
        if (!hote && !groupe && AdventurePreparation.EstEnStockage2(room.Adventure?.Storage))
        {
            reglages["retroarch.savestate_directory"] = EnsureDir(_stockage.DossierDesEtats(id));
            reglages["retroarch.savestate_auto_index"] = "false";
            reglages["retroarch.state_slot"] = "0";
            reglages["retroarch.savestate_auto_save"] = "false";
            reglages["retroarch.savestate_auto_load"] = "false";
            reglages["retroarch.sort_savestates_enable"] = "false";
            reglages["retroarch.sort_savestates_by_content_enable"] = "false";
        }

        if (hote && De(room.Room)?.Groupe is null)
        {
            // SAVE_STATE ecrit <rom>.state dans le dossier des etats de l'AVENTURE : l'emplacement courant est le 0 et ne s'indexe pas (le lanceur
            // allume l'auto-index : RetroArch irait au plus haut emplacement existant).
            reglages["retroarch.savestate_directory"] = EnsureDir(_stockage.DossierDesEtats(id));
            reglages["retroarch.savestate_auto_index"] = "false";
            reglages["retroarch.state_slot"] = "0";
            // L'ETAT DE SORTIE (fin quand le joueur ferme lui-meme) : ecrit a la fermeture, JAMAIS recharge au lancement (« -autosave 1 » du
            // catalogue ne passait pas : le lanceur garde le premier -autosave, celui du temps partage, a 0).
            reglages["retroarch.savestate_auto_save"] = "true";
            reglages["retroarch.savestate_auto_load"] = "false";
            reglages["retroarch.sort_savestates_enable"] = "false";
            reglages["retroarch.sort_savestates_by_content_enable"] = "false";
        }

        return reglages;
    }

    private static string EnsureDir(string dossier)
    {
        Directory.CreateDirectory(dossier);
        return dossier;
    }

    public MultiplayerGame JeuPourLaPlace(MultiplayerRoom room, MultiplayerGame jeu, bool hote)
        => hote || jeu.LauncherOptions is not { } options || !options.ContainsKey("autosave")
            ? jeu
            : jeu with { LauncherOptions = options.Where(p => p.Key != "autosave").ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) };

    // ── pendant ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>L'indice de depart (<c>start_hint</c> du catalogue), dit a la borne qui lance (couture : Program.cs).</summary>
    public AdventureIndice? Indice { get; set; }

    public void Demarree(MultiplayerRoom room, MultiplayerInstalledGame jeu)
    {
        if (De(room.Room) is not { } seance)
        {
            return;
        }

        if (Specification(jeu).StartHint is { Length: > 0 } indice && Indice is { } dit)
        {
            var places = room.Launch?.Players is > 0 and var p ? p : room.Players.Count(j => j.Seat is not null);
            // Le jeu charge pendant quelques secondes : l'indice vient quand le joueur regarde l'ecran.
            _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false); dit.Dire(indice, places); });
        }

        seance.Suivi?.Cancel();
        seance.Suivi = new CancellationTokenSource();
        var jeton = seance.Suivi.Token;
        _ = seance.Groupe is not null ? Task.Run(() => SuivreLeGroupeAsync(seance, jeton), jeton) : Task.Run(() => SuivreAsync(seance, jeton), jeton);

        // ACTIVATION (27/11) : une aventure n'existe pour le joueur qu'une fois lancee avec les autres (deux joueurs au moins) ; le site la rend
        // alors active et lui donne son nom. Lancee seul, le brouillon reste un brouillon.
        var joueurs = room.Launch?.Players is > 0 and var n ? n : room.Players.Count(j => j.Seat is not null);
        // Une expedition solo du havre (un joueur, jeu a havre) devient une aventure active comme les autres : jamais un brouillon a archiver.
        if (AdventureRefus.DoitEtreActivee(joueurs, seance.Aventure.State, Havre.ExpeditionSoloPur.EstSolo(joueurs, UniversDesHeros(room) is not null)))
        {
            _ = Task.Run(() => ActiverAsync(seance.Aventure.Id, joueurs));
        }
    }

    /// <summary>Demande au site de rendre l'aventure active. Idempotent chez lui ; un refus ou un site muet est journalise et ne bloque jamais la partie.</summary>
    internal async Task<bool> ActiverAsync(string aventure, int joueurs)
    {
        try
        {
            var (ok, raison) = await _site.ActiverAsync(aventure, joueurs, CancellationToken.None).ConfigureAwait(false);
            if (!ok && raison == "not_member" && await AccepterLInvitationAsync(aventure).ConfigureAwait(false))
            {
                // L'hote est arrive dans la salle par l'invitation de gameroom, sans etre participant de l'aventure (28/11) : son invitation du
                // site, si elle existe, est acceptee, puis l'activation est redemandee une fois.
                (ok, raison) = await _site.ActiverAsync(aventure, joueurs, CancellationToken.None).ConfigureAwait(false);
            }

            if (ok)
            {
                _journal?.LogInformation("ADVENTURE : aventure {Aventure} activee ({Joueurs} joueurs)", aventure, joueurs);
            }
            else
            {
                _journal?.LogWarning("ADVENTURE : activation de {Aventure} refusee ({Raison}), la partie continue", aventure, raison ?? "-");
            }

            return ok;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : activation de {Aventure} impossible, la partie continue", aventure);
            return false;
        }
    }

    private async Task<bool> AccepterLInvitationAsync(string aventure)
    {
        var miennes = await _site.MesAventuresAsync(CancellationToken.None).ConfigureAwait(false);
        var invitation = miennes?.Invitations.FirstOrDefault(i => string.Equals(i.Adventure, aventure, StringComparison.Ordinal));
        return invitation is not null && await _site.AccepterAsync(invitation.Invitation, true, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task SuivreAsync(Seance seance, CancellationToken ct)
    {
        try
        {
            await Task.Delay(DelaiDeChargement, ct).ConfigureAwait(false);
            seance.Sauveur.NoterLeDepart();
            DateTime? ecritureVue = null;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PasDuSuivi, ct).ConfigureAwait(false);
                await UnTourAsync(seance, ecritureVue, ct, v => ecritureVue = v).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : suivi de {Aventure} interrompu", seance.Aventure.Id);
        }
    }

    /// <summary>
    /// LE SUIVI D'UN GROUPE PORTE PAR LE COEUR (Diablo) : toutes les 10 s, le fichier de groupe a-t-il change ? La cadence (au depart, toutes
    /// les 5 minutes, apres un changement de niveau) est tenue par le COEUR, qui sauve seul ; l'API depose ce qu'il ecrit. Pas de delai de
    /// chargement : le premier fichier d'une aventure neuve est une version.
    /// </summary>
    private async Task SuivreLeGroupeAsync(Seance seance, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(PasDuSuivi, ct).ConfigureAwait(false);
                if (UnTourDuGroupe(seance, AdventureGroupe.Raison(seance.Groupe?.Statut()?.Raison, finDeSeance: false)) is not null)
                {
                    ApresUneCopieDeLInvite(seance);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : suivi du groupe de {Aventure} interrompu", seance.Aventure.Id);
        }
    }

    /// <summary>
    /// Un pas du suivi d'un groupe : un fichier different de celui connu, vu DEUX FOIS de suite identique (l'API ne depose jamais un
    /// fichier en cours d'ecriture), devient une version. Rend la version deposee en file, ou null. <paramref name="immediat"/> : pas de
    /// seconde lecture (la fin de seance a deja attendu le coeur).
    /// </summary>
    internal AdventureVersion? UnTourDuGroupe(Seance seance, string raison, bool immediat = false)
    {
        if (seance.Groupe is not { } groupe)
        {
            return null;
        }

        var octets = groupe.Lire();
        if (octets is null || !AdventureGroupe.EstUnGroupe(octets))
        {
            return null;
        }

        var empreinte = AdventureGroupe.Empreinte(octets);
        if (!AdventureGroupe.ADeposer(groupe.EmpreinteVue, empreinte, octets.Length))
        {
            groupe.Candidate = null;
            return null;
        }

        if (!immediat && !string.Equals(groupe.Candidate, empreinte, StringComparison.OrdinalIgnoreCase))
        {
            groupe.Candidate = empreinte;
            return null;
        }

        // Un INVITE (Diablo) garde en copie locale le fichier que le coeur lui a envoye ; seul l'hote depose au registre.
        var version = seance.Invite ? seance.Sauveur.GarderUnGroupeRecu(octets, raison) : seance.Sauveur.GarderUnGroupe(raison, octets);
        groupe.EmpreinteVue = empreinte;
        groupe.Candidate = null;
        _journal?.LogInformation("ADVENTURE : sauvegarde de groupe {Version} de {Aventure} ({Taille} octets, {Raison})", version.Id, seance.Aventure.Id, octets.Length, raison);
        return version;
    }

    /// <summary>
    /// LA FIN DE SEANCE D'UN GROUPE (CONTRAT_COEUR_API.md §4.2) : <c>save.request</c>, puis attente bornee que le fichier change (ou que
    /// <c>status.json</c> dise « done ») ; la version part avec la raison <c>end</c>. Delai depasse : la derniere sauvegarde automatique
    /// (5 minutes au plus) fait foi, et c'est dit au journal. Vrai quand une version de fin est en file.
    /// </summary>
    internal async Task<bool> FinDuGroupeAsync(Seance seance, CancellationToken ct)
    {
        if (seance.Groupe is not { } groupe)
        {
            return false;
        }

        var avant = groupe.Lire() is { } o ? AdventureGroupe.Empreinte(o) : null;
        var generationAvant = groupe.Statut()?.Generation ?? 0;
        if (!groupe.DemanderLaSauvegarde())
        {
            _journal?.LogWarning("ADVENTURE : save.request de {Aventure} impossible a ecrire", seance.Aventure.Id);
            return UnTourDuGroupe(seance, AdventureRaisons.Fin, immediat: true) is not null;
        }

        var limite = _maintenant() + groupe.AttenteDeLaFin;
        string? maintenant = avant;
        while (_maintenant() < limite && !ct.IsCancellationRequested)
        {
            maintenant = groupe.Lire() is { } lu ? AdventureGroupe.Empreinte(lu) : null;
            if (AdventureGroupe.FinPrete(avant, maintenant, groupe.Statut(), generationAvant))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }

        if (AdventureGroupe.FinPrete(avant, maintenant, groupe.Statut(), generationAvant) is false)
        {
            _journal?.LogWarning("ADVENTURE : la sauvegarde de fin de {Aventure} n'est pas arrivee en {Secondes} s : la derniere sauvegarde automatique fait foi",
                seance.Aventure.Id, (int) groupe.AttenteDeLaFin.TotalSeconds);
        }

        // Une derniere lecture (le fichier remplace atomiquement) : ce qui est la est la fin de la seance.
        var deposee = UnTourDuGroupe(seance, AdventureRaisons.Fin, immediat: true) is not null;
        return deposee || (maintenant is not null && string.Equals(groupe.EmpreinteVue, maintenant, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Un pas du suivi : le jeu a-t-il sauve (une ecriture, puis un court silence) ? la periode reguliere est-elle echue ?</summary>
    internal async Task UnTourAsync(Seance seance, DateTime? ecritureVue, CancellationToken ct, Action<DateTime?> noter)
    {
        var maintenant = _maintenant();
        if (ecritureVue is null && seance.Sauveur.LeJeuASauve())
        {
            ecritureVue = maintenant;
            noter(ecritureVue);
        }

        if (ecritureVue is { } vue && maintenant - vue >= SilenceApresUneEcriture)
        {
            noter(null);
            if (await seance.Sauveur.SauverAsync(AdventureRaisons.SauvegardeDuJeu, ct).ConfigureAwait(false) is { } version)
            {
                _journal?.LogInformation("ADVENTURE : le jeu a sauve, version {Version} de {Aventure}", version.Id, seance.Aventure.Id);
                ApresUneCopieDeLInvite(seance);
            }

            return;
        }

        var tourne = await seance.Sauveur.LeJeuTourneAsync(ct).ConfigureAwait(false);
        var enChargement = maintenant - seance.Ouverte < DelaiDeChargement;
        if (AdventureCadence.RegulierEchu(maintenant, seance.Sauveur.DerniereSauvegarde, tourne, enChargement)
            && await seance.Sauveur.SauverAsync(AdventureRaisons.Reguliere, ct).ConfigureAwait(false) is { } reguliere)
        {
            _journal?.LogInformation("ADVENTURE : sauvegarde reguliere {Version} de {Aventure}", reguliere.Id, seance.Aventure.Id);
            ApresUneCopieDeLInvite(seance);
        }
    }

    /// <summary>
    /// Un INVITE vient de garder une copie locale : l'inventaire part (le site apprend ce que cette borne tient, et rattache la jumelle a la version de
    /// l'hote la plus proche) ; la rotation suit. Jamais bloquant. L'hote, lui, annonce sa copie apres le depot de la version (<see cref="AdventureStockageService"/>).
    /// </summary>
    private void ApresUneCopieDeLInvite(Seance seance)
    {
        if (seance.Invite && Stockage is { } stockage)
        {
            var id = seance.Aventure.Id;
            _ = Task.Run(() => stockage.EnvoyerLInventaireAsync(id, CancellationToken.None));
        }
    }

    // ── la fin ─────────────────────────────────────────────────────────────────────────────────────

    public async Task AvantDeFermerAsync(MultiplayerRoom room)
    {
        if (De(room.Room) is not { } seance || seance.Fermee)
        {
            return;
        }

        seance.Suivi?.Cancel();
        if (seance.Groupe is not null)
        {
            try
            {
                using var attente = new CancellationTokenSource(seance.Groupe.AttenteDeLaFin + TimeSpan.FromSeconds(10));
                seance.Fermee = await FinDuGroupeAsync(seance, attente.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                _journal?.LogWarning(ex, "ADVENTURE : fin de seance du groupe de {Aventure} : sauvegarde non prise", seance.Aventure.Id);
            }

            return;
        }

        try
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            if (await seance.Sauveur.SauverAsync(AdventureRaisons.Fin, limite.Token).ConfigureAwait(false) is { } version)
            {
                seance.Fermee = true;
                _journal?.LogInformation("ADVENTURE : version de fin de seance {Version} de {Aventure}", version.Id, seance.Aventure.Id);
            }
            else
            {
                _journal?.LogWarning("ADVENTURE : l'etat de fin de seance de {Aventure} n'a pas pu etre pris", seance.Aventure.Id);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : fin de seance de {Aventure} : etat non pris", seance.Aventure.Id);
        }
    }

    public async Task TermineeAsync(MultiplayerRoom room)
    {
        if (!_seances.TryRemove(room.Room, out var seance))
        {
            return;
        }

        await DeposerLeHerosAsync(room, seance).ConfigureAwait(false);

        seance.Suivi?.Cancel();
        if (seance.Groupe is not null)
        {
            // Le joueur a ferme RetroArch lui-meme : ce que le coeur a ecrit en dernier (5 minutes au plus de retard) devient la fin.
            if (!seance.Fermee && UnTourDuGroupe(seance, AdventureRaisons.Fin, immediat: true) is { } sortieDuGroupe)
            {
                _journal?.LogInformation("ADVENTURE : version de sortie {Version} de {Aventure}", sortieDuGroupe.Id, seance.Aventure.Id);
            }
        }
        else if (!seance.Fermee && seance.Sauveur.DepuisLEtatDeSortie(_stockage.DossierDesEtats(seance.Aventure.Id)) is { } sortie)
        {
            _journal?.LogInformation("ADVENTURE : version de sortie {Version} de {Aventure}", sortie.Id, seance.Aventure.Id);
        }

        try
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _file.EnvoyerAsync(_site, _maintenant(), limite.Token).ConfigureAwait(false);
            await _site.FermerSeanceAsync(seance.Aventure.Id, "end", seance.Sauveur.DureeTotale(), limite.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            // Hors ligne : la file garde tout, le site fermera la seance de lui-meme.
        }

        // v2.1 : ce qui attend cette borne au relais (une sauvegarde laissee par une autre borne) et son inventaire a jour.
        if (seance.Local && Stockage is { } stockage)
        {
            try
            {
                using var suite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await stockage.EnvoyerLInventaireAsync(seance.Aventure.Id, suite.Token).ConfigureAwait(false);
                await stockage.PrendreCeQuiAttendAsync(suite.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
            {
                _journal?.LogDebug(ex, "ADVENTURE : inventaire de fin de seance non envoye");
            }
        }
    }


    /// <summary>L'univers de heros du jeu de la salle (catalogue Adventure, <c>"heroes": {"universe"}</c>), ou null : jeu sans heros personnels.</summary>
    private string? UniversDesHeros(MultiplayerRoom room)
        => _catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == room.Game)?.Jeu.Heroes?.Universe is { Length: > 0 } univers ? univers : null;

    /// <summary>
    /// LES HEROS PERSONNELS AU DEPART (05/12, « etage et heros ») : chaque heros du joueur que personne d'autre ne tient est verrouille et pose pour le coeur ; un
    /// depart DEPUIS LE HAVRE impose le heros du havre (<c>hero_class=</c>) et, pour une partie neuve, l'etage du portail (<c>start_level=</c>). Jamais bloquant.
    /// </summary>
    public async Task<string> PreparerLesHerosAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct)
    {
        if (Heros is not { } heros || !EstUneAventure(room) || room.AdventureId is not { } id || !AdventureStockage.NomSur(id) || UniversDesHeros(room) is not { } univers)
        {
            return string.Empty;
        }

        var depart = heros.Departs.Prendre(room.Game, _maintenant());
        try
        {
            using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limite.CancelAfter(TimeSpan.FromSeconds(30));
            var lignes = await heros.PreparerAsync(room.Room, univers, _stockage.DossierDesSauvegardes(id), depart?.Classe, depart?.Niveau ?? 0, limite.Token, depart is not null).ConfigureAwait(false);
            return lignes + await LignesDEtatAsync(room, univers, id, limite.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : heros personnels non poses");
            return HerosDAventureLignes(depart) + (Etat?.LignesLocales(room.Players.FirstOrDefault(j => j.You)?.Handle, Heros?.HeroDEtatDe(room.Room), univers) ?? string.Empty);
        }
    }

    /// <summary>Les cles d'etat du joueur de cette borne pour <c>player.ini</c> ; la progression d'une seance d'avant est oubliee. Vide : pas d'etat.</summary>
    private async Task<string> LignesDEtatAsync(MultiplayerRoom room, string univers, string aventure, CancellationToken ct)
    {
        if (Etat is not { } etat)
        {
            return string.Empty;
        }

        Havre.HavreEtatService.EffacerLaProgression(Havre.HerosDeSeance.DossierDuCoeur(_stockage.DossierDesSauvegardes(aventure), univers));
        return await etat.LignesPourLancerAsync(room.Players.FirstOrDefault(j => j.You)?.Handle, Heros?.HeroDEtatDe(room.Room), univers, ct).ConfigureAwait(false);
    }

    private static string HerosDAventureLignes(Havre.DepartDuHavre? depart) => Havre.HerosDAventurePur.Lignes(null, depart?.Niveau ?? 0);

    /// <summary>Le heros joue devient celui du joueur (naissance) ou sa version suivante, pour un jeu qui porte un univers de heros. Jamais bloquant.</summary>
    internal Task DeposerLeHerosAsync(MultiplayerRoom room, Seance seance) => TerminerLesHerosAsync(room, seance.DossierDesSauvegardes, seance.Aventure.Id);

    /// <summary>L'expedition du havre vient de se terminer (RetroArch ferme) : le panneau pose le rideau « retour au havre » AVANT le depot du heros (qui prend quelques secondes).</summary>
    public event Action<MultiplayerRoom>? ExpeditionQuittee;

    /// <summary>Le heros de l'expedition du havre est depose (ou ne l'a pas pu) : le panneau ecrit le recapitulatif et relance le havre.</summary>
    public event Action<MultiplayerRoom, Havre.ExpeditionFinie>? ExpeditionDeposee;

    /// <summary>La fin des heros d'une seance, hote ou invite (avec ou sans copie locale de l'aventure). Jamais bloquant.</summary>
    internal async Task TerminerLesHerosAsync(MultiplayerRoom room, string dossierDesSauvegardes, string? aventure)
    {
        if (Heros is not { } heros || UniversDesHeros(room) is not { } univers)
        {
            return;
        }

        if (heros.DepartDuHavre(room.Room))
        {
            try
            {
                ExpeditionQuittee?.Invoke(room);
            }
            catch (Exception ex)
            {
                _journal?.LogWarning(ex, "ADVENTURE : rideau du retour au havre non pose");
            }
        }

        try
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var suite = await heros.FinDeSeanceAsync(room.Room, univers, dossierDesSauvegardes, room.Players.FirstOrDefault(j => j.You)?.Handle, aventure, limite.Token).ConfigureAwait(false);
            _journal?.LogInformation("ADVENTURE : heros de la seance de {Aventure} : {Suite}", aventure, suite);
            if (Etat is { } etat)
            {
                // Profondeur, Lazarus et Fleshdoom vus par le coeur pendant la seance : credites au joueur de cette borne (hote ou invite).
                await etat.NoterLaProgressionAsync(room.Players.FirstOrDefault(j => j.You)?.Handle, heros.HeroDEtatDe(room.Room), univers, Havre.HerosDeSeance.DossierDuCoeur(dossierDesSauvegardes, univers), aventure, limite.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : heros de la seance non depose");
        }

        // Meme si le depot a ete coupe : le panneau doit savoir que l'expedition est finie (rideau, recapitulatif, retour au havre).
        if (heros.DepartDuHavre(room.Room) || heros.ExpeditionDe(room.Room) is { DepuisLeHavre: true })
        {
            var fin = heros.ExpeditionDe(room.Room);
            if (fin is not null)
            {
                try
                {
                    ExpeditionDeposee?.Invoke(room, fin);
                }
                catch (Exception ex)
                {
                    _journal?.LogWarning(ex, "ADVENTURE : retour au havre non lance");
                }
            }
        }
    }

    // ── pour les routes locales ────────────────────────────────────────────────────────────────────

    public string? DernierEtatDe(string aventure) => AdventureStockage.NomSur(aventure) ? _stockage.Derniere(aventure)?.Id : null;
}

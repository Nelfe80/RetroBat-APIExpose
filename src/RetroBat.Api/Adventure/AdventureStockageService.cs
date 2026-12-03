using System.Collections.Concurrent;
using System.Text.Json;
using RetroBat.Api.Multiplayer;

namespace RetroBat.Api.Adventure;

/// <summary>
/// LE STOCKAGE LOCAL ET PARTAGE EN SERVICE (v2.1, 03/12, lot C) : ce que chaque borne fait pour que les aventures en stockage 2 se reprennent depuis les
/// copies des joueurs. Il ne decide RIEN de la branche, de la version ni de l'hote (le site calcule le plan) ; il applique :
/// <list type="bullet">
/// <item>l'INVENTAIRE des copies de cette borne au site (<c>POST {id}/copies</c>), a l'entree dans la salle, apres chaque depot ou prise de relais ;</item>
/// <item>le RELAIS : deposer ce que le site demande (<c>relay_requests</c>, <c>wishes</c>, <c>share</c>), prendre ce qui attend la borne (<c>relay</c>,
/// <c>relay/pending</c>), verifier l'empreinte du brut, ranger, dire <c>taken</c> ;</item>
/// <item>la BARRIERE de preparation : l'hote du plan repond <c>session/ready</c> quand la version choisie est en place chez lui ;</item>
/// <item>la ROTATION locale apres chaque inventaire (<see cref="AdventureRotation"/>).</item>
/// </list>
/// Un site d'avant (aucun champ <c>storage</c>) ne declenche rien : le comportement de la 1.9.237 est inchange.
/// </summary>
public sealed class AdventureStockageService : BackgroundService
{
    private readonly IAdventureSite _site;
    private readonly AdventureStockage _stockage;
    private readonly AdventureFileDEnvoi _file;
    private readonly AdventureCatalogueStore? _catalogue;
    private readonly Func<string?, string?> _empreinteDuCoeur;
    private readonly Func<DateTime> _maintenant;
    private readonly ILogger<AdventureStockageService>? _journal;

    /// <summary>Ce qui est deja fait pour une salle : inventaire, demandes servies, signature du dernier etat traite.</summary>
    private readonly ConcurrentDictionary<string, byte> _inventaires = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _servis = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _adoptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _signatures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _enCours = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _inventaire = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _pris = new(StringComparer.Ordinal);

    public AdventureStockageService(IAdventureSite site, AdventureStockage stockage, AdventureFileDEnvoi file, AdventureCatalogueStore? catalogue = null,
        Func<string?, string?>? empreinteDuCoeur = null, Func<DateTime>? maintenant = null, ILogger<AdventureStockageService>? journal = null)
    {
        _site = site;
        _stockage = stockage;
        _file = file;
        _catalogue = catalogue;
        _empreinteDuCoeur = empreinteDuCoeur ?? (coeur => RetroBat.Api.Speedrun.EtatsParCoeur.EmpreinteDuCoeurInstalle(coeur));
        _maintenant = maintenant ?? (() => DateTime.UtcNow);
        _journal = journal;
        // Apres chaque depot reussi d'une version locale : le partage de la version de fin par le relais, puis l'inventaire.
        _file.ApresLeDepot = ApresLeDepotAsync;
    }

    /// <summary>Au demarrage de l'API : ce qui attend cette borne au relais (une borne qui s'allume apres la fin d'une seance retrouve sa sauvegarde).</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(90), stoppingToken).ConfigureAwait(false);
            await PrendreCeQuiAttendAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : relais au demarrage en erreur");
        }
    }

    private bool JumellesAdmises(string? jeu)
        => _catalogue?.Entrees(out _).FirstOrDefault(e => e.Jeu.Id == jeu)?.Spec.JumellesAdmises == true;

    // ── la salle ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// L'etat de MULTIPLAYER a change : pour chaque salle d'aventure en stockage 2, applique ce que le site demande. Une salle n'est retraitee que si
    /// son plan, sa barriere, ses demandes ou son relais ont change (ou tant que la barriere attend : le relais peut arriver).
    /// </summary>
    public async Task SurLEtatAsync(MultiplayerEtat etat, CancellationToken ct = default)
    {
        foreach (var room in etat.Rooms.Where(r => r.AdventureId is not null && AdventurePreparation.EstEnStockage2(r.Adventure?.Storage)))
        {
            var signature = Signature(room);
            if (_signatures.TryGetValue(room.Room, out var vue) && vue == signature && room.Adventure?.Prep?.EnAttente != true)
            {
                continue;
            }

            if (!_enCours.TryAdd(room.Room, 0))
            {
                continue;
            }

            _signatures[room.Room] = signature;
            try
            {
                await TraiterLaSalleAsync(room, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                _journal?.LogWarning(ex, "ADVENTURE : preparation de la salle {Room} en erreur", room.Room);
            }
            finally
            {
                _enCours.TryRemove(room.Room, out _);
            }
        }
    }

    internal static string Signature(MultiplayerRoom room)
    {
        var a = room.Adventure;
        return string.Join("|", room.State, a?.Storage, a?.Plan?.Branch?.Id, a?.Plan?.Chosen?.Version, a?.Plan?.HostPick, a?.Plan?.Provisional, a?.Prep?.State,
            string.Join(",", a?.RelayRequests?.Select(r => r.Request ?? r.Version) ?? []), string.Join(",", a?.Relay?.Select(r => r.Sha256) ?? []));
    }

    private async Task TraiterLaSalleAsync(MultiplayerRoom room, CancellationToken ct)
    {
        var id = room.AdventureId!;
        if (!AdventureStockage.NomSur(id) || room.Adventure is not { } a)
        {
            return;
        }

        var moi = room.Players.FirstOrDefault(j => j.You)?.Handle;
        // 1. L'inventaire, une fois par seance : le site sait ce que cette borne tient avant de calculer le plan.
        var cle = id + "|" + (a.Session ?? room.Room);
        if (_inventaires.TryAdd(cle, 0))
        {
            await EnvoyerLInventaireAsync(id, ct).ConfigureAwait(false);
            await PrendreCeQuiAttendAsync(ct).ConfigureAwait(false);
        }

        // 2. Ce que le site demande de DEPOSER au relais (seulement a la borne qui detient).
        foreach (var demande in a.RelayRequests ?? [])
        {
            var identite = id + "|" + (demande.Request ?? demande.Version + "|" + demande.Purpose);
            if (!_servis.TryAdd(identite, 0))
            {
                continue;
            }

            if (!await ServirAsync(id, demande.Version, AdventurePreparation.ObjetsDeLaDemande(demande.Kinds, demande.Sha256), demande.Purpose ?? "resume", ct).ConfigureAwait(false))
            {
                // Pas servie (objet introuvable, relais refuse) : une nouvelle demande du site pourra la refaire.
                _servis.TryRemove(identite, out _);
            }
        }

        // 3. Ce qui ATTEND cette borne au relais (l'hote du plan y prend la version choisie).
        var echec = false;
        if (a.Relay is { Count: > 0 } attente)
        {
            echec = !await PrendreAsync(attente, a.Plan, ct).ConfigureAwait(false);
        }

        // 4. La barriere : l'hote du plan dit que la version choisie est en place chez lui.
        if (AdventurePreparation.EstLHoteDuPlan(a.Plan, moi) && a.Prep is { EnAttente: true })
        {
            await RepondreALaBarriereAsync(room, id, a.Plan!, a.Prep, moi, echec, ct).ConfigureAwait(false);
        }
    }

    private async Task RepondreALaBarriereAsync(MultiplayerRoom room, string id, AdventurePlan plan, AdventurePrep prep, string? moi, bool relaisEchoue, CancellationToken ct)
    {
        var copie = AdventureCopies.Choisir(plan.Chosen?.Version, _stockage.Versions(id), _stockage.ALesObjets, JumellesAdmises(room.Game));
        if (copie.Genre == GenreDeCopie.Relais && plan.Chosen is { } choisie && _adoptions.TryAdd(id + "|" + choisie.Version, 0))
        {
            // Une aventure d'avant le stockage 2 : la version n'existe peut-etre que sur le site (objets herites) : on l'adopte par l'ancienne route.
            if (await AdopterAsync(id, choisie.Version, ct).ConfigureAwait(false))
            {
                copie = AdventureCopies.Choisir(plan.Chosen?.Version, _stockage.Versions(id), _stockage.ALesObjets, JumellesAdmises(room.Game));
            }
        }

        switch (AdventurePreparation.EtapeHote(plan, prep, copie, moi, relaisEchoue))
        {
            case EtapeDeLHote.Pret:
                var pret = await _site.PreteAsync(id, plan.Chosen?.Version, true, ct).ConfigureAwait(false);
                _journal?.LogInformation("ADVENTURE : {Aventure}, version {Version} en place chez l'hote ({Copie}), barriere {Etat}", id,
                    plan.Chosen?.Version ?? "neuve", copie.Raison, pret.Prep?.State ?? pret.Raison ?? "-");
                break;
            case EtapeDeLHote.Absent:
                var absent = await _site.PreteAsync(id, plan.Chosen?.Version, false, ct).ConfigureAwait(false);
                _journal?.LogWarning("ADVENTURE : {Aventure}, version {Version} introuvable chez l'hote : repli ({Etat})", id, plan.Chosen?.Version, absent.Prep?.State ?? absent.Raison ?? "-");
                break;
        }
    }

    // ── l'inventaire ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Envoie l'inventaire de cette borne pour l'aventure et en tire les <c>pins</c> (versions a garder) et les <c>wanted</c> (demandes d'envoi a servir).
    /// Un invite rattache d'abord ses jumelles aux versions de l'hote. La rotation locale suit. Rend les pins, ou null (site d'avant, hors ligne).
    /// </summary>
    public async Task<IReadOnlySet<string>?> EnvoyerLInventaireAsync(string id, CancellationToken ct)
    {
        if (!AdventureStockage.NomSur(id))
        {
            return null;
        }

        await _inventaire.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var registre = await _site.VersionsAsync(id, ct).ConfigureAwait(false);
            var locales = AjusterLesJumelles(id, _stockage.Versions(id), registre);
            // Sans registre, un fichier recu du coeur ne se rattache a aucune version : l'inventaire (qui REMPLACE) ne part pas, plutot que de l'oublier.
            if (registre is null && locales.Any(v => v.Source == "received"))
            {
                return null;
            }

            var exemplaires = AdventureCopies.Inventaire(locales, registre?.ToList(), _stockage.ADejaObjet, _stockage.Pins(id));
            var rendu = await _site.InventaireAsync(id, exemplaires, ct).ConfigureAwait(false);
            if (rendu is null)
            {
                return null;
            }

            var pins = rendu.Pins.ToHashSet(StringComparer.Ordinal);
            _stockage.PoserLesPins(id, pins);
            foreach (var voulue in rendu.Wanted)
            {
                var version = locales.FirstOrDefault(v => v.Id == voulue && !AdventureCopies.EstUneJumelle(v));
                if (version is not null)
                {
                    await ServirLaVersionAsync(version, "share", ct).ConfigureAwait(false);
                }
            }

            var effacees = _stockage.Tourner(id, _maintenant(), _file.ObjetsEnAttente);
            if (effacees > 0)
            {
                _journal?.LogInformation("ADVENTURE : rotation locale de {Aventure} : {Versions} version(s) effacee(s)", id, effacees);
            }

            return pins;
        }
        finally
        {
            _inventaire.Release();
        }
    }

    /// <summary>
    /// Rattache les jumelles de cette borne (copies propres d'un invite) a la version de l'hote la plus proche, dans le temps, de leur prise, parmi
    /// les versions du registre de leur branche. Une jumelle deja rattachee ne bouge plus. Ecrit les versions modifiees. Pur sauf l'ecriture.
    /// </summary>
    internal IReadOnlyList<AdventureVersion> AjusterLesJumelles(string id, IReadOnlyList<AdventureVersion> locales, IReadOnlyList<AdventureVersion>? registre)
    {
        if (registre is null || registre.Count == 0 || !locales.Any(v => AdventureCopies.EstUneJumelle(v) && string.IsNullOrEmpty(v.TwinOf)))
        {
            return locales;
        }

        var resultat = new List<AdventureVersion>();
        foreach (var v in locales)
        {
            if (AdventureCopies.EstUneJumelle(v) && string.IsNullOrEmpty(v.TwinOf))
            {
                var candidates = registre.Where(r => string.IsNullOrEmpty(v.BranchId) || string.IsNullOrEmpty(r.BranchId) || r.BranchId == v.BranchId)
                    .Select(r => (r.Id, r.CreatedUtc));
                if (AdventureCopies.Voisine(v.CreatedUtc, candidates) is { } voisine)
                {
                    var rattachee = v with { TwinOf = voisine.Version, DeltaS = voisine.EcartS };
                    _stockage.GarderVersion(rattachee);
                    resultat.Add(rattachee);
                    continue;
                }
            }

            resultat.Add(v);
        }

        return resultat;
    }

    // ── le relais : deposer ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Depose au relais les objets nommes (genre, empreinte), lus dans la copie locale ET reverifies : jamais un objet dont les octets ne portent plus
    /// leur empreinte. Faux si un objet manque ou si le relais refuse (la demande pourra etre refaite).
    /// </summary>
    internal async Task<bool> ServirAsync(string aventure, string version, IReadOnlyList<(string Genre, string Sha)> objets, string but, CancellationToken ct)
    {
        if (objets.Count == 0)
        {
            return false;
        }

        foreach (var (genre, sha) in objets)
        {
            var octets = _stockage.LireObjet(sha);
            if (octets is null)
            {
                _journal?.LogWarning("ADVENTURE : {Aventure}, objet {Sha} demande au relais introuvable en local", aventure, sha[..12]);
                return false;
            }

            var (ok, raison) = await _site.DeposerAuRelaisAsync(aventure, version, genre, sha, but, octets, ct).ConfigureAwait(false);
            if (!ok)
            {
                _journal?.LogInformation("ADVENTURE : {Aventure}, depot au relais refuse ({Raison})", aventure, raison ?? "-");
                return false;
            }
        }

        _journal?.LogInformation("ADVENTURE : {Aventure}, version {Version} deposee au relais ({But}, {Objets} objet(s))", aventure, version, but, objets.Count);
        return true;
    }

    /// <summary>Depose l'etat et la sauvegarde d'une version locale au relais (la capture n'a pas de destinataire).</summary>
    internal Task<bool> ServirLaVersionAsync(AdventureVersion version, string but, CancellationToken ct)
    {
        var objets = new List<(string, string)>();
        if (!string.IsNullOrEmpty(version.StateSha256)) objets.Add((AdventureObjets.Etat, version.StateSha256!.ToLowerInvariant()));
        if (!string.IsNullOrEmpty(version.SaveSha256)) objets.Add((AdventureObjets.Sauvegarde, version.SaveSha256!.ToLowerInvariant()));
        return ServirAsync(version.Adventure, version.Id, objets, but, ct);
    }

    /// <summary>
    /// UNE DEMANDE D'ENVOI A L'ABSENT (V7, <c>adventure.wishes</c> du sondage de 300 s) : la borne depose ce que la demande nomme, avec
    /// <c>purpose=share</c>, SEULEMENT si elle a les objets ; les destinataires sont fixes par le site. Une demande servie ne l'est pas deux fois.
    /// </summary>
    public async Task ServirLesVoeuxAsync(IReadOnlyList<AdventureVoeu> voeux, CancellationToken ct)
    {
        foreach (var voeu in voeux)
        {
            if (!AdventureStockage.NomSur(voeu.Adventure) || voeu.Version.Length == 0)
            {
                continue;
            }

            var identite = "voeu|" + voeu.Adventure + "|" + voeu.Version;
            if (!_servis.TryAdd(identite, 0))
            {
                continue;
            }

            var objets = AdventurePreparation.ObjetsDeLaDemande(voeu.Kinds, voeu.Sha256);
            if (!await ServirAsync(voeu.Adventure, voeu.Version, objets, voeu.Purpose ?? "share", ct).ConfigureAwait(false))
            {
                _servis.TryRemove(identite, out _);
            }
            else
            {
                await EnvoyerLInventaireAsync(voeu.Adventure, ct).ConfigureAwait(false);
            }
        }
    }

    // ── le relais : prendre ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Prend ce qui attend cette borne au relais (<c>GET relay/pending</c>) : au demarrage, a l'entree dans une salle, apres une seance, quand le
    /// joueur ouvre le panneau d'Adventure. Rend le nombre d'objets pris.
    /// </summary>
    public async Task<int> PrendreCeQuiAttendAsync(CancellationToken ct)
    {
        var attente = await _site.EnAttenteAuRelaisAsync(ct).ConfigureAwait(false);
        if (attente is not { Count: > 0 })
        {
            return 0;
        }

        var pris = 0;
        foreach (var groupe in attente.GroupBy(o => o.Adventure))
        {
            if (!AdventureStockage.NomSur(groupe.Key))
            {
                continue;
            }

            if (await PrendreAsync(groupe.ToList(), null, ct).ConfigureAwait(false))
            {
                pris += groupe.Count();
            }
        }

        return pris;
    }

    /// <summary>
    /// Prend des objets du relais : telecharge, VERIFIE l'empreinte du brut (le client la recalcule a chaque adresse, ici une seconde fois), range
    /// sous son empreinte, fabrique ou complete la version locale (<c>source relay</c>), dit <c>taken</c>, puis renvoie l'inventaire. Rend faux si un
    /// objet n'a pas pu etre pris (disparu, empreinte fausse).
    /// </summary>
    internal async Task<bool> PrendreAsync(IReadOnlyList<AdventureObjetAuRelais> objets, AdventurePlan? plan, CancellationToken ct)
    {
        var tout = true;
        foreach (var version in objets.Where(o => AdventureStockage.NomSur(o.Adventure) && o.Sha256.Length == 64).GroupBy(o => (o.Adventure, o.Version)))
        {
            var (aventure, reference) = version.Key;
            // Deja pris par ce processus : le site n'a pas encore retire l'entree de la vue de salle (sondage de 2 s), pas de seconde prise ni de second inventaire.
            if (version.All(o => _pris.ContainsKey(aventure + "|" + o.Sha256.ToLowerInvariant()) && _stockage.ADejaObjet(o.Sha256)))
            {
                continue;
            }

            var parGenre = new Dictionary<string, string>(StringComparer.Ordinal);
            var pris = new List<AdventureObjetAuRelais>();
            foreach (var objet in version)
            {
                var sha = objet.Sha256.ToLowerInvariant();
                if (!_stockage.ADejaObjet(sha))
                {
                    var octets = await _site.PrendreAuRelaisAsync(aventure, sha, ct).ConfigureAwait(false);
                    if (octets is null || !string.Equals(AdventureStockage.Empreinte(octets), sha, StringComparison.Ordinal))
                    {
                        // Disparu, refuse ou empreinte fausse : rien n'est garde de ce qui ne correspond pas a l'empreinte du registre.
                        _journal?.LogWarning("ADVENTURE : {Aventure}, objet {Sha} du relais non pris (disparu ou empreinte fausse)", aventure, sha[..12]);
                        tout = false;
                        continue;
                    }

                    _stockage.PoserObjet(octets);
                }

                parGenre[objet.Kind] = sha;
                pris.Add(objet);
            }

            if (pris.Count == 0)
            {
                continue;
            }

            await FusionnerLaVersionAsync(aventure, reference, parGenre, plan, ct).ConfigureAwait(false);
            foreach (var objet in pris)
            {
                if (await _site.RelaisPrisAsync(aventure, reference, objet.Sha256.ToLowerInvariant(), ct).ConfigureAwait(false))
                {
                    _pris[aventure + "|" + objet.Sha256.ToLowerInvariant()] = 0;
                }
            }

            _journal?.LogInformation("ADVENTURE : {Aventure}, version {Version} recue par le relais ({Objets} objet(s))", aventure, reference, pris.Count);
            await EnvoyerLInventaireAsync(aventure, ct).ConfigureAwait(false);
        }

        return tout;
    }

    /// <summary>Cree la version locale d'un objet recu, ou la complete (etat, sauvegarde, capture arrivent separement) ; les metadonnees sont celles du registre du site si on les a, sinon du plan.</summary>
    private async Task FusionnerLaVersionAsync(string aventure, string reference, IReadOnlyDictionary<string, string> parGenre, AdventurePlan? plan, CancellationToken ct)
    {
        var existante = _stockage.Versions(aventure).FirstOrDefault(v => v.Id == reference && !AdventureCopies.EstUneJumelle(v));
        var registre = existante is null ? (await _site.VersionsAsync(aventure, ct).ConfigureAwait(false))?.FirstOrDefault(v => v.Id == reference) : null;
        var base_ = existante ?? (registre is not null
            ? registre with { Copy = "local", Source = "relay" }
            : AdventurePreparation.VersionRecue(aventure, plan, reference, null, null, null, _empreinteDuCoeur(null)));
        var fusionnee = base_ with
        {
            StateSha256 = parGenre.GetValueOrDefault(AdventureObjets.Etat) ?? base_.StateSha256,
            SaveSha256 = parGenre.GetValueOrDefault(AdventureObjets.Sauvegarde) ?? base_.SaveSha256,
            CaptureSha256 = parGenre.GetValueOrDefault(AdventureObjets.Capture) ?? base_.CaptureSha256,
        };
        _stockage.GarderVersion(fusionnee);
    }

    /// <summary>
    /// L'ADOPTION d'une version heritee (v2.1 §5.1.2) : l'aventure a ete jouee avant le stockage 2, ses objets sont encore sur le site ; la borne les prend
    /// par l'ancienne route (<c>GET objects/{sha}</c>, empreinte verifiee) et les garde. Vrai si la version est maintenant en local.
    /// </summary>
    internal async Task<bool> AdopterAsync(string aventure, string reference, CancellationToken ct)
    {
        var registre = (await _site.VersionsAsync(aventure, ct).ConfigureAwait(false))?.FirstOrDefault(v => v.Id == reference);
        if (registre is null || string.IsNullOrEmpty(registre.StateSha256))
        {
            return false;
        }

        foreach (var (sha, _) in registre.ObjetsParGenre())
        {
            if (_stockage.ADejaObjet(sha))
            {
                continue;
            }

            var octets = await _site.TelechargerObjetAsync(aventure, sha, ct).ConfigureAwait(false);
            if (octets is null || !string.Equals(AdventureStockage.Empreinte(octets), sha, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            _stockage.PoserObjet(octets);
        }

        _stockage.GarderVersion(registre with { Copy = "local", Source = "legacy" });
        _journal?.LogInformation("ADVENTURE : {Aventure}, version heritee {Version} adoptee depuis le site", aventure, reference);
        return true;
    }

    // ── apres un depot ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Une version locale est partie au site : si le depot ouvre un partage (la version de FIN : <c>share.to</c> = les joueurs qui n'ont ni copie
    /// exacte ni jumelle de moins de 120 s), l'hote la depose au relais ; puis l'inventaire (cette borne tient maintenant la version) et la rotation.
    /// </summary>
    private async Task ApresLeDepotAsync(AdventureVersion version, AdventureDepot depot)
    {
        if (depot.Partage is { Destinataires.Count: > 0 } partage)
        {
            await ServirLaVersionAsync(version, partage.Purpose ?? "share", CancellationToken.None).ConfigureAwait(false);
        }

        await EnvoyerLInventaireAsync(version.Adventure, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Le sondage de 300 s a rendu un champ <c>adventure</c> : ses demandes d'envoi sont servies en arriere-plan (aucun appel de plus).</summary>
    public Task TraiterLeChampDuSondageAsync(JsonElement champ, CancellationToken ct)
    {
        if (champ.ValueKind != JsonValueKind.Object || !champ.TryGetProperty("wishes", out var liste) || liste.ValueKind != JsonValueKind.Array)
        {
            return Task.CompletedTask;
        }

        var voeux = new List<AdventureVoeu>();
        foreach (var element in liste.EnumerateArray())
        {
            try
            {
                if (element.Deserialize<AdventureVoeu>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) is { } voeu)
                {
                    voeux.Add(voeu);
                }
            }
            catch (JsonException)
            {
                // Une demande illisible est ignoree : le site la renverra.
            }
        }

        return ServirLesVoeuxAsync(voeux, ct);
    }
}

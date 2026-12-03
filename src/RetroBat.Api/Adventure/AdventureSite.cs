using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Adventure;

/// <summary>Le genre d'un objet que le site range (CONTRAT.md §4) : il fixe sa taille maximale.</summary>
public static class AdventureObjets
{
    public const string Etat = "state";
    public const string Sauvegarde = "save";
    public const string Capture = "shot";
}

/// <summary>
/// CE QUE L'API DEMANDE AU SITE (CDC v1.0 §3, CONTRAT.md). Le site est proprietaire des routes ; cette interface est le seul
/// endroit ou l'API les connait, et les tests la simulent. Toute methode rend null (ou un echec « a plus tard ») quand le site
/// est injoignable : rien ne se perd pour autant (voir <see cref="AdventureFileDEnvoi"/>).
/// </summary>
public interface IAdventureSite
{
    Task<AdventureInfo?> CreerAsync(string jeu, string contenu, int places, string mode, string? titre, string? coeur, string? empreinteDuCoeur, CancellationToken ct, string? version = null);

    /// <summary>
    /// Comme <see cref="CreerAsync"/>, avec la raison du refus du site (<c>rate_limited</c>, <c>bad_players</c>, <c>unknown_game</c>...) ou <c>offline</c>
    /// (27/11 : le site cree un BROUILLON, un seul par compte et par jeu ; l'aventure ne devient visible qu'a son activation).
    /// </summary>
    async Task<(AdventureInfo? Aventure, string? Raison)> CreerAvecRaisonAsync(string jeu, string contenu, int places, string mode, string? titre, string? coeur,
        string? empreinteDuCoeur, CancellationToken ct, string? version = null)
    {
        var aventure = await CreerAsync(jeu, contenu, places, mode, titre, coeur, empreinteDuCoeur, ct, version).ConfigureAwait(false);
        return (aventure, aventure is null ? "unknown_game" : null);
    }

    /// <summary>
    /// ACTIVATION (27/11) : l'aventure vient d'etre lancee avec <paramref name="joueurs"/> joueurs (deux au moins) ; le site la rend active et lui
    /// donne son nom. Idempotente. Rend la raison d'un refus (jamais bloquant pour la partie) ou null.
    /// </summary>
    Task<(bool Ok, string? Raison)> ActiverAsync(string aventure, int joueurs, CancellationToken ct) => Task.FromResult<(bool, string?)>((true, null));

    Task<AdventureMesAventures?> MesAventuresAsync(CancellationToken ct);

    /// <summary>Les aventures « open » (de ce jeu si precise).</summary>
    Task<IReadOnlyList<AdventureInfo>?> OuvertesAsync(string? jeu, CancellationToken ct);

    Task<AdventureInfo?> DetailAsync(string aventure, CancellationToken ct);

    Task<AdventureDerniere?> DerniereAsync(string aventure, int? joueurs, CancellationToken ct);

    /// <summary>Ouvre une seance : cree ou rattache la gameroom et le salon vocal de l'aventure.</summary>
    Task<AdventureSeance?> OuvrirSeanceAsync(string aventure, int joueurs, CancellationToken ct);

    Task<bool> FermerSeanceAsync(string aventure, string raison, long? dureeS, CancellationToken ct);

    /// <summary>
    /// LA TOUCHE X (28/11) : l'ouvreur de la seance change le nombre de joueurs attendus tant que la salle attend (<c>session/size</c> : met a
    /// jour la seance ET la salle). Rend la raison du site (<c>not_host</c>, <c>no_session</c>, <c>bad_players</c>...) ou null si ok.
    /// </summary>
    Task<(bool Ok, string? Raison)> ReglerLaSeanceAsync(string aventure, int joueurs, CancellationToken ct) => Task.FromResult<(bool, string?)>((false, "unavailable"));

    /// <summary>Tout participant peut inviter (« qui invite decide »). Rend le code du site (<c>not_found</c>, <c>already_member</c>...) ou null si ok.</summary>
    Task<(bool Ok, string? Raison)> InviterAsync(string aventure, string poignee, CancellationToken ct);

    Task<bool> AccepterAsync(string invitation, bool accepter, CancellationToken ct);

    /// <summary>Parmi ces empreintes, celles que le site n'a pas encore ; null s'il est injoignable.</summary>
    Task<IReadOnlyList<string>?> ObjetsManquantsAsync(IReadOnlyCollection<string> empreintes, CancellationToken ct);

    /// <summary>Depose un objet par l'empreinte de ses octets BRUTS (le client le compresse en gzip).</summary>
    Task<bool> DeposerObjetAsync(string empreinte, string genre, byte[] octets, CancellationToken ct);

    /// <summary>Depose la version (ses objets sont deja la).</summary>
    Task<AdventureDepot> DeposerVersionAsync(AdventureVersion version, CancellationToken ct);

    /// <summary>Un objet de l'aventure, decompresse ; sa verification contre l'empreinte est celle de l'appelant.</summary>
    Task<byte[]?> TelechargerObjetAsync(string aventure, string empreinte, CancellationToken ct);

    // ── ADVENTURE v2.1 (03/12, lot C) : stockage local et partage, branches, relais. Chaque methode a un corps par defaut « le site ne
    //    connait pas » : un site d'avant (ou un simulateur d'avant) garde le comportement de la 1.9.237. ──────────────────────────────

    /// <summary>Ouvre une seance avec un choix de branche (<c>branch</c>, <c>from_version</c> ou <c>new_branch</c>) ; sans choix, la regle par defaut du site.</summary>
    Task<AdventureSeance?> OuvrirSeanceAsync(string aventure, int joueurs, AdventureChoixDeBranche? choix, CancellationToken ct)
        => OuvrirSeanceAsync(aventure, joueurs, ct);

    /// <summary>Les branches de l'aventure (<c>GET {id}/branches</c>) ; null : site d'avant ou injoignable.</summary>
    Task<IReadOnlyList<AdventureBrancheInfo>?> BranchesAsync(string aventure, CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureBrancheInfo>?>(null);

    /// <summary>Cree une branche vide depuis une version PASSEE (« restaurer » : une nouvelle temporalite, rien n'est efface) ; tout participant (<c>POST {id}/branches</c>).</summary>
    Task<(AdventureBrancheInfo? Branche, string? Raison)> CreerBrancheAsync(string aventure, string depuisLaVersion, string? nom, CancellationToken ct)
        => Task.FromResult<(AdventureBrancheInfo?, string?)>((null, "unavailable"));

    /// <summary>Change la branche choisie tant que la preparation n'a pas commence (<c>POST {id}/session/branch</c>, ouvreur seulement).</summary>
    Task<AdventurePlanRendu> ChoisirLaBrancheAsync(string aventure, AdventureChoixDeBranche choix, CancellationToken ct)
        => Task.FromResult(new AdventurePlanRendu(false, "unavailable", null, null));

    /// <summary>L'hote dit que la version choisie est en place chez lui (<c>POST {id}/session/ready</c>) ; <paramref name="version"/> null : partie neuve.</summary>
    Task<AdventurePlanRendu> PreteAsync(string aventure, string? version, bool aLaVersion, CancellationToken ct)
        => Task.FromResult(new AdventurePlanRendu(false, "unavailable", null, null));

    /// <summary>L'inventaire de cette borne pour l'aventure (<c>POST {id}/copies</c>, REMPLACE son etat connu) ; null : site d'avant ou injoignable.</summary>
    Task<AdventureInventaireRendu?> InventaireAsync(string aventure, IReadOnlyList<AdventureExemplaire> exemplaires, CancellationToken ct) => Task.FromResult<AdventureInventaireRendu?>(null);

    /// <summary>Les versions du registre (<c>GET {id}/versions</c>) : leur identite, leurs empreintes, leur branche et leur parent.</summary>
    Task<IReadOnlyList<AdventureVersion>?> VersionsAsync(string aventure, CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureVersion>?>(null);

    /// <summary>Depose un objet au relais pour des destinataires fixes par le site. Rend (statut, raison) : 200 ou la raison du refus.</summary>
    Task<(bool Ok, string? Raison)> DeposerAuRelaisAsync(string aventure, string version, string genre, string empreinte, string but, byte[] octets, CancellationToken ct)
        => Task.FromResult<(bool, string?)>((false, "unavailable"));

    /// <summary>Ce qui attend cette borne au relais (<c>GET relay/pending</c>) ; null : injoignable ou site d'avant.</summary>
    Task<IReadOnlyList<AdventureObjetAuRelais>?> EnAttenteAuRelaisAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AdventureObjetAuRelais>?>(null);

    /// <summary>Prend un objet du relais (octets BRUTS, empreinte verifiee par l'appelant) ; null : disparu, refuse ou injoignable.</summary>
    Task<byte[]?> PrendreAuRelaisAsync(string aventure, string empreinte, CancellationToken ct) => Task.FromResult<byte[]?>(null);

    /// <summary>« Pris et verifie » (<c>POST relay/{sha}/taken</c>) : le site efface le relais quand tous l'ont pris.</summary>
    Task<bool> RelaisPrisAsync(string aventure, string version, string empreinte, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// Le client du site : <c>/api/v1/agent/adventure/...</c>, avec l'identifiant de la borne, comme les routes MULTIPLAYER
/// (<see cref="RetroBat.Api.Multiplayer.MultiplayerClient"/>). Les chemins et les corps sont ceux de CONTRAT.md.
/// </summary>
public sealed class AdventureSiteClient : IAdventureSite
{
    private const string Base = "/api/v1/agent/adventure/";

    private readonly IHttpClientFactory? _fabrique;
    private readonly NelfePlayDeviceStore? _machine;
    private readonly Func<HttpClient?>? _clientDeTest;
    private readonly ILogger<AdventureSiteClient>? _journal;

    public AdventureSiteClient(IHttpClientFactory fabrique, NelfePlayDeviceStore machine, ILogger<AdventureSiteClient>? journal = null)
    {
        _fabrique = fabrique;
        _machine = machine;
        _journal = journal;
    }

    internal AdventureSiteClient(Func<HttpClient?> clientDeTest)
    {
        _clientDeTest = clientDeTest;
    }

    private HttpClient? Client(TimeSpan? delai = null)
    {
        if (_clientDeTest is not null)
        {
            return _clientDeTest();
        }

        var identifiant = _machine?.GetCredential();
        if (string.IsNullOrEmpty(identifiant) || _fabrique is null)
        {
            return null;
        }

        var client = _fabrique.CreateClient();
        client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
        client.Timeout = delai ?? TimeSpan.FromSeconds(10);
        client.DefaultRequestHeaders.Add("X-NelfePlay-Device", identifiant);
        // v2.1 : la version d'API annoncee (sans le suffixe de build) : le site decide du stockage 2 et du 409 update_required sur elle.
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-NelfePlay-Version", VersionAnnoncee);
        return client;
    }

    /// <summary>La version de cette API, annoncee au site (<c>1.9.238</c>) : le suffixe de build (<c>+2026...</c>) n'en fait pas partie.</summary>
    internal static string VersionAnnoncee { get; } = ApiExposeVersion.Current.Split('+', 2)[0];

    /// <summary>Les adresses de relais de SECOURS de la configuration (<c>Adventure:RelaisDeSecours</c>) puis du Data Pack (<c>relay_fallbacks</c>), lues a chaque appel.</summary>
    public Func<IEnumerable<string?>>? SecoursDeLaConfiguration { get; set; }

    public Func<IEnumerable<string?>>? SecoursDuDataPack { get; set; }

    /// <summary>Les bases du relais, dans l'ordre : le site, puis les secours (<see cref="AdventureRelaisAdresses"/>).</summary>
    internal IReadOnlyList<string> AdressesDuRelais()
        => AdventureRelaisAdresses.Liste(NelfePlayAgentService.BaseUrl.TrimEnd('/') + Base, SecoursDeLaConfiguration?.Invoke(), SecoursDuDataPack?.Invoke());

    /// <summary>Un appel JSON : le code HTTP et le corps, ou null quand le site est injoignable (ou la borne non liee).</summary>
    private async Task<(int Statut, JsonObject Corps)?> AppelerAsync(HttpMethod methode, string chemin, object? corps, CancellationToken ct)
    {
        var client = Client();
        if (client is null)
        {
            return null;
        }

        try
        {
            using var requete = new HttpRequestMessage(methode, Base + chemin);
            if (corps is not null)
            {
                requete.Content = JsonContent.Create(corps);
            }

            using var reponse = await client.SendAsync(requete, ct).ConfigureAwait(false);
            var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var json = texte.Length == 0 ? null : JsonNode.Parse(texte) as JsonObject;
            if (!reponse.IsSuccessStatusCode)
            {
                _journal?.LogInformation("ADVENTURE : {Chemin} refuse ({Statut}, {Raison})", chemin, (int)reponse.StatusCode, json?["reason"]?.ToString() ?? "-");
            }

            return ((int)reponse.StatusCode, json ?? new JsonObject());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : {Chemin} injoignable", chemin);
            return null;
        }
        finally
        {
            client.Dispose();
        }
    }

    private static bool Reussi((int Statut, JsonObject Corps)? r) => r is { Statut: >= 200 and < 300 } rep && rep.Corps["ok"]?.GetValue<bool>() != false;

    private static string? Raison((int Statut, JsonObject Corps)? r) => r?.Corps["reason"]?.ToString() ?? r?.Corps["error"]?.ToString();

    // ── lecture des formes du site ─────────────────────────────────────────────────────────────────

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Une empreinte : la chaine, ou l'objet <c>{sha256, size}</c> de <c>latest.objects</c>.</summary>
    private static string? Empreinte(JsonNode? n) => n is JsonObject o ? Texte(o["sha256"]) : Texte(n);

    private static int? Entier(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    internal static AdventureVersion? LireVersion(JsonNode? n, string aventure = "")
    {
        if (n is not JsonObject v)
        {
            return null;
        }

        return new AdventureVersion
        {
            // v2.1 : l'identite d'une version vue des bornes est son <c>version_ref</c> (champ <c>version</c>) ; a defaut l'identifiant du site.
            Id = Texte(v["version"]) ?? Texte(v["id"]) ?? string.Empty,
            BranchId = Texte(v["branch"]) is { Length: > 0 } b ? b : null,
            ParentVersionId = Texte(v["parent"]) is { Length: > 0 } pere ? pere : null,
            Adventure = Texte(v["adventure"]) ?? aventure,
            Seq = Entier(v["seq"]) ?? 0,
            BaseSeq = Entier(v["base_seq"]),
            StateSha256 = Empreinte(v["state"]) ?? Texte(v["state_sha256"]),
            SaveSha256 = Empreinte(v["save"]) ?? Texte(v["save_sha256"]),
            CaptureSha256 = Empreinte(v["shot"]) ?? Texte(v["shot_sha256"]),
            Players = Entier(v["players"]) ?? 0,
            Seats = (v["seats"] as JsonArray)?.OfType<JsonObject>()
                .Select(p => new AdventurePlace { Seat = Entier(p["seat"]) ?? 0, Handle = Texte(p["handle"]) }).ToList() ?? [],

            DurationS = v["duration_s"] is JsonValue d && d.TryGetValue<long>(out var duree) ? duree : 0,
            Reason = Texte(v["reason"]) ?? AdventureRaisons.Reguliere,
            CoreSha256 = Texte(v["core_sha256"]),
            CreatedUtc = DateTime.TryParse(Texte(v["created_at"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                ? date : DateTime.MinValue,
        };
    }

    private static DateTime? Date(string? texte)
        => DateTime.TryParse(texte, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    /// <summary>
    /// Les participants d'une LISTE du site (27/11) : <c>participants</c>, un tableau de poignees dans l'ordre des places (le detail d'un participant
    /// aussi). <c>members</c> est un nombre dans les listes : le detail le rend en objets, lus ailleurs.
    /// </summary>
    internal static IReadOnlyList<string> LirePseudos(JsonObject a)
        => (a["participants"] as JsonArray)?.Select(Texte).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList() ?? [];

    /// <summary>
    /// Le pseudo d'affichage du createur (28/11) : le membre de role <c>creator</c> du detail (<c>members</c> en objets). Les listes du site
    /// ne rendent que sa poignee (<c>creator</c>) : le champ <c>creator_pseudo</c> est a ajouter cote site, la borne lit le detail en attendant.
    /// </summary>
    private static string? PseudoDuCreateur(JsonObject a)
        => (a["members"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(m => Texte(m["role"]) == "creator") is { } m && Texte(m["pseudo"]) is { Length: > 0 } p ? p : null;

    /// <summary>
    /// Les pseudos d'affichage des participants (28/11) : <c>participant_pseudos</c> d'une liste (meme ordre que <c>participants</c>), sinon
    /// les <c>pseudo</c> des <c>members</c> du detail. Une poignee n'est jamais prise pour un pseudo.
    /// </summary>
    internal static IReadOnlyList<string> LireNomsDesJoueurs(JsonObject a)
    {
        if ((a["participants_names"] ?? a["participant_pseudos"]) is JsonArray liste)
        {
            return liste.Select(Texte).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
        }

        return (a["members"] as JsonArray)?.OfType<JsonObject>().Select(m => Texte(m["pseudo"])).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList() ?? [];
    }

    internal static AdventureInfo? LireAventure(JsonNode? n)
    {
        if (n is not JsonObject a)
        {
            return null;
        }

        var id = Texte(a["id"]) ?? string.Empty;
        return new AdventureInfo
        {
            Id = id,
            Game = Texte(a["game"]) ?? string.Empty,
            Content = Texte(a["content"]) ?? string.Empty,
            Name = Texte(a["title"]),
            Core = Texte(a["core"]),
            CoreSha256 = Texte(a["core_sha256"]) ?? Texte(a["core_version"]),
            Seats = Entier(a["places"]) ?? 0,
            Mode = Texte(a["mode"]) ?? AdventureModes.Exclusive,
            Creator = a["creator"] is JsonObject c ? Texte(c["handle"]) : Texte(a["creator"]),
            CreatorPseudo = Texte(a["creator_name"]) ?? Texte(a["creator_pseudo"]) ?? (a["creator"] is JsonObject cp ? Texte(cp["pseudo"]) : null) ?? PseudoDuCreateur(a),
            NomsDesJoueurs = LireNomsDesJoueurs(a),
            Participants = (a["members"] as JsonArray)?.OfType<JsonObject>().Select(m => Texte(m["handle"])).OfType<string>().ToList() ?? [],
            Room = a["session"] is JsonObject s ? Texte(s["room"]) : null,
            LobbyId = a["voice"] is JsonObject voix ? Texte(voix["lobby_id"]) : null,
            Language = AdventureLangues.Normaliser(Texte(a["language"])),
            State = Texte(a["state"]),
            LastPlayedUtc = Date(Texte(a["last_played_at"]) ?? Texte(a["last_session_at"]) ?? Texte(a["last_played"])),
            Pseudos = LirePseudos(a),
            Latest = LireVersion(a["latest_version"] ?? a["latest"], id),
        };
    }

    // ── les routes ─────────────────────────────────────────────────────────────────────────────────

    public async Task<AdventureInfo?> CreerAsync(string jeu, string contenu, int places, string mode, string? titre, string? coeur, string? empreinteDuCoeur, CancellationToken ct, string? version = null)
        => (await CreerAvecRaisonAsync(jeu, contenu, places, mode, titre, coeur, empreinteDuCoeur, ct, version).ConfigureAwait(false)).Aventure;

    public async Task<(bool Ok, string? Raison)> ActiverAsync(string aventure, int joueurs, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Post, aventure + "/activate", new { players = joueurs }, ct).ConfigureAwait(false);
        return (Reussi(r), r is null ? "offline" : Raison(r) ?? (Reussi(r) ? null : "other"));
    }

    public async Task<(AdventureInfo? Aventure, string? Raison)> CreerAvecRaisonAsync(string jeu, string contenu, int places, string mode, string? titre, string? coeur,
        string? empreinteDuCoeur, CancellationToken ct, string? version = null)
    {
        var r = await AppelerAsync(HttpMethod.Post, "create", new
        {
            game = jeu,
            content = contenu,
            places,
            mode,
            title = titre,
            // La version localisee (USA, Europe, France...) : informative, le contenu (md5) fait l'identite (CONTRAT.md, proposition du lot 0).
            version,
            core = coeur,
            // Le « core_version » du site : la borne n'en connait pas d'autre que l'empreinte de la dll installee (CONTRAT.md, questions).
            core_version = empreinteDuCoeur,
            core_sha256 = empreinteDuCoeur,
            start = new { kind = "fresh" },
            client_ref = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
        }, ct).ConfigureAwait(false);
        return Reussi(r) ? (LireAventure(r!.Value.Corps["adventure"]), null) : (null, r is null ? "offline" : Raison(r) ?? "other");
    }

    public async Task<AdventureMesAventures?> MesAventuresAsync(CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, "mine", null, ct).ConfigureAwait(false);
        if (!Reussi(r))
        {
            return null;
        }

        var corps = r!.Value.Corps;
        return new AdventureMesAventures(
            (corps["adventures"] as JsonArray)?.Select(LireAventure).OfType<AdventureInfo>().ToList() ?? [],
            (corps["invitations"] as JsonArray)?.OfType<JsonObject>().Select(i => new AdventureInvitation(
                Texte(i["invitation"]) ?? string.Empty, Texte(i["adventure"]) ?? string.Empty, Texte(i["game"]), Texte(i["title"]),
                i["from"] is JsonObject de ? Texte(de["handle"]) : null)).ToList() ?? []);
    }

    public async Task<IReadOnlyList<AdventureInfo>?> OuvertesAsync(string? jeu, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, "open" + (jeu is { Length: > 0 } ? "?game=" + Uri.EscapeDataString(jeu) : string.Empty), null, ct).ConfigureAwait(false);
        return Reussi(r) ? (r!.Value.Corps["adventures"] as JsonArray)?.Select(LireAventure).OfType<AdventureInfo>().ToList() ?? [] : null;
    }

    public async Task<AdventureInfo?> DetailAsync(string aventure, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, aventure, null, ct).ConfigureAwait(false);
        return Reussi(r) ? LireAventure(r!.Value.Corps["adventure"]) : null;
    }

    public async Task<AdventureDerniere?> DerniereAsync(string aventure, int? joueurs, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, aventure + "/latest" + (joueurs is { } n ? "?players=" + n.ToString(CultureInfo.InvariantCulture) : string.Empty), null, ct).ConfigureAwait(false);
        return Reussi(r) ? new AdventureDerniere(LireVersion(r!.Value.Corps["version"], aventure), Texte(r.Value.Corps["resume"]) ?? "fresh") : null;
    }

    public Task<AdventureSeance?> OuvrirSeanceAsync(string aventure, int joueurs, CancellationToken ct) => OuvrirSeanceAsync(aventure, joueurs, null, ct);

    public async Task<AdventureSeance?> OuvrirSeanceAsync(string aventure, int joueurs, AdventureChoixDeBranche? choix, CancellationToken ct)
    {
        // Le site exige de 2 a « places » joueurs (une salle d'amis ne part jamais a moins de deux, CONTRAT.md §8).
        var corpsDemande = new JsonObject { ["players"] = Math.Max(2, joueurs), ["rtt_ms"] = null, ["panel"] = false };
        if (choix is { Vide: false })
        {
            // v2.1 §V3 : une seule des trois entrees.
            if (!string.IsNullOrEmpty(choix.Branche)) corpsDemande["branch"] = choix.Branche;
            else if (!string.IsNullOrEmpty(choix.DepuisLaVersion)) corpsDemande["from_version"] = choix.DepuisLaVersion;
            else corpsDemande["new_branch"] = true;
        }

        var r = await AppelerAsync(HttpMethod.Post, aventure + "/session/open", corpsDemande, ct).ConfigureAwait(false);
        if (r is null)
        {
            return null;
        }

        var corps = r.Value.Corps;
        var session = corps["session"] as JsonObject;
        var voix = corps["voice"] as JsonObject;
        return new AdventureSeance
        {
            Ok = Reussi(r),
            Reason = Raison(r),
            Attached = corps["attached"]?.GetValue<bool>() ?? false,
            Session = Texte(session?["id"]),
            Room = Texte(corps["room"]) ?? Texte(session?["room"]),
            Resume = Texte(session?["resume"]),
            BaseSeq = Entier(session?["base_seq"]),
            Latest = LireVersion(corps["latest"], aventure),
            VoiceSupported = voix?["supported"]?.GetValue<bool>() ?? false,
            LobbyId = Texte(voix?["lobby_id"]),
            Storage = Entier(corps["storage"]),
            Plan = Lire<AdventurePlan>(corps["plan"]),
            Prep = Lire<AdventurePrep>(corps["prep"]),
        };
    }

    /// <summary>Une forme du site, lue sans jamais echouer : une forme inattendue rend null (le site decide, l'API ne casse rien).</summary>
    internal static T? Lire<T>(JsonNode? n) where T : class
    {
        if (n is null)
        {
            return null;
        }

        try
        {
            return n.Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<AdventureBrancheInfo>?> BranchesAsync(string aventure, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, aventure + "/branches", null, ct).ConfigureAwait(false);
        return Reussi(r) ? (r!.Value.Corps["branches"] as JsonArray)?.Select(Lire<AdventureBrancheInfo>).OfType<AdventureBrancheInfo>().ToList() ?? [] : null;
    }

    public async Task<(AdventureBrancheInfo? Branche, string? Raison)> CreerBrancheAsync(string aventure, string depuisLaVersion, string? nom, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Post, aventure + "/branches", new { from_version = depuisLaVersion, name = nom }, ct).ConfigureAwait(false);
        return Reussi(r) ? (Lire<AdventureBrancheInfo>(r!.Value.Corps["branch"]), null) : (null, r is null ? "offline" : Raison(r) ?? "other");
    }

    public async Task<AdventurePlanRendu> ChoisirLaBrancheAsync(string aventure, AdventureChoixDeBranche choix, CancellationToken ct)
    {
        var corps = new JsonObject();
        if (!string.IsNullOrEmpty(choix.Branche)) corps["branch"] = choix.Branche;
        else if (!string.IsNullOrEmpty(choix.DepuisLaVersion)) corps["from_version"] = choix.DepuisLaVersion;
        else corps["new_branch"] = true;
        var r = await AppelerAsync(HttpMethod.Post, aventure + "/session/branch", corps, ct).ConfigureAwait(false);
        return PlanRendu(r);
    }

    public async Task<AdventurePlanRendu> PreteAsync(string aventure, string? version, bool aLaVersion, CancellationToken ct)
        => PlanRendu(await AppelerAsync(HttpMethod.Post, aventure + "/session/ready", new { version, have = aLaVersion }, ct).ConfigureAwait(false));

    private static AdventurePlanRendu PlanRendu((int Statut, JsonObject Corps)? r)
        => r is null ? new AdventurePlanRendu(false, "offline", null, null)
            : new AdventurePlanRendu(Reussi(r), Reussi(r) ? null : Raison(r) ?? "other", Lire<AdventurePlan>(r.Value.Corps["plan"]), Lire<AdventurePrep>(r.Value.Corps["prep"]));

    public async Task<AdventureInventaireRendu?> InventaireAsync(string aventure, IReadOnlyList<AdventureExemplaire> exemplaires, CancellationToken ct)
    {
        var copies = new JsonArray();
        foreach (var e in exemplaires)
        {
            var ligne = new JsonObject { ["version_ref"] = e.Version, ["state"] = e.State, ["save"] = e.Save, ["shot"] = e.Shot, ["pinned"] = e.Pinned };
            if (e.Twin is { } jumelle)
            {
                ligne["twin"] = new JsonObject
                {
                    ["twin_of"] = jumelle.TwinOf,
                    ["state_sha256"] = jumelle.StateSha256,
                    ["captured_at"] = jumelle.CapturedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                    ["delta_s"] = jumelle.DeltaS,
                };
            }

            copies.Add(ligne);
        }

        var r = await AppelerAsync(HttpMethod.Post, aventure + "/copies", new JsonObject { ["copies"] = copies }, ct).ConfigureAwait(false);
        if (!Reussi(r))
        {
            return null;
        }

        string[] Liste(string cle) => (r!.Value.Corps[cle] as JsonArray)?.Select(Texte).OfType<string>().ToArray() ?? [];
        return new AdventureInventaireRendu(Liste("pins"), Liste("wanted"));
    }

    public async Task<IReadOnlyList<AdventureVersion>?> VersionsAsync(string aventure, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Get, aventure + "/versions", null, ct).ConfigureAwait(false);
        return Reussi(r) ? (r!.Value.Corps["versions"] as JsonArray)?.Select(v => LireVersion(v, aventure)).OfType<AdventureVersion>().ToList() ?? [] : null;
    }

    // ── le relais : le site d'abord, puis les adresses de secours ──────────────────────────────

    /// <summary>
    /// Un appel du relais sur UNE adresse (le site ou un secours) : les memes routes et les memes en-tetes. Rend (statut HTTP ou null si le reseau
    /// echoue, raison, octets de la reponse).
    /// </summary>
    private async Task<(int? Statut, string? Raison, byte[]? Octets, HttpResponseHeaders? Entetes)> AppelRelaisAsync(string adresse, HttpMethod methode, string chemin,
        HttpContent? contenu, TimeSpan delai, CancellationToken ct)
    {
        var client = Client(delai);
        if (client is null)
        {
            return (null, "offline", null, null);
        }

        try
        {
            using var requete = new HttpRequestMessage(methode, new Uri(new Uri(adresse), chemin)) { Content = contenu };
            using var reponse = await client.SendAsync(requete, ct).ConfigureAwait(false);
            var octets = await reponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            string? raison = null;
            if (!reponse.IsSuccessStatusCode)
            {
                try
                {
                    raison = (JsonNode.Parse(octets) as JsonObject)?["reason"]?.ToString();
                }
                catch (JsonException)
                {
                    // Un corps qui n'est pas du JSON : le statut suffit.
                }
            }

            return ((int)reponse.StatusCode, raison, reponse.IsSuccessStatusCode ? octets : null, reponse.Headers);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : relais {Adresse} injoignable", adresse);
            return (null, "offline", null, null);
        }
        finally
        {
            client.Dispose();
        }
    }

    public async Task<(bool Ok, string? Raison)> DeposerAuRelaisAsync(string aventure, string version, string genre, string empreinte, string but, byte[] octets, CancellationToken ct)
    {
        using var comprime = new MemoryStream();
        using (var gzip = new GZipStream(comprime, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(octets);
        }

        var chemin = "relay/" + empreinte + "?adventure=" + Uri.EscapeDataString(aventure) + "&version=" + Uri.EscapeDataString(version)
                     + "&kind=" + genre + "&purpose=" + Uri.EscapeDataString(but) + "&encoding=gzip";
        var corps = comprime.ToArray();
        var rendu = await AdventureRelaisAdresses.EssayerAsync<byte[]>(AdressesDuRelais(), async adresse =>
        {
            var contenu = new ByteArrayContent(corps);
            contenu.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            var (statut, raison, reponse, _) = await AppelRelaisAsync(adresse, HttpMethod.Put, chemin, contenu, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            return (statut, raison, reponse);
        }).ConfigureAwait(false);
        return (rendu.Valeur is not null, rendu.Raison);
    }

    public async Task<IReadOnlyList<AdventureObjetAuRelais>?> EnAttenteAuRelaisAsync(CancellationToken ct)
    {
        var rendu = await AdventureRelaisAdresses.EssayerAsync<byte[]>(AdressesDuRelais(), async adresse =>
        {
            var (statut, raison, reponse, _) = await AppelRelaisAsync(adresse, HttpMethod.Get, "relay/pending", null, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return (statut, raison, reponse);
        }).ConfigureAwait(false);
        if (rendu.Valeur is null)
        {
            return null;
        }

        try
        {
            return (JsonNode.Parse(rendu.Valeur) as JsonObject)?["items"] is JsonArray items ? items.Select(Lire<AdventureObjetAuRelais>).OfType<AdventureObjetAuRelais>().ToList() : [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<byte[]?> PrendreAuRelaisAsync(string aventure, string empreinte, CancellationToken ct)
    {
        var rendu = await AdventureRelaisAdresses.EssayerAsync<byte[]>(AdressesDuRelais(), async adresse =>
        {
            var (statut, raison, reponse, entetes) = await AppelRelaisAsync(adresse, HttpMethod.Get, "relay/" + empreinte + "?adventure=" + Uri.EscapeDataString(aventure), null,
                TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            return (statut, raison, reponse is null ? null : Decompresser(reponse, entetes));
        },
            // L'empreinte du BRUT est recalculee a chaque prise, quelle que soit l'adresse : un secours n'est jamais cru sur parole.
            brut => string.Equals(AdventureStockage.Empreinte(brut), empreinte, StringComparison.OrdinalIgnoreCase)).ConfigureAwait(false);
        return rendu.Valeur;
    }

    /// <summary>Le corps d'un objet du relais : gzip (<c>X-Object-Encoding</c>) rendu brut, jamais plus de 32 Mo ; faux ou trop grand : null.</summary>
    internal static byte[]? Decompresser(byte[] octets, HttpResponseHeaders? entetes)
    {
        if (entetes is null || !entetes.TryGetValues("X-Object-Encoding", out var codage) || !codage.Contains("gzip", StringComparer.OrdinalIgnoreCase))
        {
            return octets;
        }

        try
        {
            using var entree = new MemoryStream(octets);
            using var gzip = new GZipStream(entree, CompressionMode.Decompress);
            using var sortie = new MemoryStream();
            var tampon = new byte[81920];
            int lu;
            while ((lu = gzip.Read(tampon, 0, tampon.Length)) > 0)
            {
                sortie.Write(tampon, 0, lu);
                if (sortie.Length > 32L * 1024 * 1024)
                {
                    return null;
                }
            }

            return sortie.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public async Task<bool> RelaisPrisAsync(string aventure, string version, string empreinte, CancellationToken ct)
    {
        var corps = JsonSerializer.SerializeToUtf8Bytes(new { adventure = aventure, version });
        var rendu = await AdventureRelaisAdresses.EssayerAsync<byte[]>(AdressesDuRelais(), async adresse =>
        {
            var contenu = new ByteArrayContent(corps);
            contenu.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            var (statut, raison, reponse, _) = await AppelRelaisAsync(adresse, HttpMethod.Post, "relay/" + empreinte + "/taken", contenu, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            return (statut, raison, reponse);
        }).ConfigureAwait(false);
        return rendu.Valeur is not null;
    }

    public async Task<bool> FermerSeanceAsync(string aventure, string raison, long? dureeS, CancellationToken ct)
        => Reussi(await AppelerAsync(HttpMethod.Post, aventure + "/session/close", new { reason = raison, duration_s = dureeS }, ct).ConfigureAwait(false));

    public async Task<(bool Ok, string? Raison)> ReglerLaSeanceAsync(string aventure, int joueurs, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Post, aventure + "/session/size", new { players = joueurs }, ct).ConfigureAwait(false);
        return (Reussi(r), r is null ? "offline" : Reussi(r) ? null : Raison(r) ?? "other");
    }

    public async Task<(bool Ok, string? Raison)> InviterAsync(string aventure, string poignee, CancellationToken ct)
    {
        var r = await AppelerAsync(HttpMethod.Post, aventure + "/invite", new { handle = poignee }, ct).ConfigureAwait(false);
        return (Reussi(r), r is null ? "offline" : Raison(r));
    }

    public async Task<bool> AccepterAsync(string invitation, bool accepter, CancellationToken ct)
        => Reussi(await AppelerAsync(HttpMethod.Post, "invitation", new { invitation, accept = accepter }, ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<string>?> ObjetsManquantsAsync(IReadOnlyCollection<string> empreintes, CancellationToken ct)
    {
        var manquants = new List<string>();
        // Le site en prend 50 au plus par appel.
        foreach (var lot in empreintes.Chunk(50))
        {
            var r = await AppelerAsync(HttpMethod.Post, "objects/missing", new { shas = lot }, ct).ConfigureAwait(false);
            if (!Reussi(r))
            {
                return null;
            }

            manquants.AddRange((r!.Value.Corps["missing"] as JsonArray)?.Select(Texte).OfType<string>() ?? []);
        }

        return manquants;
    }

    public async Task<bool> DeposerObjetAsync(string empreinte, string genre, byte[] octets, CancellationToken ct)
    {
        var client = Client(TimeSpan.FromMinutes(2));
        if (client is null)
        {
            return false;
        }

        try
        {
            using var comprime = new MemoryStream();
            using (var gzip = new GZipStream(comprime, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(octets);
            }

            using var contenu = new ByteArrayContent(comprime.ToArray());
            contenu.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var reponse = await client.PutAsync(Base + "objects/" + empreinte + "?kind=" + genre + "&encoding=gzip", contenu, ct).ConfigureAwait(false);
            return reponse.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : depot d'objet injoignable");
            return false;
        }
        finally
        {
            client.Dispose();
        }
    }

    public async Task<AdventureDepot> DeposerVersionAsync(AdventureVersion version, CancellationToken ct)
    {
        var corps = new JsonObject
        {
            // Le meme identifiant a chaque essai : l'appel est rejouable, jamais deux versions (CONTRAT.md §5).
            ["version_ref"] = version.Id,
            // La seance d'origine : le site verifie l'hote de CETTE seance, meme apres une coupure de plus de 15 min (grace de 24 h).
            ["session_id"] = version.SessionId,
            ["base_seq"] = version.BaseSeq,
            ["state_sha256"] = version.StateSha256,
            ["save_sha256"] = version.SaveSha256,
            ["shot_sha256"] = version.CaptureSha256,
            ["players"] = version.Players,
            ["seats"] = new JsonArray(version.Seats.Select(p => (JsonNode)new JsonObject { ["seat"] = p.Seat, ["handle"] = p.Handle, ["takes_over"] = p.TakesOver }).ToArray()),
            ["duration_s"] = version.DurationS,
            ["reason"] = version.Reason,
            ["core_version"] = version.CoreSha256,
        };
        if (version.EstLocal)
        {
            // v2.1 : les fichiers restent chez les bornes ; le site crie les trois empreintes sur parole et ne les controle qu'au relais.
            corps["copy"] = "local";
        }

        var r = await AppelerAsync(HttpMethod.Post, version.Adventure + "/versions", corps, ct).ConfigureAwait(false);
        if (r is null)
        {
            return AdventureDepot.APlusTard("offline");
        }

        if (Reussi(r))
        {
            var partage = r.Value.Corps["share"] as JsonObject;
            string[] Liste(JsonNode? n) => (n as JsonArray)?.Select(Texte).OfType<string>().ToArray() ?? [];
            return version.EstLocal
                ? AdventureDepot.Parti with { Partage = new AdventurePartage(Liste(r.Value.Corps["holders"]), Liste(partage?["to"]), Texte(partage?["purpose"])) }
                : AdventureDepot.Parti;
        }

        var raison = Raison(r);
        return AdventureDepot.RaisonDefinitive(raison) ? new AdventureDepot(false, true, raison) : AdventureDepot.APlusTard(raison);
    }

    public async Task<byte[]?> TelechargerObjetAsync(string aventure, string empreinte, CancellationToken ct)
    {
        var client = Client(TimeSpan.FromMinutes(2));
        if (client is null)
        {
            return null;
        }

        try
        {
            using var reponse = await client.GetAsync(Base + "objects/" + empreinte + "?adventure=" + Uri.EscapeDataString(aventure), ct).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                return null;
            }

            var octets = await reponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            // Le site rend du gzip (X-Object-Encoding), jamais plus de 16 Mo une fois decompresse.
            if (reponse.Headers.TryGetValues("X-Object-Encoding", out var codage) && codage.Contains("gzip", StringComparer.OrdinalIgnoreCase))
            {
                using var entree = new MemoryStream(octets);
                using var gzip = new GZipStream(entree, CompressionMode.Decompress);
                using var sortie = new MemoryStream();
                var tampon = new byte[81920];
                int lu;
                while ((lu = await gzip.ReadAsync(tampon, ct).ConfigureAwait(false)) > 0)
                {
                    sortie.Write(tampon, 0, lu);
                    if (sortie.Length > 32L * 1024 * 1024)
                    {
                        return null;
                    }
                }

                return sortie.ToArray();
            }

            return octets;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : objet injoignable");
            return null;
        }
        finally
        {
            client.Dispose();
        }
    }
}

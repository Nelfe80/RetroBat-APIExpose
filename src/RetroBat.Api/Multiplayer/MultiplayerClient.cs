using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// Les gamerooms MULTIPLAYER, demandees a la plateforme EN TANT QUE MACHINE (lot M2 du CDC) :
/// <c>/api/v1/agent/multiplayer/…</c>, avec l'identifiant de la borne. Le lien machine vers compte
/// dit au nom de qui elle parle ; le jeu, son nombre de joueurs et son niveau, la plateforme les lit
/// dans le meme catalogue du Data Pack.
///
/// Les mots de passe netplay qui arrivent ici ne sont jamais journalises.
/// </summary>
public sealed class MultiplayerClient
{
    private static readonly JsonSerializerOptions Lecture = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly IHttpClientFactory _fabrique;
    private readonly NelfePlayDeviceStore _machine;
    private readonly ILogger<MultiplayerClient>? _journal;
    private readonly Func<HttpClient?>? _clientDeTest;
    private readonly FileDesResultatsMultiplayer? _resultats;

    /// <summary>Les corps des envois gardes : tels que PostAsJsonAsync les ecrit (noms laisses tels quels, nuls compris).</summary>
    private static readonly JsonSerializerOptions Ecriture = new(JsonSerializerDefaults.Web);

    public MultiplayerClient(
        IHttpClientFactory fabrique,
        NelfePlayDeviceStore machine,
        ILogger<MultiplayerClient>? journal = null,
        Func<HttpClient?>? clientDeTest = null,
        FileDesResultatsMultiplayer? resultats = null)
    {
        _fabrique = fabrique;
        _machine = machine;
        _journal = journal;
        _clientDeTest = clientDeTest;
        _resultats = resultats;
    }

    /// <summary>
    /// Une gameroom pour ce jeu et ce contenu. <paramref name="sorte"/> (28/10) : null pour l'appui long (sa gameroom de ce
    /// jeu, sinon celle d'un ami qui l'attend en FOR FRIENDS, sinon une publique), <see cref="MultiplayerSortes.Publique"/>
    /// en passant sur FOR PLAYERS…, <see cref="MultiplayerSortes.Amis"/> en passant sur FOR FRIENDS.
    /// </summary>
    public Task<MultiplayerReponse?> RejoindreAsync(string jeu, string contenu, int? rttMs, bool panneauOuvert, CancellationToken ct,
        IReadOnlyDictionary<string, int>? choix = null, string? sorte = null, string? mode = null)
        => EnvoyerAsync("join", AvecLaLangue(CorpsDeJoin(jeu, contenu, rttMs, panneauOuvert, choix, sorte, mode)), ct);

    /// <summary>
    /// Le corps de <c>join</c>. <c>mode</c> (02/12) n'y est que pour <c>classic</c> : un site d'avant l'ignore et rend une salle sans
    /// <c>mode</c>, que la borne lit comme NELFEPLAY ; une borne d'avant n'envoie jamais ce champ. Pur.
    /// </summary>
    internal static JsonObject CorpsDeJoin(string jeu, string contenu, int? rttMs, bool panneauOuvert, IReadOnlyDictionary<string, int>? choix,
        string? sorte, string? mode)
    {
        var corps = new JsonObject
        {
            ["game"] = jeu,
            ["content"] = contenu,
            ["rtt_ms"] = rttMs,
            ["panel"] = panneauOuvert,
            ["choices"] = choix is null ? null : JsonSerializer.SerializeToNode(choix),
        };
        if (sorte is not null)
        {
            corps["kind"] = sorte;
        }

        if (MultiplayerModes.Normaliser(mode) == MultiplayerModes.Classic)
        {
            corps["mode"] = MultiplayerModes.Classic;
        }

        return corps;
    }

    /// <summary>
    /// LA LANGUE DE LA BORNE (celle d'ES et de l'API), declaree au site avec <c>join</c> et <c>invitation</c> pour qu'une aventure choisisse son
    /// depart dans une langue que tous lisent. Null (tests, borne sans langue lue) : le corps part tel quel, sans la cle.
    /// </summary>
    public Func<string?>? LangueDeLaBorne { get; set; }

    private object AvecLaLangue(object corps)
    {
        string? langue = null;
        try
        {
            langue = LangueDeLaBorne?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Une langue illisible n'empeche jamais de rejoindre.
        }

        if (string.IsNullOrWhiteSpace(langue) || JsonSerializer.SerializeToNode(corps) is not JsonObject objet)
        {
            return corps;
        }

        objet["language"] = langue.Trim();
        return objet;
    }

    /// <summary>FOR FRIENDS, touche X (28/10) : l'ouvreur regle le nombre de joueurs qu'il attend.</summary>
    public Task<MultiplayerReponse?> ReglerAsync(string room, int joueurs, CancellationToken ct)
        => EnvoyerAsync("size", new { room, players = joueurs }, ct);

    /// <summary>NIVEAU NELFEPLAY : ▲▼ dans le panneau, le joueur change de personnage (permis jusqu'au lancement).</summary>
    public Task<MultiplayerReponse?> ChoisirAsync(string room, IReadOnlyDictionary<string, int> choix, CancellationToken ct)
        => EnvoyerAsync("choice", new { room, choices = choix }, ct);

    /// <summary>B maintenu : quitter cette gameroom.</summary>
    /// <param name="raison"><c>host_gone</c> : le jeu de cet invite s'est ferme parce que l'hote est parti, jamais un abandon (26/10).
    /// <c>restart</c>, <c>shutdown</c> : la borne repart a vide ou s'arrete (31/10).</param>
    public Task<MultiplayerReponse?> QuitterAsync(string room, CancellationToken ct, string? raison = null)
        => raison is null ? EnvoyerAsync("leave", new { room }, ct) : EnvoyerAsync("leave", new { room, reason = raison }, ct);

    /// <summary>Le sondage : presence, decompte, lancement, resultat, invitations.</summary>
    public Task<MultiplayerReponse?> SonderAsync(bool appui, bool panneauOuvert, int? rttMs, CancellationToken ct, bool dansLaCollection = false,
        bool? enPartie = null)
        => EnvoyerAsync("poll", new { input = appui, panel = panneauOuvert, rtt_ms = rttMs, collection = dansLaCollection, playing = enPartie }, ct);

    /// <summary>L'hote publie sa session netplay.</summary>
    public Task<MultiplayerReponse?> PublierNetplayAsync(string room, MultiplayerSessionNetplay session, CancellationToken ct)
        => EnvoyerAsync("netplay", new
        {
            room,
            relay = session.Relay,
            port = session.Port,
            session = session.Session,
            spectate_password = session.SpectatePassword,
            player_password = session.PlayerPassword,
            core = session.Core,
            core_version = session.CoreVersion,
            crc = session.Crc,
        }, ct);

    /// <summary>L'hote voit tous ses invites a leur place : la rencontre commence vraiment (31/10). Un site plus ancien ne le connait pas.</summary>
    public Task<MultiplayerReponse?> CommenceeAsync(string room, CancellationToken ct)
        => EnvoyerAsync("started", new { room }, ct);

    /// <summary>Le releve de la partie vu de cette borne (31/10) : le vrai ping et les corrections du netplay. Un site plus ancien ne le connait pas.</summary>
    public Task<MultiplayerReponse?> QualiteAsync(string room, int? pingMs, long? corrections, int dureeSecondes, CancellationToken ct)
        => EnvoyerAsync("quality", new { room, ping_ms = pingMs, corrections, duration_s = dureeSecondes }, ct);

    /// <summary>L'hote annonce la fin de la partie.</summary>
    public Task<MultiplayerReponse?> TerminerAsync(string room, string raison, int? dureeSecondes, CancellationToken ct, int? placeGagnante = null,
        IReadOnlyDictionary<int, StatsDeLaPlace>? stats = null, object? mesures = null, IReadOnlyList<MultiplayerRang>? rangs = null,
        MultiplayerFinDeMission? mission = null)
        => EnvoyerOuGarderAsync("ended", room, new
        {
            room, reason = raison, duration_s = dureeSecondes, winner_seat = placeGagnante,
            stats = stats?.ToDictionary(p => p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                p => new { hits = p.Value.Coups, kos = p.Value.KO, perfects = p.Value.Perfects, damage = p.Value.Degats }),
            // Le format generique du lot 2 (profil, puis valeur et etat de chaque statistique) ; un site plus ancien l'ignore.
            metrics = mesures,
            // Le rang de chaque humain d'une fin a plusieurs (CDC Classements v1.0 §6) ; un site plus ancien l'ignore.
            ranks = Rangs(rangs),
            // L'etape de la fin d'une coop a fin lue (06/11) ; un site plus ancien l'ignore.
            stage = mission?.NomDeLEtape is { Length: > 0 } nom ? new { name = nom, cleared = mission.Franchies } : null,
        }, ct);

    /// <summary>NIVEAU NELFEPLAY : un invite rapporte la place gagnante qu'il a vue ; le resultat est valide s'il concorde avec l'hote.</summary>
    public Task<MultiplayerReponse?> RapporterAsync(string room, int placeGagnante, CancellationToken ct, object? mesures = null,
        IReadOnlyList<MultiplayerRang>? rangs = null)
        => EnvoyerOuGarderAsync("report", room, new { room, winner_seat = placeGagnante, metrics = mesures, ranks = Rangs(rangs) }, ct);

    /// <summary>Les rangs tels que le site les lit, ou null sans classement a plusieurs (un duel lu par end ou match_end).</summary>
    private static object? Rangs(IReadOnlyList<MultiplayerRang>? rangs)
        => rangs is { Count: > 0 } ? rangs.Select(r => new { seat = r.Seat, rank = r.Rank, camp = r.Camp }).ToList() : null;

    /// <summary>Un invite annule la rencontre : son bilan du wrapper montre une triche (22/10). La cote ne bouge pas.</summary>
    public Task<MultiplayerReponse?> AnnulerAsync(string room, string motif, CancellationToken ct)
        => EnvoyerOuGarderAsync("report", room, new { room, voided = true, reason = motif }, ct);

    /// <summary>
    /// (brief 13/11, MULTI-05) Un resultat (fin, rapport, annulation) : envoye tout de suite ; sans reponse du site, garde sur
    /// le disque et renvoye par <see cref="RepriseDesResultatsMultiplayer"/>. Le corps garde est celui qui vient de partir.
    /// </summary>
    private async Task<MultiplayerReponse?> EnvoyerOuGarderAsync(string action, string room, object corps, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToNode(corps, Ecriture) ?? new JsonObject();
        var reponse = await EnvoyerAsync(action, json, ct).ConfigureAwait(false);
        if (_resultats is not null && FileDesResultatsMultiplayer.ARetenter(reponse) && Lie)
        {
            var id = _resultats.Poser(action, room, json);
            _journal?.LogInformation(id is null
                ? "MULTIPLAYER : {Action} de {Room} sans reponse du site, et impossible a garder sur le disque."
                : "MULTIPLAYER : {Action} de {Room} sans reponse du site, garde et renvoye des qu'il repond.", action, room);
        }

        return reponse;
    }

    /// <summary>Le renvoi d'un resultat garde, corps identique.</summary>
    public Task<MultiplayerReponse?> RenvoyerAsync(string action, JsonNode corps, CancellationToken ct)
        => EnvoyerAsync(action, corps, ct);

    /// <summary>La borne parle au site au nom d'un compte (sans lien, rien a garder : personne ne recevrait le resultat).</summary>
    private bool Lie => _clientDeTest is not null || !string.IsNullOrEmpty(_machine.GetCredential());

    public Task<MultiplayerReponse?> InviterAsync(string room, string poignee, CancellationToken ct)
        => EnvoyerAsync("invite", new { room, handle = poignee }, ct);

    public Task<MultiplayerReponse?> RepondreAsync(string invitation, bool accepte, int? rttMs, CancellationToken ct)
        => EnvoyerAsync("invitation", AvecLaLangue(new { invitation, accept = accepte, rtt_ms = rttMs }), ct);

    /// <summary>Les amis en ligne (INVITE FRIENDS).</summary>
    public async Task<IReadOnlyList<MultiplayerAmi>> AmisAsync(CancellationToken ct)
    {
        var client = Client();
        if (client is null)
        {
            return [];
        }

        try
        {
            using var reponse = await client.GetAsync("/api/v1/agent/multiplayer/friends", ct).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                return [];
            }

            var corps = await reponse.Content.ReadFromJsonAsync<MultiplayerReponse>(Lecture, ct).ConfigureAwait(false);
            return corps?.Friends ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _journal?.LogDebug(ex, "MULTIPLAYER : amis injoignables");
            return [];
        }
        finally
        {
            client.Dispose();
        }
    }

    /// <summary>
    /// Un appel, et sa reponse lue meme quand le statut est une erreur : la plateforme y met sa
    /// raison (<c>selection_full</c>, <c>content_refused</c>…). Null quand la plateforme est
    /// injoignable, ou que la borne n'est liee a aucun compte.
    /// </summary>
    private async Task<MultiplayerReponse?> EnvoyerAsync(string action, object corps, CancellationToken ct)
    {
        var client = Client();
        if (client is null)
        {
            return null;
        }

        try
        {
            using var reponse = await client.PostAsJsonAsync("/api/v1/agent/multiplayer/" + action, corps, ct).ConfigureAwait(false);
            var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if ((int)reponse.StatusCode == 401)
            {
                return new MultiplayerReponse { Ok = false, Reason = "unauthorized" };
            }

            var lu = texte.Length == 0 ? null : JsonSerializer.Deserialize<MultiplayerReponse>(texte, Lecture);
            if (!reponse.IsSuccessStatusCode)
            {
                _journal?.LogInformation("MULTIPLAYER : {Action} refuse ({Statut}, {Raison})", action, (int)reponse.StatusCode, lu?.Reason ?? "-");
            }

            return (lu ?? new MultiplayerReponse { Ok = false, Reason = "empty" }) with { Statut = (int)reponse.StatusCode };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _journal?.LogDebug(ex, "MULTIPLAYER : {Action} injoignable", action);
            return null;
        }
        finally
        {
            client.Dispose();
        }
    }

    private HttpClient? Client()
    {
        if (_clientDeTest is not null)
        {
            return _clientDeTest();
        }

        var identifiant = _machine.GetCredential();
        if (string.IsNullOrEmpty(identifiant))
        {
            return null;
        }

        var client = _fabrique.CreateClient();
        client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
        client.Timeout = TimeSpan.FromSeconds(6);
        client.DefaultRequestHeaders.Add("X-NelfePlay-Device", identifiant);
        return client;
    }
}

/// <summary>Ce que la plateforme repond a un appel MULTIPLAYER.</summary>
public sealed record MultiplayerReponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>Le statut HTTP de la reponse (jamais lu du corps) : un 5xx, 408 ou 429 fait garder un resultat (MULTI-05).</summary>
    [JsonIgnore]
    public int Statut { get; init; }

    [JsonPropertyName("room")]
    public string? Room { get; init; }

    /// <summary>La sorte de la gameroom rejointe (28/10) : <c>public</c> ou <c>friends</c> ; null d'un site plus ancien.</summary>
    [JsonPropertyName("kind")]
    public string? Kind { get; init; }

    [JsonPropertyName("rooms")]
    public IReadOnlyList<MultiplayerRoom> Rooms { get; init; } = [];

    [JsonPropertyName("invitations")]
    public IReadOnlyList<MultiplayerInvitation> Invitations { get; init; } = [];

    [JsonPropertyName("friends")]
    public IReadOnlyList<MultiplayerAmi> Friends { get; init; } = [];

    /// <summary>Les joueurs suivis qui attendent dans une gameroom, quand les deux bornes montrent la collection.</summary>
    [JsonPropertyName("proposals")]
    public IReadOnlyList<MultiplayerProposition> Proposals { get; init; } = [];

    /// <summary>Le compteur d'abandons du joueur et sa suspension, rendus par le sondage.</summary>
    [JsonPropertyName("conduct")]
    public MultiplayerConduite? Conduct { get; init; }

    /// <summary>Un refus « suspended » : le temps qui reste, en millisecondes.</summary>
    [JsonPropertyName("retry_in_ms")]
    public long? RetryInMs { get; init; }

    /// <summary>
    /// La cadence du prochain sondage que le site demande, en secondes (lot 4 bis C-1, 14/11). Absente d'un site qui ne la
    /// donne pas : la borne garde la sienne. Bornee par la borne de 2 s a 10 min.
    /// </summary>
    [JsonPropertyName("poll_after")]
    public double? PollAfter { get; init; }
}

/// <summary>
/// L'ABANDON : combien de rencontres le joueur a quittees avant leur fin (une rencontre jouee jusqu'au bout en efface
/// une), et ce qu'il reste de sa suspension (0 : libre). <c>Limit</c> : le nombre d'abandons qui suspend.
/// </summary>
public sealed record MultiplayerConduite
{
    [JsonPropertyName("abandons")]
    public int Abandons { get; init; }

    [JsonPropertyName("suspended_ms")]
    public long SuspendedMs { get; init; }

    [JsonPropertyName("limit")]
    public int Limit { get; init; } = 3;
}

/// <summary>Une gameroom, vue par ce joueur.</summary>
public sealed record MultiplayerRoom
{
    [JsonPropertyName("room")]
    public string Room { get; init; } = string.Empty;

    [JsonPropertyName("game")]
    public string Game { get; init; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;

    [JsonPropertyName("level")]
    public string Level { get; init; } = MultiplayerLevels.Classique;

    /// <summary>
    /// LE MODE DE LA SALLE (decision du user du 02/12) : <c>nelfeplay</c> ou <c>classic</c>, fixe par son ouvreur a l'ouverture.
    /// Absent (site d'avant, jeu de niveau Classique) : <c>nelfeplay</c>, sans effet pour un jeu Classique.
    /// </summary>
    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    /// <summary>La salle est en mode CLASSIC : le jeu demarre comme une borne, sans depart pret ni ELO.</summary>
    [JsonIgnore]
    public bool EstClassic => MultiplayerModes.Normaliser(Mode) == MultiplayerModes.Classic;

    /// <summary>
    /// Le niveau que la partie joue vraiment : <see cref="Level"/>, sauf une salle CLASSIC, qui prend le chemin du niveau Classique.
    /// C'est lui que les ecrans lisent pour le badge, le message du mode classique et le resultat.
    /// </summary>
    [JsonIgnore]
    public string NiveauEffectif => EstClassic ? MultiplayerLevels.Classique : Level;

    /// <summary>
    /// NELFEPLAY ADVENTURE (26/11, CONTRAT.md §8) : la vue de la salle porte <c>"adventure":{"id","session"}</c> quand elle est la
    /// seance d'une aventure, sinon rien. Le jeu est alors celui du catalogue Adventure, pas de MULTIPLAYER.
    /// </summary>
    [JsonPropertyName("adventure")]
    public MultiplayerAventure? Adventure { get; init; }

    /// <summary>L'identifiant de l'aventure de cette gameroom, ou null : une gameroom MULTIPLAYER ordinaire.</summary>
    [JsonIgnore]
    public string? AdventureId => string.IsNullOrEmpty(Adventure?.Id) ? null : Adventure.Id;

    /// <summary>Le nombre de places : celui du jeu, ou, dans une gameroom d'amis, celui que son ouvreur attend.</summary>
    [JsonPropertyName("max")]
    public int Max { get; init; }

    /// <summary>LES GAMEROOMS D'AMIS (28/10) : <c>public</c> (FOR PLAYERS…) ou <c>friends</c> (FOR FRIENDS).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = MultiplayerSortes.Publique;

    /// <summary>Le nombre de joueurs du jeu, borne de la touche X d'une gameroom d'amis (0 d'un site plus ancien).</summary>
    [JsonPropertyName("game_max")]
    public int GameMax { get; init; }

    /// <summary>Ce joueur regle la gameroom d'amis (il l'a ouverte, ou elle lui est passee).</summary>
    [JsonPropertyName("owner")]
    public bool Owner { get; init; }

    public bool EntreAmis => Kind == MultiplayerSortes.Amis;

    /// <summary><c>waiting</c>, <c>countdown</c>, <c>launching</c>, <c>playing</c>, <c>finished</c>.</summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;

    [JsonPropertyName("countdown_ms")]
    public int? CountdownMs { get; init; }

    [JsonPropertyName("players")]
    public IReadOnlyList<MultiplayerJoueur> Players { get; init; } = [];

    [JsonPropertyName("launch")]
    public MultiplayerLancement? Launch { get; init; }

    [JsonPropertyName("ended")]
    public MultiplayerFin? Ended { get; init; }

    /// <summary>
    /// LE VOCAL (lot B, contrat site §7, 12/11) : l'etat vocal de cette borne pour cette room, sans jeton ; null d'un site
    /// sans vocal ou d'une room sans lobby. Jamais republie sur le bus (voir <see cref="MultiplayerEtat.SansSecrets"/>).
    /// </summary>
    [JsonPropertyName("voice")]
    public RetroBat.Api.VocalRoom.MultiplayerVoix? Voice { get; init; }
}

public sealed record MultiplayerJoueur
{
    [JsonPropertyName("handle")]
    public string Handle { get; init; } = string.Empty;

    [JsonPropertyName("pseudo")]
    public string Pseudo { get; init; } = string.Empty;

    /// <summary>Le pays, pour le drapeau sous le nom. Jamais la ville (V24-18).</summary>
    [JsonPropertyName("country")]
    public string Country { get; init; } = string.Empty;

    [JsonPropertyName("avatar_seed")]
    public string AvatarSeed { get; init; } = string.Empty;

    [JsonPropertyName("you")]
    public bool You { get; init; }

    [JsonPropertyName("host")]
    public bool Host { get; init; }

    [JsonPropertyName("present")]
    public bool Present { get; init; }

    [JsonPropertyName("seat")]
    public int? Seat { get; init; }

    [JsonPropertyName("rtt_ms")]
    public int? RttMs { get; init; }

    /// <summary>NIVEAU NELFEPLAY : les choix de ce joueur (<c>character</c> =&gt; valeur), permis par le catalogue.</summary>
    [JsonPropertyName("choices")]
    public IReadOnlyDictionary<string, int>? Choices { get; init; }

    /// <summary>Son avatar : sa planche NelfeNet (que la borne demande au relais si elle lui manque), comme dans un direct.</summary>
    [JsonPropertyName("avatar")]
    public MultiplayerAvatar? Avatar { get; init; }

    /// <summary>NIVEAU NELFEPLAY, versus 1 contre 1 : sa cote Elo sur ce jeu.</summary>
    [JsonPropertyName("rating")]
    public MultiplayerCote? Rating { get; init; }

    /// <summary>Une coop qui concourt (31/10/2026) : son meilleur score publie au 1CC MULTI et sa place. Null sans score.</summary>
    [JsonPropertyName("onecc_multi")]
    public MultiplayerUnCreditMulti? UnCreditMulti { get; init; }

    /// <summary>Une coop a fin lue (06/11) : la partie ou il a franchi le plus d'etapes sur ce jeu. Null sans partie lue.</summary>
    [JsonPropertyName("best_stage")]
    public MultiplayerEtape? BestStage { get; init; }

    /// <summary>Il regle la gameroom d'amis (28/10).</summary>
    [JsonPropertyName("owner")]
    public bool Owner { get; init; }

    /// <summary>
    /// LA LANGUE DU JOUEUR (Adventure 1.9.223) : celle de son ES et de son API, declaree par sa borne et rendue par le site (« fr », ou « fr_FR »).
    /// Absente d'un site qui ne la donne pas : la langue du joueur est alors inconnue et ne bloque aucun choix.
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; init; }

    /// <summary>Les autres langues qu'il declare lire, quand le site les donne.</summary>
    [JsonPropertyName("languages")]
    public IReadOnlyList<string>? Languages { get; init; }
}

/// <summary>Le meilleur 1CC MULTI d'un joueur sur le jeu de la gameroom, et sa place au classement (tous mondes).</summary>
/// <summary>L'etape d'une coop a fin lue : son nom a l'ecran (« MISSION 3 ») et le nombre d'etapes franchies.</summary>
public sealed record MultiplayerEtape
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("cleared")]
    public int Cleared { get; init; }
}

public sealed record MultiplayerUnCreditMulti
{
    [JsonPropertyName("score")]
    public long Score { get; init; }

    [JsonPropertyName("rank")]
    public int Rank { get; init; }
}

public sealed record MultiplayerCote
{
    [JsonPropertyName("value")]
    public double Value { get; init; }

    [JsonPropertyName("matches")]
    public int Matches { get; init; }

    /// <summary>Moins de 10 rencontres (conventions de Fightcade, 23/10).</summary>
    [JsonPropertyName("provisional")]
    public bool Provisional { get; init; }

    /// <summary>La lettre de Fightcade (E a S), « ? » tant que la cote est provisoire.</summary>
    [JsonPropertyName("rank")]
    public string? Rank { get; init; }

    /// <summary>Ses victoires sur ce jeu (26/10) ; null si la plateforme ne les envoie pas.</summary>
    [JsonPropertyName("wins")]
    public int? Wins { get; init; }

    /// <summary>Sa serie de victoires en cours sur ce jeu (26/10).</summary>
    [JsonPropertyName("streak")]
    public int? Streak { get; init; }

    /// <summary>La cote du type de ce jeu (combat, puzzle...).</summary>
    [JsonPropertyName("type")]
    public MultiplayerCote? Type { get; init; }

    /// <summary>L'ELOF : la moyenne des cotes par type, ponderee par les rencontres.</summary>
    [JsonPropertyName("elof")]
    public MultiplayerCote? Elof { get; init; }

    /// <summary>La lettre a montrer : celle de la plateforme, sinon calculee (une plateforme plus ancienne n'en envoie pas).</summary>
    public string Lettre => Provisional ? "?" : Rank is { Length: > 0 } r ? r : LettreDe(Value);

    /// <summary>Les paliers de Fightcade : E jusqu'a 699, D de 700, C de 1000, B de 1300, A de 1600, S de 1900.</summary>
    public static string LettreDe(double cote) => cote switch
    {
        >= 1900 => "S",
        >= 1600 => "A",
        >= 1300 => "B",
        >= 1000 => "C",
        >= 700 => "D",
        _ => "E",
    };
}

public sealed record MultiplayerEvolution
{
    [JsonPropertyName("before")]
    public double Before { get; init; }

    [JsonPropertyName("after")]
    public double After { get; init; }
}

public sealed record MultiplayerAvatar
{
    [JsonPropertyName("pseudo")]
    public string Pseudo { get; init; } = string.Empty;

    [JsonPropertyName("family")]
    public string Family { get; init; } = string.Empty;

    [JsonPropertyName("variation")]
    public int Variation { get; init; }

    /// <summary>L'empreinte de la planche (PNG de 320 x 192), ou null tant qu'aucune n'est declaree.</summary>
    [JsonPropertyName("sheet")]
    public string? Sheet { get; init; }

    [JsonPropertyName("generator")]
    public string? Generator { get; init; }
}

/// <summary>Ce que cette borne doit faire : heberger, ou rejoindre a sa place.</summary>
public sealed record MultiplayerLancement
{
    [JsonPropertyName("role")]
    public string Role { get; init; } = string.Empty;

    [JsonPropertyName("seat")]
    public int Seat { get; init; }

    [JsonPropertyName("players")]
    public int Players { get; init; }

    /// <summary>La session de l'hote, pour un invite place, une fois la partie publiee.</summary>
    [JsonPropertyName("netplay")]
    public MultiplayerSessionNetplay? Netplay { get; init; }
}

public sealed record MultiplayerSessionNetplay
{
    [JsonPropertyName("relay")]
    public string Relay { get; init; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; init; }

    [JsonPropertyName("session")]
    public string Session { get; init; } = string.Empty;

    [JsonPropertyName("spectate_password")]
    public string SpectatePassword { get; init; } = string.Empty;

    [JsonPropertyName("player_password")]
    public string PlayerPassword { get; init; } = string.Empty;

    [JsonPropertyName("core")]
    public string Core { get; init; } = string.Empty;

    [JsonPropertyName("core_version")]
    public string CoreVersion { get; init; } = string.Empty;

    [JsonPropertyName("crc")]
    public string Crc { get; init; } = string.Empty;

    /// <summary>Jamais les mots de passe dans un journal ou un etat publie.</summary>
    public override string ToString() => $"{Relay}:{Port} {Session} {Core} {CoreVersion}";
}

/// <summary>Un score soumis par une place d'une coop qui concourt : sa valeur, son verdict, et sa place une fois publie.</summary>
public sealed record MultiplayerScoreDeFin
{
    [JsonPropertyName("score")]
    public long Score { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = string.Empty;

    [JsonPropertyName("rank")]
    public int? Rank { get; init; }
}

public sealed record MultiplayerFin
{
    /// <summary>
    /// Une coop qui concourt (31/10/2026) : par place (« 1 »), puis par classement (« 1cc-multi », « 1lc-multi »), le dernier
    /// score soumis depuis le lancement. Chaque borne ne connait que le sien : les autres arrivent au fil des sondages.
    /// </summary>
    [JsonPropertyName("scores")]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, MultiplayerScoreDeFin>>? Scores { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>Une coop a fin lue (06/11) : l'etape de la fin, envoyee par l'hote. Un site plus ancien ne la rend pas.</summary>
    [JsonPropertyName("stage")]
    public MultiplayerEtape? Stage { get; init; }

    [JsonPropertyName("duration_s")]
    public int? DurationS { get; init; }

    /// <summary>NIVEAU NELFEPLAY : la place gagnante de la rencontre, lue chez l'hote.</summary>
    [JsonPropertyName("winner_seat")]
    public int? WinnerSeat { get; init; }

    /// <summary><c>pending</c> (en attente d'un invite), <c>validated</c>, <c>disputed</c>, ou null hors versus classe.</summary>
    [JsonPropertyName("result")]
    public string? Result { get; init; }

    /// <summary>Les cotes avant et apres, par place, une fois le resultat valide.</summary>
    [JsonPropertyName("elo")]
    public IReadOnlyDictionary<string, MultiplayerEvolution>? Elo { get; init; }

    /// <summary>Les statistiques du duel, par place, mesurees chez l'hote.</summary>
    [JsonPropertyName("stats")]
    public IReadOnlyDictionary<string, MultiplayerStatsPlace>? Stats { get; init; }

    /// <summary>Les trois statistiques de chaque place selon le profil du jeu (lot 2), mesurees chez l'hote.</summary>
    [JsonPropertyName("metrics")]
    public MultiplayerMesuresDuSite? Metrics { get; init; }

    /// <summary>La place qui a quitte la rencontre avant sa fin (<c>result</c> vaut alors <c>abandoned</c>).</summary>
    [JsonPropertyName("abandoned_seat")]
    public int? AbandonedSeat { get; init; }

    /// <summary>Le rang de chaque humain d'une fin a plusieurs (CDC Classements v1.0 §6), tel que l'hote l'a rapporte.</summary>
    [JsonPropertyName("ranks")]
    public IReadOnlyList<MultiplayerRangDuSite>? Ranks { get; init; }

    /// <summary>Les places parties avant le resultat d'une rencontre a plusieurs : chacune a pris sa defaite, seule.</summary>
    [JsonPropertyName("abandoned_seats")]
    public IReadOnlyList<int>? AbandonedSeats { get; init; }
}

public sealed record MultiplayerRangDuSite
{
    [JsonPropertyName("seat")]
    public int Seat { get; init; }

    [JsonPropertyName("rank")]
    public int Rank { get; init; }

    [JsonPropertyName("camp")]
    public int? Camp { get; init; }
}

/// <summary>Les statistiques d'une rencontre selon un profil : le profil, puis par place, chaque statistique par son id.</summary>
public sealed record MultiplayerMesuresDuSite
{
    [JsonPropertyName("profile")]
    public MultiplayerProfilDuSite? Profile { get; init; }

    [JsonPropertyName("seats")]
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, MultiplayerMesureDuSite>>? Seats { get; init; }
}

public sealed record MultiplayerProfilDuSite
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public int Version { get; init; }
}

public sealed record MultiplayerMesureDuSite
{
    [JsonPropertyName("value")]
    public double? Value { get; init; }

    /// <summary><c>measured</c>, <c>zero</c>, <c>unavailable</c>.</summary>
    [JsonPropertyName("state")]
    public string? State { get; init; }
}

public sealed record MultiplayerStatsPlace
{
    [JsonPropertyName("hits")]
    public int Hits { get; init; }

    [JsonPropertyName("kos")]
    public int Kos { get; init; }

    [JsonPropertyName("perfects")]
    public int Perfects { get; init; }

    [JsonPropertyName("damage")]
    public int Damage { get; init; }
}

public sealed record MultiplayerInvitation
{
    [JsonPropertyName("invitation")]
    public string Invitation { get; init; } = string.Empty;

    [JsonPropertyName("room")]
    public string Room { get; init; } = string.Empty;

    [JsonPropertyName("game")]
    public string Game { get; init; } = string.Empty;

    /// <summary>Le contenu de la gameroom : la borne invitee doit avoir le meme pour rejoindre.</summary>
    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;

    [JsonPropertyName("from")]
    public MultiplayerJoueur? From { get; init; }

    [JsonPropertyName("expires_ms")]
    public int ExpiresMs { get; init; }

    /// <summary>Une invitation dans une gameroom d'amis vaut tant que celui qui invite y reste (28/10).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = MultiplayerSortes.Publique;

    /// <summary>NELFEPLAY ADVENTURE (CONTRAT.md §8) : l'identifiant de l'aventure quand l'invitation est celle d'une seance, sinon null.</summary>
    [JsonPropertyName("adventure")]
    public string? Adventure { get; init; }

    /// <summary>INVITATIONS CIBLEES (04/12, contrat site a venir, tous optionnels) : le nom de l'aventure invitee.</summary>
    [JsonPropertyName("adventure_title")]
    public string? AdventureTitle { get; init; }

    /// <summary>Les joueurs deja assis dans la salle de l'hote (le panneau dit « 1/4 ») ; null : le site ne le dit pas.</summary>
    [JsonPropertyName("players_present")]
    public int? PlayersPresent { get; init; }

    /// <summary>Les places de la salle de l'hote.</summary>
    [JsonPropertyName("players_max")]
    public int? PlayersMax { get; init; }

    /// <summary>Le joueur l'a refusee, mais la salle de l'hote est ouverte : elle reste rejoignable.</summary>
    [JsonPropertyName("declined")]
    public bool Declined { get; init; }

    /// <summary>Quand l'invitation a ete posee (ISO 8601 UTC) ; sert a ranger la plus recente en haut.</summary>
    [JsonPropertyName("created_at")]
    public DateTime? CreatedAt { get; init; }
}

/// <summary>La part d'Adventure de la vue d'une gameroom : l'aventure et sa seance.</summary>
public sealed record MultiplayerAventure
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("session")]
    public string? Session { get; init; }

    /// <summary>
    /// ADVENTURE v2.1 (03/12) : le stockage de l'aventure (1 : comme la 1.9.237 ; 2 : copies locales et relais), le PLAN que le site calcule quand la
    /// salle est complete (branche, version retenue, hote, places, notice), la barriere de preparation, ce que cette borne doit deposer au relais et ce
    /// qui l'y attend. Un site d'avant ne rend rien de tout cela (tout reste null).
    /// </summary>
    [JsonPropertyName("storage")]
    public int? Storage { get; init; }

    /// <summary>v2.2 : l'aventure d'origine quand la salle joue une COPIE (copie automatique ou duplication) ; null pour une originale.</summary>
    [JsonPropertyName("parent")]
    public RetroBat.Api.Adventure.AdventureParente? Parent { get; init; }

    [JsonPropertyName("plan")]
    public RetroBat.Api.Adventure.AdventurePlan? Plan { get; init; }

    [JsonPropertyName("prep")]
    public RetroBat.Api.Adventure.AdventurePrep? Prep { get; init; }

    [JsonPropertyName("relay_requests")]
    public IReadOnlyList<RetroBat.Api.Adventure.AdventureDemandeDeDepot>? RelayRequests { get; init; }

    [JsonPropertyName("relay")]
    public IReadOnlyList<RetroBat.Api.Adventure.AdventureObjetAuRelais>? Relay { get; init; }
}

/// <summary>Les deux sortes de gameroom (28/10) : publique (FOR PLAYERS…) et d'amis (FOR FRIENDS).</summary>
public static class MultiplayerSortes
{
    public const string Publique = "public";
    public const string Amis = "friends";
}

/// <summary>
/// UNE PROPOSITION (demande du user du 26/10) : un joueur que ce compte suit a mis un jeu dans sa selection, et sa borne
/// montre la collection MULTIPLAYER comme celle-ci. La borne la dit si elle a le meme jeu et le meme contenu.
/// </summary>
public sealed record MultiplayerProposition
{
    [JsonPropertyName("room")]
    public string Room { get; init; } = string.Empty;

    [JsonPropertyName("game")]
    public string Game { get; init; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;

    [JsonPropertyName("from")]
    public MultiplayerJoueur? From { get; init; }
}

/// <summary>Un ami en ligne : <c>in_es</c>, <c>in_game</c>, <c>invited</c> ou <c>with_you</c>.</summary>
public sealed record MultiplayerAmi
{
    [JsonPropertyName("handle")]
    public string Handle { get; init; } = string.Empty;

    [JsonPropertyName("pseudo")]
    public string Pseudo { get; init; } = string.Empty;

    [JsonPropertyName("country")]
    public string Country { get; init; } = string.Empty;

    [JsonPropertyName("avatar_seed")]
    public string AvatarSeed { get; init; } = string.Empty;

    [JsonPropertyName("state")]
    public string State { get; init; } = string.Empty;
}

using System.Net.Http.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Une reponse du site : ok, la raison d'un refus (<c>locked</c>, <c>lock_lost</c>, <c>offline</c>...), et la valeur.</summary>
public sealed record ReponseHavre<T>(bool Ok, string? Raison, T? Valeur = default)
{
    public static ReponseHavre<T> Hors() => new(false, "offline");
}

public sealed record VerrouPris(string Jeton, long Generation);

public sealed record HeroRecupere(int Seq, string Sha256, byte[] Octets, string? RenameTo = null);

public sealed record HeroNe(string Id, string Nom, string Classe, int Niveau, int Seq);

/// <summary>
/// CE QUE L'API DEMANDE AU SITE POUR LES HEROS ET LE HAVRE (CONTRAT.md « Havre de Diablo » et « Formes JSON que l'API attend du site »). Le site est
/// proprietaire des routes <c>agent/heroes/*</c> et <c>agent/haven/poll</c> ; les tests simulent cette interface.
/// </summary>
public interface IHavreSite
{
    Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct);

    Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct);

    Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct);

    Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct);

    Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct);

    Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct);

    Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct);

    Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct);

    /// <summary>L'ETAT DU HAVRE DU JOUEUR (lot 10a, CONTRAT_ETAT_HAVRE.md §8 et §9 : PAR HEROS) : <c>haven/state/get</c>. Par defaut (site d'avant, simulateurs) : injoignable.</summary>
    Task<ReponseHavre<EtatDuHavre>> LireEtatAsync(string univers, string heroId, CancellationToken ct) => Task.FromResult(ReponseHavre<EtatDuHavre>.Hors());

    /// <summary><c>haven/state/put</c> : le site fusionne (monotone) et rend l'ensemble fusionne. Par defaut : injoignable.</summary>
    Task<ReponseHavre<EtatDuHavre>> DeposerEtatAsync(string univers, string heroId, IReadOnlyDictionary<string, string> cles, string? seance, CancellationToken ct)
        => Task.FromResult(ReponseHavre<EtatDuHavre>.Hors());

    /// <summary>UN APPEL BRUT du groupe et du chat du havre (<c>haven/party/*</c>, <c>haven/chat/*</c>, CONTRAT_GROUPE_HAVRE.md §4) : le corps JSON rendu tel quel. Par defaut : injoignable.</summary>
    Task<ReponseBrute> AppelerLeSiteAsync(string chemin, JsonObject corps, CancellationToken ct) => Task.FromResult(ReponseBrute.Hors());
}

/// <summary>Le client du site pour les heros : <c>/api/v1/agent/heroes/...</c> et <c>/api/v1/agent/haven/poll</c>, avec l'identifiant de la borne.</summary>
public sealed class HavreSiteClient : IHavreSite
{
    private const string Base = "/api/v1/agent/";

    private readonly IHttpClientFactory? _fabrique;
    private readonly NelfePlayDeviceStore? _machine;
    private readonly Func<HttpClient?>? _clientDeTest;

    public HavreSiteClient(IHttpClientFactory fabrique, NelfePlayDeviceStore machine)
    {
        _fabrique = fabrique;
        _machine = machine;
    }

    internal HavreSiteClient(Func<HttpClient?> clientDeTest) => _clientDeTest = clientDeTest;

    private HttpClient? Client()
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
        client.Timeout = TimeSpan.FromSeconds(8);
        client.DefaultRequestHeaders.Add("X-NelfePlay-Device", identifiant);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-NelfePlay-Version", AdventureSiteClient.VersionAnnoncee);
        return client;
    }

    /// <summary>Un appel JSON : (ok, raison, corps), ou null quand le site est injoignable ou la borne non liee.</summary>
    private async Task<(bool Ok, string? Raison, JsonObject Corps)?> AppelerAsync(string chemin, object corps, CancellationToken ct)
    {
        var client = Client();
        if (client is null)
        {
            return null;
        }

        try
        {
            using var requete = new HttpRequestMessage(HttpMethod.Post, Base + chemin) { Content = JsonContent.Create(corps) };
            using var reponse = await client.SendAsync(requete, ct).ConfigureAwait(false);
            var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var json = texte.Length == 0 ? new JsonObject() : JsonNode.Parse(texte) as JsonObject ?? new JsonObject();
            var ok = reponse.IsSuccessStatusCode && json["ok"]?.GetValue<bool>() != false;
            return (ok, ok ? null : json["reason"]?.ToString() ?? json["error"]?.ToString() ?? "other", json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            client.Dispose();
        }
    }

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int Entier(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var i) ? i : 0;

    private static bool Booleen(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Un appel et la lecture de sa reponse ; <paramref name="lire"/> rend null quand la reponse du site n'a pas la forme attendue (<c>bad_reply</c>).</summary>
    private async Task<ReponseHavre<T>> AppelerAsync<T>(string chemin, object corps, Func<JsonObject, T?> lire, CancellationToken ct) where T : class
    {
        if (await AppelerAsync(chemin, corps, ct).ConfigureAwait(false) is not { } r)
        {
            return ReponseHavre<T>.Hors();
        }

        if (!r.Ok)
        {
            return new ReponseHavre<T>(false, r.Raison);
        }

        var valeur = lire(r.Corps);
        return valeur is null ? new ReponseHavre<T>(false, "bad_reply") : new ReponseHavre<T>(true, null, valeur);
    }

    internal static HeroDuJoueur? LireHero(JsonNode? n)
        => n is JsonObject o && Texte(o["id"]) is { Length: > 0 } id && HavrePur.ClasseConnue(Texte(o["class"])) is { } classe
            ? new HeroDuJoueur(id, classe, Texte(o["name"]) ?? "?", Entier(o["level"]), Entier(o["seq"]), Booleen(o["locked"]))
            : null;

    internal static HeroPresent? LirePresent(JsonNode? n)
        => n is JsonObject o && (Texte(o["hero_id"]) ?? Texte(o["id"])) is { Length: > 0 } id && Texte(o["class"]) is { } classe
            ? new HeroPresent(id, Texte(o["name"]) ?? "?", classe, Entier(o["level"]), Entier(o["x"]), Entier(o["y"]), Entier(o["dir"]), Booleen(o["moving"]),
                Texte(o["handle"]), Texte(o["pseudo"]), o["gfx"] is JsonValue gv && gv.TryGetValue<int>(out var gfx) ? gfx : null)
            : null;

    private static byte[]? Octets(JsonNode? n)
    {
        try
        {
            return Texte(n) is { Length: > 0 } t ? Convert.FromBase64String(t) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct)
        => AppelerAsync<IReadOnlyList<HeroDuJoueur>>("heroes/list", new { universe = univers },
            c => (c["heroes"] as JsonArray)?.Select(LireHero).OfType<HeroDuJoueur>().ToList() ?? [], ct);

    public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct)
        => AppelerAsync("heroes/lock", new { hero_id = heroId }, c => Texte(c["token"]) is { Length: > 0 } jeton ? new VerrouPris(jeton, Long(c["generation"])) : null, ct);

    public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct)
        => AppelerAsync("heroes/get", new { hero_id = heroId },
            c => Octets(c["data"]) is { } octets && Texte(c["sha256"]) is { Length: > 0 } sha ? new HeroRecupere(Entier(c["seq"]), sha, octets, Texte(c["rename_to"]) is { Length: > 0 } nom ? nom : null) : null, ct);

    public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct)
        => Simple("heroes/heartbeat", new { hero_id = heroId, token = jeton }, ct);

    public async Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct)
        => await AppelerAsync("heroes/release", new
        {
            hero_id = heroId, token = jeton, generation, data = Convert.ToBase64String(octets), sha256 = HavrePur.Hex(octets), level = niveau, session_id = seance,
        }, ct).ConfigureAwait(false) is not { } r ? ReponseHavre<int>.Hors() : new ReponseHavre<int>(r.Ok, r.Raison, Entier(r.Corps["seq"]));

    public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct)
        => Simple("heroes/unlock", new { hero_id = heroId, token = jeton }, ct);

    private async Task<ReponseHavre<bool>> Simple(string chemin, object corps, CancellationToken ct)
        => await AppelerAsync(chemin, corps, ct).ConfigureAwait(false) is not { } r ? ReponseHavre<bool>.Hors() : new ReponseHavre<bool>(r.Ok, r.Raison, r.Ok);

    public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct)
        => AppelerAsync("heroes/birth", new
        {
            universe = univers, @class = classe, level = niveau, data = Convert.ToBase64String(octets), sha256 = HavrePur.Hex(octets), session_id = seance,
        }, c => c["hero"] is JsonObject h && Texte(h["id"]) is { Length: > 0 } id
            ? new HeroNe(id, Texte(h["name"]) ?? "?", Texte(h["class"]) ?? classe, Entier(h["level"]), Entier(h["seq"]))
            : null, ct);

    public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct)
        => AppelerAsync<IReadOnlyList<HeroPresent>>("haven/poll", new
        {
            universe = univers, hero_id = heroId, token = jeton, x = position.X, y = position.Y, dir = position.Dir, moving = position.Marche, gfx = position.Gfx,
        }, c => (c["others"] as JsonArray)?.Select(LirePresent).OfType<HeroPresent>().ToList() ?? [], ct);

    public Task<ReponseHavre<EtatDuHavre>> LireEtatAsync(string univers, string heroId, CancellationToken ct)
        => AppelerAsync("haven/state/get", new { universe = univers, hero_id = heroId }, LireEtat, ct);

    public Task<ReponseHavre<EtatDuHavre>> DeposerEtatAsync(string univers, string heroId, IReadOnlyDictionary<string, string> cles, string? seance, CancellationToken ct)
        => AppelerAsync("haven/state/put", new { universe = univers, hero_id = heroId, keys = cles, session_id = seance }, LireEtat, ct);

    public async Task<ReponseBrute> AppelerLeSiteAsync(string chemin, JsonObject corps, CancellationToken ct)
        => await AppelerAsync(chemin, corps, ct).ConfigureAwait(false) is not { } r ? ReponseBrute.Hors() : new ReponseBrute(r.Ok, r.Raison, r.Corps);

    internal static EtatDuHavre? LireEtat(JsonObject c)
        => c["keys"] is JsonObject ? new EtatDuHavre(Entier(c["rev"]), HavreEtatPur.LireCles(c["keys"])) : null;
}

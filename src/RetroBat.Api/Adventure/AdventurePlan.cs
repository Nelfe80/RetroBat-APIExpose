using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RetroBat.Api.Adventure;

/// <summary>
/// ADVENTURE v2.1 (03/12, lot C) : ce que le site rend dans la vue de la salle d'une aventure (<c>adventure.storage</c>, <c>plan</c>, <c>prep</c>,
/// <c>relay_requests</c>, <c>relay</c>) et dans <c>session/open</c> / <c>session/branch</c> / <c>session/ready</c>. Le SITE decide (branche, places,
/// hote, version retenue) ; l'API affiche et applique. Formes lues dans les reponses REELLES du lot B
/// (<c>E:\claude_travail\temp\adventure\exemples_site_v2\</c>). Tout champ est facultatif : un site d'avant ne rend rien de tout cela.
/// </summary>
public sealed record AdventurePlanBranche
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary><c>continue</c> (meme groupe) ou <c>fork</c> (nouvelle branche).</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }

    [JsonPropertyName("parent_branch")] public string? ParentBranch { get; init; }

    public bool EstUneFourche => string.Equals(Kind, "fork", StringComparison.OrdinalIgnoreCase);
}

public sealed record AdventurePlanAlternative
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; init; }

    /// <summary><c>exact</c> (le groupe de la branche est celui des presents : on la continue) ou <c>fork</c>.</summary>
    [JsonPropertyName("match")] public string? Match { get; init; }

    [JsonPropertyName("last_played_at")] public string? LastPlayedAt { get; init; }
}

public sealed record AdventurePlanVersion
{
    /// <summary>Le <c>version_ref</c> (l'identite d'une version vue des bornes).</summary>
    [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public int Seq { get; init; }
    [JsonPropertyName("created_at")] public string? CreatedAt { get; init; }

    public DateTime? Date => AdventurePlan.Date(CreatedAt);
}

public sealed record AdventurePlanOlder
{
    [JsonPropertyName("latest")] public AdventurePlanVersion? Latest { get; init; }
    [JsonPropertyName("chosen")] public AdventurePlanVersion? Chosen { get; init; }
    [JsonPropertyName("holders_of_latest")] public IReadOnlyList<string>? HoldersOfLatest { get; init; }
}

public sealed record AdventurePlanPlace
{
    [JsonPropertyName("seat")] public int Seat { get; init; }

    /// <summary>Le joueur place (poignee) ; null : place d'un absent, ADRESSEE dans la branche (son heros reste dans la sauvegarde).</summary>
    [JsonPropertyName("handle")] public string? Handle { get; init; }

    /// <summary>Le compte dont le heros est joue (poignee) ; null : le sien, ou un jeu sans heros.</summary>
    [JsonPropertyName("hero_of")] public string? HeroOf { get; init; }
}

public sealed record AdventurePlanTransfert
{
    [JsonPropertyName("from")] public string? From { get; init; }
    [JsonPropertyName("to")] public string? To { get; init; }
}

public sealed record AdventurePlanNotice
{
    /// <summary>Le code du message (<c>branch_continue</c>, <c>branch_fork</c>, <c>older</c>, <c>prep_timeout_older</c>, <c>prep_timeout_fresh</c>...).</summary>
    [JsonPropertyName("code")] public string Code { get; init; } = string.Empty;

    [JsonPropertyName("params")] public Dictionary<string, JsonElement>? Params { get; init; }
}

public sealed record AdventurePlan
{
    [JsonPropertyName("branch")] public AdventurePlanBranche? Branch { get; init; }
    [JsonPropertyName("alternatives")] public IReadOnlyList<AdventurePlanAlternative>? Alternatives { get; init; }
    [JsonPropertyName("chosen")] public AdventurePlanVersion? Chosen { get; init; }
    [JsonPropertyName("latest")] public AdventurePlanVersion? Latest { get; init; }
    [JsonPropertyName("older")] public AdventurePlanOlder? Older { get; init; }

    /// <summary><c>state</c>, <c>fresh_save</c> ou <c>fresh</c> (un indice pour Diablo : le coeur decide).</summary>
    [JsonPropertyName("resume")] public string? Resume { get; init; }

    [JsonPropertyName("host_pick")] public string? HostPick { get; init; }
    [JsonPropertyName("transfer")] public AdventurePlanTransfert? Transfer { get; init; }
    [JsonPropertyName("seats")] public IReadOnlyList<AdventurePlanPlace>? Seats { get; init; }
    [JsonPropertyName("notice")] public AdventurePlanNotice? Notice { get; init; }

    /// <summary>Vrai tant que la salle n'est pas complete : le plan n'est pas definitif, rien ne s'applique.</summary>
    [JsonPropertyName("provisional")] public bool Provisional { get; init; }

    internal static DateTime? Date(string? texte)
        => DateTime.TryParse(texte, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    /// <summary>Le plan est-il definitif (salle complete) et porte-t-il une branche ?</summary>
    public bool Definitif => !Provisional && Branch is { Id.Length: > 0 };

    /// <summary>La place de ce joueur (sa poignee) dans la branche, ou null.</summary>
    public AdventurePlanPlace? PlaceDe(string? poignee)
        => string.IsNullOrEmpty(poignee) ? null : Seats?.FirstOrDefault(p => string.Equals(p.Handle, poignee, StringComparison.Ordinal));

    /// <summary>Un parametre texte de la notice (<c>branch</c>, <c>parent</c>, <c>date</c>...), ou null.</summary>
    public string? ParametreDeLaNotice(string cle)
        => Notice?.Params is { } p && p.TryGetValue(cle, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Un parametre liste de la notice (<c>names</c>), texte joint par « , ».</summary>
    public string? ListeDeLaNotice(string cle)
        => Notice?.Params is { } p && p.TryGetValue(cle, out var v) && v.ValueKind == JsonValueKind.Array
            ? string.Join(", ", v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()))
            : null;
}

public sealed record AdventurePrep
{
    /// <summary><c>none</c>, <c>waiting</c>, <c>ready</c> ou <c>timeout</c>.</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "none";

    [JsonPropertyName("deadline_ms")] public long? DeadlineMs { get; init; }

    public bool EnAttente => string.Equals(State, "waiting", StringComparison.Ordinal);
}

/// <summary>Une demande de depot au relais (<c>relay_requests</c> de la vue de la salle) : seulement pour la borne qui doit deposer.</summary>
public sealed record AdventureDemandeDeDepot
{
    [JsonPropertyName("request")] public string? Request { get; init; }
    [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
    [JsonPropertyName("kinds")] public IReadOnlyList<string>? Kinds { get; init; }
    [JsonPropertyName("sha256")] public Dictionary<string, string>? Sha256 { get; init; }

    /// <summary><c>resume</c> ou <c>share</c>.</summary>
    [JsonPropertyName("purpose")] public string? Purpose { get; init; }

    [JsonPropertyName("for")] public IReadOnlyList<string>? For { get; init; }
    [JsonPropertyName("deadline_ms")] public long? DeadlineMs { get; init; }

    /// <summary>Reserve au relais de secours (jeton du site) ; toujours null aujourd'hui.</summary>
    [JsonPropertyName("ticket")] public string? Ticket { get; init; }
}

/// <summary>Un objet qui attend cette borne au relais (<c>relay</c> de la vue de la salle, <c>relay/pending</c>).</summary>
public sealed record AdventureObjetAuRelais
{
    [JsonPropertyName("adventure")] public string Adventure { get; init; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; init; } = AdventureObjets.Etat;
    [JsonPropertyName("size_raw")] public long SizeRaw { get; init; }
    [JsonPropertyName("size_stored")] public long SizeStored { get; init; }
    [JsonPropertyName("purpose")] public string? Purpose { get; init; }
    [JsonPropertyName("expires_ms")] public long? ExpiresMs { get; init; }
    [JsonPropertyName("ticket")] public string? Ticket { get; init; }
}

/// <summary>
/// Une demande d'envoi a l'ABSENT (<c>adventure.wishes</c> du sondage de 300 s, V7) : la borne n'envoie que ce qu'elle nomme, avec
/// <c>purpose=share</c> ; les destinataires sont fixes par le site.
/// </summary>
public sealed record AdventureVoeu
{
    [JsonPropertyName("adventure")] public string Adventure { get; init; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
    [JsonPropertyName("kinds")] public IReadOnlyList<string>? Kinds { get; init; }
    [JsonPropertyName("sha256")] public Dictionary<string, string>? Sha256 { get; init; }
    [JsonPropertyName("purpose")] public string? Purpose { get; init; }
}

/// <summary>Une branche (<c>GET {id}/branches</c>).</summary>
public sealed record AdventureBrancheInfo
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("parent_branch")] public string? ParentBranch { get; init; }
    [JsonPropertyName("last_played_at")] public string? LastPlayedAt { get; init; }

    /// <summary><c>exact</c>, <c>fork</c> ou null (hors salle complete).</summary>
    [JsonPropertyName("match")] public string? Match { get; init; }

    [JsonPropertyName("holders_present")] public int HoldersPresent { get; init; }
}

/// <summary>Le choix de branche d'une seance (<c>session/open</c> et <c>session/branch</c>) : une seule des trois entrees.</summary>
public sealed record AdventureChoixDeBranche(string? Branche = null, string? DepuisLaVersion = null, bool NouvelleBranche = false)
{
    public bool Vide => string.IsNullOrEmpty(Branche) && string.IsNullOrEmpty(DepuisLaVersion) && !NouvelleBranche;
}

/// <summary>Un exemplaire d'une version declare dans l'inventaire (<c>POST {id}/copies</c>).</summary>
public sealed record AdventureExemplaire(string Version, bool State, bool Save, bool Shot, bool Pinned, AdventureJumelle? Twin = null);

/// <summary>
/// UNE COPIE JUMELLE (V8.a) : l'etat PROPRE d'un joueur, pris a son moment (pas octet pour octet celui de l'hote). Elle n'ajoute pas de version
/// au registre : elle est un detenteur de rang inferieur de <see cref="TwinOf"/>.
/// </summary>
public sealed record AdventureJumelle
{
    [JsonPropertyName("twin_of")] public string TwinOf { get; init; } = string.Empty;
    [JsonPropertyName("state_sha256")] public string StateSha256 { get; init; } = string.Empty;
    [JsonPropertyName("save_sha256")] public string? SaveSha256 { get; init; }
    [JsonPropertyName("captured_at")] public DateTime CapturedAt { get; init; }
    [JsonPropertyName("delta_s")] public int DeltaS { get; init; }
}

/// <summary>La reponse de <c>POST {id}/copies</c> : les versions a garder (<c>pins</c>) et celles que le site voudrait voir (<c>wanted</c>).</summary>
public sealed record AdventureInventaireRendu(IReadOnlyList<string> Pins, IReadOnlyList<string> Wanted);

/// <summary>Le sort d'un <c>session/ready</c> ou d'un <c>session/branch</c> : le plan et la barriere tels que le site les rend.</summary>
public sealed record AdventurePlanRendu(bool Ok, string? Raison, AdventurePlan? Plan, AdventurePrep? Prep);

/// <summary>Le sort d'un depot de version en stockage 2 : les detenteurs et le partage ouvert (<c>share.to</c>, poignees).</summary>
public sealed record AdventurePartage(IReadOnlyList<string> Holders, IReadOnlyList<string> Destinataires, string? Purpose);

using System.Text.Json.Serialization;

namespace RetroBat.Api.Adventure;

/// <summary>
/// NELFEPLAY ADVENTURE (CDC v1.0, 26/11/2026) : le modele que l'API echange avec le site. Le SITE est proprietaire des routes
/// et des donnees (CONTRAT.md du dossier temp\adventure) ; ces types suivent ce contrat, et tout ecart se regle la-bas avant
/// d'etre code ici. Les noms JSON sont ceux du contrat.
/// </summary>
public static class AdventureModes
{
    /// <summary>Ses participants seulement.</summary>
    public const string Exclusive = "exclusive";

    /// <summary>Tout le monde, en roulement.</summary>
    public const string Open = "open";
}

/// <summary>Pourquoi une version a ete prise.</summary>
public static class AdventureRaisons
{
    /// <summary>Fin de seance : l'etat pris avant de fermer le jeu.</summary>
    public const string Fin = "end";

    /// <summary>Toutes les 5 minutes, hors chargement.</summary>
    public const string Reguliere = "regular";

    /// <summary>Le jeu vient d'ecrire sa sauvegarde : le point le plus sur a reprendre.</summary>
    public const string SauvegardeDuJeu = "game_save";
}

/// <summary>Une aventure : une partie a plusieurs qui se reprend. La sauvegarde est celle de l'aventure, jamais d'un joueur.</summary>
public sealed record AdventureInfo
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>Le jeu du catalogue Adventure (<c>adventure/gba/kirby-amazing-mirror</c>).</summary>
    [JsonPropertyName("game")]
    public string Game { get; init; } = string.Empty;

    /// <summary>La cle de contenu (md5 de la ROM) : une aventure ne se rejoue que sur le meme contenu.</summary>
    [JsonPropertyName("content")]
    public string Content { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>Le coeur de l'aventure et la version (empreinte de sa dll) : un etat ne se recharge que dans le meme coeur.</summary>
    [JsonPropertyName("core")]
    public string? Core { get; init; }

    [JsonPropertyName("core_sha256")]
    public string? CoreSha256 { get; init; }

    /// <summary>Les places de l'aventure (1..N).</summary>
    [JsonPropertyName("seats")]
    public int Seats { get; init; }

    [JsonPropertyName("mode")]
    public string Mode { get; init; } = AdventureModes.Exclusive;

    [JsonPropertyName("creator")]
    public string? Creator { get; init; }

    /// <summary>
    /// LE PSEUDO D'AFFICHAGE DU CREATEUR (28/11) : <c>creator_pseudo</c> des listes du site (a ajouter, voir la carte) ou, a defaut, le
    /// <c>pseudo</c> du membre « creator » du detail. <see cref="Creator"/> n'est que sa poignee (parfois un code hexadecimal).
    /// </summary>
    public string? CreatorPseudo { get; init; }

    /// <summary>
    /// Les pseudos d'affichage des participants, dans l'ordre de <see cref="Participants"/> et de <see cref="Pseudos"/> (28/11) :
    /// <c>participant_pseudos</c> des listes du site, ou les <c>pseudo</c> des <c>members</c> du detail. Vide : le site ne les rend pas.
    /// </summary>
    public IReadOnlyList<string> NomsDesJoueurs { get; init; } = [];

    [JsonPropertyName("participants")]
    public IReadOnlyList<string> Participants { get; init; } = [];

    /// <summary>La gameroom MULTIPLAYER courante, quand une seance est ouverte.</summary>
    [JsonPropertyName("room")]
    public string? Room { get; init; }

    /// <summary>Le salon vocal DE L'AVENTURE (fourni par le site) : on reprend l'aventure, on retrouve le salon.</summary>
    [JsonPropertyName("lobby_id")]
    public string? LobbyId { get; init; }

    [JsonPropertyName("latest")]
    public AdventureVersion? Latest { get; init; }

    /// <summary>v2.2 : l'aventure d'origine quand celle-ci est une COPIE (pour « copie de X »), null sinon.</summary>
    public AdventureParente? Parent { get; init; }

    /// <summary>
    /// LA LANGUE DE L'AVENTURE (1.9.223) : celle de son depart a sa creation (« fr »), gardee a chaque reprise (une partie neuve a un
    /// autre nombre de joueurs repart dans la meme langue). Le site la rend s'il la garde (cle <c>language</c>) ; sinon la borne de
    /// l'hote la garde dans la copie locale (<see cref="AdventureStockage.Langue"/>).
    /// </summary>
    [JsonPropertyName("language")]
    public string? Language { get; init; }

    /// <summary>
    /// L'ETAT CHEZ LE SITE (27/11) : <c>draft</c> = brouillon (cree, jamais lance a deux joueurs au moins : invisible des listes), <c>active</c> =
    /// lancee au moins une fois avec les autres. Null : site d'avant (traitee comme active).
    /// </summary>
    [JsonPropertyName("state")]
    public string? State { get; init; }

    /// <summary>La date de la derniere partie (UTC), rendue par le site dans les listes ; null si le site ne la rend pas.</summary>
    [JsonPropertyName("last_played_at")]
    public DateTime? LastPlayedUtc { get; init; }

    /// <summary>Les pseudos des participants, par place, tels que le site les rend dans les listes.</summary>
    [JsonPropertyName("player_names")]
    public IReadOnlyList<string> Pseudos { get; init; } = [];

    /// <summary>La date de creation de l'aventure (UTC) : <c>created_at</c> du detail du site (le resume d'une liste ne la rend pas encore).</summary>
    public DateTime? CreatedUtc { get; init; }

    /// <summary>Le temps de jeu TOTAL de l'aventure, en secondes : <c>duration_s</c> du resume du site (le cumul), sinon celui de la derniere version. Null : inconnu.</summary>
    public long? TotalDurationS { get; init; }

    /// <summary>Le nombre de seances jouees : <c>sessions_count</c> (CHAMP A AJOUTER COTE SITE, voir la carte). Null : le site ne le rend pas, la fiche n'affiche rien.</summary>
    public int? SessionsCount { get; init; }

    /// <summary>La capture du dernier arret (empreinte) : <c>shot</c> du resume d'une liste du site, quand la derniere version ne la porte pas elle-meme.</summary>
    public string? ShotSha256 { get; init; }

    /// <summary>Le brouillon n'est pas une aventure pour le joueur : il n'apparait dans aucune liste.</summary>
    public bool EstUnBrouillon => string.Equals(State, "draft", StringComparison.OrdinalIgnoreCase);
}

public sealed record AdventurePlace
{
    [JsonPropertyName("seat")]
    public int Seat { get; init; }

    /// <summary>Le joueur qui tenait la place : sa poignee (celle de la gameroom), jamais un identifiant de compte ni un nom saisi.</summary>
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    /// <summary>
    /// v2.1 (heros) : la poignee du joueur dont ce joueur joue le heros (un remplacant dans une nouvelle branche) ; null : le sien. Sans effet pour un
    /// jeu sans heros.
    /// </summary>
    [JsonPropertyName("takes_over")]
    public string? TakesOver { get; init; }
}

/// <summary>
/// Une version : l'etat lie (tous les joueurs), la sauvegarde du jeu de la cartouche de l'aventure, une capture, qui tenait
/// chaque place. Les trois fichiers sont des objets par empreinte (comme les replays) : la version n'en porte que l'empreinte.
/// </summary>
public sealed record AdventureVersion
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("adventure")]
    public string Adventure { get; init; } = string.Empty;

    [JsonPropertyName("state_sha256")]
    public string? StateSha256 { get; init; }

    /// <summary>La sauvegarde du jeu de la cartouche de l'aventure : sert a repartir avec un autre nombre de joueurs.</summary>
    [JsonPropertyName("save_sha256")]
    public string? SaveSha256 { get; init; }

    [JsonPropertyName("shot_sha256")]
    public string? CaptureSha256 { get; init; }

    /// <summary>Le rang de la version dans l'aventure (1, 2, 3...), pose par le site.</summary>
    [JsonPropertyName("seq")]
    public int Seq { get; init; }

    /// <summary>
    /// La seance a laquelle appartient la version (CONTRAT.md §5, 26/11) : le site verifie alors l'hote de CETTE seance, meme si
    /// une autre s'est ouverte depuis, et accepte la version jusqu'a 24 h apres sa fermeture. Une version tardive de la file
    /// d'envoi en a besoin.
    /// </summary>
    [JsonPropertyName("session_id")]
    public string? SessionId { get; init; }

    /// <summary>La version dont la seance est partie : le site la demande a chaque depot (CONTRAT.md §5).</summary>
    [JsonPropertyName("base_seq")]
    public int? BaseSeq { get; init; }

    /// <summary>Le nombre de joueurs de l'etat : il ne se recharge qu'avec autant de consoles.</summary>
    [JsonPropertyName("players")]
    public int Players { get; init; }

    [JsonPropertyName("seats")]
    public IReadOnlyList<AdventurePlace> Seats { get; init; } = [];

    /// <summary>La duree jouee cumulee de l'aventure, en secondes.</summary>
    [JsonPropertyName("duration_s")]
    public long DurationS { get; init; }

    [JsonPropertyName("reason")]
    public string Reason { get; init; } = AdventureRaisons.Reguliere;

    /// <summary>
    /// LE NIVEAU OU LE MONDE (04/12, fiche de l'aventure) : un court texte DEJA LISIBLE (« Monde 3 : Moonlight Mansion », « Niveau 12 ») que la borne
    /// releve a la sauvegarde, jeu par jeu (lot suivant). Cle JSON <c>progress</c> de la derniere version. Null : inconnu, la fiche omet le champ.
    /// </summary>
    [JsonPropertyName("progress")]
    public string? Progress { get; init; }

    /// <summary>L'empreinte de la dll du coeur qui a pris l'etat.</summary>
    [JsonPropertyName("core_sha256")]
    public string? CoreSha256 { get; init; }

    [JsonPropertyName("created_utc")]
    public DateTime CreatedUtc { get; init; }

    /// <summary>
    /// STOCKAGE LOCAL ET PARTAGE (v2.1/v2.2, 03/12) : la version dont celle-ci part (<c>version_ref</c> du site). Une COPIE d'aventure reprend le meme
    /// <c>version_ref</c> que l'originale (v2.2) : aucun envoi cote borne.
    /// </summary>
    [JsonPropertyName("parent")]
    public string? ParentVersionId { get; init; }

    /// <summary>
    /// <c>local</c> : l'aventure est en stockage 2, les fichiers restent chez les bornes (le depot ne leur envoie que la version et ses empreintes).
    /// Null : stockage 1, les objets partent au site comme en 1.9.237.
    /// </summary>
    [JsonPropertyName("copy")]
    public string? Copy { get; init; }

    /// <summary>D'ou vient l'exemplaire local : <c>made</c> (pris par cette borne), <c>relay</c> (recu par le relais), <c>received</c> (recu par le coeur, Diablo), <c>twin</c> (etat propre d'un invite), <c>legacy</c> (objets herites du site).</summary>
    [JsonPropertyName("source")]
    public string? Source { get; init; }

    /// <summary>Pour une copie jumelle : la version de l'hote dont elle est la voisine, et l'ecart en secondes.</summary>
    [JsonPropertyName("twin_of")]
    public string? TwinOf { get; init; }

    [JsonPropertyName("delta_s")]
    public int? DeltaS { get; init; }

    public bool EstLocal => string.Equals(Copy, "local", StringComparison.Ordinal);

    /// <summary>Les empreintes des objets que cette version demande au site : etat, sauvegarde, capture.</summary>
    public IEnumerable<string> Objets() => ObjetsParGenre().Select(o => o.Sha);

    /// <summary>Chaque objet avec son genre (<see cref="AdventureObjets"/>) : le site borne leur taille selon lui.</summary>
    public IEnumerable<(string Sha, string Genre)> ObjetsParGenre()
    {
        if (!string.IsNullOrEmpty(StateSha256)) yield return (StateSha256!, AdventureObjets.Etat);
        if (!string.IsNullOrEmpty(SaveSha256)) yield return (SaveSha256!, AdventureObjets.Sauvegarde);
        if (!string.IsNullOrEmpty(CaptureSha256)) yield return (CaptureSha256!, AdventureObjets.Capture);
    }
}

/// <summary>
/// Ce que le site rend a l'ouverture d'une seance (CONTRAT.md §8) : la gameroom MULTIPLAYER (ou l'ouvreur est place), la derniere
/// version avec ses objets, le salon vocal de l'aventure.
/// </summary>
public sealed record AdventureSeance
{
    public bool Ok { get; init; }

    public string? Reason { get; init; }

    /// <summary>La seance etait deja ouverte : l'appelant la rejoint.</summary>
    public bool Attached { get; init; }

    public string? Session { get; init; }

    public string? Room { get; init; }

    /// <summary><c>state</c>, <c>fresh_save</c> ou <c>fresh</c>, pour le nombre de joueurs demande.</summary>
    public string? Resume { get; init; }

    public int? BaseSeq { get; init; }

    public AdventureVersion? Latest { get; init; }

    public bool VoiceSupported { get; init; }

    public string? LobbyId { get; init; }

    /// <summary>Le stockage de l'aventure rendu par le site (1 ou 2) ; null : site d'avant, comportement de la 1.9.237.</summary>
    public int? Storage { get; init; }

    /// <summary>Le plan (provisoire tant que la salle n'est pas complete) et la barriere de preparation, rendus a l'ouverture.</summary>
    public AdventurePlan? Plan { get; init; }

    public AdventurePrep? Prep { get; init; }
}

/// <summary>La derniere version, avec ce que le site conseille pour ce nombre de joueurs (CONTRAT.md §6).</summary>
public sealed record AdventureDerniere(AdventureVersion? Version, string Resume);

/// <summary>Mes aventures et les invitations en attente (CONTRAT.md §2).</summary>
public sealed record AdventureMesAventures(IReadOnlyList<AdventureInfo> Aventures, IReadOnlyList<AdventureInvitation> Invitations);

public sealed record AdventureInvitation(string Invitation, string Adventure, string? Game, string? Title, string? From);

/// <summary>Le sort d'un depot de version : parti, a refaire plus tard, ou refuse pour toujours (la borne n'insiste pas).</summary>
public sealed record AdventureDepot(bool Ok, bool Definitif, string? Raison)
{
    /// <summary>Stockage 2 : les detenteurs de la version et le partage que le depot ouvre (version <c>end</c> seulement). Null ailleurs.</summary>
    public AdventurePartage? Partage { get; init; }

    public static AdventureDepot Parti { get; } = new(true, false, null);

    public static AdventureDepot APlusTard(string? raison = null) => new(false, false, raison);

    /// <summary>
    /// Refus qui ne change pas en reessayant : la version ne part plus (elle reste dans la copie locale). <c>core_mismatch</c> :
    /// le coeur de la borne n'est pas celui de l'aventure ; <c>not_host</c> : ce compte n'etait pas l'hote (ou plus depuis 15 min).
    /// </summary>
    public static bool RaisonDefinitive(string? raison) => raison is "core_mismatch" or "not_host" or "not_member" or "not_found" or "bad_request" or "quota";
}

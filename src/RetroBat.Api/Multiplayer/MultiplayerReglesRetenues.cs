using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// UNE OPTION DE COEUR QUE L'API RETIENT ENTRE DEUX LANCEMENTS (decision du user du 01/12 : « l'API retient les regles »),
/// declaree par le catalogue d'un jeu (bloc <c>remember</c>) : la ou relire la valeur dans la memoire du coeur pendant la
/// rencontre, la garde qui la rend valable, ses bornes, et la valeur posee quand rien n'est retenu. Premier usage : Dune II
/// Multiplayer (<c>nelfelink_rules</c>, octet des regles de partie du bloc NLRS). Une API d'avant ignore le champ.
/// </summary>
public sealed record MultiplayerRemember
{
    /// <summary>La cle de l'option du coeur posee au lancement suivant.</summary>
    [JsonPropertyName("option")]
    public string Option { get; init; } = string.Empty;

    /// <summary>Absent : <c>READ_CORE_RAM</c> ; <c>core_map</c> : <c>READ_CORE_MEMORY</c> (carte du coeur).</summary>
    [JsonPropertyName("memory")]
    public string? Memory { get; init; }

    [JsonPropertyName("core_ram")]
    public string CoreRam { get; init; } = string.Empty;

    [JsonPropertyName("bytes")]
    public int Bytes { get; init; } = 1;

    [JsonPropertyName("order")]
    public string Order { get; init; } = "le";

    /// <summary>La lecture ne vaut que pendant que cet octet a cette valeur ; absent : toujours.</summary>
    [JsonPropertyName("guard")]
    public MultiplayerDuelGuard? Guard { get; init; }

    [JsonPropertyName("min")]
    public long Min { get; init; }

    [JsonPropertyName("max")]
    public long Max { get; init; } = 255;

    /// <summary>La valeur posee quand rien n'est retenu (<c>none</c> pour le coeur de Dune II).</summary>
    [JsonPropertyName("default")]
    public string Default { get; init; } = "none";

    [JsonIgnore]
    public bool ParLaCarteDuCoeur => string.Equals(Memory, MultiplayerChoice.CarteDuCoeur, StringComparison.Ordinal);

    [JsonIgnore]
    public long? Decalage => new MultiplayerDuelGuard { CoreRam = CoreRam }.Decalage;

    /// <summary>La valeur des octets lus (selon <see cref="Order"/>), ou null s'ils ne font pas <see cref="Bytes"/>.</summary>
    public long? Valeur(IReadOnlyList<int> octets) => new MultiplayerDuelGuard { Bytes = Bytes, Order = Order }.Valeur(octets);

    public bool DansLesBornes(long valeur) => valeur >= Min && valeur <= Max;

    /// <summary>Pourquoi cette entree est illisible, ou null si elle est saine. Pur.</summary>
    public string? Valider()
    {
        // La cle et la valeur partent telles quelles dans retroarch-core-options.cfg (cle = "valeur") : une cle d'option de
        // coeur (lettres, chiffres, _ - .) et une valeur sans guillemet ni caractere de controle, sinon la ligne casserait.
        if (string.IsNullOrWhiteSpace(Option) || !Option.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            || Option == MultiplayerOptionsRetenues.CleDeLaDate)
        {
            return "option sans nom lisible";
        }

        if (Memory is not null && !ParLaCarteDuCoeur)
        {
            return "memoire inconnue : " + Memory;
        }

        if (Decalage is null)
        {
            return "adresse illisible : " + CoreRam;
        }

        if (Bytes is < 1 or > 4 || Order is not ("le" or "be" or "68k"))
        {
            return "largeur ou ordre illisible";
        }

        if (Guard is { } garde && (garde.Decalage is null || garde.Bytes is < 1 or > 4))
        {
            return "garde illisible : " + garde.CoreRam;
        }

        if (Min > Max || Min < 0)
        {
            return "bornes incoherentes";
        }

        return string.IsNullOrWhiteSpace(Default) || Default.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '"')
            ? "valeur par defaut vide ou illisible"
            : null;
    }
}

/// <summary>Les regles retenues, calculs purs : quelles entrees sont saines, ce qu'une lecture vaut, ce que le lancement pose.</summary>
public static class MultiplayerReglesRetenues
{
    /// <summary>Les entrees saines du jeu : une entree illisible ecarte le seul bloc <c>remember</c> (jamais le jeu) ; sa raison est rendue.</summary>
    public static IReadOnlyList<MultiplayerRemember> Valides(MultiplayerGame jeu, out string? raison)
    {
        raison = null;
        if (jeu.Remember is not { Count: > 0 } liste)
        {
            return [];
        }

        foreach (var entree in liste)
        {
            var probleme = entree is null ? "entree vide" : entree.Valider();
            if (probleme is not null)
            {
                raison = probleme;
                return [];
            }
        }

        if (liste.Select(e => e.Option).Distinct(StringComparer.Ordinal).Count() != liste.Count)
        {
            raison = "option en double";
            return [];
        }

        return liste;
    }

    /// <summary>
    /// Ce que vaut une lecture : la valeur des octets si la garde (lue, null = pas lue) la permet AVANT ET APRES la lecture de
    /// la valeur, et si elle est dans les bornes, sinon null (rien n'est retenu). Les trois lectures sont trois commandes de
    /// RetroArch, donc trois images differentes : une garde relue seulement avant laisserait passer l'image ou le bloc se vide
    /// (retour au menu apres la fin, 0 a l'octet des regles) et retiendrait 0 a la place des vraies regles (relecture 1.9.233).
    /// </summary>
    public static long? ValeurARetenir(MultiplayerRemember regle, long? garde, IReadOnlyList<int>? octets, long? gardeApres)
    {
        if (regle.Guard is { } g && (garde is not { } lue || !g.Vaut(lue) || gardeApres is not { } relue || !g.Vaut(relue)))
        {
            return null;
        }

        return octets is not null && regle.Valeur(octets) is { } valeur && regle.DansLesBornes(valeur) ? valeur : null;
    }

    /// <summary>
    /// Les options a poser au lancement : pour chaque entree, la valeur retenue du jeu (relue dans les bornes), sinon la valeur
    /// par defaut. TOUJOURS posee, meme <c>none</c> : le fichier des options du coeur est global, la valeur d'un autre lancement
    /// ne doit pas y trainer. Pur (le fichier se lit par <paramref name="retenues"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, string> OptionsAPoser(MultiplayerGame jeu, MultiplayerOptionsRetenues retenues)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var regle in Valides(jeu, out _))
        {
            var gardee = retenues.Valeur(jeu.Id, regle.Option);
            options[regle.Option] = gardee is { } texte
                && long.TryParse(texte, NumberStyles.None, CultureInfo.InvariantCulture, out var valeur) && regle.DansLesBornes(valeur)
                    ? valeur.ToString(CultureInfo.InvariantCulture)
                    : regle.Default;
        }

        return options;
    }
}

/// <summary>
/// LE PETIT FICHIER DES OPTIONS RETENUES (<c>state\nelfeplay\multiplayer-options-retenues.json</c>), a part de
/// <c>multiplayer-choix.json</c> (envoye au site, autre nature) et jamais dans <c>appsettings</c> :
/// <c>{ "megadrive/dune2-multiplayer": { "nelfelink_rules": "79", "when": "2026-12-01T21:00:00Z" } }</c>, cle = <c>jeu.Id</c>.
/// Ecriture atomique (temporaire puis renommage). Rien n'en part au site.
/// </summary>
public sealed class MultiplayerOptionsRetenues
{
    public const string CleDeLaDate = "when";

    private readonly string _chemin;
    private readonly ILogger? _journal;
    private readonly object _verrou = new();

    public MultiplayerOptionsRetenues(string chemin, ILogger? journal = null)
    {
        _chemin = chemin;
        _journal = journal;
    }

    public static string CheminParDefaut => Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, "state", "nelfeplay", "multiplayer-options-retenues.json");

    /// <summary>La valeur gardee de l'option du jeu, ou null.</summary>
    public string? Valeur(string jeuId, string option)
    {
        lock (_verrou)
        {
            return option != CleDeLaDate && Lire().TryGetValue(jeuId, out var jeu) && jeu.TryGetValue(option, out var valeur) ? valeur : null;
        }
    }

    /// <summary>Garde la valeur ; faux (et rien d'ecrit) si elle est deja celle qui est gardee, ou si l'ecriture echoue.</summary>
    public bool Retenir(string jeuId, string option, string valeur, DateTime? quand = null)
    {
        lock (_verrou)
        {
            var tout = Lire();
            if (!tout.TryGetValue(jeuId, out var jeu))
            {
                jeu = new Dictionary<string, string>(StringComparer.Ordinal);
                tout[jeuId] = jeu;
            }

            if (jeu.TryGetValue(option, out var avant) && avant == valeur)
            {
                return false;
            }

            jeu[option] = valeur;
            jeu[CleDeLaDate] = (quand ?? DateTime.UtcNow).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_chemin)!);
                var temporaire = _chemin + ".tmp";
                File.WriteAllText(temporaire, JsonSerializer.Serialize(tout, new JsonSerializerOptions { WriteIndented = true }), new System.Text.UTF8Encoding(false));
                File.Move(temporaire, _chemin, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journal?.LogDebug(ex, "MULTIPLAYER : options retenues non gardees");
                return false;
            }
        }
    }

    private Dictionary<string, Dictionary<string, string>> Lire()
    {
        try
        {
            if (!File.Exists(_chemin))
            {
                return [];
            }

            // Un fichier abime peut porter un jeu a null ({"jeu": null}) : ecarte, sinon Valeur et Retenir tomberaient
            // (NullReferenceException) jusque dans le lancement.
            var lu = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>?>>(File.ReadAllText(_chemin));
            return lu is null
                ? []
                : lu.Where(paire => paire.Value is not null).ToDictionary(paire => paire.Key, paire => paire.Value!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}

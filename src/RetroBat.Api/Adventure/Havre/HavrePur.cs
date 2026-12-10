using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Un heros personnel du joueur, tel que le site le liste (<c>agent/heroes/list</c>).</summary>
public sealed record HeroDuJoueur(string Id, string Classe, string Nom, int Niveau, int Seq, bool Verrouille);

/// <summary>Un heros present dans le havre (<c>agent/haven/poll</c>) : ce que le coeur dessine en fantome et ce que le panneau liste.</summary>
public sealed record HeroPresent(string HeroId, string Nom, string Classe, int Niveau, int X, int Y, int Dir, bool Marche, string? Handle = null, string? Pseudo = null, int? Gfx = null, bool InviteLeJoueur = false, bool DansLeGroupe = false);

/// <summary>Un geste du joueur sur un fantome (<c>interact.json</c>) : inviter ou accepter l'invitation de ce heros.</summary>
public sealed record InteractionDuHavre(long T, string Action, string HeroId);

/// <summary>La position du heros local, lue dans <c>me.json</c> (coordonnees de tuile de la ville).</summary>
public sealed record MaPosition(long T, int X, int Y, int Dir, bool Marche, int? Gfx = null);

/// <summary>Le verrou d'un heros pris au site : jeton, generation et dates (UTC).</summary>
public sealed record VerrouDuHeros(string HeroId, string Jeton, long Generation, DateTime PrisLe, DateTime DernierBattementReussi, DateTime DernierEssai);

public enum SuiteDuVerrou
{
    Rien,
    Battre,
    /// <summary>Plus de battement reussi depuis trop longtemps : le site a pu rendre le verrou. Le depot de la sortie sera refuse.</summary>
    Perdu,
}

/// <summary>Ce que l'API fait du heros d'une seance d'aventure : le premier de sa classe nait, un heros connu devient une version de plus.</summary>
public enum DepotDuHeros
{
    Naissance,
    Version,
}

/// <summary>Les metadonnees du dernier <c>hero.out</c> (<c>hero.json</c> du coeur) : nom, classe, niveau et empreinte du fichier.</summary>
public sealed record HeroJson(string Nom, string Classe, int Niveau, string? Sha256, string? Raison, int? Experience = null, int? Or = null);

/// <summary>Un portail franchi par le chef du groupe (<c>portal.json</c>).</summary>
public sealed record PortailFranchi(long T, string Portail, int Niveau);

public enum SuiteDuPortail
{
    /// <summary>Rien : fichier illisible, deja traite, ou porte par quelqu'un qui n'est pas le chef.</summary>
    Rien,
    /// <summary>Le chef et son groupe (deux presents au moins) : tout le groupe part en aventure.</summary>
    Partir,
    /// <summary>Le chef est seul (aucun autre present) : l'expedition part en SOLO, un joueur (decision du user du 09/12 soir, <see cref="ExpeditionSoloPur"/>).</summary>
    PartirSeul,
    /// <summary>Un membre qui n'est pas le chef : le coeur dit deja « Waiting for your group... ».</summary>
    Attendre,
}

/// <summary>
/// LE HAVRE, CALCULS PURS (05/12, CONTRAT.md « Havre de Diablo »). Aucun disque ni reseau ici, sauf <see cref="EcrireAtomique"/> : tout ce qui se
/// teste sans coeur ni site (formes de <c>ghosts.json</c> et <c>me.json</c>, cadence du sondage, conduite du verrou, choix entre naissance et version,
/// decision du depart par un portail).
/// </summary>
public static class HavrePur
{
    public const int FantomesMax = 64;

    public static readonly TimeSpan Battement = TimeSpan.FromSeconds(60);

    /// <summary>Le site rend un verrou apres 5 minutes sans battement ; l'API le tient pour perdu un peu avant, pour ne pas jouer sur du vent.</summary>
    public static readonly TimeSpan ExpirationDuVerrou = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan PerteDuVerrou = TimeSpan.FromSeconds(280);

    /// <summary>Un fantome n'est plus montre quand le sondage ne reussit plus depuis ce temps (le fichier se vide).</summary>
    public static readonly TimeSpan PeremptionDesFantomes = TimeSpan.FromSeconds(10);

    public static readonly string[] Classes = ["warrior", "rogue", "sorcerer"];

    public static string? ClasseConnue(string? classe)
        => classe is null ? null : Classes.FirstOrDefault(c => string.Equals(c, classe.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Le nom d'un heros tel que le coeur le dessine : 15 caracteres latins de base au plus (comme <c>party::SanitizeName</c>), « ? » sinon.</summary>
    public static string NomAffichable(string? nom)
    {
        var propre = new string((nom ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || "_-.!'()[]".Contains(c)).Take(15).ToArray());
        return propre.Length == 0 ? "?" : propre;
    }

    /// <summary><c>ghosts.json</c> : <c>{"t":ms,"ghosts":[{id,name,class,level,x,y,dir,moving}]}</c>, 64 au plus, sans soi ni classe inconnue. Pur.</summary>
    public static string FantomesJson(long t, IEnumerable<HeroPresent> autres, string? moi)
    {
        var liste = new JsonArray();
        foreach (var h in autres)
        {
            if (liste.Count >= FantomesMax)
            {
                break;
            }

            if (string.Equals(h.HeroId, moi, StringComparison.Ordinal) || ClasseConnue(h.Classe) is not { } classe || string.IsNullOrEmpty(h.HeroId))
            {
                continue;
            }

            var fantome = new JsonObject
            {
                ["id"] = h.HeroId,
                ["name"] = NomAffichable(h.Nom),
                ["class"] = classe,
                ["level"] = Math.Clamp(h.Niveau, 0, 99),
                ["x"] = h.X,
                ["y"] = h.Y,
                ["dir"] = Math.Clamp(h.Dir, 0, 7),
                ["moving"] = h.Marche,
            };
            if (h.InviteLeJoueur)
            {
                fantome["invites_you"] = true;
            }

            if (h.DansLeGroupe)
            {
                fantome["in_group"] = true;
            }

            if (h.Gfx is { } gfx)
            {
                // L'apparence native (armure et arme) recopiee de me.json de l'autre borne ; absente : la tenue de base de la classe.
                fantome["gfx"] = Math.Clamp(gfx, 0, 255);
            }

            liste.Add(fantome);
        }

        return new JsonObject { ["t"] = t, ["ghosts"] = liste }.ToJsonString();
    }

    /// <summary><c>me.json</c> du coeur ; null s'il est illisible, incomplet ou hors bornes (la tuile d'une ville tient en 0..255).</summary>
    public static MaPosition? LirePosition(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || Entier(o["x"]) is not { } x || Entier(o["y"]) is not { } y)
            {
                return null;
            }

            if (x is < 0 or > 255 || y is < 0 or > 255)
            {
                return null;
            }

            var t = o["t"] is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
            var marche = o["moving"] is JsonValue m && m.TryGetValue<bool>(out var b) && b;
            return new MaPosition(t, x, y, Math.Clamp(Entier(o["dir"]) ?? 0, 0, 7), marche, Entier(o["gfx"]) is { } g and >= 0 and <= 255 ? g : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Entier(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>
    /// La cadence du sondage (2 a 4 fois par seconde) : 250 ms tant que le heros bouge, 500 ms au repos ; apres des echecs de suite, 1 s, 2 s, 4 s puis 8 s
    /// au plus (un site injoignable n'est pas martele). Pur.
    /// </summary>
    public static TimeSpan CadenceDuSondage(int echecsDeSuite, bool auRepos)
        => echecsDeSuite <= 0
            ? TimeSpan.FromMilliseconds(auRepos ? 500 : 250)
            : TimeSpan.FromSeconds(Math.Min(8, Math.Pow(2, Math.Min(echecsDeSuite - 1, 3))));

    /// <summary>La suite du verrou a cet instant : battre toutes les 60 s, le tenir pour perdu sans battement reussi depuis 280 s. Pur.</summary>
    public static SuiteDuVerrou ConduiteDuVerrou(VerrouDuHeros verrou, DateTime maintenant)
    {
        if (maintenant - verrou.DernierBattementReussi >= PerteDuVerrou)
        {
            return SuiteDuVerrou.Perdu;
        }

        return maintenant - verrou.DernierEssai >= Battement ? SuiteDuVerrou.Battre : SuiteDuVerrou.Rien;
    }

    /// <summary>Le heros joue en fin de seance : le premier de sa classe nait, sinon il devient la version suivante du heros qui existe. Pur.</summary>
    public static DepotDuHeros ChoixDuDepot(string classeJouee, IEnumerable<HeroDuJoueur> mesHeros)
        => mesHeros.Any(h => string.Equals(h.Classe, classeJouee, StringComparison.OrdinalIgnoreCase)) ? DepotDuHeros.Version : DepotDuHeros.Naissance;

    /// <summary>Le heros de cette classe, s'il existe (le seul : un heros par joueur et par classe). Pur.</summary>
    public static HeroDuJoueur? HerosDeLaClasse(string classe, IEnumerable<HeroDuJoueur> mesHeros)
        => mesHeros.FirstOrDefault(h => string.Equals(h.Classe, classe, StringComparison.OrdinalIgnoreCase));

    /// <summary><c>hero.json</c> du coeur (<c>{"t","export","reason","sha256","size","name","class","level",...}</c>) ; null s'il est illisible ou hors bornes. Pur.</summary>
    public static HeroJson? LireHeroJson(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o || ClasseConnue(o["class"] is JsonValue c && c.TryGetValue<string>(out var brute) ? brute : null) is not { } classe
                || Entier(o["level"]) is not { } niveau || niveau is < 1 or > 99)
            {
                return null;
            }

            string? Texte(string cle) => o[cle] is JsonValue v && v.TryGetValue<string>(out var t) ? t : null;
            return new HeroJson(Texte("name") ?? string.Empty, classe, niveau, Texte("sha256"), Texte("reason"), Entier(o["experience"]), Entier(o["gold"]));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary><c>interact.json</c> du coeur : <c>{"t","action":"invite|accept","hero_id"}</c> ; null s'il est illisible ou d'une autre action. Pur.</summary>
    public static InteractionDuHavre? LireInteraction(string? json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o || o["action"] is not JsonValue a || !a.TryGetValue<string>(out var action)
                || action is not ("invite" or "accept") || o["hero_id"] is not JsonValue h || !h.TryGetValue<string>(out var id) || id.Length == 0)
            {
                return null;
            }

            return new InteractionDuHavre(o["t"] is JsonValue v && v.TryGetValue<long>(out var t) ? t : 0, action, id);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Pose les reperes du coeur sur les fantomes : <c>invites_you</c> (le heros a invite le joueur : sa poignee est parmi celles des invitations recues) et
    /// <c>in_group</c> (sa poignee est parmi celles du groupe du havre, la salle d'aventure du joueur). Les poignees se comparent sans casse. Pur.
    /// </summary>
    public static IReadOnlyList<HeroPresent> Marquer(IEnumerable<HeroPresent> presents, IReadOnlySet<string>? invitants, IReadOnlySet<string>? groupe)
    {
        bool Dans(IReadOnlySet<string>? ensemble, string? poignee) => poignee is { Length: > 0 } && ensemble is not null && ensemble.Contains(poignee.ToLowerInvariant());
        return presents.Select(h => h with { InviteLeJoueur = Dans(invitants, h.Handle), DansLeGroupe = Dans(groupe, h.Handle) }).ToList();
    }

    /// <summary>La poignee d'un fantome (ensemble de poignees en minuscules). Pur.</summary>
    public static IReadOnlySet<string> Poignees(IEnumerable<string?> poignees)
        => poignees.Where(p => !string.IsNullOrEmpty(p)).Select(p => p!.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

    /// <summary><c>portal.json</c> : <c>{"t","portal":"cathedral|catacombs|caves|hell","level"}</c> ; null s'il est illisible. Pur.</summary>
    public static PortailFranchi? LirePortail(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || o["portal"] is not JsonValue p || !p.TryGetValue<string>(out var portail)
                || portail is not ("cathedral" or "catacombs" or "caves" or "hell"))
            {
                return null;
            }

            var t = o["t"] is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
            return new PortailFranchi(t, portail, Math.Clamp(Entier(o["level"]) ?? 1, 0, 24));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// LA DECISION D'UN PORTAIL (ajout du user, Guild Wars) : le chef d'un groupe forme dans le havre franchit un portail, tout le groupe part en aventure
    /// (A maintenu sur NEW ADVENTURE). Seul, le chef part en solo (un joueur) ; un membre attend (le coeur le dit deja). Un portail deja traite (meme <c>t</c>)
    /// ne repart pas. Pur.
    /// </summary>
    public static SuiteDuPortail DecisionDuPortail(PortailFranchi? portail, long dernierPortailTraite, bool estChef, bool dansUnGroupe, int presents)
    {
        if (portail is null || portail.T == dernierPortailTraite && portail.T != 0)
        {
            return SuiteDuPortail.Rien;
        }

        if (!dansUnGroupe)
        {
            return estChef || presents <= 1 ? SuiteDuPortail.PartirSeul : SuiteDuPortail.Rien;
        }

        if (!estChef)
        {
            return SuiteDuPortail.Attendre;
        }

        return presents >= 2 ? SuiteDuPortail.Partir : SuiteDuPortail.PartirSeul;
    }

    /// <summary>Ecrit un fichier d'echange d'un coup : fichier temporaire puis renommage (le coeur ne lit jamais un fichier a moitie ecrit). Pur de tout autre effet.</summary>
    public static void EcrireAtomique(string chemin, byte[] octets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        var temporaire = chemin + ".nelfeplay-tmp";
        File.WriteAllBytes(temporaire, octets);
        File.Move(temporaire, chemin, overwrite: true);
    }

    public static void EcrireAtomique(string chemin, string texte) => EcrireAtomique(chemin, new UTF8Encoding(false).GetBytes(texte));

    /// <summary>Le <c>player.ini</c> du havre : l'identite stable du joueur et le nom du heros a afficher. Pur.</summary>
    public static string PlayerIni(string? poignee, string nomDuHeros)
        => RetroBat.Api.Multiplayer.MultiplayerIdentiteDuJoueur.Contenu(poignee, nomDuHeros);

    public static string Hex(byte[] octets) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(octets)).ToLowerInvariant();
}

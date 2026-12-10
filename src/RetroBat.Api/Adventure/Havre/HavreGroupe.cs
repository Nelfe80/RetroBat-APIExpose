using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Une reponse brute du site : le corps JSON tel quel (les routes du groupe et du chat rendent des objets que l'API ne type pas).</summary>
public sealed record ReponseBrute(bool Ok, string? Raison, JsonObject Corps)
{
    public static ReponseBrute Hors() => new(false, "offline", []);
}

/// <summary>Une commande du coeur (<c>party_cmd.json</c>, <c>vote_cmd.json</c>, <c>chat_out.json</c>) : numero de sequence, nom, arguments (l'objet entier de la commande).</summary>
public sealed record CommandeDuCoeur(long Seq, string Cmd, JsonObject Args);

/// <summary>Le groupe tel que la salle d'aventure du joueur le dit (rempli par le panneau MULTIPLAYER, lu par la session du groupe).</summary>
public sealed record InstantaneDuGroupe(string Salle, string? ChefHandle, int Max, IReadOnlyList<MembreDuGroupe> Membres, IReadOnlyList<InvitationRecue> Invitations);

public sealed record MembreDuGroupe(string Handle, string Pseudo, bool Present, bool Moi);

public sealed record InvitationRecue(string Id, string DeHandle, string DePseudo, int Joueurs, string? Lieu);

/// <summary>
/// LE GROUPE ET LE CHAT DU HAVRE, calculs PURS (<c>CONTRAT_GROUPE_HAVRE.md</c> §3) : lecture des commandes du coeur, formes de <c>party.json</c>, <c>vote.json</c>,
/// <c>chat_in.json</c>, <c>inspect.json</c>, debit du chat, validite des invitations, decision du depart. Aucun disque, aucun site.
/// </summary>
public static class HavreGroupePur
{
    public const int ValiditeInvitationS = 30;
    public const int CommandesMax = 16;
    public const int MessagesMax = 60;
    public const int TexteMax = 200;
    public const int DebitMessages = 5;
    public const int DebitFenetreMs = 5000;
    public const int GroupeMax = 4;

    private static readonly string[] CanauxDire = ["zone", "party", "private"];

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;

    /// <summary>Les commandes dont le numero depasse <paramref name="dernierSeq"/>, dans l'ordre ; les 16 dernieres du fichier au plus. Un fichier illisible rend rien.</summary>
    public static IReadOnlyList<CommandeDuCoeur> LireCommandes(string? json, long dernierSeq)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json) || JsonNode.Parse(json) is not JsonObject o || o["cmds"] is not JsonArray liste)
            {
                return [];
            }

            return liste.OfType<JsonObject>()
                .Select(c => new CommandeDuCoeur(Long(c["seq"]), Texte(c["cmd"]) ?? string.Empty, c))
                .Where(c => c.Seq > dernierSeq && c.Cmd.Length is > 0 and <= 20)
                .OrderBy(c => c.Seq)
                .TakeLast(CommandesMax)
                .ToList();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>Un identifiant de heros du site (32 hexadecimaux) ; faux sinon.</summary>
    public static bool HerosValide(string? id) => id is { Length: 32 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>Le lieu du havre pour la diffusion de la zone : minuscules, chiffres, <c>_</c>, 24 caracteres ; la ville si le coeur n'en dit pas.</summary>
    public static string Zone(string? lieu)
    {
        var propre = new string((lieu ?? string.Empty).Trim().ToLowerInvariant().Where(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_').Take(24).ToArray());
        return propre.Length == 0 ? "town" : propre;
    }

    /// <summary>Le lieu lu dans <c>me.json</c> (<c>place</c>) ; null s'il manque.</summary>
    public static string? LieuDe(string? meJson)
    {
        try
        {
            return string.IsNullOrWhiteSpace(meJson) || JsonNode.Parse(meJson) is not JsonObject o ? null : Texte(o["place"]);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Le debit est-il depasse ? <paramref name="envois"/> = les dates (ms) des envois recents ; les trop vieux sont retires.</summary>
    public static bool DebitDepasse(Queue<long> envois, long maintenantMs)
    {
        while (envois.Count > 0 && maintenantMs - envois.Peek() >= DebitFenetreMs)
        {
            envois.Dequeue();
        }

        return envois.Count >= DebitMessages;
    }

    public static bool CanalDeParole(string? canal) => canal is not null && CanauxDire.Contains(canal);

    /// <summary>Texte envoye : controles retires, espaces repliees, 200 caracteres au plus ; vide si rien ne reste.</summary>
    public static string NettoyerLeTexte(string? texte)
    {
        var sb = new System.Text.StringBuilder();
        var espace = false;
        foreach (var c in (texte ?? string.Empty).Trim())
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                espace = sb.Length > 0;
                continue;
            }

            if (espace)
            {
                sb.Append(' ');
                espace = false;
            }

            sb.Append(c);
        }

        return sb.Length > TexteMax ? sb.ToString(0, TexteMax) : sb.ToString();
    }

    /// <summary>La cle de texte de la ligne d'etat du vocal (le coeur compose lui-meme « VOCAL : GROUPE - MICRO COUPE » a partir de <c>channel</c> et <c>mic</c>).</summary>
    public static string CleDuVocal(string canal, bool micro) => "haven.chat.voice." + (canal is "party" or "zone" ? canal + (micro ? "_live" : "_muted") : "off");

    /// <summary><c>chat_in.json</c> : les 60 derniers messages visibles, la ligne du vocal, les heros masques, le filtre.</summary>
    public static string ChatEntrant(long rev, long t, IEnumerable<JsonObject> messages, string canalVocal, bool micro, IEnumerable<string> masques, bool filtre)
    {
        var liste = new JsonArray();
        foreach (var m in messages.TakeLast(MessagesMax))
        {
            liste.Add(JsonNode.Parse(m.ToJsonString()));
        }

        return new JsonObject
        {
            ["v"] = 1,
            ["rev"] = rev,
            ["t"] = t,
            ["messages"] = liste,
            ["voice"] = new JsonObject { ["channel"] = canalVocal, ["mic"] = micro ? "on" : "off", ["label_key"] = CleDuVocal(canalVocal, micro) },
            ["muted"] = new JsonArray(masques.Select(h => (JsonNode?) JsonValue.Create(h)).ToArray()),
            ["filter"] = filtre,
        }.ToJsonString();
    }

    /// <summary>Un message systeme local (resultat d'une commande refusee, par exemple) au format des messages du chat.</summary>
    public static JsonObject MessageSysteme(string id, string cleDeTexte, long ts)
        => new() { ["id"] = id, ["ch"] = "system", ["text"] = cleDeTexte, ["ts"] = ts, ["mine"] = false };

    /// <summary>Une invitation recue est-elle perimee (30 s apres sa premiere vue par la borne) ?</summary>
    public static bool InvitationExpiree(long vueLeMs, long maintenantMs) => maintenantMs - vueLeMs >= ValiditeInvitationS * 1000L;

    /// <summary>
    /// <c>party.json</c>. <paramref name="presents"/> = les heros du havre (le site, deja marques) ; <paramref name="moi"/> = le heros de cette borne.
    /// Un membre qui n'est pas dans le havre est rendu sans <c>hero_id</c> (<c>present:false</c>).
    /// </summary>
    public static string Groupe(long rev, long t, HeroDuJoueur moi, string? place, InstantaneDuGroupe? groupe, IReadOnlyList<HeroPresent> presents, JsonObject? expedition,
        JsonObject? dernierResultat, long maintenantMs, IReadOnlyDictionary<string, long> vues)
    {
        JsonNode? party = null;
        if (groupe is not null)
        {
            string? chef = null;
            var membres = new JsonArray();
            foreach (var m in groupe.Membres.OrderByDescending(x => string.Equals(x.Handle, groupe.ChefHandle, StringComparison.OrdinalIgnoreCase)))
            {
                var present = m.Moi ? null : presents.FirstOrDefault(p => string.Equals(p.Handle, m.Handle, StringComparison.OrdinalIgnoreCase));
                var estChef = string.Equals(m.Handle, groupe.ChefHandle, StringComparison.OrdinalIgnoreCase);
                var id = m.Moi ? moi.Id : present?.HeroId ?? string.Empty;
                if (estChef)
                {
                    chef = id;
                }

                membres.Add(new JsonObject
                {
                    ["hero_id"] = id,
                    ["name"] = m.Moi ? moi.Nom : present?.Nom ?? m.Pseudo,
                    ["class"] = m.Moi ? moi.Classe : present?.Classe ?? string.Empty,
                    ["level"] = m.Moi ? moi.Niveau : present?.Niveau ?? 0,
                    ["leader"] = estChef,
                    ["present"] = m.Moi || present is not null,
                    ["you"] = m.Moi,
                    ["place"] = m.Moi ? place ?? "town" : string.Empty,
                    ["ready"] = ReponseDe(expedition, id),
                });
            }

            party = new JsonObject
            {
                ["id"] = groupe.Salle,
                ["size"] = groupe.Membres.Count,
                ["max"] = Math.Min(groupe.Max <= 0 ? GroupeMax : groupe.Max, GroupeMax),
                ["you"] = moi.Id,
                ["leader"] = chef,
                ["you_leader"] = chef is not null && chef == moi.Id,
                ["members"] = membres,
            };
        }

        var invites = new JsonArray();
        foreach (var i in (groupe?.Invitations ?? []).Take(3))
        {
            var fantome = presents.FirstOrDefault(p => string.Equals(p.Handle, i.DeHandle, StringComparison.OrdinalIgnoreCase));
            var vue = vues.TryGetValue(i.Id, out var v) ? v : maintenantMs;
            var invite = new JsonObject
            {
                ["id"] = i.Id,
                ["from_hero_id"] = fantome?.HeroId ?? string.Empty,
                ["from_name"] = fantome?.Nom ?? i.DePseudo,
                ["from_class"] = fantome?.Classe ?? string.Empty,
                ["party_size"] = i.Joueurs,
                ["max"] = GroupeMax,
                ["label_key"] = "haven.party.invite_to",
                ["expires_ms"] = vue + ValiditeInvitationS * 1000L,
            };
            if (i.Lieu is { Length: > 0 })
            {
                invite["label_arg"] = i.Lieu;
            }

            invites.Add(invite);
        }

        var racine = new JsonObject { ["v"] = 1, ["rev"] = rev, ["t"] = t, ["party"] = party, ["invites"] = invites };
        if (expedition is not null)
        {
            racine["expedition"] = JsonNode.Parse(expedition.ToJsonString());
        }

        if (dernierResultat is not null)
        {
            racine["last_result"] = JsonNode.Parse(dernierResultat.ToJsonString());
        }

        return racine.ToJsonString();
    }

    private static string ReponseDe(JsonObject? expedition, string hero)
        => expedition?["answers"] is JsonObject a && hero.Length > 0 && Texte(a[hero]) is { } r ? r : "unset";

    /// <summary><c>vote.json</c> : l'objet <c>vote</c> rendu par le site avec <c>you_leader</c> et la reponse du joueur (<c>mine</c> sur chaque option).</summary>
    public static string Vote(long rev, long t, JsonObject? voteDuSite, string moi, bool chef)
    {
        JsonNode? vote = null;
        if (voteDuSite is not null)
        {
            var copie = (JsonObject) JsonNode.Parse(voteDuSite.ToJsonString())!;
            var maReponse = copie["voters"] is JsonArray voteurs
                ? voteurs.OfType<JsonObject>().FirstOrDefault(v => Texte(v["hero_id"]) == moi) is { } mien ? Texte(mien["option"]) : null
                : null;
            if (copie["options"] is JsonArray options)
            {
                foreach (var o in options.OfType<JsonObject>())
                {
                    o["mine"] = maReponse is not null && Texte(o["key"]) == maReponse;
                }
            }

            copie["you_leader"] = chef;
            vote = copie;
        }

        return new JsonObject { ["v"] = 1, ["rev"] = rev, ["t"] = t, ["vote"] = vote }.ToJsonString();
    }

    /// <summary><c>inspect.json</c> : la fiche d'un voisin (pas d'equipement dans cette version).</summary>
    public static string Fiche(long t, HeroPresent h, bool dansLeGroupe)
        => new JsonObject { ["t"] = t, ["hero_id"] = h.HeroId, ["name"] = h.Nom, ["class"] = h.Classe, ["level"] = h.Niveau, ["pseudo"] = h.Pseudo ?? string.Empty, ["in_party"] = dansLeGroupe }.ToJsonString();

    /// <summary>La commande de groupe est-elle de celles que la salle d'aventure existante traite (le panneau MULTIPLAYER) ?</summary>
    public static bool EstUneCommandeDeSalle(string cmd) => cmd is "invite" or "accept" or "decline" or "leave";

    /// <summary>L'operation du site pour une commande d'expedition, de vote, d'exclusion ou de promotion ; null sinon.</summary>
    public static string? OperationDuSite(string cmd) => cmd switch
    {
        "choose" => "choose",
        "unchoose" => "unchoose",
        "answer" => "answer",
        "launch" => "launch",
        "kick" => "kick",
        "promote" => "promote",
        "open" => "vote_open",
        "confirm" => "vote_confirm",
        "cancel" => "vote_cancel",
        _ => null,
    };

    /// <summary>Ecart A : <c>portal.json</c> ne part que sans groupe (party null) ; avec un groupe, meme d'un seul, le chef passe par <c>choose</c> puis <c>launch</c>.</summary>
    public static bool PortailDirectAutorise(InstantaneDuGroupe? groupe) => groupe is null;

    /// <summary>L'etage de depart d'une porte (<c>portal_N</c> : N) ; 0 pour une galerie de quete (pas encore partable) ou une porte inconnue ; -1 si la porte n'existe pas.</summary>
    public static int EtageDeLaPorte(string? porte)
        => porte is { Length: > 7 } && porte.StartsWith("portal_", StringComparison.Ordinal) && int.TryParse(porte.AsSpan(7), out var n) && HerosDAventurePur.EtagesDeDepart.Contains(n)
            ? n
            : porte is "gillian" or "fleshdoom" ? 0 : -1;

    /// <summary>
    /// LE DEPART DU GROUPE (ecart A tranche le 10/12) : avec un groupe (meme d'un seul), marcher sur un portail n'ecrit plus <c>portal.json</c> ; le chef <c>launch</c> apres
    /// <c>choose</c>, et c'est l'API qui enchaine. Le site a deja controle les niveaux et les reponses ; ici on ne decide que du depart : le site dit <c>launching</c>,
    /// la porte est un portail partable. Les membres qui ont repondu non sont a exclure avant le depart. Rend la liste des heros a exclure, ou null si le depart n'a pas lieu.
    /// </summary>
    public static IReadOnlyList<string>? DepartDuGroupe(JsonObject? expedition, out int etage)
    {
        etage = 0;
        if (expedition is null || Texte(expedition["state"]) != "launching" || EtageDeLaPorte(Texte(expedition["door"])) is not (> 0 and var n))
        {
            return null;
        }

        etage = n;
        return expedition["answers"] is JsonObject a ? a.Where(p => Texte(p.Value) == "no").Select(p => p.Key).ToList() : [];
    }
}

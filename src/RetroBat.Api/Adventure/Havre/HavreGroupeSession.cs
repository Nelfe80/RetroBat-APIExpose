using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Ce que le panneau MULTIPLAYER fournit a la session du groupe (la salle d'aventure existante fait le groupe : l'API n'en ouvre pas un second).</summary>
public sealed class HavreGroupeContexte
{
    /// <summary>Le groupe du joueur d'apres sa salle d'aventure du jeu du havre ; null hors groupe.</summary>
    public Func<InstantaneDuGroupe?> Instantane { get; set; } = () => null;

    /// <summary>Inviter, accepter, refuser, quitter : la salle existante (invitations ciblees 1.9.241) ; rend un refus (raison) ou null.</summary>
    public Func<CommandeDuCoeur, IReadOnlyList<HeroPresent>, Task<string?>> CommandeDeSalle { get; set; } = (_, _) => Task.FromResult<string?>("offline");

    /// <summary>Le depart du groupe a l'etage du portail (<c>PartirAsync</c> du panneau : le havre se ferme, la salle d'aventure compte a rebours).</summary>
    public Func<int, Task> Partir { get; set; } = _ => Task.CompletedTask;

    /// <summary>Le vocal courant : canal (<c>zone</c>, <c>party</c>, <c>off</c>) et micro ouvert. Absent : <c>zone</c>, micro coupe.</summary>
    public Func<(string Canal, bool Micro)>? Vocal { get; set; }
}

/// <summary>
/// LA SESSION DU GROUPE ET DU CHAT D'UN HAVRE EN COURS (<c>CONTRAT_GROUPE_HAVRE.md</c>) : une par entree au havre, tournee a chaque tour de <see cref="HavreService"/>.
/// Elle lit <c>party_cmd.json</c>, <c>vote_cmd.json</c>, <c>chat_out.json</c> ; relaie au site (<c>haven/party/*</c>, <c>haven/chat/*</c>) ; ecrit <c>party.json</c>,
/// <c>vote.json</c>, <c>chat_in.json</c>, <c>inspect.json</c>. Jamais bloquante : un site muet laisse l'etat local.
/// </summary>
public sealed class HavreGroupeSession
{
    private static readonly TimeSpan PeriodeDuSite = TimeSpan.FromMilliseconds(1500);

    private readonly IHavreSite _site;
    private readonly HavreChemins _chemins;
    private readonly string _univers;
    private readonly HeroDuJoueur _moi;
    private readonly HavreGroupeContexte _contexte;
    private readonly ILogger? _journal;
    private readonly string _fichierDesReglages;
    private readonly Queue<long> _envois = new();
    private readonly List<JsonObject> _messages = [];
    private readonly HashSet<string> _masques;
    private readonly Dictionary<string, long> _invitationsVues = new(StringComparer.Ordinal);
    private readonly HashSet<string> _invitationsDeclinees = new(StringComparer.Ordinal);
    private bool _filtre = true;
    private long _seqGroupe;
    private long _seqVote;
    private long _seqChat;
    private long _dernierMessage;
    private long _revChat;
    private long _revGroupe;
    private long _revVote;
    private long _systeme;
    private DateTime _dernierSite = DateTime.MinValue;
    private string? _dernierChat;
    private string? _dernierGroupe;
    private string? _dernierVote;
    private JsonObject? _expedition;
    private JsonObject? _vote;
    private JsonObject? _dernierResultat;
    private string _zone = "town";
    private string? _salleDuSite;
    private bool _depart;

    public HavreGroupeSession(IHavreSite site, HavreChemins chemins, string univers, HeroDuJoueur moi, string? poignee, HavreGroupeContexte contexte, string racine, ILogger? journal = null)
    {
        _site = site;
        _chemins = chemins;
        _univers = univers;
        _moi = moi;
        _contexte = contexte;
        _journal = journal;
        _fichierDesReglages = Path.Combine(racine, "state", "nelfeplay", "haven", univers, "chat", Multiplayer.MultiplayerIdentiteDuJoueur.NomDeDossier((poignee ?? "joueur").ToLowerInvariant()) + ".json");
        _masques = new HashSet<string>(StringComparer.Ordinal);
        ChargerLesReglages();
    }

    private string Fichier(string nom) => Path.Combine(_chemins.Echange, nom);

    public JsonObject? Expedition => _expedition;

    private static long Ms(DateTime t) => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    private static string? Lire(string chemin)
    {
        try
        {
            return File.Exists(chemin) ? File.ReadAllText(chemin) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void ChargerLesReglages()
    {
        try
        {
            if (Lire(_fichierDesReglages) is { } texte && JsonNode.Parse(texte) is JsonObject o)
            {
                _filtre = o["filter"] is not JsonValue f || !f.TryGetValue<bool>(out var b) || b;
                foreach (var h in (o["muted"] as JsonArray)?.OfType<JsonValue>() ?? [])
                {
                    if (h.TryGetValue<string>(out var id) && HavreGroupePur.HerosValide(id) && _masques.Count < 64)
                    {
                        _masques.Add(id);
                    }
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
    }

    private void SauverLesReglages()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_fichierDesReglages)!);
            HavrePur.EcrireAtomique(_fichierDesReglages, new JsonObject { ["filter"] = _filtre, ["muted"] = new JsonArray(_masques.OrderBy(x => x, StringComparer.Ordinal).Select(x => (JsonNode?) JsonValue.Create(x)).ToArray()) }.ToJsonString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogDebug(ex, "HAVRE : reglages du chat non ecrits");
        }
    }

    private void Systeme(string cle, long maintenant)
    {
        _messages.Add(HavreGroupePur.MessageSysteme("c_s" + ++_systeme, cle, maintenant));
        if (_messages.Count > HavreGroupePur.MessagesMax * 2)
        {
            _messages.RemoveRange(0, _messages.Count - HavreGroupePur.MessagesMax);
        }
    }

    private void Resultat(CommandeDuCoeur c, string? refus, long maintenant)
    {
        _dernierResultat = new JsonObject { ["seq"] = c.Seq, ["cmd"] = c.Cmd, ["ok"] = refus is null };
        if (refus is not null)
        {
            _dernierResultat["reason"] = refus;
            Systeme("haven.party.result." + refus, maintenant);
        }
    }

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Un tour : les commandes du coeur, le sondage du site (toutes les 1,5 s), les fichiers a ecrire.</summary>
    public async Task TournerAsync(DateTime maintenant, IReadOnlyList<HeroPresent> presents, CancellationToken ct)
    {
        var ms = Ms(maintenant);
        var instantane = _contexte.Instantane();
        _zone = HavreGroupePur.Zone(HavreGroupePur.LieuDe(Lire(_chemins.Moi)));

        // Les invitations recues : vues une premiere fois, declinees a 30 s (le coeur le fait aussi : un seul des deux suffit, le site ignore le second).
        foreach (var i in instantane?.Invitations ?? [])
        {
            _invitationsVues.TryAdd(i.Id, ms);
            if (HavreGroupePur.InvitationExpiree(_invitationsVues[i.Id], ms) && _invitationsDeclinees.Add(i.Id))
            {
                _ = await _contexte.CommandeDeSalle(new CommandeDuCoeur(0, "decline", new JsonObject { ["cmd"] = "decline", ["id"] = i.Id }), presents).ConfigureAwait(false);
            }
        }

        foreach (var c in HavreGroupePur.LireCommandes(Lire(Fichier("chat_out.json")), _seqChat))
        {
            _seqChat = c.Seq;
            await TraiterLeChatAsync(c, instantane, ms, ct).ConfigureAwait(false);
        }

        foreach (var c in HavreGroupePur.LireCommandes(Lire(Fichier("party_cmd.json")), _seqGroupe))
        {
            _seqGroupe = c.Seq;
            await TraiterLeGroupeAsync(c, instantane, presents, ms, ct).ConfigureAwait(false);
        }

        foreach (var c in HavreGroupePur.LireCommandes(Lire(Fichier("vote_cmd.json")), _seqVote))
        {
            _seqVote = c.Seq;
            await TraiterLeVoteAsync(c, instantane, ms, ct).ConfigureAwait(false);
        }

        if (maintenant - _dernierSite >= PeriodeDuSite)
        {
            _dernierSite = maintenant;
            await SonderLeSiteAsync(instantane, ms, ct).ConfigureAwait(false);
        }

        // Les fichiers, seulement s'ils changent (le coeur ne traite qu'un `rev` neuf).
        var chat = HavreGroupePur.ChatEntrant(0, 0, VisiblesDuChat(), Vocal().Canal, Vocal().Micro, _masques, _filtre);
        if (chat != _dernierChat)
        {
            _dernierChat = chat;
            _revChat++;
            HavrePur.EcrireAtomique(Fichier("chat_in.json"), HavreGroupePur.ChatEntrant(_revChat, ms, VisiblesDuChat(), Vocal().Canal, Vocal().Micro, _masques, _filtre));
        }

        var place = _zone;
        var party = HavreGroupePur.Groupe(0, 0, _moi, place, instantane, presents, _expedition, _dernierResultat, ms, _invitationsVues);
        // Le rev et le t ne comptent pas dans la comparaison : seul le contenu.
        var empreinte = party.Replace(ms.ToString(), string.Empty, StringComparison.Ordinal);
        if (empreinte != _dernierGroupe)
        {
            _dernierGroupe = empreinte;
            _revGroupe++;
            HavrePur.EcrireAtomique(Fichier("party.json"), HavreGroupePur.Groupe(_revGroupe, ms, _moi, place, instantane, presents, _expedition, _dernierResultat, ms, _invitationsVues));
        }

        var chefMoi = EstChef(instantane);
        var vote = HavreGroupePur.Vote(0, 0, _vote, _moi.Id, chefMoi);
        if (vote != _dernierVote)
        {
            _dernierVote = vote;
            _revVote++;
            HavrePur.EcrireAtomique(Fichier("vote.json"), HavreGroupePur.Vote(_revVote, ms, _vote, _moi.Id, chefMoi));
        }

        await DemarrerLExpeditionAsync(instantane, ms, ct).ConfigureAwait(false);
    }

    private (string Canal, bool Micro) Vocal() => _contexte.Vocal?.Invoke() ?? ("zone", false);

    private IEnumerable<JsonObject> VisiblesDuChat() => _messages.Where(m => m["mine"] is JsonValue v && v.TryGetValue<bool>(out var mien) && mien
        || Texte(m["from_hero_id"]) is not { } h || !_masques.Contains(h)).TakeLast(HavreGroupePur.MessagesMax);

    private bool EstChef(InstantaneDuGroupe? g)
        => g?.Membres.FirstOrDefault(m => m.Moi) is { } moi && string.Equals(moi.Handle, g.ChefHandle, StringComparison.OrdinalIgnoreCase);

    private async Task TraiterLeChatAsync(CommandeDuCoeur c, InstantaneDuGroupe? groupe, long ms, CancellationToken ct)
    {
        switch (c.Cmd)
        {
            case "say":
                var canal = Texte(c.Args["ch"]);
                var texte = HavreGroupePur.NettoyerLeTexte(Texte(c.Args["text"]));
                if (!HavreGroupePur.CanalDeParole(canal) || texte.Length == 0)
                {
                    return;
                }

                if (HavreGroupePur.DebitDepasse(_envois, ms))
                {
                    Systeme("haven.chat.result.rate_limited", ms);
                    return;
                }

                _envois.Enqueue(ms);
                var corps = new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["ch"] = canal, ["text"] = texte, ["zone"] = _zone };
                if (canal == "party")
                {
                    corps["room"] = groupe?.Salle;
                }
                else if (canal == "private")
                {
                    var cible = Texte(c.Args["to"]);
                    if (!HavreGroupePur.HerosValide(cible))
                    {
                        Systeme("haven.party.result.unknown_target", ms);
                        return;
                    }

                    corps["to"] = cible;
                }

                var reponse = await _site.AppelerLeSiteAsync("haven/chat/send", corps, ct).ConfigureAwait(false);
                if (!reponse.Ok)
                {
                    Systeme("haven.party.result." + (reponse.Raison ?? "offline"), ms);
                }
                else
                {
                    _dernierSite = DateTime.MinValue;   // relire tout de suite : le message revient dans la liste
                }

                break;
            case "mute" or "unmute":
                if (Texte(c.Args["hero_id"]) is { } h && HavreGroupePur.HerosValide(h))
                {
                    _ = c.Cmd == "mute" ? _masques.Count < 64 && _masques.Add(h) : _masques.Remove(h);
                    SauverLesReglages();
                }

                break;
            case "filter":
                _filtre = c.Args["on"] is not JsonValue f || !f.TryGetValue<bool>(out var on) || on;
                SauverLesReglages();
                break;
            case "report":
                var message = Texte(c.Args["id"]);
                var raison = Texte(c.Args["reason"]) ?? "other";
                if (message is { Length: > 0 })
                {
                    var r = await _site.AppelerLeSiteAsync("haven/chat/report", new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["message_id"] = message, ["reason"] = raison }, ct).ConfigureAwait(false);
                    Systeme(r.Ok ? "haven.chat.result.reported" : "haven.party.result." + (r.Raison ?? "offline"), ms);
                }

                break;
        }
    }

    private async Task TraiterLeGroupeAsync(CommandeDuCoeur c, InstantaneDuGroupe? groupe, IReadOnlyList<HeroPresent> presents, long ms, CancellationToken ct)
    {
        if (HavreGroupePur.EstUneCommandeDeSalle(c.Cmd))
        {
            Resultat(c, await _contexte.CommandeDeSalle(c, presents).ConfigureAwait(false), ms);
            return;
        }

        if (c.Cmd == "inspect")
        {
            if (presents.FirstOrDefault(p => p.HeroId == Texte(c.Args["hero_id"])) is { } h)
            {
                HavrePur.EcrireAtomique(Fichier("inspect.json"), HavreGroupePur.Fiche(ms, h, h.DansLeGroupe));
            }
            else
            {
                Resultat(c, "unknown_hero", ms);
            }

            return;
        }

        if (HavreGroupePur.OperationDuSite(c.Cmd) is not { } op)
        {
            return;
        }

        if (groupe is null)
        {
            Resultat(c, "not_in_party", ms);
            return;
        }

        if (op == "choose" && HavreGroupePur.EtageDeLaPorte(Texte(c.Args["door"])) == 0)
        {
            // Les galeries de Gillian et de Fleshdoom ne partent pas encore : le coeur les propose, le depart reste ferme.
            Resultat(c, "door_unavailable", ms);
            return;
        }

        var corps = CorpsDeGroupe(groupe, op, c.Args, presents);
        var reponse = await _site.AppelerLeSiteAsync("haven/party/put", corps, ct).ConfigureAwait(false);
        Resultat(c, reponse.Ok ? null : reponse.Raison ?? "offline", ms);
        if (reponse.Ok)
        {
            Prendre(reponse.Corps);
        }
    }

    private async Task TraiterLeVoteAsync(CommandeDuCoeur c, InstantaneDuGroupe? groupe, long ms, CancellationToken ct)
    {
        var op = c.Cmd == "answer" ? "vote_answer" : HavreGroupePur.OperationDuSite(c.Cmd);
        if (op is null or "choose" or "unchoose" or "answer" or "launch" or "kick" or "promote" || groupe is null)
        {
            return;
        }

        var corps = CorpsDeGroupe(groupe, op, c.Args, []);
        var reponse = await _site.AppelerLeSiteAsync("haven/party/put", corps, ct).ConfigureAwait(false);
        if (reponse.Ok)
        {
            Prendre(reponse.Corps);
        }
        else
        {
            Systeme("haven.party.result." + (reponse.Raison ?? "offline"), ms);
        }
    }

    private JsonObject CorpsDeGroupe(InstantaneDuGroupe groupe, string op, JsonObject args, IReadOnlyList<HeroPresent> presents)
    {
        var corps = new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["room"] = groupe.Salle, ["op"] = op };
        switch (op)
        {
            case "choose":
                corps["door"] = Texte(args["door"]);
                corps["required_level"] = args["required_level"]?.DeepClone();
                corps["members"] = new JsonArray(MembresDuGroupe(groupe, presents).Select(h => (JsonNode?) JsonValue.Create(h)).ToArray());
                break;
            case "answer":
                corps["answer"] = Texte(args["answer"]);
                break;
            case "kick" or "promote":
                corps["target"] = Texte(args["hero_id"]);
                break;
            case "vote_open":
                corps["id"] = Texte(args["id"]);
                corps["quest"] = Texte(args["quest"]);
                corps["options"] = args["options"]?.DeepClone();
                corps["voters"] = new JsonArray(MembresDuGroupe(groupe, presents).Select(h => (JsonNode?) JsonValue.Create(h)).ToArray());
                break;
            case "vote_answer" or "vote_confirm" or "vote_cancel":
                corps["id"] = Texte(args["id"]);
                corps["option"] = Texte(args["option"]);
                break;
        }

        return corps;
    }

    private IEnumerable<string> MembresDuGroupe(InstantaneDuGroupe groupe, IReadOnlyList<HeroPresent> presents)
    {
        yield return _moi.Id;
        foreach (var m in groupe.Membres.Where(m => !m.Moi))
        {
            if (presents.FirstOrDefault(p => string.Equals(p.Handle, m.Handle, StringComparison.OrdinalIgnoreCase)) is { } p)
            {
                yield return p.HeroId;
            }
        }
    }

    private void Prendre(JsonObject corps)
    {
        _expedition = corps["expedition"] is JsonObject e && Texte(e["state"]) is not "none" ? e : null;
        _vote = corps["vote"] as JsonObject;
    }

    private async Task SonderLeSiteAsync(InstantaneDuGroupe? groupe, long ms, CancellationToken ct)
    {
        var room = groupe?.Salle;
        if (_salleDuSite != room)
        {
            _salleDuSite = room;
            _expedition = null;
            _vote = null;
            _depart = false;
        }

        // Le chat : la zone, le groupe, mes chuchotements.
        var demande = new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["since"] = _dernierMessage, ["zone"] = _zone };
        if (room is not null)
        {
            demande["room"] = room;
        }

        var chat = await _site.AppelerLeSiteAsync("haven/chat/poll", demande, ct).ConfigureAwait(false);
        if (chat.Ok && chat.Corps["messages"] is JsonArray liste)
        {
            foreach (var m in liste.OfType<JsonObject>())
            {
                var id = Texte(m["id"]);
                if (id is not null && !_messages.Any(x => Texte(x["id"]) == id))
                {
                    _messages.Add((JsonObject) JsonNode.Parse(m.ToJsonString())!);
                }
            }

            _dernierMessage = chat.Corps["last_id"] is JsonValue l && l.TryGetValue<long>(out var dernier) ? Math.Max(dernier, _dernierMessage) : _dernierMessage;
            if (_messages.Count > HavreGroupePur.MessagesMax * 2)
            {
                _messages.RemoveRange(0, _messages.Count - HavreGroupePur.MessagesMax);
            }
        }

        if (room is not null)
        {
            var etat = await _site.AppelerLeSiteAsync("haven/party/get", new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["room"] = room }, ct).ConfigureAwait(false);
            if (etat.Ok)
            {
                Prendre(etat.Corps);
            }
        }
    }

    /// <summary>Le depart du groupe (ecart A) : le site dit <c>launching</c> ; les membres qui ont dit non sont exclus, puis la salle part a l'etage de la porte.</summary>
    private async Task DemarrerLExpeditionAsync(InstantaneDuGroupe? groupe, long ms, CancellationToken ct)
    {
        if (_depart || groupe is null || !EstChef(groupe) || HavreGroupePur.DepartDuGroupe(_expedition, out var etage) is not { } exclus)
        {
            return;
        }

        _depart = true;
        foreach (var h in exclus.Where(h => h != _moi.Id))
        {
            var r = await _site.AppelerLeSiteAsync("haven/party/put", new JsonObject { ["universe"] = _univers, ["hero_id"] = _moi.Id, ["room"] = groupe.Salle, ["op"] = "kick", ["target"] = h }, ct).ConfigureAwait(false);
            _journal?.LogInformation("HAVRE : membre {Heros} reste au havre (a refuse l'expedition) : {Statut}", h, r.Ok ? "exclu du groupe" : r.Raison);
        }

        _journal?.LogInformation("HAVRE : le groupe part en expedition (etage {Etage}, {Membres} membre(s))", etage, groupe.Membres.Count - exclus.Count);
        await _contexte.Partir(etage).ConfigureAwait(false);
    }
}

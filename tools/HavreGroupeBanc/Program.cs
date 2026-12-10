using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;

// BANC DU GROUPE DU HAVRE (10/12/2026) : fait tourner HavreGroupeSession sur le dossier d'echange d'un coeur Diablo qui tourne sans ecran (banc du village),
// avec un site simule et un 2e joueur simule (Gillian) : invitation acceptee, reponse a l'expedition et au vote, messages de chat.
// Usage : HavreGroupeBanc --haven <dossier haven> [--duree 900] [--sortie <dossier des preuves>]
// Arret : fichier banc_stop.txt dans le dossier haven, ou fin de la duree. Jamais de site reel, jamais RetroArch.
var haven = Arg("--haven") ?? throw new ArgumentException("--haven <dossier>");
var duree = int.Parse(Arg("--duree") ?? "900");
var sortie = Arg("--sortie") ?? Path.Combine(haven, "..", "banc_groupe");
Directory.CreateDirectory(sortie);
var journal = Path.Combine(sortie, "banc_groupe.log");
void Note(string t)
{
    var ligne = $"{DateTime.Now:HH:mm:ss.fff} {t}";
    Console.WriteLine(ligne);
    File.AppendAllText(journal, ligne + Environment.NewLine);
}

const string MoiId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
const string AutreId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
var site = new SiteSimule(AutreId, MoiId, Note);
InstantaneDuGroupe? groupe = null;
DateTime? accepteLe = null;
var contexte = new HavreGroupeContexte
{
    Instantane = () => groupe,
    CommandeDeSalle = (c, presents) =>
    {
        Note($"salle : {c.Cmd} {c.Args.ToJsonString()}");
        if (c.Cmd == "invite" && accepteLe is null)
        {
            accepteLe = DateTime.UtcNow.AddSeconds(1.5);
        }
        else if (c.Cmd == "leave")
        {
            groupe = null;
            accepteLe = null;
            site.Reinitialiser();
        }

        return Task.FromResult<string?>(null);
    },
    Partir = etage =>
    {
        Note($"DEPART : le groupe part en expedition a l'etage {etage}");
        File.WriteAllText(Path.Combine(sortie, "depart.json"), new JsonObject { ["etage"] = etage, ["t"] = DateTime.Now.ToString("o") }.ToJsonString());
        return Task.CompletedTask;
    },
};

// Le havre du banc : le dossier `haven` EST le dossier d'echange (le pilote du village l'a cree).
var chemins = new HavreChemins(Path.GetDirectoryName(haven)!, haven);
foreach (var vieux in new[] { "party.json", "vote.json", "chat_in.json", "inspect.json", "party_cmd.json", "vote_cmd.json", "chat_out.json" })
{
    File.Delete(Path.Combine(haven, vieux));
}

var moi = new HeroDuJoueur(MoiId, "warrior", "Banc", 20, 1, false);
var racineEtat = Path.Combine(sortie, "etat");
var session = new HavreGroupeSession(site, chemins, "diablo", moi, "moi", contexte, racineEtat);
HeroPresent[] presents = [new(AutreId, "Gillian", "rogue", 12, 0, 0, 0, false, "autre", "Autre")];
Note($"banc du groupe demarre sur {haven}");
var fin = DateTime.UtcNow.AddSeconds(duree);
while (DateTime.UtcNow < fin && !File.Exists(Path.Combine(haven, "banc_stop.txt")))
{
    var maintenant = DateTime.UtcNow;
    if (accepteLe is { } quand && maintenant >= quand && groupe is null)
    {
        groupe = new InstantaneDuGroupe("room1", "moi", 4,
            [new MembreDuGroupe("moi", "Banc", true, true), new MembreDuGroupe("autre", "Autre", true, false)], []);
        site.GroupeFormeLe = maintenant;
        Note("l'invite accepte : groupe 2/4");
    }

    await session.TournerAsync(maintenant, presents.Select(p => p with { DansLeGroupe = groupe is not null }).ToArray(), CancellationToken.None);
    await Task.Delay(250);
}

Note("banc du groupe termine");
return 0;

string? Arg(string nom)
{
    var a = Environment.GetCommandLineArgs();
    var i = Array.IndexOf(a, nom);
    return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
}

/// <summary>Le site simule : la machine d'etat du groupe, de l'expedition, du vote et du chat, avec un 2e joueur qui repond au bout de 1,5 s.</summary>
sealed class SiteSimule(string autre, string moi, Action<string> note) : IHavreSite
{
    private readonly List<JsonObject> _messages = [];
    private JsonObject? _exp;
    private DateTime _expLe;
    private JsonObject? _vote;
    private DateTime _voteLe;
    private int _n;
    private bool _salut;

    public DateTime? GroupeFormeLe { get; set; }

    public void Reinitialiser()
    {
        _exp = null;
        _vote = null;
        GroupeFormeLe = null;
    }

    private JsonObject Msg(string ch, string fromId, string fromName, string texte, bool mine)
        => new() { ["id"] = "c_" + ++_n, ["ch"] = ch, ["from_hero_id"] = fromId, ["from_name"] = fromName, ["from_class"] = mine ? "warrior" : "rogue", ["text"] = texte, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["mine"] = mine };

    private (JsonObject? Exp, JsonObject? Vote) Projeter()
    {
        var maintenant = DateTime.UtcNow;
        JsonObject? exp = null;
        if (_exp is not null)
        {
            var autreOk = maintenant - _expLe >= TimeSpan.FromSeconds(1.5);
            var etat = _exp["st"]!.GetValue<string>();
            exp = new JsonObject
            {
                ["state"] = etat,
                ["door"] = _exp["door"]!.GetValue<string>(),
                ["required_level"] = _exp["req"]!.GetValue<int>(),
                ["chosen_by"] = moi,
                ["answers"] = new JsonObject { [moi] = "yes", [autre] = autreOk ? "yes" : "unset" },
                ["answered"] = autreOk ? 2 : 1,
                ["of"] = 2,
                ["blocked"] = new JsonArray(),
                ["can_confirm"] = autreOk && etat == "proposed",
                ["leader"] = moi,
            };
        }

        JsonObject? vote = null;
        if (_vote is not null)
        {
            var etat = _vote["st"]!.GetValue<string>();
            var opts = _vote["opts"]!.AsArray().Select(o => o!.GetValue<string>()).ToList();
            var autreVote = maintenant - _voteLe >= TimeSpan.FromSeconds(1.5) ? opts[0] : null;
            var mien = _vote["mine"]?.GetValue<string>();
            var votes = opts.ToDictionary(o => o, o => (autreVote == o ? 1 : 0) + (mien == o ? 1 : 0));
            var maxV = votes.Values.Max();
            var tete = votes.Where(p => p.Value == maxV && maxV > 0).Select(p => p.Key).ToList();
            vote = new JsonObject
            {
                ["id"] = _vote["id"]!.GetValue<string>(),
                ["quest"] = _vote["quest"]!.GetValue<string>(),
                ["options"] = new JsonArray(opts.Select(o => (JsonNode?) new JsonObject { ["key"] = o, ["votes"] = votes[o] }).ToArray()),
                ["voters"] = new JsonArray(new JsonObject { ["hero_id"] = moi, ["option"] = mien }, new JsonObject { ["hero_id"] = autre, ["option"] = autreVote }),
                ["answered"] = (mien is null ? 0 : 1) + (autreVote is null ? 0 : 1),
                ["of"] = 2,
                ["leading"] = tete.Count == 1 ? tete[0] : null,
                ["state"] = etat,
            };
            if (etat == "confirmed")
            {
                vote["confirmed_option"] = _vote["conf"]!.GetValue<string>();
            }
        }

        return (exp, vote);
    }

    public Task<ReponseBrute> AppelerLeSiteAsync(string chemin, JsonObject corps, CancellationToken ct)
    {
        var rep = new JsonObject { ["ok"] = true };
        string? refus = null;
        switch (chemin)
        {
            case "haven/chat/send":
                var ch = corps["ch"]!.GetValue<string>();
                var texte = corps["text"]!.GetValue<string>();
                _messages.Add(Msg(ch, moi, "Banc", texte, true));
                note($"site : chat envoye ({ch}) « {texte} »");
                if (ch is "zone" or "party")
                {
                    var repli = Msg(ch, autre, "Gillian", "Compris, je te suis !", false);
                    Task.Delay(1500, ct).ContinueWith(_ => _messages.Add(repli), TaskScheduler.Default);
                }

                rep["id"] = "c_" + _n;
                break;
            case "haven/chat/poll":
                if (GroupeFormeLe is { } g && !_salut && DateTime.UtcNow - g >= TimeSpan.FromSeconds(2))
                {
                    _salut = true;
                    _messages.Add(Msg("party", autre, "Gillian", "Salut chef ! On descend au 5 ?", false));
                }

                var depuis = (long) (corps["since"]?.GetValue<long>() ?? 0);
                var liste = _messages.Where(m => long.Parse(m["id"]!.GetValue<string>()[2..]) > depuis).Select(m => (JsonNode?) JsonNode.Parse(m.ToJsonString())).ToArray();
                rep["messages"] = new JsonArray(liste);
                rep["last_id"] = _n;
                break;
            case "haven/party/get":
            case "haven/party/put":
                if (chemin.EndsWith("put", StringComparison.Ordinal))
                {
                    refus = Operer(corps["op"]!.GetValue<string>(), corps);
                }

                break;
        }

        if (chemin.StartsWith("haven/party", StringComparison.Ordinal))
        {
            var (e, v) = Projeter();
            rep["expedition"] = e ?? new JsonObject { ["state"] = "none" };
            rep["vote"] = v;
        }

        return Task.FromResult(new ReponseBrute(refus is null, refus, rep));
    }

    private string? Operer(string op, JsonObject corps)
    {
        note($"site : {op} {corps.ToJsonString()}");
        switch (op)
        {
            case "choose":
                _exp = new JsonObject { ["st"] = "proposed", ["door"] = corps["door"]!.GetValue<string>(), ["req"] = corps["required_level"]!.GetValue<int>() };
                _expLe = DateTime.UtcNow;
                return null;
            case "unchoose":
                _exp = null;
                return null;
            case "launch":
                if (_exp is null || !(Projeter().Exp?["can_confirm"]?.GetValue<bool>() ?? false))
                {
                    return "not_ready";
                }

                _exp["st"] = "launching";
                return null;
            case "vote_open":
                _vote = new JsonObject { ["st"] = "open", ["id"] = corps["id"]!.GetValue<string>(), ["quest"] = corps["quest"]!.GetValue<string>(), ["opts"] = corps["options"]!.DeepClone() };
                _voteLe = DateTime.UtcNow;
                return null;
            case "vote_answer":
                if (_vote is not null)
                {
                    _vote["mine"] = corps["option"]!.GetValue<string>();
                }

                return null;
            case "vote_confirm":
                if (_vote is not null)
                {
                    _vote["st"] = "confirmed";
                    _vote["conf"] = corps["option"]!.GetValue<string>();
                }

                return null;
            case "vote_cancel":
                _vote = null;
                return null;
            default:
                return null;
        }
    }

    public Task<ReponseHavre<IReadOnlyList<HeroDuJoueur>>> ListerAsync(string univers, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<VerrouPris>> VerrouillerAsync(string heroId, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<HeroRecupere>> RecupererAsync(string heroId, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<bool>> BattreAsync(string heroId, string jeton, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<int>> DeposerAsync(string heroId, string jeton, long generation, byte[] octets, int niveau, string? seance, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<bool>> DeverrouillerAsync(string heroId, string jeton, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<HeroNe>> NaitreAsync(string univers, string classe, int niveau, byte[] octets, string? seance, CancellationToken ct) => throw new NotSupportedException();
    public Task<ReponseHavre<IReadOnlyList<HeroPresent>>> SonderAsync(string univers, string heroId, string jeton, MaPosition position, CancellationToken ct) => throw new NotSupportedException();
}

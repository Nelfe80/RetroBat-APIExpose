using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>La session du groupe et du chat d'un havre (CONTRAT_GROUPE_HAVRE.md) avec un site simule et un panneau simule : aucun disque hors d'un dossier jetable.</summary>
public sealed class HavreGroupeSessionTests : IDisposable
{
    private static readonly string MoiId = new('a', 32);
    private static readonly string AutreId = new('b', 32);
    private static readonly string TroisId = new('c', 32);

    private readonly string _racine = Path.Combine(Path.GetTempPath(), "havre-groupe-" + Guid.NewGuid().ToString("N"));
    private readonly SiteDuGroupe _site = new();
    private readonly List<CommandeDuCoeur> _commandesDeSalle = [];
    private readonly List<int> _departs = [];
    private readonly HavreChemins _chemins;
    private InstantaneDuGroupe? _groupe;
    private long _seq;

    public HavreGroupeSessionTests()
    {
        _chemins = HavreChemins.Pour(_racine, "diablo");
        Directory.CreateDirectory(_chemins.Echange);
        File.WriteAllText(_chemins.Moi, """{"t":1,"x":10,"y":10,"dir":0,"walking":false,"place":"Cellar"}""");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_racine, true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class SiteDuGroupe : IHavreSite
    {
        public List<(string Chemin, JsonObject Corps)> Appels { get; } = [];
        public JsonObject? Expedition { get; set; }
        public JsonObject? Vote { get; set; }
        public Func<string, JsonObject, ReponseBrute?>? Surcharge { get; set; }

        public Task<ReponseBrute> AppelerLeSiteAsync(string chemin, JsonObject corps, CancellationToken ct)
        {
            Appels.Add((chemin, (JsonObject) JsonNode.Parse(corps.ToJsonString())!));
            if (Surcharge?.Invoke(chemin, corps) is { } surcharge)
            {
                return Task.FromResult(surcharge);
            }

            var rep = new JsonObject { ["ok"] = true, ["messages"] = new JsonArray(), ["last_id"] = 0 };
            if (chemin == "haven/party/put" || chemin == "haven/party/get")
            {
                if (chemin == "haven/party/put" && corps["op"]?.GetValue<string>() == "launch")
                {
                    Expedition = new JsonObject
                    {
                        ["state"] = "launching",
                        ["door"] = corps["door"]?.GetValue<string>() ?? "portal_5",
                        ["answers"] = new JsonObject { [MoiId] = "yes", [AutreId] = "no" },
                    };
                }
                else if (chemin == "haven/party/put" && corps["op"]?.GetValue<string>() == "choose")
                {
                    Expedition = new JsonObject { ["state"] = "choosing", ["door"] = corps["door"]?.GetValue<string>(), ["answers"] = new JsonObject() };
                }
                else if (chemin == "haven/party/put" && corps["op"]?.GetValue<string>() == "vote_open")
                {
                    Vote = new JsonObject { ["id"] = corps["id"]?.GetValue<string>(), ["state"] = "open", ["options"] = new JsonArray(), ["voters"] = new JsonArray() };
                }

                rep["expedition"] = Expedition is null ? null : JsonNode.Parse(Expedition.ToJsonString());
                rep["vote"] = Vote is null ? null : JsonNode.Parse(Vote.ToJsonString());
            }

            return Task.FromResult(new ReponseBrute(true, null, rep));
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

    private static InstantaneDuGroupe Groupe(int membres = 2)
        => new("room1", "moi", 4, new[] { new MembreDuGroupe("moi", "Moi", true, true), new MembreDuGroupe("autre", "Autre", true, false), new MembreDuGroupe("trois", "Trois", true, false) }.Take(membres).ToList(), []);

    private static readonly IReadOnlyList<HeroPresent> Presents =
    [
        new(AutreId, "Gillian", "rogue", 12, 11, 10, 0, false, "autre", "Autre"),
        new(TroisId, "Wirt", "warrior", 3, 12, 10, 0, false, "trois", "Trois"),
    ];

    private HavreGroupeSession Session()
    {
        var contexte = new HavreGroupeContexte
        {
            Instantane = () => _groupe,
            CommandeDeSalle = (c, _) =>
            {
                _commandesDeSalle.Add(c);
                return Task.FromResult<string?>(null);
            },
            Partir = etage =>
            {
                _departs.Add(etage);
                return Task.CompletedTask;
            },
        };
        return new HavreGroupeSession(_site, _chemins, "diablo", new HeroDuJoueur(MoiId, "warrior", "Moi", 20, 1, false), "moi", contexte, _racine);
    }

    private void Commande(string fichier, string cmd, string extra = "")
    {
        _seq++;
        var chemin = Path.Combine(_chemins.Echange, fichier);
        var cmds = File.Exists(chemin) ? JsonNode.Parse(File.ReadAllText(chemin))!["cmds"]!.AsArray().Select(c => c!.DeepClone()).ToList() : [];
        cmds.Add(JsonNode.Parse("{\"seq\":" + _seq + ",\"cmd\":\"" + cmd + "\"" + (extra.Length > 0 ? "," + extra : string.Empty) + "}")!);
        File.WriteAllText(chemin, new JsonObject { ["v"] = 1, ["cmds"] = new JsonArray(cmds.ToArray()) }.ToJsonString());
    }

    private JsonObject Fichier(string nom) => (JsonObject) JsonNode.Parse(File.ReadAllText(Path.Combine(_chemins.Echange, nom)))!;

    [Fact]
    public async Task Inviter_et_accepter_passent_par_la_salle_existante_et_le_resultat_revient_dans_party_json()
    {
        var session = Session();
        Commande("party_cmd.json", "invite", $"\"hero_id\":\"{AutreId}\"");
        Commande("party_cmd.json", "accept", "\"id\":\"inv1\"");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        Assert.Equal(["invite", "accept"], _commandesDeSalle.Select(c => c.Cmd));
        Assert.Equal(AutreId, _commandesDeSalle[0].Args["hero_id"]!.GetValue<string>());
        var party = Fichier("party.json");
        Assert.Equal(1, party["v"]!.GetValue<int>());
        Assert.True(party["last_result"]!["ok"]!.GetValue<bool>());
        Assert.Null(party["party"]);
        Assert.DoesNotContain(_site.Appels, a => a.Chemin == "haven/party/put");
    }

    [Fact]
    public async Task Une_commande_deja_vue_ne_rejoue_pas()
    {
        var session = Session();
        Commande("party_cmd.json", "leave");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);
        await session.TournerAsync(DateTime.UtcNow.AddSeconds(3), Presents, CancellationToken.None);
        Assert.Single(_commandesDeSalle);
    }

    [Fact]
    public async Task Choose_puis_launch_enchainent_le_depart_a_l_etage_de_la_porte_et_excluent_ceux_qui_ont_dit_non()
    {
        _groupe = Groupe(2);
        var session = Session();
        Commande("party_cmd.json", "choose", "\"door\":\"portal_5\",\"required_level\":8");
        Commande("party_cmd.json", "launch");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        var puts = _site.Appels.Where(a => a.Chemin == "haven/party/put").Select(a => a.Corps).ToList();
        Assert.Equal("choose", puts[0]["op"]!.GetValue<string>());
        Assert.Equal("portal_5", puts[0]["door"]!.GetValue<string>());
        Assert.Equal("room1", puts[0]["room"]!.GetValue<string>());
        Assert.Equal(MoiId, puts[0]["hero_id"]!.GetValue<string>());
        Assert.Equal("launch", puts[1]["op"]!.GetValue<string>());
        var kick = puts.Single(p => p["op"]!.GetValue<string>() == "kick");
        Assert.Equal(AutreId, kick["target"]!.GetValue<string>());
        Assert.Equal([5], _departs);
        Assert.Equal("launching", Fichier("party.json")["expedition"]!["state"]!.GetValue<string>());

        await session.TournerAsync(DateTime.UtcNow.AddSeconds(3), Presents, CancellationToken.None);
        Assert.Equal([5], _departs);   // un seul depart
    }

    [Fact]
    public async Task Un_membre_qui_n_est_pas_chef_ne_lance_pas()
    {
        _groupe = Groupe(2) with { ChefHandle = "autre" };
        var session = Session();
        _site.Expedition = new JsonObject { ["state"] = "launching", ["door"] = "portal_5", ["answers"] = new JsonObject() };
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);
        Assert.Empty(_departs);
    }

    [Fact]
    public async Task Les_galeries_de_quete_et_l_absence_de_groupe_sont_refusees_sans_appeler_le_site()
    {
        var session = Session();
        Commande("party_cmd.json", "choose", "\"door\":\"portal_5\",\"required_level\":8");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);
        Assert.Equal("not_in_party", Fichier("party.json")["last_result"]!["reason"]!.GetValue<string>());

        _groupe = Groupe(1);
        Commande("party_cmd.json", "choose", "\"door\":\"gillian\",\"required_level\":1");
        await session.TournerAsync(DateTime.UtcNow.AddSeconds(3), Presents, CancellationToken.None);
        Assert.Equal("door_unavailable", Fichier("party.json")["last_result"]!["reason"]!.GetValue<string>());
        Assert.DoesNotContain(_site.Appels, a => a.Chemin == "haven/party/put");
        Assert.Empty(_departs);
    }

    [Fact]
    public async Task Le_site_qui_refuse_est_rendu_tel_quel_au_coeur()
    {
        _groupe = Groupe(2);
        _site.Surcharge = (chemin, _) => chemin == "haven/party/put" ? new ReponseBrute(false, "level_too_low", []) : null;
        var session = Session();
        Commande("party_cmd.json", "choose", "\"door\":\"portal_9\",\"required_level\":13");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);
        var r = Fichier("party.json")["last_result"]!;
        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.Equal("level_too_low", r["reason"]!.GetValue<string>());
        Assert.Empty(_departs);
    }

    [Fact]
    public async Task Le_chat_part_au_site_avec_la_zone_et_le_debit_arrete_le_sixieme_message()
    {
        _groupe = Groupe(2);
        var session = Session();
        for (var i = 0; i < 6; i++)
        {
            Commande("chat_out.json", "say", $"\"ch\":\"zone\",\"text\":\"bonjour {i}\"");
        }

        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        var envois = _site.Appels.Where(a => a.Chemin == "haven/chat/send").Select(a => a.Corps).ToList();
        Assert.Equal(5, envois.Count);
        Assert.All(envois, e => Assert.Equal("cellar", e["zone"]!.GetValue<string>()));
        Assert.Equal("zone", envois[0]["ch"]!.GetValue<string>());
        Assert.Equal(MoiId, envois[0]["hero_id"]!.GetValue<string>());
        var chat = Fichier("chat_in.json");
        Assert.Contains(chat["messages"]!.AsArray(), m => m!["text"]!.GetValue<string>() == "haven.chat.result.rate_limited");
    }

    [Fact]
    public async Task Un_message_prive_exige_un_heros_valide_et_celui_du_groupe_porte_la_salle()
    {
        _groupe = Groupe(2);
        var session = Session();
        Commande("chat_out.json", "say", "\"ch\":\"private\",\"to\":\"pas-un-id\",\"text\":\"psst\"");
        Commande("chat_out.json", "say", $"\"ch\":\"private\",\"to\":\"{AutreId}\",\"text\":\"psst\"");
        Commande("chat_out.json", "say", "\"ch\":\"party\",\"text\":\"on y va\"");
        Commande("chat_out.json", "say", "\"ch\":\"shout\",\"text\":\"refuse\"");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        var envois = _site.Appels.Where(a => a.Chemin == "haven/chat/send").Select(a => a.Corps).ToList();
        Assert.Equal(2, envois.Count);
        Assert.Equal(AutreId, envois[0]["to"]!.GetValue<string>());
        Assert.Equal("room1", envois[1]["room"]!.GetValue<string>());
    }

    [Fact]
    public async Task Masquer_un_joueur_est_local_et_survit_a_une_nouvelle_session()
    {
        var session = Session();
        _site.Surcharge = (chemin, _) => chemin == "haven/chat/poll"
            ? new ReponseBrute(true, null, new JsonObject
            {
                ["ok"] = true,
                ["last_id"] = 2,
                ["messages"] = new JsonArray(
                    new JsonObject { ["id"] = "1", ["ch"] = "zone", ["from_hero_id"] = AutreId, ["from_name"] = "Gillian", ["text"] = "salut", ["ts"] = 1 },
                    new JsonObject { ["id"] = "2", ["ch"] = "zone", ["from_hero_id"] = TroisId, ["from_name"] = "Wirt", ["text"] = "hello", ["ts"] = 2 }),
            })
            : null;
        Commande("chat_out.json", "mute", $"\"hero_id\":\"{AutreId}\"");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        var textes = Fichier("chat_in.json")["messages"]!.AsArray().Select(m => m!["text"]!.GetValue<string>()).ToList();
        Assert.Contains("hello", textes);
        Assert.DoesNotContain("salut", textes);

        // une nouvelle entree au havre : le masquage est relu du disque
        var neuve = Session();
        File.Delete(Path.Combine(_chemins.Echange, "chat_out.json"));
        File.Delete(Path.Combine(_chemins.Echange, "chat_in.json"));
        await neuve.TournerAsync(DateTime.UtcNow.AddMinutes(1), Presents, CancellationToken.None);
        textes = Fichier("chat_in.json")["messages"]!.AsArray().Select(m => m!["text"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("salut", textes);
    }

    [Fact]
    public async Task Un_vote_s_ouvre_au_site_et_vote_json_porte_l_etat()
    {
        _groupe = Groupe(2);
        var session = Session();
        Commande("vote_cmd.json", "open", "\"id\":\"v1\",\"quest\":\"gillian\",\"options\":[{\"key\":\"a\"},{\"key\":\"b\"}]");
        await session.TournerAsync(DateTime.UtcNow, Presents, CancellationToken.None);

        var put = _site.Appels.Single(a => a.Chemin == "haven/party/put").Corps;
        Assert.Equal("vote_open", put["op"]!.GetValue<string>());
        Assert.Equal("v1", put["id"]!.GetValue<string>());
        Assert.Contains(MoiId, put["voters"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Equal("open", Fichier("vote.json")["vote"]!["state"]!.GetValue<string>());
        Assert.True(Fichier("vote.json")["vote"]!["you_leader"]!.GetValue<bool>());
    }
}

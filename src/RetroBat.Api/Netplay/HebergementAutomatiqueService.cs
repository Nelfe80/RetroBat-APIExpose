using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Paths;
using RetroBat.Providers.RetroArchWrapper;

namespace RetroBat.Api.Netplay;

/// <summary>
/// LOT 2b (02/12/2026) : TOUTE PARTIE WORLD SCORING ET TOUT DEFI SE LANCENT EN HOTE NETPLAY, SPECTATEURS AUTORISES.
///
/// La decision est pure (<see cref="DecisionHebergement"/>) ; ce service rassemble les faits, applique la decision a DEUX points
/// d'accroche et ne duplique rien de <see cref="NetplayHostService"/> (preparation, canal du Deck, suivi de la session) :
/// <list type="bullet">
/// <item><b>Lancement par ES</b> : le crochet game-start (<c>rom-packs/on-the-fly/ensure-launch-rom</c>, bloquant : ES n'ouvre le
/// lanceur qu'apres sa reponse) pose dans es_settings.cfg les cles que le lanceur lit juste apres (pseudo, mots de passe, relais,
/// mode « host »), les NOTE, et les rend quand l'emulateur parait (<see cref="RemiseEnEtatDesReglagesEs"/>).</item>
/// <item><b>Lancement direct</b> (<see cref="LancementDirect.Lancer"/> : defi avec Deck, speedrun, commands/launch) : memes cles
/// (sans le mode), et « -netplaymode host » ajoute a la ligne du lanceur.</item>
/// </list>
/// Un lancement qui porte DEJA un mode netplay (Diffuser en live, defi LIVE, MULTIPLAYER, Adventure, invite, spectateur) n'est
/// jamais double. Hors decision « oui » ou en cas d'echec de la preparation, le lancement est celui d'avant, sans un mot au joueur.
/// Le jeu ne l'attend pas : la preparation est plafonnee a 3 s (relais en cache), l'attente du lobby est detachee.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HebergementAutomatiqueService : IHostedService
{
    /// <summary>Plafond de ce que le crochet ou le lanceur direct attend de nous avant de lancer sans hote.</summary>
    internal static readonly TimeSpan PlafondDePreparation = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan PatienceApparition = TimeSpan.FromSeconds(60);

    private readonly NetplayHostService _hote;
    private readonly IEsSettingsStore _es;
    private readonly IOptionsMonitor<ApiExposeOptions> _options;
    private readonly PartieNelfePlayService? _partie;
    private readonly NelfePlayDeviceStore _machine;
    private readonly NelfePlayAgentService _agent;
    private readonly RetroArchWrapperProvider _wrapper;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<HebergementAutomatiqueService> _logger;
    private readonly string _cheminDuJournal;
    private readonly object _verrou = new();

    // Chaque hebergement a son numero : le rendu d'un lancement precedent ne touche pas aux cles du suivant, et la fin d'une
    // partie ne retire pas l'annonce de la suivante.
    private long _generation;

    // Le reglage « qui peut regarder » du site, appris de la reponse de l'annonce (le site applique de toute facon).
    // Un « personne » n'est cru que 10 minutes : sans annonce on n'apprendrait jamais que le joueur a rouvert ses parties.
    private DecisionHebergement.Spectateurs _spectateurs = DecisionHebergement.Spectateurs.Tous;
    private DateTime _spectateursLusLe = DateTime.MinValue;
    internal static readonly TimeSpan ValiditeDuReglage = TimeSpan.FromMinutes(10);

    /// <summary>Le reglage des spectateurs a retenir pour la decision : celui appris, tant qu'il est recent, sinon tout le monde. Pur.</summary>
    internal static DecisionHebergement.Spectateurs ReglageValide(DecisionHebergement.Spectateurs lu, DateTime luLe, DateTime maintenant)
        => maintenant - luLe <= ValiditeDuReglage ? lu : DecisionHebergement.Spectateurs.Tous;

    public HebergementAutomatiqueService(
        NetplayHostService hote,
        IEsSettingsStore es,
        IOptionsMonitor<ApiExposeOptions> options,
        NelfePlayDeviceStore machine,
        NelfePlayAgentService agent,
        RetroArchWrapperProvider wrapper,
        IHttpClientFactory httpFactory,
        ILogger<HebergementAutomatiqueService> logger,
        PartieNelfePlayService? partie = null)
        : this(hote, es, options, machine, agent, wrapper, httpFactory, logger, partie,
            Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "hote-auto-es.json"))
    {
    }

    internal HebergementAutomatiqueService(
        NetplayHostService hote,
        IEsSettingsStore es,
        IOptionsMonitor<ApiExposeOptions> options,
        NelfePlayDeviceStore machine,
        NelfePlayAgentService agent,
        RetroArchWrapperProvider wrapper,
        IHttpClientFactory httpFactory,
        ILogger<HebergementAutomatiqueService> logger,
        PartieNelfePlayService? partie,
        string cheminDuJournal)
    {
        _hote = hote;
        _es = es;
        _options = options;
        _machine = machine;
        _agent = agent;
        _wrapper = wrapper;
        _httpFactory = httpFactory;
        _logger = logger;
        _partie = partie;
        _cheminDuJournal = cheminDuJournal;
    }

    /// <summary>Couture des essais : l'emulateur est-il la ?</summary>
    internal Func<DateTime, bool> EmulateurLa { get; set; } = depart => EmulatorForeground.EmulateurDeJeuTourne(depart);

    /// <summary>Couture des essais : la marge apres l'apparition de l'emulateur (le lanceur lit es_settings au tout debut).</summary>
    internal TimeSpan Marge { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Une partie annoncee, a suivre.</summary>
    internal sealed record Hebergement(
        NetplayHostService.Preparation Preparation, string CheminRom, string Systeme, string Coeur, long Generation, DateTime Depart);

    // ─────────────────────────────── demarrage : remise en etat apres un arret brutal ───────────────────────────────

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Avant l'ouverture d'ES (il attend l'API) : des cles laissees par une API arretee en pleine partie sont rendues.
        Reparer();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // ─────────────────────────────── lancement par ES ───────────────────────────────

    /// <summary>
    /// AU CROCHET GAME-START D'ES. Rend vrai si la partie part en hote. Jamais d'exception : en cas de doute, le lancement est celui
    /// d'avant. Doit passer AVANT <c>NeutraliserAvantLeLancement</c> (le canal du Deck de la meme ROM est pose ici).
    /// </summary>
    public async Task<bool> AvantLeLancementEsAsync(string argumentsDuScript, CancellationToken ct = default)
    {
        try
        {
            // Un lancement precedent dont les cles ne sont pas rendues (emulateur jamais apparu) : rendues d'abord.
            Reparer();
            var (systemeScript, chemin) = RetroBat.Api.Replay.Video.EchelleDesFilms.LancementDuScript(argumentsDuScript);
            if (string.IsNullOrWhiteSpace(chemin)) return false;

            using var plafond = CancellationTokenSource.CreateLinkedTokenSource(ct);
            plafond.CancelAfter(PlafondDePreparation);

            var modeDejaPose = false;
            _es.Update(doc =>
            {
                modeDejaPose = RemiseEnEtatDesReglagesEs.ModeDejaPose(doc);
                return false;
            }, plafond.Token);

            // Seul un lancement qui pourrait etre accepte vaut la resolution du coeur (journal d'ES, puis fiche du jeu).
            var origine = _partie?.Prevoir(chemin);
            var resolution = origine is not null && !modeDejaPose && OptionAllumee()
                ? await _hote.ResoudreLancementAsync(chemin, plafond.Token).ConfigureAwait(false)
                : null;

            var hebergement = await PreparerAsync(
                chemin, resolution?.Systeme ?? systemeScript ?? "", resolution?.Emulateur, resolution?.Coeur, origine, modeDejaPose, avecMode: true, plafond.Token)
                .ConfigureAwait(false);
            if (hebergement is null) return false;

            Demarrer(hebergement);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hote automatique : preparation interrompue, la partie part comme avant.");
            return false;
        }
    }

    // ─────────────────────────────── lancement direct ───────────────────────────────

    /// <summary>Ce qu'un lancement direct doit faire de l'hebergement : la ligne a lancer, puis demarrer ou abandonner.</summary>
    public sealed class Lancement
    {
        private readonly HebergementAutomatiqueService _service;
        private readonly Hebergement _hebergement;

        internal Lancement(HebergementAutomatiqueService service, Hebergement hebergement, string arguments)
        {
            _service = service;
            _hebergement = hebergement;
            Arguments = arguments;
        }

        /// <summary>La ligne du lanceur, avec « -netplaymode host ».</summary>
        public string Arguments { get; }

        /// <summary>Le lanceur est parti : l'annonce, le suivi et la remise en etat des cles.</summary>
        public void Demarrer() => _service.Demarrer(_hebergement);

        /// <summary>Le lanceur n'a pas demarre : les cles posees sont rendues tout de suite.</summary>
        public void Abandonner() => _service.Reparer();
    }

    /// <summary>
    /// AU LANCEMENT DIRECT (<see cref="LancementDirect.Lancer"/>). Null : le lancement est celui d'avant. Appel synchrone, plafonne
    /// a 3 s (relais en cache en regime normal) : les appelants n'ont pas de contexte asynchrone.
    /// </summary>
    public Lancement? PreparerLancementDirect(string arguments, string systeme, string cheminRom)
    {
        try
        {
            Reparer();
            var (emulateur, coeur, netplay) = DecisionHebergement.LireLesArguments(arguments);
            var origine = _partie?.Prevoir(cheminRom);
            using var plafond = new CancellationTokenSource(PlafondDePreparation);
            var hebergement = Task.Run(
                    () => PreparerAsync(cheminRom, systeme, emulateur, coeur, origine, netplay, avecMode: false, plafond.Token), plafond.Token)
                .WaitAsync(PlafondDePreparation + TimeSpan.FromSeconds(1)).GetAwaiter().GetResult();
            return hebergement is null
                ? null
                : new Lancement(this, hebergement, arguments + " " + string.Join(' ', NetplayHostService.ArgumentsDeLHote));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Hote automatique : preparation du lancement direct interrompue, la partie part comme avant.");
            Reparer();
            return null;
        }
    }

    // ─────────────────────────────── le coeur commun ───────────────────────────────

    private DecisionHebergement.Spectateurs ReglageDesSpectateurs()
    {
        lock (_verrou) return ReglageValide(_spectateurs, _spectateursLusLe, DateTime.UtcNow);
    }

    private bool OptionAllumee() => _options.CurrentValue.NelfePlay.HostAuto;

    /// <summary>Decision, preparation, cles d'ES notees puis posees, canal du Deck. Null : lancement d'avant.</summary>
    private async Task<Hebergement?> PreparerAsync(
        string chemin, string systeme, string? emulateur, string? coeur, string? origine, bool netplayDejaDemande, bool avecMode, CancellationToken ct)
    {
        var raison = DecisionHebergement.Decider(new DecisionHebergement.Entree(
            OptionAllumee(), origine, emulateur, coeur, netplayDejaDemande,
            MachineAppairee: !string.IsNullOrEmpty(_machine.GetCredential()), Spectateurs: ReglageDesSpectateurs()));
        if (raison != DecisionHebergement.Raison.Oui)
        {
            // Une partie du joueur ou une option eteinte sont le cas courant : pas de bruit.
            if (raison is DecisionHebergement.Raison.OptionEteinte or DecisionHebergement.Raison.PartieDuJoueur or DecisionHebergement.Raison.DejaEnNetplay)
                _logger.LogDebug("Hote automatique : {Rom} lance comme avant ({Raison}).", Path.GetFileName(chemin), raison);
            else
                _logger.LogInformation("Hote automatique : {Rom} lance comme avant ({Raison}, {Emulateur}/{Coeur}).", Path.GetFileName(chemin), raison, emulateur ?? "-", coeur ?? "-");
            return null;
        }

        var preparation = await _hote.PreparerAsync(_agent.Status.Pseudo ?? "", ct).ConfigureAwait(false);
        long generation;
        lock (_verrou) generation = ++_generation;

        // Le journal AVANT l'ecriture : une API qui tombe entre les deux rend des cles qui n'ont pas change, sans dommage.
        IReadOnlyList<RemiseEnEtatDesReglagesEs.Note> notes = [];
        var ecrit = _es.Update(doc =>
        {
            notes = RemiseEnEtatDesReglagesEs.Poser(doc, preparation.Reglages, avecMode);
            EcrireLeJournal(new RemiseEnEtatDesReglagesEs.Journal(notes));
            return true;
        }, ct);
        if (!ecrit)
        {
            _logger.LogWarning("Hote automatique : es_settings.cfg illisible ou refuse, {Rom} lance comme avant.", Path.GetFileName(chemin));
            Reparer();
            return null;
        }

        _hote.PreparerLeCanalDuDeck(chemin);
        _logger.LogInformation("Hote automatique : {Rom} part en hote netplay ({Coeur}, {Origine}), spectateurs seuls.",
            Path.GetFileName(chemin), coeur, origine);
        return new Hebergement(preparation, chemin, systeme, coeur ?? "", generation, DateTime.Now.AddSeconds(-2));
    }

    /// <summary>L'annonce silencieuse, le suivi de la session et la remise en etat des cles, detaches : le jeu ne les attend pas.</summary>
    private void Demarrer(Hebergement h)
    {
        _ = Task.Run(() => RendreQuandLEmulateurParaitAsync(h), CancellationToken.None);
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await AnnoncerAsync(h).ConfigureAwait(false)) return;
                // Un hebergement aux SPECTATEURS seuls : le mot de passe joueur n'est jamais rapporte (la partie resterait certifiee).
                _hote.SuivreLaSession(h.Preparation, h.CheminRom, h.Coeur, autoriserAJouer: false, encoreLaDerniere: () => EstLaDerniere(h.Generation));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hote automatique : annonce de la partie interrompue.");
            }
        }, CancellationToken.None);
    }

    private bool EstLaDerniere(long generation)
    {
        lock (_verrou) return generation == _generation;
    }

    /// <summary>
    /// ANNONCE SILENCIEUSE : <c>agent/live/announce</c> est la route de la BORNE (appel machine vers compte), qui cree la ligne de
    /// session sans notifier personne (la notification est dans la route du navigateur). <c>source = auto</c> dit au site que c'est
    /// un hebergement automatique ; sa reponse peut porter <c>spectators</c> (« everyone », « followed », « none »).
    /// </summary>
    private async Task<bool> AnnoncerAsync(Hebergement h)
    {
        var credential = _machine.GetCredential();
        if (string.IsNullOrEmpty(credential)) return false;
        try
        {
            using var client = _httpFactory.CreateClient();
            client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/'));
            client.Timeout = TimeSpan.FromSeconds(8);
            client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
            using var corps = new StringContent(
                JsonSerializer.Serialize(new { game = CleDuJeu(h.CheminRom, h.Systeme), system = h.Systeme, join = "none", source = "auto" }),
                Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/live/announce", corps).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                _logger.LogInformation("Hote automatique : partie non annoncee (HTTP {Code}), pas de session a suivre.", (int)reponse.StatusCode);
                return false;
            }

            try
            {
                using var doc = JsonDocument.Parse(await reponse.Content.ReadAsStringAsync().ConfigureAwait(false));
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("spectators", out var s) && s.ValueKind == JsonValueKind.String)
                {
                    lock (_verrou)
                    {
                        _spectateurs = DecisionHebergement.LireSpectateurs(s.GetString());
                        _spectateursLusLe = DateTime.UtcNow;
                    }
                }
            }
            catch (JsonException)
            {
                // Une reponse sans reglage : tout le monde, comme avant.
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Hote automatique : partie non annoncee, pas de session a suivre.");
            return false;
        }
    }

    /// <summary>
    /// La cle du jeu de la plateforme : celle que le WRAPPER pose sur une partie (alias.json du systeme, nom normalise), la meme que
    /// celle du panneau de classement (<c>LeaderboardInputService.CalculerLaCle</c>) ; a defaut le nom normalise du fichier.
    /// </summary>
    private string CleDuJeu(string chemin, string systeme)
    {
        var brut = Path.GetFileNameWithoutExtension(chemin);
        try
        {
            if (brut.Length > 0 && systeme.Length > 0)
            {
                var def = _wrapper.ResolveDefinitionFor(brut, systeme);
                if ((def.AliasMatched || def.DefinitionExists) && !string.IsNullOrWhiteSpace(def.Rom))
                    return def.Rom.Trim().ToLowerInvariant();
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hote automatique : resolveur du wrapper indisponible pour {Jeu}.", brut);
        }
        return GamelistIdentity.Slugifier(brut);
    }

    // ─────────────────────────────── remise en etat ───────────────────────────────

    private async Task RendreQuandLEmulateurParaitAsync(Hebergement h)
    {
        try
        {
            var limite = DateTime.UtcNow + PatienceApparition;
            while (DateTime.UtcNow < limite && !EmulateurLa(h.Depart))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }

            // Le lanceur relit es_settings tout au debut : quand l'emulateur parait, c'est fait ; deux secondes de marge. Au bout
            // d'une minute sans emulateur, rendu quand meme : des cles qui trainent feraient du lancement suivant une partie netplay.
            await Task.Delay(Marge).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // On rend quoi qu'il arrive.
        }

        if (EstLaDerniere(h.Generation)) Reparer();
    }

    /// <summary>Rend les cles notees au journal (sans toucher a celles qu'un autre a changees), puis efface le journal. Vrai si quelque chose a ete rendu.</summary>
    internal bool Reparer()
    {
        lock (_verrou)
        {
            var journal = LireLeJournal();
            if (journal is null) return false;
            try
            {
                var rendu = false;
                _es.Update(doc => rendu = RemiseEnEtatDesReglagesEs.Rendre(doc, journal.Cles));
                File.Delete(_cheminDuJournal);
                if (rendu) _logger.LogInformation("Hote automatique : {Nombre} cles d'es_settings.cfg rendues.", journal.Cles.Count);
                return rendu;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Hote automatique : cles d'es_settings.cfg non rendues, nouvel essai au prochain lancement.");
                return false;
            }
        }
    }

    private void EcrireLeJournal(RemiseEnEtatDesReglagesEs.Journal journal)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_cheminDuJournal)!);
        var provisoire = _cheminDuJournal + ".tmp";
        File.WriteAllText(provisoire, RemiseEnEtatDesReglagesEs.Serialiser(journal), new UTF8Encoding(false));
        File.Move(provisoire, _cheminDuJournal, overwrite: true);
    }

    private RemiseEnEtatDesReglagesEs.Journal? LireLeJournal()
    {
        try
        {
            return File.Exists(_cheminDuJournal) ? RemiseEnEtatDesReglagesEs.Lire(File.ReadAllText(_cheminDuJournal)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

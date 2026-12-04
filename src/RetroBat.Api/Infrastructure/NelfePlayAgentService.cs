using System.Net;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// Agent local Nelfe Play : la borne va CHERCHER ce que le joueur a acquis.
///
/// Rien n'est pousse depuis l'exterieur - c'est APIExpose qui interroge
/// nelfeplay.com en HTTPS sortant, avec le credential de l'appareil appaire.
/// Pour chaque demande d'installation, l'agent recupere le paquet CHIFFRE et
/// une licence scellee POUR CETTE MACHINE, verifie l'empreinte du paquet, puis
/// installe un PLACEHOLDER dans roms/&lt;systeme&gt;/ : le jeu apparait dans
/// EmulationStation, mais la ROM en clair n'existe nulle part sur le disque.
///
/// Le dechiffrement n'a lieu qu'au lancement (chaine on-the-fly du pack
/// manager), et le clair est efface juste apres - voir docs/10.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class NelfePlayAgentService : BackgroundService
{
    private const string PlaceholderMarker = "NELFEPLAY_ENCRYPTED_ROM_PLACEHOLDER_v1";
    private const string ContainerMagic = "NPLAY1";

    /// <summary>
    /// Le serveur nomme ses champs en snake_case : system_id, target_file_name,
    /// content_key. « Insensible a la casse » ne suffit PAS a les reconnaitre -
    /// cette option rapproche systemId de SystemId, jamais system_id. Les champs
    /// restaient donc vides, et l'installation s'arretait faute de systeme et de
    /// nom de fichier, sans que rien ne dise pourquoi.
    ///
    /// La politique snake_case les relie ; l'insensibilite a la casse reste,
    /// pour que les champs deja nommes autrement continuent d'etre lus.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly NelfePlayDeviceStore _device;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<NelfePlayAgentService> _logger;
    private readonly RetroBat.Domain.Models.ApiContext _context;
    /// <summary>Qui decide du canal de remise d'un message. Absent, rien n'est remis.</summary>
    private readonly NelfePlayMessageRouter? _routeur;
    /// <summary>D'ou vient la langue de la borne. Absent, on annonce l'anglais.</summary>
    private readonly RetroBat.Domain.Services.EmulationStationSettingsService? _reglages;
    private string _langue = "";
    /// <summary>Ou deposer ce que le site joint au releve (points 5 et 6 du 14/11). Absent : rien ne change.</summary>
    private readonly SuiviDuSite? _suivi;
    private readonly string _packageRoot =
        Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay", "packages");

    public NelfePlayAgentService(
        NelfePlayDeviceStore device,
        IHttpClientFactory httpFactory,
        ILogger<NelfePlayAgentService> logger,
        RetroBat.Domain.Models.ApiContext context,
        NelfePlayMessageRouter? routeur = null,
        RetroBat.Domain.Services.EmulationStationSettingsService? reglages = null,
        SuiviDuSite? suivi = null)
    {
        _suivi = suivi;
        _reglages = reglages;
        _device = device;
        _httpFactory = httpFactory;
        _logger = logger;
        _context = context;
        _routeur = routeur;
    }

    /// <summary>Adresse du service Nelfe Play (surchargeable pour les tests).</summary>
    public static string BaseUrl { get; set; } = "https://nelfeplay.com";

    /// <summary>Intervalle entre deux relevés, en secondes.</summary>
    public static int PollSeconds { get; set; } = 300;

    /// <summary>Dernier resultat connu, expose par le controleur.</summary>
    public AgentStatus Status { get; private set; } = new();

    /// <summary>Le dernier releve de <c>agent/work</c> a-t-il rate (reseau, erreur du site, reponse illisible) ?</summary>
    private volatile bool _releveRate;

    /// <summary>L'heure du dernier releve <c>agent/work</c> abouti (ticks UTC, 0 : aucun).</summary>
    private long _dernierReleveReussiTicks;

    /// <summary>
    /// QUAND <c>agent/whats-new</c> FAIT FOI (point 6 du 14/11), le releve ne part plus toutes les 5 min : le quoi de neuf le
    /// demande quand la revision du travail change. Il en garde un au demarrage et un par heure : c'est lui qui dit au site
    /// la version, le nom et les coeurs de la borne, et les coeurs peuvent changer sans redemarrage.
    /// </summary>
    internal static readonly TimeSpan ReleveMinimal = TimeSpan.FromHours(1);

    /// <summary>Le releve periodique peut-il se taire ? Oui si le quoi de neuf suit la revision du travail et qu'un releve a abouti depuis moins d'une heure. Pur.</summary>
    internal static bool ReleveCouvert(bool travailSuivi, DateTime? dernierReleveReussiUtc, DateTime maintenantUtc)
        => travailSuivi && dernierReleveReussiUtc is { } dernier && maintenantUtc - dernier < ReleveMinimal;

    /// <summary>L'heure du dernier releve abouti, ou null.</summary>
    internal DateTime? DernierReleveReussiUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _dernierReleveReussiTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// L'adresse du releve : avec le curseur de la boite du relais, le site y joint la boite (point 5 du 14/11) ; un site
    /// d'avant ignore le parametre. Pur.
    /// </summary>
    internal static string AdresseDuReleve(long? curseurDeLaBoite)
        => curseurDeLaBoite is { } curseur ? "/api/v1/agent/work?inbox_since=" + Math.Max(0, curseur) : "/api/v1/agent/work";

    private string LabelPath => Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay", "label.txt");

    /// <summary>
    /// LE DERNIER PSEUDO CONNU DU COMPTE (2026-10-04). Le pseudo n'arrivait qu'avec un releve reussi :
    /// une API redemarree sans site ne savait plus au nom de qui la borne joue, et le panneau du
    /// classement n'affichait plus le joueur. Il est garde ici et repris au demarrage.
    /// </summary>
    private string PseudoPath => Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay", "pseudo.txt");

    /// <summary>
    /// Nom de CETTE machine, tel qu'il apparaitra dans le compte Nelfe Play.
    ///
    /// Une seule regle pour les deux mondes : le poste local est proprietaire
    /// du nom. En salle, HubManager le pousse quand l'exploitant renomme la
    /// borne ; chez un particulier - qui n'a pas HubManager - le nom de la
    /// machine Windows sert de defaut, et le joueur peut le remplacer depuis
    /// APIExpose. Nelfe Play ne fait que l'afficher.
    /// </summary>
    public string MachineLabel
    {
        get
        {
            try
            {
                if (File.Exists(LabelPath))
                {
                    var stored = File.ReadAllText(LabelPath).Trim();
                    if (stored.Length > 0)
                    {
                        return stored.Length > 120 ? stored[..120] : stored;
                    }
                }
            }
            catch (IOException)
            {
            }

            return Environment.MachineName;
        }
    }

    /// <summary>
    /// Fixe le nom local de la machine. Appele par HubManager au renommage
    /// d'une borne, ou par le joueur lui-meme s'il n'a pas de hub. Un nom vide
    /// remet le nom de la machine Windows.
    /// </summary>
    public void SetMachineLabel(string? label)
    {
        var trimmed = (label ?? string.Empty).Trim();
        Directory.CreateDirectory(Path.GetDirectoryName(LabelPath)!);

        if (trimmed.Length == 0)
        {
            if (File.Exists(LabelPath))
            {
                File.Delete(LabelPath);
            }

            return;
        }

        File.WriteAllText(LabelPath, trimmed.Length > 120 ? trimmed[..120] : trimmed);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        RetablirLePseudo();
        _ = Task.Run(() => BoucleDesRetenusAsync(stoppingToken), stoppingToken);
        var echecs = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_device.IsPaired
                    && !ReleveCouvert(_suivi?.Revision(SuiviDuSite.Travail, DateTime.UtcNow) is not null, DernierReleveReussiUtc, DateTime.UtcNow))
                {
                    await PollAsync(stoppingToken);
                    echecs = _releveRate ? echecs + 1 : 0;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Nelfe Play : releve impossible.");
                Status = Status with { LastError = exception.Message };
                echecs++;
            }

            // Recul apres echec (30 min au plus) et dispersion de 10 % (C-9, 14/11).
            await Task.Delay(CadenceDeFond.Prochaine(TimeSpan.FromSeconds(Math.Max(30, PollSeconds)), echecs, TimeSpan.FromMinutes(30)),
                stoppingToken);
        }
    }

    /// <summary>Cadence du tour des messages retenus (sans reseau tant que rien n'est retenu).</summary>
    internal static readonly TimeSpan TourDesRetenus = TimeSpan.FromSeconds(3);

    /// <summary>Calme exige avant d'afficher un message retenu : pas d'affichage entre deux lancements.</summary>
    internal static readonly TimeSpan CalmeAvantRemise = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Remet des la fin de la partie les messages que le routeur a retenus (23/11 : un message differe attendait le releve
    /// suivant, 5 min voire 1 h, ou expirait). Aucune requete tant que rien n'est retenu ; l'acquittement ne part que pour
    /// ce qui a ete affiche.
    /// </summary>
    private async Task BoucleDesRetenusAsync(CancellationToken ct)
    {
        if (_routeur is null)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TourDesRetenus, ct).ConfigureAwait(false);
                if (!_device.IsPaired || _routeur.EnAttente == 0)
                {
                    continue;
                }

                var remis = _routeur.RemettreAuRepos(CalmeAvantRemise);
                if (remis.Count == 0)
                {
                    continue;
                }

                // Les messages nes sur la borne (invitations) ne s'acquittent pas : la plateforme ne les connait pas.
                var aAcquitter = remis.Where(id => !NelfePlayMessageRouter.EstLocal(id)).ToList();
                if (aAcquitter.Count == 0)
                {
                    continue;
                }

                var credential = _device.GetCredential();
                using var client = CreateClient(credential);
                using var contenu = JsonContent.Create(new { ids = aAcquitter });
                using var reponse = await client.PostAsync("/api/v1/agent/messages/ack", contenu, ct).ConfigureAwait(false);
                if (!reponse.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Nelfe Play : acquittement des messages retenus refuse (HTTP {Code})", (int)reponse.StatusCode);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Nelfe Play : remise des messages retenus impossible");
            }
        }
    }

    /// <summary>Le pseudo garde, repris tant qu'aucun releve n'a reussi (machine appairee seulement).</summary>
    private void RetablirLePseudo()
    {
        try
        {
            if (!_device.IsPaired || !string.IsNullOrWhiteSpace(Status.Pseudo) || !File.Exists(PseudoPath)) return;
            var garde = File.ReadAllText(PseudoPath).Trim();
            if (garde.Length == 0) return;
            Status = Status with { Pseudo = garde };
            if (string.IsNullOrWhiteSpace(_context.PlayerPseudo)) _context.PlayerPseudo = garde;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Garde le pseudo du compte ; vide ou machine desappairee : l'efface.</summary>
    private void GarderLePseudo(string? pseudo)
    {
        try
        {
            var nouveau = (pseudo ?? string.Empty).Trim();
            if (nouveau.Length == 0)
            {
                if (File.Exists(PseudoPath)) File.Delete(PseudoPath);
                return;
            }

            if (File.Exists(PseudoPath) && File.ReadAllText(PseudoPath).Trim() == nouveau) return;
            Directory.CreateDirectory(Path.GetDirectoryName(PseudoPath)!);
            File.WriteAllText(PseudoPath, nouveau);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Nelfe Play : pseudo non garde sur le disque.");
        }
    }

    /// <summary>
    /// Un releve a la fois : la boucle, le quoi de neuf et l'appairage peuvent le demander ensemble, et deux releves
    /// paralleles installeraient deux fois le meme paquet.
    /// </summary>
    private readonly SemaphoreSlim _unReleveALaFois = new(1, 1);

    /// <summary>Releve immediat (appele aussi juste apres un appairage).</summary>
    public async Task PollAsync(CancellationToken cancellationToken)
    {
        await _unReleveALaFois.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReleverAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _unReleveALaFois.Release();
        }
    }

    private async Task ReleverAsync(CancellationToken cancellationToken)
    {
        var credential = _device.GetCredential();
        if (credential is null)
        {
            return;
        }

        using var client = CreateClient(credential);   // le nom machine (X-Nelfeplay-Label) est déjà posé par CreateClient
        // Rate jusqu'a preuve du contraire : la boucle recule apres un releve rate (C-9).
        _releveRate = true;
        using var response = await client.GetAsync(AdresseDuReleve(_suivi?.Curseur()), cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // Le compte a revoque cette machine (perdue, revendue, ou dont il
            // doute), ou il est suspendu : le credential ne vaut plus rien. On
            // l'efface au lieu de reinterroger indefiniment, et l'ecran dit
            // clairement qu'il faut re-appairer.
            _logger.LogWarning("Nelfe Play : cette machine n'est plus autorisee, appairage efface.");
            _device.Forget();
            GarderLePseudo(null);
            Status = new AgentStatus
            {
                Paired = false,
                LastPollUtc = DateTime.UtcNow,
                LastError = "revoked",
            };
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            Status = Status with { LastError = "work: HTTP " + (int)response.StatusCode };
            return;
        }

        var corps = await response.Content.ReadAsStringAsync(cancellationToken);
        var payload = JsonSerializer.Deserialize<WorkResponse>(corps, JsonOptions);
        if (payload is null || !payload.Ok)
        {
            return;
        }

        _releveRate = false;
        Interlocked.Exchange(ref _dernierReleveReussiTicks, DateTime.UtcNow.Ticks);

        // CE QUE LE SITE JOINT AU RELEVE (point 5 du 14/11) : directs suivis, avatars en attente, reconstruction, boite du
        // relais. Chaque champ traite fait taire son minuteur ; un champ absent (site d'avant) le laisse tourner.
        if (_suivi is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(corps);
                await _suivi.DistribuerAsync(document.RootElement, SuiviDuSite.Validite(TimeSpan.FromSeconds(Math.Max(30, PollSeconds))),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "Nelfe Play : suivi joint au releve illisible.");
            }
        }

        await RemettreLesMessagesAsync(client, payload, cancellationToken).ConfigureAwait(false);

        var installed = 0;
        foreach (var intent in payload.Intents ?? [])
        {
            var ok = await TryInstallAsync(client, intent, cancellationToken);
            if (ok)
            {
                installed++;
            }

            // ACQUITTEMENT, dans les deux cas.
            //
            // Le serveur ne REMET pas une demande d'installation, il la
            // RESERVE : sans accuse de reception, elle revient d'elle-meme a
            // expiration du bail. C'est ce qui la rend robuste a une machine
            // qui s'eteint au mauvais moment - mais sans acquittement du tout,
            // le meme paquet se retelechargeait et se reinstallait a chaque
            // tour, indefiniment, sur une machine ou tout allait bien.
            //
            // L'echec s'annonce aussi : le compte doit pouvoir dire POURQUOI un
            // jeu n'est pas arrive, et une demande qu'on retente en boucle sans
            // jamais dire qu'elle echoue est une panne muette.
            await ReportAsync(client, intent, ok, cancellationToken);
        }

        Status = new AgentStatus
        {
            Paired = true,
            PlayerCode = payload.PlayerCode,
            Pseudo = payload.Pseudo,
            Entitlements = payload.Entitlements?.Count ?? 0,
            LastPollUtc = DateTime.UtcNow,
            LastInstalled = installed,
            PendingIntents = (payload.Intents?.Count ?? 0) - installed,
            LastError = null,
        };
        // Propagate the paired account pseudo to the shared context so local scores
        // (console leaderboard) are attributed to the cabinet's NelfePlay identity.
        _context.PlayerPseudo = payload.Pseudo;
        GarderLePseudo(payload.Pseudo);

        if (installed > 0)
        {
            _logger.LogInformation("Nelfe Play : {Count} jeu(x) installe(s) depuis la bibliotheque du joueur.", installed);
        }

        // NB : le re-versement recovery « share datas » est porté par le REPORTER de
        // scoring (NelfePlayScoringReporter), pas ici : il fonctionne aussi pour les
        // machines ANONYMES, alors que /agent/work est lié à un compte.
    }


    /// <summary>
    /// Dit au compte ce qu'il est advenu d'une demande d'installation.
    ///
    /// Un acquittement rate n'est pas grave : la demande reviendra au prochain
    /// tour, et l'installation etant idempotente, elle se refera sans dommage.
    /// On ne fait donc pas echouer le releve pour autant.
    /// </summary>
    private async Task ReportAsync(
        HttpClient client,
        WorkIntent intent,
        bool installed,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(intent.Slug))
        {
            return;
        }

        try
        {
            var fields = new List<KeyValuePair<string, string>>
            {
                new("slug", intent.Slug),
                new("status", installed ? "installed" : "failed")
            };

            var version = intent.Package?.Version;
            if (!string.IsNullOrWhiteSpace(version))
            {
                fields.Add(new KeyValuePair<string, string>("package_version", version));
            }
            if (!installed)
            {
                fields.Add(new KeyValuePair<string, string>("message", "Installation impossible sur cette machine."));
            }

            using var form = new FormUrlEncodedContent(fields);
            using var response = await client.PostAsync("/api/v1/agent/report", form, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "Nelfe Play : accuse de reception refuse pour {Slug} ({Status}).",
                    intent.Slug,
                    (int)response.StatusCode);
            }
        }
        catch (Exception exception)
        {
            _logger.LogDebug(exception, "Nelfe Play : accuse de reception impossible pour {Slug}.", intent.Slug);
        }
    }


    /// <summary>Un nom de fichier ou de dossier simple : ni separateur, ni « . » ou « .. », ni caractere interdit. Pur.</summary>
    internal static bool NomSimple(string? nom)
        => !string.IsNullOrWhiteSpace(nom)
           && nom.Length <= 200
           && nom is not "." and not ".."
           && nom.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
           && nom.IndexOfAny(['/', '\\', ':']) < 0
           && nom == nom.Trim()
           && !nom.EndsWith('.');

    private static readonly HashSet<string> ExtensionsExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        ".bat", ".cmd", ".com", ".exe", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".lnk", ".url", ".scr", ".pif", ".msi", ".dll", ".cpl", ".reg", ".jar",
    };

    /// <summary>Une extension que Windows execute : jamais pour un fichier ecrit dans le dossier des roms. Pur.</summary>
    internal static bool ExtensionExecutable(string nom) => ExtensionsExecutables.Contains(Path.GetExtension(nom));

    private async Task<bool> TryInstallAsync(HttpClient client, WorkIntent intent, CancellationToken cancellationToken)
    {
        if (intent.Package is not { } package || intent.License is not { } license)
        {
            // Sans paquet ou sans licence pour cette machine, on n'installe
            // rien : le jeu reste visible dans la bibliotheque en ligne.
            _logger.LogInformation("Nelfe Play : {Slug} sans paquet livrable pour cette machine.", intent.Slug);
            return false;
        }

        var systemId = intent.SystemId;
        if (string.IsNullOrWhiteSpace(systemId) || string.IsNullOrWhiteSpace(package.TargetFileName))
        {
            return false;
        }

        // Ces noms viennent de la reponse du serveur et deviennent des chemins : des noms simples,
        // jamais un dossier parent, un chemin absolu ni un script.
        if (!NomSimple(intent.Slug) || !NomSimple(systemId) || !NomSimple(package.Version)
            || !NomSimple(package.TargetFileName) || ExtensionExecutable(package.TargetFileName))
        {
            _logger.LogWarning("Nelfe Play : paquet {Slug} refuse (nom de fichier, systeme ou version invalide).", intent.Slug);
            return false;
        }

        var packageDirectory = Path.Combine(_packageRoot, intent.Slug);
        Directory.CreateDirectory(packageDirectory);
        var packagePath = Path.Combine(packageDirectory, package.Version + ".nplay");

        using (var download = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (!download.IsSuccessStatusCode)
            {
                _logger.LogWarning("Nelfe Play : telechargement de {Slug} refuse (HTTP {Status}).", intent.Slug, (int)download.StatusCode);
                return false;
            }

            await using var source = await download.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(packagePath);
            await source.CopyToAsync(target, cancellationToken);
        }

        // Empreinte du paquet : ce qui a ete telecharge est bien ce que le
        // serveur a fabrique.
        if (!string.IsNullOrWhiteSpace(package.Sha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(packagePath, cancellationToken))).ToLowerInvariant();
            if (!string.Equals(actual, package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(packagePath);
                _logger.LogWarning("Nelfe Play : empreinte du paquet {Slug} invalide, installation abandonnee.", intent.Slug);
                return false;
            }
        }

        var header = ReadContainerHeader(packagePath);
        if (header is null)
        {
            File.Delete(packagePath);
            _logger.LogWarning("Nelfe Play : conteneur {Slug} illisible.", intent.Slug);
            return false;
        }

        // La licence n'est utile que si elle ouvre reellement ce paquet : on
        // descelle la cle de contenu ici, et on la re-scelle aussitot sous la
        // cle de la machine pour le lancement.
        byte[] contentKey;
        try
        {
            contentKey = _device.UnwrapContentKey(license.ContentKey);
        }
        catch (CryptographicException exception)
        {
            File.Delete(packagePath);
            _logger.LogWarning(exception, "Nelfe Play : licence de {Slug} inutilisable sur cette machine.", intent.Slug);
            return false;
        }

        try
        {
            WriteLocalLicense(packageDirectory, package, header, contentKey, license);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }

        WritePlaceholder(systemId, package.TargetFileName, intent, header);
        _logger.LogInformation(
            "Nelfe Play : {Slug} installe (systeme {System}, profil {Profile}) - ROM chiffree, dechiffrement au lancement.",
            intent.Slug,
            systemId,
            header.Profile);

        return true;
    }

    /// <summary>
    /// Licence locale : la cle de contenu re-scellee sous la cle de CETTE
    /// machine, avec ce qu'il faut pour dechiffrer au lancement. Le fichier est
    /// inutilisable ailleurs.
    /// </summary>
    private void WriteLocalLicense(string directory, WorkPackage package, ContainerHeader header, byte[] contentKey, WorkLicense issued)
    {
        var license = new LocalLicense
        {
            Profile = header.Profile,
            Cipher = header.Cipher,
            Iv = header.Iv,
            Tag = header.Tag,
            TargetFileName = header.TargetFileName,
            MasterFile = header.MasterFile,
            RomMd5 = header.RomMd5,
            CanonicalGroup = header.CanonicalGroup,
            SystemId = header.SystemId,
            ClearSize = header.ClearSize,
            PackageFile = package.Version + ".nplay",
            SealedContentKey = SealForThisMachine(contentKey),
            ExpiresAt = issued.ExpiresAt,
            DeviceId = issued.DeviceId,
            SessionId = issued.SessionId,
            SignedPayload = issued.Payload,
            Signature = issued.Signature,
        };

        File.WriteAllText(
            Path.Combine(directory, "license.json"),
            JsonSerializer.Serialize(license, new JsonSerializerOptions { WriteIndented = true }));
    }

    private string SealForThisMachine(byte[] contentKey)
        => _device.ProtectBytes(contentKey);

    /// <summary>
    /// Placeholder : un fichier leger a l'extension native, pour qu'
    /// EmulationStation liste le jeu, le scrape et le lance normalement. La
    /// ROM reelle n'existe qu'en clair, brievement, au lancement.
    /// </summary>
    private void WritePlaceholder(string systemId, string targetFileName, WorkIntent intent, ContainerHeader header)
    {
        var systemRoot = Path.Combine(RetroBatPaths.RomsRoot, systemId);
        Directory.CreateDirectory(systemRoot);
        var destination = Path.Combine(systemRoot, targetFileName);

        var payload = string.Join(
            Environment.NewLine,
            PlaceholderMarker,
            "This lightweight file keeps EmulationStation listing a Nelfe Play title.",
            "The real ROM stays encrypted until launch, then is wiped.",
            "system=" + systemId,
            "slug=" + intent.Slug,
            // L'edition suit jusqu'ici : une demo doit pouvoir se distinguer du
            // jeu complet dans la liste du joueur, sans quoi il croit posseder
            // ce qu'il n'a fait qu'essayer.
            "edition=" + (string.IsNullOrWhiteSpace(intent.Edition) ? "game" : intent.Edition),
            "md5=" + header.RomMd5,
            "group=" + header.CanonicalGroup,
            string.Empty);

        File.WriteAllText(destination, payload, Encoding.UTF8);
    }

    private ContainerHeader? ReadContainerHeader(string packagePath)
    {
        using var stream = File.OpenRead(packagePath);
        Span<byte> prologue = stackalloc byte[8];
        if (stream.Read(prologue) != prologue.Length
            || Encoding.ASCII.GetString(prologue[..6]) != ContainerMagic)
        {
            return null;
        }

        var headerLength = BitConverter.ToUInt16(prologue[6..]);
        var headerBytes = new byte[headerLength];
        if (stream.Read(headerBytes) != headerLength)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ContainerHeader>(headerBytes, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- Relais MEM Explorer -> NelfePlay (auth = credential d'appairage) ----

    /// <summary>Découvertes communauté (candidats en test) d'un jeu. (status, corps JSON).</summary>
    public async Task<(int status, string body)> MemCandidatesAsync(string system, string grp, CancellationToken ct)
    {
        var credential = ResolveMemCredential();
        if (credential is null) return (401, "{\"error\":\"not_paired\"}");
        using var client = CreateClient(credential);
        using var response = await client.GetAsync(
            $"/api/v1/agent/mem-candidates?system={Uri.EscapeDataString(system)}&grp={Uri.EscapeDataString(grp)}", ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Soumet une contribution .MEM (attribuée au compte appairé).</summary>
    public async Task<(int status, string body)> MemContributeAsync(string json, CancellationToken ct)
    {
        var credential = ResolveMemCredential();
        if (credential is null) return (401, "{\"error\":\"not_paired\"}");
        using var client = CreateClient(credential);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/v1/agent/mem-contribute", content, ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Vote works/broken sur un candidat communautaire.</summary>
    public async Task<(int status, string body)> MemCandidateTestAsync(string json, CancellationToken ct)
    {
        var credential = ResolveMemCredential();
        if (credential is null) return (401, "{\"error\":\"not_paired\"}");
        using var client = CreateClient(credential);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/v1/agent/mem-candidate-test", content, ct);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Le credential de la borne pour le quoi de neuf : appairage, sinon installation anonyme ; null sans l'un ni l'autre.</summary>
    internal string? CredentialDeLaBorne() => ResolveMemCredential();

    /// <summary>Un client vers le site avec les en-tetes du releve (nom, version, wrapper, coeurs, langue).</summary>
    internal HttpClient ClientDuSite(string? credential) => CreateClient(credential);

    /// <summary>La borne est-elle appairee a un compte ?</summary>
    internal bool Appairee => _device.IsPaired;

    /// <summary>Credential pour les actions .MEM : appairage compte SINON install anonyme (records-claim).</summary>
    private string? ResolveMemCredential()
    {
        var paired = _device.GetCredential();
        if (!string.IsNullOrEmpty(paired)) return paired;
        try
        {
            var path = System.IO.Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay", "anonymous.json");
            if (System.IO.File.Exists(path))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("credential", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String)
                    return c.GetString();
            }
        }
        catch { /* pas de credential anonyme */ }
        return null;
    }

    private HttpClient CreateClient(string? credential)
    {
        var client = _httpFactory.CreateClient();
        client.BaseAddress = new Uri(BaseUrl.TrimEnd('/'));
        client.Timeout = TimeSpan.FromMinutes(10);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (credential is not null)
        {
            client.DefaultRequestHeaders.Add("X-Nelfeplay-Device", credential);
        }
        // Le NOM de la machine part avec chaque appel : Nelfe Play l'affiche (« Mes machines »)
        // sans jamais le posséder - un renommage local se propage au relevé suivant.
        if (!string.IsNullOrEmpty(MachineLabel))
        {
            client.DefaultRequestHeaders.Add("X-Nelfeplay-Label", MachineLabel);
        }
        // Meme esprit que le nom : la borne DIT ce qu'elle est, la plateforme l'affiche. La
        // version repond a « est-il a jour ? » et l'etat du wrapper a « cette borne mesure-t-elle
        // quelque chose ? » - deux questions qu'on ne pouvait poser qu'au joueur jusqu'ici.
        if (!string.IsNullOrEmpty(CabinetState.Version))
        {
            client.DefaultRequestHeaders.Add("X-Nelfeplay-Version", CabinetState.Version);
        }
        client.DefaultRequestHeaders.Add("X-Nelfeplay-Wrapper", CabinetState.Wrapper);
        // Et avec quel coeur elle lancera chaque jeu ouvert : « double-dragon=fbneo,… ». Vide
        // tant que la collection World Scoring n'a pas tourne, et l'en-tete est alors omis.
        if (!string.IsNullOrEmpty(CabinetState.Coeurs))
        {
            client.DefaultRequestHeaders.Add("X-Nelfeplay-Cores", CabinetState.Coeurs);
        }
        // SA LANGUE. La plateforme compose ses messages avec : sans cela il faudrait publier une
        // release pour livrer le texte de chaque nouveau message, et le catalogue ne pourrait
        // plus grandir sans nous.
        if (!string.IsNullOrEmpty(Langue))
        {
            client.DefaultRequestHeaders.Add("X-Nelfeplay-Locale", Langue);
        }

        return client;
    }

    public sealed record AgentStatus
    {
        public bool Paired { get; init; }
        public string? PlayerCode { get; init; }
        public string? Pseudo { get; init; }
        public int Entitlements { get; init; }
        public DateTime? LastPollUtc { get; init; }
        public int LastInstalled { get; init; }

        /// <summary>
        /// Ce qui reste a faire apres ce releve.
        ///
        /// Sans ce chiffre, « 0 installe » se lit comme un echec alors qu'il
        /// veut presque toujours dire « rien a faire » - jeu deja pose, ou
        /// demande deja reservee. Zero installe ET zero en attente est un
        /// systeme au repos, pas un systeme en panne.
        /// </summary>
        public int PendingIntents { get; init; }

        public string? LastError { get; init; }
    }

    private sealed class LicenseKeyResponse
    {
        public bool Ok { get; set; }
        public string? Algorithm { get; set; }
        public string? PublicKey { get; set; }
    }

    private sealed class PairResponse
    {
        public bool Ok { get; set; }
        public string? Credential { get; set; }
        public string? DeviceId { get; set; }
    }

    /// <summary>
    /// La langue de cette borne, telle qu'EmulationStation la connait, resolue comme le fait
    /// deja le panneau de classement. Repli sur l'anglais : mieux vaut un message lisible par
    /// beaucoup qu'aucun message.
    /// </summary>
    private string Langue
    {
        get
        {
            if (_langue.Length > 0)
            {
                return _langue;
            }

            try
            {
                _langue = _reglages?.GetScrapingSettings().Language ?? "en";
            }
            catch (Exception)
            {
                _langue = "en";
            }

            return _langue = _langue.Length > 0 ? _langue : "en";
        }
    }

    private sealed class WorkResponse
    {
        public bool Ok { get; set; }
        public string? PlayerCode { get; set; }
        public string? Pseudo { get; set; }
        public List<JsonElement>? Entitlements { get; set; }
        public List<WorkIntent>? Intents { get; set; }

        /// <summary>Recovery « share datas » : le serveur reconstruit sa base et
        /// demande à la flotte de re-verser ses records auto-conservés.</summary>
        public bool Contribute { get; set; }

        /// <summary>Ce que la plateforme a a dire a cette borne, deja traduit.</summary>
        public List<WorkMessage>? Messages { get; set; }
    }

    /// <summary>Un message de la plateforme : son identifiant, son niveau, son texte.</summary>
    private sealed class WorkMessage
    {
        public string? Id { get; set; }
        public string? Kind { get; set; }
        public string? Level { get; set; }
        public string? Text { get; set; }
        public int Ttl { get; set; }
    }

    /// <summary>
    /// Range les messages recus, tente de les remettre, et acquitte CE QUI A ETE AFFICHE.
    ///
    /// Seuls les messages effectivement affiches sont acquittes : un message garde en attente
    /// doit revenir au releve suivant, sinon une borne eteinte au mauvais moment le perdrait.
    /// </summary>
    private async Task RemettreLesMessagesAsync(HttpClient client, WorkResponse payload, CancellationToken ct)
    {
        if (_routeur is null)
        {
            return;
        }

        try
        {
            var recus = (payload.Messages ?? [])
                .Where(m => !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Text))
                .Select(m => new NelfePlayMessageRouter.Message(
                    m.Id!, m.Kind ?? "", m.Level ?? "", m.Text!, m.Ttl > 0 ? m.Ttl : 3600))
                .ToList();
            _routeur.Recevoir(recus);

            var remis = _routeur.Remettre().Where(id => !NelfePlayMessageRouter.EstLocal(id)).ToList();
            if (remis.Count == 0)
            {
                return;
            }

            using var contenu = JsonContent.Create(new { ids = remis });
            using var reponse = await client.PostAsync("/api/v1/agent/messages/ack", contenu, ct).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode)
            {
                // L'acquittement a echoue : le serveur representera ces messages, et le routeur
                // les a deja retires de sa file. Ils seront donc reaffiches une fois. Mieux vaut
                // un doublon qu'un message perdu.
                _logger.LogDebug("Nelfe Play : acquittement des messages refuse (HTTP {Code})", (int)reponse.StatusCode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Nelfe Play : remise des messages impossible");
        }
    }

    private sealed class WorkIntent
    {
        public string Id { get; set; } = string.Empty;
        public string Slug { get; set; } = string.Empty;
        public string SystemId { get; set; } = string.Empty;
        public string InstallMode { get; set; } = string.Empty;

        /// <summary>« game » ou « demo ». Ce que le joueur a demande.</summary>
        public string Edition { get; set; } = "game";

        public WorkPackage? Package { get; set; }
        public WorkLicense? License { get; set; }
    }

    private sealed class WorkPackage
    {
        public string Version { get; set; } = "1";
        public string TargetFileName { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public string? Sha256 { get; set; }
        public long? SizeBytes { get; set; }
        public string EncryptionProfile { get; set; } = "gcm_full";
        public string? MasterFile { get; set; }
    }

    private sealed class WorkLicense
    {
        public string Algorithm { get; set; } = string.Empty;
        public string ContentKey { get; set; } = string.Empty;
        public string? IssuedAt { get; set; }
        public string? ExpiresAt { get; set; }
        public string? DeviceId { get; set; }
        public string? SessionId { get; set; }
        // Octets exactement signes par Nelfe Play (base64) et leur signature :
        // l'agent verifie ce qui a ete signe, sans re-serialiser du JSON.
        public string? Payload { get; set; }
        public string? Signature { get; set; }
    }

    private sealed class ContainerHeader
    {
        public int V { get; set; }
        public string Profile { get; set; } = "gcm_full";
        public string Cipher { get; set; } = "aes-256-gcm";
        public string Iv { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
        public string TargetFileName { get; set; } = string.Empty;
        public string? MasterFile { get; set; }
        public string RomMd5 { get; set; } = string.Empty;
        public string CanonicalGroup { get; set; } = string.Empty;
        public string SystemId { get; set; } = string.Empty;
        public long ClearSize { get; set; }
    }

    private sealed class LocalLicense
    {
        public string Profile { get; set; } = string.Empty;
        public string Cipher { get; set; } = string.Empty;
        public string Iv { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
        public string TargetFileName { get; set; } = string.Empty;
        public string? MasterFile { get; set; }
        public string RomMd5 { get; set; } = string.Empty;
        public string CanonicalGroup { get; set; } = string.Empty;
        public string SystemId { get; set; } = string.Empty;
        public long ClearSize { get; set; }
        public string PackageFile { get; set; } = string.Empty;
        public string SealedContentKey { get; set; } = string.Empty;
        // Ce qui rend la licence OPPOSABLE au lancement.
        public string? ExpiresAt { get; set; }
        public string? DeviceId { get; set; }
        public string? SessionId { get; set; }
        public string? SignedPayload { get; set; }
        public string? Signature { get; set; }
    }
}

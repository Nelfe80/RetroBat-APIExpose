using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Hubs;
using RetroBat.Domain.Interfaces;
using RetroBat.Domain.Events;
using RetroBat.Providers.MameOutputs;
using RetroBat.Providers.EmulationStation;
using RetroBat.Providers.Hi2Txt;
using RetroBat.Providers.RetroArchWrapper;
using RetroBat.MediaStore;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;
using RetroBat.Domain.Models;
using RetroBat.Domain.Paths;
using RetroBat.Domain.Services;
using System.Reflection;
using System.Text.Json.Serialization;
using RetroBat.Api.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

// --hide-console: the ES start hook launches the exe directly and lets it hide
// its own window (PowerShell -WindowStyle Hidden tripped antivirus ClickFix
// heuristics, and start /MIN alone leaves a visible window behind ES).
if (args.Any(arg => string.Equals(arg, "--hide-console", StringComparison.OrdinalIgnoreCase)))
{
    RetroBat.Api.Infrastructure.ConsoleWindowNative.Hide();
}

// LA DESINSTALLATION PROPRE (2026-10-17) : lancee par le desinstalleur avant qu'il supprime ses fichiers, sans demarrer
// l'API. Elle retire la collection World Scoring, les reglages d'APIExpose dans ES et les donnees du dossier, et garde les
// medias, l'identite de la borne et les replays (Desinstallation).
if (args.Any(arg => string.Equals(arg, RetroBat.Api.Infrastructure.Desinstallation.Argument, StringComparison.OrdinalIgnoreCase)))
{
    return RetroBat.Api.Infrastructure.Desinstallation.Executer();
}

// LES MANETTES COMME ES LES VOIT (2026-10-26) : l'API se relance avec cet argument au moment d'une partie lancee sans ES.
// Le processus enumere les manettes avec le SDL et les reglages d'ES, ecrit la liste et sort, sans rien demarrer d'autre.
// A part parce que le lecteur de manettes de l'API tient deja ce SDL avec d'autres reglages. Voir EsManettes.
if (args.Any(arg => string.Equals(arg, RetroBat.Api.Netplay.EsManettes.Argument, StringComparison.OrdinalIgnoreCase)))
{
    return RetroBat.Api.Netplay.EsManettes.Executer();
}

var testModeRequested = args.Any(arg =>
    string.Equals(arg, "--test-mode", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(arg, "/test-mode", StringComparison.OrdinalIgnoreCase) ||
    string.Equals(arg, "test-mode", StringComparison.OrdinalIgnoreCase));

// Diagnostic du demarrage (RetroBat.Api.Diagnostic.exe) :
//   --diagnostic-mode               journal fatal dans la session de diagnostic, rien d'autre ne change ;
//   --diagnostic-config "<fichier>" configuration chargee APRES appsettings.json (logs detailles) ;
//   --self-test                     verifie ce qu'il faut pour demarrer, sans demarrer (code 0 si bon).
// Ces arguments sont retires de ceux passes a ASP.NET, dont le lecteur de ligne de commande les
// prendrait pour des cles de configuration.
var diagnosticMode = args.Any(arg => string.Equals(arg, "--diagnostic-mode", StringComparison.OrdinalIgnoreCase));
var selfTestRequested = args.Any(arg => string.Equals(arg, "--self-test", StringComparison.OrdinalIgnoreCase));
string? diagnosticConfigPath = null;
var hostArgList = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (string.Equals(arg, "--diagnostic-config", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 < args.Length) diagnosticConfigPath = Path.GetFullPath(args[++i]);
        continue;
    }
    if (string.Equals(arg, "--test-mode", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "/test-mode", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "test-mode", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "--hide-console", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "--diagnostic-mode", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(arg, "--self-test", StringComparison.OrdinalIgnoreCase))
    {
        continue;
    }
    hostArgList.Add(arg);
}
var hostArgs = hostArgList.ToArray();

// UNE SEULE API PAR SESSION (2026-10-18, theJim) : avant le journal, les services et le port. Voir InstanceUnique.
using var instanceUnique = selfTestRequested ? null : RetroBat.Api.Infrastructure.InstanceUnique.Prendre(
    RetroBat.Api.Infrastructure.InstanceUnique.AttenteDeLaPrecedente,
    () => Console.WriteLine("Une autre APIExpose tourne : attente de sa sortie (10 s au plus)..."));
if (!selfTestRequested && instanceUnique is null)
{
    RetroBat.Api.Infrastructure.InstanceUnique.Annoncer();
    return 0;
}

// Le journal fatal est pret AVANT l'hote : une exception pendant CreateBuilder, Build ou Run
// (Kestrel qui ne peut pas ecouter, un service qui echoue a demarrer) y laisse sa trace.
RetroBat.Api.Infrastructure.StartupFatalLog.Configure(diagnosticMode || diagnosticConfigPath is not null, diagnosticConfigPath, args);
RetroBat.Api.Infrastructure.StartupFatalLog.Register();
// Avant toute fenetre : une surimpression qui echoue ne doit jamais faire tomber l'API.
RetroBat.Api.Infrastructure.OverlayUiGuard.Installer();

var builder = WebApplication.CreateBuilder(hostArgs);

builder.Configuration
    .AddJsonFile(Path.Combine(RetroBatPaths.PluginRoot, "appsettings.json"), optional: true, reloadOnChange: true);
if (diagnosticConfigPath is not null)
{
    // En dernier : ses niveaux de logs et sa console l'emportent sur la configuration de la borne.
    builder.Configuration.AddJsonFile(diagnosticConfigPath, optional: false, reloadOnChange: false);
}

if (testModeRequested)
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["ApiExpose:TestMode:Enabled"] = "true"
    });
}

var logConfig = builder.Configuration.GetSection("ApiExpose:Logging");
var consoleLoggingEnabled = logConfig.GetValue("ConsoleEnabled", true);
if (!consoleLoggingEnabled)
{
    builder.Logging.ClearProviders();
}

// General runtime file log: APIExpose runs hidden (--hide-console) so console output
// is lost. This captures every existing _logger.LogXxx into .log/apiexpose-runtime.log
// so incidents like a black marquee after a media migration are diagnosable.
// Jamais en auto-test : le journal est vide au demarrage, et celui de l'API en service y passerait.
if (logConfig.GetValue("FileEnabled", true) && !selfTestRequested)
{
    var minLevel = Enum.TryParse<LogLevel>(logConfig.GetValue("MinimumLevel", "Information"), ignoreCase: true, out var parsed)
        ? parsed
        : LogLevel.Information;
    var filePathRaw = logConfig.GetValue("FilePath", ".log/apiexpose-runtime.log")!;
    var filePath = Path.IsPathRooted(filePathRaw) ? filePathRaw : Path.Combine(RetroBatPaths.PluginRoot, filePathRaw);
    var resetOnStartup = logConfig.GetValue("ResetRuntimeLogsOnStartup", true);

    // let our own logs (down to the configured level) reach the file; keep the
    // framework's own chatter at Warning so the runtime log stays readable.
    var frameworkLevel = Enum.TryParse<LogLevel>(logConfig.GetValue("FrameworkMinimumLevel", "Warning"), ignoreCase: true, out var parsedFramework)
        ? parsedFramework
        : LogLevel.Warning;
    builder.Logging.SetMinimumLevel(minLevel);
    builder.Logging.AddFilter("RetroBat", minLevel);
    builder.Logging.AddFilter("Microsoft", frameworkLevel);
    builder.Logging.AddFilter("System", frameworkLevel);
    builder.Logging.AddProvider(new RuntimeFileLoggerProvider(filePath, minLevel, resetOnStartup));
}

builder.Services.Configure<ApiExposeOptions>(builder.Configuration.GetSection("ApiExpose"));
builder.Services.Configure<EmulationStationWatcherOptions>(builder.Configuration.GetSection("ApiExpose:EmulationStationWatcher"));

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: true));
    });
// Overlays and SDK pages (OBS Browser Source, file:// or local http origins) consume
// this loopback-only API cross-origin; without CORS every browser fetch is blocked.
// Origines acceptees.
//
// « N'importe laquelle » etait le reglage d'une API qu'on croyait cantonnee a
// la machine. Elle ne l'est pas : tout onglet ouvert sur le poste peut la
// joindre. On accepte donc la boucle locale - d'ou viennent les overlays et les
// outils - la plateforme, et ce que la configuration ajoute explicitement.
//
// Cette liste ne protege PAS a elle seule : un navigateur envoie quand meme une
// requete « simple » et n'en cache que la reponse. C'est la garde d'ecriture,
// plus bas, qui fait le travail. Celle-ci evite seulement qu'un site lise ce
// qui se passe sur la machine du joueur.
var allowedOrigins = (builder.Configuration["Security:AllowedOrigins"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy
        .SetIsOriginAllowed(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed))
            {
                return false;
            }

            if (parsed.IsLoopback)
            {
                return true;
            }

            if (parsed.Scheme == Uri.UriSchemeHttps
                && (parsed.Host.Equals("nelfetech.com", StringComparison.OrdinalIgnoreCase)
                    || parsed.Host.EndsWith(".nelfetech.com", StringComparison.OrdinalIgnoreCase)
                    || parsed.Host.Equals("nelfeplay.com", StringComparison.OrdinalIgnoreCase)
                    || parsed.Host.EndsWith(".nelfeplay.com", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase);
        })
        .AllowAnyHeader()
        .AllowAnyMethod());
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    var apiVersion = Assembly.GetExecutingAssembly()
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "APIExpose - RetroBat Local API",
        Version = apiVersion,
        Description =
            "Local API of the APIExpose plugin for RetroBat / EmulationStation.\n\n" +
            "**Service status: `GET /api/v1/status`** (API, WebSocket, EmulationStation, manager gates).\n" +
            "**Real-time streams: `GET /api/v1/ws/streams`** then `ws://127.0.0.1:12345/ws[/{stream}]`.\n\n" +
            "Contract policy: additive JSON only (no field is ever removed or renamed); the " +
            "/addgames payload sent to EmulationStation is frozen; /reloadgames is never used as an " +
            "automatic refresh. The groups below follow the manager logic of the EmulationStation " +
            "menu: a manager switched OFF disables every feature of its branch.\n\n" +
            "Full documentation: https://nelfe80.github.io/RetroBat-APIExpose/"
    });

    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        options.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
    }

    // Nested DTOs reuse short names across services (MameCfgDeployService.Report
    // vs FbneoRmpDeployService.Report): the default schemaId (simple name)
    // collides and the whole swagger.json generation returns 500.
    options.CustomSchemaIds(type => type.IsNested && type.DeclaringType is not null
        ? $"{type.DeclaringType.Name}{type.Name}"
        : type.Name);

    options.DocumentFilter<RetroBat.Api.Infrastructure.SwaggerTagOrderDocumentFilter>();
    options.OperationFilter<RetroBat.Api.Infrastructure.SwaggerParameterExamplesOperationFilter>();
});

// Core Services
var eventBus = new SimpleEventBus();
builder.Services.AddSingleton<IEventBus>(eventBus);

builder.Services.AddSingleton<WebSocketConnectionManager>();
// Netplay. Le choix du relais garde sa mesure une journee, d'ou le singleton.
builder.Services.AddSingleton<RetroBat.Api.Netplay.NetplayRelayPicker>();
builder.Services.AddSingleton<RetroBat.Api.Netplay.NetplayLobbyClient>();
builder.Services.AddSingleton<RetroBat.Api.Netplay.NetplayHostService>();
builder.Services.AddSingleton<RetroBat.Api.Netplay.NetplayGuestService>();
// « Je regarde le direct X » : un seul etat pour toute l'application, sinon la facade et
// l'overlay pourraient viser deux seances differentes.
builder.Services.AddSingleton<RetroBat.Api.Netplay.LiveSpectateState>();
builder.Services.AddSingleton<RetroBat.Api.Netplay.LiveReactionUploader>();
// La foule : un seul modele partage entre le sondeur qui l'alimente et le HUD qui la dessine.
builder.Services.AddSingleton<RetroBat.Api.Netplay.LiveCrowdModel>();
builder.Services.AddHostedService<RetroBat.Api.Netplay.LiveCrowdPoller>();
// Le spectateur pilote son avatar dans la foule avec les directions du panel : local, et
// seulement quand sa manette est libre (direct regarde sans droit de jouer).
builder.Services.AddHostedService<RetroBat.Api.Netplay.LiveCrowdInputService>();
builder.Services.AddSingleton<MediaRuntimeState>();
builder.Services.AddSingleton<StartupOverlayService>();
builder.Services.AddSingleton<LiveContestOverlayService>();
builder.Services.AddHttpClient();
// La liaison avec NelfePlay, notee a chaque echange quel que soit le service (pastille du panneau).
builder.Services.ConfigureHttpClientDefaults(client =>
    client.AddHttpMessageHandler(() => new RetroBat.Api.Infrastructure.LiaisonNelfePlayHandler()));
// LES REPONSES JSON DE NELFEPLAY.COM ARRIVENT COMPRESSEES (2026-10-03). La borne ne demandait pas
// gzip : un classement de 200 lignes pesait 8,9 Ko au lieu de 2 Ko, et de meme chaque prevol,
// profil et verdict. Seulement sur ces deux clients : le client par defaut telecharge aussi des
// replays en .gz qu'il doit recevoir tels quels, et un serveur peut les annoncer en Content-Encoding.
foreach (var clientCompresse in new[] { RetroBat.Api.Leaderboard.LeaderboardClient.HttpClientName, nameof(NelfePlayScoringReporter) })
{
    builder.Services.AddHttpClient(clientCompresse)
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
}
builder.Services.AddSingleton<LiveContestClientService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LiveContestClientService>());
// Agent Nelfe Play : la borne va chercher les jeux acquis par le joueur.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayDeviceStore>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayAgentService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NelfePlayAgentService>());
// Charge du 14/11 (points 5 et 6 du site) : ce que le site joint au releve, et le quoi de neuf qui remplace sept minuteurs.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.SuiviDuSite>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.QuoiDeNeufService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.QuoiDeNeufService>());
// Canal RAM communautaire : pull périodique des .MEM publiés sur RetroBat-RAM-Community
// vers le dossier RAM local (lecture seule, n'écrase pas l'officiel). Réglages : ApiExpose:CommunityRam.
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.CommunityRamSyncService>();
// Data Pack OFFICIEL : pull fichier par fichier du depot RetroBat-DataPack (ram, dynpanels,
// gamelist, controls, ...) et des bases par systeme de sa release « gamelist ». Ecrase
// l'officiel, n'efface jamais. Singleton aussi : la maintenance le declenche a la demande.
// Le panneau de classement, a gauche du menu de jeu d'EmulationStation. Il lit la charte du
// theme actif et les glyphes de boutons d'ES : il ne les imite pas.
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.LeaderboardClient>();
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.LeaderboardSocialClient>();
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.LeaderboardRankHistory>();
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.ChallengeHudService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Leaderboard.ChallengeHudService>());
// Les defis de speedrun (prototype Sonic, lot S3) : session, evaluateur branche sur le flux du wrapper, contrat du HUD.
// Le catalogue vient de l'index du site ; meme client prudent que l'index des jeux ouverts.
builder.Services.AddSingleton<RetroBat.Api.Speedrun.CatalogueDesDefis>();
builder.Services.AddHostedService<RetroBat.Api.Speedrun.IndexDesDefisService>();
builder.Services
    .AddHttpClient(RetroBat.Api.Speedrun.IndexDesDefisService.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
// Le jeu d'abord pendant un defi : RetroArch au-dessus de la normale, ES en dessous (mesure du 01/11).
builder.Services.AddSingleton<RetroBat.Api.Speedrun.IPrioritesDuJeu, RetroBat.Api.Speedrun.PrioritesDuJeuWindows>();
builder.Services.AddSingleton<RetroBat.Api.Speedrun.SpeedrunSessionService>();
// MASS RUN (lot L2) : la salle d'essai et le canal avec le coeur hote.
builder.Services.AddSingleton<RetroBat.Api.MassRun.MassRunService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Speedrun.SpeedrunSessionService>());
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.LeaderboardOverlayService>();
// LES ECRANS DU WORLD SCORING (P-D7, 10/11) : le depart et le bilan d'un defi, dans la famille des ecrans MULTIPLAYER.
builder.Services.AddSingleton<RetroBat.Api.Leaderboard.WorldScoringEcransService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Leaderboard.WorldScoringEcransService>());
builder.Services.AddHostedService<RetroBat.Api.Leaderboard.LeaderboardInputService>();
// LE LECTEUR DE MANETTES DEMARRE AVEC LE PANNEAU (2026-10-04). Les services demarrent l'un apres
// l'autre ; place apres les deploiements de fichiers, il ne lisait le panel que onze secondes
// apres le lancement de l'API, et l'appui long restait sans effet. Il ne depend que du bus.
builder.Services.AddHostedService<PanelInputWatcherService>();

// La borne prend la derniere version publiee au lancement, quand rien ne tourne.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.SelfUpdateService>();
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.SelfUpdateHostedService>();
// La nocturne corrigee de RetroArch, installee des qu'aucun jeu ne tourne (2026-10-16).
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.RetroArchNelfePlayService>();
// Combien d'objets fenetre et graphiques l'API tient : la trace d'une fuite, dans le journal.
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.GuiResourceMonitorService>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.DataPackSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.DataPackSyncService>());
// Releve d'audience : ce qui est joue et combien de temps, jamais par qui.
//
// L'interrupteur est reel : une mesure qu'on ne peut pas eteindre n'est pas une
// mesure, c'est une surveillance. Il se coupe dans appsettings sous
// ApiExpose:NelfePlay:PlayReportingEnabled.
RetroBat.Api.Infrastructure.NelfePlayPlayReporter.Enabled =
    builder.Configuration.GetValue("ApiExpose:NelfePlay:PlayReportingEnabled", true);
var nelfePlayBaseUrl = builder.Configuration.GetValue<string>("ApiExpose:NelfePlay:BaseUrl");
if (!string.IsNullOrWhiteSpace(nelfePlayBaseUrl))
{
    RetroBat.Api.Infrastructure.NelfePlayAgentService.BaseUrl = nelfePlayBaseUrl;
}
// Connexion d'une machine a un compte, sans code a recopier : la machine
// demande, une personne connectee accorde.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayLinkService>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayPlayReporter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NelfePlayPlayReporter>());
// Joueur de session (Lot 6 / Station) : code joueur RGPC posé au check-in par le hub,
// lu par le reporter pour attribuer le record certifié au joueur + tag salle.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayScoringSessionService>();
// Scoring certifié - enrôlement de la clé d'appareil, ticket de session, capture
// attestation + score (soumission du passeport = étape 3c).
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NvramSnapshotService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NvramSnapshotService>());
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.BiosFingerprintService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.BiosFingerprintService>());
// Reglages certifies poses avant le chargement du jeu (option NelfePlay.ForceCertifiedSettings).
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.CertifiedSettingsService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.CertifiedSettingsService>());
// L'etat du jeu pour le PlayerDeck (instantane, identite au lancement, boutons, cadre).
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckStateService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckStateService>());
// La boite noire de chaque partie enregistree (signaux du .MEM, sens du .SMEM, image du coeur), gardee avec le replay ;
// lecture seule du bus. Replay:BlackBox:Enabled = false la coupe.
builder.Services.AddSingleton<RetroBat.Api.Replay.BoiteNoire.BoiteNoireService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.BoiteNoire.BoiteNoireService>());
// Le lancement avec le PlayerDeck (H-D15 a H-D20) : decor nelfeplay-deck, choix en jeu retenu par joueur, jeu et mode.
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckLaunchService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckLaunchService>());
// Le canal d'affichage du wrapper vers le Deck (1.9.211) : deck.live, seulement quand un Deck est lance pour un jeu a profil
builder.Services.AddHostedService<RetroBat.Api.Deck.Canal.CanalDuDeckService>();
// Le rang en direct du PlayerDeck (H-D21) : classement lu au lancement, rang recalcule en local a chaque valeur.
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckRankService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckRankService>());
// L'epreuve en cours pour le PlayerDeck (H-D23) : deck.trial, tire du reglement et de la session, sans reseau en course.
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckTrialService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckTrialService>());
// Les valeurs de depart d'une epreuve (12/11) : lues par READ_CORE_RAM a l'etat charge et au depart, en deck.signals.
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckValeursDeDepartService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckValeursDeDepartService>());
// Ce qui se tait quand le PlayerDeck est pose (demande du user du 08/11) : doublons coupes, messages au Deck (deck.notice).
builder.Services.AddSingleton<RetroBat.Api.Deck.DeckSilence>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Deck.DeckSilence>());
// Les fondations du reseau (CDC infra §15) : la carte signee (cles de verdict, relais) et les relais, par ou
// passent les requetes de la borne quand elle ne joint pas le central.
builder.Services.AddSingleton<RetroBat.Api.Reseau.ServiceDeCarte>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Reseau.ServiceDeCarte>());
builder.Services.AddSingleton<RetroBat.Api.Reseau.ClientDeRelais>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayScoringReporter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NelfePlayScoringReporter>());
// Déchiffrement au lancement puis effacement : rien de clair ne survit à la partie.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NelfePlayLaunchService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NelfePlayLaunchService>());
builder.Services.AddSingleton<IStartupOverlayService>(sp => sp.GetRequiredService<StartupOverlayService>());
builder.Services.AddSingleton<ToastOverlayService>();
builder.Services.AddSingleton<IToastNotificationService>(sp => sp.GetRequiredService<ToastOverlayService>());
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.CheevosSessionService>();
builder.Services.AddSingleton<CabinetBadgeOverlayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CabinetBadgeOverlayService>());
builder.Services.AddSingleton<ChallengeAnnounceOverlayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ChallengeAnnounceOverlayService>());
builder.Services.AddSingleton<CabinetLockOverlayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CabinetLockOverlayService>());
// « Réclame ton record ! » - surimpression de fin de partie pour rattacher un
// score anonyme certifié à un compte (déclenchée par le scoring reporter).
builder.Services.AddSingleton<ClaimOverlayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClaimOverlayService>());
builder.Services.AddSingleton<EsNotifyDeduplicationService>();
builder.Services.AddSingleton<IEmulationStationNotificationService, EmulationStationNotificationService>();
builder.Services.AddSingleton<GameListImpactWarningService>();
builder.Services.AddSingleton<TaskProgressOverlayService>();
builder.Services.AddSingleton<ITaskProgressService>(sp => sp.GetRequiredService<TaskProgressOverlayService>());

builder.Services.AddSingleton<IMediaStore, BasicMediaStore>();
builder.Services.AddSingleton<IMediaAliasStore, JsonMediaAliasStore>();
builder.Services.AddSingleton<ILocalizedTextStore, LocalizedTextStore>();
builder.Services.AddSingleton<MediaReferenceCatalog>();
builder.Services.AddSingleton<IEsSettingsStore, EsSettingsStore>();
builder.Services.AddSingleton<EsSettingsChangeBus>();
builder.Services.AddSingleton<IEsSettingsChangeBus>(sp => sp.GetRequiredService<EsSettingsChangeBus>());
builder.Services.AddSingleton<IGamelistStore, GamelistStore>();
builder.Services.AddSingleton(typeof(IRuntimeConfigSnapshotProvider<>), typeof(RuntimeConfigSnapshotProvider<>));
builder.Services.AddSingleton<EmulationStationSettingsService>();
builder.Services.AddSingleton<EmulationStationSystemConfigService>();
builder.Services.AddSingleton<InterfaceTextService>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.CabinetLocale>();
builder.Services.AddSingleton<ApiExposeTaxonomyService>();
builder.Services.AddSingleton<RomMetadataResolver>();
builder.Services.AddSingleton<RomCanonicalResolver>();
builder.Services.AddSingleton<SystemIdNormalizer>();
builder.Services.AddSingleton<GameNameNormalizer>();
builder.Services.AddSingleton<MediaSystemRules>();
builder.Services.AddSingleton<MediaLocalizationResolver>();
builder.Services.AddSingleton<LocalMediaIndexService>();
builder.Services.AddSingleton<MediaNeedEvaluator>();
builder.Services.AddSingleton<MediaQualificationService>();
builder.Services.AddSingleton<GamelistMediaCatalogReader>();
builder.Services.AddSingleton<ICanonicalMediaCatalogSource, ProjectionCanonicalMediaCatalogSource>();
builder.Services.AddSingleton<GameMediaCatalogService>();
builder.Services.AddSingleton<MediaResolver>();
// LOT 6 - resolver-driven scrape-need planner (not yet wired into the live scrape path).
builder.Services.AddSingleton<MediaScrapePlanner>();
// LOT 8 - secure, allowlist-scoped resolver for serving gamelist media (canonical + user) over HTTP.
builder.Services.AddSingleton(new GamelistMediaAssetResolver(new Dictionary<string, string>
{
    ["media"] = RetroBatPaths.MediaRoot,
    ["roms"] = RetroBatPaths.RomsRoot
}));
// LOT 5 - ownership sidecar, kept out of roms/ under the plugin's resources tree.
builder.Services.AddSingleton(new MediaSidecarStore(
    Path.Combine(RetroBatPaths.PluginRoot, "resources", "gamelist", "media-sidecar")));
builder.Services.AddSingleton<IMediaDiscoveryInvalidator, MediaDiscoveryInvalidator>();
builder.Services.AddSingleton<EsProjectionService>();
builder.Services.AddSingleton<MameGamelistGroupIndex>();
// Un jeu d'arcade est un jeu d'arcade : les dossiers roms d'arcade partagent leurs medias,
// en lecture (ne pas rescraper ce qui est deja la) comme en ecriture (peupler leur addgames).
builder.Services.AddSingleton<ArcadeMediaSharingService>();
builder.Services.AddSingleton<LocalScrapingPreviewService>();
builder.Services.AddSingleton<ScreenScraperConnectionService>();
builder.Services.AddSingleton<ScreenScraperCapabilityService>();
builder.Services.AddSingleton<ScreenScraperRawCacheMetadataService>();
builder.Services.AddSingleton<DescriptionTranslationService>();
builder.Services.AddSingleton<ScreenScraperRemoteProvider>();
builder.Services.AddSingleton<MarqueeAutogenService>();
builder.Services.AddSingleton<RemoteScrapeQueueService>();
builder.Services.AddSingleton<RemoteScrapingService>();
builder.Services.AddSingleton<GamelistUpdateService>();
builder.Services.AddSingleton<LocalizedGamelistCacheService>();
builder.Services.AddSingleton<MediaMaintenanceService>();
builder.Services.AddSingleton<GamelistGenerationService>();
builder.Services.AddSingleton<LocalGamelistUpdateService>();
builder.Services.AddSingleton<RomSetManagerService>();
builder.Services.AddSingleton<RomPackInstallerService>();
builder.Services.AddSingleton<CollectionPackInstallerService>();
// Ecrit les collections ES dont APIExpose est proprietaire (collection World Scoring).
builder.Services.AddSingleton<EsCustomCollectionWriter>();
builder.Services.AddSingleton<IScoreSlugResolver>(sp => sp.GetRequiredService<RomCanonicalResolver>());
builder.Services.AddSingleton<InstalledGameCatalog>();
builder.Services.AddSingleton<EsCollectionThemeAssets>();
// Le routeur des messages de la plateforme : c'est lui qui choisit entre notification ES et
// surimpression, selon ce que le joueur fait a cet instant.
builder.Services.AddSingleton<NelfePlayMessageRouter>();
// CE QUE CHAQUE COEUR SAIT LIRE. Une entree par coeur, apprise au premier lancement : un joueur
// a perdu quatre parties sous mame2003_plus sans que rien ne le previenne (24 septembre 2026).
builder.Services.AddSingleton(sp => new RetroBat.Api.Infrastructure.CoreMemoryCapability(
    System.IO.Path.Combine(AppContext.BaseDirectory, "state", "nelfeplay"),
    sp.GetService<ILogger<RetroBat.Api.Infrastructure.CoreMemoryCapability>>()));
builder.Services.AddSingleton<NelfePlayScoringCollectionSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NelfePlayScoringCollectionSyncService>());
// La collection NELFEPLAY MULTIPLAYER : le catalogue du Data Pack croise avec ce que la borne possede.
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerCatalogueStore>();
builder.Services.AddSingleton<RetroBat.Api.Speedrun.DefisCollectionSyncService>();
builder.Services.AddSingleton<RetroBat.Api.Speedrun.ClassementsDesDefis>();
builder.Services.AddSingleton<RetroBat.Api.Speedrun.FantomesDuSpeedrun>();
builder.Services.AddSingleton<RetroBat.Api.Speedrun.DefisPanelService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Speedrun.DefisCollectionSyncService>());
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerCollectionSyncService>();
builder.Services.AddHostedService<RetroBat.Api.Multiplayer.MultiplayerCoeursService>();
// EXTEND MODE (28/11) : les ROMs derivees d'un patch (fiches extend/catalogue.json du Data Pack) a partir de la ROM du joueur.
builder.Services.AddSingleton<RetroBat.Api.Extend.ExtendFiches>();
builder.Services.AddSingleton<RetroBat.Api.Extend.ExtendRomsService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Extend.ExtendRomsService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerCollectionSyncService>());
// NELFEPLAY ADVENTURE (26/11) : le catalogue du Data Pack, la collection d'ES (meme calcul que MULTIPLAYER), la copie locale des
// versions, leur file d'envoi au site et la seance chez l'hote (reprise, sauvegardes, fin).
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureCatalogueStore>();
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureCollection>(sp => RetroBat.Api.Adventure.AdventureCollection.Creer(sp));
// PAS AddHostedService : sa fabrique rend le meme TYPE que celle de MULTIPLAYER (MultiplayerCollectionSyncService), et AddHostedService passe par
// TryAddEnumerable, qui ecarte EN SILENCE le second du meme type (la collection d'Adventure ne demarrait jamais, vu sur la borne le 26/11).
builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => sp.GetRequiredService<RetroBat.Api.Adventure.AdventureCollection>().Service);
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureStockage>(_ => new RetroBat.Api.Adventure.AdventureStockage());
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureFileDEnvoi>();
// Les adresses de relais de SECOURS (v2.1 §V13) : la configuration (Adventure:RelaisDeSecours) prime, a defaut le Data Pack (relay_fallbacks) ; liste vide par defaut.
builder.Services.AddSingleton<RetroBat.Api.Adventure.IAdventureSite>(sp =>
{
    var client = ActivatorUtilities.CreateInstance<RetroBat.Api.Adventure.AdventureSiteClient>(sp);
    var configuration = sp.GetRequiredService<IConfiguration>();
    var catalogue = sp.GetRequiredService<RetroBat.Api.Adventure.AdventureCatalogueStore>();
    client.SecoursDeLaConfiguration = () => configuration.GetSection("Adventure:RelaisDeSecours").Get<string[]>() ?? [];
    client.SecoursDuDataPack = () => catalogue.RelaisDeSecours();
    return client;
});
// LE HAVRE ET LES HEROS PERSONNELS (05/12, Diablo) : client des routes agent/heroes/* et agent/haven/poll, lanceur du jeu en mode havre, service du havre.
builder.Services.AddSingleton<RetroBat.Api.Adventure.Havre.IHavreSite>(sp => ActivatorUtilities.CreateInstance<RetroBat.Api.Adventure.Havre.HavreSiteClient>(sp));
builder.Services.AddSingleton<RetroBat.Api.Adventure.Havre.IHavreLanceur, RetroBat.Api.Adventure.Havre.HavreLanceur>();
// L'etat du havre garde par joueur (lot 10a : quetes de Tremain) : fichier local, historique, copie du site.
builder.Services.AddSingleton<RetroBat.Api.Adventure.Havre.HavreEtatService>(sp => new RetroBat.Api.Adventure.Havre.HavreEtatService(
    sp.GetRequiredService<RetroBat.Api.Adventure.Havre.IHavreSite>(), RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, sp.GetService<ILogger<RetroBat.Api.Adventure.Havre.HavreEtatService>>()));
// Les departs du havre en aventure (heros du havre, etage du portail) : notes par le havre, pris par la preparation des heros de l'aventure.
builder.Services.AddSingleton<RetroBat.Api.Adventure.Havre.DepartsDuHavre>();
builder.Services.AddSingleton<RetroBat.Api.Adventure.Havre.HavreService>(sp =>
{
    var havre = new RetroBat.Api.Adventure.Havre.HavreService(
        sp.GetRequiredService<RetroBat.Api.Adventure.Havre.IHavreSite>(), sp.GetRequiredService<RetroBat.Api.Adventure.Havre.IHavreLanceur>(),
        RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, sp.GetService<ILogger<RetroBat.Api.Adventure.Havre.HavreService>>())
    {
        Departs = sp.GetRequiredService<RetroBat.Api.Adventure.Havre.DepartsDuHavre>(),
        Etat = sp.GetRequiredService<RetroBat.Api.Adventure.Havre.HavreEtatService>(),
    };
    // Rattrapage au demarrage (10/12) : un hero.out d'une seance non deposee est range dans « perdus » avant toute nouvelle entree.
    // Rattrapage des expeditions (10/12) : le heros joue d'une seance dont le depot n'a pas eu lieu est depose (ou range dans perdus), avant chaque entree aussi.
    havre.RattrapageDesExpeditions = async ct =>
    {
        var seances = sp.GetRequiredService<RetroBat.Api.Adventure.AdventureSeanceService>();
        if (seances.Heros is { } heros)
        {
            await heros.RattraperAsync(Path.Combine(sp.GetRequiredService<RetroBat.Api.Adventure.AdventureStockage>().Racine, "saves"),
                univers => RetroBat.Api.Adventure.Havre.HavreChemins.Pour(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, univers).Perdus, ct).ConfigureAwait(false);
        }
    };
    _ = Task.Run(async () => { try { havre.RattraperLesSeancesPerdues(); await havre.RattraperLesExpeditionsAsync(CancellationToken.None); } catch (Exception) { /* rattrape a l'entree suivante */ } });
    return havre;
});
// Le STOCKAGE LOCAL ET PARTAGE (v2.1, lot C) : inventaire des copies, relais, barriere de preparation, rotation, demandes d'envoi a l'absent.
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureStockageService>(sp => new RetroBat.Api.Adventure.AdventureStockageService(
    sp.GetRequiredService<RetroBat.Api.Adventure.IAdventureSite>(), sp.GetRequiredService<RetroBat.Api.Adventure.AdventureStockage>(),
    sp.GetRequiredService<RetroBat.Api.Adventure.AdventureFileDEnvoi>(), sp.GetRequiredService<RetroBat.Api.Adventure.AdventureCatalogueStore>(),
    journal: sp.GetService<ILogger<RetroBat.Api.Adventure.AdventureStockageService>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Adventure.AdventureStockageService>());
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureSeanceService>(sp => new RetroBat.Api.Adventure.AdventureSeanceService(
    sp.GetRequiredService<RetroBat.Api.Adventure.IAdventureSite>(), sp.GetRequiredService<RetroBat.Api.Adventure.AdventureStockage>(),
    sp.GetRequiredService<RetroBat.Api.Adventure.AdventureFileDEnvoi>(), journal: sp.GetService<ILogger<RetroBat.Api.Adventure.AdventureSeanceService>>(),
    catalogue: sp.GetRequiredService<RetroBat.Api.Adventure.AdventureCatalogueStore>(),
    langueDeLaBorne: () => sp.GetService<RetroBat.Api.Infrastructure.CabinetLocale>()?.LangueDesJeux)
{
    Etat = sp.GetRequiredService<RetroBat.Api.Adventure.Havre.HavreEtatService>(),
    Heros = new RetroBat.Api.Adventure.Havre.HerosDeSeance(sp.GetRequiredService<RetroBat.Api.Adventure.Havre.IHavreSite>(), sp.GetService<ILogger<RetroBat.Api.Adventure.Havre.HerosDeSeance>>())
    {
        Departs = sp.GetRequiredService<RetroBat.Api.Adventure.Havre.DepartsDuHavre>(),
    },
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Adventure.AdventureSeanceService>());
// Les gamerooms du joueur : le client de la plateforme et le sondage qui les tient a jour.
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerClient>();
// La fin, le rapport et l'annulation d'une rencontre sont gardes sur le disque si le site ne repond pas, et renvoyes (MULTI-05).
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.FileDesResultatsMultiplayer>(_ => new RetroBat.Api.Multiplayer.FileDesResultatsMultiplayer());
builder.Services.AddHostedService<RetroBat.Api.Multiplayer.RepriseDesResultatsMultiplayer>();
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerSessionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>());
// Le panneau MULTIPLAYER d'ES : la fenetre du classement, un autre contenu (lot M3).
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerToastOverlay>();
// Les cartes du film d'une rencontre (lot M4, 08/11) : l'ecran de lancement VS et l'ecran de fin, rendus pour l'exe du direct.
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerCartesDuFilm>();
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerPanelService>();
// Les jeux restes dans les paquets du gestionnaire de ROM, reconnus a leur contenu par la collection MULTIPLAYER (26/10).
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerContenusDesPaquets>();
// Le son d'ES coupe pendant une partie MULTIPLAYER (26/10) : l'API lance le jeu, ES ne le sait pas.
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.SonDEmulationStation>();
// Le lancement d'une partie MULTIPLAYER sur l'ordre de la plateforme : hote ou invite, coeur impose (lot M4).
builder.Services.AddSingleton<RetroBat.Api.Multiplayer.MultiplayerLaunchService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerLaunchService>());
// LE VOCAL DISCORD DES PARTIES MULTIPLAYER (lot B, 12/11) : NelfePlay-VocalRoom.exe, lance seulement pour une session vocale
// autorisee par le site, pilote sur un named pipe ; le coordinateur suit le cycle (lancement, ecran de fin, detach). Le
// processus est enregistre AVANT le coordinateur : a l'arret, le coordinateur part d'abord (leave au site), puis l'exe.
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.IVocalRoomLanceur, RetroBat.Api.VocalRoom.VocalRoomLanceur>();
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.VocalRoomProcessService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.VocalRoom.VocalRoomProcessService>());
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.VocalRoomSiteClient>();
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.VocalRoomCoordinator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.VocalRoom.VocalRoomCoordinator>());
builder.Services.AddSingleton<RetroBat.Api.Adventure.AdventureIndice>();
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.MicroEnJeuService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.VocalRoom.MicroEnJeuService>());
// Rich Presence Discord (CDC §11 bis, lot H avance a la demande du user) : SQUELETTE DESACTIVE, RetroArch garde la presence.
builder.Services.AddSingleton<RetroBat.Api.VocalRoom.DiscordPresenceCoordinator>();
// Dans World Scoring, notre coeur fonctionnel ; dans le systeme du jeu, le choix de confort du joueur.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.PartieNelfePlayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.PartieNelfePlayService>());
// Les notifications de RetroArch d'une partie NelfePlay lancee par ES (11/11) : cle par jeu au crochet game-start, rendue aussitot
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.NotificationsDesLancementsEs>();
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.ControleBiosFbneo>();
// Lot 2b (02/12) : toute partie World Scoring et tout defi en hote netplay, spectateurs autorises (option d'ES host_auto) ; cles
// d'es_settings.cfg notees et rendues, y compris apres un arret brutal (le service les rend a son demarrage).
builder.Services.AddSingleton<RetroBat.Api.Netplay.HebergementAutomatiqueService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Netplay.HebergementAutomatiqueService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.NotificationsDesLancementsEs>());
// L'atelier de NelfeScoreLab, vu par ceux qui ne connaissent pas l'API : le hiscore local des consoles.
builder.Services.AddSingleton<RetroBat.Domain.Interfaces.IAtelierDeLaPartie>(sp =>
    sp.GetRequiredService<RetroBat.Api.Infrastructure.PartieNelfePlayService>());
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.WorldScoringLancementService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Infrastructure.WorldScoringLancementService>());
// Index public des jeux ouverts au scoring : court, lu souvent, jamais authentifie. Pas de
// redirection suivie, et une reponse anormalement grosse est refusee plutot que chargee.
builder.Services
    .AddHttpClient(NelfePlayScoringCollectionSyncService.HttpClientName, client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
    })
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IGamelistSelectionSyncService>(sp => sp.GetRequiredService<GamelistUpdateService>());
builder.Services.AddSingleton<IMediaPrefetchService, MediaPrefetchService>();
builder.Services.AddSingleton<ApiContext>();
builder.Services.AddSingleton<PanelsCatalogService>();
builder.Services.AddSingleton<ControlFilesCatalogService>();
builder.Services.AddSingleton<PanelDefinitionProjectionService>();
builder.Services.AddSingleton<PanelRemapExportService>();
builder.Services.AddSingleton<MameCfgDeployService>();
builder.Services.AddSingleton<FbneoRmpDeployService>();
builder.Services.AddSingleton<DatasThemeExposeService>();
builder.Services.AddSingleton<ApiExposeAppsettingsSyncService>();
builder.Services.AddSingleton<IEsControllerInputBackend, DryRunEsControllerInputBackend>();
builder.Services.AddSingleton<IEsControllerInputBackend, KeyboardEsControllerInputBackend>();
builder.Services.AddSingleton<EsControllerInputBackendProvider>();
builder.Services.AddSingleton<EsControllerService>();
builder.Services.AddSingleton<IHiscoreService, Hi2TxtExtractionService>();
builder.Services.AddSingleton<DatasThemeHiscoreWriter>();
builder.Services.AddSingleton<EmulationStationHiscoreThemeWriter>();
builder.Services.AddSingleton<IHiscoreThemeWriter, CompositeHiscoreThemeWriter>();
builder.Services.AddSingleton<InstallerDeploymentService>();
builder.Services.AddSingleton<EsFeaturesMenuDeploymentService>();
builder.Services.AddSingleton<ApiExposeRuntimeOptionsService>();
builder.Services.AddSingleton<RetroArchWrapperDeploymentService>();
builder.Services.AddSingleton<IIngameSourceArbitrationService, IngameSourceArbitrationService>();
builder.Services.AddSingleton<IngameGameplayStateService>();
builder.Services.AddSingleton<RetroAchievementsService>();
builder.Services.AddSingleton<RetroAchievementsLeaderboardHistoryStore>();
builder.Services.AddSingleton<StartupReadinessState>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EsSettingsChangeBus>());
if (!testModeRequested)
{
    builder.Services.AddHostedService<RuntimeLogMaintenanceHostedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<StartupOverlayService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ToastOverlayService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskProgressOverlayService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RomPackInstallerService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CollectionPackInstallerService>());
    builder.Services.AddHostedService<PendingExtendedGamelistHostedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<DescriptionTranslationService>());
    builder.Services.AddHostedService<GamelistDisplayNameNormalizationHostedService>();
    builder.Services.AddHostedService<StartupGamelistMediaNormalizationHostedService>();
    builder.Services.AddHostedService<LocalizedGamelistCachePrebuildHostedService>();
    builder.Services.AddHostedService<ReloadGamesHostedService>();
    builder.Services.AddHostedService<EsFeaturesMenuDeploymentHostedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelRemapExportService>());
    builder.Services.AddHostedService<EmulationStationLifecycleHostedService>();
    // Le profil de medias choisi a l'installation, AVANT les valeurs par defaut qui le recopient vers ES.
    builder.Services.AddHostedService<InstallProfileHostedService>();
    builder.Services.AddHostedService<ApiExposeSettingsDefaultsHostedService>();
    builder.Services.AddHostedService<RomsMediaCanonicalMigrationHostedService>();
    builder.Services.AddHostedService<ApiExposeSettingsNotificationHostedService>();
    builder.Services.AddHostedService<LocalMediaManagerActionHostedService>();
    builder.Services.AddHostedService<EsLanguageGamelistSyncHostedService>();
    builder.Services.AddHostedService<InstallerDeploymentHostedService>();
    builder.Services.AddHostedService<RetroArchWrapperDeploymentHostedService>();
    builder.Services.AddSingleton<MameLuaIngamePluginDeploymentHostedService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MameLuaIngamePluginDeploymentHostedService>());
    builder.Services.AddHostedService<RomSetManagerSettingsWatcherHostedService>();
    builder.Services.AddHostedService<DatasThemeExposeSettingsWatcherHostedService>();
    builder.Services.AddHostedService<PersoMemFlagSyncHostedService>();
}
builder.Services.AddHostedService<CpoPanelWebSocketProjectionService>();
// presses resolved to panel slots, for the wiring check
builder.Services.AddHostedService<RetroAchievementsRuntimeProjectionService>();
builder.Services.AddHostedService<RetroAchievementsLeaderboardInferenceService>();
builder.Services.AddHostedService<RetroArchLogMonitorService>();

// ── Replay (R1 recorder + R2 player) : local RetroArch (CDC_DEV_NELFE_REPLAY) ──
builder.Services.AddSingleton<RetroBat.Api.Replay.Runtime.RetroArchReplayClient>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Runtime.ReplayCoreTimingProbe>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Storage.ReplayStore>();
// Le journal des gros balayages de fichiers : sans lui, GamelistIdentity lit en silence.
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.IoTraceBootstrap>();
// Les planches d'avatar : un magasin a part, que seuls le recensement et le relais partagent
// avec les replays. Fabrique explicite, le second constructeur ne sert qu'aux tests.
builder.Services.AddSingleton(sp => new RetroBat.Api.Avatar.AvatarSheetStore(
    sp.GetRequiredService<ILogger<RetroBat.Api.Avatar.AvatarSheetStore>>()));
// La borne va CHERCHER les planches que la plateforme garde pour son compte : le joueur n'a
// aucun geste a faire, et sa borne peut etre eteinte au moment ou il depose.
builder.Services.AddSingleton<RetroBat.Api.Avatar.AvatarDepositCollector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Avatar.AvatarDepositCollector>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.ReplayLaunchTokenStore>();
// Qui regarde : jeton opaque, jamais une identite de compte cote borne.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayViewerSession>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.EsSystemsRomPaths>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.ReplayRuntimeResolver>();
// R7 : les rôles (seams NelfeNet) pointent tous vers l'UNIQUE instance locale. Le jour où un
// replay pourra venir d'une autre borne, seule cette ligne-là change — pas le lecteur.
builder.Services.AddSingleton<RetroBat.Api.Replay.Storage.IReplayManifestStore>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Storage.ReplayStore>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Storage.IReplayObjectStore>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Storage.ReplayStore>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Storage.IReplayMetadataStore>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Storage.ReplayStore>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Storage.IReplayIndex>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Storage.ReplayStore>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.IReplayRuntimeResolver>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Playback.ReplayRuntimeResolver>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayPeerStore>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayNetworkStateService>();
// Les portes d'entrée NelfeNet (CDC §53). Toutes actives en même temps : une borne chez un
// particulier n'a ni hub ni administrateur, l'absence d'une porte ne doit pas fermer les autres.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ManualPeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.LanPeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.AnchorPeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.PlatformPeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ManualPeerSource>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.LanPeerSource>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.AnchorPeerSource>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.PlatformPeerSource>());
// Les noeuds « replay » de la carte du reseau (CDC infra §15.7) : ou chercher un replay public, et ou
// deposer ceux de cette borne.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.NodePeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.NodePeerSource>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayNodeDepositService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplayNodeDepositService>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.MirrorPeerSource>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.IReplayPeerSource>(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.MirrorPeerSource>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayPeerDirectory>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayTransitPublisher>();
// File de semis : l'intention de diffuser un record survit a l'extinction de la machine.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplaySeedQueue>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplaySeedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplaySeedService>());
// Agent de replication : c'est lui qui fait l'ESSAIM. Desactive par defaut, et sans classement
// suivi il ne fait rien : on ne telecharge pas les parties d'inconnus sur le PC de quelqu'un
// sans qu'il l'ait demande.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayFollowStore>();
// Ce que cette borne joue vraiment : la cible du PRECHARGEMENT. Les classements suivis disent
// quoi conserver pour l'essaim, cette liste dit quoi avoir sous la main pour soi.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayPlayedGamesStore>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayReplicationService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplayReplicationService>());
// Recensement des copies : sans lui, durable et degraded restent des mots.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayReactionUploader>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplayReactionUploader>());
// R9 : les reactions deviennent des evenements SIGNES, donc distribuables. La borne epingle la
// cle de l'emetteur (une fois, chez la plateforme), puis accepte des evenements de n'importe quel
// pair puisqu'elle sait a quelle empreinte ils doivent repondre.
// La photo du moment du record : prise PENDANT la partie, quand le score franchit le seuil du
// top (a la fermeture il n'y a plus rien a photographier), montee seulement si le score est
// publie. Une partie qui ne fait pas le top ne coute pas une seule capture.
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.ScoreShotService>();
// Refaire l'image d'un record en REJOUANT son replay : reproductible, en definition d'origine,
// et c'est la seule facon de rattraper les records deja publies. Jamais automatique : la
// relecture prend l'ecran.
builder.Services.AddSingleton<RetroBat.Api.Infrastructure.ScoreShotRegenerator>();
// Le rendu video d'un replay (CDC video V2, §4) : vrai coeur, avance rapide, film agrandi x4.
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.ReplayVideoRenderer>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.ReplayVideoPublisher>();
// Les films se rendent quand la borne est au repos, et s'arretent des qu'un joueur revient.
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.ISessionsOuvertes, RetroBat.Api.Replay.Video.SessionsOuvertes>();
builder.Services.AddHostedService<RetroBat.Api.Replay.Video.ReplayVideoScheduler>();
// Chaque partie est filmee par RetroArch pendant le jeu ; le film ne part que si c'est un record.
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.ReplayCaptureService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Video.ReplayCaptureService>());
builder.Services.AddHostedService<RetroBat.Api.Infrastructure.PurgeDuDisqueService>();
// Le premier rang qui tombe, en direct : le site previent tout le monde, la borne recopie le film sur YouTube Live.
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.DirectDuRecordService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Video.DirectDuRecordService>());
// Le direct partage (CDC video V2.1, §5.2) : une borne a l'antenne a la fois, choisie par le site.
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.DirectPartageService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Video.DirectPartageService>());
// Le facteur d'agrandissement du film, pose avant chaque lancement selon la definition du jeu (720 lignes au moins).
builder.Services.AddSingleton<RetroBat.Api.Replay.Video.EchelleDesFilms>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Video.EchelleDesFilms>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Social.SocialIssuerPin>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Social.ReplaySocialStore>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Social.ReplaySocialFeedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Social.ReplaySocialFeedService>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayHoldingsReporter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplayHoldingsReporter>());
builder.Services.AddHostedService<RetroBat.Api.Replay.Sharing.LanPeerResponderService>();
// Le RELAIS (CDC v2.1 52) : le pont pour les bornes qui ne peuvent pas se joindre. Il doit etre
// enregistre AVANT le resolveur, qui s'en sert comme dernier recours.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayRelayService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Sharing.ReplayRelayService>());
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.IReplaySourceResolver, RetroBat.Api.Replay.Sharing.NelfeNetSourceResolver>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplaySharePolicy>();
// Le manifeste d'un replay que la borne n'a plus : la plateforme le garde pour tout replay seme.
builder.Services.AddSingleton<RetroBat.Api.Replay.Sharing.ReplayManifestFetcher>();
builder.Services.AddSingleton<RetroBat.Api.Replay.Playback.ReplayPlaybackService>();
// La liste des jeux qui ne s'enregistrent plus apres un plantage de RetroArch (16/11 : l'inscription expire) : une seule
// instance, partagee par l'enregistreur et la route locale du diagnostic (api/v1/replay/skip-list).
builder.Services.AddSingleton(sp => RetroBat.Api.Replay.Recording.GardeDesPlantages.Pour(
    sp.GetRequiredService<RetroBat.Api.Replay.Storage.ReplayStore>(), sp.GetRequiredService<IConfiguration>()));
builder.Services.AddHostedService<RetroBat.Api.Replay.Recording.ReplayRecorderService>();
// Le voyant du replay (16/11) : bandeau au debut de l'enregistrement, a un arret avant la fin de la partie, et pour un jeu
// qui ne s'enregistre pas sur cette borne.
builder.Services.AddHostedService<RetroBat.Api.Replay.Recording.VoyantDuReplay>();
// Le magasin de replays se recompresse au repos, RetroArch ferme : 1 a 2 % de la taille brute.
builder.Services.AddHostedService<RetroBat.Api.Replay.Storage.ReplayCompactionService>();
builder.Services.AddHostedService<RetroBat.Api.Replay.Input.ReplayInputRouterService>();
// ReplayReactionService = singleton PARTAGÉ (hosted service + injecté dans le HUD pour GetCharge).
builder.Services.AddSingleton<RetroBat.Api.Replay.Input.ReplayReactionService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetroBat.Api.Replay.Input.ReplayReactionService>());
builder.Services.AddHostedService<RetroBat.Api.Replay.Overlay.ReplayOverlayService>();
builder.Services.AddHostedService<RetroBat.Api.Replay.Overlay.ReplayReactionHudService>();

if (!testModeRequested)
{
    builder.Services.AddHostedService<PhysicalMediaWebSocketProjectionService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RemoteScrapeQueueService>());
}

// Providers
if (!testModeRequested)
{
    builder.Services.AddHostedService<MameStartupConfigHostedService>();
}
builder.Services.AddHostedService<ProviderHostedService>();
builder.Services.AddSingleton<IProvider, EsFlowEventLogProvider>();
builder.Services.AddSingleton<IProvider, GameSessionEventLogProvider>();
// Le pont MAME est aussi resolu par son type : la capture du record lui demande un snapshot,
// et passer par la liste des IProvider pour retrouver celui-la serait fragile.
builder.Services.AddSingleton<MameLuaIngameProvider>();
builder.Services.AddSingleton<IProvider>(sp => sp.GetRequiredService<MameLuaIngameProvider>());
var relayOptions = builder.Configuration.GetSection("ApiExpose:GameEventsManager:MsopRelay");
builder.Services.AddSingleton(new MsopOptions(
    bool.TryParse(relayOptions["Enabled"], out var relayEnabled) && relayEnabled,
    relayOptions["Manifest"] ?? Path.Combine(RetroBatPaths.RetroBatRoot,"emulators","mame","plugins","stateoutput","plugin.json"),
    int.TryParse(relayOptions["Port"], out var relayPort) ? relayPort : 0));
builder.Services.AddSingleton<IProvider>(sp => new MameOutputsProvider(
    sp.GetRequiredService<IEventBus>(), sp.GetRequiredService<ILogger<MameOutputsProvider>>(),
    sp.GetRequiredService<MsopOptions>(),
    string.Equals(builder.Configuration["ApiExpose:GameEventsManager:NetworkSource"], "UShoot", StringComparison.OrdinalIgnoreCase)));
builder.Services.AddSingleton<IProvider>(sp => sp.GetRequiredService<IngameGameplayStateService>());
builder.Services.AddSingleton<IProvider>(sp => sp.GetRequiredService<RetroAchievementsService>());
builder.Services.AddSingleton<IProvider, LiveScoreAggregatorProvider>();
builder.Services.AddSingleton<IProvider, LiveTimerAggregatorProvider>();
builder.Services.AddSingleton<EmulationStationWatcherProvider>();
builder.Services.AddSingleton<IProvider>(sp => sp.GetRequiredService<EmulationStationWatcherProvider>());
builder.Services.AddSingleton<IProvider, Hi2TxtProvider>();
builder.Services.AddSingleton<RetroArchWrapperProvider>();
builder.Services.AddSingleton<IProvider>(sp => sp.GetRequiredService<RetroArchWrapperProvider>());
builder.Services.AddSingleton<IProvider, RetroArchConsoleHiscoreProvider>();

if (selfTestRequested)
{
    // Tout le conteneur est valide a la construction : un service impossible a creer fait
    // echouer Build ici, sans qu'aucun service ne demarre.
    builder.Host.UseDefaultServiceProvider(options =>
    {
        options.ValidateOnBuild = true;
        options.ValidateScopes = true;
    });
    WebApplication selfTestApp;
    try
    {
        selfTestApp = builder.Build();
    }
    catch (Exception ex)
    {
        Console.WriteLine("FAIL conteneur : " + ex.GetType().Name + " : " + ex.Message);
        return 1;
    }
    var selfTestCode = RetroBat.Api.Infrastructure.ApiSelfTest.Run(selfTestApp);
    await selfTestApp.DisposeAsync();
    return selfTestCode;
}

// UN SERVICE QUI TOMBE NE DOIT PAS EMPORTER L'API. Pose ICI, quand les 39 services hebergees
// sont tous enregistres : au-dela, la liste ne bouge plus. Voir HostedServiceGuard.
builder.Services.ProtegerLesServicesHeberges();

var app = builder.Build();
// Lot 2b : les lancements directs (defi avec Deck, speedrun, commands/launch) passent par le meme hebergement automatique.
RetroBat.Api.Infrastructure.LancementDirect.Hebergement = app.Services.GetRequiredService<RetroBat.Api.Netplay.HebergementAutomatiqueService>();
RetroBat.Api.Infrastructure.OverlayUiGuard.Journal(
    app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("RetroBat.Api.Infrastructure.OverlayUiGuard"));
// Le bus est cree avant le journal : ses pannes d'abonnes (un try par abonne, ROB-01) sont journalisees des maintenant.
eventBus.Journal = app.Services.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>().CreateLogger("RetroBat.Api.Infrastructure.SimpleEventBus");

// Setup internal event subscriber to broadcast via WebSockets
var wsManager = app.Services.GetRequiredService<WebSocketConnectionManager>();
// Le PlayerDeck : instantane a la connexion et sur demande, cadres demandes par ses themes.
{
    var deck = app.Services.GetRequiredService<RetroBat.Api.Deck.DeckStateService>();
    wsManager.DeckSnapshotJson = deck.SnapshotJson;
    wsManager.DeckCommand = deck.Commande;
    wsManager.DeckConnectionClosed = deck.ConnexionFermee;
    // Le sens des signaux (.SMEM) pour tout jeu (API-6) : lu des le depart avec le .MEM que le wrapper chargerait, rejoue a
    // la connexion des flux ingame et arcade.
    wsManager.DeckSemanticsJson = deck.SemantiqueJson;
    {
        var wrapperDuDeck = app.Services.GetRequiredService<RetroArchWrapperProvider>();
        deck.DefinitionDuJeu = (rom, systeme) =>
        {
            var def = wrapperDuDeck.ResolveDefinitionFor(rom, systeme);
            return def.DefinitionExists && !string.IsNullOrWhiteSpace(def.DefinitionFile) && File.Exists(def.DefinitionFile)
                ? (def.DefinitionFile, def.Rom)
                : (null, null);
        };
    }
    // NELFEPLAY ADVENTURE : le lancement MULTIPLAYER lui confie la reprise et les sauvegardes d'une gameroom d'aventure, et la session
    // sait trouver les jeux d'Adventure comme ceux de MULTIPLAYER.
    {
        var seance = app.Services.GetRequiredService<RetroBat.Api.Adventure.AdventureSeanceService>();
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerLaunchService>().Aventure = seance;
        // v2.1 : le stockage local et partage suit les salles d'aventure (plan du site, relais, barriere) et sert les demandes d'envoi du sondage de 300 s.
        var stockageDesAventures = app.Services.GetRequiredService<RetroBat.Api.Adventure.AdventureStockageService>();
        seance.Stockage = stockageDesAventures;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().Change += etat => _ = stockageDesAventures.SurLEtatAsync(etat);
        app.Services.GetRequiredService<RetroBat.Api.Infrastructure.SuiviDuSite>().Traiter(RetroBat.Api.Infrastructure.SuiviDuSite.Aventure,
            (champ, ct) => stockageDesAventures.TraiterLeChampDuSondageAsync(champ, ct));
        var aventures = app.Services.GetRequiredService<RetroBat.Api.Adventure.AdventureCollection>();
        var lancement = new RetroBat.Api.Adventure.AdventureLancement(app.Services.GetRequiredService<RetroBat.Api.Adventure.IAdventureSite>(),
            journal: app.Services.GetService<ILogger<RetroBat.Api.Adventure.AdventureLancement>>(),
            catalogue: app.Services.GetRequiredService<RetroBat.Api.Adventure.AdventureCatalogueStore>())
        {
            PossedeLeContenu = (jeu, contenu) => aventures.Games.Any(g => g.Game.Id == jeu && string.Equals(g.ContentKey, contenu, StringComparison.OrdinalIgnoreCase)),
            // La fiche de l'aventure choisie (places, capture, niveau) lit la derniere version gardee sur la borne.
            DerniereLocale = aventure => RetroBat.Api.Adventure.AdventureStockage.NomSur(aventure)
                ? app.Services.GetRequiredService<RetroBat.Api.Adventure.AdventureStockage>().Derniere(aventure) : null,
        };
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().JeuxSupplementaires = () => aventures.Games;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().RejoindreUneAventure = lancement.RejoindreAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().NouvelleAventure = lancement.NouvelleAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().AventuresDuJeu = lancement.AventuresDuJeuAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().NomDeLAventure = lancement.NomDeLAventureAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().ChoisirUneAventure = lancement.ChoisirAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().InviterALAventure = lancement.InviterALAventureAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().DevenirParticipantDeLAventure = lancement.DevenirParticipantAsync;
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().ReglerUneSeance = lancement.ReglerLaSeanceAsync;
        // v2.2 : DUPLIQUER depuis la liste du panneau (touche X sur une ligne) passe par le site d'Adventure.
        var siteDesAventures = app.Services.GetRequiredService<RetroBat.Api.Adventure.IAdventureSite>();
        app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerSessionService>().DupliquerUneAventure =
            async (aventure, ct) =>
            {
                var (copie, raison) = await siteDesAventures.DupliquerAsync(aventure, null, ct).ConfigureAwait(false);
                return (copie is null ? null : copie.Name ?? copie.Id, raison);
            };
    }
    // Le Deck dans une room MULTIPLAYER (H-D17) : son decor remplace les panneaux des joueurs pour le joueur local.
    app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerLaunchService>().Deck =
        app.Services.GetRequiredService<RetroBat.Api.Deck.DeckLaunchService>();
    // Le rang en direct (H-D21) s'arme a chaque lancement avec Deck ; il se pose aussi dans l'instantane du Deck.
    app.Services.GetRequiredService<RetroBat.Api.Deck.DeckLaunchService>().Rang =
        app.Services.GetRequiredService<RetroBat.Api.Deck.DeckRankService>();
    // L'epreuve en cours (H-D23) s'arme a chaque lancement d'epreuve avec Deck ; elle se pose aussi dans l'instantane.
    app.Services.GetRequiredService<RetroBat.Api.Deck.DeckLaunchService>().Epreuve =
        app.Services.GetRequiredService<RetroBat.Api.Deck.DeckTrialService>();
    // Le Deck pose fait taire ce qui passe devant lui : le message du choix en jeu et les bandeaux du haut vont a sa plaque.
    var silence = app.Services.GetRequiredService<RetroBat.Api.Deck.DeckSilence>();
    app.Services.GetRequiredService<RetroBat.Api.Deck.DeckLaunchService>().Silence = silence;
    app.Services.GetRequiredService<RetroBat.Api.Infrastructure.LiveContestOverlayService>().Silence = silence;
    // Le vocal : l'ecran de fin le tient (§9.2), la touche Y du panneau le regle, l'indicateur se dessine en direct (jamais
    // dans les cartes du film).
    var vocal = app.Services.GetRequiredService<RetroBat.Api.VocalRoom.VocalRoomCoordinator>();
    app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerPanelService>().Vocal = vocal;
}
// RetroArch muet pour une partie lancee par NelfePlay (11/11) : les messages de NelfePlay passent par ce bandeau.
RetroBat.Api.Infrastructure.NotificationsRetroArch.Bandeau = app.Services.GetService<RetroBat.Api.Infrastructure.LiveContestOverlayService>();
if (app.Services.GetService<RetroBat.Api.Adventure.AdventureSeanceService>() is { } seanceAdventure)
{
    seanceAdventure.Indice = app.Services.GetService<RetroBat.Api.Adventure.AdventureIndice>();
}
eventBus.Subscribe<EventEnvelope>(evt => 
{
    _ = wsManager.BroadcastAsync(evt);
});

// La liste des coeurs ecoute les proces-verbaux du wrapper : elle se remplit toute seule, une
// ligne par coeur, la premiere fois qu'on le voit tourner.
app.Services.GetRequiredService<RetroBat.Api.Infrastructure.CoreMemoryCapability>().Ecouter(
    eventBus,
    app.Services.GetService<RetroBat.Api.Infrastructure.LiveContestOverlayService>(),
    app.Services.GetService<RetroBat.Api.Infrastructure.CabinetLocale>(),
    app.Services.GetService<RetroBat.Api.Infrastructure.PartieNelfePlayService>());

// La langue d'ES et de l'API, declaree au site avec join et invitation (Adventure : un depart dans une langue que tous lisent).
{
    var cabinetLocale = app.Services.GetService<RetroBat.Api.Infrastructure.CabinetLocale>();
    app.Services.GetRequiredService<RetroBat.Api.Multiplayer.MultiplayerClient>().LangueDeLaBorne = () => cabinetLocale?.LangueDesJeux;
}

var cabinetApiKey = app.Configuration["Security:ApiKey"] ?? string.Empty;
if (cabinetApiKey.Length == 0)
{
    cabinetApiKey = RetroBat.Api.Infrastructure.CabinetApiKeyStore.GetOrCreate();
}

// ── Garde de l'HOTE : contre le rebond DNS ─────────────────────────────────
// En tete de chaine, pour toutes les routes (/api, /ws, /swagger, /nelfeplay,
// /dorequest.php). Detail dans GardeDeLHote. Seules les connexions de la boucle
// locale sont controlees : celles du reseau passent par la cle de borne.
// Security:HostCheck : par defaut (ou "log") journalise sans refuser (1.9.183), "block" refuse, "off" coupe la garde ;
// Security:AllowedHosts ajoute des noms (separes par des virgules).
{
    var modeHote = RetroBat.Api.Infrastructure.GardeDeLHote.LireMode(app.Configuration["Security:HostCheck"]);
    var nomsAcceptes = RetroBat.Api.Infrastructure.GardeDeLHote.NomsAcceptes(
        app.Configuration["Security:AllowedHosts"],
        app.Configuration["Urls"]);
    var journalHote = app.Logger;
    if (modeHote != RetroBat.Api.Infrastructure.GardeDeLHote.Mode.Arret)
    {
        app.Use(async (context, next) =>
        {
            var remote = context.Connection.RemoteIpAddress;
            var depuisLaBoucle = remote is null || System.Net.IPAddress.IsLoopback(remote);
            var hote = context.Request.Headers.Host.ToString();
            if (!depuisLaBoucle || RetroBat.Api.Infrastructure.GardeDeLHote.EstAccepte(hote, nomsAcceptes))
            {
                await next();
                return;
            }

            // Une page qui rebondit ne peut lire ni la cle de borne ni le jeton local.
            if (GardeDeLHote.MemeCle(context.Request.Headers["X-Api-Key"].FirstOrDefault(), cabinetApiKey)
                || LocalWriteToken.Matches(context.Request.Headers[LocalWriteToken.HeaderName].FirstOrDefault()))
            {
                await next();
                return;
            }

            var bloque = modeHote == RetroBat.Api.Infrastructure.GardeDeLHote.Mode.Bloquer;
            var nomJournal = hote.Length > 80 ? hote[..80] : hote;
            if (RetroBat.Api.Infrastructure.GardeDeLHote.PremierSignalement(nomJournal))
            {
                journalHote.LogWarning(
                    "Garde de l'hote : Host inattendu {Host} sur {Path} ({Action}). Ajouter le nom a Security:AllowedHosts s'il est legitime.",
                    nomJournal, context.Request.Path.Value, bloque ? "refuse" : "journalise seulement");
            }

            if (!bloque)
            {
                await next();
                return;
            }

            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            await context.Response.WriteAsJsonAsync(new { error = "Hote non reconnu.", host = nomJournal });
        });
    }
}

app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/swagger") &&
        !context.RequestServices.GetRequiredService<ApiExposeRuntimeOptionsService>().IsSwaggerEnabled())
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.DocExpansion(Swashbuckle.AspNetCore.SwaggerUI.DocExpansion.None);
    options.DisplayRequestDuration();
    options.DocumentTitle = "APIExpose - RetroBat Local API";
});

app.UseWebSockets();
app.UseRouting();

// X-04 - cle API de la borne : facultative (vide = LAN de confiance, defaut
// historique). Quand Security:ApiKey est renseignee, toute requete NON
// loopback vers /api ou /ws doit presenter X-Api-Key (le hub la pose sur tous
// ses appels via Hub:CabinetApiKey). Obligatoire avant toute exposition hors
// LAN.
// Empty in appsettings (no secret in the repo) → generate a unique per-cabinet key on
// first run, so non-loopback access stays gated with a key that differs per machine.
// (cabinetApiKey est calculee plus haut, avant la garde de l'hote.)
// NelfeNet : clé de PARTAGE, volontairement distincte de celle ci-dessus. La clé de borne
// administre la machine (lancer une lecture, deployer une configuration, tout lire) ; c'est ce
// qu'il faut au hub de flotte, ce n'est pas ce qu'on donne a une borne voisine qui veut recuperer
// un replay public. La cle de partage n'ouvre QUE la surface ci-dessous, et le controleur y
// restreint encore le CONTENU aux replays effectivement partageables.
// Garde EPROUVEE depuis une adresse non-loopback (2026-09-04) : sans cle 401 ; cle de partage =
// objet public 200, objet prive 404, liste reduite aux publics, manifeste public 200 / prive 404 ;
// hors surface (visibilite, play, etat, pairs, share-key) 401 ; cle de borne toujours pleine.
var replayShareKey = RetroBat.Api.Replay.Sharing.ReplayShareKeyStore.GetOrCreate();
// Adresse d'un reseau prive (RFC 1918, lien-local, ULA IPv6). Une adresse publique n'est JAMAIS
// « le reseau local » : la confiance LAN ne doit pas s'etendre a un client venu d'Internet.
static bool IsPrivateAddress(System.Net.IPAddress? address)
{
    if (address is null) return false;
    if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
    if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal
               || (address.GetAddressBytes()[0] & 0xFE) == 0xFC; // fc00::/7
    var b = address.GetAddressBytes();
    if (b.Length != 4) return false;
    return b[0] == 10
           || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
           || (b[0] == 192 && b[1] == 168)
           || (b[0] == 169 && b[1] == 254);
}

static bool IsShareSurface(HttpRequest request)
{
    if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
    var path = request.Path;
    if (path.StartsWithSegments("/api/v1/object")) return true;
    if (!path.StartsWithSegments("/api/v1/replays", out var rest)) return false;
    // /replays, /replays/{id}, /replays/{id}/manifest : rien d'autre.
    var segments = rest.Value?.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
    return segments.Length switch
    {
        0 => true,
        1 => true,
        2 => string.Equals(segments[1], "manifest", StringComparison.Ordinal),
        _ => false,
    };
}

if (cabinetApiKey.Length > 0)
{
    app.Use(async (context, next) =>
    {
        var remote = context.Connection.RemoteIpAddress;
        var isLoopback = remote is null || System.Net.IPAddress.IsLoopback(remote);
        var guarded = context.Request.Path.StartsWithSegments("/api") ||
                      context.Request.Path.StartsWithSegments("/ws");
        if (guarded && !isLoopback)
        {
            var provided = context.Request.Headers["X-Api-Key"].FirstOrDefault()
                ?? context.Request.Query["apiKey"].FirstOrDefault();

            // Comparaisons en temps constant. La cle reste acceptee en parametre d'adresse : un
            // WebSocket ouvert par un navigateur ne peut pas poser d'en-tete.
            var isCabinetKey = GardeDeLHote.MemeCle(provided, cabinetApiKey);
            var isShareKey = replayShareKey.Length > 0
                             && GardeDeLHote.MemeCle(provided, replayShareKey)
                             && IsShareSurface(context.Request);

            // Une machine qui nous administre depuis le reseau est une ANCRE (en pratique, un hub
            // de flotte). La borne ne connait pas l'adresse de son hub : il se presente en nous
            // parlant, et devient une porte d'entree vers les autres bornes.
            if (isCabinetKey) RetroBat.Api.Replay.Sharing.AnchorPeerSource.Remember(remote);

            // LAN de confiance, meme doctrine que la cle d'API historique : chez un particulier
            // avec deux bornes, personne ne recopie une cle d'une machine a l'autre. N'ouvre QUE
            // la surface de partage, et seulement depuis une adresse privee. Defaut : ferme.
            var lanTrusted = app.Configuration.GetValue("Replay:Share:TrustLocalNetwork", false)
                             && IsPrivateAddress(remote)
                             && IsShareSurface(context.Request);

            if (!isCabinetKey && !isShareKey && !lanTrusted)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "Cle API requise (en-tete X-Api-Key)." });
                return;
            }
        }

        await next();
    });
}

// Fail LOUD when RetroBat can't be located: APIExpose resolves it as the grandparent
// of its plugin folder, so an install placed outside <RetroBat>\plugins\ points at an
// empty tree - the #1 cause of "empty game/system lists". Surfaced here + in /api/v1/status.
{
    var retroBatRoot = RetroBatPaths.RetroBatRoot;
    var romsFound = Directory.Exists(RetroBatPaths.RomsRoot);
    var esFound = Directory.Exists(RetroBatPaths.EmulationStationConfigRoot);
    if (romsFound && esFound)
    {
        app.Logger.LogInformation("RetroBat detecte : {Root} (roms + emulationstation presents).", retroBatRoot);
    }
    else
    {
        app.Logger.LogError(
            "RetroBat INTROUVABLE a {Root} (roms={Roms}, emulationstation={Es}). Les listes de jeux/systemes " +
            "seront VIDES : installez APIExpose dans <RetroBat>\\plugins\\APIExpose du bon RetroBat.",
            retroBatRoot, romsFound, esFound);
    }
}

// Le jeton local est cree AU DEMARRAGE, pas a la premiere verification : un
// overlay qui se lance en meme temps que nous doit pouvoir le lire tout de
// suite. Le creer paresseusement laissait le fichier absent tant que personne
// n'avait essaye d'ecrire - c'est-a-dire, en pratique, toujours.
app.Logger.LogInformation(
    "Jeton d'ecriture locale pret ({Length} caracteres).",
    LocalWriteToken.Value.Length);

// ── Garde d'ECRITURE : aucun site web ne pilote cette machine ─────────────
//
// La garde d'origine qui suit ne couvrait que deux prefixes. Tout le reste -
// lancer un jeu, deployer une configuration, appairer un compte - restait
// joignable depuis n'importe quelle page. Et deux details rendaient la chose
// pire qu'elle n'en avait l'air :
//
//   - une liste de chemins interdits pourrit : chaque nouvelle route arrive
//     AUTORISEE par defaut, et personne ne s'en apercoit ;
//   - la garde ne s'appliquait que si l'en-tete Origin etait present. Or une
//     image ou un formulaire n'en envoient pas. Un simple
//     <img src="http://127.0.0.1:12345/api/v1/es/controller/goto?..."> passait.
//
// On interdit donc par VERBE : tout ce qui modifie est refuse aux navigateurs,
// et il faut ajouter une route a la liste pour l'OUVRIR, non pour la fermer.
//
// Le navigateur se reconnait a Sec-Fetch-Site, que tous envoient depuis 2020 -
// y compris sur les images et les formulaires, la ou Origin manque. Un client
// natif (Marquee, Led, le hub) ne l'envoie pas et passe comme avant.
//
// Un overlay LOCAL qui doit ecrire presente le jeton du fichier local : une
// page distante ne peut ni le lire ni le deviner.
app.Use(async (context, next) =>
{
    // La regle est dans GardeDeLHote.EcritureAdmise (testee) :
    //   - lecture, preflight : passe ;
    //   - toutes les routes, pas seulement /api : /nelfeplay/* et /dorequest.php
    //     ecrivent aussi ; leurs appelants legitimes sont des pages de l'API (meme
    //     origine) ou des clients natifs (sans Sec-Fetch-Site ni Origin) ;
    //   - sans Sec-Fetch-Site (navigateur ancien, origine http non sure), une
    //     Origin etrangere compte pour cross-site : aucun client natif n'en envoie ;
    //   - client natif, script, hub : passe (la cle API hors loopback s'applique) ;
    //   - page servie par APIExpose lui-meme (same-origin) : passe ;
    //   - inscription Live Contest : ecriture cross-site LEGITIME de la page de la
    //     plateforme, sans jeton local ; la garde d'ORIGINE juste en dessous valide
    //     que l'appelant est la plateforme officielle (ou le loopback) ;
    //   - sinon le jeton local est exige.
    var request = context.Request;
    if (GardeDeLHote.EcritureAdmise(
            request.Method,
            request.Path,
            request.Headers["Sec-Fetch-Site"].ToString(),
            request.Headers.Origin.ToString(),
            request.Headers.Host.ToString(),
            LocalWriteToken.Matches(request.Headers[LocalWriteToken.HeaderName].FirstOrDefault())))
    {
        await next();
        return;
    }

    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    await context.Response.WriteAsJsonAsync(new
    {
        error = "Écriture refusée depuis un navigateur : jeton local requis.",
        header = LocalWriteToken.HeaderName
    });
});

// Garde d'origine : les commandes locales (lancement de jeux, RetroArch,
// overlay) ne sont JAMAIS pilotables depuis un site web. Une requete
// navigateur cross-origin est refusee sur ces routes ; l'inscription Live
// Contest n'accepte que la plateforme officielle (et le local).
app.Use(async (context, next) =>
{
    var origin = context.Request.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin))
    {
        var path = context.Request.Path;
        var isLoopback = Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.IsLoopback;
        var isPlatform = o is not null && o.Scheme == Uri.UriSchemeHttps &&
                         (o.Host.Equals("nelfetech.com", StringComparison.OrdinalIgnoreCase) ||
                          o.Host.EndsWith(".nelfetech.com", StringComparison.OrdinalIgnoreCase));
        var blockedForWeb =
            path.StartsWithSegments("/api/v1/commands") ||
            path.StartsWithSegments("/api/v1/overlay");
        var contestEnroll = path.StartsWithSegments("/api/v1/livecontest");
        if ((blockedForWeb && !isLoopback) ||
            (contestEnroll && !isLoopback && !isPlatform))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }

    await next();
});

// Private Network Access (Chrome) : une page PUBLIQUE en HTTPS (nelfetech.com)
// qui appelle cette API en LOOPBACK (127.0.0.1) doit recevoir, sur le preflight,
// l'en-tete « Access-Control-Allow-Private-Network: true » - que le CORS ASP.NET
// n'ajoute pas. Sans lui, Chrome bloque le POST (ex. enroll Live Contest) alors
// qu'un simple GET passe. On le pose sur tout preflight qui le demande.
app.Use(async (context, next) =>
{
    if (HttpMethods.IsOptions(context.Request.Method) &&
        context.Request.Headers.TryGetValue("Access-Control-Request-Private-Network", out var pna) &&
        string.Equals(pna, "true", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.Headers["Access-Control-Allow-Private-Network"] = "true";
    }

    await next();
});

app.UseCors();

app.Map("/ws", async context =>
{
    await HandleWebSocketAsync(context, string.Empty);
});

app.Map("/ws/{stream}", async context =>
{
    var stream = context.Request.RouteValues["stream"]?.ToString() ?? string.Empty;
    await HandleWebSocketAsync(context, stream);
});

app.MapControllers();

// Écoute configurable (X-04) : loopback par défaut (borne solo, domicile) ;
// une SALLE multi-bornes passe "Urls": "http://0.0.0.0:12345" dans
// appsettings pour que le hub joigne la borne par le LAN - et active alors
// Security:ApiKey (les requêtes non-loopback exigent X-Api-Key).
var adresseDEcoute = app.Configuration["Urls"] ?? "http://127.0.0.1:12345";
try
{
    app.Run(adresseDEcoute);
}
catch (IOException ex) when (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
{
    // Un AUTRE programme tient le port (une API ne passe plus le verrou) : le dire, sans la fenetre « a cesse de
    // fonctionner ».
    RetroBat.Api.Infrastructure.StartupFatalLog.Write("port-occupe", ex, adresseDEcoute);
    Console.Error.WriteLine("APIExpose ne peut pas ecouter " + adresseDEcoute + " : un autre programme utilise ce port.");
    return 3;
}
return 0;

static async Task HandleWebSocketAsync(HttpContext context, string stream)
{
    var runtimeOptions = context.RequestServices.GetRequiredService<ApiExposeRuntimeOptionsService>();
    if (!runtimeOptions.IsWebSocketEnabled())
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var wsManager = context.RequestServices.GetRequiredService<WebSocketConnectionManager>();
    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    await wsManager.AddSocketAsync(webSocket, stream);

    var buffer = new byte[1024 * 4];
    // Les messages du client (le PlayerDeck demande son instantane, ou le cadre de son theme) : un texte entier, borne a
    // 64 Kio ; au-dela il est lu puis ignore. Les autres clients n'envoyaient rien et ne voient aucune difference.
    var recu = new MemoryStream();
    var tropLong = false;
    WebSocketReceiveResult receiveResult;
    try
    {
    receiveResult = await webSocket.ReceiveAsync(
        new ArraySegment<byte>(buffer), CancellationToken.None);

    while (!receiveResult.CloseStatus.HasValue)
    {
        if (receiveResult.MessageType == WebSocketMessageType.Text && !tropLong)
        {
            if (recu.Length + receiveResult.Count <= 65536) recu.Write(buffer, 0, receiveResult.Count);
            else tropLong = true;
        }

        if (receiveResult.EndOfMessage)
        {
            if (receiveResult.MessageType == WebSocketMessageType.Text && !tropLong && recu.Length > 0)
            {
                await wsManager.HandleClientMessageAsync(webSocket, System.Text.Encoding.UTF8.GetString(recu.GetBuffer(), 0, (int)recu.Length));
            }
            recu.SetLength(0);
            tropLong = false;
        }

        receiveResult = await webSocket.ReceiveAsync(
            new ArraySegment<byte>(buffer), CancellationToken.None);
    }
    }
    catch
    {
        // connexion coupee sans fermeture : on la retire quand meme (un cadre demande par un Deck tombe part avec elle)
        await wsManager.RemoveSocketAsync(webSocket);
        throw;
    }

    await wsManager.RemoveSocketAsync(webSocket);
    await webSocket.CloseAsync(
        receiveResult.CloseStatus.Value,
        receiveResult.CloseStatusDescription,
        CancellationToken.None);
}

public class ProviderHostedService : IHostedService
{
    private readonly IEnumerable<IProvider> _providers;
    private readonly ApiExposeRuntimeOptionsService _runtimeOptions;
    private readonly StartupReadinessState _startupReadiness;
    private readonly ILogger<ProviderHostedService> _logger;
    private readonly List<IProvider> _startedProviders = new();
    private readonly object _startedProvidersLock = new();
    
    public ProviderHostedService(
        IEnumerable<IProvider> providers,
        ApiExposeRuntimeOptionsService runtimeOptions,
        StartupReadinessState startupReadiness,
        ILogger<ProviderHostedService> logger)
    {
        _providers = providers;
        _runtimeOptions = runtimeOptions;
        _startupReadiness = startupReadiness;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var providers = _providers.Where(IsProviderEnabled).ToList();
        foreach (var provider in providers.OfType<EmulationStationWatcherProvider>())
        {
            await StartProviderAsync(provider, cancellationToken);
        }

        _startupReadiness.MarkReady();
        // (brief 13/11, PERF-API-01) la mesure qui compte : du lancement du processus a l'ecoute d'ES.
        try
        {
            var depuisLeLancement = DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime;
            _logger.LogInformation("Demarrage : ecoute d'EmulationStation prete {Ms} ms apres le lancement du processus.",
                (long)depuisLeLancement.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }

        foreach (var provider in providers.Where(provider => provider is not EmulationStationWatcherProvider))
        {
            _ = Task.Run(() => StartProviderAsync(provider, cancellationToken), CancellationToken.None);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        List<IProvider> providers;
        lock (_startedProvidersLock)
        {
            providers = _startedProviders.ToList();
        }

        foreach (var provider in providers)
        {
            await provider.StopAsync(cancellationToken);
        }
    }

    private bool IsProviderEnabled(IProvider provider)
    {
        if (provider is RetroArchWrapperProvider && !_runtimeOptions.IsRetroArchWrapperEnabled())
        {
            return false;
        }

        if (provider is RetroArchConsoleHiscoreProvider && !_runtimeOptions.IsConsoleHighScoreCaptureEnabled())
        {
            return false;
        }

        if (provider is MameOutputsProvider && !_runtimeOptions.IsMameOutputsEnabled())
        {
            return false;
        }

        if (provider is MameLuaIngameProvider && !_runtimeOptions.IsMameLuaIngameEnabled())
        {
            return false;
        }

        return true;
    }

    private async Task StartProviderAsync(IProvider provider, CancellationToken cancellationToken)
    {
        var startedAt = DateTime.UtcNow;
        try
        {
            await provider.StartAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // CELUI D'EMULATIONSTATION EST ATTENDU DANS LE StartAsync DE L'HOTE, donc son echec
            // remontait jusqu'a lui et arretait le processus. Les autres partent detaches, et leur
            // exception etait simplement perdue -- on ne savait meme pas qu'ils n'avaient pas
            // demarre. Dans les deux cas on nomme le fautif et la borne continue.
            _logger.LogError(ex, "Provider {ProviderType} n'a pas demarre ; l'API continue sans lui.",
                provider.GetType().Name);
            return;
        }
        lock (_startedProvidersLock)
        {
            if (!_startedProviders.Contains(provider))
            {
                _startedProviders.Add(provider);
            }
        }

        _logger.LogInformation(
            "Provider started: {ProviderType}, elapsedMs={ElapsedMs}",
            provider.GetType().Name,
            (int)(DateTime.UtcNow - startedAt).TotalMilliseconds);
    }

}

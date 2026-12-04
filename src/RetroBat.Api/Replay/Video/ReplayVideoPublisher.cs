using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Replay.Models;
using RetroBat.Api.Replay.Playback;
using RetroBat.Api.Replay.Sharing;
using RetroBat.Api.Replay.Storage;

namespace RetroBat.Api.Replay.Video;

/// <summary>
/// LES FILMS DES RECORDS (CDC video V2, §4.1). Le serveur dit quoi filmer, la borne rend le film, le serveur
/// ouvre une session d'envoi sur la chaine officielle, et la borne envoie le fichier directement chez Google :
/// le serveur ne voit passer aucun octet de video. L'adresse de session vaut autorisation pour cette seule
/// video : elle ne se journalise pas.
///
/// Le serveur donne aussi son ROLE a la borne (decision du 14 octobre 2026) : une station de rendu filme le haut
/// de tous les classements et va chercher les replays des autres comme pour une lecture ; la borne d'un joueur
/// ne filme rien, ou ses propres records si le serveur le lui demande.
/// </summary>
public sealed class ReplayVideoPublisher
{
    public const string RoleStation = "station";
    public const string RoleJoueur = "player";
    public const string RoleAucun = "none";

    /// <summary>
    /// Ce que la borne sait faire d'un film rendu (09/11) : ROM et coeur exacts, rendu sans recalage, controle de fidelite.
    /// Le site ne donne un role de rendu (station, borne du joueur) qu'a une borne qui le dit : une API plus ancienne
    /// rendrait encore au plus pres, avec recalage.
    /// </summary>
    /// <remarks>
    /// « fidelity=2 » (11/11, 1.9.169) : le score se lit aussi sous Genesis Plus GX et snes9x, et un replay enregistre touche par
    /// touche se relit par le wrapper sans masque. Le site ne propose de replay Mega Drive ou SNES qu'a une borne qui le dit.
    /// </remarks>
    internal const string CapaciteDesFilms = "fidelity=2";

    private readonly ReplayVideoRenderer _rendu;
    private readonly IReplayManifestStore _manifests;
    private readonly IReplayObjectStore _objects;
    private readonly IReplayMetadataStore _meta;
    private readonly ReplayManifestFetcher _manifestFetcher;
    private readonly IReplaySourceResolver _sources;
    private readonly NelfePlayDeviceStore _devices;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<ReplayVideoPublisher> _logger;
    // Les rendus interrompus ou en echec, comptes par replay : au bout de SuiviDesRendus.Seuil, le replay est abandonne (27/11).
    private readonly SuiviDesRendus _suivi = new(Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, "state", "nelfeplay", "rendus-abandonnes.json"));

    public ReplayVideoPublisher(ReplayVideoRenderer rendu, IReplayManifestStore manifests, IReplayObjectStore objects,
        IReplayMetadataStore meta, ReplayManifestFetcher manifestFetcher, IReplaySourceResolver sources,
        NelfePlayDeviceStore devices, IHttpClientFactory httpFactory, ILogger<ReplayVideoPublisher> logger)
    {
        _rendu = rendu; _manifests = manifests; _objects = objects; _meta = meta; _manifestFetcher = manifestFetcher;
        _sources = sources; _devices = devices; _httpFactory = httpFactory; _logger = logger;
    }

    /// <summary>
    /// Un replay a filmer et les bornes de sa performance (frames du replay). <paramref name="Epreuve"/> : un speedrun ou un
    /// challenge, dont le film va du depart a l'arrivee (08/11), sans la coupe des 3 dernieres minutes d'un score.
    /// </summary>
    /// <param name="Controles">Les scores certifies du replay et la fin de leur run (<c>checks</c> du site, 09/11) : le score lu
    /// pendant le rendu doit les retrouver (<see cref="ControleDeFidelite"/>).</param>
    /// <param name="Epreuves">L'epreuve certifiee du replay (11/11) : son defi, sa version et son temps officiel ; l'arrivee
    /// rejouee doit tomber a la bonne image (<see cref="ControleDEpreuve"/>).</param>
    public sealed record Cible(string ReplayId, long? Debut, long? Fin, bool Epreuve = false,
        IReadOnlyList<PointDuScore>? Controles = null, IReadOnlyList<EpreuveCertifiee>? Epreuves = null);

    /// <summary>Ce que le site demande a cette borne.</summary>
    /// <param name="Role"><see cref="RoleStation"/>, <see cref="RoleJoueur"/> ou <see cref="RoleAucun"/> ; null
    /// quand le site n'a pas repondu (ou une borne non appairee).</param>
    public sealed record Liste(string? Role, IReadOnlyList<Cible> Cibles);

    /// <param name="Rendus">Les rendus tentes : zero quand rien de ce que le site demande n'est filmable ici.</param>
    /// <param name="EnvoiRefuse">Le site ou Google ont refuse un envoi (quota du jour, par exemple).</param>
    public sealed record Rapport(int Cibles, int Rendus, int Envoyees, IReadOnlyList<string> Details,
        bool EnvoiRefuse = false);

    /// <summary>
    /// Une borne occupee n'est pas un echec du replay : ces rendus-la ne se signalent pas, le prochain passage
    /// reprendra.
    /// </summary>
    /// <summary>
    /// UN FILM DE RECORD DE SCORE DURE AU MOINS 60 SECONDES (decision du user du 04/12/2026, apres 20 s depuis le 08/11 : le
    /// site garde prive tout film de score de moins de 60 s, <c>ReplayVideoRepository::DUREE_MINIMALE_S</c>). La borne
    /// elargit donc la sequence (<see cref="ElargirALaDuree"/>) ; une partie entiere plus courte ne se rend pas : le site
    /// l'apprend (« trop_court ») et ne la repropose pas. EXCEPTIONS : le film d'une epreuve ou d'un speedrun, du depart a
    /// l'arrivee de son run, part quelle que soit sa duree (SMB 1-4 en 15,59 s) ; la rencontre MULTIPLAYER garde
    /// <see cref="DureeMinimaleRencontreS"/>.
    /// </summary>
    internal const double DureeMinimaleS = 60;

    /// <summary>Minimum d'un film de rencontre MULTIPLAYER (site : <c>FilmDeRencontre::DUREE_MINIMALE_S</c> = 20).</summary>
    internal const double DureeMinimaleRencontreS = 20;

    /// <summary>La sequence [debut, fin] (frames, a <paramref name="fps"/>) dure moins de <see cref="DureeMinimaleS"/>. Pur.</summary>
    internal static bool TropCourt(long debut, long fin, double fps) => (fin - debut) / (fps > 1 ? fps : 60) < DureeMinimaleS;

    /// <summary>
    /// ELARGIT UNE SEQUENCE COURTE A <paramref name="minimum"/> secondes (04/12). D'abord vers l'avant (le debut recule), sans
    /// jamais passer sous <paramref name="debutMin"/> (depart reel du run : credit consomme ou START, jamais la demo), puis
    /// vers l'arriere (la fin avance) jusqu'a <paramref name="finMax"/> (fin lue, game over, ou fin du film). Une sequence deja
    /// assez longue ne bouge pas ; si la partie ne le permet pas, le resultat reste plus court. Pur, meme unite partout.
    /// </summary>
    internal static (double Debut, double Fin) ElargirALaDuree(double debut, double fin, double debutMin, double finMax, double minimum)
    {
        if (fin - debut >= minimum) return (debut, fin);
        debut = Math.Min(debut, Math.Max(debutMin, fin - minimum));
        if (fin - debut < minimum) fin = Math.Max(fin, Math.Min(finMax, debut + minimum));
        return (debut, fin);
    }

    private static readonly HashSet<string> RaisonsPassageres = new(StringComparer.Ordinal)
    {
        "lecture_en_cours", "emulateur_en_cours", "rendu_en_cours",
    };

    /// <summary>Filme et envoie au plus <paramref name="limite"/> records de ce que le site demande.</summary>
    public async Task<Rapport> PublierAsync(int limite, CancellationToken ct)
        => await FilmerAsync(await ListerAsync(ct).ConfigureAwait(false), limite, ct).ConfigureAwait(false);

    /// <summary>
    /// Le role de cette borne et ce qu'elle doit filmer. Demander la liste suffit au site pour finaliser les
    /// films deja envoyes (visibilite, playlist).
    /// </summary>
    public async Task<Liste> ListerAsync(CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new Liste(null, Array.Empty<Cible>());
        return await CiblesAsync(credential, ct).ConfigureAwait(false);
    }

    /// <summary>Filme et envoie au plus <paramref name="limite"/> records de la liste.</summary>
    public async Task<Rapport> FilmerAsync(Liste liste, int limite, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new Rapport(0, 0, 0, new[] { "borne non appairee" });

        var cibles = liste.Cibles;
        var details = new List<string>();
        var envoyees = 0;
        var rendus = 0;
        var refuse = false;
        foreach (var cible in cibles)
        {
            // La limite compte les rendus TENTES, pas les envois reussis : un site qui refuse ne doit pas
            // faire filmer toute la liste (vecu le 14 octobre, une erreur du site et dix rendus de suite).
            if (rendus >= limite) break;
            // La capture de cette partie attend encore la decision du site ou son envoi : la borne ne la rend pas en double.
            if (liste.Role != RoleStation && CaptureEnAttente(cible.ReplayId))
            {
                details.Add(cible.ReplayId + " : capture en attente sur cette borne");
                continue;
            }
            if (_suivi.EstAbandonne(cible.ReplayId))
            {
                details.Add(cible.ReplayId + " : rendu abandonne (interrompu ou en echec " + SuiviDesRendus.Seuil + " fois)");
                continue;
            }
            var manifest = _manifests.GetManifest(cible.ReplayId);
            if (manifest is null || !_objects.HasObject(manifest.Object.Sha256))
            {
                // Une station filme les records des autres : elle va chercher leur replay.
                manifest = liste.Role == RoleStation
                    ? await AcquerirAsync(cible.ReplayId, manifest, ct).ConfigureAwait(false)
                    : null;
                if (manifest is null)
                {
                    details.Add(cible.ReplayId + " : replay absent de cette borne");
                    await SignalerEchecAsync(credential, cible.ReplayId, "replay_absent", ct).ConfigureAwait(false);
                    continue;
                }
            }

            var (debut, fin) = cible.Epreuve
                ? SequenceDEpreuveDuReplay(cible.Debut, cible.Fin, manifest.Frames.ReplayEnd, manifest.Frames.NominalFps)
                : SequenceDuReplay(cible.Debut, cible.Fin, manifest.Frames.ReplayEnd, manifest.Frames.NominalFps);
            if (!cible.Epreuve && TropCourt(debut, fin, manifest.Frames.NominalFps))
            {
                details.Add(cible.ReplayId + " : moins de " + DureeMinimaleS + " s, pas de film");
                await SignalerEchecAsync(credential, cible.ReplayId, "trop_court", ct).ConfigureAwait(false);
                continue;
            }

            rendus++;
            var dossier = Path.Combine(_objects.TempRoot, "video", cible.ReplayId);
            try
            {
                ReplayVideoRenderer.RenduVideo film;
                try
                {
                    film = await _rendu.RendreAsync(cible.ReplayId, debut, fin, ct, cible.Controles, cible.Epreuves).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Interrompu (une partie commence, le joueur se sert de la borne) : c'est un essai sans film. Sans compte, le
                    // meme replay revenait a chaque sortie de jeu, pour toujours (27/11).
                    if (_suivi.NoterUnEchec(cible.ReplayId)) await AbandonnerAsync(credential, cible.ReplayId, "rendu_interrompu").ConfigureAwait(false);
                    throw;
                }
                if (!film.Ok || film.Fichier is null)
                {
                    var raison = film.Raison ?? "incomplet";
                    details.Add(cible.ReplayId + " : rendu " + raison);
                    if (!RaisonsPassageres.Contains(raison) && _suivi.NoterUnEchec(cible.ReplayId))
                        _logger.LogWarning("Video : {ReplayId} abandonne apres {Seuil} rendus sans film ({Raison}).", cible.ReplayId, SuiviDesRendus.Seuil, raison);
                    // Sinon le meme echec reviendrait en tete a chaque passage et bloquerait la file : le site
                    // le compte comme un essai, le repropose plus tard, puis l'abandonne.
                    if (!RaisonsPassageres.Contains(raison))
                        await SignalerEchecAsync(credential, cible.ReplayId, "rendu_" + raison, ct).ConfigureAwait(false);
                    continue;
                }
                _suivi.NoterUneReussite(cible.ReplayId);
                // LE CONTROLE DE FIDELITE (09/11) : un replay qui ne rejoue pas la partie ne part jamais ; la station ne
                // filme que ce qu'elle a verifie, la borne du joueur (meme ROM, meme coeur, memes reglages) envoie aussi un
                // film qu'elle n'a pas pu verifier, en le disant.
                if (RefusDeFidelite(film.Fidelite, liste.Role == RoleStation) is { } refusFidelite)
                {
                    details.Add(cible.ReplayId + " : " + refusFidelite + " (" + film.DetailFidelite + "), pas d'envoi");
                    _logger.LogWarning("Video : {ReplayId} non envoye, {Refus} ({Detail}).", cible.ReplayId, refusFidelite, film.DetailFidelite);
                    await SignalerEchecAsync(credential, cible.ReplayId, refusFidelite, ct).ConfigureAwait(false);
                    continue;
                }

                // UN FILM RENDU D'UN JEU VERTICAL NE PART JAMAIS COUCHE (29/11, films de Getupor) : l'image affichee n'est pas
                // redressee quand le coeur se tait sur sa rotation ; le rendu la redresse lui-meme (film.Rotation) quand MAME connait le sens,
                // sinon le film ne part pas.
                if (MatroskaEntete.Lire(film.Fichier) is { } enteteRendu
                    && ReplayCaptureService.VerticalFilmeCouche(
                        ReplayCaptureService.JeuVerticalDuGroupe(manifest.Game.SystemFolder ?? manifest.Game.SystemId, manifest.Game.RomGroup),
                        enteteRendu.Largeur, enteteRendu.Hauteur, film.Rotation))
                {
                    details.Add(cible.ReplayId + " : jeu vertical rendu couche (" + enteteRendu.Largeur + "x" + enteteRendu.Hauteur + "), pas d'envoi");
                    _logger.LogWarning("Video : {ReplayId} non envoye, jeu vertical rendu couche ({L}x{H}).", cible.ReplayId, enteteRendu.Largeur, enteteRendu.Hauteur);
                    await SignalerEchecAsync(credential, cible.ReplayId, "image_couchee", ct).ConfigureAwait(false);
                    continue;
                }

                var (videoId, refus) = await EnvoyerAsync(credential, cible.ReplayId, film.Fichier, film.Debut, film.Fin,
                    manifest.Frames.NominalFps, ct).ConfigureAwait(false);
                if (videoId is null && refus == FilmIncomplet)
                {
                    // (08/11) le site refuse ce film d'epreuve, plus court que son run : c'est un essai de ce replay, la file
                    // continue.
                    details.Add(cible.ReplayId + " : film plus court que son run, refuse par le site");
                    await SignalerEchecAsync(credential, cible.ReplayId, FilmIncomplet, ct).ConfigureAwait(false);
                    continue;
                }
                if (videoId is null && refus is not null && RefusDefinitifs.Contains(refus))
                {
                    // (11/11) UN REFUS DEFINITIF N'ARRETE PAS LA FILE : « pas_un_record » (le record a ete battu pendant le
                    // rendu), « deja_filme » (une autre borne l'a envoye) ne se retentent jamais, et ne valent pas l'heure
                    // d'attente d'un quota. Le site ne les repropose plus ; « taille » se compte comme un essai, sinon le
                    // meme film trop gros se rendrait a chaque passage.
                    details.Add(cible.ReplayId + " : refus definitif du site (" + refus + ")");
                    if (RefusACompter(refus))
                        await SignalerEchecAsync(credential, cible.ReplayId, refus, ct).ConfigureAwait(false);
                    continue;
                }
                if (videoId is null)
                {
                    // Session refusee par le site ou envoi refuse par Google : on s'arrete la, le prochain
                    // passage reprendra.
                    details.Add(cible.ReplayId + " : envoi refuse");
                    refuse = true;
                    break;
                }
                var confirme = await PosterAsync(credential, "videos/complete", new JsonObject
                {
                    ["replay_id"] = cible.ReplayId,
                    ["youtube_video_id"] = videoId,
                    ["run_start_frame"] = film.Debut,
                    ["run_end_frame"] = film.Fin,
                    ["fps"] = manifest.Frames.NominalFps,
                    ["fidelity"] = film.Fidelite,
                }, ct).ConfigureAwait(false);
                details.Add(cible.ReplayId + " : envoyee (" + videoId + ")" + (confirme is null ? ", confirmation refusee" : ""));
                if (confirme is not null) envoyees++;
            }
            finally
            {
                // Le film n'est plus utile : envoye, a refaire au prochain passage, ou interrompu.
                try { if (Directory.Exists(dossier)) Directory.Delete(dossier, recursive: true); }
                catch { /* zone de travail */ }
            }
        }
        _logger.LogInformation("Video : {Envoyees} film(s) envoye(s) sur {Cibles} cible(s). {Details}",
            envoyees, cibles.Count, string.Join(" | ", details));
        return new Rapport(cibles.Count, rendus, envoyees, details, refuse);
    }

    /// <summary>Le replay est abandonne : le journal le dit et le site le compte comme un essai (jamais bloquant).</summary>
    private async Task AbandonnerAsync(string credential, string replayId, string raison)
    {
        _logger.LogWarning("Video : {ReplayId} abandonne apres {Seuil} rendus interrompus ({Raison}) ; repris dans {Heures} h au plus tot.",
            replayId, SuiviDesRendus.Seuil, raison, SuiviDesRendus.Duree.TotalHours);
        using var delai = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await SignalerEchecAsync(credential, replayId, raison, delai.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// La raison de ne pas envoyer un film rendu, selon son controle de fidelite, ou null pour l'envoyer. « desync » : le replay
    /// ne rejoue pas la partie, refus definitif au site. « non_verifie » : refuse a une station seulement (dernier recours,
    /// 09/11). Pur.
    /// </summary>
    internal static string? RefusDeFidelite(string? fidelite, bool station)
        => fidelite switch
        {
            ControleDeFidelite.Fidele => null,
            ControleDeFidelite.Desync => ControleDeFidelite.Desync,
            _ => station ? ControleDeFidelite.NonVerifie : null,
        };

    /// <summary>
    /// Une capture de ce replay est-elle gardee sur cette borne (fiche <c>captures\&lt;replay&gt;.json</c>), en attente de la
    /// decision du site ou de son envoi ?
    /// </summary>
    private bool CaptureEnAttente(string replayId)
    {
        try
        {
            return File.Exists(Path.Combine(Path.GetFullPath(Path.Combine(_objects.TempRoot, "..", "captures")), replayId + ".json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// POURQUOI LA BORNE N'A PAS FILME CETTE PARTIE (decision du user du 09/11) : la capture n'a pas eu lieu ou a ete
    /// abandonnee (filtre d'image, place, borne modeste, rotation...). Le site le note (exploitation) et la borne du joueur
    /// rendra le film depuis son replay, au repos, sans attendre. Seulement pour une partie avec replay ; jamais bloquant.
    /// </summary>
    public async Task SignalerNonCaptureAsync(string replayId, string raison, string? detail, CancellationToken ct)
    {
        if (!FilmSignalable(replayId)) return;
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return;
        try
        {
            await PosterAsync(credential, "videos/no-capture", new JsonObject
            {
                ["replay_id"] = replayId,
                ["reason"] = raison,
                ["detail"] = detail is { Length: > 200 } ? detail[..200] : detail,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Video : raison de non-capture de {ReplayId} non transmise ({Message}).", replayId, ex.Message);
        }
    }

    /// <summary>
    /// Les films dont la non-capture se dit au site (11/11) : une partie avec replay (<c>rp_</c>), un film sans replay
    /// (<c>fm_</c>, MAME) et une rencontre MULTIPLAYER (<c>mp_</c>). Pur.
    /// </summary>
    internal static bool FilmSignalable(string? replayId)
        => replayId is { Length: > 3 } id && (id.StartsWith("rp_", StringComparison.Ordinal)
            || id.StartsWith(ReplayCaptureService.PrefixeSansReplay, StringComparison.Ordinal)
            || id.StartsWith(ReplayCaptureService.PrefixeMultiplayer, StringComparison.Ordinal));

    /// <summary>
    /// Le detail envoye avec une non-capture, ou null si ce film ne se signale pas : celui d'une rencontre porte sa gameroom
    /// (le site ne la retrouve pas autrement, aucun film ne la relie), le tout en 200 caracteres. Pur.
    /// </summary>
    internal static string? DetailDeNonCapture(string? replayId, string? detail, string? room)
    {
        if (!FilmSignalable(replayId)) return null;
        var texte = replayId!.StartsWith(ReplayCaptureService.PrefixeMultiplayer, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(room)
            ? "gameroom " + room.Trim() + (string.IsNullOrWhiteSpace(detail) ? "" : " : " + detail)
            : detail ?? "";
        return texte.Length > 200 ? texte[..200] : texte;
    }

    /// <summary>
    /// LA SEQUENCE DU RECORD RENDUE DEPUIS UN REPLAY (decision du 15 octobre 2026 : seule la sequence du record part
    /// sur YouTube, la partie entiere se regarde avec le replay). Le rendu ne lit pas le score : comme une capture
    /// sans courbe (<see cref="ReplayCaptureService.SequenceDuRecord"/>), la fin du run, 3 minutes au plus, et 2 s
    /// apres. Sans bornes (score d'avant la 1.9.49), la fin du replay. En frames du replay. Pur.
    /// </summary>
    internal static (long Debut, long Fin) SequenceDuReplay(long? runDebut, long? runFin, long finDuReplay, double fps)
    {
        var ips = fps > 1 ? fps : 60;
        var finDuRun = runFin is long f && f > 0 ? Math.Min(f, finDuReplay) : finDuReplay;
        var debutMin = Math.Max(0, runDebut ?? 0);
        var debut = Math.Max(debutMin, finDuRun - (long)Math.Round(180 * ips));
        var fin = Math.Min(finDuRun + (long)Math.Round(2 * ips), finDuReplay);
        debut = Math.Min(debut, fin);
        // Moins de 60 s (04/12) : la fin avance jusqu'a la fin du replay (le debut est deja le depart du run).
        var (_, finElargie) = ElargirALaDuree(debut, fin, debutMin, finDuReplay, DureeMinimaleS * ips);
        return (debut, (long)Math.Round(finElargie));
}

    /// <summary>
    /// LE FILM D'UNE EPREUVE RENDU DEPUIS SON REPLAY (08/11, demande du user : du depart a l'arrivee du run, jamais un bout de
    /// fin). Les bornes que la borne du joueur a posees (3 s avant le depart, 3 s apres l'arrivee), et 2 s de plus a la fin,
    /// sans plafond de 3 minutes. Sans bornes, tout le replay. En frames du replay. Pur.
    /// </summary>
    internal static (long Debut, long Fin) SequenceDEpreuveDuReplay(long? runDebut, long? runFin, long finDuReplay, double fps)
    {
        var ips = fps > 1 ? fps : 60;
        var finDuRun = runFin is long f && f > 0 ? Math.Min(f, finDuReplay) : finDuReplay;
        var fin = Math.Min(finDuRun + (long)Math.Round(2 * ips), finDuReplay);
        var debut = Math.Max(0, runDebut ?? 0);
        return (Math.Min(debut, fin), fin);
    }

    /// <summary>
    /// Ce replay ne se filme pas ici : le site le compte comme un essai. Sans reponse, rien de grave, il
    /// reviendra au prochain passage.
    /// </summary>
    private async Task SignalerEchecAsync(string credential, string replayId, string raison, CancellationToken ct)
    {
        try
        {
            await PosterAsync(credential, "videos/failed", new JsonObject
            {
                ["replay_id"] = replayId,
                ["reason"] = raison,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Video : echec de {ReplayId} non signale.", replayId);
        }
    }

    private async Task<Liste> CiblesAsync(string credential, CancellationToken ct)
    {
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(60));
            using var reponse = await client.GetAsync("/api/v1/agent/videos/targets?" + CapaciteDesFilms, ct).ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode) return new Liste(null, Array.Empty<Cible>());
            return LireLaListe(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Video : liste des records a filmer injoignable.");
            return new Liste(null, Array.Empty<Cible>());
        }
    }

    /// <summary>
    /// La reponse du site. Un site d'avant les roles ne dit rien : la borne filme alors ses propres records,
    /// comme avant. Pur, pour etre teste.
    /// </summary>
    internal static Liste LireLaListe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var racine = doc.RootElement;
        var role = racine.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString() switch
            {
                RoleStation => RoleStation,
                RoleAucun => RoleAucun,
                _ => RoleJoueur,
            }
            : RoleJoueur;
        var sortie = new List<Cible>();
        if (racine.TryGetProperty("targets", out var liste) && liste.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in liste.EnumerateArray())
            {
                var id = c.TryGetProperty("replay_id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                if (string.IsNullOrEmpty(id)) continue;
                var controles = new List<PointDuScore>();
                var epreuves = new List<EpreuveCertifiee>();
                if (c.TryGetProperty("checks", out var points) && points.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in points.EnumerateArray())
                    {
                        if (p.ValueKind != JsonValueKind.Object) continue;
                        // (11/11) une epreuve : son defi, sa version et son temps officiel (images, penalites comprises).
                        if (p.TryGetProperty("challenge_id", out var defi) && defi.ValueKind == JsonValueKind.String
                            && Nombre(p, "version") is long version && Nombre(p, "frames") is long images)
                        {
                            epreuves.Add(new EpreuveCertifiee(defi.GetString()!, (int)version, images, Nombre(p, "end_frame")));
                            continue;
                        }
                        if (Nombre(p, "end_frame") is long finFrame && Nombre(p, "score") is long score)
                            controles.Add(new PointDuScore(finFrame, score));
                    }
                }
                sortie.Add(new Cible(id!, Nombre(c, "run_start_frame"), Nombre(c, "run_end_frame"),
                    c.TryGetProperty("challenge", out var ep) && ep.ValueKind == JsonValueKind.True, controles.Count > 0 ? controles : null,
                    epreuves.Count > 0 ? epreuves : null));
            }
        }
        return new Liste(role, sortie);
    }

    /// <summary>
    /// Le replay d'une autre borne, recupere comme pour une lecture : le manifeste aupres de la plateforme,
    /// l'objet aupres des miroirs et des noeuds, verifie avant d'etre range (et encore au rendu). Null s'il
    /// n'arrive pas.
    /// </summary>
    private async Task<ReplayManifest?> AcquerirAsync(string replayId, ReplayManifest? manifest, CancellationToken ct)
    {
        try
        {
            if (manifest is null)
            {
                manifest = await _manifestFetcher.FetchAsync(replayId, ct).ConfigureAwait(false);
                if (manifest is null) return null;
                _manifests.SaveManifest(manifest);
                if (_meta.GetMeta(replayId) is null)
                    _meta.SaveMeta(ReplayLocalMetadata.Fresh(replayId) with { CreatedByThisDevice = false });
            }
            var trouve = await _sources.FindObjectAsync(manifest, ct).ConfigureAwait(false);
            if (trouve == ReplayObjectSearch.Present && _objects.HasObject(manifest.Object.Sha256)) return manifest;
            _logger.LogInformation("Video : replay {ReplayId} pas encore disponible pour la station ({Etat}).", replayId, trouve);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Video : recuperation du replay {ReplayId} echouee.", replayId);
            return null;
        }
    }

    /// <summary>Ce que devient une capture apres sa demande d'envoi.</summary>
    public enum IssueDeCapture
    {
        /// <summary>Envoyee chez Google et confirmee au site.</summary>
        Envoyee,
        /// <summary>Pas un record, deja filme ou pas a cette borne : le film peut etre efface.</summary>
        Inutile,
        /// <summary>Pas encore decidable (score ou replay pas encore arrives), quota, reseau : on reessaiera.</summary>
        PlusTard,
        /// <summary>Le site veut le film (c'est un record) : sa version YouTube peut se fabriquer.</summary>
        Voulue,
    }

    /// <summary>Le type d'un film pour Google : FLV pour la version YouTube d'un film a la taille d'origine. Pur.</summary>
    internal static string TypeDuFilm(string fichier)
        => string.Equals(Path.GetExtension(fichier), ".flv", StringComparison.OrdinalIgnoreCase) ? "video/x-flv" : "video/x-matroska";

    /// <summary>
    /// LE FILM A LA TAILLE D'ORIGINE (decision du 15 octobre 2026) : avant de fabriquer sa version YouTube, la borne
    /// demande au site si la partie est un record, sans ouvrir de session (<c>check</c>). Le site fait les memes
    /// verifications que pour l'envoi ; « Voulue », la borne fabrique la version puis l'envoie par
    /// <see cref="EnvoyerCaptureAsync"/>.
    /// </summary>
    public async Task<ResultatDeCapture> CaptureVoulueAsync(string replayId, long taille, IReadOnlyList<string>? sessions,
        CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new(IssueDeCapture.PlusTard, "borne non appairee");
        var demande = new JsonObject
        {
            ["replay_id"] = replayId,
            ["size"] = taille,
            ["type"] = "video/x-flv",
            ["source"] = "capture",
            ["check"] = true,
        };
        if (sessions is { Count: > 0 })
            demande["sessions"] = new JsonArray(sessions.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(60));
            using var contenu = new StringContent(demande.ToJsonString(), Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/videos/upload-session", contenu, ct).ConfigureAwait(false);
            var corps = JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            if (reponse.IsSuccessStatusCode && corps?["wanted"] is JsonValue voulu && voulu.TryGetValue<bool>(out var oui) && oui)
            {
                // Les bornes du run qui fait le record (absentes pour un film sans replay ou un score sans bornes).
                var run = corps["run"] as JsonObject;
                return new(IssueDeCapture.Voulue, "record", RunDebutFrame: EntierJson(run?["start_frame"]),
                    RunFinFrame: EntierJson(run?["end_frame"]), Epreuve: EstUneEpreuve(run));
            }
            // Un site d'avant cette question ouvrirait une session : il n'en rend pas ici (le FLV lui est inconnu).
            var raison = (string?)corps?["reason"] ?? "http_" + (int)reponse.StatusCode;
            return new(RefusDefinitifs.Contains(raison) ? IssueDeCapture.Inutile : IssueDeCapture.PlusTard, raison);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Video : site injoignable pour la decision de {ReplayId}.", replayId);
            return new(IssueDeCapture.PlusTard, "site injoignable");
        }
    }

    /// <summary>
    /// LE FILM D'UNE RENCONTRE EST-IL VOULU ? (CDC films MULTIPLAYER, lot M2, 08/11) Comme pour un record, la borne demande avant
    /// de fabriquer la version YouTube (<c>check</c>, aucune session ouverte) : le site verifie l'hote, le vrai depart, la fin
    /// lue, la portion et le plafond des rencontres. <paramref name="rencontre"/> : <see cref="ReplayCaptureService.ChampsDeLaRencontre"/>.
    /// </summary>
    public async Task<ResultatDeCapture> RencontreVoulueAsync(string replayId, long taille, JsonObject rencontre, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new(IssueDeCapture.PlusTard, "borne non appairee");
        var demande = AvecLaRencontre(new JsonObject
        {
            ["replay_id"] = replayId,
            ["size"] = taille,
            ["type"] = "video/x-flv",
            ["check"] = true,
        }, rencontre);
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(60));
            using var contenu = new StringContent(demande.ToJsonString(), Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/videos/upload-session", contenu, ct).ConfigureAwait(false);
            var corps = JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            if (reponse.IsSuccessStatusCode && corps?["wanted"] is JsonValue voulu && voulu.TryGetValue<bool>(out var oui) && oui)
                return new(IssueDeCapture.Voulue, "rencontre");
            // Un site d'avant les films de rencontres repond comme a une capture sans score : « pas_encore » ou
            // « replay.not_owned », que la borne retente, puis oublie au bout de trois heures.
            var raison = (string?)corps?["reason"] ?? "http_" + (int)reponse.StatusCode;
            return new(RefusDefinitifs.Contains(raison) ? IssueDeCapture.Inutile : IssueDeCapture.PlusTard, raison);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Video : site injoignable pour la decision de la rencontre {ReplayId}.", replayId);
            return new(IssueDeCapture.PlusTard, "site injoignable");
        }
    }

    /// <summary>
    /// La demande avec les champs de la rencontre : la source « multiplayer » remplace « capture », et les frames d'un replay
    /// n'ont pas de sens pour elle. Pur.
    /// </summary>
    internal static JsonObject AvecLaRencontre(JsonObject demande, JsonObject rencontre)
    {
        demande.Remove("run_start_frame");
        demande.Remove("run_end_frame");
        demande.Remove("fps");
        foreach (var (cle, valeur) in rencontre) demande[cle] = valeur?.DeepClone();
        demande["source"] = "multiplayer";
        return demande;
    }

    /// <summary>
    /// Les refus qui rendent une capture inutile pour toujours. « replay.not_owned » n'en est pas un : juste
    /// apres la partie, le replay n'est pas encore relie au score (vecu le 14 octobre, Metal Slug 3 : demande
    /// 0,2 s apres la fin, replay finalise 5 s plus tard).
    /// </summary>
    private static readonly HashSet<string> RefusDefinitifs = new(StringComparer.Ordinal)
    {
        "pas_un_record", "deja_filme", "taille",
        // (08/11) le film d'une epreuve coupe plus court que son run : la station le refera depuis le replay.
        FilmIncomplet,
        // (08/11) le film d'une rencontre MULTIPLAYER que le site ne prendra jamais.
        "pas_l_hote", "sans_vrai_depart", "un_seul_humain", "partie_libre", "rencontre_annulee", "rencontre_inconnue",
        "portion_decalee", "portion_inconnue", "trop_court", "trop_long", "joueur_retire", "pas_une_rencontre",
    };

    /// <summary>
    /// Un refus definitif a dire au site comme un essai rate du replay : le site ne le repropose plus de lui-meme que pour
    /// « pas_un_record » et « deja_filme » (sa liste les ecarte deja). Pur.
    /// </summary>
    internal static bool RefusACompter(string refus) => refus is not ("pas_un_record" or "deja_filme");

    /// <summary>Le refus est-il definitif (jamais retente) ? Pur.</summary>
    internal static bool RefusDefinitif(string? refus) => refus is not null && RefusDefinitifs.Contains(refus);

    /// <summary>Le refus du site pour un film d'epreuve plus court que son run (08/11).</summary>
    internal const string FilmIncomplet = "film_incomplet";

    /// <summary>
    /// Ce que donne une demande d'envoi de capture : l'issue, son detail, la video si elle existe, et pour une capture
    /// voulue les bornes (frames du replay) du run qui fait le record, d'ou se tire sa sequence.
    /// </summary>
    public sealed record ResultatDeCapture(IssueDeCapture Issue, string Detail, string? VideoId = null, bool Confirmee = false,
        long? RunDebutFrame = null, long? RunFinFrame = null, bool Epreuve = false);

    /// <summary>
    /// Le run designe par le site est-il celui d'une epreuve (speedrun, challenge) ? Le site le dit (« challenge »), et a
    /// defaut son reglement le dit (« ch-... », site d'avant le 08/11). Pur.
    /// </summary>
    internal static bool EstUneEpreuve(JsonObject? run)
    {
        if (run is null) return false;
        if (run["challenge"] is JsonValue v && v.TryGetValue<bool>(out var oui)) return oui;
        return run["ruleset"] is JsonValue r && r.TryGetValue<string>(out var regle)
            && regle.StartsWith("ch-", StringComparison.Ordinal);
    }

    /// <summary>Un entier d'une reponse JSON, ou null s'il manque ou n'en est pas un. Pur.</summary>
    internal static long? EntierJson(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : n is JsonValue d && d.TryGetValue<double>(out var x) ? (long)x : null;

    /// <summary>
    /// LE FILM D'UNE PARTIE, CAPTE PENDANT LE JEU (decision du 14 octobre 2026). Le site dit si la partie est un
    /// record ; si oui, il ouvre la session d'envoi et la borne envoie le film directement chez Google, puis le
    /// confirme avec la portion filmee du replay (<paramref name="debutFilm"/> et <paramref name="finFilm"/>, en
    /// frames du replay). Le film d'une partie sans replay porte un identifiant a lui et les <paramref name="sessions"/>
    /// de ses scores, par lesquelles le site la retrouve.
    /// <para>L'ENVOI SE REPREND (remarque du 14 octobre 2026) : <paramref name="session"/> est celle d'un envoi
    /// precedent, ou null ; Google dit ce qu'il a deja recu et l'envoi repart de la, sans rouvrir de session ni
    /// recompter le quota. <paramref name="memoriser"/> garde la session sur la borne des son ouverture, pour
    /// qu'une partie lancee, une borne eteinte ou une coupure du reseau ne perdent rien.</para>
    /// </summary>
    public async Task<ResultatDeCapture> EnvoyerCaptureAsync(string replayId, string fichier, long debutFilm, long finFilm,
        double fps, IReadOnlyList<string>? sessions, string? session, Func<string?, Task> memoriser, CancellationToken ct,
        JsonObject? rencontre = null)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new(IssueDeCapture.PlusTard, "borne non appairee");
        var taille = new FileInfo(fichier).Length;

        // Pas de redirection automatique : Google repond 308 « reprise incomplete » pendant un envoi. La version YouTube
        // d'une longue partie pese quelques Go : une partie qui commence arrete l'envoi, pas une limite de temps.
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromHours(12) };
        string? videoId = null;
        long dejaRecus = 0;
        if (!string.IsNullOrEmpty(session))
        {
            var (recus, id) = await EtatDeLaSessionAsync(http, session, taille, ct).ConfigureAwait(false);
            if (recus < 0)
            {
                // Session expiree ou perdue chez Google : on en rouvre une.
                session = null;
                await memoriser(null).ConfigureAwait(false);
            }
            else
            {
                dejaRecus = recus;
                videoId = id;
                if (dejaRecus > 0 && videoId is null)
                    _logger.LogInformation("Video : envoi de {ReplayId} repris a {Recus} octets sur {Taille}.", replayId, dejaRecus, taille);
            }
        }
        if (string.IsNullOrEmpty(session))
        {
            var demande = new JsonObject
            {
                ["replay_id"] = replayId,
                ["size"] = taille,
                ["type"] = TypeDuFilm(fichier),
                ["source"] = "capture",
                // La portion filmee (08/11) : le site refuse un film d'epreuve plus court que son run.
                ["run_start_frame"] = debutFilm,
                ["run_end_frame"] = finFilm,
                ["fps"] = fps,
            };
            // Le film d'une partie sans replay : le site retrouve la partie par les sessions de ses scores.
            if (sessions is { Count: > 0 })
                demande["sessions"] = new JsonArray(sessions.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            // Le film d'une rencontre MULTIPLAYER (08/11) : sa gameroom et sa portion, a la place des frames d'un replay.
            if (rencontre is not null) demande = AvecLaRencontre(demande, rencontre);
            var (adresse, raison) = await OuvrirSessionAsync(credential, demande, ct).ConfigureAwait(false);
            if (adresse is null)
                return new(raison is not null && RefusDefinitifs.Contains(raison) ? IssueDeCapture.Inutile : IssueDeCapture.PlusTard,
                    raison ?? "site injoignable");
            session = adresse;
            await memoriser(session).ConfigureAwait(false);
        }

        videoId ??= await EnvoyerLeResteAsync(http, session, replayId, fichier, dejaRecus, taille, ct).ConfigureAwait(false);
        if (videoId is null) return new(IssueDeCapture.PlusTard, "envoi incomplet, repris au prochain passage");
        var confirmee = await ConfirmerAsync(replayId, videoId, debutFilm, finFilm, fps, ct).ConfigureAwait(false);
        return new(IssueDeCapture.Envoyee, videoId + (confirmee ? "" : ", confirmation a refaire"), videoId, confirmee);
    }

    /// <summary>Dit au site que la video est chez Google, avec la portion filmee du replay.</summary>
    public async Task<bool> ConfirmerAsync(string replayId, string videoId, long debutFilm, long finFilm, double fps,
        CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return false;
        try
        {
            return await PosterAsync(credential, "videos/complete", new JsonObject
            {
                ["replay_id"] = replayId,
                ["youtube_video_id"] = videoId,
                ["run_start_frame"] = debutFilm,
                ["run_end_frame"] = finFilm,
                ["fps"] = fps,
            }, ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Video : confirmation de {ReplayId} non passee.", replayId);
            return false;
        }
    }

    /// <summary>
    /// L'etat du film d'un replay au site : « ready », « processing », « uploading », « failed », « none » ; null si
    /// le site ne repond pas.
    /// </summary>
    public async Task<string?> EtatDuFilmAsync(string replayId, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return null;
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(30));
            using var reponse = await client.GetAsync("/api/v1/agent/videos/state?replay_id=" + Uri.EscapeDataString(replayId), ct)
                .ConfigureAwait(false);
            if (!reponse.IsSuccessStatusCode) return null;
            var corps = JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            return (string?)corps?["status"];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Video : etat du film de {ReplayId} inconnu.", replayId);
            return null;
        }
    }

    /// <summary>
    /// Ce que Google a deja recu de cette session : le nombre d'octets, et l'identifiant de la video si l'envoi est
    /// complet. -1 si la session n'existe plus.
    /// </summary>
    private async Task<(long Recus, string? VideoId)> EtatDeLaSessionAsync(HttpClient http, string adresse, long taille,
        CancellationToken ct)
    {
        try
        {
            using var requete = new HttpRequestMessage(HttpMethod.Put, adresse) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            requete.Content.Headers.ContentRange = new ContentRangeHeaderValue(taille);
            using var reponse = await http.SendAsync(requete, ct).ConfigureAwait(false);
            if ((int)reponse.StatusCode == 308)
                return (OctetsRecus(reponse.Headers.TryGetValues("Range", out var plages) ? plages.FirstOrDefault() : null), null);
            if (reponse.IsSuccessStatusCode)
                return (taille, (string?)(JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject)?["id"]);
            return (-1, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Video : session d'envoi illisible, une autre sera ouverte.");
            return (-1, null);
        }
    }

    /// <summary>
    /// Les octets deja recus d'apres l'en-tete Range d'une reprise (« bytes=0-1048575 ») : 1048576 ici, 0 sans
    /// en-tete. Pur, pour etre teste.
    /// </summary>
    internal static long OctetsRecus(string? plage)
    {
        if (string.IsNullOrWhiteSpace(plage)) return 0;
        var tiret = plage.LastIndexOf('-');
        return tiret >= 0 && long.TryParse(plage[(tiret + 1)..].Trim(), out var dernier) && dernier >= 0 ? dernier + 1 : 0;
    }

    /// <summary>
    /// Envoie le film a partir de <paramref name="debut"/> (0 pour un premier envoi). Rend l'identifiant YouTube
    /// quand Google a tout recu ; null si l'envoi s'arrete avant (la session reste valable pour reprendre).
    /// </summary>
    private async Task<string?> EnvoyerLeResteAsync(HttpClient http, string adresse, string replayId, string fichier,
        long debut, long taille, CancellationToken ct)
    {
        await using var flux = new FileStream(fichier, FileMode.Open, FileAccess.Read, FileShare.Read);
        flux.Seek(debut, SeekOrigin.Begin);
        using var contenu = new StreamContent(flux);
        contenu.Headers.ContentType = new MediaTypeHeaderValue(TypeDuFilm(fichier));
        contenu.Headers.ContentLength = taille - debut;
        if (debut > 0) contenu.Headers.ContentRange = new ContentRangeHeaderValue(debut, taille - 1, taille);
        try
        {
            using var reponse = await http.PutAsync(adresse, contenu, ct).ConfigureAwait(false);
            if (reponse.IsSuccessStatusCode)
                return (string?)(JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject)?["id"];
            _logger.LogWarning("Video : envoi de {ReplayId} interrompu par Google ({Statut}), repris au prochain passage.",
                replayId, (int)reponse.StatusCode);
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "Video : envoi de {ReplayId} coupe par le reseau, repris au prochain passage.", replayId);
            return null;
        }
    }

    /// <summary>
    /// Demande au site la session d'envoi : son adresse, ou la raison du refus (null si le site n'a pas repondu).
    /// L'adresse vaut autorisation pour cette seule video : elle ne se journalise pas.
    /// </summary>
    private async Task<(string? Adresse, string? Raison)> OuvrirSessionAsync(string credential, JsonObject demande,
        CancellationToken ct)
    {
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(60));
            using var contenu = new StringContent(demande.ToJsonString(), Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/videos/upload-session", contenu, ct).ConfigureAwait(false);
            var corps = JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            var adresse = (string?)corps?["session"];
            if (reponse.IsSuccessStatusCode && !string.IsNullOrEmpty(adresse)) return (adresse, null);
            var raison = (string?)corps?["reason"] ?? "http_" + (int)reponse.StatusCode;
            _logger.LogInformation("Video : envoi de {ReplayId} refuse par le site ({Raison}).", (string?)demande["replay_id"], raison);
            return (null, raison);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Video : site injoignable pour la session d'envoi.");
            return (null, null);
        }
    }

    /// <summary>Ouvre la session, envoie le film chez Google, rend l'identifiant YouTube (ou null).</summary>
    private async Task<(string? VideoId, string? Refus)> EnvoyerAsync(string credential, string replayId, string fichier,
        long debut, long fin, double fps, CancellationToken ct)
    {
        var taille = new FileInfo(fichier).Length;
        // La portion filmee part avec la demande (08/11) : le site refuse un film d'epreuve plus court que son run.
        var (adresse, raison) = await OuvrirSessionAsync(credential, new JsonObject
        {
            ["replay_id"] = replayId,
            ["size"] = taille,
            ["type"] = "video/x-matroska",
            ["run_start_frame"] = debut,
            ["run_end_frame"] = fin,
            ["fps"] = fps,
        }, ct).ConfigureAwait(false);
        if (adresse is null) return (null, raison);
        return (await EnvoyerChezGoogleAsync(adresse, replayId, fichier, taille, ct).ConfigureAwait(false), null);
    }

    /// <summary>Le fichier, directement chez Google, a l'adresse de session. Rend l'identifiant YouTube (ou null).</summary>
    private async Task<string?> EnvoyerChezGoogleAsync(string adresse, string replayId, string fichier, long taille,
        CancellationToken ct)
    {
        using var http = _httpFactory.CreateClient();
        http.Timeout = TimeSpan.FromMinutes(30);
        await using var flux = File.OpenRead(fichier);
        using var contenu = new StreamContent(flux);
        contenu.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        contenu.Headers.ContentLength = taille;
        using var reponse = await http.PutAsync(adresse, contenu, ct).ConfigureAwait(false);
        var corps = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!reponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("Video : envoi de {ReplayId} refuse par Google ({Statut}).", replayId, (int)reponse.StatusCode);
            return null;
        }
        return (string?)(JsonNode.Parse(corps) as JsonObject)?["id"];
    }

    /// <summary>La reponse du site a une demande de direct : l'adresse d'entree porte la cle de diffusion.</summary>
    /// <summary>
    /// La reponse du site. <c>Raison</c> « en_attente » : un autre direct de record est en cours (un seul a la fois,
    /// decision du 15 octobre 2026), la borne est a la place <c>Position</c> de la file et redemande au bout de
    /// <c>RedemanderApres</c> secondes.
    /// </summary>
    /// <param name="Clips">Les clips du direct et leur empreinte attendue (« record », « champion »), donnes par le site.</param>
    public sealed record DirectOuvert(bool Ok, string? LiveId, string? Ingest, string? Raison, int? Position = null, int? RedemanderApres = null,
        JsonObject? Clips = null);

    /// <summary>
    /// Demande au site le direct d'un record (CDC video V2, §5.8) : depuis le 15 octobre 2026, la partie approche du
    /// premier rang (90 %, <c>approach</c>) ; le site previent « sur le point d'etablir un nouveau record ». Le site prend
    /// la machine du classement sur la ligne du premier rang. L'adresse rendue ne se journalise pas.
    /// </summary>
    public async Task<DirectOuvert> OuvrirLeDirectAsync(string romGroup, string regle, long score, bool essai, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return new(false, null, null, "borne non appairee");
        try
        {
            using var client = Client(credential, TimeSpan.FromSeconds(60));
            var demande = new JsonObject
            {
                ["system_id"] = "", ["rom_group"] = romGroup, ["ruleset"] = regle, ["score"] = score, ["test"] = essai,
                ["approach"] = true,
            };
            using var contenu = new StringContent(demande.ToJsonString(), Encoding.UTF8, "application/json");
            using var reponse = await client.PostAsync("/api/v1/agent/live/record-start", contenu, ct).ConfigureAwait(false);
            var corps = JsonNode.Parse(await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)) as JsonObject;
            if (reponse.IsSuccessStatusCode && (bool?)corps?["ok"] == true)
                return new(true, (string?)corps!["live_id"], (string?)corps["ingest"], null, Clips: corps["clips"] as JsonObject);
            return new(false, null, null, (string?)corps?["reason"] ?? "http_" + (int)reponse.StatusCode,
                (int?)corps?["position"], (int?)corps?["retry_after"]);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Direct : site injoignable ({Message}).", ex.Message);
            return new(false, null, null, "site injoignable");
        }
    }

    /// <summary>
    /// LE RECORD TOMBE, EN DIRECT (decision du 15 octobre 2026) : le score passe devant le premier rang. Le site note
    /// le moment, retitre le direct et previent tout le monde une seconde fois (« vient d'etablir un nouveau record »).
    /// Vrai si le site l'a pris.
    /// </summary>
    public async Task<bool> SignalerLeRecordAsync(string liveId, long score, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return false;
        try
        {
            return await PosterAsync(credential, "live/record-passed", new JsonObject { ["live_id"] = liveId, ["score"] = score }, ct)
                .ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Direct : record du direct {Direct} non signale ({Message}).", liveId, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// LE DIRECT PARTAGE (CDC video V2.1, §5.2, 16 octobre 2026) : la borne qui joue se porte candidate et redemande ; la
    /// reponse dit d'attendre, d'envoyer (adresse d'entree remise une seule fois, jamais journalisee), de finir son passage
    /// ou de s'arreter. null : site injoignable ou refus.
    /// </summary>
    public async Task<JsonObject?> SonderLePartageAsync(JsonObject demande, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return null;
        try
        {
            return await PosterAsync(credential, "live/shared-poll", demande, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Direct partage : site injoignable ({Message}).", ex.Message);
            return null;
        }
    }

    /// <summary>Le direct est fini (film arrete, partie finie) : le site le clot.</summary>
    public async Task CloreLeDirectAsync(string liveId, CancellationToken ct)
    {
        var credential = _devices.GetCredential();
        if (string.IsNullOrEmpty(credential)) return;
        try
        {
            await PosterAsync(credential, "live/record-end", new JsonObject { ["live_id"] = liveId }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation("Direct : fin du direct {Direct} non transmise ({Message}).", liveId, ex.Message);
        }
    }

    private async Task<JsonObject?> PosterAsync(string credential, string route, JsonObject corps, CancellationToken ct)
    {
        using var client = Client(credential, TimeSpan.FromSeconds(60));
        using var contenu = new StringContent(corps.ToJsonString(), Encoding.UTF8, "application/json");
        using var reponse = await client.PostAsync("/api/v1/agent/" + route, contenu, ct).ConfigureAwait(false);
        var texte = await reponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!reponse.IsSuccessStatusCode)
        {
            _logger.LogWarning("Video : {Route} refuse ({Statut}) : {Corps}", route, (int)reponse.StatusCode,
                texte.Length > 200 ? texte[..200] : texte);
            return null;
        }
        return JsonNode.Parse(texte) as JsonObject;
    }

    private HttpClient Client(string credential, TimeSpan delai)
    {
        var client = _httpFactory.CreateClient();
        client.Timeout = delai;
        client.BaseAddress = new Uri(NelfePlayAgentService.BaseUrl.TrimEnd('/') + "/");
        client.DefaultRequestHeaders.Add("X-NelfePlay-Device", credential);
        return client;
    }

    private static long? Nombre(JsonElement e, string nom)
        => e.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}

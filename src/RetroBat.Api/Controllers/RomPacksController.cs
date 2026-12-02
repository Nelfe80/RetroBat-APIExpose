using System.Text;
using Microsoft.AspNetCore.Mvc;
using RetroBat.Api.Media;

namespace RetroBat.Api.Controllers;

[ApiController]
[Tags("Roms Manager")]
[Route("api/v1/rom-packs")]
public sealed class RomPacksController : ControllerBase
{
    private readonly RomPackInstallerService _romPackInstaller;
    private readonly RetroBat.Api.Replay.Video.EchelleDesFilms? _echelle;
    private readonly RetroBat.Api.Infrastructure.CertifiedSettingsService? _certifies;
    private readonly RetroBat.Api.Infrastructure.NotificationsDesLancementsEs? _notifications;
    private readonly RetroBat.Api.Infrastructure.ControleBiosFbneo? _biosFbneo;
    private readonly RetroBat.Api.Netplay.HebergementAutomatiqueService? _hebergement;

    public RomPacksController(RomPackInstallerService romPackInstaller,
        RetroBat.Api.Replay.Video.EchelleDesFilms? echelle = null,
        RetroBat.Api.Infrastructure.CertifiedSettingsService? certifies = null,
        RetroBat.Api.Infrastructure.NotificationsDesLancementsEs? notifications = null,
        RetroBat.Api.Infrastructure.ControleBiosFbneo? biosFbneo = null,
        RetroBat.Api.Netplay.HebergementAutomatiqueService? hebergement = null)
    {
        _hebergement = hebergement;
        _biosFbneo = biosFbneo;
        _romPackInstaller = romPackInstaller;
        _echelle = echelle;
        _certifies = certifies;
        _notifications = notifications;
    }

    /// <summary>
    /// Ensures the ROM about to launch is extracted from its pack (on-the-fly
    /// installer). Body is the raw launcher arguments as text/plain.
    /// </summary>
    [HttpPost("on-the-fly/ensure-launch-rom")]
    [Consumes("text/plain")]
    public async Task<ActionResult<OnTheFlyRomInstallResult>> EnsureLaunchRom(CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawArguments = await reader.ReadToEndAsync(cancellationToken);
        // LOT 2b (02/12) : une partie World Scoring ou un defi part en HOTE netplay (spectateurs seuls) : les cles d'hebergement se
        // posent ici, avant le lanceur qui les lit, et se rendent quand l'emulateur parait. EN PREMIER : le canal du Deck de la meme
        // ROM doit etre pose avant les reglages certifies. Plafonne a 3 s, jamais d'echec : sinon la partie part comme avant.
        if (_hebergement is not null)
        {
            await _hebergement.AvantLeLancementEsAsync(rawArguments, cancellationToken);
        }
        // Le script game-start d'ES passe avant le lanceur : le facteur du film du jeu se pose ici.
        _echelle?.PoserPourLeLancement(rawArguments);
        // Et les reglages certifies du jeu (rembobinage, run-ahead, sauvegarde auto), que le lanceur lit juste apres.
        _certifies?.NeutraliserAvantLeLancement(rawArguments);
        // Et la NVRAM d'usine du jeu ouvert au scoring : une partie quittee sans passeport ne laisse plus rien au lancement suivant.
        if (_certifies is not null
            && RetroBat.Api.Replay.Video.EchelleDesFilms.LancementDuScript(rawArguments) is { Systeme: { Length: > 0 } sys, Chemin: { Length: > 0 } rom })
        {
            await _certifies.EffacerLaNvramAvantLeLancementAsync(sys, rom);
        }
        // Les notifications de RetroArch d'une partie NelfePlay lancee par ES : la cle par jeu, rendue des que l'emulateur parait (11/11)
        _notifications?.PoserAvantLeLancement(rawArguments);
        // Le BIOS que FBNeo exige et qui manque (Rainbow Islands : cchip.zip) : le joueur est prevenu, le lancement n'est pas retenu.
        if (_biosFbneo is not null)
            _biosFbneo.Verifier(RetroBat.Api.Replay.Video.EchelleDesFilms.LancementDuScript(rawArguments).Chemin);
        var result = await _romPackInstaller.EnsureLaunchRomAsync(rawArguments, cancellationToken);
        return Ok(result);
    }

    /// <summary>Rescans the package-installer folder and rebuilds the ROM pack index.</summary>
    [HttpPost("rescan")]
    public async Task<ActionResult<RomPackInstallerIndex>> Rescan(CancellationToken cancellationToken)
    {
        var result = await _romPackInstaller.RescanAsync(cancellationToken);
        return Ok(result);
    }
}

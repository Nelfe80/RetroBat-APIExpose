using RetroBat.Api.Replay.Storage;
using RetroBat.Api.Replay.Video;
using RetroBat.Domain.Models;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// LA PURGE DES RESTES (nettoyage disque 1.9.239) : au demarrage (apres un delai) puis une fois par jour, hors partie, efface les films
/// orphelins de <c>records\output</c>, les dossiers de rendu abandonnes de <c>replay\temp\video</c> et les sauvegardes de mise a jour au-dela
/// des deux plus recentes. Les regles de securite sont dans <see cref="PurgeDuDisque"/> (age minimal, aucune reference vivante, arbre de RetroBat).
/// Une ligne de journal par passe qui a efface quelque chose. Ne leve jamais.
/// </summary>
public sealed class PurgeDuDisqueService : BackgroundService
{
    private static readonly TimeSpan Delai = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SiUnJeuTourne = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Periode = TimeSpan.FromHours(24);

    private readonly ReplayCaptureService _capture;
    private readonly IReplayObjectStore _objets;
    private readonly ApiContext _contexte;
    private readonly ILogger<PurgeDuDisqueService> _journal;

    public PurgeDuDisqueService(ReplayCaptureService capture, IReplayObjectStore objets, ApiContext contexte, ILogger<PurgeDuDisqueService> journal)
    {
        _capture = capture;
        _objets = objets;
        _contexte = contexte;
        _journal = journal;
    }

    protected override async Task ExecuteAsync(CancellationToken arret)
    {
        try
        {
            await Task.Delay(Delai, arret).ConfigureAwait(false);
            while (!arret.IsCancellationRequested)
            {
                if (UnJeuTourne())
                {
                    await Task.Delay(SiUnJeuTourne, arret).ConfigureAwait(false);
                    continue;
                }

                Purger();
                await Task.Delay(Periode, arret).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* arret de l'API */ }
    }

    private bool UnJeuTourne()
    {
        try
        {
            if (_contexte.Ui.Running is not null) return true;
            var retroarch = RetroArchProcessus.Tous();
            var tourne = retroarch.Length > 0;
            foreach (var p in retroarch) p.Dispose();
            return tourne;
        }
        catch (Exception) { return true; }
    }

    /// <summary>Une passe (publique pour les essais a la main) : rend le bilan total.</summary>
    internal BilanDePurge Purger()
    {
        var racine = RetroBatPaths.RetroBatRoot;
        var maintenant = DateTime.UtcNow;
        BilanDePurge films = default, rendus = default, sauvegardes = default;
        try
        {
            var enCours = _capture.FilmEnCours()?.Fichier;
            foreach (var dossier in ReplayCaptureService.DossiersDesFilmsDeRetroArch())
                films += PurgeDuDisque.FilmsOrphelins(dossier, _capture.DossierDesCaptures, racine, maintenant, PurgeDuDisque.AgeMinimal,
                    f => enCours is not null && string.Equals(Path.GetFullPath(f), Path.GetFullPath(enCours), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) { _journal.LogDebug(ex, "Purge : films orphelins non balayes."); }
        try
        {
            rendus = PurgeDuDisque.RendusAbandonnes(Path.Combine(_objets.TempRoot, "video"), racine, maintenant, PurgeDuDisque.AgeMinimal, _ => false);
        }
        catch (Exception ex) { _journal.LogDebug(ex, "Purge : rendus abandonnes non balayes."); }
        try
        {
            sauvegardes = PurgeDuDisque.SauvegardesDeMiseAJour(Path.Combine(RetroBatPaths.PluginRoot, ".archive"), racine);
        }
        catch (Exception ex) { _journal.LogDebug(ex, "Purge : sauvegardes de mise a jour non balayees."); }

        var total = films + rendus + sauvegardes;
        if (total.Fichiers > 0)
            _journal.LogInformation("Nettoyage disque : {Films} film(s) orphelin(s) ({FilmsMo:F1} Mo), {Rendus} dossier(s) de rendu ({RendusMo:F1} Mo), {Sauvegardes} sauvegarde(s) de mise a jour ({SauvegardesMo:F1} Mo) effaces.",
                films.Fichiers, films.Octets / 1e6, rendus.Fichiers, rendus.Octets / 1e6, sauvegardes.Fichiers, sauvegardes.Octets / 1e6);
        return total;
    }
}

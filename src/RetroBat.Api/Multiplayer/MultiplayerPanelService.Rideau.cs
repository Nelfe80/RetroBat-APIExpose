using Microsoft.Extensions.Logging;
using RetroBat.Api.Adventure.Havre;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// LE RIDEAU DU DEPART D'EXPEDITION (10/12, retour du user : « l'API ferme RetroArch puis relance une session d'aventure ; entre les deux on voit ES »). Il REUTILISE le
/// voile noir plein ecran de l'overlay (<see cref="LeaderboardOverlayService.MontrerLeRideau"/>, celui de la fin de partie) avec un texte (« Le groupe descend... ») ;
/// la regle « tenir ou retirer » est <see cref="RideauPur"/>. Il couvre le havre qui se ferme, le decompte et la relance, jusqu'au RetroArch de l'aventure.
/// </summary>
public sealed partial class MultiplayerPanelService
{
    private readonly object _verrouDuRideau = new();
    private bool _rideauTenu;
    private bool _rideauAbandonne;

    /// <summary>Le jeu et l'univers de la derniere entree au havre faite par ce panneau : de quoi y REVENIR a la fin d'une expedition.</summary>
    private (MultiplayerInstalledGame Jeu, string Univers)? _derniereEntreeDuHavre;

    private DateTime _quitteLExpeditionA;

    /// <summary>Un rideau est-il tenu (tests, journal) ?</summary>
    internal bool RideauTenu
    {
        get { lock (_verrouDuRideau) return _rideauTenu; }
    }

    /// <summary>Pose le rideau si aucun n'est tenu, puis le surveille. <paramref name="retour"/> : « Retour au havre » (fin d'expedition) au lieu de « Le groupe descend ».</summary>
    internal void TenirLeRideau(string raison, bool retour = false)
    {
        DateTime depuis;
        lock (_verrouDuRideau)
        {
            if (_rideauTenu)
            {
                return;
            }

            _rideauTenu = true;
            _rideauAbandonne = false;
            depuis = DateTime.Now;
        }

        var langue = Langue();
        var texte = RideauPur.Texte(cle => _textes.Text(cle, langue), retour);
        var pose = _overlay.MontrerLeRideau(EsMenuStyle.Lire(_journal), texte);
        _journal.LogInformation("HAVRE : rideau « {Texte} » {Etat} ({Raison})", texte, pose ? "pose" : "impossible (fenetre absente)", raison);
        if (!pose)
        {
            lock (_verrouDuRideau) _rideauTenu = false;
            return;
        }

        _ = Task.Run(() => SurveillerLeRideauAsync(depuis));
    }

    /// <summary>Le depart n'a pas eu lieu : le rideau se retire tout de suite.</summary>
    internal void AbandonnerLeRideau()
    {
        lock (_verrouDuRideau)
        {
            if (_rideauTenu)
            {
                _rideauAbandonne = true;
            }
        }
    }

    private async Task SurveillerLeRideauAsync(DateTime depuis)
    {
        DateTime? apparu = null;
        var motif = MotifDuRideau.Aucun;
        while (motif == MotifDuRideau.Aucun)
        {
            await Task.Delay(250).ConfigureAwait(false);
            bool abandon;
            lock (_verrouDuRideau) abandon = _rideauAbandonne;
            if (apparu is null && EmulatorForeground.EmulateurDeJeuTourne(depuis))
            {
                apparu = DateTime.Now;
            }

            motif = RideauPur.Decider(DateTime.Now - depuis, apparu is { } a ? DateTime.Now - a : null, abandon);
        }

        lock (_verrouDuRideau) _rideauTenu = false;
        bool presentation;
        lock (_verrou) presentation = _mode == Mode.Presentation;
        // Une page de lancement a pris la place du rideau : elle se retire a sa facon ; sinon le voile s'en va sans rendre la main a ES (le jeu l'a).
        if (!presentation && _overlay.RideauAffiche)
        {
            _overlay.FermerPourLeJeu();
        }

        _journal.LogInformation("HAVRE : rideau retire apres {Ms} ms ({Motif})", (long) (DateTime.Now - depuis).TotalMilliseconds, motif switch
        {
            MotifDuRideau.RetroArchApparu => "RetroArch de l'aventure apparu",
            MotifDuRideau.DelaiDepasse => "delai maximal atteint, aucun RetroArch n'est venu",
            _ => "depart abandonne",
        });
    }

    // ── la fin d'une expedition partie du havre : rideau, recapitulatif, retour au havre ───────────────

    /// <summary>
    /// L'expedition vient de se terminer (RetroArch ferme) : le rideau « retour au havre » se pose AVANT le depot du heros (quelques secondes pendant lesquelles ES
    /// paraitrait). Si rien n'a pu ramener au havre (site coupe, depot trop long), il se retire seul au bout de 60 s.
    /// </summary>
    private void SurLaSortieDeLExpedition(MultiplayerRoom room)
    {
        (MultiplayerInstalledGame Jeu, string Univers)? entree;
        lock (_verrou) entree = _derniereEntreeDuHavre;
        if (entree is not { } e || e.Jeu.Game.Id != room.Game)
        {
            return;
        }

        _quitteLExpeditionA = DateTime.UtcNow;
        TenirLeRideau("fin de l'expedition", retour: true);
        var depuis = _quitteLExpeditionA;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            if (_quitteLExpeditionA == depuis && RideauTenu)
            {
                _journal.LogInformation("HAVRE : aucun retour au havre en 60 s apres l'expedition, le rideau se retire");
                AbandonnerLeRideau();
            }
        });
    }

    /// <summary>Le heros est depose : le recapitulatif s'ecrit dans le dossier d'echange du havre, puis le havre se relance (couvert par le meme rideau).</summary>
    private void SurLeDepotDeLExpedition(MultiplayerRoom room, ExpeditionFinie fin)
    {
        _quitteLExpeditionA = DateTime.MinValue;   // le delai de 60 s ne vaut plus : le retour est en cours
        _ = Task.Run(() => RevenirAuHavreAsync(room, fin));
    }

    private async Task RevenirAuHavreAsync(MultiplayerRoom room, ExpeditionFinie fin)
    {
        try
        {
            (MultiplayerInstalledGame Jeu, string Univers)? entree;
            lock (_verrou) entree = _derniereEntreeDuHavre;
            var havre = Havre;
            if (havre is null || entree is not { } e || e.Jeu.Game.Id != room.Game || e.Univers != fin.Univers || _services?.GetService(typeof(IHavreSite)) is not IHavreSite site)
            {
                AbandonnerLeRideau();
                return;
            }

            // Le recapitulatif, avant la relance : le coeur le lit a l'arrivee.
            EcrireLeRecap(havre, fin);
            // RetroArch de l'aventure doit etre ferme (la salle est finie) ; on lui laisse quelques secondes.
            for (var i = 0; i < 30 && EmulatorForeground.EmulateurDeJeuTourne(); i++)
            {
                await Task.Delay(500).ConfigureAwait(false);
            }

            var liste = await site.ListerAsync(fin.Univers, CancellationToken.None).ConfigureAwait(false);
            var hero = liste.Ok ? liste.Valeur?.FirstOrDefault(h => h.Id == fin.HeroId) ?? (fin.Classe is { } c ? HavrePur.HerosDeLaClasse(c, liste.Valeur ?? []) : null) : null;
            if (hero is null)
            {
                _journal.LogInformation("HAVRE : retour au havre impossible, heros de l'expedition introuvable ({Raison})", liste.Ok ? "absent de la liste" : liste.Raison);
                AbandonnerLeRideau();
                return;
            }

            var refus = await havre.EntrerAsync(e.Jeu, fin.Univers, hero, null, CancellationToken.None).ConfigureAwait(false);
            _journal.LogInformation("HAVRE : retour au havre de {Heros} apres l'expedition ({Statut})", hero.Nom, refus ?? "ok");
            if (refus is not null)
            {
                AbandonnerLeRideau();
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            _journal.LogWarning(ex, "HAVRE : retour au havre interrompu");
            AbandonnerLeRideau();
        }
    }

    private void EcrireLeRecap(HavreService havre, ExpeditionFinie fin)
    {
        try
        {
            string? progression = null;
            var chemin = Path.Combine(fin.DossierDuCoeur, "progress.json");
            if (File.Exists(chemin))
            {
                progression = File.ReadAllText(chemin);
            }

            var avant = havre.DerniereSortie is { } sortie && sortie.HeroId == fin.HeroId ? sortie : null;
            string? heroJson = null;
            var cheminHero = Path.Combine(fin.DossierDuCoeur, "hero.json");
            if (File.Exists(cheminHero))
            {
                heroJson = File.ReadAllText(cheminHero);
            }

            var recap = RecapDExpeditionPur.Composer(fin, avant, progression, DateTime.UtcNow, heroJson);
            var echange = HavreChemins.Pour(RetroBat.Domain.Paths.RetroBatPaths.PluginRoot, fin.Univers).Echange;
            Directory.CreateDirectory(echange);
            HavrePur.EcrireAtomique(Path.Combine(echange, RecapDExpeditionPur.NomDuFichier), recap);
            _journal.LogInformation("HAVRE : recapitulatif de l'expedition ecrit ({Duree} s, depot {Depot})", (int) (fin.FinUtc - fin.DebutUtc).TotalSeconds, fin.Suite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogWarning(ex, "HAVRE : recapitulatif de l'expedition non ecrit");
        }
    }
}

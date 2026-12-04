using RetroBat.Api.Replay.Video;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Un film de record de score dure au moins 60 s quand la partie le permet (04/12/2026).</summary>
public class FilmsDe60sTests
{
    [Fact]
    public void Les_seuils_sont_60_s_pour_un_score_et_20_s_pour_une_rencontre()
    {
        Assert.Equal(60, ReplayVideoPublisher.DureeMinimaleS);
        Assert.Equal(20, ReplayVideoPublisher.DureeMinimaleRencontreS);
        Assert.True(ReplayVideoPublisher.TropCourt(0, 59 * 60, 60));
        Assert.False(ReplayVideoPublisher.TropCourt(0, 60 * 60, 60));
    }

    [Fact]
    public void Une_sequence_courte_recule_puis_la_fin_avance()
    {
        // 40 s de run, 100 s de film avant : le debut recule jusqu'a 60 s.
        Assert.Equal((40.0, 100.0), ReplayVideoPublisher.ElargirALaDuree(60, 100, 0, 200, 60));
        // Depart du run a 80 s : le debut ne recule pas, la fin avance.
        Assert.Equal((80.0, 140.0), ReplayVideoPublisher.ElargirALaDuree(80, 100, 80, 200, 60));
        // Recul partiel puis fin : depart a 50 s.
        Assert.Equal((50.0, 110.0), ReplayVideoPublisher.ElargirALaDuree(70, 100, 50, 200, 60));
        // La partie est trop courte : tout ce qu'elle a, reste sous 60 s.
        Assert.Equal((80.0, 120.0), ReplayVideoPublisher.ElargirALaDuree(80, 100, 80, 120, 60));
        // Deja assez long : inchange.
        Assert.Equal((10.0, 100.0), ReplayVideoPublisher.ElargirALaDuree(10, 100, 0, 200, 60));
    }

    [Fact]
    public void Le_film_capture_ne_passe_jamais_avant_le_depart_du_run()
    {
        // Film depuis la frame 0, run parti a 30 s (1800 frames a 60 fps), sequence 10..70 (avant le depart) : debut ramene a 30, fin a 90.
        var (d, f) = ReplayCaptureService.ElargirLaSequence(10, 70, 0, 1800, 60, 200);
        Assert.Equal((30.0, 90.0), (d, f));
        // Sans depart connu, rien ne borne le debut.
        Assert.Equal((10.0, 70.0), ReplayCaptureService.ElargirLaSequence(10, 70, 0, null, 60, 200));
        // Film trop court : ce qu'il y a.
        Assert.Equal((30.0, 70.0), ReplayCaptureService.ElargirLaSequence(10, 70, 0, 1800, 60, 70));
    }

    [Fact]
    public void Le_rendu_depuis_le_replay_prolonge_la_fin_d_un_run_court()
    {
        // Run de 20 s (frames 600..1800 a 60 fps), replay de 3000 frames : fin a 600 + 3600 limitee a 3000.
        var (debut, fin) = ReplayVideoPublisher.SequenceDuReplay(600, 1800, 3000, 60);
        Assert.Equal(600, debut);
        Assert.Equal(3000, fin);
        // Replay assez long : 60 s depuis le depart.
        (debut, fin) = ReplayVideoPublisher.SequenceDuReplay(600, 1800, 9000, 60);
        Assert.Equal((600, 4200), (debut, fin));
        // Run de 100 s : inchange (fin + 2 s).
        (debut, fin) = ReplayVideoPublisher.SequenceDuReplay(0, 6000, 9000, 60);
        Assert.Equal((0, 6120), (debut, fin));
        // Epreuve : jamais elargie.
        Assert.Equal((600L, 1920L), ReplayVideoPublisher.SequenceDEpreuveDuReplay(600, 1800, 9000, 60));
    }
}

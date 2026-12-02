using RetroBat.Domain.Models;
using RetroBat.Providers.EmulationStation;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// Speedbull, 01/12 : Chase H.Q. lance depuis la collection 3 s apres la selection de Tetris (gb) etait vu sous gb ;
/// « sans groupe de score, rien a forcer », le site refusait le record (settings.game_changed). Le systeme du lancement
/// passe avant la derniere selection d'ES.
/// </summary>
public class SystemeDuLancementTests
{
    private const string Racine = @"F:\RetroBat\roms";

    [Fact]
    public void LeCheminDuLancementPasseAvantLaDerniereSelection()
    {
        Assert.Equal("fbneo", SystemeDuLancement.Resoudre("gb", null, @"F:\RetroBat\roms\fbneo\chasehq.zip", Racine));
    }

    [Fact]
    public void LArgumentSystemDuLanceurPasseAvantTout()
    {
        var lancement = new LaunchDetails { System = "fbneo" };
        Assert.Equal("fbneo", SystemeDuLancement.Resoudre("gb", lancement, @"F:\RetroBat\roms\mame\chasehq.zip", Racine));
    }

    [Fact]
    public void LeCheminAvecDesSlashEtUneAutreCasseEstLu()
    {
        Assert.Equal("fbneo", SystemeDuLancement.Resoudre("gb", null, "f:/retrobat/ROMS/fbneo/sous/chasehq.zip", Racine));
    }

    [Fact]
    public void SansIndiceDuLancementLaSelectionSert()
    {
        // ROM hors du dossier des ROMs, aucun -system : on garde ce que le menu montrait.
        Assert.Equal("gb", SystemeDuLancement.Resoudre("gb", null, @"D:\ailleurs\jeu.zip", Racine));
        Assert.Equal("gb", SystemeDuLancement.Resoudre("gb", new LaunchDetails(), @"F:\RetroBat\roms\jeu.zip", Racine));
    }

    [Fact]
    public void SansRienLeSystemeEstInconnu()
    {
        Assert.Equal("unknown", SystemeDuLancement.Resoudre(null, null, @"D:\ailleurs\jeu.zip", Racine));
        Assert.Equal("unknown", SystemeDuLancement.Resoudre("  ", null, "", Racine));
    }

    [Fact]
    public void UneSelectionDeMemeSystemeNeChangeRien()
    {
        Assert.Equal("snes", SystemeDuLancement.Resoudre("snes", null, @"F:\RetroBat\roms\snes\Mega Man X.zip", Racine));
    }
}

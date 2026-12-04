using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

public class PremierPlanTests
{
    [Theory]
    [InlineData(true, false, 0, false, true, "deja devant")]
    [InlineData(false, false, 1, false, true, "SetForegroundWindow direct")]
    [InlineData(false, true, 1, false, true, "fenetre reduite restauree")]
    [InlineData(false, false, 2, false, true, "SetForegroundWindow apres 2 essais")]
    [InlineData(false, true, 3, false, true, "SetForegroundWindow apres 3 essais, fenetre restauree")]
    [InlineData(false, false, 1, true, true, "bascule topmost de dernier recours")]
    [InlineData(false, false, 3, false, false, "echec")]
    [InlineData(false, false, 1, true, false, "echec (apres bascule topmost)")]
    public void Le_chemin_du_premier_plan_se_nomme_pour_le_journal(bool devant, bool restauree, int essais, bool topmost, bool ok, string attendu)
        => Assert.Equal(attendu, EmulatorForeground.NomDuChemin(devant, restauree, essais, topmost, ok));
}

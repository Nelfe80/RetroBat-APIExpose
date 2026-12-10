namespace RetroBat.Api.Adventure.Havre;

/// <summary>Pourquoi le rideau se retire.</summary>
public enum MotifDuRideau
{
    /// <summary>Il se tient encore.</summary>
    Aucun,

    /// <summary>Le RetroArch de l'aventure est la depuis assez longtemps pour que sa fenetre soit a l'ecran.</summary>
    RetroArchApparu,

    /// <summary>Le delai maximal est atteint (le journal le dit) : ES ne doit pas rester cache par un rideau qu'aucun jeu ne releve.</summary>
    DelaiDepasse,

    /// <summary>Le depart n'a pas eu lieu (refus du site, salle partie) : rien ne va arriver.</summary>
    DepartAbandonne,
}

/// <summary>
/// LE RIDEAU DU DEPART D'EXPEDITION, REGLE PURE (10/12) : « tenir » ou « retirer ». Le panneau MULTIPLAYER montre le voile noir (<c>LeaderboardOverlayService.MontrerLeRideau</c>)
/// de la fermeture du havre jusqu'a l'apparition du RetroArch de l'aventure ; cette regle ne lit ni processus ni horloge.
/// </summary>
public static class RideauPur
{
    /// <summary>Un depart de groupe (decompte, invites, partage de la sauvegarde) peut etre long ; passe ce delai le rideau se retire de lui-meme.</summary>
    public static readonly TimeSpan DelaiMax = TimeSpan.FromSeconds(180);

    /// <summary>Un processus RetroArch n'est pas sa fenetre : le rideau reste ce temps de plus (creation de la fenetre, premiere image).</summary>
    public static readonly TimeSpan GraceApresLApparition = TimeSpan.FromMilliseconds(2500);

    /// <summary>La decision : <paramref name="ecoule"/> depuis la pose du rideau, <paramref name="depuisLApparition"/> depuis que le RetroArch de l'aventure tourne (null : pas encore).</summary>
    public static MotifDuRideau Decider(TimeSpan ecoule, TimeSpan? depuisLApparition, bool abandonne)
    {
        if (abandonne)
        {
            return MotifDuRideau.DepartAbandonne;
        }

        if (depuisLApparition is { } apres && apres >= GraceApresLApparition)
        {
            return MotifDuRideau.RetroArchApparu;
        }

        return ecoule >= DelaiMax ? MotifDuRideau.DelaiDepasse : MotifDuRideau.Aucun;
    }

    /// <summary>Le texte du rideau : celui du Data Pack, sinon l'anglais (une cle absente rend la cle elle-meme).</summary>
    public static string Texte(Func<string, string> texte, bool retour)
    {
        var cle = retour ? "haven.curtain.returning" : "haven.curtain.descending";
        var lu = texte(cle);
        return string.IsNullOrWhiteSpace(lu) || lu == cle ? (retour ? "Back to the haven..." : "The group is descending...") : lu;
    }
}

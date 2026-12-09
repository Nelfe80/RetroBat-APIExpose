namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// LES EXPEDITIONS DU HAVRE EN SOLO (decision du user, 09/12 soir) : une aventure partie du havre d'un jeu a heros (Diablo) peut se jouer a UN joueur,
/// l'hote RetroArch seul en netplay. Tout autre jeu d'Adventure et MULTIPLAYER gardent leur minimum de DEUX joueurs. Calculs purs : le jeu est
/// « a havre » quand il porte un univers de heros (<c>heroes.universe</c> du catalogue), et la partie est solo quand la salle part avec une seule place.
/// </summary>
public static class ExpeditionSoloPur
{
    /// <summary>Le nombre de joueurs de la partie : une seule place pour un jeu a havre reste une seule (expedition solo), sinon au moins deux. Pur.</summary>
    public static int Joueurs(int joueursDuLancement, bool jeuAHavre)
        => jeuAHavre && joueursDuLancement == 1 ? 1 : Math.Max(2, joueursDuLancement);

    /// <summary>Cette partie est-elle une expedition solo ? Pur.</summary>
    public static bool EstSolo(int joueursDuLancement, bool jeuAHavre) => Joueurs(joueursDuLancement, jeuAHavre) == 1;

    /// <summary>
    /// Les invites que l'hote attend pour donner le depart : les autres places, au moins un ; AUCUN pour une expedition solo (pas d'attente, donc pas
    /// d'annulation « sans invite »). Pur.
    /// </summary>
    public static int InvitesAttendus(int placesOccupees, bool jeuAHavre) => EstSolo(placesOccupees, jeuAHavre) ? 0 : Math.Max(1, placesOccupees - 1);

    /// <summary>Le moins de presents qui permet de partir depuis la salle : un pour une expedition du havre, deux sinon. Pur.</summary>
    public static int PresentsMinimum(bool expeditionDuHavre) => expeditionDuHavre ? 1 : 2;
}

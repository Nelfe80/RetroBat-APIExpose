using RetroBat.Api.Deck;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// UN DEFI QUI SE TERMINE SANS SESSION (02/12, support Super Metroid : aucun defi n'est jamais arrive au site).
/// Le wrapper n'emet <c>[LISTENER SESSION]</c> (a <c>retro_unload_game</c>) que si le .MEM a une ligne de categorie
/// <c>scoring</c>, ou si le reglement porte des verrous ou des regles. Sans cela, le defi se joue, mais aucune tentative ne
/// part : le joueur ne l'apprend jamais. Pur et teste ; l'alerte est dite UNE fois, a la fin du lancement.
/// </summary>
public static class DefiSansSession
{
    /// <summary>La cle du texte (Data Pack, locales\interface-texts.json) : titre, puis detail.</summary>
    public const string CleTitre = "scoring.msg.challenge_no_session";
    public const string CleDetail = "scoring.msg.challenge_no_session_sub";

    public const string TitreParDefaut = "This challenge attempt could not be sent";
    public const string DetailParDefaut = "no session was received from the game, so nothing will reach the leaderboard";

    /// <summary>Un jeu joue moins longtemps que cela n'est pas une tentative : fermer aussitot n'alerte pas.</summary>
    public static readonly TimeSpan DureeMini = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Faut-il prevenir ? Lancement de defi (<paramref name="estDefi"/>), aucune session recue, joue assez longtemps et pas
    /// deja dit pour ce lancement.
    /// </summary>
    public static bool Doit(bool estDefi, bool sessionRecue, TimeSpan? duree, bool dejaDit)
        => estDefi && !sessionRecue && !dejaDit && duree is { } d && d >= DureeMini;

    /// <summary>La plaque du Deck (anglais, courte).</summary>
    public static DeckNotice Plaque()
        => DeckNotices.Message("scoring.challenge_no_session", DeckSeverity.Alert, "NOT SENT", "CHALLENGE ATTEMPT NOT RECEIVED", "scoring", DeckNotices.Long);
}

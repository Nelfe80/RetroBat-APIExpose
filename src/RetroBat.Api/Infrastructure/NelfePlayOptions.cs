using RetroBat.Api.Scoring.Discovery;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// Ce que cette borne remonte a NelfePlay.
///
/// Les interrupteurs d'ici sont reels : une mesure qu'on ne peut pas eteindre n'est pas une
/// mesure. <see cref="PlayReportingEnabled"/> existait deja, lu directement par Program.cs ;
/// il est repris ici pour que les deux releves se reglent au meme endroit.
/// </summary>
public sealed class NelfePlayOptions
{
    /// <summary>Use the module's own artwork instead of the optional views in the current ES theme.</summary>
    public bool UseNelfePlayArtwork { get; set; }

    /// <summary>
    /// Les surfaces NelfePlay de cette borne. A false, la collection « World Scoring » n'est
    /// plus synchronisee ni affichee. Les consentements de releve ci-dessous restent
    /// independants : afficher une collection n'allume aucune remontee, et l'eteindre ne
    /// rallume rien.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Afficher dans EmulationStation la collection des jeux ouverts au scoring mondial,
    /// limitee a ceux que la borne possede et peut reellement mesurer.
    /// </summary>
    public bool ShowScoringCollection { get; set; } = true;

    /// <summary>
    /// Afficher la collection NELFEPLAY MULTIPLAYER : les jeux du catalogue du Data Pack que la
    /// borne possede. Visible par defaut depuis le 25/10/2026 (decision du user : une borne neuve
    /// n'avait pas la collection tant que le joueur n'allait pas l'allumer dans le menu d'ES).
    /// </summary>
    public bool ShowMultiplayerCollection { get; set; } = true;

    /// <summary>
    /// EXTEND MODE : si vrai, le jeu derive (Dune II patche) est marque <c>hidden</c> dans la gamelist de son systeme. Faux par defaut depuis
    /// le 29/11/2026 : EmulationStation applique <c>hidden</c> PARTOUT, collections personnalisees comprises, donc le cacher de la liste du
    /// systeme le fait aussi disparaitre de la collection MULTIPLAYER. Le jeu est visible dans les deux (decision du user).
    /// </summary>
    public bool HideExtendGamesFromSystem { get; set; } = false;

    /// <summary>
    /// Afficher la collection « NelfePlay Adventure » (26/11/2026) : les aventures a plusieurs qui se reprennent. Visible par
    /// defaut comme MULTIPLAYER, dont elle suit les gamerooms ; hors <see cref="Enabled"/>, elle disparait.
    /// </summary>
    public bool ShowAdventureCollection { get; set; } = true;

    /// <summary>Afficher la collection NELFEPLAY CHALLENGES &amp; SPEEDRUNS : les jeux de la borne qui ont un defi ouvert.</summary>
    public bool ShowChallengesCollection { get; set; } = true;

    /// <summary>
    /// LOT 2b (02/12/2026) : toute partie World Scoring et tout defi se lancent en HOTE netplay avec spectateurs autorises
    /// quand le JOUEUR a allume l'option (cle d'ES <c>global.apiexpose.netplay.host_auto</c>, SPECTATE MY GAMES). ETEINTE D'OFFICE
    /// depuis la 1.9.239 (decision du user, 03/12) : FBNeo coupe ses hiscores des qu'il voit un etat de netplay. Eteinte, les
    /// lancements sont ceux d'avant. Ne touche ni « Diffuser en live » ni le defi LIVE.
    /// </summary>
    public bool HostAuto { get; set; } = false;

    /// <summary>Releve d'audience : ce qui est joue et combien de temps, jamais par qui.</summary>
    public bool PlayReportingEnabled { get; set; } = true;

    /// <summary>
    /// CE QUI A LE DROIT DE PARAITRE PAR-DESSUS UN JEU EN COURS.
    ///
    /// Ce reglage ne concerne QUE l'affichage en jeu : il ne coupe ni les notifications au menu
    /// d'EmulationStation, ni le push, ni la liste du compte sur le site. Une famille sous le
    /// seuil arrive au menu, pas par-dessus la partie.
    ///
    /// Le defaut laisse passer ce qui concerne le score du joueur assis, et rien d'autre. Une
    /// borne d'exposition ou un stream se regle sur `Off`.
    /// </summary>
    public InGameMessageLevel InGameMessageLevel { get; set; } = InGameMessageLevel.Score;

    /// <summary>Decouverte silencieuse du scoring : voir <see cref="ScoringDiscoveryOptions"/>.</summary>
    public ScoringDiscoveryOptions ScoringDiscovery { get; set; } = new();

    /// <summary>Le vocal Discord des parties MULTIPLAYER (NelfePlay-VocalRoom.exe) : voir <see cref="RetroBat.Api.VocalRoom.VocalRoomOptions"/>.</summary>
    public RetroBat.Api.VocalRoom.VocalRoomOptions Voice { get; set; } = new();

    /// <summary>
    /// Forcer la certification : avant un jeu ouvert au scoring, la borne applique les reglages
    /// certifies publies par son profil (difficulte, vies, vitesse, cheats), au lieu de laisser le
    /// joueur decouvrir a la fin de la partie que son score est refuse. Rien qui touche l'affichage
    /// ni les manettes. A false, la borne se contente d'informer.
    /// </summary>
    public bool ForceCertifiedSettings { get; set; } = true;
}

using System.Globalization;

namespace RetroBat.Api.Multiplayer;

/// <summary>Ce a quoi une invitation convie : une aventure (seance Adventure) ou une gameroom MULTIPLAYER. MASS RUN n'a pas d'invitation (04/12, code lu).</summary>
internal enum GenreDInvitation
{
    Aventure,
    Multiplayer,
}

/// <summary>
/// UNE INVITATION PRETE A SE MONTRER (04/12) : en ligne du panneau, en notification d'ES ou au journal. Le <c>Titre</c> est le nom de l'aventure (vide
/// pour une gameroom MULTIPLAYER) ; <c>Presents</c> est null quand le site ne dit pas qui est deja assis (champ <c>room_players</c> a venir).
/// </summary>
internal sealed record LigneDInvitation(string Invitation, string Room, GenreDInvitation Genre, string Jeu, string Contenu, string? Aventure,
    string Titre, string De, int? Presents, int Places, bool Refusee, bool Jouable, string? Raison, DateTime RecueUtc);

/// <summary>Ce que la borne fait d'une notification d'invitation : rien (deja dite, ou refusee), la remettre a ES, ou la retenir jusqu'au retour dans ES.</summary>
public enum SortDeLaNotification
{
    Aucune,
    Remettre,
    Retenir,
}

/// <summary>Les gestes du joueur qui touchent a une invitation, pour <see cref="InvitationsCiblees.GesteRefuse"/>.</summary>
public enum GesteDuJoueur
{
    A,
    AMaintenu,
    B,
    BMaintenu,
    X,
    R,
    Autre,
}

/// <summary>
/// LES INVITATIONS CIBLEES (decisions du user du 04/12 soir) : calculs PURS, sans ecran ni reseau. Une invitation dit son TYPE (aventure ou
/// MULTIPLAYER) et son jeu ; elle part en notification d'ES partout (jamais en partie : retenue) ; on ne l'accepte et ne la refuse que DANS le
/// panneau du jeu (A sur sa ligne, X pour refuser) ; plusieurs invitations = plusieurs lignes, la plus recente en haut ; une invitation refusee
/// reste rejoignable tant que le site la renvoie.
/// </summary>
internal static class InvitationsCiblees
{
    /// <summary>Largeur maximale du nom d'une aventure dans une ligne de la liste (au-dela : des points de suspension).</summary>
    public const int NomAuPlus = 26;

    /// <summary>Largeur maximale du nom de l'aventure dans l'onglet de la salle.</summary>
    public const int OngletAuPlus = 16;

    /// <summary>Largeur maximale du nom d'une aventure dans une notification d'ES.</summary>
    public const int NotificationAuPlus = 32;

    /// <summary>Combien de temps une notification d'invitation retenue reste valable (le site garde l'invitation tant que la salle de l'hote est ouverte).</summary>
    public static readonly TimeSpan VieDeLaNotification = TimeSpan.FromMinutes(30);

    public static GenreDInvitation Genre(MultiplayerInvitation invitation)
        => invitation.Adventure is { Length: > 0 } ? GenreDInvitation.Aventure : GenreDInvitation.Multiplayer;

    /// <summary>Pur : le texte coupe a <paramref name="max"/> caracteres, avec des points de suspension s'il est plus long (jamais plus long que <paramref name="max"/>).</summary>
    public static string Couper(string? texte, int max)
    {
        var propre = (texte ?? string.Empty).Trim();
        if (max <= 0)
        {
            return string.Empty;
        }

        if (propre.Length <= max)
        {
            return propre;
        }

        return max <= 3 ? propre[..max] : propre[..(max - 3)].TrimEnd() + "...";
    }

    /// <summary>
    /// Pur : les invitations en lignes, la plus RECENTE en haut (ordre d'arrivee sur la borne ; a egalite, l'ordre inverse de la liste du site).
    /// <paramref name="recues"/> donne l'heure d'arrivee de chaque invitation ; <paramref name="titreDeLAventure"/> le nom de l'aventure, s'il est connu.
    /// </summary>
    public static IReadOnlyList<LigneDInvitation> Lignes(IReadOnlyList<MultiplayerInvitation> invitations, IReadOnlyDictionary<string, DateTime> recues,
        ISet<string> refusees, Func<GenreDInvitation, string, string, bool>? possede, Func<string, string?>? titreDeLAventure, Func<string, int>? placesDuJeu)
    {
        var lignes = new List<(LigneDInvitation Ligne, int Rang)>();
        for (var i = 0; i < invitations.Count; i++)
        {
            var invitation = invitations[i];
            var jouable = possede is null || invitation.Content.Length == 0 || possede(Genre(invitation), invitation.Game, invitation.Content);
            var titre = invitation.Adventure is { Length: > 0 } aventure
                ? invitation.AdventureTitle is { Length: > 0 } duSite ? duSite : titreDeLAventure?.Invoke(aventure) ?? string.Empty
                : string.Empty;
            lignes.Add((new LigneDInvitation(invitation.Invitation, invitation.Room, Genre(invitation), invitation.Game, invitation.Content, invitation.Adventure,
                titre, invitation.From?.Pseudo is { Length: > 0 } pseudo ? pseudo : invitation.From?.Handle ?? "?",
                invitation.PlayersPresent, invitation.PlayersMax is > 0 ? invitation.PlayersMax.Value : placesDuJeu?.Invoke(invitation.Game) ?? 0,
                invitation.Declined || refusees.Contains(invitation.Invitation), jouable, jouable ? null : RetroBat.Api.Adventure.AdventureRefus.ContenuAbsent,
                recues.TryGetValue(invitation.Invitation, out var quand) ? quand : invitation.CreatedAt?.ToUniversalTime() ?? DateTime.MinValue), i));
        }

        return lignes.OrderByDescending(l => l.Ligne.RecueUtc).ThenByDescending(l => l.Rang).Select(l => l.Ligne).ToList();
    }

    /// <summary>Pur : les lignes du panneau d'un genre pour un jeu (le panneau ADVENTURE ne montre que les aventures, le MULTIPLAYER que les gamerooms).</summary>
    public static IReadOnlyList<LigneDInvitation> PourLePanneau(IEnumerable<LigneDInvitation> lignes, string jeu, GenreDInvitation genre)
        => lignes.Where(l => l.Jeu == jeu && l.Genre == genre).ToList();

    /// <summary>Pur : la plus recente invitation d'un AUTRE genre pour ce jeu : le panneau dit au joueur ou aller (04/12).</summary>
    public static LigneDInvitation? Ailleurs(IEnumerable<LigneDInvitation> lignes, string jeu, GenreDInvitation genreDuPanneau)
        => lignes.FirstOrDefault(l => l.Jeu == jeu && l.Genre != genreDuPanneau);

    /// <summary>Pur : le nom du genre, tel qu'on le dit au joueur (toujours en anglais comme les onglets).</summary>
    public static string NomDuGenre(GenreDInvitation genre) => genre == GenreDInvitation.Aventure ? "ADVENTURE" : "MULTIPLAYER";

    /// <summary>
    /// Pur : le texte de la notification d'ES : « RetroLife t'invite en ADVENTURE : Diablo · nom de l'aventure », ou « ... en MULTIPLAYER : jeu ».
    /// <paramref name="texte"/> rend le texte de la langue (cle, repli anglais du code).
    /// </summary>
    public static string TexteDeNotification(GenreDInvitation genre, string de, string jeu, string? aventure, Func<string, string, string> texte)
    {
        var cle = genre == GenreDInvitation.Aventure ? "invitation.notify.adventure" : "invitation.notify.multiplayer";
        var repli = genre == GenreDInvitation.Aventure ? "{player} invites you to ADVENTURE: {game} · {adventure}" : "{player} invites you to MULTIPLAYER: {game}";
        var modele = texte(cle, repli);
        var nom = Couper(aventure, NotificationAuPlus);
        if (nom.Length == 0)
        {
            // Sans nom d'aventure connu : pas de separateur orphelin.
            modele = modele.Replace(" · {adventure}", string.Empty, StringComparison.Ordinal).Replace("{adventure}", string.Empty, StringComparison.Ordinal).TrimEnd();
        }

        return modele.Replace("{player}", de, StringComparison.Ordinal).Replace("{game}", jeu, StringComparison.Ordinal)
            .Replace("{adventure}", nom, StringComparison.Ordinal);
    }

    /// <summary>
    /// Pur : le message du panneau quand l'invitation est d'un AUTRE genre que celui qu'il montre (« RetroLife t'invite en MULTIPLAYER : Diablo ... »)
    /// suivi de l'endroit ou aller.
    /// </summary>
    public static string TexteDAilleurs(LigneDInvitation ligne, string nomDuJeu, Func<string, string, string> texte)
    {
        var base_ = TexteDeNotification(ligne.Genre, ligne.De, nomDuJeu, ligne.Titre, texte);
        var suite = texte("invitation.elsewhere.hint", "Open the {panel} panel of this game.")
            .Replace("{panel}", NomDuGenre(ligne.Genre), StringComparison.Ordinal);
        return base_ + " - " + suite;
    }

    /// <summary>Pur : l'invitation doit-elle partir en notification ? Rien si elle a deja ete dite ou si le joueur l'a refusee ; retenue pendant une partie (jamais d'ES par-dessus un jeu), remise sinon.</summary>
    public static SortDeLaNotification Notifier(bool enJeu, bool dejaNotifiee, bool refusee)
        => dejaNotifiee || refusee ? SortDeLaNotification.Aucune : enJeu ? SortDeLaNotification.Retenir : SortDeLaNotification.Remettre;

    /// <summary>
    /// Pur : un geste refuse-t-il une invitation ? SEULEMENT X, sur la ligne d'une invitation, avec le panneau du jeu a l'ecran ET la main au panneau
    /// (pas ES a la main). Jamais B (un B pendant qu'ES a la main refusait les invitations : 04/12, deux fois), jamais un geste hors du panneau.
    /// </summary>
    public static bool GesteRefuse(bool panneauAffiche, bool avecLaMain, bool ligneDInvitationChoisie, GesteDuJoueur geste)
        => panneauAffiche && avecLaMain && ligneDInvitationChoisie && geste == GesteDuJoueur.X;

    /// <summary>Pur : les colonnes d'une ligne d'invitation de la liste : nom (coupe), « de pseudo » (+ refusee), joueurs assis sur places.</summary>
    public static (string Nom, string Colonne1, string Colonne2) Colonnes(LigneDInvitation ligne, string nomDuJeu, Func<string, string, string> texte)
    {
        var nom = Couper(ligne.Titre.Length > 0 ? ligne.Titre : nomDuJeu, NomAuPlus);
        var de = texte("adventure.invitation.from", "from {player}").Replace("{player}", ligne.De, StringComparison.Ordinal);
        if (ligne.Refusee)
        {
            de += " · " + texte("adventure.invitation.declined", "DECLINED");
        }

        var places = ligne.Places > 0
            ? (ligne.Presents is { } presents ? presents.ToString(CultureInfo.InvariantCulture) : "?") + "/" + ligne.Places.ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        return (nom, de, places);
    }

    /// <summary>Pur : le titre de l'onglet de la salle d'une aventure : son nom coupe, ou le titre habituel tant qu'il est inconnu.</summary>
    public static string TitreDeLOngletDeSalle(string? nomDeLAventure, string titreParDefaut)
        => string.IsNullOrWhiteSpace(nomDeLAventure) ? titreParDefaut : Couper(nomDeLAventure, OngletAuPlus);

    /// <summary>Pur : l'onglet de la liste s'appelle MES AVENTURES des qu'il y a une aventure OU une invitation, CREER sinon.</summary>
    public static bool OngletEstMesAventures(int aventures, int invitations) => aventures > 0 || invitations > 0;

    /// <summary>Pur : une ligne de journal par etape d'une invitation (recue, notifiee, affichee, refusee, acceptee) : type, jeu, aventure, invitant, salle.</summary>
    public static string LigneDuJournal(string etape, GenreDInvitation genre, string jeu, string? aventure, string? titre, string de, string room, string? detail = null)
        => "MULTIPLAYER : invitation " + etape + " : type " + (genre == GenreDInvitation.Aventure ? "aventure" : "MULTIPLAYER")
           + ", jeu " + jeu + ", aventure " + (string.IsNullOrEmpty(aventure) ? "-" : aventure + (string.IsNullOrEmpty(titre) ? string.Empty : " (" + titre + ")"))
           + ", de " + de + ", salle " + (string.IsNullOrEmpty(room) ? "-" : room) + (string.IsNullOrEmpty(detail) ? string.Empty : ", " + detail);
}

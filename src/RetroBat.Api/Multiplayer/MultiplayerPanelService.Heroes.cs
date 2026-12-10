using RetroBat.Api.Adventure.Havre;
using RetroBat.Api.Leaderboard;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// L'ONGLET HEROES du panneau Adventure (05/12, CONTRAT.md « Havre de Diablo »), quatrieme onglet d'un jeu dont le catalogue porte
/// <c>"heroes": {"universe": ...}</c>. Hors havre : la liste des heros du joueur (classe, niveau, nom), A entre dans le havre. Dans le havre : la liste des
/// heros presents, A en invite un dans une aventure (invitations 1.9.241 : une salle NEW ADVENTURE s'ouvre chez l'invitant).
/// </summary>
public sealed partial class MultiplayerPanelService
{
    private sealed record HerosLus(string Jeu, IReadOnlyList<HeroDuJoueur>? Liste);

    private HerosLus? _heros;

    private HavreService? _havre;

    private bool _havreAbonne;

    /// <summary>Pur : ce jeu a-t-il un onglet HEROES (jeu d'Adventure dont le catalogue porte un univers de heros) ?</summary>
    internal static bool JeuAHeros(MultiplayerInstalledGame? jeu, bool enAventure) => enAventure && jeu?.Game.Heroes?.Universe is { Length: > 0 };

    private string? UniversDuJeu(MultiplayerInstalledGame? jeu) => jeu?.Game.Heroes?.Universe is { Length: > 0 } u ? u : null;

    /// <summary>Le service du havre (cree par Program.cs), abonne une fois : le panneau se redessine quand les presents changent.</summary>
    private HavreService? Havre
    {
        get
        {
            if (_havre is null && _services?.GetService(typeof(HavreService)) is HavreService trouve)
            {
                _havre = trouve;
            }

            if (_havre is not null && !_havreAbonne)
            {
                _havreAbonne = true;
                _havre.Change += () => Rafraichir();
                _havre.QuandUnPortailEstFranchi += SurLePortail;
                _havre.QuandOnInteragit += SurUneInteraction;
                _havre.InvitantsDuMoment = HandlesDesInvitants;
                _havre.GroupeDuMoment = HandlesDuGroupe;
                _havre.Groupe = ContexteDuGroupe();
                if (_services?.GetService(typeof(RetroBat.Api.Adventure.AdventureSeanceService)) is RetroBat.Api.Adventure.AdventureSeanceService seances)
                {
                    seances.ExpeditionQuittee += SurLaSortieDeLExpedition;
                    seances.ExpeditionDeposee += SurLeDepotDeLExpedition;
                }
            }

            return _havre;
        }
    }

    /// <summary>Pur : la classe d'un heros telle qu'on la lit dans le panneau.</summary>
    internal static string ClasseLisible(string classe, Func<string, string, string> texte)
        => classe.ToLowerInvariant() switch
        {
            "warrior" => texte("heroes.class.warrior", "WARRIOR"),
            "rogue" => texte("heroes.class.rogue", "ROGUE"),
            "sorcerer" => texte("heroes.class.sorcerer", "SORCERER"),
            _ => classe.ToUpperInvariant(),
        };

    /// <summary>
    /// Pur : les lignes de l'onglet HEROES. Dans le havre, les heros PRESENTS (nom, classe, niveau) ; hors havre, les heros du joueur, grises quand une autre
    /// borne les tient (verrou). Null : rien a lister (chargement, hors ligne, aucun heros, personne d'autre : la consigne du centre le dit).
    /// </summary>
    internal static List<LeaderboardOverlayService.LigneDeDefi>? LesLignesDesHeros(IReadOnlyList<HeroDuJoueur>? mesHeros, IReadOnlyList<HeroPresent>? presents,
        bool dansLeHavre, Func<string, string, string> texte)
    {
        var niveau = texte("heroes.level", "LV {n}");
        string Niveau(int n) => niveau.Replace("{n}", n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        if (dansLeHavre)
        {
            return presents is { Count: > 0 }
                ? presents.Select(h => new LeaderboardOverlayService.LigneDeDefi(h.Nom, ClasseLisible(h.Classe, texte), Niveau(h.Niveau))).ToList()
                : null;
        }

        return mesHeros is { Count: > 0 }
            ? mesHeros.Select(h => h.Verrouille
                ? new LeaderboardOverlayService.LigneDeDefi(h.Nom, ClasseLisible(h.Classe, texte), texte("heroes.locked", "IN USE ELSEWHERE"), Grise: true)
                : new LeaderboardOverlayService.LigneDeDefi(h.Nom, ClasseLisible(h.Classe, texte), Niveau(h.Niveau))).ToList()
            : null;
    }

    /// <summary>Pur : le texte du centre quand l'onglet n'a aucune ligne ; vide sinon.</summary>
    internal static string ConsigneDesHeros(IReadOnlyList<HeroDuJoueur>? mesHeros, bool lu, IReadOnlyList<HeroPresent>? presents, bool dansLeHavre, Func<string, string, string> texte)
    {
        if (dansLeHavre)
        {
            return presents is { Count: > 0 } ? string.Empty : texte("haven.alone", "NO OTHER HERO IN THE HAVEN YET");
        }

        if (mesHeros is null)
        {
            return lu ? texte("heroes.offline", "HEROES UNAVAILABLE (OFFLINE)") : texte("adventure.new.loading", "LOADING...");
        }

        return mesHeros.Count == 0 ? texte("heroes.none", "NO HERO YET: YOUR FIRST HERO IS BORN IN YOUR FIRST ADVENTURE") : string.Empty;
    }

    /// <summary>Pur : le texte anglais de repli d'un refus du havre (<c>haven.refused.&lt;raison&gt;</c> au Data Pack).</summary>
    internal static string TexteDuRefusDuHavre(string raison) => raison switch
    {
        "locked" => "This hero is already in use on another machine.",
        "busy" => "You are already in the haven.",
        "offline" => "The haven is unreachable (offline).",
        "launch_failed" => "The haven could not start.",
        "no_handle" => "This hero cannot be invited yet.",
        "bad_hash" => "The hero could not be checked: try again.",
        "disk" => "The haven folder cannot be written.",
        _ => "The haven is not available.",
    };

    /// <summary>Le titre du haut de l'onglet.</summary>
    internal static string InfoDesHeros(bool dansLeHavre, int presents, Func<string, string, string> texte)
        => dansLeHavre
            ? texte("haven.info", "HAVEN OF {n} HEROES: A INVITES TO AN ADVENTURE").Replace("{n}", presents.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            : texte("heroes.info", "YOUR HEROES: A ENTERS THE HAVEN");

    private async Task ChargerLesHerosAsync(MultiplayerInstalledGame jeu)
    {
        if (UniversDuJeu(jeu) is not { } univers || _services?.GetService(typeof(IHavreSite)) is not IHavreSite site)
        {
            _journal?.LogInformation("HEROS : chargement impossible pour {Jeu} (univers ou service du site absent)", jeu.Game.Id);
            return;
        }

        var reponse = await site.ListerAsync(univers, CancellationToken.None).ConfigureAwait(false);
        _journal?.LogInformation("HEROS : liste de {Univers} {Etat}", univers,
            reponse.Ok ? (reponse.Valeur?.Count ?? 0) + " heros recus" : "refusee (" + (reponse.Raison ?? "?") + ")");
        lock (_verrou)
        {
            _heros = new HerosLus(jeu.Game.Id, reponse.Ok ? reponse.Valeur : null);
        }

        Rafraichir();
    }

    /// <summary>A sur une ligne de HEROES : hors havre, entrer dans le havre avec ce heros ; dans le havre, inviter le heros present dans une aventure.</summary>
    private async Task AgirSurUnHeroAsync()
    {
        MultiplayerInstalledGame? jeu;
        HeroDuJoueur? mien = null;
        HeroPresent? present = null;
        var havre = Havre;
        lock (_verrou)
        {
            jeu = _jeu;
            var ligne = _modele.Ligne;
            if (havre is { EnCours: true })
            {
                present = ligne >= 0 && ligne < havre.Presents.Count ? havre.Presents[ligne] : null;
            }
            else if (jeu is not null && _heros is { } lus && lus.Jeu == jeu.Game.Id && lus.Liste is { } liste)
            {
                mien = ligne >= 0 && ligne < liste.Count ? liste[ligne] : null;
            }
        }

        if (jeu is null || havre is null)
        {
            return;
        }

        if (present is not null)
        {
            if (present.Handle is not { Length: > 0 } poignee)
            {
                lock (_verrou) _refus = "haven:no_handle";
                Rafraichir();
                return;
            }

            await InviterLaPoigneeAsync(poignee, present.Pseudo ?? present.Nom).ConfigureAwait(false);
            return;
        }

        if (mien is null || UniversDuJeu(jeu) is not { } univers)
        {
            return;
        }

        if (mien.Verrouille)
        {
            lock (_verrou) _refus = "haven:locked";
            Rafraichir();
            return;
        }

        var refus = await havre.EntrerAsync(jeu, univers, mien, null, CancellationToken.None).ConfigureAwait(false);
        _journal?.LogInformation("HAVRE : entree de {Heros} ({Statut})", mien.Nom, refus ?? "ok");
        if (refus is not null)
        {
            lock (_verrou) _refus = "haven:" + refus;
            Rafraichir();
            return;
        }

        lock (_verrou) _derniereEntreeDuHavre = (jeu, univers);

        // Le jeu est lance : le panneau se ferme (comme apres le depart d'une aventure), ES rend la main au jeu.
        Fermer();
    }

    /// <summary>L'invitation d'un heros present : la meme que celle d'un ami de l'onglet INVITE (sans salle, elle en ouvre une).</summary>
    private async Task InviterLaPoigneeAsync(string poignee, string pseudo)
    {
        var room = RoomDuJeu();
        if (room is null && _jeu is { } pourInviter && EnAventure(pourInviter))
        {
            var refusOuverture = await _session.RejoindreAsync(pourInviter.Path).ConfigureAwait(false);
            if (refusOuverture is not null)
            {
                lock (_verrou) _refus = refusOuverture;
                Rafraichir();
                return;
            }

            room = RoomDuJeu();
        }

        if (room is null)
        {
            return;
        }

        var refus = await _session.InviterAsync(room.Room, poignee).ConfigureAwait(false);
        _journal?.LogInformation("HAVRE : invitation de {Heros} pour {Jeu} ({Statut})", pseudo, room.Game, refus ?? "ok");
        lock (_verrou)
        {
            _refus = refus;
        }

        Rafraichir();
    }

    /// <summary>Les poignees des heros qui ont invite le joueur a une aventure de ce jeu (invitations non refusees).</summary>
    private IReadOnlySet<string> HandlesDesInvitants()
    {
        var jeu = Havre?.JeuDuHavre;
        return HavrePur.Poignees(_session.Etat.Invitations.Where(i => i.Game == jeu && !i.Declined && InvitationsCiblees.Genre(i) == GenreDInvitation.Aventure).Select(i => i.From?.Handle));
    }

    /// <summary>Les poignees du groupe du havre : les presents de la salle d'aventure du joueur (formee par les invitations).</summary>
    private IReadOnlySet<string> HandlesDuGroupe()
    {
        var jeu = Havre?.JeuDuHavre;
        var salle = jeu is null ? null : _session.Etat.Rooms.FirstOrDefault(r => r.AdventureId is not null && r.Game == jeu && r.State != "finished");
        return HavrePur.Poignees(salle?.Players.Where(j => j.Present && !j.You).Select(j => j.Handle) ?? []);
    }

    /// <summary>
    /// UN GESTE SUR UN FANTOME DANS LE JEU (<c>interact.json</c>) : « invite » envoie l'invitation 1.9.241 a la poignee du fantome (une salle NEW ADVENTURE s'ouvre
    /// chez l'invitant), « accept » accepte celle que ce heros a envoyee ; les deux forment le groupe du havre. Le havre reste ouvert (il se ferme au decompte).
    /// </summary>
    private void SurUneInteraction(InteractionDuHavre geste)
    {
        var havre = Havre;
        var cible = havre?.Presents.FirstOrDefault(h => h.HeroId == geste.HeroId);
        if (havre is null || cible?.Handle is not { Length: > 0 } poignee)
        {
            _journal?.LogInformation("HAVRE : geste {Geste} sur {Heros} sans poignee connue, ignore", geste.Action, geste.HeroId);
            return;
        }

        if (geste.Action == "invite")
        {
            _ = Task.Run(() => InviterLaPoigneeAsync(poignee, cible.Pseudo ?? cible.Nom));
            return;
        }

        var invitation = _session.Etat.Invitations.FirstOrDefault(i => i.Game == havre.JeuDuHavre && !i.Declined && InvitationsCiblees.Genre(i) == GenreDInvitation.Aventure
            && string.Equals(i.From?.Handle, poignee, StringComparison.OrdinalIgnoreCase));
        _journal?.LogInformation("HAVRE : accepter l'invitation de {Heros} ({Trouvee})", cible.Nom, invitation is null ? "introuvable" : "trouvee");
        if (invitation is not null)
        {
            _ = Task.Run(() => AccepterInvitationAsync(invitation.Invitation));
        }
    }

    /// <summary>
    /// UN PORTAIL FRANCHI DANS LE HAVRE (<c>portal.json</c>) : le chef du groupe forme par les invitations part avec tout son groupe (comme A maintenu sur NEW ADVENTURE),
    /// les havres se ferment, les heros sont deposes. Seul, il part en solo (<see cref="PartirSeulAsync"/>). La decision est <see cref="HavrePur.DecisionDuPortail"/>.
    /// </summary>
    private void SurLePortail(PortailFranchi portail)
    {
        MultiplayerInstalledGame? jeu;
        MultiplayerRoom? room;
        lock (_verrou)
        {
            jeu = _jeu;
            room = RoomDuJeu();
        }

        if (jeu is null || !EnAventure(jeu))
        {
            return;
        }

        var presents = room?.Players.Count(joueur => joueur.Present) ?? 0;
        var suite = HavrePur.DecisionDuPortail(portail, 0, room?.Owner == true, room?.AdventureId is not null, presents);
        _journal?.LogInformation("HAVRE : portail {Portail} (etage {Niveau}) franchi, decision {Suite}, {Presents} presents", portail.Portail, portail.Niveau, suite, presents);
        switch (suite)
        {
            case SuiteDuPortail.PartirSeul:
                // EXPEDITION SOLO (09/12) : le chef part seul, l'hote RetroArch sans invite (la salle part a une place).
                _ = Task.Run(async () =>
                {
                    lock (_verrou) _niveauDeDepart = portail.Niveau;
                    await PartirSeulAsync(jeu).ConfigureAwait(false);
                });
                break;
            case SuiteDuPortail.Partir:
                _ = Task.Run(async () =>
                {
                    // Le groupe part comme A maintenu (PartirAsync ferme d'abord notre havre : heros depose, verrou rendu).
                    lock (_verrou) _niveauDeDepart = portail.Niveau;
                    await PartirAsync(jeu).ConfigureAwait(false);
                });
                break;
        }
    }

    /// <summary>
    /// UNE AVENTURE PART (decompte, lancement, partie) dans le jeu du havre : le havre se ferme (heros depose, verrou rendu) avant que l'aventure ne lance
    /// son propre RetroArch. Vaut pour chaque membre du groupe, pas seulement le chef.
    /// </summary>
    private void FermerLeHavreSiUneAventurePart(MultiplayerEtat etat)
    {
        if (Havre is { EnCours: true } havre && havre.JeuDuHavre is { } jeu
            && etat.Rooms.Any(r => r.AdventureId is not null && r.Game == jeu && r.State is "countdown" or "launching" or "playing"))
        {
            _journal?.LogInformation("HAVRE : l'aventure du groupe part, le havre se ferme");
            // Le membre part avec le heros de son havre (l'etage du portail est celui du chef : son coeur le donne a l'hote).
            TenirLeRideau("l'aventure du groupe part");
            havre.NoterLeDepartEnAventure(0);
            _ = Task.Run(havre.QuitterAsync);
        }
    }

    /// <summary>L'etage du portail franchi par le chef (0 : la ville), note au depart (<see cref="HavreService.NoterLeDepartEnAventure"/>) puis passe au coeur en <c>start_level</c>.</summary>
    private int _niveauDeDepart;
}

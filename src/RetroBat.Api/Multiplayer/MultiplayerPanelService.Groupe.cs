using System.Text.Json.Nodes;
using RetroBat.Api.Adventure.Havre;

namespace RetroBat.Api.Multiplayer;

public sealed partial class MultiplayerPanelService
{
    /// <summary>
    /// LE GROUPE DU HAVRE EST LA SALLE D'AVENTURE DU JOUEUR (CONTRAT_GROUPE_HAVRE.md) : le panneau fournit a la session du groupe ce que la salle dit
    /// (chef = <c>Host</c>, membres = presents, invitations ciblees recues), et execute ce qui reste une affaire de salle (inviter, accepter, refuser, quitter,
    /// partir). Aucun second systeme.
    /// </summary>
    private HavreGroupeContexte ContexteDuGroupe() => new()
    {
        Instantane = InstantaneDuGroupe,
        CommandeDeSalle = CommandeDeSalleAsync,
        Partir = PartirDuGroupeAsync,
    };

    private InstantaneDuGroupe? InstantaneDuGroupe()
    {
        var jeu = _havre?.JeuDuHavre;
        if (jeu is null)
        {
            return null;
        }

        MultiplayerRoom? salle;
        List<MultiplayerInvitation> invitations;
        lock (_verrou)
        {
            salle = _session.Etat.Rooms.FirstOrDefault(r => r.AdventureId is not null && r.Game == jeu && r.State != "finished");
            invitations = _session.Etat.Invitations.Where(i => i.Game == jeu && !i.Declined && InvitationsCiblees.Genre(i) == GenreDInvitation.Aventure).ToList();
        }

        var recues = invitations.Select(i => new InvitationRecue(i.Invitation, i.From?.Handle ?? string.Empty, i.From?.Pseudo ?? string.Empty, i.PlayersPresent ?? 1, null)).ToList();
        if (salle is null)
        {
            return recues.Count == 0 ? null : new InstantaneDuGroupe(string.Empty, null, HavreGroupePur.GroupeMax, [], recues);
        }

        var membres = salle.Players.Where(j => j.Present).Select(j => new MembreDuGroupe(j.Handle, j.Pseudo, j.Present, j.You)).ToList();
        return new InstantaneDuGroupe(salle.Room, salle.Players.FirstOrDefault(j => j.Host)?.Handle, Math.Min(HavreGroupePur.GroupeMax, Math.Max(1, salle.Max)), membres, recues);
    }

    private async Task<string?> CommandeDeSalleAsync(CommandeDuCoeur c, IReadOnlyList<HeroPresent> presents)
    {
        switch (c.Cmd)
        {
            case "invite":
                var cible = presents.FirstOrDefault(p => p.HeroId == (c.Args["hero_id"] as JsonValue)?.GetValue<string>());
                if (cible?.Handle is not { Length: > 0 } poignee)
                {
                    return "unknown_hero";
                }

                await InviterLaPoigneeAsync(poignee, cible.Pseudo ?? cible.Nom).ConfigureAwait(false);
                lock (_verrou)
                {
                    var refus = _refus;
                    _refus = null;
                    return refus;
                }

            case "accept" or "decline":
                var id = (c.Args["id"] as JsonValue)?.GetValue<string>();
                if (id is null)
                {
                    return "unknown_invite";
                }

                if (c.Cmd == "accept")
                {
                    await AccepterInvitationAsync(id).ConfigureAwait(false);
                }
                else
                {
                    RefuserInvitation(id);
                }

                return null;
            case "leave":
                MultiplayerRoom? salle;
                lock (_verrou) salle = RoomDuJeu() ?? _session.Etat.Rooms.FirstOrDefault(r => r.AdventureId is not null && r.Game == _havre?.JeuDuHavre && r.State != "finished");
                if (salle is null)
                {
                    return "not_in_party";
                }

                await _session.QuitterAsync(salle.Room).ConfigureAwait(false);
                return null;
            default:
                return "unknown_cmd";
        }
    }

    /// <summary>Le depart du groupe a l'etage de la porte (ecart A) : plusieurs presents, comme A maintenu ; un seul, comme l'expedition solo.</summary>
    private async Task PartirDuGroupeAsync(int etage)
    {
        MultiplayerInstalledGame? jeu;
        MultiplayerRoom? salle;
        lock (_verrou)
        {
            jeu = _jeu;
            salle = RoomDuJeu();
            _niveauDeDepart = etage;
        }

        if (jeu is null)
        {
            return;
        }

        if ((salle?.Players.Count(j => j.Present) ?? 0) >= 2)
        {
            await PartirAsync(jeu).ConfigureAwait(false);
        }
        else
        {
            await PartirSeulAsync(jeu).ConfigureAwait(false);
        }
    }
}

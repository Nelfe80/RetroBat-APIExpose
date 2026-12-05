using RetroBat.Api.Multiplayer;

namespace RetroBat.Api.Adventure;

/// <summary>
/// L'INVITE GARDE SA SAUVEGARDE LOCALE (v2.1, 03/12, lot C ; contrat §V8). Decision du user : « sauvegarde LOCALE chez TOUS les joueurs, regulierement ».
/// Jeux a cartouche : toutes les 5 minutes (memes declencheurs que l'hote : hors chargement et hors pause, sauvegarde de la cartouche modifiee, avant la
/// fermeture), l'invite prend SON etat (<c>SAVE_STATE</c> verifie, renvoye jusqu'a 3 fois) et lit SON <c>.srm</c>, que RetroArch range pour un client netplay dans
/// <c>&lt;savefile_directory&gt;\.netplay\</c> (banc du lot H) ; la copie est une JUMELLE (etat propre, jamais octet pour octet celui de l'hote), declaree au site par
/// l'inventaire et rattachee a la version de l'hote la plus proche. Diablo : le coeur depose lui-meme le <c>group.npa</c> COMPLET chez chaque joueur par le netplay
/// (meme empreinte partout) ; l'API de l'invite surveille son fichier comme celle de l'hote, le range en pile locale, et ne depose rien (seul l'hote depose).
/// </summary>
public sealed partial class AdventureSeanceService
{
    public async Task PreparerInviteAsync(MultiplayerRoom room, MultiplayerInstalledGame jeu, CancellationToken ct)
    {
        if (!EstUneAventure(room) || !AdventurePreparation.EstEnStockage2(room.Adventure?.Storage))
        {
            return;
        }

        var id = room.AdventureId!;
        if (!AdventureStockage.NomSur(id))
        {
            return;
        }

        var plan = room.Adventure?.Plan is { Definitif: true } definitif ? definitif : null;
        var joueurs = Math.Max(2, room.Launch?.Players ?? 0);
        var nomDeLaRom = Path.GetFileNameWithoutExtension(jeu.Path);
        var dossier = _stockage.DossierDesSauvegardes(id);
        var specification = Specification(jeu);
        var coeur = _empreinteDuCoeur(jeu.Core?.Core);
        string fichier = string.Empty;
        AdventureSuiviDuGroupe? suivi = null;
        try
        {
            Directory.CreateDirectory(dossier);
            if (specification.GroupSave is { } sauvegardeDeGroupe)
            {
                var chemins = AdventureGroupe.Chemins(dossier, sauvegardeDeGroupe);
                if (chemins is null)
                {
                    return;
                }

                // Le fichier d'une seance d'avant n'est pas « un changement » : seul un fichier different est une copie recue par le coeur.
                suivi = new AdventureSuiviDuGroupe(chemins, AdventureGroupe.AttenteDeLaFin(sauvegardeDeGroupe), null);
                suivi.EffacerLesTemoins();
                suivi.EmpreinteVue = suivi.Lire() is { } existant ? AdventureGroupe.Empreinte(existant) : null;
            }
            else
            {
                fichier = FichierDeLaCartouche(specification, nomDeLaRom) ?? string.Empty;
                Directory.CreateDirectory(_stockage.DossierNetplayDesSauvegardes(id));
                Directory.CreateDirectory(_stockage.DossierDesEtats(id));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : dossier de l'invite de {Aventure} non prepare, pas de copie locale", id);
            return;
        }

        var aventure = new AdventureInfo { Id = id, Game = room.Game, Content = room.Content, Seats = joueurs };
        var sauveur = new AdventureSauveur(_commandes(), _stockage, _file,
            new AdventureSauvegarde(id, nomDeLaRom, fichier, joueurs, coeur, 0, () => PlacesDe(room, plan), null, room.Adventure?.Session,
                plan?.Chosen?.Version, Local: true, Invite: true),
            _maintenant);
        sauveur.NoterLeDepart();
        _seances[room.Room] = new Seance
        {
            Aventure = aventure,
            Sauveur = sauveur,
            Decision = new DecisionDeReprise(suivi is null ? ModeDeReprise.Etat : ModeDeReprise.Groupe, "invite : copie locale, la partie lui vient de l'hote"),
            Groupe = suivi,
            Plan = plan,
            Local = true,
            Invite = true,
            DossierDesSauvegardes = dossier,
            NomDeLaRom = nomDeLaRom,
            Ouverte = _maintenant(),
        };
        _journal?.LogInformation("ADVENTURE : invite de {Aventure} sur {Room}, copie locale ({Genre})", id, room.Room, suivi is null ? "etat propre et .srm de .netplay" : "group.npa recu du coeur");
        if (Stockage is { } stockage)
        {
            // L'inventaire a l'entree : le site sait ce que cette borne tient avant de calculer le plan ; jamais bloquant pour le lancement.
            _ = Task.Run(async () =>
            {
                await stockage.EnvoyerLInventaireAsync(id, CancellationToken.None).ConfigureAwait(false);
                await stockage.PrendreCeQuiAttendAsync(CancellationToken.None).ConfigureAwait(false);
            });
        }
    }

    public void DemarreeInvite(MultiplayerRoom room, MultiplayerInstalledGame jeu)
    {
        if (De(room.Room) is not { Invite: true } seance)
        {
            return;
        }

        seance.Suivi?.Cancel();
        seance.Suivi = new CancellationTokenSource();
        var jeton = seance.Suivi.Token;
        _ = seance.Groupe is not null ? Task.Run(() => SuivreLeGroupeAsync(seance, jeton), jeton) : Task.Run(() => SuivreAsync(seance, jeton), jeton);
    }

    public async Task AvantDeFermerInviteAsync(MultiplayerRoom room)
    {
        if (De(room.Room) is not { Invite: true } seance || seance.Fermee)
        {
            return;
        }

        seance.Suivi?.Cancel();
        try
        {
            if (seance.Groupe is not null)
            {
                // Ce que le coeur a depose en dernier chez cet invite devient sa derniere copie.
                UnTourDuGroupe(seance, AdventureRaisons.Fin, immediat: true);
            }
            else
            {
                using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                seance.Fermee = await seance.Sauveur.SauverAsync(AdventureRaisons.Fin, limite.Token).ConfigureAwait(false) is not null;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            _journal?.LogWarning(ex, "ADVENTURE : derniere copie locale de l'invite de {Aventure} non prise", seance.Aventure.Id);
        }
    }

    public async Task TermineeInviteAsync(MultiplayerRoom room)
    {
        if (!_seances.TryGetValue(room.Room, out var seance) || !seance.Invite)
        {
            // Sans copie locale (stockage 1) l'invite a quand meme joue SON heros : sa version suivante (ou sa naissance) part d'ici.
            if (EstUneAventure(room) && room.AdventureId is { } id && AdventureStockage.NomSur(id))
            {
                await TerminerLesHerosAsync(room, _stockage.DossierDesSauvegardes(id), id).ConfigureAwait(false);
            }

            return;
        }

        _seances.TryRemove(room.Room, out _);
        seance.Suivi?.Cancel();
        await DeposerLeHerosAsync(room, seance).ConfigureAwait(false);
        if (Stockage is not { } stockage)
        {
            return;
        }

        try
        {
            using var limite = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // Les jumelles se rattachent aux versions de l'hote au moment ou l'inventaire se fait (le registre est lu a ce moment).
            await stockage.EnvoyerLInventaireAsync(seance.Aventure.Id, limite.Token).ConfigureAwait(false);
            await stockage.PrendreCeQuiAttendAsync(limite.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException)
        {
            _journal?.LogDebug(ex, "ADVENTURE : inventaire de fin de l'invite non envoye");
        }
    }
}

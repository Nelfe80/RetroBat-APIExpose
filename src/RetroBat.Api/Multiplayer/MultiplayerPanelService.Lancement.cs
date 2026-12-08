using System.Globalization;
using RetroBat.Api.Leaderboard;
using Etat = RetroBat.Api.Leaderboard.LeaderboardOverlayService.EtatAuLancement;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// L'ECRAN DE LANCEMENT, le VS (maquettes validees par le user le 28/10) : ce que chaque borne sait deja, sans rien demander
/// de plus a la plateforme (lot 1).
/// <list type="bullet">
/// <item>du decompte a l'arrivee du jeu, tout le monde charge ;</item>
/// <item>le jeu la, l'hote est pret et ses invites se synchronisent ; chez un invite, l'hote est pret et lui se synchronise ;</item>
/// <item>chez l'hote d'un depart pret, l'ecran reste devant le jeu tant que la boucle du depart le tient (rien ne bouge
/// dessous), et le depart se donne quand le premier invite arrive ; chez un invite, il reste jusqu'a son passage en joueur
/// netplay (« Vous avez rejoint le jeu en tant que joueur N » dans le journal de RetroArch) plus une seconde, 3 s au moins et
/// 20 s au plus, ou 3 s quand ce journal n'existe pas ;
/// sans boucle, il s'efface a l'arrivee du jeu, comme avant (il ne cacherait que du jeu) ;</item>
/// <item>« A VOUS DE JOUER ! » 1,3 s, puis l'ecran s'efface en 0,35 s ;</item>
/// <item>QUITTER (B maintenu) ferme la partie jusqu'au depart ; au-dela d'une minute d'attente, REESSAYER (A) relance l'attente.</item>
/// </list>
/// </summary>
public sealed partial class MultiplayerPanelService
{
    private static readonly TimeSpan AttenteTropLongue = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TenueMax = TimeSpan.FromSeconds(150);

    /// <summary>
    /// LA LIMITE D'ANNULATION D'UN HOTE SANS INVITE (06/12) : le site ne compte pas un depart d'hote comme un abandon tant qu'on est « avant le vrai
    /// depart » : sans <c>guests_in_at</c>, seulement dans les 150 s (DEPART_PRESUME_SECONDES) depuis le passage de la salle en launching. La borne
    /// annule donc au plus tard 140 s apres l'heure ou elle a vu la salle partir (jamais depuis l'arrivee du jeu, qui vient jusqu'a 85 s plus tard).
    /// </summary>
    internal static readonly TimeSpan LimiteDAnnulation = TimeSpan.FromSeconds(140);

    /// <summary>Le temps qu'il reste avant l'annulation, depuis l'heure de lancement de la salle ; zero une fois la limite passee. Pur.</summary>
    internal static TimeSpan TempsAvantAnnulation(DateTime lanceeUtc, DateTime maintenantUtc)
    {
        var reste = lanceeUtc + LimiteDAnnulation - maintenantUtc;
        return reste > TimeSpan.Zero ? reste : TimeSpan.Zero;
    }

    /// <summary>Le temps qu'il reste a l'hote pour que son invite arrive, avant d'annuler (voir <see cref="LimiteDAnnulation"/>).</summary>
    public TimeSpan TempsAvantLAnnulation()
    {
        lock (_verrou)
        {
            return _presenteeDepuis == default ? LimiteDAnnulation : TempsAvantAnnulation(_presenteeDepuis, DateTime.UtcNow);
        }
    }
    /// <summary>Le plancher de la tenue de l'invite, et sa tenue entiere quand le journal de RetroArch ne se lit pas.</summary>
    internal static readonly TimeSpan TenueDeLInvite = TimeSpan.FromSeconds(3);
    /// <summary>
    /// La borne haute de la tenue de l'invite : sa connexion en prend jusqu'a 11 s (mot de passe tape quatre fois, Snapouille,
    /// 01/12). Au-dela, la partie en ligne a echoue ou ne se dit pas : l'ecran s'efface comme avant.
    /// </summary>
    internal static readonly TimeSpan BorneHauteDeLInvite = TimeSpan.FromSeconds(20);
    /// <summary>Le temps laisse a l'etat de l'hote pour se charger apres le passage en joueur.</summary>
    internal static readonly TimeSpan ApresLaJonction = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan InvitePretApres = TimeSpan.FromSeconds(2.2);
    private static readonly TimeSpan DureeDuDepart = TimeSpan.FromMilliseconds(1300);
    private static readonly TimeSpan DureeDeLEffacement = TimeSpan.FromMilliseconds(350);

    private readonly Dictionary<int, (Etat Etat, DateTime Depuis)> _etatsAuLancement = new();
    private MultiplayerRoom? _roomDuLancement;
    private bool _tenirLeLancement;
    private bool _jeuArrive;
    private DateTime _jeuArriveA;
    private DateTime _attenteRelanceeA;
    private DateTime? _departDuLancement;
    private int _ligneDuJournalAuLancement;
    private bool _inviteARejoint;

    /// <summary>
    /// CETTE BORNE A-T-ELLE REJOINT LA PARTIE EN LIGNE depuis son lancement ? Le journal de RetroArch le dit (meme lecture que l'ecran de tenue). Sert a
    /// arreter la frappe du mot de passe (04/12) : elle ne se relit plus une fois vraie.
    /// </summary>
    public bool InviteARejoint()
    {
        int ligne;
        lock (_verrou)
        {
            if (_inviteARejoint)
            {
                return true;
            }

            ligne = _ligneDuJournalAuLancement;
        }

        var journal = MultiplayerAttenteDesInvites.CheminDuJournal;
        if (!MultiplayerAttenteDesInvites.LeJournalExiste(journal) || !MultiplayerAttenteDesInvites.ARejoint(journal, ligne))
        {
            return false;
        }

        lock (_verrou)
        {
            _inviteARejoint = true;
        }

        return true;
    }
    private CancellationTokenSource? _suiteDuLancement;
    private ProgressionDuLancement? _progression;
    private string? _salleDeLaProgression;

    /// <summary>
    /// LA BARRE DU BAS DU VS (13/11) : les etapes reelles du lancement de cette salle, que le lancement (hote ou invite) marque a
    /// mesure et que l'ecran relit a chaque image. La meme pour la presentation et le lancement, qui que soit le premier a la
    /// demander ; une progression finie ne resert pas (une revanche dans la meme salle repart de zero).
    /// </summary>
    public ProgressionDuLancement ProgressionDe(MultiplayerRoom room)
    {
        lock (_verrou)
        {
            if (_progression is { } p && _salleDeLaProgression == room.Room && !p.Lire().Finie)
            {
                return p;
            }

            return NouvelleProgression(room);
        }
    }

    /// <summary>
    /// Un lancement qui commence (hebergement ou jonction) : une progression neuve pour cette salle, que la presentation reprend.
    /// Une progression restee d'un lancement echoue dans la meme salle ne sert donc jamais.
    /// </summary>
    public ProgressionDuLancement NouvelleProgression(MultiplayerRoom room)
    {
        lock (_verrou)
        {
            var hote = room.Launch?.Role != "guest";
            _progression = ProgressionDuLancement.Multiplayer("mp-" + room.Room, hote);
            _salleDeLaProgression = room.Room;
            // L'invite attend d'abord la session de l'hote : elle commence avec la presentation.
            if (!hote) _progression.Commencer(ProgressionDuLancement.Session);
            return _progression;
        }
    }

    /// <summary>L'ecran de lancement tient-il au-dessus du jeu ? Tant qu'il tient, l'arrivee du jeu ne l'efface pas.</summary>
    public bool TientLeLancement
    {
        get { lock (_verrou) return _mode == Mode.Presentation && _tenirLeLancement && _jeuArrive && _roomDuLancement is not null; }
    }

    internal bool CederLaPresentationAuLancement(string room, IntPtr frontend, int pid)
        => _overlay.CederLaPresentationAuLancement(room, frontend, pid);

    /// <summary>Le lancement commence : chaque place charge. <paramref name="tenir"/> : l'ecran restera devant le jeu.</summary>
    private void PreparerLeLancement(MultiplayerRoom room, bool tenir)
    {
        // La marque du journal de RetroArch : les lignes d'avant ce lancement ne disent rien de son arrivee.
        var ligneDuJournal = 0;
        try { ligneDuJournal = MultiplayerAttenteDesInvites.NombreDeLignes(MultiplayerAttenteDesInvites.CheminDuJournal); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        lock (_verrou)
        {
            _suiteDuLancement?.Cancel();
            _suiteDuLancement = null;
            _roomDuLancement = room;
            _tenirLeLancement = tenir;
            _jeuArrive = false;
            _departDuLancement = null;
            _ligneDuJournalAuLancement = ligneDuJournal;
            _inviteARejoint = false;
            _etatsAuLancement.Clear();
            foreach (var joueur in room.Players.Where(j => j.Seat is not null))
            {
                _etatsAuLancement[joueur.Seat!.Value] = (Etat.Chargement, DateTime.UtcNow);
            }
        }
    }

    private void OublierLeLancement()
    {
        lock (_verrou)
        {
            _suiteDuLancement?.Cancel();
            _suiteDuLancement = null;
            _tenirLeLancement = false;
            _jeuArrive = false;
            _roomDuLancement = null;
            _departDuLancement = null;
            _progression = null;
            _salleDeLaProgression = null;
        }
    }

    private void Noter(int place, Etat etat)
    {
        if (!_etatsAuLancement.TryGetValue(place, out var avant) || avant.Etat != etat)
        {
            _etatsAuLancement[place] = (etat, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Le jeu est a l'ecran. Sans tenue, la presentation s'efface comme avant. Avec, l'ecran passe devant le jeu, les etats
    /// avancent (l'hote pret, ses invites en synchronisation), et le suivi du lancement demarre.
    /// </summary>
    private bool TenirDevantLeJeu()
    {
        MultiplayerRoom? room;
        CancellationToken jeton;
        bool hote;
        lock (_verrou)
        {
            room = _roomDuLancement;
            if (_mode != Mode.Presentation || !_tenirLeLancement || room is null)
            {
                return false;
            }

            _jeuArrive = true;
            _jeuArriveA = _attenteRelanceeA = DateTime.UtcNow;
            var moi = room.Players.FirstOrDefault(j => j.You);
            hote = moi?.Host == true;
            foreach (var joueur in room.Players.Where(j => j.Seat is not null))
            {
                Noter(joueur.Seat!.Value, joueur.Host ? Etat.Pret : Etat.Synchronisation);
            }

            _suiteDuLancement?.Cancel();
            _suiteDuLancement = new CancellationTokenSource();
            jeton = _suiteDuLancement.Token;
        }

        _journal.LogInformation("MULTIPLAYER : l'ecran de lancement reste devant le jeu ({Role})", hote ? "hote, boucle du depart" : "invite");
        _overlay.GarderDevantLeJeu();
        MontrerLeLancement();
        _ = Task.Run(() => SuivreLeLancementAsync(hote, jeton));
        return true;
    }

    /// <summary>
    /// L'invite doit-il partir (l'ecran s'efface sur « A VOUS DE JOUER ! ») ? <paramref name="depuis"/> : le temps depuis l'arrivee
    /// du jeu ; <paramref name="journalLisible"/> : le journal de RetroArch existe ; <paramref name="rejointA"/> : le temps ecoule
    /// quand son passage en joueur netplay s'y est lu. Sans journal, 3 s comme avant. Avec, jamais avant 3 s, une seconde apres
    /// le passage en joueur, ou a la borne haute. Pur.
    /// </summary>
    internal static bool LInviteDoitPartir(TimeSpan depuis, bool journalLisible, TimeSpan? rejointA)
    {
        if (depuis < TenueDeLInvite) return false;
        if (!journalLisible) return true;
        return depuis >= BorneHauteDeLInvite || (rejointA is { } r && depuis - r >= ApresLaJonction);
    }

    /// <summary>
    /// Le suivi pendant la tenue : l'invite se dit pret puis part quand il a rejoint la partie en ligne (<see cref="LInviteDoitPartir"/>) ; l'hote attend le depart que donne la fin
    /// de la boucle (<see cref="DonnerLeDepart"/>), 150 s au plus. Chaque seconde, l'ecran repasse devant et se recompose
    /// (l'attente trop longue).
    /// </summary>
    private async Task SuivreLeLancementAsync(bool hote, CancellationToken jeton)
    {
        TimeSpan? rejointA = null;
        try
        {
            while (!jeton.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), jeton).ConfigureAwait(false);
                TimeSpan depuis;
                int ligneDuJournal;
                lock (_verrou)
                {
                    if (_departDuLancement is not null || _mode != Mode.Presentation)
                    {
                        return;
                    }

                    ligneDuJournal = _ligneDuJournalAuLancement;
                    depuis = DateTime.UtcNow - _jeuArriveA;
                }

                if (!hote)
                {
                    // Le journal de RetroArch dit quand cette borne devient joueur netplay ; sans lui, la tenue reste de 3 s.
                    var journal = MultiplayerAttenteDesInvites.CheminDuJournal;
                    var lisible = MultiplayerAttenteDesInvites.LeJournalExiste(journal);
                    if (rejointA is null && lisible && MultiplayerAttenteDesInvites.ARejoint(journal, ligneDuJournal))
                    {
                        rejointA = depuis;
                        _journal.LogInformation("MULTIPLAYER : l'invite a rejoint la partie en ligne {Secondes:F1} s apres l'arrivee du jeu", depuis.TotalSeconds);
                    }

                    // « Pret » quand il a rejoint la partie (ou, sans journal a lire, au bout du temps habituel), pas avant.
                    if (depuis >= InvitePretApres && (rejointA is not null || !lisible))
                    {
                        lock (_verrou)
                        {
                            if (_roomDuLancement?.Players.FirstOrDefault(j => j.You)?.Seat is { } maPlace) Noter(maPlace, Etat.Pret);
                        }
                    }

                    if (LInviteDoitPartir(depuis, lisible, rejointA))
                    {
                        if (lisible && rejointA is null)
                        {
                            _journal.LogWarning("MULTIPLAYER : l'invite n'a pas rejoint la partie en ligne apres {Secondes:F0} s, le depart se donne", depuis.TotalSeconds);
                        }

                        DonnerLeDepart();
                        return;
                    }
                }

                if (hote && depuis >= TenueMax)
                {
                    // 06/12 : plus de depart donne a l'hote SEUL (il jouait puis « NON DISPUTEE ») : l'invite n'a jamais rejoint, la rencontre est annulee.
                    _journal.LogWarning("MULTIPLAYER : l'ecran de lancement tenait depuis {Secondes:F0} s sans invite arrive, la rencontre est annulee", depuis.TotalSeconds);
                    AnnulerLeDepartSansInvite();
                    return;
                }

                _overlay.GarderDevantLeJeu();
                MontrerLeLancement();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// L'INVITE N'EST JAMAIS ARRIVE (06/12) : au terme de la tenue, l'hote ne joue pas seul. La rencontre est annulee : le jeu se ferme (comme B
    /// maintenu pendant l'attente), un message passager le dit, la salle suit son cours (l'hote qui part la ferme chez le site). Sans effet une fois
    /// le depart donne.
    /// </summary>
    public void AnnulerLeDepartSansInvite()
    {
        if (!QuitterLeLancement())
        {
            return;
        }

        Signaler(Texte("multiplayer.launch.cancelled", "Nobody joined: the match is cancelled"));
    }

    /// <summary>
    /// LE DEPART : chez l'hote, la boucle du depart pret s'arrete (un invite arrive) ; chez l'invite, sa tenue est finie.
    /// « A VOUS DE JOUER ! », puis l'ecran s'efface. Sans tenue, rien.
    /// </summary>
    public void DonnerLeDepart()
    {
        lock (_verrou)
        {
            if (_mode != Mode.Presentation || !_tenirLeLancement || _departDuLancement is not null || _roomDuLancement is null)
            {
                return;
            }

            _departDuLancement = DateTime.UtcNow;
            foreach (var place in _etatsAuLancement.Keys.ToList())
            {
                Noter(place, Etat.Pret);
            }

            // Le depart : les invites sont la (hote), la connexion est faite (invite).
            _progression?.Finir(ProgressionDuLancement.Joueurs, ProgressionDuLancement.Hote);
        }

        MontrerLeLancement();
        _ = Task.Run(async () =>
        {
            await Task.Delay(DureeDuDepart).ConfigureAwait(false);
            lock (_verrou)
            {
                if (_mode != Mode.Presentation)
                {
                    return;
                }

                _tenirLeLancement = false;
            }

            _overlay.Estomper(DureeDeLEffacement);
            await Task.Delay(DureeDeLEffacement).ConfigureAwait(false);
            lock (_verrou)
            {
                if (_mode != Mode.Presentation)
                {
                    return;
                }
            }

            FermerPourLeJeu();
        });
    }

    /// <summary>L'attente trop longue est-elle a l'ecran (RESSAYER, QUITTER) ?</summary>
    private bool AttenteLongueAffichee()
        => _mode == Mode.Presentation && _tenirLeLancement && _jeuArrive && _departDuLancement is null
            && DateTime.UtcNow - _attenteRelanceeA >= AttenteTropLongue && _etatsAuLancement.Values.Any(e => e.Etat != Etat.Pret);

    /// <summary>
    /// QUITTER DES LE LANCEMENT (31/10/2026, un player : 22 s devant cet ecran sans sortie, QUITTER n'arrivait qu'a 60 s, il a
    /// fini a l'Alt+F4) : tant que le depart n'est pas donne, B maintenu ferme la partie. La plateforme n'y voit pas d'abandon.
    /// </summary>
    private bool SortiePossible() => _mode == Mode.Presentation && _roomDuLancement is not null && _departDuLancement is null;

    /// <summary>A relache pendant l'attente trop longue : on attend encore une minute.</summary>
    private bool ReessayerLeLancement()
    {
        lock (_verrou)
        {
            if (!AttenteLongueAffichee())
            {
                return false;
            }

            _attenteRelanceeA = DateTime.UtcNow;
        }

        _journal.LogInformation("MULTIPLAYER : attente trop longue, le joueur attend encore");
        MontrerLeLancement();
        return true;
    }

    /// <summary>B maintenu avant le depart : la partie se ferme, la suite (resultat, salle) suit son cours.</summary>
    private bool QuitterLeLancement()
    {
        string room;
        lock (_verrou)
        {
            if (!SortiePossible())
            {
                return false;
            }

            room = _roomDuLancement!.Room;
        }

        _journal.LogInformation("MULTIPLAYER : le joueur quitte le lancement de {Room}", room);
        OublierLeLancement();
        FermerPourLeJeu();
        _ = Task.Run(() => FermerLeJeuDuLancementAsync(room));
        return true;
    }

    /// <summary>Le jeu n'est peut-etre pas encore la : RetroArch n'entendrait pas une commande envoyee une seule fois.</summary>
    private async Task FermerLeJeuDuLancementAsync(string room)
    {
        await RetroBat.Api.Netplay.RetroArchInvite.InsisterAsync(RetroBat.Api.Netplay.RetroArchInvite.FermerAsync,
            () => _session.LancementEnCours == room || RetroBat.Api.Infrastructure.EmulatorForeground.EmulateurDeJeuTourne(),
            TimeSpan.FromMilliseconds(500), 40).ConfigureAwait(false);
    }

    private void MontrerLeLancement()
    {
        lock (_verrou)
        {
            if (_mode != Mode.Presentation)
            {
                return;
            }

            if (_roomDuLancement is { } salle && _connues.TryGetValue(salle.Room, out var fraiche))
            {
                _roomDuLancement = fraiche;
            }
        }

        if (ComposerLEcranDeLancement() is { } ecran)
        {
            var contenu = ContenuDuLancement(ecran);
            // La carte VS du film de la rencontre (lot M4, 08/11) : l'ecran tel qu'il parait, celui du depart a part. La version
            // du film est en anglais (decision du user du 08/11), composee seulement au depart pose (une fois).
            LeaderboardOverlayService.ContenuMultiplayer? film = null;
            if (_cartesDuFilm is not null && ecran.DepartUtc is not null
                && PourLeFilm(ComposerLEcranDeLancement, vuDuVainqueur: false) is { } ecranDuFilm)
            {
                film = ContenuDuLancement(ecranDuFilm);
            }

            _cartesDuFilm?.NoterLeLancement(ecran.Cle, contenu, film);
            _overlay.MontrerMultiplayer(contenu);
        }
    }

    private static LeaderboardOverlayService.ContenuMultiplayer ContenuDuLancement(LeaderboardOverlayService.EcranDeLancement ecran)
        => new([string.Empty], 0, false, string.Empty, string.Empty, string.Empty, null, [], -1, string.Empty, string.Empty, [], PleinEcran: true, Lancement: ecran);

    /// <summary>Le mot central du type : VS, EN PISTE ! en course, ON FAIT EQUIPE ! en coop.</summary>
    internal static string CleDuMot(string type, string? famille)
        => famille == "coop" || type == StylesDesEcrans.Coop ? "multiplayer.launch.word.coop"
            : type == StylesDesEcrans.Course ? "multiplayer.launch.word.race"
            : "multiplayer.launch.word.versus";

    /// <summary>Le conseil du jeu dans la langue de la borne : la langue exacte, puis ses deux premieres lettres, puis l'anglais.</summary>
    internal static string ConseilDans(IReadOnlyDictionary<string, string>? conseils, string langue)
    {
        if (conseils is null || conseils.Count == 0)
        {
            return string.Empty;
        }

        var courte = langue.Length >= 2 ? langue[..2] : langue;
        foreach (var cle in new[] { langue, courte, "en" })
        {
            var trouve = conseils.FirstOrDefault(c => string.Equals(c.Key, cle, StringComparison.OrdinalIgnoreCase));
            if (trouve.Value is { Length: > 0 } texte)
            {
                return texte;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// La cle du texte qui dit l'etat des succes de cette partie, ou null (le joueur n'a pas RetroAchievements, partie d'aventure, ou
    /// jeu inconnu). Hors hardcore : le depart pret charge un etat. Hardcore : aucun etat charge (niveau Classique, salle CLASSIC).
    /// </summary>
    private string? CleDuBandeauDesSucces(MultiplayerRoom room, MultiplayerInstalledGame? jeu)
    {
        if (jeu is null || room.AdventureId is not null)
        {
            return null;
        }

        var systeme = RetroBat.Api.Netplay.NetplayHostService.SystemeDuChemin(jeu.Path, RetroBat.Domain.Paths.RetroBatPaths.RomsRoot);
        if (!RetroBat.Api.Infrastructure.NotificationsRetroArch.SuccesActifs(systeme, jeu.Path))
        {
            return null;
        }

        return MultiplayerLaunchPlan.SuccesDeLaPartie(false, jeu.DepartPour(Math.Max(2, room.Launch?.Players ?? 2)) is not null) == MultiplayerSucces.HorsHardcore
            ? "multiplayer.cheevos.softcore"
            : "multiplayer.cheevos.hardcore";
    }

    private LeaderboardOverlayService.EcranDeLancement? ComposerLEcranDeLancement()
    {
        MultiplayerRoom? room;
        Dictionary<int, (Etat Etat, DateTime Depuis)> etats;
        DateTime? depart;
        bool longue;
        bool sortie;
        lock (_verrou)
        {
            room = _roomDuLancement;
            etats = new Dictionary<int, (Etat, DateTime)>(_etatsAuLancement);
            depart = _departDuLancement;
            longue = AttenteLongueAffichee();
            sortie = SortiePossible();
        }

        var jeu = _jeu?.Game;
        if (room is null || jeu is null)
        {
            return null;
        }

        var langue = Langue();
        string T(string cle) => _textes.Text(cle, langue);
        string Nombre(string cle, int n) => _textes.Format(cle, langue, ("count", n.ToString(CultureInfo.InvariantCulture)));
        var type = StylesDesEcrans.TypeDe(jeu.EloType, jeu.Family);
        var coop = jeu.Family == "coop";
        var milliers = new NumberFormatInfo { NumberGroupSeparator = " ", NumberGroupSizes = [3] };
        var assis = room.Players.Where(j => j.Seat is not null).GroupBy(j => j.Seat!.Value).Select(g => g.First()).OrderBy(j => j.Seat).ToList();
        string TexteDe(Etat etat) => T(etat switch
        {
            Etat.Pret => "multiplayer.launch.state.ready",
            Etat.Synchronisation => "multiplayer.launch.state.syncing",
            Etat.Deconnecte => "multiplayer.launch.state.lost",
            Etat.EnRoute => "multiplayer.launch.state.late",
            _ => "multiplayer.launch.state.loading",
        });
        var joueurs = assis.Select(j =>
        {
            var place = j.Seat!.Value;
            var (etat, depuis) = etats.TryGetValue(place, out var e) ? e : (Etat.Chargement, DateTime.UtcNow.AddSeconds(-5));
            if (longue && etat != Etat.Pret)
            {
                etat = Etat.EnRoute;
            }

            var cote = j.Rating;
            return new LeaderboardOverlayService.JoueurDeLancement(
                place,
                j.Pseudo.Length > 0 ? j.Pseudo : j.Handle,
                PersonnageDe(j),
                PortraitDeJoueur(j),
                j.Country,
                cote is null ? string.Empty : cote.Lettre,
                cote is null ? string.Empty : Math.Round(cote.Value).ToString("#,0", milliers),
                // Coop qui concourt (31/10) : le trophee porte son meilleur 1CC MULTI et sa place. Coop a fin lue (06/11) : son
                // meilleur stage, au trophee sans 1CC MULTI, sinon a la place de la serie.
                cote is null && j.UnCreditMulti is not null ? MultiplayerScoring.Etiquette
                    : cote is null && j.BestStage is not null ? MeilleurStage() : T("multiplayer.launch.wins"),
                cote?.Wins is { } victoires ? victoires.ToString(CultureInfo.InvariantCulture)
                    : j.UnCreditMulti is { } score ? MultiplayerScoring.ScoreEtRang(score)
                    : cote is null && j.BestStage is { } etape ? etape.Name
                    : string.Empty,
                cote is null && j.UnCreditMulti is not null && j.BestStage is not null ? MeilleurStage() : T("multiplayer.launch.streak"),
                cote?.Streak is { } serie and > 0 ? (serie == 1 ? T("multiplayer.launch.streak_one") : Nombre("multiplayer.launch.streak_value", serie))
                    : cote is null && j.UnCreditMulti is not null && j.BestStage is { } meilleure ? meilleure.Name
                    : string.Empty,
                etat,
                TexteDe(etat),
                j.RttMs,
                Barres(j.RttMs),
                depuis,
                CoequipiersDe(j));
        }).ToList();

        var attendus = joueurs.Where(j => j.Etat != Etat.Pret).Select(j => j.Pseudo.ToUpperInvariant()).ToList();
        var legende = attendus.Count == 0
            ? T("multiplayer.launch.all_ready")
            : _textes.Format("multiplayer.launch.waiting", langue, ("players", string.Join(T("multiplayer.launch.and"), attendus)));
        var classique = room.NiveauEffectif != MultiplayerLevels.NelfePlay;
        var entete = jeu.EstClasse ? T("multiplayer.launch.header.ranked")
            : coop ? T("multiplayer.launch.header.coop") + (MultiplayerScoring.Concourt(jeu) ? " · " + MultiplayerScoring.Etiquette : string.Empty)
            : T("multiplayer.launch.header.match");
        var sousTitre = type == StylesDesEcrans.Course ? Nombre("multiplayer.launch.race", joueurs.Count)
            : !coop && joueurs.Count == 2 ? T("multiplayer.launch.duel")
            : Nombre("multiplayer.launch.players", joueurs.Count);
        var etiquette = !coop && jeu.End is { FirstTo: >= 2 } fin && type is StylesDesEcrans.Combat or StylesDesEcrans.Puzzle or StylesDesEcrans.Sport or StylesDesEcrans.Tir
            ? Nombre("multiplayer.launch.rounds", fin.FirstTo)
            : string.Empty;
        var conseil = classique ? T("multiplayer.classic.message") : ConseilDans(jeu.Ecran?.Conseils, langue);
        // LE BANDEAU DES SUCCES (02/12) : dit au joueur qui a RetroAchievements dans quel mode ils tournent, hardcore ou non.
        if (CleDuBandeauDesSucces(room, _jeu) is { } cleSucces)
        {
            conseil = conseil.Length == 0 ? T(cleSucces) : conseil + "  " + T(cleSucces);
        }

        var titreDuConseil = conseil.Length == 0 ? string.Empty : classique ? T("multiplayer.badge.classic") : T("multiplayer.launch.tip");
        return new LeaderboardOverlayService.EcranDeLancement(
            room.Room,
            type,
            T(CleDuMot(type, jeu.Family)),
            jeu.Name,
            entete,
            sousTitre,
            FanartDuJeu(),
            joueurs,
            etiquette,
            titreDuConseil,
            conseil,
            legende,
            [T("multiplayer.launch.step.gathered"), T("multiplayer.launch.step.sync"), T("multiplayer.launch.step.go")],
            attendus.Count == 0 ? 2 : 1,
            T("multiplayer.launch.go"),
            depart,
            longue,
            T("multiplayer.launch.retry"),
            T("multiplayer.launch.quit"),
            T("multiplayer.end.hold"),
            _glypheValider,
            _glypheAnnuler,
            jeu.Ecran?.Police is { Length: > 0 } police ? police : null,
            sortie,
            Progression: ProgressionAffichee(room));
    }

    /// <summary>La progression de la salle a l'ecran, finie comprise (le depart donne) ; une autre salle en prend une neuve.</summary>
    private ProgressionDuLancement ProgressionAffichee(MultiplayerRoom room)
    {
        lock (_verrou)
        {
            return _progression is { } p && _salleDeLaProgression == room.Room ? p : ProgressionDe(room);
        }
    }
}

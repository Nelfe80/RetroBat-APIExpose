using System.Globalization;
using RetroBat.Api.Controllers;
using RetroBat.Api.Netplay;

namespace RetroBat.Api.Multiplayer;

/// <summary>
/// CE QU'UNE BORNE PREPARE POUR UNE PARTIE MULTIPLAYER (CDC MULTIPLAYER v2.5, lot M4), sans rien
/// lancer : les arguments du lanceur de RetroBat, les options du coeur, la place netplay, et le
/// recadrage d'une borne a un moniteur par joueur. Pur : c'est ce qui se teste.
///
/// Le lancement est DIRECT, comme le lancement a moteur impose : le lanceur importe sa ligne de
/// commande en dernier, apres <c>es_settings.cfg</c>. Tout passe donc en arguments, le coeur impose
/// comme le netplay, et pas une cle d'EmulationStation n'est ecrite. RetroAchievements est coupe
/// pour la seance (V24-24).
/// </summary>
public static class MultiplayerLaunchPlan
{
    public const int PortNetplay = 55435;

    /// <summary>Le dossier des shaders de NelfePlay, sous les shaders de RetroBat.</summary>
    public const string DossierShaders = "nelfeplay";

    /// <summary>
    /// Les options du coeur, communes et propres a la place : <c>{players}</c> devient le nombre de
    /// joueurs de la partie, <c>{seat}</c> la place de cette borne. Les communes sont les memes sur
    /// toutes les bornes (le netplay l'exige).
    /// </summary>
    public static IReadOnlyDictionary<string, string> OptionsDuCoeur(MultiplayerCore? coeur, int joueurs, int place)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string Remplir(string valeur) => valeur
            .Replace("{players}", joueurs.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{seat}", place.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        foreach (var (cle, valeur) in coeur?.Options ?? new Dictionary<string, string>())
        {
            options[cle] = Remplir(valeur);
        }

        foreach (var (cle, valeur) in coeur?.SeatOptions ?? new Dictionary<string, string>())
        {
            options[cle] = Remplir(valeur);
        }

        return options;
    }

    /// <summary>
    /// La place netplay : RetroArch donne a chaque borne la manette qu'elle demande. L'hote demande la
    /// sienne comme un invite : il n'est donc pas forcement P1 (V24-12).
    /// </summary>
    /// <summary>
    /// Le prefixe des DIP d'un jeu d'arcade sous FBNeo (<c>fbneo-dipswitch-sf2ce-</c>), ou null ailleurs. Ceux que le
    /// catalogue ne fixe pas sont retires le temps de la partie : toutes les bornes prennent la valeur par defaut du coeur.
    /// FBNeo Multi 32 (<c>fbneo_multi32</c>, 27/10) lit les memes options.
    /// </summary>
    public static string? PrefixeDesDip(MultiplayerGame jeu, string coeur)
        => jeu.EstArcade && jeu.Set is { Length: > 0 } set
            && (string.Equals(coeur, "fbneo", StringComparison.OrdinalIgnoreCase) || string.Equals(coeur, "fbneo_multi32", StringComparison.OrdinalIgnoreCase))
            ? "fbneo-dipswitch-" + set + "-"
            : null;

    /// <summary>
    /// REPLAY EN NETPLAY (lot 3) : sous RetroArch NelfePlay nelfeplay.2, toute resynchronisation netplay (controle des images,
    /// <c>netplay_check_frames</c>, 600 par defaut chez RetroBat) ARRETE l'enregistrement du replay (choix de l'amont). A 0, le
    /// controle est coupe le temps de la partie : posee et rendue comme les autres reglages de la place (journal), jamais dans les
    /// options natives d'ES. Hors exe du lot 3, rien : le reglage du joueur reste ce qu'il est.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReglagesDuReplayEnNetplay(bool exeDuLot3)
        => exeDuLot3
            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["netplay_check_frames"] = "0" }
            : new Dictionary<string, string>(StringComparer.Ordinal);

    public static IReadOnlyDictionary<string, string> Place(int place) => Place([place]);

    /// <summary>
    /// LE REMAPPAGE DE LA PARTIE (Title Fight, 27/10, decisions du user) : le fichier de remappage du jeu que RetroArch
    /// charge, ou null quand le jeu n'en demande pas. Le lanceur laisse ce fichier en place (vu au banc le 27/10) ; il ne
    /// sait pas, lui, donner une meme manette a deux joueurs (il change un index en double).
    /// - Deux sticks (<see cref="MultiplayerGame.TwinStick"/>) : FBNeo lit le second stick sur le stick droit du port.
    ///   Les manettes deviennent analogiques (« Classic » de FBNeo) : sinon le netplay ne transmet que les boutons. Les
    ///   boutons de facade font aussi le second stick, pour une manette qui n'en a qu'un (haut, bas, gauche, droite du
    ///   losange), et L3 et R3 se taisent (« Service » sur System 32 : un clic du stick droit ouvrirait le menu de service).
    /// - Deux vrais sticks arcade (<paramref name="deuxSticksArcade"/>) : le second va au port du premier, sa croix en stick
    ///   droit, ses boutons muets ; c'est la borne d'origine. Le netplay lit la manette locale par le port qu'elle sert.
    /// - Puis les cles propres a la place (<see cref="MultiplayerGame.SeatRemap"/>).
    /// </summary>
    public static IReadOnlyDictionary<string, string>? Remappage(MultiplayerGame jeu, int place, int joueurs, bool deuxSticksArcade)
    {
        var propres = jeu.SeatRemap?.Where(r => r.Seat == place).SelectMany(r => r.Keys).ToList() ?? [];
        var appareils = jeu.Device ?? [];
        if (!jeu.TwinStick && propres.Count == 0 && appareils.Count == 0)
        {
            return null;
        }

        var cles = new SortedDictionary<string, string>(StringComparer.Ordinal);
        // Le type de manette d'un port (D1, multitap) : sur toutes les bornes, ce que le .rmp de la console masquerait.
        foreach (var appareil in appareils)
        {
            cles["input_libretro_device_p" + appareil.Port.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
                appareil.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (jeu.TwinStick)
        {
            for (var port = 1; port <= Math.Max(2, joueurs); port++)
            {
                cles["input_libretro_device_p" + port] = "5";
            }

            cles["input_remap_port_p1"] = "0";
            cles["input_player1_analog_dpad_mode"] = "1";
            foreach (var (bouton, axe) in BoutonsEnStickDroit)
            {
                cles["input_player1_btn_" + bouton] = axe;
            }

            cles["input_player1_btn_l3"] = Muet;
            cles["input_player1_btn_r3"] = Muet;
            if (deuxSticksArcade)
            {
                cles["input_remap_port_p2"] = "0";
                cles["input_player2_analog_dpad_mode"] = "0";
                foreach (var bouton in BoutonsDuRetroPad)
                {
                    cles["input_player2_btn_" + bouton] = Muet;
                }

                foreach (var (direction, axe) in CroixEnStickDroit)
                {
                    cles["input_player2_btn_" + direction] = axe;
                }
            }
        }

        foreach (var (cle, valeur) in propres)
        {
            cles[cle] = valeur;
        }

        return cles;
    }

    /// <summary>
    /// Deux vrais sticks arcade : les manettes des joueurs 1 et 2 n'ont chacune qu'un stick (moins de 4 axes), et aucune
    /// n'est virtuelle. Une manette de salon a 6 axes ; un vJoy (joystick que d'autres logiciels pilotent) ne compte
    /// jamais (decision du user du 27/10 : une manette se prend en entier). Un panel qui se presente comme deux manettes
    /// Xbox ne se reconnait pas : il joue alors en stick et boutons, comme une manette a un stick.
    /// </summary>
    public static bool DeuxSticksArcade(string manettes)
    {
        string? Valeur(int joueur, string cle)
        {
            var m = System.Text.RegularExpressions.Regex.Match(manettes ?? string.Empty, $"-p{joueur}{cle}\\s+(\"[^\"]*\"|\\S+)");
            return m.Success ? m.Groups[1].Value.Trim('"') : null;
        }

        bool StickArcade(int joueur)
            => int.TryParse(Valeur(joueur, "nbaxes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var axes) && axes < 4
               && !Netplay.EsManettes.EstVirtuelle(Valeur(joueur, "name") ?? string.Empty, Valeur(joueur, "guid") ?? string.Empty);

        return StickArcade(1) && StickArcade(2);
    }

    /// <summary>Le remappage de jeu que RetroArch cherche : config/remaps/&lt;nom du coeur&gt;/&lt;nom du jeu&gt;.rmp.</summary>
    public static string? CheminDuRemappage(string racineRetroArch, string coeur, string rom)
    {
        var info = Path.Combine(racineRetroArch, "info", coeur + "_libretro.info");
        var nom = File.Exists(info) ? RetroArchConfigEdit.Lire(info, "corename") : null;
        return nom is { Length: > 0 } && nom.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? Path.Combine(racineRetroArch, "config", "remaps", nom, Path.GetFileNameWithoutExtension(rom) + ".rmp")
            : null;
    }

    /// <summary>Un bouton qui ne fait rien (le remappage de RetroArch ecrit -1).</summary>
    private const string Muet = "-1";

    /// <summary>Les boutons de facade en stick droit, en losange : X en haut, B en bas, Y a gauche, A a droite (RetroArch : 23 haut, 22 bas, 21 gauche, 20 droite).</summary>
    private static readonly (string Bouton, string Axe)[] BoutonsEnStickDroit = [("x", "23"), ("b", "22"), ("y", "21"), ("a", "20")];

    private static readonly (string Direction, string Axe)[] CroixEnStickDroit = [("up", "23"), ("down", "22"), ("left", "21"), ("right", "20")];

    private static readonly string[] BoutonsDuRetroPad = ["b", "y", "select", "start", "a", "x", "l", "r", "l2", "r2", "l3", "r3"];

    /// <summary>
    /// LA MANETTE D'EQUIPE (<see cref="MultiplayerGame.TeamRelay"/>) : le partage des entrees, chez chaque borne de la partie.
    /// RetroArch refuse un second joueur sur un port si l'un des deux ne partage pas ; 2 = OR pour les boutons, MAX pour les
    /// sticks. Le lanceur ne touche pas a ces cles.
    /// </summary>
    public static IReadOnlyDictionary<string, string> PartageDesPorts { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["netplay_share_digital"] = "2",
        ["netplay_share_analog"] = "2",
    };

    /// <summary>Les ports que la borne demande au netplay (<see cref="MultiplayerGame.SeatPorts"/>).</summary>
    public static IReadOnlyDictionary<string, string> Place(IReadOnlyCollection<int> ports)
    {
        var reglages = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i <= 8; i++)
        {
            reglages["netplay_request_device_p" + i] = ports.Contains(i) ? "true" : "false";
        }

        return reglages;
    }

    /// <summary>
    /// Le nom du shader qui ne montre que l'ecran de cette place (moniteurs cote a cote d'une borne d'origine) ou sa vue (ecran
    /// partage d'un jeu de salon), ou null pour un jeu a un seul ecran.
    /// </summary>
    public static string? ShaderDeLaPlace(MultiplayerGame jeu, int place, int joueurs = 2)
        => jeu.VueDeLaPlace(place, joueurs) is { } vue
            ? $"{DossierShaders}/{NomDeLaVue(vue)}"
            : jeu.Screens <= 1 ? null : $"{DossierShaders}/half-{jeu.EcranDeLaPlace(place)}-of-{jeu.Screens}";

    /// <summary>
    /// Les arguments du lanceur. <paramref name="netplay"/> est la partie netplay de la ligne,
    /// propre a l'hote ou a l'invite (<see cref="ArgumentsHote"/>, <see cref="ArgumentsInvite"/>).
    /// Null quand un nom n'est pas un nom (meme garde que le lancement a moteur impose). <paramref name="decor"/> : le jeu de
    /// decor qui porte les panneaux en jeu (<see cref="MultiplayerDecor"/>), ou null. <paramref name="clavierAuCoeur"/> : le RetroArch en
    /// place garde les raccourcis de la manette en « game focus » (<see cref="ClavierAuCoeurPossible"/>) ; sans lui, rien ne change.
    /// </summary>
    public static string? Arguments(string manettes, string systeme, string coeur, string rom, MultiplayerGame jeu, int place, IEnumerable<string> netplay,
        int joueurs = 2, string? decor = null, IReadOnlyDictionary<string, string>? reglagesDuLanceur = null, MultiplayerSucces succes = MultiplayerSucces.Coupes,
        bool clavierAuCoeur = false)
    {
        if (!CommandsController.NomDeLanceur(systeme) || !CommandsController.NomDeLanceur(coeur))
        {
            return null;
        }

        var morceaux = new List<string> { manettes, "-system", systeme, "-emulator", "libretro", "-core", coeur };
        morceaux.AddRange(ArgumentsDesSucces(succes));
        // Les notifications de RetroArch coupees pour la partie (11/11) : les messages de NelfePlay vont au bandeau de l'API
        morceaux.AddRange(RetroBat.Api.Infrastructure.NotificationsRetroArch.Arguments);
        morceaux.AddRange(ArgumentsDuTempsPartage);
        morceaux.AddRange(ArgumentsDuJeu(jeu));
        reglagesDuLanceur = AvecLesReglagesDuCoeur(coeur, reglagesDuLanceur, clavierAuCoeur);
        if (reglagesDuLanceur is { Count: > 0 })
        {
            if (ReglagesRetroArch(reglagesDuLanceur) is not { } reglages)
            {
                return null;
            }

            morceaux.AddRange(reglages);
        }

        if (ShaderDeLaPlace(jeu, place, joueurs) is { } shader)
        {
            // Un seul ecran, au format de la borne d'origine, sans habillage qui decalerait l'image. Une vue d'ecran partage
            // prend son propre format : « config » fait lire a RetroArch video_aspect_ratio, que l'API pose (le lanceur n'y
            // touche pas), sinon la moitie d'un Herzog Zwei s'etirait au 4/3.
            var format = jeu.VueDeLaPlace(place, joueurs) is null ? "4/3" : "config";
            morceaux.AddRange(["-shaderset", "none", "-shader", shader, "-ratio", format, "-bezel", "none"]);
        }
        else if (decor is not null && CommandsController.NomDeLanceur(decor) && decor != RetroBat.Api.Deck.DeckDecor.Nom)
        {
            // Les panneaux en jeu : le lanceur affiche notre decor et cale le jeu dans son trou (CDC Ecrans v1.0, 3.6). Jamais
            // le decor du PlayerDeck : pas de Deck en MULTIPLAYER (decision du user du 09/11, remplace H-D17).
            morceaux.AddRange(["-bezel", decor]);
        }

        morceaux.AddRange(netplay);
        morceaux.AddRange(ArgumentsDeLaPlace(jeu.PortsDeLaPlace(place)));
        morceaux.AddRange(["-rom", '"' + rom.Replace("\"", "") + '"']);
        return string.Join(' ', morceaux.Where(morceau => morceau.Length > 0));
    }

    /// <summary>
    /// LA PLACE EN ARGUMENTS DU LANCEUR (06/12, cause PROUVEE du « joueur 1 » de l'hote en place 2) : depuis le 03/11/2026 le lanceur RetroBat remet
    /// <c>netplay_request_device_p1..p16</c> a <c>false</c> quand l'option <c>netplay_device_layout</c> n'est pas donnee, ce qui efface la pose de
    /// <see cref="Place(IReadOnlyCollection{int})"/> faite avant lui. <c>custom_slot</c> + <c>netplay_custom_slot</c> (ports separes par « _ »,
    /// de 1 a 16) est le seul reglage qu'il applique tel quel, a l'hote comme a l'invite. Un lanceur d'avant le 03/11 ignore ces arguments : la pose
    /// du cfg continue de servir. Rien sans port valide. Pur.
    /// </summary>
    public static IReadOnlyList<string> ArgumentsDeLaPlace(IEnumerable<int> ports)
    {
        var valides = ports.Where(port => port is >= 1 and <= 16).Distinct().Order().ToList();
        return valides.Count == 0
            ? []
            : ["-netplay_device_layout", "custom_slot", "-netplay_custom_slot", string.Join('_', valides.Select(port => port.ToString(CultureInfo.InvariantCulture)))];
    }

    /// <summary>
    /// LES SUCCES RETROACHIEVEMENTS DE LA PARTIE (decision du user du 02/12, revise V24-24), en arguments du lanceur.
    /// <see cref="MultiplayerSucces.Coupes"/> : <c>-retroachievements 0</c>, comme avant (Adventure).
    /// <see cref="MultiplayerSucces.Hardcore"/> : le choix d'allumer RetroAchievements reste au joueur (ES), le mode hardcore est impose
    /// (<c>-retroachievements.hardcore 1</c>). <see cref="MultiplayerSucces.HorsHardcore"/> : le depart pret charge un etat, que le
    /// hardcore refuse ; il est coupe pour la partie, les succes tournent sans lui. Pur.
    /// </summary>
    internal static IReadOnlyList<string> ArgumentsDesSucces(MultiplayerSucces succes) => succes switch
    {
        MultiplayerSucces.Hardcore => ["-retroachievements.hardcore", "1"],
        MultiplayerSucces.HorsHardcore => ["-retroachievements.hardcore", "0"],
        _ => ["-retroachievements", "0"],
    };

    /// <summary>
    /// Le reglage de <c>retroarch.cfg</c> qui accompagne <see cref="ArgumentsDesSucces"/> (le lanceur ecrit le meme, ceci le pose aussi
    /// pour que le journal des reglages le rende a la fin de la partie, comme le reste), ou rien quand les succes sont coupes. Pur.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ReglagesDesSucces(MultiplayerSucces succes) => succes switch
    {
        MultiplayerSucces.Hardcore => new Dictionary<string, string>(StringComparer.Ordinal) { ["cheevos_hardcore_mode_enable"] = "true" },
        MultiplayerSucces.HorsHardcore => new Dictionary<string, string>(StringComparer.Ordinal) { ["cheevos_hardcore_mode_enable"] = "false" },
        _ => new Dictionary<string, string>(StringComparer.Ordinal),
    };

    /// <summary>
    /// L'etat des succes d'une partie que cette borne joue (decision du user du 02/12) : coupes pour Adventure ; sans depart pret
    /// charge (jeu de niveau Classique, salle CLASSIC, jeu NelfePlay sans etat pour ce contenu) : hardcore ; avec un depart pret :
    /// hors hardcore. Le spectateur, lui, garde <c>cheevos_enable=false</c> (<see cref="MultiplayerSpectateur"/>). Pur.
    /// </summary>
    public static MultiplayerSucces SuccesDeLaPartie(bool aventure, bool departPret)
        => aventure ? MultiplayerSucces.Coupes : departPret ? MultiplayerSucces.HorsHardcore : MultiplayerSucces.Hardcore;

    /// <summary>
    /// Ce qui pourrait alterer le temps d'une partie partagee, coupe le temps du lancement (retour du user du 22/10) : le
    /// retour arriere (que le lanceur allume d'office sur les coeurs qui le permettent), la sauvegarde et le chargement
    /// automatiques, l'execution anticipee et les trames preemptives ; l'avance rapide ramenee a la vitesse normale.
    /// Le lanceur lit ces paires en dernier, comme le reste de la ligne. Restent ses raccourcis de chargement d'etat : il les
    /// reecrit a chaque lancement et les retire des surcharges de RetroArch.
    ///
    /// JAMAIS DE CLE EN « -p » (vu le 23/10 : plus aucun netplay ne partait depuis la 1.9.83) : le lanceur prend tout argument
    /// qui commence par « -p » pour une manette (« -p1name »...). « -preemptive_frames » y devenait une manette fantome de
    /// joueur 0, sans identifiant, rangee avant celle du joueur 1, et la lecture des manettes cassait le lancement. Les trames
    /// preemptives restent coupees : le lanceur ne les allume qu'avec l'execution anticipee, que « -runahead 0 » coupe.
    /// </summary>
    internal static readonly IReadOnlyList<string> ArgumentsDuTempsPartage =
        ["-rewind", "0", "-autosave", "0", "-runahead", "0", "-fastforward_ratio", "1.000000"];

    /// <summary>
    /// LE CLAVIER DE DIABLO (12/12, retour du user du 11/12) : dans le havre, des lettres tapees dans la discussion ne
    /// s'affichaient pas et declenchaient des raccourcis de RetroArch (o coupe le son, h remet a zero, l et espace l'avance
    /// rapide...) : sans « game focus », RetroArch retire au coeur toute touche liee a un raccourci. Le coeur DevilutionX
    /// NelfePlay demande le clavier (RETRO_ENVIRONMENT_SET_KEYBOARD_CALLBACK) : <c>input_auto_game_focus = 2</c> (« si le coeur
    /// le demande ») donne tout le clavier au jeu pour cette partie (havre, aventures, MULTIPLAYER), Echap compris (le menu de
    /// Diablo). Le lanceur reecrit <c>input_auto_game_focus</c> a chaque lancement (LibRetroGenerator : 0, ou 1 avec l'option
    /// d'ES GameFocus) avant de copier les cles <c>retroarch.*</c> de sa ligne : la valeur ne vaut que pour cette partie. Les
    /// autres coeurs ne changent pas. Une cle deja posee par l'appelant est gardee.
    /// JAMAIS SANS <paramref name="clavierAuCoeur"/> (banc du 12/12) : en game focus, la 1.22.2 de l'amont ferme aussi les raccourcis
    /// de la manette (HOTKEY + START ne quitte plus, HOTKEY + B n'ouvre plus le menu) ; seuls les exes de
    /// <see cref="RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus"/> les gardent. Pur.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? AvecLesReglagesDuCoeur(string coeur, IReadOnlyDictionary<string, string>? reglages, bool clavierAuCoeur)
    {
        if (!clavierAuCoeur || !string.Equals(coeur, MultiplayerCoeursService.DevilutionxNelfePlay, StringComparison.Ordinal))
        {
            return reglages;
        }

        var tous = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (cle, valeur) in reglages ?? new Dictionary<string, string>())
        {
            tous[cle] = valeur;
        }

        tous.TryAdd(CleDuGameFocus, GameFocusSiLeCoeurLeDemande);
        return tous;
    }

    /// <summary>La cle du lanceur pour le « game focus » automatique de RetroArch.</summary>
    internal const string CleDuGameFocus = "retroarch.input_auto_game_focus";

    /// <summary>AUTO_GAME_FOCUS_DETECT de RetroArch (input/input_types.h) : game focus quand le coeur demande le clavier.</summary>
    internal const string GameFocusSiLeCoeurLeDemande = "2";

    /// <summary>
    /// Le RetroArch en place garde-t-il les raccourcis de la manette en game focus ? Marque <c>.nelfeplay/build.txt</c> ET empreinte de
    /// <c>retroarch.exe</c> dans <see cref="RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus"/> (meme
    /// verification que les portes du replay, empreinte relue seulement quand l'exe change). Faux sur la stable et a toute erreur.
    /// </summary>
    public static bool ClavierAuCoeurPossible(string? dossierRetroArch = null)
        => RetroBat.Api.Replay.Recording.ReplayRecorderService.RetroArchNelfePlayInstalle(dossierRetroArch,
            RetroBat.Api.Infrastructure.RetroArchNelfePlay.ExesQuiGardentLaManetteEnGameFocus);

    /// <summary>
    /// LES REGLAGES DE RETROARCH QUE LE LANCEUR N'ECRASE PAS (26/11, emulatorLauncher 1.0.0.3744 decompile) : il reecrit
    /// <c>savefile_directory</c>, <c>savestate_directory</c> et <c>savestate_auto_index</c> dans retroarch.cfg a chaque lancement, mais copie
    /// pour finir toute cle <c>retroarch.&lt;nom&gt;</c> de sa ligne de commande (lue en dernier) apres les siennes. Une paire
    /// <c>-retroarch.&lt;nom&gt; "valeur"</c> par reglage. La cle est un nom de lanceur ; la valeur, un nom ou un CHEMIN ABSOLU (le lanceur
    /// refuse « : » et « \ » dans un nom, pas dans un chemin entre guillemets) sans guillemet ni retour a la ligne ni « \ » final (il
    /// echapperait le guillemet fermant). Null : une cle ou une valeur refusee, le lancement ne part pas.
    /// </summary>
    internal static IReadOnlyList<string>? ReglagesRetroArch(IReadOnlyDictionary<string, string> reglages)
    {
        var morceaux = new List<string>();
        foreach (var (cle, valeur) in reglages.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!cle.StartsWith("retroarch.", StringComparison.Ordinal) || !CommandsController.NomDeLanceur(cle))
            {
                return null;
            }

            if (CommandsController.NomDeLanceur(valeur))
            {
                morceaux.Add("-" + cle);
                morceaux.Add(valeur);
            }
            else if (CheminPourLeLanceur(valeur))
            {
                morceaux.Add("-" + cle);
                morceaux.Add('"' + valeur + '"');
            }
            else
            {
                return null;
            }
        }

        return morceaux;
    }

    private static bool CheminPourLeLanceur(string valeur)
        => valeur.Length is > 3 and <= 240 && char.IsAsciiLetter(valeur[0]) && valeur[1] == ':' && valeur[2] == '\\'
           && valeur[^1] != '\\' && valeur[^1] != ' ' && !valeur.Any(c => c is '"' or '\r' or '\n' or '\0' or '%' or '<' or '>' or '|' or '*' or '?');

    /// <summary>
    /// Les reglages du jeu que le lanceur reecrirait sinon (<see cref="MultiplayerGame.LauncherOptions"/>), en paires
    /// « -cle valeur », dans l'ordre des cles. Une cle en « p » (une manette pour le lanceur) ou un nom douteux est ecarte.
    /// </summary>
    internal static IEnumerable<string> ArgumentsDuJeu(MultiplayerGame jeu)
    {
        foreach (var (cle, valeur) in (jeu.LauncherOptions ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (cle.StartsWith('p') || cle.StartsWith('P') || !CommandsController.NomDeLanceur(cle) || !CommandsController.NomDeLanceur(valeur))
            {
                continue;
            }

            yield return "-" + cle;
            yield return valeur;
        }
    }

    /// <summary>
    /// Les noms des manettes d'une ligne de lancement d'ES (« P1 Generic USB Joystick, P2 vJoy Device »), sans leur
    /// chemin ni leur identifiant ; « aucune » quand rien n'est repris : le lanceur range alors les manettes lui-meme.
    /// </summary>
    public static string NomsDesManettes(string manettes)
    {
        var noms = System.Text.RegularExpressions.Regex.Matches(manettes ?? string.Empty, @"-p(\d+)name ""([^""]*)""")
            .Select(m => "P" + m.Groups[1].Value + " " + m.Groups[2].Value)
            .ToList();
        return noms.Count == 0 ? "aucune (le lanceur range les manettes lui-meme)" : string.Join(", ", noms);
    }

    /// <summary>
    /// LA PORTE DE L'HOTE (31/10/2026) : RetroArch crashe des qu'un pair sans compression a negocie puis qu'un etat est envoye
    /// (pipe_trans, corrige en amont, pas dans la 1.22.2). Ses salles sont sur le lobby public et l'en-tete passe avant le mot de
    /// passe : les places au-dela des invites attendus restaient ouvertes a n'importe qui. RetroArch refuse le pair en trop
    /// avant toute negociation, par le relais aussi. Le spectateur cache est un client comme un autre.
    /// </summary>
    public static int ConnexionsDeLHote(int joueurs, bool spectateurCache) => Math.Max(1, joueurs - 1) + (spectateurCache ? 1 : 0);

    /// <summary>L'hote : ses reglages netplay passent tous en arguments, mots de passe compris.</summary>
    public static IReadOnlyList<string> ArgumentsHote(string pseudo, string motDePasseJoueur, string motDePasseSpectateur, string relais)
    {
        foreach (var valeur in new[] { pseudo, motDePasseJoueur, motDePasseSpectateur, relais })
        {
            Exiger(valeur);
        }

        return
        [
            "-netplay", "true",
            "-netplaymode", "host",
            "-netplay.nickname", pseudo,
            "-netplay.password", motDePasseJoueur,
            "-netplay.spectatepassword", motDePasseSpectateur,
            "-netplay.relay", relais,
            "-netplay.port", PortNetplay.ToString(CultureInfo.InvariantCulture),
            // Sans annonce publique, le relais ne rend jamais l'identifiant de session.
            "-netplay_public_announce", "true",
        ];
    }

    /// <summary>L'invite : la session de l'hote, et son propre pseudo.</summary>
    public static IReadOnlyList<string> ArgumentsInvite(string pseudo, MultiplayerSessionNetplay session)
    {
        foreach (var valeur in new[] { pseudo, session.Relay, session.Session, session.PlayerPassword })
        {
            Exiger(valeur);
        }

        return
        [
            "-netplay", "true",
            "-netplaymode", "client",
            "-netplayip", session.Relay,
            "-netplayport", (session.Port > 0 ? session.Port : PortNetplay).ToString(CultureInfo.InvariantCulture),
            "-netplaysession", session.Session,
            "-netplaypass", session.PlayerPassword,
            "-netplay.nickname", pseudo,
        ];
    }

    /// <summary>Le pseudo de lobby, alphanumerique ASCII (le protocole plafonne a 32 octets).</summary>
    public static string Pseudo(string pseudoJoueur, string jeton) => NetplaySettings.ComposerPseudo(pseudoJoueur, jeton);

    /// <summary>
    /// Une valeur passee au lanceur : non vide, sans espace ni guillemet, et sans tiret en tete (le
    /// lanceur la prendrait pour une cle). Les mots de passe et sessions qu'on fabrique y satisfont ;
    /// une valeur venue d'ailleurs qui n'y satisfait pas est refusee plutot que glissee.
    /// </summary>
    private static void Exiger(string valeur)
    {
        if (string.IsNullOrEmpty(valeur) || valeur[0] == '-' || valeur.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            throw new ArgumentException("valeur netplay refusee pour la ligne du lanceur");
        }
    }

    /// <summary>
    /// Le shader qui ne lit que l'ecran <paramref name="ecran"/> sur <paramref name="ecrans"/>, en slang
    /// (d3d11, vulkan, glcore) et en GLSL (pilote gl). Une seule passe, a la taille de l'affichage.
    /// </summary>
    public static IReadOnlyDictionary<string, string> FichiersDeShader(int ecran, int ecrans)
        => Fichiers($"half-{ecran}-of-{ecrans}", $"seul l'ecran {ecran} sur {ecrans}", 1.0 / ecrans, (ecran - 1) / (double)ecrans, 1, 0);

    /// <summary>Le nom du shader d'une vue : son rectangle en millieme de l'image (view-x-y-w-h).</summary>
    public static string NomDeLaVue(MultiplayerView vue)
    {
        static string Millieme(double fraction) => ((int)Math.Round(fraction * 1000)).ToString("0000", CultureInfo.InvariantCulture);
        return $"view-{Millieme(vue.X)}-{Millieme(vue.Y)}-{Millieme(vue.W)}-{Millieme(vue.H)}";
    }

    /// <summary>Le shader qui ne lit que le rectangle d'une vue (l'ecran partage d'un jeu de salon).</summary>
    public static IReadOnlyDictionary<string, string> FichiersDeLaVue(MultiplayerView vue)
        => Fichiers(NomDeLaVue(vue), "seule la vue " + NomDeLaVue(vue) + " de l'ecran partage", vue.W, vue.X, vue.H, vue.Y);

    /// <summary>Le format a donner a RetroArch (video_aspect_ratio) pour une vue, ecrit a la decimale anglaise.</summary>
    public static string FormatPourRetroArch(MultiplayerGame jeu, MultiplayerView vue)
        => jeu.FormatDeLaVue(vue).ToString("0.000000", CultureInfo.InvariantCulture);

    /// <summary>
    /// Le shader qui ne lit qu'un rectangle de l'image : largeur <paramref name="ex"/> a partir de <paramref name="ox"/>,
    /// hauteur <paramref name="ey"/> a partir de <paramref name="oy"/>, en fractions. Slang et GLSL, une passe.
    /// </summary>
    private static IReadOnlyDictionary<string, string> Fichiers(string nom, string quoi, double ex, double ox, double ey, double oy)
    {
        static string F(double v) => v.ToString("0.000000", CultureInfo.InvariantCulture);
        var (echelleX, decalageX, echelleY, decalageY) = (F(ex), F(ox), F(ey), F(oy));
        var slang = $$"""
            #version 450
            // NelfePlay MULTIPLAYER : {{quoi}}, celui de la place de cette borne.
            layout(push_constant) uniform Push
            {
               vec4 SourceSize;
               vec4 OriginalSize;
               vec4 OutputSize;
               uint FrameCount;
            } params;

            layout(std140, set = 0, binding = 0) uniform UBO
            {
               mat4 MVP;
            } global;

            #pragma stage vertex
            layout(location = 0) in vec4 Position;
            layout(location = 1) in vec2 TexCoord;
            layout(location = 0) out vec2 vTexCoord;

            void main()
            {
               gl_Position = global.MVP * Position;
               vTexCoord = vec2(TexCoord.x * {{echelleX}} + {{decalageX}}, TexCoord.y * {{echelleY}} + {{decalageY}});
            }

            #pragma stage fragment
            layout(location = 0) in vec2 vTexCoord;
            layout(location = 0) out vec4 FragColor;
            layout(set = 0, binding = 2) uniform sampler2D Source;

            void main()
            {
               FragColor = texture(Source, vTexCoord);
            }
            """;
        var glsl = $$"""
            // NelfePlay MULTIPLAYER : {{quoi}}, celui de la place de cette borne.
            #if defined(VERTEX)
            #if __VERSION__ >= 130
            #define COMPAT_VARYING out
            #define COMPAT_ATTRIBUTE in
            #else
            #define COMPAT_VARYING varying
            #define COMPAT_ATTRIBUTE attribute
            #endif
            COMPAT_ATTRIBUTE vec4 VertexCoord;
            COMPAT_ATTRIBUTE vec4 TexCoord;
            COMPAT_VARYING vec4 TEX0;
            uniform mat4 MVPMatrix;
            uniform vec2 TextureSize;
            uniform vec2 InputSize;
            void main()
            {
                gl_Position = MVPMatrix * VertexCoord;
                vec2 plein = InputSize / TextureSize;
                TEX0.xy = vec2(TexCoord.x * {{echelleX}} + plein.x * {{decalageX}}, TexCoord.y * {{echelleY}} + plein.y * {{decalageY}});
            }
            #elif defined(FRAGMENT)
            #if __VERSION__ >= 130
            #define COMPAT_VARYING in
            #define COMPAT_TEXTURE texture
            out vec4 FragColor;
            #else
            #define COMPAT_VARYING varying
            #define FragColor gl_FragColor
            #define COMPAT_TEXTURE texture2D
            #endif
            #ifdef GL_ES
            precision mediump float;
            #endif
            uniform sampler2D Texture;
            COMPAT_VARYING vec4 TEX0;
            void main()
            {
                FragColor = COMPAT_TEXTURE(Texture, TEX0.xy);
            }
            #endif
            """;
        return new Dictionary<string, string>
        {
            [nom + ".slang"] = slang + "\n",
            [nom + ".slangp"] = $"shaders = 1\nshader0 = {nom}.slang\nfilter_linear0 = false\nscale_type0 = viewport\nscale0 = 1.000000\n",
            [nom + ".glsl"] = glsl + "\n",
            [nom + ".glslp"] = $"shaders = 1\nshader0 = {nom}.glsl\nfilter_linear0 = false\nscale_type0 = viewport\nscale0 = 1.000000\n",
        };
    }
}

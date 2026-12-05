namespace RetroBat.Api.Multiplayer;

/// <summary>
/// La navigation du panneau MULTIPLAYER (CDC MULTIPLAYER v2.5, V24-04), comme celle du classement :
/// deux volets, un seul foyer, et la bordure qui est une porte.
///
/// Les onglets se rangent de droite a gauche pour suivre le geste : on entre depuis le menu d'ES par
/// ◄ sur WAITING FOR PLAYERS…, puis ◄ mene a WAITING FOR FRIENDS, puis a INVITE FRIENDS (le mur).
/// ► sur l'onglet de droite rend la main a ES. B rend aussi la main ; B MAINTENU quitte la gameroom
/// (V24-07) ; ▲▼ choisit une ligne ; A agit sur la ligne (inviter un ami).
///
/// LES GAMEROOMS D'AMIS (28/10) : FOR PLAYERS… est la gameroom publique, WAITING FOR FRIENDS une gameroom reservee aux
/// amis de son ouvreur ; passer de l'un a l'autre change de gameroom (le service s'en charge). X regle, chez l'ouvreur, le
/// nombre de joueurs attendus (<see cref="TailleSuivante"/>).
///
/// Pur : pas d'ecran, pas de reseau, pas d'horloge. C'est ce qui se teste.
/// </summary>
public sealed class MultiplayerPanelModel
{
    /// <summary>Les onglets, de gauche a droite a l'ecran. Toujours en anglais (V24-22).</summary>
    public enum Onglet
    {
        InviteFriends,
        WaitingForFriends,
        WaitingForPlayers,
        /// <summary>Le quatrieme onglet d'un jeu a heros (05/12) : seulement quand <see cref="AvecHeroes"/> ; jamais dans <see cref="Onglets"/>.</summary>
        Heroes,
    }

    /// <summary>L'index de l'onglet HEROES quand il existe : apres les trois onglets fixes.</summary>
    public const int IndexDesHeroes = 3;

    private bool _avecHeroes;

    /// <summary>
    /// HEROES (05/12) : le jeu a un univers de heros (catalogue Adventure, <c>"heroes": {"universe": ...}</c>) : un quatrieme onglet, a droite de MY ADVENTURES.
    /// Droite sur MY ADVENTURES y va ; droite sur HEROES (le dernier) rend la main. Sans heros, l'onglet n'existe pas et le modele revient a trois onglets.
    /// </summary>
    public bool AvecHeroes
    {
        get => _avecHeroes;
        set
        {
            _avecHeroes = value;
            if (!value && _onglet == IndexDesHeroes)
            {
                _onglet = Onglets.Count - 1;
                _ligne = -1;
            }
        }
    }

    /// <summary>L'index du dernier onglet : celui d'ou droite rend la main a ES.</summary>
    public int DernierIndex => _avecHeroes ? IndexDesHeroes : Onglets.Count - 1;

    public static readonly IReadOnlyList<Onglet> Onglets = [Onglet.InviteFriends, Onglet.WaitingForFriends, Onglet.WaitingForPlayers];

    /// <summary>
    /// Les titres, courts : les trois tiennent dans le panneau (retour du user du 22/10, « INVITE FRIENDS »
    /// sortait a gauche, verifie a l'apercu). Les deux onglets d'attente se lisent d'un trait :
    /// WAITING FOR FRIENDS | FOR PLAYERS….
    /// </summary>
    public static string Titre(Onglet onglet) => onglet switch
    {
        Onglet.InviteFriends => "INVITE",
        Onglet.WaitingForFriends => "WAITING FOR FRIENDS",
        Onglet.Heroes => "HEROES",
        _ => "FOR PLAYERS…",
    };

    public enum Foyer
    {
        Ferme,
        MenuEs,
        Panneau,
    }

    public enum Effet
    {
        Rien,
        PrendreLeFocus,
        RendreLeFocus,
        Fermer,
        ChargerLOnglet,
        AgirSurLaLigne,
        QuitterLaGameroom,
        /// <summary>R maintenu avec la main au panneau (04/12, un seul B ferme) : toutes les salles de la selection en attente.</summary>
        QuitterTouteLaSelection,
    }

    private int _onglet = Onglets.Count - 1;

    // L'onglet ou l'on entre depuis ES (◄) : FOR PLAYERS…, ou WAITING FOR FRIENDS quand on attend dans une gameroom d'amis.
    private int _porte = Onglets.Count - 1;

    // -1 : aucune ligne choisie, seul l'onglet est actif (retour du user du 22/10 : entrer dans le panneau surlignait le
    // premier joueur, qui n'etait pas toujours soi). Seul INVITE FRIENDS a des lignes a choisir, ▼ y prend la premiere.
    private int _ligne = -1;
    private int _lignes;

    // Le joueur a-t-il lui-meme navigue depuis l'ouverture (entree par sa manette, ◄ ou ►) ? L'entree automatique ne compte pas.
    // Sert a ne rien rejouer ni deplacer apres lui (defaut du 04/12 : premiere ouverture d'un jeu, onglets qui sautent).
    private bool _aNavigue;

    public bool ANavigue => _aNavigue;

    public Foyer Etat { get; private set; } = Foyer.Ferme;

    public Onglet OngletCourant => _onglet == IndexDesHeroes ? Onglet.Heroes : Onglets[_onglet];

    public int IndexOnglet => _onglet;

    /// <summary>
    /// ADVENTURE (04/12) : sans salle ni offre, l'onglet ADVENTURE (WaitingForFriends) est retire de la barre : jamais un onglet vide. Pose par le
    /// service a chaque composition ; la navigation le saute et l'index affiche se decale d'autant.
    /// </summary>
    public bool OngletDeSalleCache { get; set; }

    /// <summary>L'index de l'onglet courant dans la barre telle qu'elle s'affiche (l'onglet de salle cache ne compte pas).</summary>
    public int IndexAffiche => OngletDeSalleCache && _onglet > IndexDe(Onglet.WaitingForFriends) ? _onglet - 1 : _onglet;

    public int Ligne => _ligne;

    /// <summary>S'ouvre a cote du menu d'ES, sur WAITING FOR PLAYERS… : l'appui long vient de placer le joueur.</summary>
    public void Ouvrir()
    {
        Etat = Foyer.MenuEs;
        _onglet = Onglets.Count - 1;
        _porte = _onglet;
        _ligne = -1;
        _ligneTouchee = false;
        _aNavigue = false;
    }

    public void Fermer()
    {
        Etat = Foyer.Ferme;
        _ligne = -1;
    }

    /// <summary>
    /// L'appui long l'a place dans une gameroom d'amis (la sienne, ou celle d'un ami qui l'attend) : le panneau montre
    /// WAITING FOR FRIENDS, sans toucher au foyer.
    /// </summary>
    public void PlacerSurLOnglet(Onglet onglet)
    {
        _onglet = Math.Max(0, IndexDe(onglet));
        _porte = _onglet;
        _ligne = -1;
        _ligneTouchee = false;
    }

    /// <summary>
    /// Le placement TARDIF de l'ouverture (apres l'attente de la gameroom) : il ne deplace jamais un joueur qui a deja navigue ni un panneau
    /// ferme ; la porte est alors seule mise a jour. Rend vrai si l'onglet a ete deplace.
    /// </summary>
    public bool PlacerSiPasNavigue(Onglet onglet)
    {
        if (_aNavigue || Etat == Foyer.Ferme)
        {
            PoserLaPorte(onglet);
            return false;
        }

        PlacerSurLOnglet(onglet);
        return true;
    }

    /// <summary>
    /// L'ENTREE AUTOMATIQUE (le « gauche » joue par l'API quand le joueur n'a pas bouge) : elle n'entre que depuis le menu d'ES, et ne joue JAMAIS
    /// un gauche de plus si le joueur est deja entre (verification et geste sous le meme verrou, defaut du 04/12). Elle ne compte pas comme navigation.
    /// </summary>
    public Effet EntrerAutomatiquement()
    {
        if (Etat != Foyer.MenuEs || _aNavigue)
        {
            return Effet.Rien;
        }

        var effet = Gauche();
        _aNavigue = false;
        return effet;
    }

    /// <summary>L'onglet ou ◄ fera entrer depuis ES : celui de la gameroom ou le joueur attend (28/10).</summary>
    public void PoserLaPorte(Onglet onglet) => _porte = Math.Max(0, IndexDe(onglet));

    private static int IndexDe(Onglet onglet)
    {
        if (onglet == Onglet.Heroes)
        {
            return IndexDesHeroes;
        }

        for (var i = 0; i < Onglets.Count; i++)
        {
            if (Onglets[i] == onglet)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// LA TOUCHE X DE FOR FRIENDS (28/10) : le nombre de joueurs attendus passe au suivant, puis revient a ceux qui sont deja
    /// la (deux au moins) apres le maximum du jeu. Pur.
    /// </summary>
    public static int TailleSuivante(int actuelle, int presents, int maxDuJeu)
        => actuelle >= maxDuJeu ? Math.Min(maxDuJeu, Math.Max(2, presents)) : Math.Max(actuelle + 1, Math.Max(2, presents));

    /// <summary>
    /// ADVENTURE (27/11) : l'onglet NEW ADVENTURE est une LISTE d'aventures qu'on choisit (▲▼ puis A), comme INVITE l'est pour les amis. Posee par le
    /// service pour un jeu de la collection Adventure ; faux partout ailleurs (FOR PLAYERS n'a pas de ligne a choisir).
    /// </summary>
    public bool ListeDAventures { get; set; }

    // Le joueur a-t-il touche aux lignes (▲▼) depuis son arrivee sur l'onglet ? Une ligne par defaut (la premiere invitation) ne revient alors plus.
    private bool _ligneTouchee;

    /// <summary>
    /// INVITATIONS (04/12) : une invitation en tete de MY ADVENTURES est deja la ligne choisie quand le joueur arrive sur l'onglet (A la rejoint), tant
    /// qu'il n'a pas touche aux lignes. Sans effet sur un onglet sans ligne a choisir.
    /// </summary>
    public void PreselectionnerLaLigne(int ligne)
    {
        if (!_ligneTouchee && _ligne < 0 && LignesAChoisir && ligne >= 0 && ligne < _lignes)
        {
            _ligne = ligne;
        }
    }

    private bool LignesAChoisir => Etat == Foyer.Panneau && LigneChoisissable;

    private bool LigneChoisissable => OngletCourant == Onglet.InviteFriends || OngletCourant == Onglet.Heroes || (ListeDAventures && OngletCourant == Onglet.WaitingForPlayers);

    /// <summary>Le nombre de lignes de l'onglet courant, pour borner ▲▼.</summary>
    public void PoserLesLignes(int nombre)
    {
        _lignes = Math.Max(0, nombre);
        _ligne = !LigneChoisissable || _lignes == 0 ? -1 : Math.Clamp(_ligne, -1, _lignes - 1);
    }

    public Effet Gauche()
    {
        switch (Etat)
        {
            case Foyer.MenuEs:
                // Depuis le menu d'ES : on entre chez nous, par la porte (l'onglet de la gameroom ou l'on attend).
                Etat = Foyer.Panneau;
                _onglet = _porte;
                _ligne = -1;
                _ligneTouchee = false;
                _aNavigue = true;
                return Effet.PrendreLeFocus;
            case Foyer.Panneau when _onglet > (OngletDeSalleCache && _onglet - 1 == IndexDe(Onglet.WaitingForFriends) ? 1 : 0):
                _onglet -= OngletDeSalleCache && _onglet - 1 == IndexDe(Onglet.WaitingForFriends) ? 2 : 1;
                _ligne = -1;
                _ligneTouchee = false;
                _aNavigue = true;
                return Effet.ChargerLOnglet;
            default:
                return Effet.Rien;   // le mur : ES ne reboucle pas non plus
        }
    }

    public Effet Droite()
    {
        if (Etat != Foyer.Panneau)
        {
            return Effet.Rien;
        }

        _aNavigue = true;
        if (_onglet == DernierIndex)
        {
            // DROITE sur le dernier onglet (retour du user, 04/12) : la main revient a ES, le panneau RESTE OUVERT (gauche y revient).
            Etat = Foyer.MenuEs;
            return Effet.RendreLeFocus;
        }

        _onglet += OngletDeSalleCache && _onglet + 1 == IndexDe(Onglet.WaitingForFriends) ? 2 : 1;
        _ligne = -1;
        _ligneTouchee = false;
        return Effet.ChargerLOnglet;
    }

    /// <summary>▲ : remonte d'une ligne, jusqu'a l'onglet seul (aucune ligne).</summary>
    public Effet Haut()
    {
        if (!LignesAChoisir || _ligne < 0)
        {
            return Effet.Rien;
        }

        _ligne--;
        _ligneTouchee = true;
        return Effet.ChargerLOnglet;
    }

    public Effet Bas()
    {
        if (!LignesAChoisir || _ligne >= _lignes - 1)
        {
            return Effet.Rien;
        }

        _ligne++;
        _ligneTouchee = true;
        return Effet.ChargerLOnglet;
    }

    /// <summary>A : agir sur la ligne. Seul INVITE FRIENDS a une action ; ailleurs, rien.</summary>
    public Effet Valider()
        => LignesAChoisir && _lignes > 0 && _ligne >= 0 ? Effet.AgirSurLaLigne : Effet.Rien;

    /// <summary>B relache : « BACK » veut dire la meme chose partout. Depuis le menu d'ES, ferme le panneau.</summary>
    public Effet Annuler()
    {
        switch (Etat)
        {
            case Foyer.Panneau:
            case Foyer.MenuEs:
                // UN SEUL B FERME (04/12) : avec la main, le panneau se ferme et la rend a ES d'un coup (le B est deja relache,
                // ES ne le voit pas). Fermer le panneau veut dire attendre depuis « Votre selection » (V24-09).
                Fermer();
                return Effet.Fermer;
            default:
                return Effet.Rien;
        }
    }

    /// <summary>
    /// Une autre fenetre est passee devant, ou plus rien n'arrive : le panneau RESTE a l'ecran (on y attend un
    /// joueur) et rend seulement la main a ES. Rend vrai si le foyer a change.
    /// </summary>
    public bool RendreLaMain()
    {
        if (Etat != Foyer.Panneau)
        {
            return false;
        }

        Etat = Foyer.MenuEs;
        return true;
    }

    /// <summary>
    /// B maintenu : avec la main au panneau, le joueur quitte la gameroom du jeu affiche. Panneau seulement affiche (ES a la
    /// main) : comme un B court, il se ferme. Tout quitter est a R (<see cref="ToutQuitterMaintenu"/>, 04/12).
    /// </summary>
    public Effet AnnulerMaintenu()
    {
        switch (Etat)
        {
            case Foyer.Panneau:
                Fermer();
                return Effet.QuitterLaGameroom;
            case Foyer.MenuEs:
                Fermer();
                return Effet.Fermer;
            default:
                return Effet.Rien;
        }
    }

    /// <summary>R maintenu, avec la main au panneau seulement : quitter toutes les salles de la selection (decision du user du 04/12).</summary>
    public Effet ToutQuitterMaintenu()
    {
        if (Etat != Foyer.Panneau)
        {
            return Effet.Rien;
        }

        Fermer();
        return Effet.QuitterTouteLaSelection;
    }
}

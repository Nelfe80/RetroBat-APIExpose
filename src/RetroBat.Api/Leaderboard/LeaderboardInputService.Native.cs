using System.Text.Json.Nodes;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Leaderboard;

public sealed partial class LeaderboardInputService
{
    private readonly NativeCabinetButtons _nativeCabinetButtons = new();

    internal sealed class NativeCabinetButtons
    {
        private readonly HashSet<(int? Device, string? Button)> _pressedInEs = [];

        internal bool Consume(bool reserved, bool pressed, int? device, string? button)
        {
            // SDL and the ES journal can deliver release on opposite sides of a close.
            // Only a new physical press can start a gesture in the replacement window.
            lock (_pressedInEs)
            {
                var key = (device, button);
                if (!pressed) return _pressedInEs.Remove(key) || reserved;
                if (reserved) _pressedInEs.Add(key);
                else _pressedInEs.Remove(key);
                return reserved;
            }
        }
    }

    private void FoyerDuRepli(bool pris)
    {
        if (_multiplayer?.NoterLeFoyerDuBilan(pris) == true || pris) return;
        // Windows refused the old pane; do not route an ES menu button to its business action.
        if (_multiplayer is { PanneauAffiche: true } multi) multi.RendreLeFoyerNatif();
        else if (_panneauDesDefis is { Ouvert: true } defis) defis.RendreLeFoyerNatif();
        else if (_modele.Etat == LeaderboardPanelModel.Foyer.Panneau) { _modele.RendreLaMain(); Rafraichir(); }
    }

    private void FoyerNatif(bool dansLePanneau)
    {
        // L'appui long d'ouverture appartient encore au menu. Le prochain relâchement
        // physique ne doit jamais activer une deuxième fois la ligne choisie dans ES.
        _validerDepuis = null;
        _appuiDebut = null;
        _entrerA = null;
        var current = _overlay.NativeCurrentPanel;
        if (current is null) return;
        switch (current.Id)
        {
            case "nelfe-multiplayer" or "nelfe-adventure" when _multiplayer is { PanneauAffiche: true } multi:
                if (dansLePanneau && multi.AttendQuOnEntre) multi.Direction("left");
                else if (!dansLePanneau) multi.RendreLeFoyerNatif();
                break;
            case "nelfe-challenges" when _panneauDesDefis is { Ouvert: true } defis:
                if (dansLePanneau && defis.AttendQuOnEntre) defis.Direction("left");
                else if (!dansLePanneau) defis.RendreLeFoyerNatif();
                break;
            case "nelfe-ranking" when _modele.Etat != LeaderboardPanelModel.Foyer.Ferme:
                if (dansLePanneau && _modele.Etat == LeaderboardPanelModel.Foyer.MenuEs) Direction("left");
                else if (!dansLePanneau) { _modele.RendreLaMain(); Rafraichir(); }
                break;
        }
    }

    private void FermerLeModeleNatif()
    {
        _validerDepuis = null;
        _appuiDebut = null;
        _entrerA = null;
        if (_multiplayer is { PanneauAffiche: true } multi) multi.PerdreLePanneauNatif();
        else if (_panneauDesDefis is { Ouvert: true } defis) defis.Fermer();
        else if (_modele.Etat != LeaderboardPanelModel.Foyer.Ferme) Fermer();
    }

    internal static bool GesteDuPanneauCourant(EsPresentationEvent ev, NativePanelView? view)
    {
        if (view?.Actions is not JsonArray actions) return false;
        string button;
        string gesture;
        if (ev.Name == "panel-input" && ev.Args is [var panel, var target, var binding, "press" or "hold", _]
            && panel == view.Id && target == view.FocusId)
        {
            button = binding;
            gesture = ev.Args[3];
        }
        else if (ev.Name == "panel-action" && ev.Args is [var owner, var row, _] && owner == view.Id && row == view.FocusId)
        {
            button = "accept";
            gesture = "press";
        }
        else return false;
        return actions.Any(action => (string?)action?["button"] == button && (string?)action?["gesture"] == gesture);
    }

    private void EntreeNative(EsPresentationEvent e)
    {
        var visible = _overlay.NativeCurrentPanel;
        if (!GesteDuPanneauCourant(e, visible)) return;
        var button = e.Name == "panel-action" ? "accept" : e.Args[2];
        var hold = e.Name == "panel-input" && e.Args[3] == "hold";
        var direction = button is "up" or "down" or "left" or "right";
        // Un événement peut avoir franchi le réseau pendant un tri, un changement de salle ou
        // une nouvelle invitation. Revalider la cible auprès du même modèle qui exécutera l'action.
        if (visible!.Id is "nelfe-multiplayer" or "nelfe-adventure" && _multiplayer is { PanneauAffiche: true } multi)
        {
            multi.AvecLePanneauNatif(model =>
            {
                if (!GesteDuPanneauCourant(e, NativePanelViews.Multiplayer(model))) return;
                if (direction && !hold) multi.Direction(button);
                else switch (button)
                {
                    case "accept": multi.ValiderNatif(hold); break;
                    case "back": multi.AnnulerNatif(hold); break;
                    case "x" when !hold: multi.Joueurs(); break;
                    case "y": multi.VocalNatif(hold); break;
                    case "pageup" when !hold: multi.ChangerLeMode(); break;
                }
            });
        }
        else if (visible.Id == "nelfe-challenges" && !hold && _panneauDesDefis is { Ouvert: true } defis)
        {
            defis.AvecLePanneauNatif(model =>
            {
                if (!GesteDuPanneauCourant(e, NativePanelViews.Challenges(model))) return;
                if (direction) defis.Direction(button);
                else switch (button)
                {
                    case "accept": defis.Valider(true); break;
                    case "back":
                        if (model.Selecteur is not null) defis.Annuler(true);
                        else defis.Fermer();
                        break;
                    case "x": defis.X(); break;
                    case "y": defis.Defier(); break;
                    case "pageup": defis.GroupePrecedent(); break;
                    case "pagedown": defis.GroupeSuivant(); break;
                }
            });
        }
        else if (visible.Id == "nelfe-ranking" && !hold && _modele.Etat == LeaderboardPanelModel.Foyer.Panneau)
        {
            lock (_gate)
            {
                if (!GesteDuPanneauCourant(e, NativePanelViews.Build(Composer(), null, null))) return;
                if (direction) { Direction(button); return; }
                var action = button switch
                {
                    "accept" => EntreePanneau.Agir, "back" => EntreePanneau.Annuler, "x" => EntreePanneau.Suivre,
                    "y" => EntreePanneau.Defier, "pageup" => EntreePanneau.PageHaut, "pagedown" => EntreePanneau.PageBas,
                    _ => (EntreePanneau?)null
                };
                if (action is { } a) Appliquer(_modele.Entree(a));
            }
        }
    }
}

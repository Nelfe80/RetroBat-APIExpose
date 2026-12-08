using RetroBat.Api.Leaderboard;

namespace RetroBat.Api.Multiplayer;

public sealed partial class MultiplayerPanelService
{
    private EsReturnedGame? _nativeResultGame;
    private bool _nativeRematchConfirmation;

    private void OnNativeResultAction(EsReturnedGame expected, string action)
    {
        lock (_verrou)
        {
            if (_mode != Mode.Resultat || _nativeResultGame != expected) return;
            if (action == "prepare-rematch" && !_nativeRematchConfirmation)
            {
                _nativeRematchConfirmation = true;
            }
            else if ((action == "rematch" && _nativeRematchConfirmation) || action is "dismiss" or "lost")
            {
                _nativeResultGame = null;
                if (action == "lost") _raisonDeFermeture = "lost";
            }
            else return;
        }

        if (action == "prepare-rematch") Rafraichir();
        else if (action == "rematch") _ = RejouerAsync();
        else Fermer(false);
    }
}

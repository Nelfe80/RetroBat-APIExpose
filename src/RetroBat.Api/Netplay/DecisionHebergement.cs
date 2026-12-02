namespace RetroBat.Api.Netplay;

/// <summary>
/// LOT 2b (02/12/2026, decisions du user) : QUAND UN LANCEMENT DEVIENT-IL UNE SESSION D'HOTE NETPLAY, spectateurs autorises ?
///
/// Une decision PURE, sans fichier ni reseau : le service qui l'applique (<see cref="HebergementAutomatiqueService"/>) rassemble
/// les faits, cette classe dit oui ou pourquoi non. v1 : toute partie World Scoring et tout defi, sous les cinq coeurs prouves
/// en netplay (FBNeo, fceumm, Genesis Plus GX, snes9x, mGBA) ; les coeurs <c>*_ghosts</c> (MASS RUN, TRAINING) sont exclus ;
/// tout le reste se lance comme avant, sans message au joueur.
/// </summary>
public static class DecisionHebergement
{
    /// <summary>
    /// Les coeurs prouves en netplay (ceux du MULTIPLAYER), noms COURTS de la ligne de lancement d'ES. Comparaison exacte : un
    /// coeur voisin (genesis_plus_gx_nelfelink, mgba_splitscreen, fbneo_ghosts...) n'est PAS admis ici, il a son propre hebergement
    /// (MULTIPLAYER, Adventure) ou n'en a pas (fantomes).
    /// </summary>
    public static readonly IReadOnlySet<string> CoeursAdmis = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "fbneo", "fceumm", "genesis_plus_gx", "snes9x", "mgba",
    };

    /// <summary>Le verdict : <see cref="Raison.Oui"/> heberge, tout le reste lance comme avant.</summary>
    public enum Raison
    {
        Oui,
        /// <summary>L'option d'ES « lancer en hote netplay » est coupee par le joueur.</summary>
        OptionEteinte,
        /// <summary>Partie du joueur hors collection World Scoring et hors defi : l'hote netplay couperait rembobinage et sauvegardes automatiques.</summary>
        PartieDuJoueur,
        /// <summary>Concours en direct : sa propre diffusion, jamais doublee.</summary>
        Concours,
        /// <summary>Le lancement porte deja un mode netplay (« Diffuser en live », defi LIVE, MULTIPLAYER, Adventure, invite, spectateur).</summary>
        DejaEnNetplay,
        /// <summary>MAME autonome, PPSSPP... : le lanceur n'a pas de netplay libretro.</summary>
        EmulateurNonLibretro,
        /// <summary>Coeur a fantomes : l'etat serialise ne porte pas les fantomes, jamais essaye en netplay.</summary>
        CoeurAFantomes,
        /// <summary>Coeur hors des cinq prouves.</summary>
        CoeurHorsListe,
        /// <summary>Borne non appairee : personne a qui rapporter la session.</summary>
        MachineNonAppairee,
        /// <summary>Le joueur a choisi sur le site « personne ne regarde mes parties ».</summary>
        SpectateursRefuses,
    }

    /// <summary>Qui peut regarder (reglage du site, valeurs de <c>join</c> de l'annonce : « everyone », « followed », « none »).</summary>
    public enum Spectateurs
    {
        Tous,
        Suivis,
        Personne,
    }

    /// <summary>Lit le reglage du site ; absent ou inconnu : tout le monde (decision du user).</summary>
    public static Spectateurs LireSpectateurs(string? valeur)
        => valeur?.Trim().ToLowerInvariant() switch
        {
            "none" or "nobody" or "personne" => Spectateurs.Personne,
            "followed" or "follows" or "suivis" => Spectateurs.Suivis,
            _ => Spectateurs.Tous,
        };

    /// <param name="OptionAllumee">Option d'ES <c>global.apiexpose.netplay.host_auto</c>.</param>
    /// <param name="OriginePartie">Le verdict de <c>PartieNelfePlayService.Prevoir</c> : null = partie du joueur, sinon l'origine (collection, defi, speedrun, site, api, concours).</param>
    /// <param name="Emulateur">Emulateur resolu (« libretro »).</param>
    /// <param name="Coeur">Coeur resolu, nom court.</param>
    /// <param name="NetplayDejaDemande">Un mode netplay est deja pose pour ce lancement (cle d'ES, ou argument de la ligne du lanceur).</param>
    /// <param name="MachineAppairee">Un compte NelfePlay est lie a la borne.</param>
    /// <param name="Spectateurs">Reglage des spectateurs lu du site.</param>
    public sealed record Entree(
        bool OptionAllumee,
        string? OriginePartie,
        string? Emulateur,
        string? Coeur,
        bool NetplayDejaDemande,
        bool MachineAppairee,
        Spectateurs Spectateurs = Spectateurs.Tous);

    /// <summary>L'ordre des refus est celui du journal : le premier qui s'applique est le seul dit.</summary>
    public static Raison Decider(Entree e)
    {
        if (!e.OptionAllumee) return Raison.OptionEteinte;
        if (e.NetplayDejaDemande) return Raison.DejaEnNetplay;
        if (string.IsNullOrWhiteSpace(e.OriginePartie)) return Raison.PartieDuJoueur;
        if (string.Equals(e.OriginePartie, "concours", StringComparison.OrdinalIgnoreCase)) return Raison.Concours;
        if (!string.Equals(e.Emulateur, "libretro", StringComparison.OrdinalIgnoreCase)) return Raison.EmulateurNonLibretro;
        var coeur = (e.Coeur ?? "").Trim();
        if (coeur.EndsWith("_ghosts", StringComparison.OrdinalIgnoreCase)) return Raison.CoeurAFantomes;
        if (!CoeursAdmis.Contains(coeur)) return Raison.CoeurHorsListe;
        if (!e.MachineAppairee) return Raison.MachineNonAppairee;
        if (e.Spectateurs == Spectateurs.Personne) return Raison.SpectateursRefuses;
        return Raison.Oui;
    }

    /// <summary>
    /// Ce que porte la ligne d'un lancement direct : emulateur, coeur, et un mode netplay deja demande. Pur. La ligne est celle de
    /// <c>emulatorLauncher</c> (« -system fbneo -emulator libretro -core fbneo -rom "..." -netplaymode host »).
    /// </summary>
    public static (string Emulateur, string Coeur, bool Netplay) LireLesArguments(string? arguments)
    {
        var morceaux = Decouper(arguments ?? "");
        string Valeur(string option)
        {
            for (var i = 0; i < morceaux.Count - 1; i++)
                if (string.Equals(morceaux[i], option, StringComparison.OrdinalIgnoreCase)) return morceaux[i + 1];
            return "";
        }

        var netplay = morceaux.Any(m => m.Equals("-netplaymode", StringComparison.OrdinalIgnoreCase)
                                        || m.Equals("-netplayip", StringComparison.OrdinalIgnoreCase)
                                        || m.Equals("-netplaysession", StringComparison.OrdinalIgnoreCase));
        return (Valeur("-emulator"), Valeur("-core"), netplay);
    }

    private static List<string> Decouper(string texte)
    {
        var morceaux = new List<string>();
        var courant = new System.Text.StringBuilder();
        var guillemets = false;
        foreach (var c in texte)
        {
            if (c == '"') { guillemets = !guillemets; continue; }
            if (char.IsWhiteSpace(c) && !guillemets)
            {
                if (courant.Length > 0) { morceaux.Add(courant.ToString()); courant.Clear(); }
                continue;
            }
            courant.Append(c);
        }
        if (courant.Length > 0) morceaux.Add(courant.ToString());
        return morceaux;
    }
}

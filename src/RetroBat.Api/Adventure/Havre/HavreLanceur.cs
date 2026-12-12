using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.Netplay;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>
/// LE LANCEMENT DU HAVRE (05/12) : le jeu seul, sans salle ni netplay, par le meme lanceur que les parties MULTIPLAYER (<see cref="NetplayLaunch.DemarrerDirectement"/>).
/// Le coeur est celui du catalogue, avec les options du havre (<see cref="OptionsDuHavre"/>) ; les sauvegardes de RetroArch vont dans le dossier du havre
/// (jamais celles du joueur) ; les reglages poses dans la configuration de RetroArch sont rendus a la sortie du jeu.
/// </summary>
public sealed class HavreLanceur : IHavreLanceur
{
    private readonly ILogger _journal;

    public HavreLanceur(ILogger<HavreLanceur> journal) => _journal = journal;

    private static string RacineRetroArch => Path.Combine(RetroBatPaths.RetroBatRoot, "emulators", "retroarch");

    private static string OptionsDesCoeurs => Path.Combine(RacineRetroArch, "retroarch-core-options.cfg");

    private static string ConfigRetroArch => Path.Combine(RacineRetroArch, "retroarch.cfg");

    private static string JournalDeRestitution => Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "haven-lancement.json");

    /// <summary>
    /// Les options du coeur pour le havre : celles du catalogue, puis le mode havre (<c>devilutionx_nelfeplay_mode=haven</c>, CONTRAT.md), sans reseau et sans
    /// sauvegarde de groupe. Pur.
    /// </summary>
    public static IReadOnlyDictionary<string, string> OptionsDuHavre(IReadOnlyDictionary<string, string> duCatalogue)
    {
        var options = new Dictionary<string, string>(duCatalogue, StringComparer.Ordinal)
        {
            ["devilutionx_nelfeplay_mode"] = "haven",
            ["devilutionx_nelfeplay_netplay"] = "disabled",
            ["devilutionx_nelfeplay_adventure"] = "off",
            ["devilutionx_nelfeplay_checkpoint"] = "none",
            ["devilutionx_nelfeplay_recording"] = "off",
        };
        return options;
    }

    public Task<IHavreSession?> LancerAsync(HavreLancement lancement, CancellationToken ct)
    {
        var jeu = lancement.Jeu;
        var systeme = MultiplayerCollectionSyncService.SystemeDuLancement(jeu.Game.System, NetplayHostService.SystemeDuChemin(jeu.Path, RetroBatPaths.RomsRoot));
        var coeur = jeu.Core?.Core ?? string.Empty;
        var choix = EsManettes.PourLancer(_journal);
        var manettes = EsManettes.VirtuellesEnDernier(choix.Arguments);
        var reglagesDuLanceur = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["retroarch.savefile_directory"] = lancement.Chemins.DossierDeSauvegardes,
            ["retroarch.sort_savefiles_enable"] = "false",
            ["retroarch.sort_savefiles_by_content_enable"] = "false",
        };
        // Le clavier au jeu (discussion du havre, 12/12) seulement sous un RetroArch qui garde les raccourcis de la manette.
        var arguments = MultiplayerLaunchPlan.Arguments(manettes, systeme, coeur, jeu.Fichier, jeu.Game, 1, [], 1, null, reglagesDuLanceur, MultiplayerSucces.Coupes,
            MultiplayerLaunchPlan.ClavierAuCoeurPossible());
        if (arguments is null)
        {
            _journal.LogWarning("HAVRE : lancement refuse (systeme « {Systeme} », coeur « {Coeur} »)", systeme, coeur);
            return Task.FromResult<IHavreSession?>(null);
        }

        try
        {
            RetroArchConfigEdit.RendreLeJournal(JournalDeRestitution);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.LogWarning(ex, "HAVRE : reglages d'un havre precedent non rendus");
        }

        var optionsAvant = RetroArchConfigEdit.Poser(OptionsDesCoeurs, OptionsDuHavre(MultiplayerLaunchPlan.OptionsDuCoeur(jeu.Core, 1, 1)));
        var configAvant = RetroArchConfigEdit.Poser(ConfigRetroArch, new Dictionary<string, string>(MultiplayerLaunchPlan.ReglagesDesSucces(MultiplayerSucces.Coupes), StringComparer.Ordinal)
        {
            ["savefile_directory"] = lancement.Chemins.DossierDeSauvegardes,
        });
        var aRendre = new Dictionary<string, Dictionary<string, string?>>(StringComparer.OrdinalIgnoreCase) { [OptionsDesCoeurs] = optionsAvant, [ConfigRetroArch] = configAvant };
        RetroArchConfigEdit.Noter(JournalDeRestitution, aRendre);
        var processus = NetplayLaunch.DemarrerDirectement(arguments, _journal);
        if (processus is null)
        {
            Rendre(aRendre);
            return Task.FromResult<IHavreSession?>(null);
        }

        _journal.LogInformation("HAVRE : {Jeu} lance en mode havre, coeur {Coeur}", jeu.Game.Id, coeur);
        return Task.FromResult<IHavreSession?>(new Session(processus, () => Rendre(aRendre)));
    }

    private void Rendre(Dictionary<string, Dictionary<string, string?>> aRendre)
    {
        foreach (var (fichier, avant) in aRendre)
        {
            try
            {
                RetroArchConfigEdit.Rendre(fichier, avant);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journal.LogWarning(ex, "HAVRE : reglages de {Fichier} non rendus", Path.GetFileName(fichier));
                return;
            }
        }

        try
        {
            File.Delete(JournalDeRestitution);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class Session : IHavreSession
    {
        private readonly Process _processus;

        public Session(Process processus, Action aLaSortie)
        {
            _processus = processus;
            Sortie = Task.Run(async () =>
            {
                try
                {
                    // Trois attentes concurrentes sur le meme Process (notifications, fiche -gameinfo, ici) : l'evenement Exited a pu se perdre (10/12,
                    // la sortie du havre ne se terminait jamais). On relit donc HasExited chaque seconde, l'attente asynchrone n'est qu'un reveil.
                    var attente = processus.WaitForExitAsync();
                    while (!attente.IsCompleted && !processus.HasExited)
                    {
                        await Task.WhenAny(attente, Task.Delay(1000)).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    try
                    {
                        aLaSortie();
                    }
                    catch (Exception)
                    {
                        // rendre les reglages ne doit jamais empecher le havre de finir
                    }
                }
            });
        }

        public bool ProcessusTermine
        {
            get
            {
                try
                {
                    return _processus.HasExited;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return true;
                }
            }
        }

        public Task Sortie { get; }

        public void DemanderLaFermeture()
            => _ = Task.Run(async () =>
            {
                // RetroArch n'entend QUIT (commande reseau, port 55355) qu'une fois charge : on insiste, puis la force apres 30 s.
                for (var essai = 0; essai < 30 && !Sortie.IsCompleted; essai++)
                {
                    try
                    {
                        await RetroArchInvite.FermerAsync().ConfigureAwait(false);
                    }
                    catch (System.Net.Sockets.SocketException)
                    {
                    }

                    await Task.WhenAny(Sortie, Task.Delay(1000)).ConfigureAwait(false);
                }

                try
                {
                    if (!Sortie.IsCompleted && !_processus.HasExited)
                    {
                        _processus.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
            });
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace RetroBat.Api.Netplay;

/// <summary>
/// LA PARTIE DE L'INVITE, VUE DE SA CONNEXION AU RELAIS (2026-10-02).
///
/// LE MOT DE PASSE. Un client RetroArch ne lit pas son mot de passe dans sa configuration : des que
/// l'hote en exige un, il ouvre la saisie « Enter netplay server password » et envoie ce qu'on y
/// tape (netplay_frontend.c, RetroArch 1.22.2). `netplay_password` ne sert qu'a l'hote, pour
/// verifier. Sans saisie, l'hote coupe, et le client affiche « Failed to receive nickname from
/// host ». La borne tape donc le mot de passe a la place du joueur : des caracteres postes a la
/// fenetre de RetroArch (WM_CHAR), puis Entree. RetroArch ne journalise pas l'ouverture de la
/// saisie ; on la deduit de sa connexion au relais, et on tape plusieurs fois. C'est sans danger :
/// hors saisie, RetroArch ignore un caractere qui ne vient pas d'une touche (code RETROK_UNKNOWN),
/// et un message poste n'est pas une touche vue par DirectInput, donc rien n'atteint le jeu.
///
/// LE DEPART DE L'HOTE. Quand l'hote ferme sa partie, RetroArch ecrit « Netplay disconnected » et
/// continue le jeu EN LOCAL chez l'invite : le personnage de l'hote ne recoit plus rien et reste
/// immobile (test du 2026-10-02 avec un joueur). La connexion au relais tombe a ce moment-la ; si
/// RetroArch tourne encore, la partie en ligne est finie, et la borne le dit puis ferme le jeu.
/// </summary>
internal static class RetroArchInvite
{
    /// <summary>Le temps laisse a RetroArch pour charger le jeu et joindre le relais.</summary>
    private static readonly TimeSpan PatienceConnexion = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Les essais, comptes depuis la connexion au relais : la saisie s'ouvre quand l'en-tete de
    /// l'hote arrive, un aller-retour par le relais plus tard. Un essai qui tombe avant n'a aucun
    /// effet, celui qui suit la remplit ; apres une saisie reussie, les suivants sont ignores.
    /// </summary>
    internal static readonly TimeSpan[] Essais =
    {
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2.5), TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(9), TimeSpan.FromSeconds(15),
    };

    /// <summary>Une connexion absente deux lectures de suite (une par seconde) est tombee.</summary>
    internal const int LecturesAvantCoupure = 2;

    private const uint WmChar = 0x0102;
    private const int PortDesCommandes = 55355;

    /// <summary>
    /// Suit la partie de l'invite : attend que RetroArch joigne le relais, tape le mot de passe s'il
    /// y en a un, puis guette la coupure. <paramref name="connexionPerdue"/> est appele une fois,
    /// si la connexion tombe alors que RetroArch tourne encore.
    /// </summary>
    public static async Task SuivreAsync(string relais, int port, string motDePasse, Func<Task> connexionPerdue,
        ILogger logger, CancellationToken ct = default, Func<bool>? dejaRejoint = null)
    {
        if (port <= 0) return;
        try
        {
            var adresses = await AdressesAsync(relais, ct).ConfigureAwait(false);
            var limite = DateTime.UtcNow + PatienceConnexion;
            while (!ConnecteAuRelais(adresses, port))
            {
                if (DateTime.UtcNow > limite)
                {
                    logger.LogInformation("Netplay : RetroArch ne s'est pas connecte au relais en {Secondes} s.",
                        (int)PatienceConnexion.TotalSeconds);
                    return;
                }
                await Task.Delay(300, ct).ConfigureAwait(false);
            }

            if (motDePasse.Length > 0)
            {
                var connexion = DateTime.UtcNow;
                for (var i = 0; i < Essais.Length; i++)
                {
                    // 31/10 : une coupure pendant ces 15 s ne se voyait qu'a l'essai suivant, l'invite restait fige.
                    if (!await ResteConnecteAsync(adresses, port, connexion + Essais[i], ct).ConfigureAwait(false)) break;
                    // 04/12 : la jonction lue dans le journal de RetroArch, la saisie est faite ; taper encore (essais 3 a 5, 21:07:25 a 21:07:35)
                    // jetait des caracteres dans la fenetre du jeu deja rejoint.
                    if (ArreterLaFrappe(dejaRejoint))
                    {
                        logger.LogInformation("Netplay : partie en ligne rejointe, la frappe du mot de passe s'arrete (apres {Essais} essai(s)).", i);
                        break;
                    }

                    if (Taper(motDePasse))
                    {
                        logger.LogInformation("Netplay : mot de passe tape dans RetroArch (essai {Essai}/{Total}).", i + 1, Essais.Length);
                    }
                }
            }

            var absences = 0;
            while (!ct.IsCancellationRequested)
            {
                absences = ConnecteAuRelais(adresses, port) ? 0 : absences + 1;
                if (absences >= LecturesAvantCoupure)
                {
                    if (RetroArchTourne())
                    {
                        logger.LogInformation("Netplay : la connexion a l'hote est tombee, RetroArch tourne encore : fin de la partie en ligne.");
                        await connexionPerdue().ConfigureAwait(false);
                    }
                    return;
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Netplay : suivi de la partie de l'invite interrompu.");
        }
    }

    /// <summary>Ferme RetroArch proprement (commande QUIT, comme LiveContest) : il sauvegarde en sortant.</summary>
    /// <summary>Connecte au relais jusqu'a cette heure ? Relu chaque seconde : faux des que la connexion tombe.</summary>
    private static async Task<bool> ResteConnecteAsync(IReadOnlyCollection<IPAddress> adresses, int port, DateTime jusqua, CancellationToken ct)
    {
        while (true)
        {
            if (!ConnecteAuRelais(adresses, port)) return false;
            var reste = jusqua - DateTime.UtcNow;
            if (reste <= TimeSpan.Zero) return true;
            await Task.Delay(reste < TimeSpan.FromSeconds(1) ? reste : TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// FERMER POUR DE BON (31/10/2026) : la commande part en UDP, sans reponse, et un seul QUIT a laisse un hote 9 s devant un
    /// ecran noir, jusqu'a son propre START. Elle repart tant que RetroArch tourne, 12 s au plus.
    /// </summary>
    public static Task FermerPourDeBonAsync()
        => InsisterAsync(FermerAsync, () => RetroBat.Api.Infrastructure.EmulatorForeground.EmulateurDeJeuTourne(), TimeSpan.FromMilliseconds(500), 24);

    /// <summary>Envoie au moins une fois, puis tant que <paramref name="tourne"/> dit vrai. Rend le nombre d'envois.</summary>
    internal static async Task<int> InsisterAsync(Func<Task> envoyer, Func<bool> tourne, TimeSpan pause, int max)
    {
        for (var envois = 1; ; envois++)
        {
            await envoyer().ConfigureAwait(false);
            await Task.Delay(pause).ConfigureAwait(false);
            if (envois >= max || !tourne())
            {
                return envois;
            }
        }
    }

    public static async Task FermerAsync()
    {
        using var udp = new UdpClient();
        var commande = Encoding.ASCII.GetBytes("QUIT");
        await udp.SendAsync(commande, commande.Length, "127.0.0.1", PortDesCommandes).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyCollection<IPAddress>> AdressesAsync(string relais, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relais)) return [];
        try
        {
            var trouvees = await Dns.GetHostAddressesAsync(relais.Trim(), ct).ConfigureAwait(false);
            return trouvees.Select(Normaliser).ToHashSet();
        }
        catch (Exception)
        {
            // Sans resolution, le port suffit : aucun autre programme de la borne ne parle au 55435.
            return [];
        }
    }

    private static IPAddress Normaliser(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    private static bool ConnecteAuRelais(IReadOnlyCollection<IPAddress> adresses, int port)
    {
        try
        {
            return ConnexionVers(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(), adresses, port);
        }
        catch (NetworkInformationException)
        {
            // Table illisible : on la tient pour presente, une coupure ne se devine pas.
            return true;
        }
    }

    /// <summary>Une connexion etablie vers le relais (son adresse si elle est connue, et son port).</summary>
    internal static bool ConnexionVers(IEnumerable<TcpConnectionInformation> connexions, IReadOnlyCollection<IPAddress> adresses, int port)
        => NombreDeConnexionsVers(connexions, adresses, port) > 0;

    /// <summary>Les connexions etablies vers le relais (son adresse si elle est connue, et son port).</summary>
    internal static int NombreDeConnexionsVers(IEnumerable<TcpConnectionInformation> connexions, IReadOnlyCollection<IPAddress> adresses, int port)
        => connexions.Count(c => c.State == TcpState.Established
                                 && c.RemoteEndPoint.Port == port
                                 && (adresses.Count == 0 || adresses.Contains(Normaliser(c.RemoteEndPoint.Address))));

    /// <summary>
    /// LES INVITES DE L'HOTE, VUS PAR LE RESEAU (27/10, deux bornes de langues differentes) : par le relais, le RetroArch de
    /// l'hote garde une connexion de controle, plus un lien par invite (« Tunnel link connection » ; banc du 27/10 : 2 avec un
    /// invite, 1 une seconde apres son depart). Rend de quoi compter ces liens, ou null pour une table illisible ; aucun
    /// texte de RetroArch, qui suit la langue de la borne.
    /// </summary>
    public static async Task<Func<int?>> LiensDesInvitesAsync(string relais, int port, CancellationToken ct = default)
    {
        var adresses = await AdressesAsync(relais, ct).ConfigureAwait(false);
        return () =>
        {
            try
            {
                return Math.Max(0, NombreDeConnexionsVers(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections(), adresses, port) - 1);
            }
            catch (NetworkInformationException)
            {
                return null;
            }
        };
    }

    /// <summary>Pur : la frappe s'arrete des que la jonction de la partie en ligne est lue (04/12). Sans lecteur de jonction, elle suit ses cinq essais.</summary>
    internal static bool ArreterLaFrappe(Func<bool>? dejaRejoint)
    {
        try
        {
            return dejaRejoint?.Invoke() == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Les caracteres postes a la fenetre de RetroArch : le mot de passe, puis Entree.</summary>
    internal static IReadOnlyList<char> Frappes(string motDePasse) => (motDePasse + "\r").ToCharArray();

    private static bool Taper(string motDePasse)
    {
        var fenetre = FenetreDeRetroArch();
        if (fenetre == IntPtr.Zero) return false;
        foreach (var c in Frappes(motDePasse))
        {
            if (!PostMessage(fenetre, WmChar, (IntPtr)c, (IntPtr)1)) return false;
        }
        return true;
    }

    private static bool RetroArchTourne()
    {
        var processus = RetroBat.Api.Infrastructure.RetroArchProcessus.Tous();
        foreach (var p in processus) p.Dispose();
        return processus.Length > 0;
    }

    private static IntPtr FenetreDeRetroArch()
    {
        var processus = RetroBat.Api.Infrastructure.RetroArchProcessus.Tous();
        try
        {
            foreach (var p in processus)
            {
                try
                {
                    if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle;
                }
                catch (Exception)
                {
                    // Termine entre-temps.
                }
            }
            return IntPtr.Zero;
        }
        finally
        {
            foreach (var p in processus) p.Dispose();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}

using System.Text.Json.Nodes;

namespace RetroBat.Api.Replay.Video;

/// <summary>
/// LA REPRISE APRES UNE COUPURE POUR CONNEXION TROP LENTE (decision du user, 04/12) : quand <see cref="SanteDeLEmission"/>
/// fait rendre l'antenne, la partie n'est PAS finie pour le direct : le passage se clot (yield_reason, une fois, exe arrete),
/// puis la borne se represente pour la meme partie, avec <c>after_yield</c> et <c>yields</c>. Le site juge (aucun direct en
/// cours, test de connexion bon) et repond « attendre » avec <c>retry_after_s</c> ou <c>poll_after</c>. Calculs purs.
/// </summary>
internal static class RepriseApresCoupure
{
    /// <summary>Ce que la borne fait d'une partie, une fois la demande envoyee au site.</summary>
    internal enum Suite
    {
        /// <summary>Rien de special : la boucle du passage suit son cours.</summary>
        Continuer,
        /// <summary>Le passage coupe est clos aupres du site : exe arrete, la borne se represente aussitot pour la meme partie.</summary>
        SeRepresenter,
        /// <summary>La partie est vraiment finie (avec ou sans coupure avant) : plus aucune candidature.</summary>
        Terminer,
    }

    /// <summary>La partie est-elle finie (vraie fin, record qui prend le relais), ou seulement coupee (emission qui patine) ? Pur.</summary>
    internal static Suite Apres(bool finie, bool coupee, bool siteAReponduALaCoupure)
        => finie ? Suite.Terminer : coupee && siteAReponduALaCoupure ? Suite.SeRepresenter : Suite.Continuer;

    /// <summary>
    /// Les champs d'une partie deja coupee <paramref name="coupures"/> fois : <c>yields</c> toujours des la premiere coupure,
    /// <c>after_yield</c> tant qu'elle attend de reprendre l'antenne (pas d'exe qui envoie). Rien pour une partie jamais coupee.
    /// </summary>
    internal static void AjouterAuxChamps(JsonObject demande, int coupures, bool enAttenteDAntenne)
    {
        if (coupures <= 0) return;
        demande["yields"] = coupures;
        if (enAttenteDAntenne) demande["after_yield"] = true;
    }

    /// <summary>Le <c>retry_after_s</c> d'une reponse « attendre » du site, entier ou decimal ; null s'il manque. Pur.</summary>
    internal static int? RetryAfter(JsonObject? reponse)
    {
        if (reponse?["retry_after_s"] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var entier)) return entier;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)Math.Round(d) : null;
    }

    /// <summary>
    /// L'attente avant de se representer : <c>retry_after_s</c> du site (3 s a 15 min : un test de connexion echoue peut demander
    /// plus qu'un sondage ordinaire), sinon la cadence ordinaire (<c>poll_after</c>, 3 a 60 s). Pur.
    /// </summary>
    internal static TimeSpan Attente(JsonObject? reponse, int sansReponse)
        => RetryAfter(reponse) is { } s
            ? TimeSpan.FromSeconds(Math.Clamp(s, 3, 900))
            : DirectPartageService.AttenteDuPartage(DirectPartageService.PollAfter(reponse), sansReponse);

    /// <summary>Delai par defaut d'un test de reprise rate quand un site ancien ne donne pas <c>retry_after_s</c>.</summary>
    internal static readonly TimeSpan AttenteParDefautApresTest = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Reponse du site a une candidature de reprise dont le test de connexion a echoue :
    /// <c>{role:"stop", reason:"test", retry_after_s:120}</c>. Retourne l'attente avant de se representer (retry_after_s, 3 s a
    /// 15 min ; 120 s si seul <c>reason:"test"</c> est donne pendant une reprise) ; null pour tout autre « stop », traite comme avant (fin). Pur.
    /// </summary>
    internal static TimeSpan? AttenteApresTestRate(JsonObject? reponse, bool enReprise = false)
    {
        if ((string?)reponse?["role"] != "stop") return null;
        if (RetryAfter(reponse) is { } s) return TimeSpan.FromSeconds(Math.Clamp(s, 3, 900));
        return enReprise && (string?)reponse?["reason"] == "test" ? AttenteParDefautApresTest : null;
    }
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Adventure;

/// <summary>Ce que l'hote du plan doit repondre au site pendant la barriere de preparation (60 s).</summary>
public enum EtapeDeLHote
{
    /// <summary>Rien a dire (pas l'hote du plan, plan provisoire, ou aucune barriere).</summary>
    Rien,

    /// <summary><c>session/ready {have:true}</c> : la version choisie est en place chez l'hote (ou la partie est neuve).</summary>
    Pret,

    /// <summary>La version choisie n'est pas encore la : le relais la porte, on attend (le site repliera a l'echeance).</summary>
    Attendre,

    /// <summary><c>session/ready {have:false}</c> : la version choisie est introuvable ou illisible, repli immediat.</summary>
    Absent,
}

/// <summary>
/// LA PREPARATION D'UNE SEANCE D'AVENTURE EN STOCKAGE 2 (v2.1 §4.3 et §4.4, lot C), calculs PURS. Le site decide (plan) ; l'API applique : elle dit si
/// elle est l'hote du plan, ce qu'elle doit deposer au relais, ce qu'elle doit prendre, et quoi repondre a la barriere. L'API n'est jamais juge de
/// la branche ni de la version retenue.
/// </summary>
public static class AdventurePreparation
{
    /// <summary>Le stockage 2 est-il celui de la salle ? Faux (null, 1) : le comportement de la 1.9.237 s'applique, rien de ce qui suit ne sert.</summary>
    public static bool EstEnStockage2(int? stockage) => stockage is >= 2;

    /// <summary>Cette borne est-elle l'hote du plan (<c>host_pick</c>) ?</summary>
    public static bool EstLHoteDuPlan(AdventurePlan? plan, string? maPoignee)
        => plan is { Definitif: true } && !string.IsNullOrEmpty(maPoignee) && string.Equals(plan.HostPick, maPoignee, StringComparison.Ordinal);

    /// <summary>
    /// La reponse de l'hote a la barriere. Barriere non en attente : rien. Version choisie absente (partie neuve) : prete. Copie exacte ou jumelle en
    /// place : prete. Sinon : on attend le relais ; le relais qui a echoue (<paramref name="relaisEchoue"/> : empreinte fausse, objet disparu)
    /// fait repondre <c>have:false</c> tout de suite.
    /// </summary>
    public static EtapeDeLHote EtapeHote(AdventurePlan? plan, AdventurePrep? prep, ChoixDeCopie copie, string? maPoignee, bool relaisEchoue = false)
    {
        if (!EstLHoteDuPlan(plan, maPoignee) || prep is null || !prep.EnAttente)
        {
            return EtapeDeLHote.Rien;
        }

        if (plan!.Chosen is null)
        {
            return EtapeDeLHote.Pret;
        }

        return copie.Genre switch
        {
            GenreDeCopie.Exacte or GenreDeCopie.Jumelle or GenreDeCopie.Aucune => EtapeDeLHote.Pret,
            _ => relaisEchoue ? EtapeDeLHote.Absent : EtapeDeLHote.Attendre,
        };
    }

    /// <summary>Les genres d'objets d'une demande de depot, avec leur empreinte (<c>sha256</c> par genre). Pur.</summary>
    public static IReadOnlyList<(string Genre, string Sha)> ObjetsDeLaDemande(IReadOnlyList<string>? genres, IReadOnlyDictionary<string, string>? empreintes)
    {
        var liste = new List<(string, string)>();
        foreach (var genre in genres ?? [])
        {
            if (genre is AdventureObjets.Etat or AdventureObjets.Sauvegarde or AdventureObjets.Capture
                && empreintes is not null && empreintes.TryGetValue(genre, out var sha) && sha is { Length: 64 } && sha.All(char.IsAsciiHexDigit))
            {
                liste.Add((genre, sha.ToLowerInvariant()));
            }
        }

        return liste;
    }

    /// <summary>
    /// La version locale que fabrique la PRISE d'un objet du relais (etat, sauvegarde, capture d'une meme version) : son identite est le
    /// <c>version_ref</c> du site, ses places celles du plan. Pur.
    /// </summary>
    public static AdventureVersion VersionRecue(string aventure, AdventurePlan? plan, string reference, string? etat, string? sauvegarde, string? capture, string? coeur)
    {
        var choisie = plan?.Chosen is { } c && string.Equals(c.Version, reference, StringComparison.Ordinal) ? c : null;
        var places = plan?.Seats?.Where(p => p.Handle is not null).Select(p => new AdventurePlace { Seat = p.Seat, Handle = p.Handle }).ToList() ?? [];
        return new AdventureVersion
        {
            Id = reference,
            Adventure = aventure,
            StateSha256 = etat,
            SaveSha256 = sauvegarde,
            CaptureSha256 = capture,
            Seq = choisie?.Seq ?? 0,
            Players = places.Count,
            Seats = places,
            Reason = AdventureRaisons.Reguliere,
            CoreSha256 = coeur,
            CreatedUtc = choisie?.Date ?? DateTime.UtcNow,
            BranchId = plan?.Branch?.Id,
            Copy = "local",
            Source = "relay",
        };
    }

    // ── les messages aux joueurs ───────────────────────────────────────────────────────────────

    /// <summary>
    /// La cle de texte du Data Pack pour le code d'une notice du site : <c>branch_continue</c>, <c>branch_fork</c>, <c>branch_restore</c> vont a
    /// <c>adventure.branch.*</c> ; les autres (<c>older</c>, <c>latest</c>, <c>prep_timeout_fresh</c>...) a <c>adventure.save.*</c>. Pur.
    /// </summary>
    public static string CleDeLaNotice(string? code)
    {
        var propre = new string((code ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
        if (propre.Length == 0)
        {
            return "adventure.save.latest";
        }

        return propre.StartsWith("branch_", StringComparison.Ordinal) ? "adventure.branch." + propre["branch_".Length..] : "adventure.save." + propre;
    }

    /// <summary>
    /// Le texte d'une notice du plan : le modele du Data Pack ou, a defaut, un repli anglais ; les parametres (<c>%branche%</c>, <c>%parent%</c>,
    /// <c>%noms%</c>, <c>%date%</c>, <c>%date2%</c>) sont remplaces, les dates dites au jour (jj/mm/aaaa). Pur.
    /// </summary>
    public static string TexteDeLaNotice(AdventurePlan plan, Func<string, string, string> texte)
    {
        if (plan.Notice is not { } notice)
        {
            return string.Empty;
        }

        var cle = CleDeLaNotice(notice.Code);
        var modele = texte(cle, RepliAnglais(notice.Code));
        return Remplir(modele, plan);
    }

    internal static string Remplir(string modele, AdventurePlan plan)
    {
        string Date(string? iso) => AdventurePlan.Date(iso) is { } d ? d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : string.Empty;
        return modele
            .Replace("%branche%", plan.ParametreDeLaNotice("branch") ?? plan.Branch?.Name ?? string.Empty, StringComparison.Ordinal)
            .Replace("%parent%", plan.ParametreDeLaNotice("parent") ?? string.Empty, StringComparison.Ordinal)
            .Replace("%noms%", plan.ListeDeLaNotice("names") ?? string.Empty, StringComparison.Ordinal)
            .Replace("%date%", Date(plan.ParametreDeLaNotice("date")), StringComparison.Ordinal)
            .Replace("%date2%", Date(plan.ParametreDeLaNotice("date2")), StringComparison.Ordinal);
    }

    /// <summary>Les textes anglais de repli (le Data Pack porte les langues) ; un code inconnu dit la reprise ordinaire.</summary>
    internal static string RepliAnglais(string? code) => code switch
    {
        "branch_continue" => "Resuming branch \"%branche%\" (%noms%).",
        "branch_fork" => "The group has changed: new branch \"%branche%\" from the save of %date%. Branch \"%parent%\" stays untouched.",
        "branch_restore" => "New branch \"%branche%\" created from the save of %date%. Nothing that followed is erased.",
        "older" => "The latest save (%date%) is only on the cabinet of %noms%, who is absent. Resuming the one of %date2%.",
        "legacy" => "Save taken from the site (old storage).",
        "none" => "No save is available on the cabinets present: new game.",
        "prep_timeout_older" => "The save did not arrive in time. Resuming the one of %date2%.",
        "prep_timeout_fresh" => "The save did not arrive in time: new game. Nothing is lost, it stays in the adventure.",
        "preparing" => "Preparing the adventure save...",
        _ => "Resuming the latest save (%date%).",
    };

    /// <summary>
    /// La ligne « BRANCHE » du panneau de la salle : le nom de la branche et si on la continue ou si elle est nouvelle ; null sans plan definitif. Pur.
    /// </summary>
    public static string? LigneDeLaBranche(AdventurePlan? plan, Func<string, string, string> texte)
    {
        if (plan?.Branch is not { } branche || (string.IsNullOrEmpty(branche.Name) && string.IsNullOrEmpty(branche.Id)))
        {
            return null;
        }

        var etat = texte(branche.EstUneFourche ? "adventure.branch.state_new" : "adventure.branch.state_continue", branche.EstUneFourche ? "new" : "continues");
        return texte("adventure.branch.line", "BRANCH") + " : " + (branche.Name ?? branche.Id[..Math.Min(8, branche.Id.Length)]) + " (" + etat + ")";
    }

    /// <summary>
    /// La branche suivante du choix au panneau (touche R) : la liste des alternatives du plan, en rond, apres la branche choisie en ce moment.
    /// Rend <c>null</c> sans alternative. Pur.
    /// </summary>
    public static AdventurePlanAlternative? BrancheSuivante(AdventurePlan? plan, string? derniereChoisie)
    {
        var autres = plan?.Alternatives;
        if (autres is null || autres.Count == 0)
        {
            return null;
        }

        var index = derniereChoisie is null ? -1 : autres.ToList().FindIndex(a => a.Id == derniereChoisie);
        return autres[(index + 1) % autres.Count];
    }
}

/// <summary>
/// LES ADRESSES DU RELAIS (v2.1 §V13, lot C) : d'abord le site, puis les adresses de SECOURS (configuration <c>Adventure:RelaisDeSecours</c>, a
/// defaut le Data Pack <c>relay_fallbacks</c>) dans l'ordre. Memes routes, memes codes ; la borne passe a l'adresse suivante seulement sur echec
/// reseau, <c>503</c>, <c>unavailable</c> ou <c>busy</c>, JAMAIS sur un refus de droits (<c>403</c>, <c>404 relay_gone</c>) ; l'empreinte du BRUT
/// est recalculee a chaque prise, quelle que soit l'adresse (un secours n'est jamais cru sur parole). Pur.
/// </summary>
public static class AdventureRelaisAdresses
{
    public const int Maximum = 4;

    /// <summary>La liste ordonnee : le site, puis les secours de la configuration, a defaut ceux du Data Pack ; adresses sures seulement (https, ou boucle locale), sans doublon.</summary>
    public static IReadOnlyList<string> Liste(string adresseDuSite, IEnumerable<string?>? configuration, IEnumerable<string?>? dataPack)
    {
        var liste = new List<string> { Normaliser(adresseDuSite) ?? adresseDuSite };
        var secours = (configuration ?? []).Select(Normaliser).OfType<string>().ToList();
        if (secours.Count == 0)
        {
            secours = (dataPack ?? []).Select(Normaliser).OfType<string>().ToList();
        }

        foreach (var s in secours)
        {
            if (liste.Count < Maximum && !liste.Contains(s, StringComparer.OrdinalIgnoreCase))
            {
                liste.Add(s);
            }
        }

        return liste;
    }

    /// <summary>Une base d'URL : https (ou http sur la boucle locale pour les essais), terminee par « / ». Autre chose : null.</summary>
    public static string? Normaliser(string? adresse)
    {
        if (string.IsNullOrWhiteSpace(adresse) || !Uri.TryCreate(adresse.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var sure = uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
        return sure && uri.UserInfo.Length == 0 ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/" : null;
    }

    /// <summary>L'adresse suivante est-elle a essayer ? Vrai sur echec reseau (statut null), 5xx, <c>unavailable</c>, <c>busy</c> ; faux sur tout refus de droits.</summary>
    public static bool PasserALaSuivante(int? statut, string? raison)
        => statut is null || statut is 502 or 503 or 504 or 408 || raison is "unavailable" or "busy"
           || (statut is >= 500 and < 600 && raison is not ("not_recipient" or "relay_gone"));

    /// <summary>
    /// Essaie les adresses dans l'ordre. <paramref name="appel"/> rend (statut HTTP ou null, raison, valeur) ; <paramref name="valide"/> verifie la
    /// valeur (empreinte du brut) : une valeur fausse passe a l'adresse suivante. Rend la premiere valeur bonne, ou le dernier refus.
    /// </summary>
    public static async Task<(int? Statut, string? Raison, T? Valeur, string? Adresse)> EssayerAsync<T>(IReadOnlyList<string> adresses,
        Func<string, Task<(int? Statut, string? Raison, T? Valeur)>> appel, Func<T, bool>? valide = null)
    {
        (int? Statut, string? Raison, T? Valeur, string? Adresse) dernier = (null, "offline", default, null);
        foreach (var adresse in adresses)
        {
            var (statut, raison, valeur) = await appel(adresse).ConfigureAwait(false);
            var bon = statut is >= 200 and < 300 && valeur is not null && (valide?.Invoke(valeur) ?? true);
            dernier = (statut, bon ? null : raison ?? (statut is >= 200 and < 300 ? "hash_mismatch" : null), bon ? valeur : default, adresse);
            if (bon)
            {
                return dernier;
            }

            // Une valeur recue mais fausse (empreinte) : l'adresse suivante peut mieux faire ; un refus de droits vaut pour toutes.
            var fausse = statut is >= 200 and < 300;
            if (!fausse && !PasserALaSuivante(statut, raison))
            {
                return dernier;
            }
        }

        return dernier;
    }
}

/// <summary>
/// LES PLACES D'UNE BRANCHE POUR LE COEUR DE DIABLO (nelfeplay.6, CONTRAT_COEUR_API.md §7), calculs PURS : <c>player.ini</c> de chaque borne
/// (<c>seat</c>, <c>takes_over</c>, <c>branch</c>, <c>parent_branch</c>) et <c>roster.json</c> chez l'hote.
/// </summary>
public static class AdventureDiabloBranches
{
    /// <summary>La branche parente d'une fourche ; null pour une branche d'origine ou une continuation (le site rend alors la branche elle-meme).</summary>
    public static string? ParenteDe(AdventurePlanBranche? branche)
        => branche is { EstUneFourche: true, ParentBranch: { Length: > 0 } p } && p != branche.Id ? p : null;

    /// <summary>Les lignes de <c>player.ini</c> propres a la branche (apres <c>id=</c> et <c>name=</c>) pour ce joueur ; vide sans plan definitif ou sans sa place. Pur.</summary>
    public static string LignesDeLaBranche(AdventurePlan? plan, string? maPoignee)
    {
        if (plan is not { Definitif: true } || plan.PlaceDe(maPoignee) is not { } place)
        {
            return string.Empty;
        }

        var texte = new StringBuilder();
        texte.Append("seat=").Append(place.Seat.ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (!string.IsNullOrEmpty(place.HeroOf) && !string.Equals(place.HeroOf, maPoignee, StringComparison.Ordinal))
        {
            texte.Append("takes_over=").Append(Propre(place.HeroOf)).Append('\n');
        }

        texte.Append("branch=").Append(Propre(plan.Branch!.Id)).Append('\n');
        if (ParenteDe(plan.Branch) is { } parente)
        {
            texte.Append("parent_branch=").Append(Propre(parente)).Append('\n');
        }

        return texte.ToString();
    }

    private static string Propre(string? texte) => new((texte ?? string.Empty).Where(c => c >= ' ' && c != '\u007f').ToArray());

    /// <summary>
    /// <c>roster.json</c> de l'hote (format v2.1 §V3.3) : les places occupees (avec le heros repris) et les places absentes. <paramref name="noms"/>
    /// rend le pseudo d'une poignee (celui de la salle) ; une poignee sans pseudo garde sa poignee. Pur.
    /// </summary>
    public static string Roster(string aventure, AdventurePlan plan, Func<string, string?> noms)
    {
        var occupees = new JsonArray();
        var absentes = new JsonArray();
        foreach (var place in (plan.Seats ?? []).OrderBy(p => p.Seat))
        {
            if (!string.IsNullOrEmpty(place.Handle))
            {
                occupees.Add(new JsonObject
                {
                    ["seat"] = place.Seat,
                    ["id"] = place.Handle,
                    ["name"] = noms(place.Handle) ?? place.Handle,
                    ["takes_over"] = !string.IsNullOrEmpty(place.HeroOf) && place.HeroOf != place.Handle ? place.HeroOf : null,
                });
            }
            else
            {
                absentes.Add(new JsonObject { ["seat"] = place.Seat, ["id"] = place.HeroOf });
            }
        }

        var racine = new JsonObject
        {
            ["adventure"] = aventure,
            ["branch"] = plan.Branch?.Id,
            ["parent_branch"] = ParenteDe(plan.Branch),
            ["fork"] = plan.Branch?.EstUneFourche ?? false,
            ["occupied"] = occupees,
            ["absent"] = absentes,
        };
        return racine.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

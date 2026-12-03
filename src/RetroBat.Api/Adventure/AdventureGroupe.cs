using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RetroBat.Api.Adventure;

/// <summary>
/// UN JEU A SAUVEGARDE DE GROUPE PORTEE PAR LE COEUR (03/12/2026, Diablo : coeur DevilutionX NelfePlay nelfeplay.5). La cle
/// <c>group_save</c> de l'entree d'Adventure du Data Pack le designe. Le coeur de l'hote ecrit LUI-MEME la sauvegarde de toute
/// l'aventure (<c>group.npa</c> : le monde de chaque place, les heros de chaque joueur, les heros des places absentes) et decide seul de
/// la reprise (« exact » si ce sont les memes joueurs, « heros » sinon : autre nombre de joueurs = partie neuve, heros gardes). L'API ne
/// passe donc PAS par les etats de RetroArch (<c>SAVE_STATE</c> et <c>LOAD_STATE</c> sont refuses par le coeur en multijoueur), ni par
/// <see cref="AdventureReprise.Decider"/> : elle pose le fichier avant le lancement, le depose au site a chaque changement, et
/// demande la derniere sauvegarde par un fichier-demande a la fin de la seance (CONTRAT_COEUR_API.md, §3 et §4).
/// </summary>
public sealed record AdventureGroupSave
{
    /// <summary><c>core_bundle</c> : le seul genre connu (le fichier est un objet <c>state</c> du site, l'API ne le lit pas).</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; init; } = GenresDeGroupe.CoeurPorteur;

    /// <summary>Le dossier de l'aventure du coeur, relatif au dossier de sauvegardes de la seance (<c>devilutionx-nelfeplay/diablo/adventure</c>).</summary>
    [JsonPropertyName("dir")]
    public string Dir { get; init; } = "devilutionx-nelfeplay/diablo/adventure";

    [JsonPropertyName("file")]
    public string File { get; init; } = "group.npa";

    [JsonPropertyName("status")]
    public string Status { get; init; } = "status.json";

    [JsonPropertyName("request")]
    public string Request { get; init; } = "save.request";

    /// <summary>Combien de secondes l'API attend la derniere sauvegarde avant de fermer le jeu (le banc : 2 a 3 s).</summary>
    [JsonPropertyName("end_wait_s")]
    public int EndWaitS { get; init; } = 30;
}

public static class GenresDeGroupe
{
    public const string CoeurPorteur = "core_bundle";
}

/// <summary>Les chemins d'une sauvegarde de groupe, sous le dossier de sauvegardes de l'aventure.</summary>
public sealed record AdventureGroupeChemins(string Dossier, string Fichier, string Statut, string Demande);

/// <summary>Ce que le coeur dit de lui dans <c>status.json</c> (lecture seule ; tout est facultatif).</summary>
public sealed record AdventureGroupeStatut(string? Role, int Phase, string? Resume, long Generation, int SauvegardesDeLaSeance, string? Raison,
    string? Demande, string? DerniereErreur, string? EmpreinteDuFichier, long TailleDuFichier);

/// <summary>Les calculs purs de la sauvegarde de groupe : ce qui se teste sans disque ni coeur.</summary>
public static class AdventureGroupe
{
    /// <summary>La taille maximale d'un objet <c>state</c> du site (CONTRAT.md §4) : plus grand, la version ne part pas.</summary>
    public const long TailleMaxDeLObjet = 16L * 1024 * 1024;

    /// <summary>Le conteneur du coeur (<c>NPAZ</c>) : un fichier qui ne le porte pas n'est jamais pose ni envoye.</summary>
    public static bool EstUnGroupe(ReadOnlySpan<byte> octets) => octets.Length > 48 && octets[0] == (byte) 'N' && octets[1] == (byte) 'P' && octets[2] == (byte) 'A' && octets[3] == (byte) 'Z';

    /// <summary>Un nom de fichier ou de dossier du catalogue : relatif, sans « .. », sans lecteur, sans caractere interdit.</summary>
    internal static bool RelatifSur(string? chemin)
    {
        if (string.IsNullOrWhiteSpace(chemin) || chemin.Length > 120)
        {
            return false;
        }

        var c = chemin.Replace('\\', '/');
        return !c.StartsWith('/') && !c.Contains(':') && c.Split('/').All(s => s.Length > 0 && s is not "." and not ".." && s.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
    }

    /// <summary>Les chemins de la sauvegarde de groupe, ou null si le catalogue en designe un qui sortirait du dossier. Pur.</summary>
    public static AdventureGroupeChemins? Chemins(string dossierDesSauvegardes, AdventureGroupSave? spec)
    {
        if (spec is null || !string.Equals(spec.Kind, GenresDeGroupe.CoeurPorteur, StringComparison.Ordinal)
            || !RelatifSur(spec.Dir) || !RelatifSur(spec.File) || !RelatifSur(spec.Status) || !RelatifSur(spec.Request))
        {
            return null;
        }

        var dossier = Path.Combine(dossierDesSauvegardes, spec.Dir.Replace('/', Path.DirectorySeparatorChar));
        return new AdventureGroupeChemins(dossier, Path.Combine(dossier, spec.File), Path.Combine(dossier, spec.Status), Path.Combine(dossier, spec.Request));
    }

    /// <summary>Le delai d'attente de la fin de seance : celui du catalogue, borne entre 5 et 120 s (30 par defaut). Pur.</summary>
    public static TimeSpan AttenteDeLaFin(AdventureGroupSave? spec)
        => TimeSpan.FromSeconds(spec is null || spec.EndWaitS <= 0 ? 30 : Math.Clamp(spec.EndWaitS, 5, 120));

    /// <summary>
    /// Lit <c>status.json</c> du coeur. Illisible, absent ou incomplet : null (jamais une erreur : le fichier s'ecrit pendant qu'on le lit,
    /// et l'API n'en depend que pour ecourter une attente). Pur.
    /// </summary>
    public static AdventureGroupeStatut? LireLeStatut(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var r = doc.RootElement;
            string? Texte(string cle) => r.TryGetProperty(cle, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            long Nombre(string cle) => r.TryGetProperty(cle, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
            return new AdventureGroupeStatut(Texte("role"), (int) Nombre("phase"), Texte("resume"), Nombre("generation"), (int) Nombre("saves_this_session"),
                Texte("reason"), Texte("request"), Texte("last_error"), Texte("bundle_sha256"), Nombre("bundle_size"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Faut-il deposer une version ? Le fichier a change depuis la derniere vue (empreinte), il porte le conteneur du coeur et tient dans
    /// un objet du site. La premiere lecture d'une aventure reprise ne change rien : la vue de depart est l'empreinte du fichier pose.
    /// </summary>
    public static bool ADeposer(string? empreinteVue, string? empreinteLue, long taille)
        => empreinteLue is not null && taille > 0 && taille <= TailleMaxDeLObjet
           && !string.Equals(empreinteVue, empreinteLue, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// La raison de la version : <c>regular</c> pour les sauvegardes du coeur (<c>start</c>, <c>timer</c>, <c>level</c>), <c>end</c> pour
    /// celle que la fin de seance a demandee. Une sauvegarde de fin ne se deguise jamais en reguliere. Pur.
    /// </summary>
    public static string Raison(string? raisonDuCoeur, bool finDeSeance)
        => finDeSeance || string.Equals(raisonDuCoeur, "request", StringComparison.Ordinal) ? AdventureRaisons.Fin : AdventureRaisons.Reguliere;

    /// <summary>
    /// La sauvegarde demandee en fin de seance est-elle prete ? Le fichier a change (empreinte) ; ou le coeur dit <c>done</c> avec une
    /// generation plus grande que celle d'avant la demande (le fichier peut etre le meme octet pour octet si rien n'a bouge : on
    /// n'attend alors pas plus longtemps). Pur.
    /// </summary>
    public static bool FinPrete(string? empreinteAvant, string? empreinteMaintenant, AdventureGroupeStatut? statut, long generationAvant)
        => (empreinteMaintenant is not null && !string.Equals(empreinteAvant, empreinteMaintenant, StringComparison.OrdinalIgnoreCase))
           || (statut is { Demande: "done" } fait && fait.Generation > generationAvant);

    public static string Empreinte(ReadOnlySpan<byte> octets) => Convert.ToHexString(SHA256.HashData(octets)).ToLowerInvariant();
}

/// <summary>
/// LA SAUVEGARDE DE GROUPE D'UNE SEANCE, sur le disque de l'hote : ce que l'API lit, pose et demande. Un par seance. L'empreinte vue est
/// celle du fichier que l'API a pose avant le lancement (ou rien pour une aventure neuve) : seul un fichier different est une version.
/// </summary>
public sealed class AdventureSuiviDuGroupe
{
    private readonly AdventureGroupeChemins _chemins;

    public AdventureSuiviDuGroupe(AdventureGroupeChemins chemins, TimeSpan attenteDeLaFin, string? empreinteDeDepart)
    {
        _chemins = chemins;
        AttenteDeLaFin = attenteDeLaFin;
        EmpreinteVue = empreinteDeDepart;
    }

    public AdventureGroupeChemins Chemins => _chemins;

    public TimeSpan AttenteDeLaFin { get; }

    /// <summary>L'empreinte du dernier fichier connu (pose, ou depose au site).</summary>
    public string? EmpreinteVue { get; set; }

    /// <summary>
    /// Une empreinte vue une fois mais pas encore deposee : elle doit se retrouver au tour suivant (le coeur ecrit par fichier temporaire
    /// puis renommage, mais l'API ne depose jamais un fichier qu'elle n'a pas vu deux fois identique).
    /// </summary>
    public string? Candidate { get; set; }

    /// <summary>Le fichier de groupe tel qu'il est, ou null (absent, vide, illisible).</summary>
    public byte[]? Lire()
    {
        try
        {
            if (!File.Exists(_chemins.Fichier))
            {
                return null;
            }

            using var flux = new FileStream(_chemins.Fichier, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memoire = new MemoryStream();
            flux.CopyTo(memoire);
            return memoire.Length == 0 ? null : memoire.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public AdventureGroupeStatut? Statut()
    {
        try
        {
            return File.Exists(_chemins.Statut) ? AdventureGroupe.LireLeStatut(File.ReadAllText(_chemins.Statut)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Demande au coeur de l'hote la sauvegarde de groupe immediate (le fichier est efface par lui des qu'il le prend).</summary>
    public bool DemanderLaSauvegarde(string contenu = "end")
    {
        try
        {
            Directory.CreateDirectory(_chemins.Dossier);
            File.WriteAllText(_chemins.Demande, contenu);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Avant un lancement : plus de demande ni de statut d'une seance d'avant (une demande restee ferait sauver tout de suite).</summary>
    public void EffacerLesTemoins()
    {
        foreach (var fichier in new[] { _chemins.Demande, _chemins.Statut })
        {
            try
            {
                File.Delete(fichier);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Un temoin qui reste est relu au prochain tour, sans consequence.
            }
        }
    }

    /// <summary>
    /// Pose le fichier de groupe de la derniere version (ecriture atomique, seulement s'il differe) ; sans version, un fichier d'une
    /// aventure d'avant est retire (une aventure neuve ne repart jamais d'un fichier qui traine). Rend l'empreinte du fichier pose, ou null.
    /// </summary>
    public string? Poser(byte[]? octets)
    {
        Directory.CreateDirectory(_chemins.Dossier);
        if (octets is null)
        {
            try
            {
                File.Delete(_chemins.Fichier);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Retire au tour suivant par le coeur qui le remplace.
            }

            return null;
        }

        var empreinte = AdventureGroupe.Empreinte(octets);
        if (Lire() is { } actuel && AdventureGroupe.Empreinte(actuel) == empreinte)
        {
            return empreinte;
        }

        var temporaire = _chemins.Fichier + ".nelfeplay-tmp";
        File.WriteAllBytes(temporaire, octets);
        File.Move(temporaire, _chemins.Fichier, overwrite: true);
        return empreinte;
    }
}

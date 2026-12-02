using System.Text.Json;
using System.Xml.Linq;

namespace RetroBat.Api.Netplay;

/// <summary>
/// LOT 2b : LES CLES D'ES POSEES POUR UN HEBERGEMENT AUTOMATIQUE, ET LEUR REMISE EN ETAT.
///
/// Un hebergement d'ES ou d'un lancement direct s'appuie sur es_settings.cfg (le lanceur y lit pseudo, mots de passe, relais, port
/// et mode). <see cref="NetplaySettings.Poser"/> laisse ces cles pour toujours : sur une borne ou chaque partie heberge, ES
/// aurait « netplay » allume en permanence. Ici, chaque cle posee est NOTEE sur disque avec sa valeur d'avant ET celle qu'on a
/// posee ; elles se rendent quand l'emulateur parait (le lanceur les a lues), au lancement suivant, ou au demarrage de l'API
/// apres un arret brutal (ES attend l'API, donc avant son ouverture). Une cle qu'un autre a changee entre-temps (MULTIPLAYER, un
/// defi LIVE) n'est JAMAIS ecrasee : on ne rend que ce qu'on a posee. Les calculs sont purs ; le journal est un petit JSON.
/// </summary>
public static class RemiseEnEtatDesReglagesEs
{
    /// <summary>Les seules cles que ce mecanisme a le droit de poser et de rendre (un journal qui en nomme d'autres est ignore).</summary>
    public static readonly IReadOnlyList<string> ClesPermises =
    [
        "global.netplay.nickname", "global.netplay.password", "global.netplay.spectatepassword", "global.netplay.relay",
        "global.netplay.port", "global.netplay", "global.netplay_public_announce", "global.netplaymode",
    ];

    /// <summary>Une cle posee : valeur d'avant (null : absente), valeur posee.</summary>
    public sealed record Note(string Cle, string? Avant, string Posee);

    /// <summary>Le journal : les cles posees pour UN lancement.</summary>
    public sealed record Journal(IReadOnlyList<Note> Cles);

    /// <summary>La valeur d'une cle, ou null.</summary>
    public static string? Valeur(XDocument doc, string cle)
        => doc.Root?.Elements().FirstOrDefault(e => string.Equals((string?)e.Attribute("name"), cle, StringComparison.OrdinalIgnoreCase))
            ?.Attribute("value")?.Value;

    /// <summary>Vrai si un mode netplay est deja pose (une partie d'un autre mode : on n'y touche pas). Pur.</summary>
    public static bool ModeDejaPose(XDocument doc) => !string.IsNullOrWhiteSpace(Valeur(doc, "global.netplaymode"));

    /// <summary>
    /// Pose les reglages d'un hote ; <paramref name="avecMode"/> ajoute <c>global.netplaymode=host</c> (lancement par ES ; un
    /// lancement direct le porte en argument). Rend les notes, a ecrire au journal AVANT d'enregistrer le document. Pur.
    /// </summary>
    public static IReadOnlyList<Note> Poser(XDocument doc, NetplaySettings.Hebergement h, bool avecMode)
    {
        var valeurs = new List<(string Cle, string Valeur)>
        {
            ("global.netplay.nickname", h.Pseudo),
            ("global.netplay.password", h.MotDePasseJoueur),
            ("global.netplay.spectatepassword", h.MotDePasseSpectateur),
            ("global.netplay.relay", h.Relais),
            ("global.netplay.port", h.Port.ToString()),
            ("global.netplay", "true"),
            ("global.netplay_public_announce", "true"),
        };
        if (avecMode) valeurs.Add(("global.netplaymode", "host"));

        var notes = new List<Note>();
        foreach (var (cle, valeur) in valeurs)
        {
            notes.Add(new Note(cle, Valeur(doc, cle), valeur));
            Ecrire(doc, cle, valeur);
        }
        return notes;
    }

    /// <summary>
    /// Rend chaque cle notee a sa valeur d'avant (retiree si elle n'existait pas), SI elle porte encore la valeur posee. Rend
    /// vrai si le document a change. Une cle hors <see cref="ClesPermises"/> est ignoree. Pur.
    /// </summary>
    public static bool Rendre(XDocument doc, IEnumerable<Note> notes)
    {
        var change = false;
        foreach (var note in notes)
        {
            if (!ClesPermises.Contains(note.Cle, StringComparer.Ordinal)) continue;
            var element = doc.Root?.Elements().FirstOrDefault(e => string.Equals((string?)e.Attribute("name"), note.Cle, StringComparison.OrdinalIgnoreCase));
            if (element is null)
            {
                continue; // retiree par un autre (ES, un autre lancement) : rien a rendre
            }

            if (!string.Equals((string?)element.Attribute("value"), note.Posee, StringComparison.Ordinal))
            {
                continue; // un autre l'a changee depuis : elle ne nous appartient plus
            }

            if (note.Avant is null)
            {
                if (element.PreviousNode is XText blanc && string.IsNullOrWhiteSpace(blanc.Value)) blanc.Remove();
                element.Remove();
            }
            else
            {
                element.SetAttributeValue("value", note.Avant);
            }
            change = true;
        }
        return change;
    }

    private static void Ecrire(XDocument doc, string cle, string valeur)
    {
        var racine = doc.Root ?? throw new InvalidOperationException("es_settings.cfg sans racine.");
        var existant = racine.Elements().FirstOrDefault(e => string.Equals((string?)e.Attribute("name"), cle, StringComparison.OrdinalIgnoreCase));
        if (existant is not null)
        {
            existant.SetAttributeValue("value", valeur);
            return;
        }
        var type = cle is "global.netplay" or "global.netplay_public_announce" ? "bool" : "string";
        racine.Add(new XText(Environment.NewLine + "  "));
        racine.Add(new XElement(type, new XAttribute("name", cle), new XAttribute("value", valeur)));
    }

    // ─────────────────────────────── journal ───────────────────────────────

    public static string Serialiser(Journal journal) => JsonSerializer.Serialize(journal);

    /// <summary>Le journal lu ; null s'il est illisible ou vide. Les cles etrangeres sont ecartees. Pur.</summary>
    public static Journal? Lire(string? texte)
    {
        if (string.IsNullOrWhiteSpace(texte)) return null;
        try
        {
            var journal = JsonSerializer.Deserialize<Journal>(texte);
            if (journal?.Cles is not { Count: > 0 } cles) return null;
            var admises = cles.Where(c => c is not null && ClesPermises.Contains(c.Cle ?? "", StringComparer.Ordinal) && c.Posee is not null).ToList();
            return admises.Count > 0 ? new Journal(admises) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

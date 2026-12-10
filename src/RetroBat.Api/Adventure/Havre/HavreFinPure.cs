using System.Text.Json;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Pourquoi la session du havre est tenue pour finie (journalisee en Information : « HAVRE : fin constatee par ... »).</summary>
public enum CauseDeFinDuHavre
{
    Aucune,

    /// <summary>La tache de sortie du lanceur est rendue (attente du processus).</summary>
    Sortie,

    /// <summary><c>Process.HasExited</c>, relu a chaque tour (l'attente asynchrone a pu ne jamais rendre la main : 10/12, borne du user).</summary>
    ProcessusTermine,

    /// <summary><c>status.json</c> du coeur dit <c>exited</c>, plus recent que l'entree, et plus aucun RetroArch depuis quelques secondes.</summary>
    StatutExited,

    /// <summary>Filet : <c>me.json</c> fige et aucun RetroArch depuis 60 s.</summary>
    PositionFigee,
}

/// <summary>Les decisions pures de fin du havre (testables sans processus ni disque).</summary>
public static class HavreFinPure
{
    /// <summary>Aucun RetroArch depuis ce temps, avec <c>status.json</c> « exited » : la fin est constatee.</summary>
    public static readonly TimeSpan DelaiApresLeStatut = TimeSpan.FromSeconds(5);

    /// <summary>Position figee ET aucun RetroArch depuis ce temps : la fin est constatee (filet).</summary>
    public static readonly TimeSpan DelaiDuFiltre = TimeSpan.FromSeconds(60);

    /// <summary>Le coeur dit-il « exited » dans <c>status.json</c>, a un instant (<c>t</c>, ms Unix) non anterieur a l'entree ? Pur.</summary>
    public static bool StatutExited(string? json, long entreeMs)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("state", out var etat) || etat.ValueKind != JsonValueKind.String
                || !string.Equals(etat.GetString(), "exited", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return r.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) && ms >= entreeMs;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>La cause de fin, ou <see cref="CauseDeFinDuHavre.Aucune"/>. <paramref name="sansRetroArch"/> : depuis quand plus aucun RetroArch ; <paramref name="figee"/> : depuis quand me.json ne change plus.</summary>
    public static CauseDeFinDuHavre Constater(bool sortieRendue, bool processusTermine, bool statutExited, TimeSpan? sansRetroArch, TimeSpan? figee)
    {
        if (sortieRendue)
        {
            return CauseDeFinDuHavre.Sortie;
        }

        if (processusTermine)
        {
            return CauseDeFinDuHavre.ProcessusTermine;
        }

        if (statutExited && sansRetroArch is { } a && a >= DelaiApresLeStatut)
        {
            return CauseDeFinDuHavre.StatutExited;
        }

        if (figee is { } f && sansRetroArch is { } b && f >= DelaiDuFiltre && b >= DelaiDuFiltre)
        {
            return CauseDeFinDuHavre.PositionFigee;
        }

        return CauseDeFinDuHavre.Aucune;
    }
}

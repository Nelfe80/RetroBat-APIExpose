using System.Globalization;
using System.Text.Json.Nodes;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Leaderboard;

internal static partial class NativePanelViews
{
    private static bool FitsVisual(JsonObject? visual)
    {
        if (visual is null) return true;
        foreach (var (key, field) in visual)
        {
            if (field is JsonValue value && value.TryGetValue<string>(out var text))
            {
                var limit = key switch { "prefix" or "section" => 160, "monogram" => 32, _ => 512 };
                if (!Fits(text, limit)) return false;
            }
            if (field is JsonArray pairs && pairs.Any(pair => pair!.AsArray().Any(
                    part => !Fits(part!.GetValue<string>(), 512)))) return false;
        }
        return true;
    }

    // The surrounding row and its action IDs stay identical on both protocol variants.
    private static JsonObject ScoreVisual(Contenu c, LeaderboardClient.Ligne line, int index)
    {
        var score = new JsonObject
        {
            ["kind"] = "ranked", ["prefix"] = "#" + line.Rang.ToString(CultureInfo.CurrentCulture),
            ["value"] = line.Valeur.ToString("N0", CultureInfo.CurrentCulture)
        };
        if (!c.SansPodium)
        {
            var podium = line.Rang <= 3;
            if (index == 0 || (c.Lignes[index - 1].Rang <= 3) != podium)
                score["section"] = podium ? c.SurtitrePodium : c.SurtitreClassement;
            if (line.Rang == 1) score["icon"] = "trophy";
        }
        var trend = Math.Sign(LeaderboardRankHistory.Mouvement(line, c.RangsPrecedents));
        if (trend != 0) score["trend"] = trend;
        if (line.Scelle) score["verified"] = true;
        if (line.EnAttente || (line.CestMoi && string.IsNullOrEmpty(line.ReplayId) && c.ReplaysEnPreparation?.Contains(line.Valeur) == true)) score["pending"] = true;
        if (line.Clear)
        {
            score["fields"] = new JsonArray(new JsonArray("✓", "1CC"));
            score["accent"] = "FFCB05";
        }
        if (!string.IsNullOrEmpty(line.ReplayId) || score["pending"] is not null) score["caption"] = c.EtiquetteReplay;
        return score;
    }

    private static JsonObject IdentityVisual(JoueurMultiplayer player)
    {
        var card = new JsonObject
        {
            ["kind"] = "identity", ["prefix"] = player.Place?.ToString(CultureInfo.CurrentCulture) ?? "",
            ["section"] = player.Pays, ["indicator"] = player.Present,
            ["caption"] = Join(player.Personnage, player.Etat, player.Hote ? player.MotHote : "")
        };
        var color = player.Couleur.TrimStart('#');
        if (color.Length == 6 && color.All(Uri.IsHexDigit)) card["accent"] = color;
        if (player.Barres is >= 0 and <= 4) card["signal"] = player.Barres.Value;
        if (player.Latence.Length > 0) card["value"] = player.Latence;
        var name = player.Nom.Trim();
        if (name.Length != 0) card["monogram"] = StringInfo.GetNextTextElement(name).ToUpper(CultureInfo.CurrentCulture);
        return card;
    }

    private static JsonObject MetricVisual(SalleMassRun room) => new()
    {
        ["kind"] = "metrics", ["caption"] = room.Etat, ["indicator"] = room.Direct, ["value"] = room.Pied,
        ["fields"] = new JsonArray(new JsonArray(room.EtiquetteGauche,room.ValeurGauche),
                                   new JsonArray(room.EtiquetteDroite,room.ValeurDroite))
    };

    private static JsonObject SelectorVisual(ContenuDefis panel, SelecteurAffiche selector)
    {
        var lower = new JsonArray();
        int start = Math.Max(0, Math.Min(panel.LigneCourante - 2, panel.Lignes.Count - 8));
        foreach (var line in panel.Lignes.Skip(start).Take(8))
            lower.Add(new JsonArray(line.Nom, Join(line.Colonne1,line.Colonne2)));
        return new JsonObject { ["kind"] = "picker", ["caption"] = selector.Titre, ["fields"] = lower };
    }

    private static JsonObject BannerVisual(LigneDeDefi line) => new()
    {
        ["kind"] = "banner", ["caption"] = Join(line.Mesure, line.Badge), ["value"] = line.Regle
    };
}

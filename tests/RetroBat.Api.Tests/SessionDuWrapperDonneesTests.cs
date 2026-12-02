using System.Text.RegularExpressions;
using RetroBat.Api.Speedrun;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// 02/12 (support Super Metroid : aucun defi n'est jamais arrive au site). Le wrapper n'emet <c>[LISTENER SESSION]</c>
/// (<c>retro_unload_game</c>) que si le .MEM a au moins une ligne surveillee de categorie « scoring », ou si le reglement porte
/// des verrous (<c>locks</c>) ou des regles (<c>rules</c>), a la racine du reglement. Un jeu non arcade qui a des reglements et
/// aucun des trois joue ses defis dans le vide. Ce test tombe sur Super Metroid tant que le .MEM du 20/11 (categorie scoring
/// vide) est publie ; le correctif est sur la branche fix/sm-envoi du Data Pack.
/// </summary>
public class SessionDuWrapperDonneesTests
{
    private static readonly HashSet<string> SystemesArcade = new(StringComparer.OrdinalIgnoreCase)
        { "arcade", "fbneo", "mame", "neogeo", "cps1", "cps2", "cps3", "cave", "naomi", "atomiswave", "model2", "model3" };

    /// <summary>
    /// Le nombre de lignes surveillees dont la categorie est « scoring », comme le wrapper les lit (extractLuaKeys, wrapper.cpp
    /// 0.350) : pour chaque ligne portant « address = », on remonte les lignes precedentes plus peu indentees ; le premier mot
    /// avant « = { » est l'evenement, le suivant (different de lui, hors map, action_map, hashes, rom, game, events) la categorie.
    /// Porte de <c>E:\claude_travail\temp\sm_envoi\sim_categories.py</c>.
    /// </summary>
    internal static int LignesDeCategorieScoring(string texte)
    {
        var lignes = texte.Replace("\r", "").Split('\n');
        var adresse = new Regex(@"address\s*=");
        var mot = new Regex(@"([A-Za-z0-9_]+)\s*=");
        var ignores = new HashSet<string> { "map", "action_map", "hashes", "rom", "game" };
        var n = 0;
        for (var i = 0; i < lignes.Length; i++)
        {
            if (!adresse.IsMatch(lignes[i])) continue;
            var last = Indent(lignes[i]);
            string evenement = "unknown", categorie = "unknown";
            for (var j = i - 1; j >= 0; j--)
            {
                var p = lignes[j];
                var ind = Indent(p);
                var b = p.IndexOf('{');
                var e = p.IndexOf('=');
                if (b == -1 || e == -1 || e >= b || ind >= last) continue;
                var m = mot.Match(p);
                var w = m.Success ? m.Groups[1].Value : "";
                if (w.Length == 0 || ignores.Contains(w)) continue;
                if (evenement == "unknown") { evenement = w; last = ind; }
                else if (w != evenement && w != "events") { categorie = w; break; }
            }
            if (categorie == "scoring") n++;
        }
        return n;
    }

    private static int Indent(string l) => l.Length - l.TrimStart(' ').Length;

    [Fact]
    public void Le_parseur_compte_les_lignes_scoring_d_un_mem()
    {
        // meme forme que super-metroid.MEM : events > categorie > evenement > ligne (address=...)
        const string avec = "return {\n  events = {\n    scoring = {\n      collectibles = {\n        { address=0X09A4, type=\"u8\", condition=\"change\", action=\"AMMO_STATE\" },\n      },\n    },\n  },\n}\n";
        const string sans = "return {\n  events = {\n    inventory = {\n      items = {\n        { address=0X09A4, type=\"u8\", condition=\"change\", action=\"OBJECT_INTERACTION\" },\n      },\n    },\n  },\n}\n";
        Assert.Equal(1, LignesDeCategorieScoring(avec));
        Assert.Equal(0, LignesDeCategorieScoring(sans));
    }

    [Fact]
    public void Tout_jeu_non_arcade_a_reglements_peut_emettre_sa_session()
    {
        var env = Environment.GetEnvironmentVariable("NELFEPLAY_DATAPACK");
        var pack = !string.IsNullOrEmpty(env) ? env : @"E:\RetroBat\plugins\RetroBat-DataPack";
        var dossier = Path.Combine(pack, "challenges", "rulesets");
        if (!Directory.Exists(dossier)) return;

        var parJeu = new Dictionary<(string Systeme, string Jeu), bool>();
        foreach (var f in Directory.EnumerateFiles(dossier, "*.json"))
        {
            Reglement r;
            try { r = Reglement.Lire(File.ReadAllText(f)); }
            catch (Exception) { continue; }
            if (string.IsNullOrEmpty(r.SystemId) || string.IsNullOrEmpty(r.RomGroup) || SystemesArcade.Contains(r.SystemId)) continue;
            var cle = (r.SystemId, r.RomGroup);
            var porte = r.Verrous.Count > 0 || r.Regles is not null;
            parJeu[cle] = parJeu.TryGetValue(cle, out var deja) && deja || porte;
        }

        var muets = new List<string>();
        foreach (var ((systeme, jeu), porteVerrousOuRegles) in parJeu)
        {
            if (porteVerrousOuRegles) continue;
            // le .MEM des defis (ram\.defis, voie B) passe avant celui du scoring, comme au lancement
            var mem = Path.Combine(pack, "ram", ".defis", systeme, jeu + ".MEM");
            if (!File.Exists(mem)) mem = Path.Combine(pack, "ram", systeme, jeu + ".MEM");
            if (!File.Exists(mem)) continue; // un .MEM livre sous un autre nom (alias.json) : hors de ce controle
            if (LignesDeCategorieScoring(File.ReadAllText(mem)) == 0) muets.Add($"{systeme}/{jeu}");
        }

        Assert.True(muets.Count == 0,
            "Jeux dont les defis ne partiront jamais (aucune ligne de categorie scoring dans le .MEM, ni verrous ni regles dans les reglements) : "
            + string.Join(", ", muets));
    }
}

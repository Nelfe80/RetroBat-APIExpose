using System.Text.Json;
using RetroBat.Api.Multiplayer;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>
/// LES REGLES RETENUES ENTRE DEUX LANCEMENTS (decision du user du 01/12, Dune II Multiplayer) : le bloc <c>remember</c> du
/// catalogue, la lecture gardee, le fichier a part, et les options reposees au lancement suivant.
/// </summary>
public class MultiplayerReglesRetenuesTests : IDisposable
{
    private readonly string _dossier = Path.Combine(Path.GetTempPath(), "regles-retenues-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dossier, recursive: true); } catch (IOException) { }
    }

    private const string Bloc = """
        { "option": "nelfelink_rules", "memory": "core_map", "core_ram": "0x208FD7", "bytes": 1,
          "guard": { "core_ram": "0x208F84", "value": 1 }, "min": 0, "max": 127, "default": "none" }
        """;

    private static MultiplayerGame Dune(string? remember = Bloc)
        => JsonSerializer.Deserialize<MultiplayerGame>(
            "{ \"id\": \"megadrive/dune2-multiplayer\", \"system\": \"megadrive\", \"name\": \"Dune II\", \"players\": 4, \"content\": { \"md5\": [\"61cd4e1b923e67a1df964773bea4d958\"] }"
            + (remember is null ? "" : ", \"remember\": [" + remember + "]") + " }")!;

    private MultiplayerOptionsRetenues Fichier() => new(Path.Combine(_dossier, "state", "nelfeplay", "retenues.json"));

    /// <summary>Une memoire de coeur factice : adresse -> octet.</summary>
    private sealed class Memoire : ICommandesRetroArch
    {
        public readonly Dictionary<long, int> Octets = new();

        /// <summary>Appele avant chaque lecture, avec son adresse : la memoire peut changer entre deux images.</summary>
        public Action<long>? AvantLecture;

        public Task<string?> DemanderAsync(string commande, CancellationToken ct, int delaiMs = 500)
        {
            var m = commande.Split(' ');
            var adresse = Convert.ToInt64(m[1], 16);
            AvantLecture?.Invoke(adresse);
            var n = int.Parse(m[2]);
            var lus = Enumerable.Range(0, n).Select(i => Octets.TryGetValue(adresse + i, out var o) ? o.ToString("x2") : "00");
            return Task.FromResult<string?>(m[0] + " " + m[1] + " " + string.Join(' ', lus));
        }

        public Task EnvoyerAsync(string commande, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public void Le_bloc_du_catalogue_se_lit_et_se_valide()
    {
        var regles = MultiplayerReglesRetenues.Valides(Dune(), out var raison);
        Assert.Null(raison);
        var regle = Assert.Single(regles);
        Assert.Equal("nelfelink_rules", regle.Option);
        Assert.True(regle.ParLaCarteDuCoeur);
        Assert.Equal(0x208FD7, regle.Decalage);
        Assert.Equal(0x208F84, regle.Guard!.Decalage);
        Assert.Equal(127, regle.Max);
        Assert.Empty(MultiplayerReglesRetenues.Valides(Dune(null), out _));
    }

    [Theory]
    [InlineData("""{ "option": "", "core_ram": "0x10" }""")]
    [InlineData("""{ "option": "a b", "core_ram": "0x10" }""")]
    [InlineData("""{ "option": "when", "core_ram": "0x10" }""")]
    [InlineData("""{ "option": "o", "core_ram": "zzz" }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "memory": "autre" }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "bytes": 5 }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "min": 9, "max": 3 }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "guard": { "core_ram": "nope", "value": 1 } }""")]
    [InlineData("""{ "option": "o\"x", "core_ram": "0x10" }""")]
    [InlineData("""{ "option": "o#x", "core_ram": "0x10" }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "default": "no\"ne" }""")]
    [InlineData("""{ "option": "o", "core_ram": "0x10", "default": "" }""")]
    public void Une_entree_illisible_ecarte_le_bloc_jamais_le_jeu(string entree)
    {
        var jeu = Dune(entree);
        Assert.Empty(MultiplayerReglesRetenues.Valides(jeu, out var raison));
        Assert.NotNull(raison);
        // Le catalogue garde le jeu : seul le bloc remember est ecarte.
        Assert.Null(MultiplayerCatalogueStore.ValiderLeJeu(jeu));
        Assert.Empty(MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier()));
    }

    [Fact]
    public void Deux_entrees_de_la_meme_option_ecartent_le_bloc()
    {
        Assert.Empty(MultiplayerReglesRetenues.Valides(Dune(Bloc + "," + Bloc), out var raison));
        Assert.Equal("option en double", raison);
    }

    [Theory]
    [InlineData(1, 79, true, 1, 79)]       // garde tenue avant et apres, valeur dans les bornes
    [InlineData(0, 79, true, 1, null)]     // garde non tenue (titre, menu) : rien
    [InlineData(1, 128, true, 1, null)]    // hors des bornes
    [InlineData(1, 0, true, 1, 0)]         // 0 = aucune regle, une valeur valide
    [InlineData(1, 79, false, 1, null)]    // garde non lue
    [InlineData(1, 0, true, 0, null)]      // le bloc s'est vide pendant la lecture (retour au menu) : rien
    [InlineData(1, 79, true, null, null)]  // garde non relue apres la valeur : rien
    public void Une_lecture_ne_vaut_que_sous_la_garde_et_dans_les_bornes(int garde, int octet, bool gardeLue, int? gardeApres, int? attendu)
    {
        var regle = MultiplayerReglesRetenues.Valides(Dune(), out _)[0];
        var valeur = MultiplayerReglesRetenues.ValeurARetenir(regle, gardeLue ? garde : null, [octet], gardeApres);
        Assert.Equal(attendu, valeur);
        Assert.Null(MultiplayerReglesRetenues.ValeurARetenir(regle, 1, null, 1));
        Assert.Null(MultiplayerReglesRetenues.ValeurARetenir(regle, 1, [1, 2], 1));
    }

    [Fact]
    public void Sans_garde_la_valeur_seule_compte()
    {
        var regle = MultiplayerReglesRetenues.Valides(Dune("""{ "option": "o", "core_ram": "0x10", "max": 9 }"""), out _)[0];
        Assert.Equal(7, MultiplayerReglesRetenues.ValeurARetenir(regle, null, [7], null));
        Assert.Null(MultiplayerReglesRetenues.ValeurARetenir(regle, null, [10], null));
    }

    [Fact]
    public async Task Un_bloc_qui_se_vide_entre_la_garde_et_la_valeur_ne_retient_rien()
    {
        // Relecture 1.9.233 : garde lue a 1, puis le bloc se vide (retour au menu apres la fin) juste avant la lecture de
        // l'octet des regles, qui vaut alors 0. Sans la garde relue apres, 0 remplacait les vraies regles.
        var memoire = new Memoire();
        memoire.Octets[0x208F84] = 1;
        memoire.Octets[0x208FD7] = 79;
        var vide = false;
        memoire.AvantLecture = adresse =>
        {
            if (adresse == 0x208FD7 && !vide)
            {
                vide = true;
                memoire.Octets[0x208F84] = 0;
                memoire.Octets[0x208FD7] = 0;
            }
        };
        var fin = new MultiplayerFinDeRencontre(memoire, TimeSpan.FromMilliseconds(20));
        var regle = MultiplayerReglesRetenues.Valides(Dune(), out _)[0];
        var vues = new List<long>();
        using var arret = new CancellationTokenSource();
        var guet = fin.SuivreLesOptionsAsync([regle], (_, v) => vues.Add(v), arret.Token);
        await Task.Delay(150);
        arret.Cancel();
        await guet;
        Assert.True(vide);
        Assert.Empty(vues);
    }

    [Fact]
    public void Sans_fichier_le_lancement_pose_la_valeur_par_defaut_et_la_pose_toujours()
    {
        var options = MultiplayerReglesRetenues.OptionsAPoser(Dune(), Fichier());
        Assert.Equal("none", options["nelfelink_rules"]);
    }

    [Fact]
    public void La_valeur_gardee_est_reposee_et_survit_a_une_relecture_du_fichier()
    {
        var jeu = Dune();
        Assert.True(Fichier().Retenir(jeu.Id, "nelfelink_rules", "79", new DateTime(2026, 12, 1, 21, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("79", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        var texte = File.ReadAllText(Path.Combine(_dossier, "state", "nelfeplay", "retenues.json"));
        Assert.Contains("\"megadrive/dune2-multiplayer\"", texte);
        Assert.Contains("2026-12-01T21:00:00Z", texte);
        Assert.False(File.Exists(Path.Combine(_dossier, "state", "nelfeplay", "retenues.json.tmp")));
    }

    [Fact]
    public void Une_valeur_gardee_hors_des_bornes_ou_abimee_revient_au_defaut()
    {
        var jeu = Dune();
        Fichier().Retenir(jeu.Id, "nelfelink_rules", "200");
        Assert.Equal("none", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        Fichier().Retenir(jeu.Id, "nelfelink_rules", "abc");
        Assert.Equal("none", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        File.WriteAllText(Path.Combine(_dossier, "state", "nelfeplay", "retenues.json"), "{ pas du json");
        Assert.Equal("none", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        // Un jeu a null dans le fichier : ni le lancement ni la relecture ne tombent.
        File.WriteAllText(Path.Combine(_dossier, "state", "nelfeplay", "retenues.json"), "{ \"megadrive/dune2-multiplayer\": null, \"gba/autre\": { \"x\": \"1\" } }");
        Assert.Equal("none", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        Assert.True(Fichier().Retenir(jeu.Id, "nelfelink_rules", "79"));
        Assert.Equal("79", MultiplayerReglesRetenues.OptionsAPoser(jeu, Fichier())["nelfelink_rules"]);
        Assert.Equal("1", Fichier().Valeur("gba/autre", "x"));
    }

    [Fact]
    public void Chaque_jeu_garde_sa_valeur_et_une_valeur_identique_n_ecrit_rien()
    {
        var f = Fichier();
        Assert.True(f.Retenir("megadrive/dune2-multiplayer", "nelfelink_rules", "79"));
        Assert.False(f.Retenir("megadrive/dune2-multiplayer", "nelfelink_rules", "79"));
        Assert.True(f.Retenir("gba/autre", "nelfelink_rules", "3"));
        Assert.Equal("79", f.Valeur("megadrive/dune2-multiplayer", "nelfelink_rules"));
        Assert.Equal("3", f.Valeur("gba/autre", "nelfelink_rules"));
        Assert.Null(f.Valeur("gba/autre", "when"));
        Assert.Null(f.Valeur("inconnu", "nelfelink_rules"));
    }

    [Fact]
    public async Task Le_guet_retient_la_derniere_valeur_valide_sous_la_garde()
    {
        var memoire = new Memoire();
        var fin = new MultiplayerFinDeRencontre(memoire, TimeSpan.FromMilliseconds(20));
        var regle = MultiplayerReglesRetenues.Valides(Dune(), out _)[0];
        var vues = new List<long>();
        using var arret = new CancellationTokenSource();

        // Au titre : garde a 0, l'octet des regles vaut n'importe quoi : rien n'est retenu.
        memoire.Octets[0x208FD7] = 5;
        var guet = fin.SuivreLesOptionsAsync([regle], (_, v) => vues.Add(v), arret.Token);
        await Task.Delay(120);
        Assert.Empty(vues);

        // La partie : regles 79, puis garde a 1 (le bloc est complet quand la garde passe a 1).
        memoire.Octets[0x208FD7] = 79;
        memoire.Octets[0x208F84] = 1;
        await Task.Delay(120);
        // Une revanche aux regles changees : la derniere gagne.
        memoire.Octets[0x208FD7] = 12;
        await Task.Delay(120);
        // Hors bornes : ignore.
        memoire.Octets[0x208FD7] = 200;
        await Task.Delay(120);

        arret.Cancel();
        await guet;
        Assert.Equal([79L, 12L], vues);
    }
}

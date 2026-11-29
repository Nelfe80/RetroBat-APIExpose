using System.Text.Json;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.Replay.Video;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Le spectateur cache d'un jeu a coeur propre (Dune II, genesis_plus_gx_nelfelink, 29/11).</summary>
public class MultiplayerSpectateurCoeurPropreTests
{
    private const string FicheDune = """
        {
          "schema_version": 1,
          "cores": {
            "megadrive": { "core": "genesis_plus_gx_ghosts", "spectator": { "options": { "x": "y" } } }
          },
          "games": [
            {
              "id": "megadrive/dune2-multiplayer", "system": "megadrive", "name": "Dune II", "players": 4,
              "content": { "md5": ["abc"] },
              "core": "genesis_plus_gx_nelfelink",
              "options": { "nelfelink_view": "{seat}" },
              "spectator": { "options": { "nelfelink_view": "all", "nelfelink_grid": "{players}" }, "grid": "auto" },
              "champ_inconnu_d_une_api_future": { "a": 1 }
            }
          ]
        }
        """;

    private static MultiplayerCatalogue Catalogue()
        => JsonSerializer.Deserialize<MultiplayerCatalogue>(FicheDune, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public void Un_jeu_a_coeur_propre_porte_son_spectateur_qui_prime_sur_celui_du_systeme()
    {
        var c = Catalogue();
        var coeur = c.CoreOf(c.Games[0])!;
        Assert.Equal("genesis_plus_gx_nelfelink", coeur.Core);
        Assert.Equal("all", coeur.Spectator!.Options!["nelfelink_view"]);
        Assert.False(coeur.Spectator.Options!.ContainsKey("x"));
    }

    [Fact]
    public void Sans_bloc_un_coeur_propre_n_herite_pas_du_spectateur_du_systeme_et_un_jeu_du_systeme_garde_le_sien()
    {
        var c = Catalogue();
        var sans = c.Games[0] with { Spectator = null };
        Assert.Null(c.CoreOf(sans)!.Spectator);
        var duSysteme = c.Games[0] with { Core = null, Spectator = null };
        Assert.Equal("y", c.CoreOf(duSysteme)!.Spectator!.Options!["x"]);
    }

    [Theory]
    [InlineData(2, "2")]
    [InlineData(3, "3")]
    [InlineData(4, "4")]
    public void Le_spectateur_voit_toutes_les_machines_jamais_la_place_1(int joueurs, string attendu)
    {
        var c = Catalogue();
        var coeur = c.CoreOf(c.Games[0])!;
        // Les options de la partie, a la place 1, disent {seat} = 1 : celles du spectateur les ecrasent.
        Assert.Equal("1", MultiplayerLaunchPlan.OptionsDuCoeur(coeur, joueurs, 1)["nelfelink_view"]);
        var options = MultiplayerSpectateur.OptionsDuSpectateur(coeur, coeur.Spectator!, joueurs);
        Assert.Equal("all", options["nelfelink_view"]);
        Assert.Equal(attendu, options["nelfelink_grid"]);
    }

    [Theory]
    [InlineData(2, 2, 1, 2)]
    [InlineData(3, 2, 2, 3)]
    [InlineData(4, 2, 2, 4)]
    public void La_grille_du_direct_concorde_avec_l_image_du_coeur(int joueurs, int colonnes, int lignes, int cases)
    {
        var c = Catalogue();
        var vue = c.CoreOf(c.Games[0])!.Spectator!;
        var grille = MultiplayerSpectateur.Grille(vue.Grid, Math.Max(2, joueurs));
        Assert.Equal((colonnes, lignes), grille);
        var places = Enumerable.Range(1, joueurs).Select(i => new MultiplayerPlaceDuDirect(i, "J" + i, null, null)).ToList();
        var mp = new MultiplayerPartieDeLHote("r", "megadrive/dune2-multiplayer", "Dune II", "megadrive", places, "strategie", 1, null,
            grille.Colonnes, grille.Lignes);
        var g = DirectPartageService.GrilleDuDirect(mp, duSpectateur: true)!.Value;
        Assert.Equal((colonnes, lignes), (g.Colonnes, g.Lignes));
        Assert.Equal(cases, g.Cases.Count);
    }

    [Fact]
    public void Un_spectateur_de_jeu_mal_forme_ecarte_le_jeu_seul_et_un_champ_inconnu_est_tolere()
    {
        var c = Catalogue();
        Assert.Null(MultiplayerCatalogueStore.ValiderLeJeu(c.Games[0]));
        Assert.NotNull(MultiplayerCatalogueStore.ValiderLeJeu(c.Games[0] with { Spectator = new() { Grid = "9x9" } }));
        Assert.NotNull(MultiplayerCatalogueStore.ValiderLeJeu(c.Games[0] with { Spectator = new() { Grid = "abc", Options = new Dictionary<string, string> { ["a"] = "b" } } }));
        Assert.NotNull(MultiplayerCatalogueStore.ValiderLeJeu(c.Games[0] with { Spectator = new() }));
        Assert.NotNull(MultiplayerCatalogueStore.ValiderLeJeu(c.Games[0] with { Spectator = new() { Options = new Dictionary<string, string> { [" "] = "b" } } }));
    }
}

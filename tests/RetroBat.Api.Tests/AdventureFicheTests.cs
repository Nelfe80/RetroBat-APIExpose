using System.Text.Json.Nodes;
using RetroBat.Api.Adventure;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>04/12 : la fiche de l'aventure choisie (composition des champs, pseudos par place, durees, choix de la capture, lecture du site).</summary>
public sealed class AdventureFicheTests
{
    private static readonly Func<string, string, string> Repli = (_, repli) => repli;
    private static readonly string ShaA = new('a', 64);
    private static readonly string ShaB = new('b', 64);

    private static AventureLigne Vide() => new("a1", string.Empty, 2, null, false);

    [Fact]
    public void Une_ligne_sans_rien_n_a_aucun_champ()
        => Assert.Empty(AdventureFiche.Champs(Vide(), Repli));

    [Fact]
    public void Les_champs_viennent_dans_l_ordre_et_le_niveau_en_premier()
    {
        var l = Vide() with
        {
            Niveau = "World 3: Moonlight Mansion", Createur = "alice", Creee = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), Version = "Europe", Langue = "fr",
            PseudosParPlace = ["alice", "", "carl"], DureeS = 3 * 3600 + 20 * 60, Seances = 7, Date = new DateTime(2026, 12, 3, 20, 30, 0, DateTimeKind.Utc), CopieDe = "Kirby #1",
        };
        var champs = AdventureFiche.Champs(l, Repli);
        Assert.Equal(["Level", "Created by", "Version", "Play time", "Sessions", "Last played", "Copy of", "Controllers"], champs.Select(c => c.Etiquette));
        Assert.Equal("World 3: Moonlight Mansion", champs[0].Valeur);
        Assert.Equal("Europe · FR", champs[2].Valeur);
        Assert.Equal("P1 alice · P3 carl", champs[7].Valeur);
        Assert.True(champs[7].Large);   // la place sans pseudo connu est sautee, jamais une poignee
        Assert.Equal("3 h 20", champs[3].Valeur);
        Assert.Equal("7 sessions", champs[4].Valeur);
        Assert.Equal("Kirby #1", champs[6].Valeur);
        Assert.StartsWith("alice · 20/11/2026", champs[1].Valeur);
    }

    [Fact]
    public void Les_valeurs_absentes_sont_omises_et_le_niveau_aussi()
    {
        var champs = AdventureFiche.Champs(Vide() with { Createur = "bob", DureeS = 0, Seances = null, Niveau = "  " }, Repli);
        Assert.Equal(["Created by"], champs.Select(c => c.Etiquette));
    }

    [Fact]
    public void Une_aventure_non_jouable_dit_sa_raison()
    {
        var champs = AdventureFiche.Champs(Vide() with { Jouable = false, Raison = AdventureRefus.ContenuAbsent }, Repli, "This version is missing");
        Assert.Equal("Cannot be played", champs.Single().Etiquette);
        Assert.Equal("This version is missing", champs.Single().Valeur);
        Assert.Empty(AdventureFiche.Champs(Vide() with { Jouable = true }, Repli, "ignoree"));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-5, null)]
    [InlineData(20, "1 min")]
    [InlineData(45 * 60, "45 min")]
    [InlineData(59 * 60 + 40, "1 h 00")]
    [InlineData(3600, "1 h 00")]
    [InlineData(3 * 3600 + 5 * 60, "3 h 05")]
    [InlineData(3 * 3600 + 20 * 60, "3 h 20")]
    public void Les_durees_se_disent_en_heures_et_minutes(long secondes, string? attendu)
        => Assert.Equal(attendu, AdventureFiche.Duree(secondes, Repli));

    [Fact]
    public void Les_seances_se_comptent_au_singulier_et_au_pluriel()
    {
        Assert.Null(AdventureFiche.Seances(null, Repli));
        Assert.Null(AdventureFiche.Seances(0, Repli));
        Assert.Equal("1 session", AdventureFiche.Seances(1, Repli));
        Assert.Equal("12 sessions", AdventureFiche.Seances(12, Repli));
    }

    [Fact]
    public void Les_pseudos_par_place_se_lisent_dans_les_pseudos_du_site_jamais_dans_les_poignees()
    {
        AdventurePlace Place(int n, string h) => new() { Seat = n, Handle = h };
        var pseudos = AdventureFiche.PseudosParPlace([Place(1, "h-bob"), Place(2, "h-alice")], ["h-alice", "h-bob"], ["Alice", "Bob"]);
        Assert.Equal(["Bob", "Alice"], pseudos);
        // un joueur dont le pseudo n'est pas connu : case vide ; aucun connu : rien du tout
        Assert.Equal(["Bob", string.Empty], AdventureFiche.PseudosParPlace([Place(1, "h-bob"), Place(2, "h-inconnu")], ["h-bob"], ["Bob"]));
        Assert.Empty(AdventureFiche.PseudosParPlace([Place(1, "h-bob")], ["h-bob"], []));
        Assert.Empty(AdventureFiche.PseudosParPlace([], ["h-bob"], ["Bob"]));
        Assert.Empty(AdventureFiche.PseudosParPlace(null, [], []));
    }

    [Fact]
    public void La_capture_choisie_est_la_plus_recente_valide_et_la_locale_a_egalite()
    {
        var t = new DateTime(2026, 12, 3, 20, 0, 0, DateTimeKind.Utc);
        Assert.Null(AdventureFiche.ChoisirLaCapture(null, null, null, null));
        Assert.Null(AdventureFiche.ChoisirLaCapture("pas-une-empreinte", t, "", t));
        Assert.Equal(ShaA, AdventureFiche.ChoisirLaCapture(ShaA, t, null, null));
        Assert.Equal(ShaB, AdventureFiche.ChoisirLaCapture(null, null, ShaB, t));
        Assert.Equal(ShaA, AdventureFiche.ChoisirLaCapture(ShaA, t.AddMinutes(5), ShaB, t));   // le site est plus recent
        Assert.Equal(ShaB, AdventureFiche.ChoisirLaCapture(ShaA, t, ShaB, t.AddMinutes(5)));   // la locale, pas encore envoyee, est plus recente
        Assert.Equal(ShaB, AdventureFiche.ChoisirLaCapture(ShaA, t, ShaB, t));                 // egalite : la locale (deja sur le disque)
        Assert.Equal(ShaB, AdventureFiche.ChoisirLaCapture(ShaA, null, ShaB, null));
        Assert.Equal(ShaA, AdventureFiche.ChoisirLaCapture(ShaA, t, "xx", t.AddDays(1)));      // une locale invalide ne cache pas la bonne
    }

    [Fact]
    public void Le_site_donne_le_temps_total_la_capture_le_niveau_et_les_seances()
    {
        var json = JsonNode.Parse("""
            {"id":"a1","game":"g","title":"Kirby","places":4,"state":"active","duration_s":12000,"shot":"%A%","sessions_count":5,"created_at":"2026-11-20T10:00:00Z",
             "latest":{"seq":3,"players":2,"duration_s":9000,"created_at":"2026-12-03T20:30:00Z","progress":"Niveau 12"}}
            """.Replace("%A%", ShaA, StringComparison.Ordinal));
        var a = AdventureSiteClient.LireAventure(json)!;
        Assert.Equal(12000, a.TotalDurationS);
        Assert.Equal(ShaA, a.ShotSha256);
        Assert.Equal(5, a.SessionsCount);
        Assert.NotNull(a.CreatedUtc);
        Assert.Equal("Niveau 12", a.Latest!.Progress);

        var ligne = AdventureLancement.LesLignes([a], "g", _ => "Europe", "c").Single();
        Assert.Equal(12000, ligne.DureeS);
        Assert.Equal(ShaA, ligne.Capture);
        Assert.Equal("Niveau 12", ligne.Niveau);
        Assert.Equal(5, ligne.Seances);
    }

    [Fact]
    public void Sans_champs_du_site_la_fiche_n_invente_rien_et_se_replie_sur_la_derniere_version()
    {
        var a = AdventureSiteClient.LireAventure(JsonNode.Parse("""{"id":"a1","game":"g","title":"K","latest":{"seq":1,"players":2,"duration_s":600}}"""))!;
        Assert.Null(a.SessionsCount);
        var ligne = AdventureLancement.LesLignes([a], "g", _ => "Europe", "c").Single();
        Assert.Equal(600, ligne.DureeS);
        Assert.Null(ligne.Seances);
        Assert.Null(ligne.Capture);
        Assert.Null(ligne.Niveau);
    }

    [Fact]
    public void La_derniere_version_locale_donne_les_places_et_la_capture()
    {
        var a = AdventureSiteClient.LireAventure(JsonNode.Parse("""{"id":"a1","game":"g","title":"K","participants":["h1","h2"],"participants_names":["Ann","Ben"],"latest":{"seq":1,"players":2,"created_at":"2026-12-01T10:00:00Z"}}"""))!;
        var locale = new AdventureVersion
        {
            CaptureSha256 = ShaB, CreatedUtc = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc),
            Seats = [new AdventurePlace { Seat = 1, Handle = "h2" }, new AdventurePlace { Seat = 2, Handle = "h1" }],
        };
        var ligne = AdventureLancement.LesLignes([a], "g", _ => "Europe", "c", null, _ => locale).Single();
        Assert.Equal(ShaB, ligne.Capture);
        Assert.Equal(["Ben", "Ann"], ligne.PseudosParPlace);
    }
}

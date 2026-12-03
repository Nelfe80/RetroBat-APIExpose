using System.Xml.Linq;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Netplay;
using Xunit;
using static RetroBat.Api.Netplay.DecisionHebergement;

namespace RetroBat.Api.Tests;

/// <summary>
/// LOT 2b (02/12/2026) : toute partie World Scoring et tout defi se lancent en hote netplay, spectateurs autorises. Ces essais
/// couvrent ce qui se decide sans RetroArch : la liste blanche des coeurs, le choix d'heberger ou non selon le lancement, et les
/// regles de remise en etat d'es_settings.cfg. Le reste (lobby, replay de l'hote, pause, temps d'image) se prouve au banc.
/// </summary>
public sealed class HebergementAutomatiqueTests
{
    private static Entree Base(Action<Entree>? _ = null) => new(
        OptionAllumee: true, OriginePartie: "collection", Emulateur: "libretro", Coeur: "fbneo",
        NetplayDejaDemande: false, MachineAppairee: true);

    [Theory]
    [InlineData("fbneo")]
    [InlineData("fceumm")]
    [InlineData("genesis_plus_gx")]
    [InlineData("snes9x")]
    [InlineData("mgba")]
    [InlineData("FBNeo")]
    public void Les_cinq_coeurs_prouves_en_netplay_sont_admis(string coeur)
        => Assert.Equal(Raison.Oui, Decider(Base() with { Coeur = coeur }));

    [Theory]
    [InlineData("fbneo_ghosts")]
    [InlineData("fceumm_ghosts")]
    [InlineData("genesis_plus_gx_ghosts")]
    [InlineData("snes9x_ghosts")]
    public void Les_coeurs_a_fantomes_sont_exclus(string coeur)
        => Assert.Equal(Raison.CoeurAFantomes, Decider(Base() with { Coeur = coeur }));

    [Theory]
    [InlineData("genesis_plus_gx_nelfelink")]
    [InlineData("mgba_splitscreen")]
    [InlineData("mame")]
    [InlineData("ppsspp")]
    [InlineData("mednafen_psx")]
    [InlineData("")]
    public void Un_coeur_voisin_ou_inconnu_lance_comme_avant(string coeur)
        => Assert.Equal(Raison.CoeurHorsListe, Decider(Base() with { Coeur = coeur }));

    [Theory]
    [InlineData("mame")]
    [InlineData("mame64")]
    [InlineData("ppsspp")]
    [InlineData(null)]
    public void Un_emulateur_autonome_lance_comme_avant(string? emulateur)
        => Assert.Equal(Raison.EmulateurNonLibretro, Decider(Base() with { Emulateur = emulateur }));

    [Fact]
    public void Une_partie_du_joueur_hors_collection_et_hors_defi_lance_comme_avant()
    {
        Assert.Equal(Raison.PartieDuJoueur, Decider(Base() with { OriginePartie = null }));
        Assert.Equal(Raison.PartieDuJoueur, Decider(Base() with { OriginePartie = "  " }));
    }

    [Theory]
    [InlineData("collection")]
    [InlineData("collection (carrousel inconnu)")]
    [InlineData("defi")]
    [InlineData("speedrun")]
    [InlineData("site")]
    [InlineData("api")]
    public void Les_parties_World_Scoring_et_les_defis_heberge(string origine)
        => Assert.Equal(Raison.Oui, Decider(Base() with { OriginePartie = origine }));

    [Fact]
    public void Un_concours_garde_sa_propre_diffusion()
        => Assert.Equal(Raison.Concours, Decider(Base() with { OriginePartie = "concours" }));

    [Fact]
    public void Un_lancement_deja_netplay_n_est_jamais_double()
    {
        // Diffuser en live, defi LIVE, MULTIPLAYER, Adventure, invite, spectateur : le mode est deja pose.
        Assert.Equal(Raison.DejaEnNetplay, Decider(Base() with { NetplayDejaDemande = true }));
        // Meme avec un coeur interdit : le premier refus dit l'essentiel
        Assert.Equal(Raison.DejaEnNetplay, Decider(Base() with { NetplayDejaDemande = true, Coeur = "fbneo_ghosts" }));
    }

    [Fact]
    public void L_option_eteinte_ramene_les_lancements_d_avant_quoi_qu_il_arrive()
        => Assert.Equal(Raison.OptionEteinte, Decider(Base() with { OptionAllumee = false }));

    [Fact]
    public void Une_borne_sans_compte_n_heberge_pas()
        => Assert.Equal(Raison.MachineNonAppairee, Decider(Base() with { MachineAppairee = false }));

    [Fact]
    public void Les_spectateurs_sont_tous_par_defaut_et_personne_empeche_l_hote()
    {
        Assert.Equal(Spectateurs.Tous, LireSpectateurs(null));
        Assert.Equal(Spectateurs.Tous, LireSpectateurs("everyone"));
        Assert.Equal(Spectateurs.Tous, LireSpectateurs("n'importe quoi"));
        Assert.Equal(Spectateurs.Suivis, LireSpectateurs("followed"));
        Assert.Equal(Spectateurs.Personne, LireSpectateurs("none"));
        Assert.Equal(Raison.Oui, Decider(Base() with { Spectateurs = Spectateurs.Suivis }));
        Assert.Equal(Raison.SpectateursRefuses, Decider(Base() with { Spectateurs = Spectateurs.Personne }));
    }

    [Fact]
    public void Un_personne_appris_n_est_cru_que_dix_minutes()
    {
        var lu = new DateTime(2026, 12, 2, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(Spectateurs.Personne, HebergementAutomatiqueService.ReglageValide(Spectateurs.Personne, lu, lu.AddMinutes(9)));
        Assert.Equal(Spectateurs.Tous, HebergementAutomatiqueService.ReglageValide(Spectateurs.Personne, lu, lu.AddMinutes(11)));
        Assert.Equal(Spectateurs.Suivis, HebergementAutomatiqueService.ReglageValide(Spectateurs.Suivis, lu, lu.AddMinutes(1)));
    }

    [Fact]
    public void La_ligne_d_un_lancement_direct_donne_emulateur_coeur_et_netplay_deja_demande()
    {
        var (emu, coeur, netplay) = LireLesArguments("-p1index 0 -system fbneo -emulator libretro -core fbneo -rom \"E:\\roms\\fbneo\\19xx.zip\"");
        Assert.Equal("libretro", emu);
        Assert.Equal("fbneo", coeur);
        Assert.False(netplay);

        var (_, ghosts, _) = LireLesArguments("-system nes -emulator libretro -core fceumm_ghosts -rom \"E:\\a b\\x.nes\"");
        Assert.Equal("fceumm_ghosts", ghosts);

        // le defi LIVE avec Deck porte deja l'hote
        Assert.True(LireLesArguments("-system fbneo -emulator libretro -core fbneo -rom x.zip -netplaymode host").Netplay);
        // un invite
        Assert.True(LireLesArguments("-system fbneo -emulator libretro -core fbneo -netplayip 1.2.3.4 -rom x.zip").Netplay);

        var vide = LireLesArguments(null);
        Assert.Equal("", vide.Emulateur);
        Assert.False(vide.Netplay);
    }

    [Fact]
    public void Un_lancement_direct_sous_un_coeur_a_fantomes_ne_devient_jamais_un_hote()
    {
        var (emu, coeur, netplay) = LireLesArguments("-system nes -emulator libretro -core fceumm_ghosts -rom x.nes");
        Assert.Equal(Raison.CoeurAFantomes, Decider(new Entree(true, "defi", emu, coeur, netplay, true)));
    }

    // ─────────────────────────────── l'option d'ES ───────────────────────────────

    [Fact]
    public void L_option_est_eteinte_d_office_et_connue_de_la_synchronisation_d_es()
    {
        Assert.False(new ApiExposeOptions().NelfePlay.HostAuto);
        // une cle d'ES vide (switchauto) vaut la valeur d'usine : eteinte
        Assert.True(ApiExposeAppsettingsSyncService.TryGetShippedBoolDefault("global.apiexpose.netplay.host_auto", out var usine) && !usine);
    }

    [Theory]
    [InlineData("fbneo")]
    [InlineData("fceumm")]
    [InlineData("genesis_plus_gx")]
    [InlineData("snes9x")]
    [InlineData("mgba")]
    public void Option_allumee_par_le_joueur_heberge_pour_tous_les_coeurs_et_eteinte_jamais(string coeur)
    {
        Assert.Equal(Raison.Oui, Decider(new Entree(true, "defi", "libretro", coeur, false, true)));
        Assert.Equal(Raison.OptionEteinte, Decider(new Entree(false, "defi", "libretro", coeur, false, true)));
    }

    // ─────────────────────────────── remise en etat d'es_settings.cfg ───────────────────────────────

    private static readonly NetplaySettings.Hebergement Reglages = new("NELFEPLAY_joueur_ab12cd34", "mdpJ", "mdpS", "relais.exemple", 55435);

    private static XDocument Es(params (string Cle, string Valeur)[] cles)
        => new(new XElement("config", cles.Select(c => new XElement("string", new XAttribute("name", c.Cle), new XAttribute("value", c.Valeur)))));

    private static string? V(XDocument doc, string cle) => RemiseEnEtatDesReglagesEs.Valeur(doc, cle);

    [Fact]
    public void Poser_puis_rendre_ramene_es_settings_a_ce_qu_il_etait()
    {
        var doc = Es(("Language", "fr"), ("global.netplay.nickname", "ancien"), ("global.netplay", "false"));
        var avant = doc.ToString();

        var notes = RemiseEnEtatDesReglagesEs.Poser(doc, Reglages, avecMode: true);
        Assert.Equal("host", V(doc, "global.netplaymode"));
        Assert.Equal("NELFEPLAY_joueur_ab12cd34", V(doc, "global.netplay.nickname"));
        Assert.Equal("mdpS", V(doc, "global.netplay.spectatepassword"));
        Assert.Equal("true", V(doc, "global.netplay"));
        Assert.Equal("true", V(doc, "global.netplay_public_announce"));
        Assert.Equal("fr", V(doc, "Language"));

        Assert.True(RemiseEnEtatDesReglagesEs.Rendre(doc, notes));
        // la valeur d'avant revient, les cles absentes disparaissent
        Assert.Equal("ancien", V(doc, "global.netplay.nickname"));
        Assert.Equal("false", V(doc, "global.netplay"));
        Assert.Null(V(doc, "global.netplaymode"));
        Assert.Null(V(doc, "global.netplay.spectatepassword"));
        Assert.Null(V(doc, "global.netplay_public_announce"));
        Assert.Equal("fr", V(doc, "Language"));
        Assert.Equal(
            doc.Root!.Elements().Select(e => (string?)e.Attribute("name")).OrderBy(x => x),
            XDocument.Parse(avant).Root!.Elements().Select(e => (string?)e.Attribute("name")).OrderBy(x => x));
    }

    [Fact]
    public void Un_lancement_direct_ne_pose_pas_le_mode_il_est_en_argument()
    {
        var doc = Es();
        var notes = RemiseEnEtatDesReglagesEs.Poser(doc, Reglages, avecMode: false);
        Assert.Null(V(doc, "global.netplaymode"));
        Assert.DoesNotContain(notes, n => n.Cle == "global.netplaymode");
        Assert.Equal("true", V(doc, "global.netplay"));
    }

    [Fact]
    public void Une_cle_changee_par_un_autre_entre_temps_n_est_jamais_ecrasee()
    {
        var doc = Es();
        var notes = RemiseEnEtatDesReglagesEs.Poser(doc, Reglages, avecMode: true);
        // un MULTIPLAYER ou un defi LIVE a repris les cles pour son propre hebergement
        doc.Root!.Elements().First(e => (string?)e.Attribute("name") == "global.netplaymode").SetAttributeValue("value", "client");
        doc.Root!.Elements().First(e => (string?)e.Attribute("name") == "global.netplay.password").SetAttributeValue("value", "autre");

        RemiseEnEtatDesReglagesEs.Rendre(doc, notes);
        Assert.Equal("client", V(doc, "global.netplaymode"));
        Assert.Equal("autre", V(doc, "global.netplay.password"));
        // les autres, restees a notre valeur, sont rendues
        Assert.Null(V(doc, "global.netplay.relay"));
    }

    [Fact]
    public void Rendre_deux_fois_ne_change_rien_et_une_cle_deja_retiree_est_laissee()
    {
        var doc = Es();
        var notes = RemiseEnEtatDesReglagesEs.Poser(doc, Reglages, avecMode: true);
        Assert.True(RemiseEnEtatDesReglagesEs.Rendre(doc, notes));
        Assert.False(RemiseEnEtatDesReglagesEs.Rendre(doc, notes));
    }

    [Fact]
    public void Un_mode_netplay_deja_pose_est_vu_et_une_cle_etrangere_du_journal_est_ignoree()
    {
        Assert.False(RemiseEnEtatDesReglagesEs.ModeDejaPose(Es()));
        Assert.False(RemiseEnEtatDesReglagesEs.ModeDejaPose(Es(("global.netplaymode", " "))));
        Assert.True(RemiseEnEtatDesReglagesEs.ModeDejaPose(Es(("global.netplaymode", "host"))));
        Assert.True(RemiseEnEtatDesReglagesEs.ModeDejaPose(Es(("global.netplaymode", "client"))));

        // un journal trafique ne touche rien d'autre que nos huit cles
        var doc = Es(("ShowFPS", "1"), ("global.netplay", "true"));
        var journal = RemiseEnEtatDesReglagesEs.Lire(RemiseEnEtatDesReglagesEs.Serialiser(new RemiseEnEtatDesReglagesEs.Journal(
        [
            new("ShowFPS", "0", "1"),
            new("global.netplay", "false", "true"),
        ])));
        Assert.NotNull(journal);
        Assert.Single(journal!.Cles);
        RemiseEnEtatDesReglagesEs.Rendre(doc, new RemiseEnEtatDesReglagesEs.Note[] { new("ShowFPS", "0", "1") });
        Assert.Equal("1", V(doc, "ShowFPS"));
    }

    [Fact]
    public void Apres_un_arret_brutal_le_journal_relu_au_demarrage_rend_les_cles()
    {
        var doc = Es(("global.netplay.port", "55400"));
        var notes = RemiseEnEtatDesReglagesEs.Poser(doc, Reglages, avecMode: true);
        var surDisque = RemiseEnEtatDesReglagesEs.Serialiser(new RemiseEnEtatDesReglagesEs.Journal(notes));

        // l'API est tombee en pleine partie : au demarrage, le journal est relu et rendu avant qu'ES ne s'ouvre
        var journal = RemiseEnEtatDesReglagesEs.Lire(surDisque);
        Assert.NotNull(journal);
        Assert.True(RemiseEnEtatDesReglagesEs.Rendre(doc, journal!.Cles));
        Assert.Equal("55400", V(doc, "global.netplay.port"));
        Assert.Null(V(doc, "global.netplaymode"));
        Assert.Null(V(doc, "global.netplay"));

        Assert.Null(RemiseEnEtatDesReglagesEs.Lire(""));
        Assert.Null(RemiseEnEtatDesReglagesEs.Lire("pas du json"));
        Assert.Null(RemiseEnEtatDesReglagesEs.Lire("{\"Cles\":[]}"));
    }
}

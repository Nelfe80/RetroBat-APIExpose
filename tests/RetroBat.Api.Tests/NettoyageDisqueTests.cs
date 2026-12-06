using System.Text;
using RetroBat.Api.Adventure;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Media;
using Xunit;

namespace RetroBat.Api.Tests;

/// <summary>Nettoyage disque de la 1.9.239 (audit du 03/12) : purges prudentes, journal a rotation, caches. Tout sur des dossiers jetables.</summary>
public class NettoyageDisqueTests : IDisposable
{
    private readonly string _racine = Path.Combine(Path.GetTempPath(), "nettoyage-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTime Maintenant = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    public NettoyageDisqueTests() => Directory.CreateDirectory(_racine);

    public void Dispose()
    {
        try { Directory.Delete(_racine, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string Film(string dossier, string nom, int jours, int octets = 100)
    {
        Directory.CreateDirectory(dossier);
        var chemin = Path.Combine(dossier, nom);
        File.WriteAllBytes(chemin, new byte[octets]);
        File.SetLastWriteTimeUtc(chemin, Maintenant.AddDays(-jours));
        return chemin;
    }

    // ── films orphelins ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Un_film_ancien_de_la_borne_sans_reference_est_efface_et_le_bilan_le_dit()
    {
        var sortie = Path.Combine(_racine, "records", "output");
        var vieux = Film(sortie, "a.mkv", 10, 500);
        var bilan = PurgeDuDisque.FilmsOrphelins(sortie, Path.Combine(_racine, "captures"), _racine, Maintenant, PurgeDuDisque.AgeMinimal, _ => false, _ => true);
        Assert.False(File.Exists(vieux));
        Assert.Equal(new BilanDePurge(1, 500, 0), bilan);
    }

    [Fact]
    public void Un_film_recent_un_film_en_cours_un_film_reference_et_un_film_du_joueur_ne_sont_jamais_effaces()
    {
        var sortie = Path.Combine(_racine, "records", "output");
        var captures = Path.Combine(_racine, "captures");
        Directory.CreateDirectory(captures);
        var recent = Film(sortie, "recent.mkv", 1);
        var enCours = Film(sortie, "encours.mkv", 30);
        var attente = Film(sortie, "enattente.mkv", 30);
        var duJoueur = Film(sortie, "joueur.mkv", 30);
        File.WriteAllText(Path.Combine(captures, "rp_1.json"), "{\"Fichier\":\"E:\\\\x\\\\enattente.mkv\"}");

        var bilan = PurgeDuDisque.FilmsOrphelins(sortie, captures, _racine, Maintenant, PurgeDuDisque.AgeMinimal,
            f => f == enCours, f => !f.EndsWith("joueur.mkv"));

        Assert.All(new[] { recent, enCours, attente, duJoueur }, f => Assert.True(File.Exists(f), f));
        Assert.Equal(new BilanDePurge(0, 0, 4), bilan);
    }

    [Fact]
    public void Un_film_dont_l_en_tete_n_est_pas_celui_de_la_borne_reste()
    {
        var sortie = Path.Combine(_racine, "records", "output");
        var f = Film(sortie, "x.mkv", 30);
        var bilan = PurgeDuDisque.FilmsOrphelins(sortie, Path.Combine(_racine, "captures"), _racine, Maintenant, PurgeDuDisque.AgeMinimal, _ => false);
        Assert.True(File.Exists(f));
        Assert.Equal(1, bilan.Gardes);
    }

    [Fact]
    public void Un_dossier_hors_de_l_arbre_n_est_jamais_balaye()
    {
        var dehors = Path.Combine(Path.GetTempPath(), "dehors-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var f = Film(dehors, "a.mkv", 30);
            var bilan = PurgeDuDisque.FilmsOrphelins(dehors, Path.Combine(_racine, "captures"), _racine, Maintenant, PurgeDuDisque.AgeMinimal, _ => false, _ => true);
            Assert.True(File.Exists(f));
            Assert.Equal(default, bilan);
            Assert.False(PurgeDuDisque.DansLArbre(_racine, _racine));
            Assert.True(PurgeDuDisque.DansLArbre(Path.Combine(_racine, "a", ".."  , "b"), _racine));
            Assert.False(PurgeDuDisque.DansLArbre(_racine + "-autre", _racine));
        }
        finally { try { Directory.Delete(dehors, true); } catch { } }
    }

    [Fact]
    public void Des_fiches_illisibles_ne_font_rien_effacer()
    {
        var sortie = Path.Combine(_racine, "records", "output");
        var captures = Path.Combine(_racine, "captures");
        Directory.CreateDirectory(captures);
        var f = Film(sortie, "a.mkv", 30);
        using var tenu = new FileStream(Path.Combine(captures, "rp.json"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var bilan = PurgeDuDisque.FilmsOrphelins(sortie, captures, _racine, Maintenant, PurgeDuDisque.AgeMinimal, _ => false, _ => true);
        Assert.True(File.Exists(f));
        Assert.Equal(default, bilan);
    }

    [Fact]
    public void Un_film_tenu_par_un_autre_processus_reste_et_la_purge_continue()
    {
        var sortie = Path.Combine(_racine, "records", "output");
        var tenu = Film(sortie, "a.mkv", 30);
        var libre = Film(sortie, "b.mkv", 30);
        using (new FileStream(tenu, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var bilan = PurgeDuDisque.FilmsOrphelins(sortie, Path.Combine(_racine, "captures"), _racine, Maintenant, PurgeDuDisque.AgeMinimal, _ => false, _ => true);
            Assert.True(File.Exists(tenu));
            Assert.False(File.Exists(libre));
            Assert.Equal(1, bilan.Fichiers);
        }
    }

    // ── rendus abandonnes ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Un_dossier_de_rendu_ancien_part_un_dossier_recent_ou_en_rendu_reste()
    {
        var video = Path.Combine(_racine, "temp", "video");
        var ancien = Path.Combine(video, "rp_ancien");
        var recent = Path.Combine(video, "rp_recent");
        var enRendu = Path.Combine(video, "rp_rendu");
        var meleDeNeuf = Path.Combine(video, "rp_mele");
        foreach (var d in new[] { ancien, recent, enRendu, meleDeNeuf }) Directory.CreateDirectory(Path.Combine(d, "films"));
        File.WriteAllBytes(Path.Combine(ancien, "films", "a.mkv"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(recent, "films", "a.mkv"), new byte[10]);
        File.WriteAllBytes(Path.Combine(enRendu, "films", "a.mkv"), new byte[10]);
        File.WriteAllBytes(Path.Combine(meleDeNeuf, "films", "vieux.mkv"), new byte[10]);
        File.WriteAllBytes(Path.Combine(meleDeNeuf, "films", "neuf.mkv"), new byte[10]);
        foreach (var d in new[] { ancien, enRendu })
            foreach (var f in Directory.EnumerateFileSystemEntries(d, "*", SearchOption.AllDirectories).Append(d)) SetVieux(f, 20);
        SetVieux(Path.Combine(meleDeNeuf, "films", "vieux.mkv"), 20);
        SetVieux(recent, 1);

        var bilan = PurgeDuDisque.RendusAbandonnes(video, _racine, DateTime.UtcNow, PurgeDuDisque.AgeMinimal, nom => nom == "rp_rendu");

        Assert.False(Directory.Exists(ancien));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(enRendu));
        Assert.True(Directory.Exists(meleDeNeuf));
        Assert.Equal(new BilanDePurge(1, 1000, 3), bilan);
    }

    private static void SetVieux(string chemin, int jours)
    {
        var t = DateTime.UtcNow.AddDays(-jours);
        if (Directory.Exists(chemin)) Directory.SetLastWriteTimeUtc(chemin, t); else File.SetLastWriteTimeUtc(chemin, t);
    }

    // ── sauvegardes de mise a jour ────────────────────────────────────────────────────────────

    [Fact]
    public void Seules_les_deux_sauvegardes_les_plus_recentes_restent_et_le_reste_de_archive_n_est_pas_touche()
    {
        var archive = Path.Combine(_racine, ".archive");
        string[] noms = ["update-backup-1.9.230-20261201-100000", "update-backup-1.9.235-20261202-100000", "update-backup-1.9.236-20261202-230000", "update-backup-1.9.237-20261203-090000"];
        foreach (var n in noms) { Directory.CreateDirectory(Path.Combine(archive, n)); File.WriteAllBytes(Path.Combine(archive, n, "x.dll"), new byte[100]); }
        Directory.CreateDirectory(Path.Combine(archive, "ram-backup-20260712"));

        var bilan = PurgeDuDisque.SauvegardesDeMiseAJour(archive, _racine);

        Assert.False(Directory.Exists(Path.Combine(archive, noms[0])));
        Assert.False(Directory.Exists(Path.Combine(archive, noms[1])));
        Assert.True(Directory.Exists(Path.Combine(archive, noms[2])));
        Assert.True(Directory.Exists(Path.Combine(archive, noms[3])));
        Assert.True(Directory.Exists(Path.Combine(archive, "ram-backup-20260712")));
        Assert.Equal(2, bilan.Fichiers);
        Assert.Equal(200, bilan.Octets);
    }

    [Fact]
    public void Avec_deux_sauvegardes_ou_moins_rien_n_est_efface()
    {
        var archive = Path.Combine(_racine, ".archive");
        Directory.CreateDirectory(Path.Combine(archive, "update-backup-1.9.1-20261201-100000"));
        Assert.Equal(0, PurgeDuDisque.SauvegardesDeMiseAJour(archive, _racine).Fichiers);
        Assert.Equal(0, PurgeDuDisque.SauvegardesDeMiseAJour(Path.Combine(_racine, "absent"), _racine).Fichiers);
    }

    // ── journal a rotation ────────────────────────────────────────────────────────────────────

    [Fact]
    public void Le_journal_tourne_a_la_taille_max_garde_deux_anciens_et_ne_les_depasse_jamais()
    {
        var chemin = Path.Combine(_racine, "log", "nelfe_scoring.log");
        using (var j = new JournalAvecRotation(chemin, 2048, 2))
            for (var i = 0; i < 200; i++) j.Ecrire($"ligne {i:D4} " + new string('x', 40));

        Assert.True(File.Exists(chemin));
        Assert.True(File.Exists(chemin + ".1"));
        Assert.True(File.Exists(chemin + ".2"));
        Assert.False(File.Exists(chemin + ".3"));
        Assert.All(new[] { chemin, chemin + ".1", chemin + ".2" }, f => Assert.True(new FileInfo(f).Length <= 2048, f));
        Assert.Contains("ligne 0199", File.ReadAllText(chemin));
    }

    [Fact]
    public void Le_journal_garde_le_fichier_ouvert_sans_bloquer_sa_lecture_et_reprend_apres_une_fermeture()
    {
        var chemin = Path.Combine(_racine, "j.log");
        var j = new JournalAvecRotation(chemin);
        j.Ecrire("un");
        using (var lecture = new StreamReader(new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
            Assert.Equal("un", lecture.ReadToEnd().Trim());   // lisible pendant que le journal le tient et vide a chaque ligne
        j.Dispose();
        j.Ecrire("deux");
        j.Dispose();
        Assert.Equal("un\ndeux\n", File.ReadAllText(chemin).Replace("\r", ""));
    }

    // ── Data Pack : etat reecrit seulement s'il change ────────────────────────────────────────

    [Fact]
    public void L_etat_du_Data_Pack_n_est_ecrit_que_s_il_change_ou_au_renouvellement_de_la_date()
    {
        var renouvellement = TimeSpan.FromHours(6);
        var ecritLe = Maintenant.AddHours(-1);
        Assert.False(DataPackSyncService.DoitEcrireLEtat("{a}", "{a}", ecritLe, Maintenant, renouvellement));
        Assert.True(DataPackSyncService.DoitEcrireLEtat("{a}", "{b}", ecritLe, Maintenant, renouvellement));
        Assert.True(DataPackSyncService.DoitEcrireLEtat("{a}", "{a}", Maintenant.AddHours(-7), Maintenant, renouvellement));
        Assert.True(DataPackSyncService.DoitEcrireLEtat("{a}", "{a}", DateTime.MinValue, Maintenant, renouvellement));
        Assert.True(DataPackSyncService.DoitEcrireLEtat("{a}", "{a}", Maintenant.AddHours(1), Maintenant, renouvellement));
    }

    // ── empreinte d'exe en cache ──────────────────────────────────────────────────────────────

    [Fact]
    public void L_empreinte_d_un_exe_n_est_relue_que_si_sa_taille_ou_sa_date_change()
    {
        EmpreinteEnCache.Oublier();
        var exe = Path.Combine(_racine, "retroarch.exe");
        File.WriteAllText(exe, "initial!");
        File.SetLastWriteTimeUtc(exe, Maintenant);
        var a = EmpreinteEnCache.Sha256De(exe);
        var b = EmpreinteEnCache.Sha256De(exe);
        Assert.Equal(a, b);
        Assert.Equal(1, EmpreinteEnCache.Lectures);

        File.WriteAllText(exe, "second!");                       // autre taille, meme date
        File.SetLastWriteTimeUtc(exe, Maintenant);
        var c = EmpreinteEnCache.Sha256De(exe);
        Assert.NotEqual(a, c);
        Assert.Equal(2, EmpreinteEnCache.Lectures);

        File.WriteAllText(exe, "autre!!");                       // meme taille, autre date
        File.SetLastWriteTimeUtc(exe, Maintenant.AddMinutes(1));
        Assert.NotEqual(c, EmpreinteEnCache.Sha256De(exe));
        Assert.Equal(3, EmpreinteEnCache.Lectures);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(exe))).ToLowerInvariant(), EmpreinteEnCache.Sha256De(exe));
    }

    // ── gamelists ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Une_gamelist_n_est_analysee_qu_une_fois_tant_que_sa_taille_et_sa_date_ne_changent_pas()
    {
        InstalledGameCatalog.OublierLesGamelists();
        var chemin = Path.Combine(_racine, "gamelist.xml");
        File.WriteAllText(chemin, "<gameList><game><path>./a.zip</path><name> A </name><md5>abc</md5></game></gameList>");
        var un = InstalledGameCatalog.ReadGamelist(chemin);
        var deux = InstalledGameCatalog.ReadGamelist(chemin);
        Assert.Same(un, deux);
        Assert.Equal(1, InstalledGameCatalog.GamelistsAnalysees);
        Assert.Equal("A", un[0].Name);
        Assert.Equal("abc", un[0].Md5);

        File.WriteAllText(chemin, "<gameList><game><path>./a.zip</path></game><game><path>./b.zip</path></game></gameList>");
        File.SetLastWriteTimeUtc(chemin, DateTime.UtcNow.AddMinutes(-3));
        Assert.Equal(2, InstalledGameCatalog.ReadGamelist(chemin).Count);
        Assert.Equal(2, InstalledGameCatalog.GamelistsAnalysees);
    }

    [Fact]
    public void Une_gamelist_illisible_n_est_pas_gardee_en_cache()
    {
        InstalledGameCatalog.OublierLesGamelists();
        var chemin = Path.Combine(_racine, "gamelist.xml");
        File.WriteAllText(chemin, "<gameList><game>");
        Assert.Empty(InstalledGameCatalog.ReadGamelist(chemin));
        File.WriteAllText(chemin, "<gameList><game><path>./a.zip</path></game></gameList>");
        File.SetLastWriteTimeUtc(chemin, DateTime.UtcNow.AddMinutes(-1));
        Assert.Single(InstalledGameCatalog.ReadGamelist(chemin));
    }

    // ── empreintes de ROM persistees : listes seulement ───────────────────────────────────────

    [Fact]
    public void Les_empreintes_des_listes_survivent_a_un_redemarrage_mais_celles_qui_certifient_se_recalculent()
    {
        EmpreintesPersistees.Chemin = Path.Combine(_racine, "state", "empreintes.json");
        EmpreintesPersistees.Oublier();
        var rom = Path.Combine(_racine, "jeu.nes");
        File.WriteAllBytes(rom, Enumerable.Range(0, 200).Select(i => (byte)i).ToArray());
        var vrai = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(rom))).ToLowerInvariant();

        Assert.Equal(vrai, NelfePlayScoringCollectionSyncService.Md5DuContenu(rom));
        EmpreintesPersistees.Enregistrer(force: true);
        Assert.True(File.Exists(EmpreintesPersistees.Chemin));

        // Redemarrage : la table en memoire est perdue, celle du disque revient.
        EmpreintesPersistees.Oublier();
        Assert.True(EmpreintesPersistees.TryGet(CleDe(rom), out var gardee));
        Assert.Equal(vrai, gardee.Md5);

        // Un fichier qui change de date n'est pas servi depuis la table : il est relu.
        File.WriteAllBytes(rom, Enumerable.Range(0, 200).Select(i => (byte)(255 - i)).ToArray());
        var nouveau = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(rom))).ToLowerInvariant();
        File.SetLastWriteTimeUtc(rom, DateTime.UtcNow.AddMinutes(-2));
        Assert.Equal(nouveau, NelfePlayScoringCollectionSyncService.Md5DuContenu(rom));

        // CERTIFIER : une table du disque mensongere pour un fichier jamais calcule dans ce processus est servie aux LISTES, jamais a ce qui certifie.
        EmpreintesPersistees.Oublier();
        var rom2 = Path.Combine(_racine, "autre.nes");
        File.WriteAllBytes(rom2, Enumerable.Range(0, 300).Select(i => (byte)(i * 3)).ToArray());
        var vrai2 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(File.ReadAllBytes(rom2))).ToLowerInvariant();
        EmpreintesPersistees.Poser(CleDe(rom2), ("00000000000000000000000000000000", null));
        Assert.Equal("00000000000000000000000000000000", NelfePlayScoringCollectionSyncService.Md5DuContenu(rom2));   // liste : la table
        Assert.Equal(vrai2, NelfePlayScoringCollectionSyncService.EmpreintesDuContenu(rom2, RegleSansEnTete.Aucune, 64L * 1024 * 1024).Md5);   // certifier : calcul reel
    }

    private static string CleDe(string rom)
    {
        var i = new FileInfo(rom);
        return i.FullName + "|" + i.Length + "|" + i.LastWriteTimeUtc.Ticks + "|" + (64L * 1024 * 1024) + "|" + RegleSansEnTete.Aucune;
    }

    // ── Adventure : rotation et jumelles ──────────────────────────────────────────────────────

    private static AdventureVersion V(string id, int jour, string source = "registry", string? twinOf = null, string raison = AdventureRaisons.SauvegardeDuJeu)
        => new() { Id = id, Adventure = "av", Source = source, TwinOf = twinOf, Reason = raison, CreatedUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(jour) };

    [Fact]
    public void La_jumelle_la_plus_recente_d_une_version_pinnee_est_gardee_tant_que_la_copie_exacte_manque()
    {
        var maintenant = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        var versions = new List<AdventureVersion> { V("j1", 1, "twin", "R"), V("j2", 2, "twin", "R") };
        for (var i = 3; i <= 10; i++) versions.Add(V("v" + i, i));

        var sansPin = AdventureRotation.AEffacer(versions, null, maintenant);
        var avecPin = AdventureRotation.AEffacer(versions, new HashSet<string> { "R" }, maintenant);

        Assert.Contains("j1", sansPin); Assert.Contains("j2", sansPin);
        Assert.Contains("j1", avecPin);          // l'ancienne jumelle part
        Assert.DoesNotContain("j2", avecPin);    // la plus recente reste : la borne n'a que celle-la pour reprendre R
    }

    [Fact]
    public void La_jumelle_d_une_version_dont_la_borne_a_la_copie_exacte_n_est_pas_protegee()
    {
        var maintenant = new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);
        var versions = new List<AdventureVersion> { V("R", 0), V("j1", 1, "twin", "R") };
        for (var i = 3; i <= 10; i++) versions.Add(V("v" + i, i));
        Assert.Contains("j1", AdventureRotation.AEffacer(versions, new HashSet<string> { "R" }, maintenant));
    }

    [Fact]
    public void La_rotation_efface_aussi_les_objets_orphelins_meme_sans_version_a_effacer()
    {
        var s = new AdventureStockage(Path.Combine(_racine, "adventure"));
        var orphelin = s.PoserObjet(Encoding.UTF8.GetBytes("orphelin"));
        var garde = s.PoserObjet(Encoding.UTF8.GetBytes("garde"));
        var maintenant = DateTime.UtcNow;
        s.GarderVersion(new AdventureVersion { Id = "v1", Adventure = "av", Reason = AdventureRaisons.SauvegardeDuJeu, CreatedUtc = maintenant, StateSha256 = garde });
        foreach (var f in Directory.EnumerateFiles(s.DossierDesObjets)) File.SetLastWriteTimeUtc(f, maintenant.AddDays(-1));

        Assert.Equal(0, s.Tourner("av", maintenant));

        Assert.Null(s.LireObjet(orphelin));
        Assert.NotNull(s.LireObjet(garde));
    }
}

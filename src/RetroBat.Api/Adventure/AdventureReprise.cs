namespace RetroBat.Api.Adventure;

/// <summary>Comment une seance repart (CDC v1.0 §2, point 4 ; etude §12).</summary>
public enum ModeDeReprise
{
    /// <summary>Aucune version : une partie neuve (ecran de choix de fichier, consoles vierges).</summary>
    Neuf,

    /// <summary>Meme nombre de joueurs : l'etat lie est recharge, exactement la ou on s'etait arrete.</summary>
    Etat,

    /// <summary>Un autre nombre de joueurs : partie neuve, la sauvegarde de la cartouche de l'aventure posee en console 1.</summary>
    NeufAvecSauvegarde,

    /// <summary>
    /// Un jeu a sauvegarde de groupe portee par le coeur (Diablo, <see cref="AdventureGroupSave"/>) : le fichier de l'aventure est pose tel quel,
    /// le COEUR decide seul de la reprise (monde exact, ou heros seuls dans une partie neuve) ; ni etat RetroArch ni sauvegarde de cartouche.
    /// </summary>
    Groupe,
}

public sealed record DecisionDeReprise(ModeDeReprise Mode, string Raison);

/// <summary>La regle de reprise, pure : c'est ce qui se teste.</summary>
public static class AdventureReprise
{
    /// <summary>
    /// La derniere version, le nombre de joueurs de la seance et le coeur installe (empreinte de sa dll, ou null s'il est
    /// inconnu) decident. Un etat n'est jamais charge dans un autre coeur ni avec un autre nombre de consoles : le coeur
    /// refuse (« header mismatch, n=3 want n=2 »). La sauvegarde de la cartouche, elle, vaut pour tout nombre de joueurs.
    /// </summary>
    public static DecisionDeReprise Decider(AdventureVersion? version, int joueurs, string? coeurInstalle)
    {
        if (version is null)
        {
            return new(ModeDeReprise.Neuf, "aucune version : partie neuve");
        }

        var etatPossible = !string.IsNullOrEmpty(version.StateSha256);
        if (etatPossible && version.Players == joueurs && CoeurCompatible(version.CoreSha256, coeurInstalle))
        {
            return new(ModeDeReprise.Etat, "meme nombre de joueurs, meme coeur : etat lie");
        }

        var pourquoi = !etatPossible ? "pas d'etat" : version.Players != joueurs ? $"{version.Players} joueurs au lieu de {joueurs}" : "coeur different";
        return !string.IsNullOrEmpty(version.SaveSha256)
            ? new(ModeDeReprise.NeufAvecSauvegarde, pourquoi + " : partie neuve et sauvegarde de la cartouche")
            : new(ModeDeReprise.Neuf, pourquoi + " et pas de sauvegarde : partie neuve");
    }

    /// <summary>
    /// Familles de coeurs dont les etats se rechargent l'un dans l'autre (prefixes d'empreinte, 8 hex comme dans les listes
    /// `core_sha256` des departs du Data Pack). mGBA Splitscreen : cf385d94 (livre jusqu'en 1.9.226) et 11bab589 (1.9.227, taille
    /// des etats par session) ne different que par la taille annoncee ; le Data Pack 48e64ee7 admet leurs departs sous les deux.
    /// </summary>
    private static readonly string[][] CoeursEquivalents = [["cf385d94", "11bab589"]];

    private static int Famille(string? empreinte)
    {
        if (string.IsNullOrWhiteSpace(empreinte)) return -1;
        var e = empreinte.Trim();
        for (var i = 0; i < CoeursEquivalents.Length; i++)
            if (CoeursEquivalents[i].Any(p => e.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return i;
        return -1;
    }

    /// <summary>Les deux empreintes se valent (ou sont de la meme famille de coeurs equivalents), ou l'une est inconnue (une version ancienne sans empreinte ne bloque pas).</summary>
    public static bool CoeurCompatible(string? duCoeurDeLaVersion, string? installe)
        => string.IsNullOrEmpty(duCoeurDeLaVersion) || string.IsNullOrEmpty(installe)
           || string.Equals(duCoeurDeLaVersion, installe, StringComparison.OrdinalIgnoreCase)
           || (Famille(duCoeurDeLaVersion) is var f && f >= 0 && f == Famille(installe));

    /// <summary>
    /// L'empreinte de coeur que porte un depot de version : celle de l'aventure quand le coeur installe lui est equivalent (le site
    /// n'accepte que la chaine de l'aventure, sinon 409 core_mismatch et la version ne partirait jamais), sinon l'installe.
    /// <paramref name="familleParLeNom"/> : le coeur installe est de la meme famille PAR SON NOM (<see cref="FamilleParLeNom"/>), quelle que soit l'empreinte.
    /// </summary>
    public static string? CoeurDuDepot(string? coeurDeLAventure, string? installe, bool familleParLeNom = false)
        => !string.IsNullOrEmpty(coeurDeLAventure) && (familleParLeNom || CoeurCompatible(coeurDeLAventure, installe)) ? coeurDeLAventure : installe;

    /// <summary>
    /// LES COEURS A SAUVEGARDE DE GROUPE (<c>group_save</c> de genre <c>core_bundle</c>, Diablo DevilutionX NelfePlay) forment une famille PAR LEUR NOM : toutes
    /// leurs versions (nelfeplay.6 97adca94, .7 466d4404, .8 99c888e5 et les suivantes) se valent pour le depot, car c'est le COEUR qui relit le fichier de groupe
    /// et decide (empreinte de format moteur et contenu verifies dans <c>group.npa</c> ; format different = partie neuve avec les heros gardes, jamais un echec).
    /// Les coeurs a etats RetroArch gardent la regle par empreinte (<see cref="CoeursEquivalents"/>) : un etat ne se recharge pas dans un autre binaire.
    /// Vrai si le genre est <c>core_bundle</c> et que le coeur installe porte le nom du coeur de l'aventure (nom inconnu de l'aventure : celui du catalogue fait foi). Pur.
    /// </summary>
    public static bool FamilleParLeNom(string? genreDeGroupe, string? nomDuCoeurDeLAventure, string? nomDuCoeurInstalle)
        => string.Equals(genreDeGroupe, GenresDeGroupe.CoeurPorteur, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(nomDuCoeurInstalle)
           && (string.IsNullOrWhiteSpace(nomDuCoeurDeLAventure) || string.Equals(nomDuCoeurDeLAventure.Trim(), nomDuCoeurInstalle.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Quand sauver (CDC v1.0 §2, point 3). Pur : l'horloge et l'etat du jeu viennent de l'appelant. Seul l'hote sauve (en netplay
/// toutes les bornes ont le meme etat, une copie suffit).
/// </summary>
public static class AdventureCadence
{
    public static readonly TimeSpan Periode = TimeSpan.FromMinutes(5);

    /// <summary>La periode reguliere est echue, le jeu tourne (ni pause, ni chargement), et rien n'a ete sauve depuis.</summary>
    public static bool RegulierEchu(DateTime maintenant, DateTime derniereSauvegarde, bool jeuEnCours, bool enChargement)
        => jeuEnCours && !enChargement && maintenant - derniereSauvegarde >= Periode;

    /// <summary>
    /// Le jeu a ecrit sa sauvegarde : l'empreinte du fichier a change depuis la derniere vue. La premiere lecture ne declenche
    /// rien (le fichier existait avant la seance : c'est la sauvegarde posee au depart).
    /// </summary>
    public static bool LeJeuASauve(string? empreinteVue, string? empreinteLue)
        => empreinteVue is not null && empreinteLue is not null && !string.Equals(empreinteVue, empreinteLue, StringComparison.OrdinalIgnoreCase);
}

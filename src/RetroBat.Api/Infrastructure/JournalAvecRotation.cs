using System.Text;

namespace RetroBat.Api.Infrastructure;

/// <summary>
/// Journal texte a rotation bornee qui garde le fichier OUVERT (audit disque du 03/12 : <c>nelfe_scoring.log</c> etait rouvert
/// a chaque ligne et sans plafond). Au-dela de <c>tailleMax</c> octets, le fichier devient <c>.1</c>, l'ancien <c>.1</c> devient
/// <c>.2</c>, etc., et le plus vieux disparait : au plus (anciens + 1) x tailleMax sur le disque. Chaque ligne est vidée
/// aussitot (une coupure ne perd pas le dernier message). Ne leve jamais.
/// </summary>
public sealed class JournalAvecRotation : IDisposable
{
    private readonly string _chemin;
    private readonly long _tailleMax;
    private readonly int _anciens;
    private readonly object _verrou = new();
    private FileStream? _flux;
    private long _taille;

    public JournalAvecRotation(string chemin, long tailleMax = 2 * 1024 * 1024, int anciens = 2)
    {
        _chemin = chemin;
        _tailleMax = Math.Max(1024, tailleMax);
        _anciens = Math.Max(0, anciens);
    }

    public string Chemin => _chemin;

    public void Ecrire(string ligne)
    {
        try
        {
            var octets = Encoding.UTF8.GetBytes(ligne.EndsWith('\n') ? ligne : ligne + "\n");
            lock (_verrou)
            {
                if (_flux is null) Ouvrir();
                if (_flux is not null && _taille > 0 && _taille + octets.Length > _tailleMax) { Fermer(); Tourner(); Ouvrir(); }
                if (_flux is null) return;
                _flux.Write(octets, 0, octets.Length);
                _flux.Flush();
                _taille += octets.Length;
            }
        }
        catch (Exception)
        {
            // Journal de diagnostic au mieux : jamais d'exception vers l'appelant. On rouvrira a la ligne suivante.
            lock (_verrou) { Fermer(); }
        }
    }

    private void Ouvrir()
    {
        var dossier = Path.GetDirectoryName(_chemin);
        if (!string.IsNullOrEmpty(dossier)) Directory.CreateDirectory(dossier);
        _flux = new FileStream(_chemin, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _taille = _flux.Length;
    }

    private void Fermer()
    {
        try { _flux?.Dispose(); } catch (IOException) { }
        _flux = null;
    }

    private void Tourner()
    {
        try
        {
            if (_anciens == 0) { File.Delete(_chemin); return; }
            var dernier = $"{_chemin}.{_anciens}";
            if (File.Exists(dernier)) File.Delete(dernier);
            for (var i = _anciens - 1; i >= 1; i--)
                if (File.Exists($"{_chemin}.{i}")) File.Move($"{_chemin}.{i}", $"{_chemin}.{i + 1}");
            if (File.Exists(_chemin)) File.Move(_chemin, $"{_chemin}.1");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() { lock (_verrou) { Fermer(); } }
}

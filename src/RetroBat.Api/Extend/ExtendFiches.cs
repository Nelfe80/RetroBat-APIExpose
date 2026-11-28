using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Extend;

/// <summary>
/// EXTEND MODE, MEDIAS (28/11) : lit le catalogue des conversions (<c>resources\extend\catalogue.json</c> du Data Pack) pour dire si un jeu
/// d'une gamelist est la ROM DERIVEE d'une fiche. Relu seulement quand le fichier change. Lecture seule, jamais d'exception vers l'appelant.
/// </summary>
public sealed class ExtendFiches
{
    private readonly Func<string>? _racineResources;
    private readonly Func<Version>? _api;
    private readonly object _verrou = new();
    private (DateTime Date, long Taille, IReadOnlyList<ExtendConversion> Fiches)? _cache;

    public ExtendFiches(Func<string>? racineResources = null, Func<Version>? api = null)
    {
        _racineResources = racineResources;
        _api = api;
    }

    private string Fichier => Path.Combine(_racineResources?.Invoke() ?? Path.Combine(RetroBatPaths.PluginRoot, "resources"), "extend", "catalogue.json");

    private Version Api => _api?.Invoke()
        ?? (Version.TryParse(ApiExposeVersion.Current.Split('+')[0], out var version) ? version : new Version(0, 0));

    /// <summary>Les fiches valides du catalogue (vide si absent ou illisible).</summary>
    public IReadOnlyList<ExtendConversion> Fiches()
    {
        try
        {
            var info = new FileInfo(Fichier);
            if (!info.Exists)
            {
                return [];
            }

            lock (_verrou)
            {
                if (_cache is { } c && c.Date == info.LastWriteTimeUtc && c.Taille == info.Length)
                {
                    return c.Fiches;
                }

                using var flux = File.Open(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var lu = ExtendCatalogue.Lire(flux, Api, out _, out _);
                var fiches = (IReadOnlyList<ExtendConversion>)(lu?.Conversions ?? []);
                _cache = (info.LastWriteTimeUtc, info.Length, fiches);
                return fiches;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>La fiche dont ce jeu (systeme, chemin, md5 eventuel) est la ROM derivee, ou null.</summary>
    public ExtendConversion? Reconnaitre(string? systeme, string? cheminDuJeu, string? md5 = null)
        => ExtendIdentite.Reconnaitre(Fiches(), systeme, cheminDuJeu, md5);
}

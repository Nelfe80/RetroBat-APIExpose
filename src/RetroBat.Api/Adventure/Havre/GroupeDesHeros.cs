using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace RetroBat.Api.Adventure.Havre;

/// <summary>Un heros d'une place de <c>group.npa</c> : son proprietaire (poignee du compte), son nom, sa classe, son niveau, et l'archive native EXACTE.</summary>
public sealed record HerosDuGroupe(string Proprietaire, string Heritage, int Place, string Nom, string Classe, int Niveau, byte[] Octets);

/// <summary>
/// LA LECTURE DE <c>group.npa</c> (sauvegarde de groupe du coeur DevilutionX NelfePlay, <c>retro_party_codec.cpp</c>, nelfeplay.6) : conteneur <c>NPAZ</c>
/// (format 1, taille brute, SHA-256 du brut, zlib) puis <c>NPB3</c> (ou <c>NPB2</c>, <c>NPAB</c>). L'API n'en lit QUE la liste des heros (le monde reste opaque) :
/// c'est ce qui lui permet, en fin d'aventure, de recuperer l'archive du heros d'une place sans export du coeur. Tout est borne ; un fichier faux rend null.
/// </summary>
public static class GroupeDesHeros
{
    private const uint FormatDuConteneur = 1;
    private const int BrutMax = 96 * 1024 * 1024;
    private const int ProprietaireMax = 64;

    private sealed class Lecteur(byte[] octets, int debut = 0)
    {
        private int _position = debut;

        public int Reste => octets.Length - _position;

        public byte U8() => Reste >= 1 ? octets[_position++] : throw new InvalidDataException();

        public uint U32()
        {
            uint v = 0;
            for (var i = 0; i < 4; i++)
            {
                v |= (uint) U8() << (8 * i);
            }

            return v;
        }

        public byte[] Raw(int n)
        {
            if (n < 0 || Reste < n)
            {
                throw new InvalidDataException();
            }

            var copie = octets.AsSpan(_position, n).ToArray();
            _position += n;
            return copie;
        }

        public string Texte()
        {
            var n = U8();
            return n > ProprietaireMax ? throw new InvalidDataException() : Encoding.UTF8.GetString(Raw(n));
        }

        public byte[] Blob(int limite)
        {
            var n = U32();
            return n > limite ? throw new InvalidDataException() : Raw((int) n);
        }
    }

    /// <summary>Le brut d'un conteneur du coeur : magie, format, taille, empreinte verifiees. Null s'il est faux.</summary>
    public static byte[]? Deballer(byte[] fichier, string magie = "NPAZ")
    {
        try
        {
            var l = new Lecteur(fichier);
            if (Encoding.ASCII.GetString(l.Raw(4)) != magie || l.U32() != FormatDuConteneur)
            {
                return null;
            }

            var taille = l.U32();
            var empreinte = l.Raw(32);
            if (taille > BrutMax)
            {
                return null;
            }

            using var compresse = new MemoryStream(fichier, fichier.Length - l.Reste, l.Reste);
            using var zlib = new ZLibStream(compresse, CompressionMode.Decompress);
            var brut = new byte[taille];
            var lus = 0;
            while (lus < brut.Length)
            {
                var n = zlib.Read(brut, lus, brut.Length - lus);
                if (n == 0)
                {
                    return null;
                }

                lus += n;
            }

            return zlib.ReadByte() == -1 && SHA256.HashData(brut).AsSpan().SequenceEqual(empreinte) ? brut : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or OverflowException)
        {
            return null;
        }
    }

    private static readonly string[] Classes = ["warrior", "rogue", "sorcerer", "monk", "bard", "barbarian"];

    /// <summary>Les heros de la liste du groupe (<c>roster</c>) ; null si le fichier n'est pas un groupe lisible. Pur.</summary>
    public static IReadOnlyList<HerosDuGroupe>? Lire(byte[] fichier)
    {
        if (Deballer(fichier) is not { } brut)
        {
            return null;
        }

        try
        {
            var l = new Lecteur(brut);
            var magie = Encoding.ASCII.GetString(l.Raw(4));
            var v3 = magie == "NPB3";
            var proprietaires = v3 || magie == "NPB2";
            if (!proprietaires && magie != "NPAB")
            {
                return null;
            }

            if (v3)
            {
                l.Texte();
            }

            l.U32();
            l.Raw(32);
            l.Raw(32);
            l.U8();
            l.Raw(7);
            if (l.U8() != 0)
            {
                l.Raw(16);
                l.Blob(4096);
                var parties = l.U8();
                for (var i = 0; i < parties; i++)
                {
                    if (proprietaires)
                    {
                        l.Texte();
                    }

                    if (v3)
                    {
                        l.Texte();
                    }

                    l.U8();
                    l.U8();
                    l.Blob(4096);
                    l.Blob(BrutMax);
                }
            }

            var heros = new List<HerosDuGroupe>();
            var entrees = l.U8();
            for (var i = 0; i < entrees; i++)
            {
                var proprietaire = proprietaires ? l.Texte() : string.Empty;
                var heritage = v3 ? l.Texte() : string.Empty;
                var place = l.U8();
                var nomBrut = l.Raw(32);
                var fin = Array.IndexOf(nomBrut, (byte) 0);
                var classe = l.U8();
                var niveau = l.U8();
                var hero = l.Blob(4 * 1024 * 1024);
                l.Blob(8 * 1024 * 1024);
                if (place is < 1 or > 4 || classe > 5 || hero.Length == 0)
                {
                    return null;
                }

                heros.Add(new HerosDuGroupe(proprietaire, heritage, place, Encoding.UTF8.GetString(nomBrut, 0, fin < 0 ? 32 : fin), Classes[classe], niveau, hero));
            }

            return heros;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// LE HEROS QUE CE JOUEUR A JOUE : l'entree dont il est le proprietaire, JAMAIS celle qu'il a reprise d'un absent (<c>heritage</c> non vide : ce heros
    /// n'est pas le sien), et d'une classe de l'univers (warrior, rogue, sorcerer). Pur.
    /// </summary>
    public static HerosDuGroupe? DuJoueur(IReadOnlyList<HerosDuGroupe>? heros, string? poignee)
        => string.IsNullOrEmpty(poignee) ? null
            : heros?.FirstOrDefault(h => string.Equals(h.Proprietaire, poignee, StringComparison.Ordinal) && h.Heritage.Length == 0 && HavrePur.ClasseConnue(h.Classe) is not null);
}

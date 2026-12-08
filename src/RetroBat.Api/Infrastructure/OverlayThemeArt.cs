using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace RetroBat.Api.Infrastructure;

/// <summary>Drawing resources borrowed by the controls of one overlay, released on a theme change or when the window closes.</summary>
internal sealed class OverlayThemeArt : IDisposable
{
    private NelfePlayViewStyle? _view;
    private readonly Dictionary<(string Role, float Points, FontStyle Style), Font> _fonts = new();
    private readonly Dictionary<string, Bitmap?> _images = new();

    private readonly List<IDisposable> _previous = new();

    public void Select(NelfePlayViewStyle view)
    {
        if (ReferenceEquals(view, _view)) return;
        // Labels/PictureBoxes still borrow the old objects until the caller has finished applying the new view.
        foreach (var item in _previous) item.Dispose();
        _previous.Clear();
        _previous.AddRange(_fonts.Values);
        _previous.AddRange(_images.Values.OfType<Bitmap>());
        _fonts.Clear();
        _images.Clear();
        _view = view;
    }

    // All fonts cached here belong to this window, including the frames of a countdown.
    public Font LabelFont(string role, float points, FontStyle style = FontStyle.Regular)
    {
        var key = (role, points, style);
        if (!_fonts.TryGetValue(key, out var font))
        {
            font = _view?.Font(role, points, style, GraphicsUnit.Point) ?? new Font("Segoe UI", points, style);
            _fonts.Add(key, font);
        }
        return font;
    }

    public Bitmap? ImageFor(string role)
    {
        if (_images.TryGetValue(role, out var cached)) return cached;
        Bitmap? image = null;
        if (_view?.AssetPath("images", role) is { } path)
        {
            try
            {
                using var source = Image.FromFile(path);
                image = new Bitmap(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                          or OutOfMemoryException or System.Runtime.InteropServices.ExternalException) { }
        }
        _images.Add(role, image);
        return image;
    }

    // Carbon's menu.xml specifies the same source and destination corner size (32 px) as ES NinePatchComponent.
    public bool DrawFrame(Graphics g, Rectangle area, Color tint)
    {
        if (ImageFor("frame") is not { } image || area.Width < 3 || area.Height < 3 || image.Width < 3 || image.Height < 3) return false;
        int corner = (int)(_view?.Number("frameCorner", 32, 1, 128) ?? 32);
        int sx = Math.Min(corner, (image.Width - 1) / 2), sy = Math.Min(corner, (image.Height - 1) / 2);
        int dx = Math.Min(sx, (area.Width - 1) / 2), dy = Math.Min(sy, (area.Height - 1) / 2);
        int[] xs = [0, sx, image.Width - sx, image.Width], ys = [0, sy, image.Height - sy, image.Height];
        int[] xd = [area.Left, area.Left + dx, area.Right - dx, area.Right], yd = [area.Top, area.Top + dy, area.Bottom - dy, area.Bottom];
        using var colors = new ImageAttributes();
        colors.SetColorMatrix(new ColorMatrix { Matrix00 = tint.R / 255f, Matrix11 = tint.G / 255f, Matrix22 = tint.B / 255f, Matrix33 = tint.A / 255f });
        colors.SetWrapMode(WrapMode.TileFlipXY);
        for (int y = 0; y < 3; y++)
        for (int x = 0; x < 3; x++)
        {
            g.DrawImage(image, Rectangle.FromLTRB(xd[x], yd[y], xd[x + 1], yd[y + 1]),
                xs[x], ys[y], xs[x + 1] - xs[x], ys[y + 1] - ys[y], GraphicsUnit.Pixel, colors);
        }
        return true;
    }

    public void Dispose()
    {
        foreach (var item in _previous) item.Dispose();
        _previous.Clear();
        foreach (var font in _fonts.Values) font.Dispose();
        foreach (var image in _images.Values) image?.Dispose();
        _fonts.Clear();
        _images.Clear();
        _view = null;
    }
}

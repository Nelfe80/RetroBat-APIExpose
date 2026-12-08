using System.Globalization;
using System.Text;
using System.Text.Json;
using RetroBat.Api.Infrastructure;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

namespace RetroBat.Api.Leaderboard;

public sealed record EsReturnedGame(string Epoch, ulong Session, string System, string Rom)
{
    internal static EsReturnedGame? FromLaunch(JsonElement page, string epoch, string system, string rom, string id)
    {
        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("epoch", out var e) ||
            e.ValueKind != JsonValueKind.String || !e.ValueEquals(epoch) || !page.TryGetProperty("reset", out var reset) || reset.ValueKind != JsonValueKind.False ||
            !page.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return null;

        foreach (var ev in events.EnumerateArray())
        {
            if (ev.ValueKind == JsonValueKind.Object && ev.TryGetProperty("event", out var name) && name.ValueKind == JsonValueKind.String &&
                name.ValueEquals("game-launching") && Args(ev, 4) is { } args && args[3] == id && args[1] == system &&
                SamePath(rom, args[0]) && ev.TryGetProperty("sequence", out var seq) &&
                seq.ValueKind == JsonValueKind.Number && seq.TryGetUInt64(out var n) && n > 0)
                return new(epoch, n, system, rom);
        }
        return null;
    }

    internal bool IsRestored(EsPresentationContext context)
    {
        if (Epoch != context.Epoch || !MatchesSelection(context, System, Rom)) return false;
        if (!context.State.TryGetProperty("lifecycle", out var life) || life.ValueKind != JsonValueKind.Object ||
            !life.TryGetProperty("event", out var name) || name.ValueKind != JsonValueKind.String || !name.ValueEquals("frontend-restored") ||
            Args(life, 3) is not { } args) return false;
        return args[0] == Session.ToString(CultureInfo.InvariantCulture) && args[2] == System && SamePath(args[1], Rom);
    }

    internal static bool SamePath(string a, string b) => !string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) &&
        string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    internal static bool MatchesSelection(EsPresentationContext context, string system, string rom)
        => context.SelectionSequence > 0 && context.State.TryGetProperty("selection", out var selection) &&
           Args(selection, 5) is { } a && a[0] == "gamelist" && a[3] == system && SamePath(a[4], rom);

    internal static string[]? Args(JsonElement ev, int count)
        => ev.ValueKind == JsonValueKind.Object && ev.TryGetProperty("args", out var args) &&
           args.ValueKind == JsonValueKind.Array && args.GetArrayLength() == count &&
           args.EnumerateArray().All(a => a.ValueKind == JsonValueKind.String)
            ? args.EnumerateArray().Select(a => a.GetString()!).ToArray() : null;
}

internal sealed record NativeSceneView(object Definition, object Patch, Action<string> OnAction);

internal static class NativeSceneViews
{
    internal static NativeSceneView? Build(ContenuMultiplayer content, EsPresentationContext context, string id, NelfePlayViewStyle? style = null)
    {
        if (content.Fin is not { EsReturn: { } game, NativeAction: { } onAction, SansBoutons: false } fin ||
            !game.IsRestored(context) || fin.Joueurs.Count is < 1 or > 4 || fin.Progression is not null) return null;
        style ??= NelfePlayThemeViews.Get("results");
        var menu = style.Flag("menu", false);
        var viewport = style.Region("content") ?? new ThemeRegion(0, 0, 1, 1);
        ThemeRegion Place(double x, double y, double w, double h)
            => new(viewport.X + x * viewport.W, viewport.Y + y * viewport.H, w * viewport.W, h * viewport.H);

        string GaugeColor(int seat) => menu ? seat switch
        {
            1 => style.Color("accent", "3675CAFF"), 2 => style.Color("group", "5178C3FF"),
            3 => style.Color("title", "FAFAFAFF"), _ => style.Color("text", "969696FF")
        } : StylesDesEcrans.CouleurDeLaPlace(seat) + "FF";
        var header = style.Region("header");
        var players = style.Region("players");
        ThemeRegion ElementArea(string key, double x, double y, double w, double h)
        {
            ThemeRegion? target = null;
            ThemeRegion origin = new(0, 0, 1, 1);
            if (key.StartsWith("player", StringComparison.Ordinal))
            {
                target = players;
                origin = new(.05, .16, .90, .56);
            }
            else if (key is "logo" or "game" or "title")
            {
                target = header;
                origin = new(0, 0, 1, .145);
            }
            return target is null ? Place(x, y, w, h) :
                Place(target.X + (x - origin.X) / origin.W * target.W, target.Y + (y - origin.Y) / origin.H * target.H,
                    w / origin.W * target.W, h / origin.H * target.H);
        }

        var elements = new List<object>();
        bool fits = true;
        void Text(string key, string? text, double x, double y, double w, double h, double size)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (Encoding.UTF8.GetByteCount(text) > 2048) { fits = false; return; }
            var area = ElementArea(key, x, y, w, h);
            var isTitle = key is "title" or "confirm";
            var group = key.StartsWith("player", StringComparison.Ordinal) && key.EndsWith("name", StringComparison.Ordinal);
            var color = menu ? style.Color(isTitle ? "title" : group ? "group" : "text", isTitle ? "FAFAFAFF" : "969696FF") :
                isTitle ? style.Color("accent", "FFFFFFFF") : style.Color("text", "FFFFFFFF");
            var fontSize = menu ? style.Number(isTitle ? "titleSize" : group ? "groupSize" : "bodySize",
                isTitle ? .034 : group ? .018 : .026, .007, .12) : size * area.H / h;
            var element = JsonSerializer.SerializeToNode(new { id = key, type = "text", x = area.X, y = area.Y, w = area.W, h = area.H,
                text, align = menu && key.StartsWith("player", StringComparison.Ordinal) ? "left" : "center",
                fontSize = Math.Min(.25, menu ? Math.Min(fontSize, area.H * .78) : fontSize), color })!.AsObject();
            var role = isTitle || group ? "title" : "body";
            if (style.AssetPath("fonts", role) is not null) element["fontRole"] = role;
            elements.Add(element);
        }
        void Image(string key, string? path, double x, double y, double w, double h)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return;
            var area = key == "backdrop" ? new ThemeRegion(x, y, w, h) : ElementArea(key, x, y, w, h);
            elements.Add(new { id = key, type = "image", x = area.X, y = area.Y, w = area.W, h = area.H, path });
        }
        if (menu)
        {
            elements.Add(new { id = "backdrop", type = "rect", x = 0, y = 0, w = 1, h = 1, color = style.Color("backdrop", "051222FF") });
            elements.Add(new { id = "shade", type = "rect", x = viewport.X, y = viewport.Y, w = viewport.W, h = viewport.H,
                color = style.Color("shade", "242424FF") });
        }
        else
        {
            Image("backdrop", fin.Fanart, 0, 0, 1, 1);
            elements.Add(new { id = "shade", type = "rect", x = 0, y = 0, w = 1, h = 1, color = style.Color("shade", "101928E8") });
            Image("logo", fin.Logo, .015, .02, .14, .105);
        }
        Text("title", menu ? fin.Titre.ToUpperInvariant() : fin.Titre, .165, .02, .67, .07, .055);
        Text("game", Join(menu ? fin.Textes.FinDePartie : null, fin.Jeu, fin.Duree, fin.Badge), .03, .095, .94, .045, .03);
        for (var i = 0; i < fin.Joueurs.Count; i++)
        {
            var player = fin.Joueurs[i];
            var width = .9 / fin.Joueurs.Count;
            var x = .05 + i * width;
            var key = "player" + i;
            if (player.Coequipiers is { Count: > 2 } || player.Mesures.Count > 6) return null;
            if (menu)
            {
                var columns = Math.Min(2, fin.Joueurs.Count);
                var rows = (fin.Joueurs.Count + columns - 1) / columns;
                width = .90 / columns;
                x = .05 + i % columns * width;
                var height = .56 / rows;
                var top = .16 + i / columns * height;
                void Rule(string edge, double left, double y, double w, double h)
                {
                    var r = ElementArea(key, left, y, w, h);
                    elements.Add(new { id = key + edge, type = "rect", x = r.X, y = r.Y, w = r.W, h = r.H,
                        color = style.Color("grid", "FFFFFF08") });
                }
                Rule("top", x, top, width, .001);
                Rule("left", x, top, .001, height);
                var card = CarteDeBilan(player, fin.Textes);
                var labels = card.Lines.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                var pad = width * .035;
                var left = x + pad;
                var available = width - 2 * pad;
                var pics = new[] { card.Portrait }.Concat(card.Team ?? []).Where(p => p != null && Path.IsPathFullyQualified(p) && File.Exists(p)).ToArray();
                if (pics.Length > 0)
                {
                    var thumb = Math.Min(available * .2, (height - 2 * pad) / pics.Length);
                    for (var k = 0; k < pics.Length; k++) Image(key + "pic" + k, pics[k], left, top + pad + k * thumb, thumb, thumb);
                    left += thumb + pad;
                    available -= thumb + pad;
                }
                var rowHeight = Math.Min(.063, (height - 2 * pad) / (1 + labels.Count));
                Text(key + "name", card.Title.ToUpperInvariant(), left, top + pad, available, rowHeight, .018);
                for (var j = 0; j < labels.Count; j++)
                    Text(key + "line" + j, labels[j], left, top + pad + (j + 1) * rowHeight, available, rowHeight, .026);
                continue;
            }
            Image(key + "portrait", player.Portrait, x + width * .35, .16, width * .3, .13);
            if (player.Coequipiers is { } team)
                for (var k = 0; k < team.Count; k++) Image(key + "team" + k, team[k], x + width * (.64 + .14 * k), .22, width * .13, .068);
            Text(key + "name", Join(player.Pastille, player.Pseudo, player.Personnage), x, .30, width, .055, .036);
            Text(key + "rank", Join(player.Gagnant ? fin.Textes.Vainqueur : "", player.Rang is { } rank ? "#" + rank : "",
                player.Lettre, string.IsNullOrEmpty(player.Cote) ? "" : player.PrefixeCote + player.Cote,
                player.Ecart, player.Distinction), x, .36, width, .06, .027);
            for (var j = 0; j < player.Mesures.Count; j++)
            {
                var measure = player.Mesures[j];
                var value = measure.Texte ?? measure.Valeur?.ToString(measure.Milliers ? "N0" : "0", CultureInfo.CurrentCulture);
                Text(key + "stat" + j, Join(measure.Libelle, value is null ? "" : value + measure.Suffixe),
                    x, .43 + .047 * j, width, .043, .026);
            }
        }
        var bottom = fin.MonScore is { } score ? Join(score.Libelle, score.Valeur, score.Ruban, score.Second, fin.Note) : fin.Note;
        if (!fin.ConfirmRematch) Text("note", bottom, .035, .715, .93, .056, .027);
        if (!fin.ConfirmRematch && fin.Jauge is { Parts.Count: 2 } gauge && gauge.Parts.All(p => double.IsFinite(p.Part) && p.Part is >= 0 and <= 1))
        {
            Text("ratioTitle", menu ? Join(gauge.Libelle, string.Join(" · ", gauge.Parts.Select(p => $"P{p.Place} {p.Part:P0}"))) :
                gauge.Libelle, .1, .767, .8, .031, .022);
            var area = Place(.15, .80, .70, .014);
            elements.Add(new { id = "ratio", type = "gauge", x = area.X, y = area.Y, w = area.W, h = area.H,
                value = gauge.Parts[0].Part, color = GaugeColor(gauge.Parts[0].Place),
                trackColor = GaugeColor(gauge.Parts[1].Place) });
        }
        else if (!fin.ConfirmRematch && fin.Jauge is { Parts.Count: > 2 } ratio)
        {
            if (ratio.Parts.Count > 4 || ratio.Parts.Any(p => !double.IsFinite(p.Part) || p.Part < 0 || p.Part > 1)) return null;
            Text("ratioTitle", menu ? Join(ratio.Libelle, string.Join(" · ", ratio.Parts.Select(p => $"P{p.Place} {p.Part:P0}"))) :
                ratio.Libelle, .1, .767, .8, .031, .022);
            var total = ratio.Parts.Sum(p => p.Part);
            var x = .15;
            for (var j = 0; j < ratio.Parts.Count && total > 0; j++)
            {
                var part = ratio.Parts[j];
                var width = .7 * part.Part / total;
                if (width <= 0) continue;
                var area = Place(x, .80, width, .014);
                elements.Add(new { id = "ratio" + j, type = "rect", x = area.X, y = area.Y, w = area.W, h = area.H,
                    color = GaugeColor(part.Place) });
                x += width;
            }
        }
        if (fin.ConfirmRematch) Text("confirm", fin.Textes.Revanche + " ?", .10, .74, .8, .071, .045);
        var actions = new[] { new { id = "dismiss", label = fin.Textes.Quitter }, new {
            id = fin.ConfirmRematch ? "rematch" : "prepare-rematch", label = fin.Textes.Revanche } };
        if (actions.Any(a => string.IsNullOrWhiteSpace(a.label) || Encoding.UTF8.GetByteCount(a.label) > 160)) return null;
        if (!fits || elements.Count > 64 || fin.Classement is { Count: > 0 }) return null;
        var layout = new { elements, fadeMs = (int)style.Number("fadeMs", 150, 0, 1000) };
        return new(new { id, phase = "result", selectionSequence = context.SelectionSequence,
            session = game.Session, leaseSeconds = 15, layout, actions }, new { layout, actions }, onAction);
    }

    private static string Join(params string?[] labels) => string.Join(" · ", labels.Where(s => !string.IsNullOrWhiteSpace(s)));
}

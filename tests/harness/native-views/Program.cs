using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;
using static RetroBat.Api.Leaderboard.LeaderboardOverlayService;

if (args is ["--carbon-bezel", var gamePath, var gameStyle])
{
    var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"), optional: true).Build();
    var configured = config.GetSection("ApiExpose").Get<ApiExposeOptions>() ?? new ApiExposeOptions();
    NelfePlayThemeViews.Configure(new Options(configured));
    CarbonBezelProof.Write(gamePath, gameStyle);
    return;
}

if (args is ["--capture-bezel", var expectedPng, var screenshot])
{
    CarbonBezelProof.Capture(expectedPng, screenshot);
    return;
}

if (args is ["--game-windows", var gameEvidence])
{
    CarbonGameOverlaysProof.Capture(Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.EmulationStationThemesRoot, "es-theme-carbon"), gameEvidence);
    return;
}

var rom = Path.GetFullPath(args[0]).Replace('\\', '/');
var evidence = args[1];
using var es = Process.GetProcessById(int.Parse(args[2]));
var client = new EsNativePresentationClient();
var options = new ApiExposeOptions();
options.EsController.Enabled = true;
options.EsController.Backend = "keyboard";
options.EsController.NativePresentation.Enabled = true;
var monitor = new Options(options);
var messages = new NativePresentationMessages(client, monitor, new Lifetime(), NullLogger<NativePresentationMessages>.Instance);
var overlay = new LeaderboardOverlayService(NullLogger<LeaderboardOverlayService>.Instance, client, monitor, messages);
var input = new ConcurrentQueue<EsPresentationEvent>();
overlay.NativeInput += input.Enqueue;
using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    { BaseAddress = new Uri("http://127.0.0.1:1234/"), Timeout = TimeSpan.FromSeconds(4) };
var start = await http.GetFromJsonAsync<JsonElement>("events");
var epoch = start.GetProperty("epoch").GetString()!;
ulong after = start.GetProperty("latest").GetUInt64();
var carbon = Environment.GetEnvironmentVariable("VIEW_THEME") == "carbon";
var style = carbon ? EsMenuStyle.Lire() : new EsMenuStyle();
if (carbon)
{
    var legend = NelfePlayThemeViews.Get("reacts").Region("legend");
    if (style.ThemeSet != "es-theme-carbon" || legend is null)
    {
        var settings = RetroBat.Domain.Paths.RetroBatPaths.EmulationStationSettingsPath;
        var view = Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.EmulationStationThemesRoot, "es-theme-carbon", "nelfeplay", "reacts.json");
        throw new InvalidDataException($"Carbon theme resolution failed. Menu theme '{style.ThemeSet}', " +
            $"settings '{settings}' (exists={File.Exists(settings)}), Reacts '{view}' (exists={File.Exists(view)}), legend={legend}.");
    }
}
var help = new[] { new Aide("back", "Return") };

async Task<EsPresentationEvent> Event(string name, Func<string[], bool>? predicate = null, int seconds = 18)
{
    var timer = Stopwatch.StartNew();
    while (timer.Elapsed.TotalSeconds < seconds)
    {
        var page = await http.GetFromJsonAsync<JsonElement>($"events?epoch={epoch}&after={after}");
        if (page.GetProperty("epoch").GetString() != epoch || page.GetProperty("reset").GetBoolean())
            throw new InvalidDataException("ES journal reset during " + name);
        foreach (var row in page.GetProperty("events").EnumerateArray())
        {
            var values = row.GetProperty("args").Deserialize<string[]>()!;
            if (row.GetProperty("event").GetString() == name && (predicate is null || predicate(values)))
            {
                after = row.GetProperty("sequence").GetUInt64();
                Console.WriteLine($"{after} {name} {string.Join(" ", values)}");
                return new(after, name, values);
            }
        }
        await Task.Delay(100);
    }
    throw new TimeoutException($"ES did not publish {name} after {after}.");
}

async Task Input(string key)
{
    using var response = await http.PostAsync("input", new StringContent(key));
    response.EnsureSuccessStatusCode();
}

async Task Wait(Func<bool> condition, string label)
{
    for (int i = 0; i < 140; i++)
    {
        if (condition()) return;
        await Task.Delay(100);
    }
    throw new TimeoutException(label);
}

async Task Capture(string name)
{
    await Task.Delay(400);
    es.Refresh();
    var window = es.MainWindowHandle;
    if (window == IntPtr.Zero || !ProbeWindow.GetClientRect(window, out var r)) throw new IOException("No live ES window");
    var origin = new Point();
    if (!ProbeWindow.ClientToScreen(window, ref origin)) throw new IOException("ES window position unavailable");
    using var bitmap = new Bitmap(r.Right, r.Bottom);
    using var g = Graphics.FromImage(bitmap);
    g.CopyFromScreen(origin.X, origin.Y, 0, 0, bitmap.Size);
    bitmap.Save(Path.Combine(evidence, name + ".png"), ImageFormat.Png);
}

async Task CheckPanel(string name, Action show, Action? refresh = null, string? hostMenu = null)
{
    show();
    var opened = await Event("panel-opened");
    var wire = opened.Args[0];
    var instance = opened.Sequence.ToString();
    await Wait(() => overlay.NativeCurrentPanel is not null && overlay.NativeOwnsInput, "API did not acquire " + name);
    var viewId = overlay.NativeCurrentPanel!.Id;
    if (hostMenu is not null)
    {
        await Event("game-options-focus", a => a.SequenceEqual(new[] { hostMenu, "menu" }));
        await Wait(() => !overlay.ANousLaMain, "API must leave input with the host menu");
        await Capture(name + "-menu");
        await Input("left");
        await Event("game-options-focus", a => a.SequenceEqual(new[] { hostMenu, "panel" }));
        await Wait(() => overlay.ANousLaMain, "API did not receive focus from the host game menu");
    }
    await Capture(name);
    await Input("down");
    var down = await Event("panel-input", a => a.Length == 5 && a[0] == wire && a[2] == "down" && a[3] == "press" && a[4] == instance);
    await Wait(() => input.Any(e => e.Sequence == down.Sequence && e.Args[0] == viewId), "API did not receive " + name + " navigation");
    if (refresh is not null)
    {
        refresh();
        await Event("panel-updated", a => a[0] == wire && a[^1] == instance);
        await Capture(name + "-updated");
    }
    await Input("b");
    var back = await Event("panel-input", a => a.Length == 5 && a[0] == wire && a[2] == "back" && a[3] == "press" && a[4] == instance);
    await Wait(() => input.Count(e => e.Sequence == back.Sequence && e.Args[0] == viewId) == 1, "API did not receive bound Back");
    // The dedicated Escape key bypasses declarative bindings and closes the real panel.
    await Input("select");
    var close = await Event("panel-closed", a => a.SequenceEqual(new[] { wire, instance, "back" }));
    await Wait(() => input.Count(e => e.Sequence == close.Sequence) == 1 && !overlay.NativeOwnsInput,
        "API did not release the panel after Back");
    if (input.Count(e => e.Sequence == down.Sequence) != 1) throw new InvalidDataException("Duplicate navigation");
    overlay.Fermer();
}

var ranking = new Contenu("Pair", ["World", "Local"], 0,
    [new(1, "Ada", 2400, "Paris", "FR", "Room 1", true, null, "Today", true),
     new(2, "Sam", 1800, "Bern", "CH", "Room 2", true, null, "Today", false)],
    0, "", false, true, help, [], "World Scoring", "Replay", "Podium", "Ranking",
    ["First", "Second"], "Challenge", "My place", "Follow", "Following", false, "a", "x") { NativeRom = rom };
await CheckPanel("01-world-scoring", () => overlay.Ouvrir(style, ranking),
    () => overlay.Montrer(ranking with { LigneCourante = 1 }));
var players = new ContenuMultiplayer(["Room", "Friends"], 0, true, "Co-op", "NES", "2/2", null,
    [new("Ada", "FR", "FF3300", true, true, true, 4, "Host", Place: 1),
     new("Sam", "CH", "0088FF", false, false, true, 4, "Guest", Place: 2)],
    0, "", "Ready", help, Disposition: DispositionDesJoueurs.Colonnes) { NativeRoom = "room-17", NativeRom = rom };
await CheckPanel("02-multiplayer", () => overlay.OuvrirMultiplayer(style, players));

// A running countdown must remain live above the cabinet. Starting from a focused ES pane,
// retire its instance, show the real WinForms window and verify which HWND actually owns input.
overlay.OuvrirMultiplayer(style, players);
var countdownPanel = await Event("panel-opened");
await Wait(() => overlay.NativeCurrentPanel is not null && overlay.ANousLaMain, "ES pane did not own input before countdown");
overlay.MontrerMultiplayer(players with { DecompteFinUtc = DateTime.UtcNow.AddMinutes(1) });
await Event("panel-closed", a => a[0] == countdownPanel.Args[0] && a[1] == countdownPanel.Sequence.ToString());
await Wait(() => !overlay.NativeOwnsInput && overlay.ANousLaMain && overlay.EstAuPremierPlan(),
    "Countdown moved to WinForms without acquiring the foreground");
await Capture("02-multiplayer-countdown-windows");
overlay.Fermer();
await Wait(() => !overlay.Affiche && !overlay.EstAuPremierPlan(), "WinForms did not return the foreground after countdown");

var adventure = players with { NativeFamily = "adventure", Onglets = ["Adventure", "Friends"],
    ListeDAventures = [new("First stage", "Ready", "NES"), new("Next stage", "Locked", "NES")] };
await CheckPanel("03-adventure", () => overlay.OuvrirMultiplayer(style, adventure));
var challenges = new ContenuDefis(["Trials", "Records"], 0, true, false, ["Rule", "Best"],
    [new("Time attack", "One life", "01:42"), new("High score", "Two lives", "7200")], 0, [], null, help) { NativeRom = rom };
await CheckPanel("04-challenges", () => overlay.OuvrirDefis(style, challenges));

// /input sends a complete tap. Hold physical Enter across frames to enter the real Extended menu.
EsPresentationEvent menu;
ProbeWindow.keybd_event(0x0D, 0x1C, 0, UIntPtr.Zero);
try
{
    menu = await Event("game-options-opened", a => a.Length == 3 && a[0] == "nes" && EsReturnedGame.SamePath(a[1], rom));
}
finally { ProbeWindow.keybd_event(0x0D, 0x1C, 2, UIntPtr.Zero); }
await CheckPanel("04-extended-dock", () => overlay.Ouvrir(style, ranking), hostMenu: menu.Sequence.ToString());
await Input("b");
await Event("game-options-closed", a => a.Length == 1 && a[0] == menu.Sequence.ToString());

if (!await messages.TryShowAsync(false, "Session ready", default)) throw new InvalidDataException("API declined toast");
var toast = await Event("overlay-opened");
if (messages.OwnsInput) throw new InvalidDataException("Toast took input");
await Capture("05-notification");
await Event("overlay-closed", a => a[0] == toast.Args[0] && a[1] == toast.Sequence.ToString());
if (!await messages.TryShowAsync(true, "Continue?", default)) throw new InvalidDataException("API declined message box");
var dialog = await Event("panel-opened");
await Capture("06-dialog");
await Input("b");
await Event("panel-closed", a => a[0] == dialog.Args[0] && a[2] == "back");
await Wait(() => !messages.OwnsInput, "API retained input after dismissal");

var scope = await client.ProbeAsync("theme-data") ?? throw new InvalidOperationException("Theme capability missing");
await Capture("07-theme-before");
var selectedGame = new MultiplayerInstalledGame(new MultiplayerGame { Id = "nes/pair", Name = "Pair" }, rom, null, "pair-fixture");
var values = NelfePlayThemePresentation.Values(selectedGame, new MultiplayerEtat([], [], null, DateTime.UtcNow));
if (!await client.ThemeDataAsync(scope, new { selectionSequence = scope.SelectionSequence, values }))
    throw new InvalidDataException("ES rejected selection-scoped theme data");
await Capture("07-theme");
if (!await client.ThemeDataAsync(scope, new { selectionSequence = scope.SelectionSequence, values = new Dictionary<string, object>() }))
    throw new InvalidDataException("ES failed to clear theme fields");
await Capture("07-theme-cleared");
(int Badge, int Title) ThemePixels(string name)
{
    using var frame = new Bitmap(Path.Combine(evidence, name + ".png"));
    int badge = 0, title = 0;
    for (int y = frame.Height / 8; y < frame.Height * 3 / 4; y += 2)
        for (int x = frame.Width / 2; x < frame.Width; x += 2)
        {
            var p = frame.GetPixel(x, y);
            if (p.R > 180 && p.G < 60 && p.B is > 65 and < 145) badge++;
            if (p.R < 80 && p.G > 170 && p.B > 170) title++;
        }
    return (badge, title);
}
if (!carbon)
{
    var before = ThemePixels("07-theme-before");
    var rendered = ThemePixels("07-theme");
    var cleared = ThemePixels("07-theme-cleared");
    Console.WriteLine($"Theme pixels (badge, title): {before} -> {rendered} -> {cleared}");
    if (rendered.Badge < Math.Max(before.Badge, cleared.Badge) + 100 || rendered.Title < Math.Max(before.Title, cleared.Title) + 5)
        throw new InvalidDataException("NelfePlay theme fields did not produce the expected badge and title pixels.");

}
else
{
    // Verify that ES displays what the active theme file requested. All edits are confined
    // to the runner's disposable RetroBat installation.
    var file = Path.Combine(RetroBat.Domain.Paths.RetroBatPaths.EmulationStationThemesRoot,
        "es-theme-carbon", "nelfeplay", "notification.json");
    var original = File.ReadAllText(file);
    try
    {
        var view = System.Text.Json.Nodes.JsonNode.Parse(original)!;
        view["colors"]!["background"] = "09F136FF";
        File.WriteAllText(file, view.ToJsonString());
        await Task.Delay(1200);
        if (!await messages.TryShowAsync(false, "Carbon theme check", default)) throw new InvalidOperationException("Missing Carbon overlay");
        var instance = await Event("overlay-opened");
        await Capture("07-carbon-edited-notice");
        using var frame = new Bitmap(Path.Combine(evidence, "07-carbon-edited-notice.png"));
        int matches = 0;
        for (int y = 0; y < frame.Height; y += 2)
            for (int x = 0; x < frame.Width; x += 2)
            {
                var c = frame.GetPixel(x, y);
                if (Math.Abs(c.R - 9) < 4 && Math.Abs(c.G - 241) < 4 && Math.Abs(c.B - 54) < 4) matches++;
            }
        if (matches < 120) throw new InvalidDataException("The modified Carbon notification was not displayed by ES.");
        await Event("overlay-closed", a => a[0] == instance.Args[0]);
    }
    finally { File.WriteAllText(file, original); }
}

if (carbon)
{
    var caps = await http.GetFromJsonAsync<JsonElement>("caps");
    if (caps.TryGetProperty("PresentationMenuFonts", out var fonts) && fonts.ValueKind == JsonValueKind.True)
        await CheckMenuFonts();
}

async Task CheckMenuFonts()
{
    // Every pixel outside the glyphs is opaque black. No game media, transition or selection
    // animation can make two identical fonts pass the comparison.
    object Layout(string role) => new { fadeMs = 0, elements = new object[]
    {
        new { id = "background", type = "rect", x = 0, y = 0, w = 1, h = 1, color = "000000FF" },
        new { id = "sample", type = "text", x = .05, y = .35, w = .90, h = .30,
            text = "Cabin AgMW 8130", align = "center", fontSize = .095, color = "FFFFFFFF", fontRole = role }
    } };
    bool[] GlyphMask(string capture)
    {
        using var frame = new Bitmap(Path.Combine(evidence, capture + ".png"));
        int left = frame.Width / 20, right = frame.Width - left, top = frame.Height * 35 / 100, bottom = frame.Height * 65 / 100;
        var mask = new bool[(right - left) * (bottom - top)];
        int index = 0;
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
            {
                var pixel = frame.GetPixel(x, y);
                mask[index++] = pixel.R > 128 && pixel.G > 128 && pixel.B > 128;
            }
        return mask;
    }

    var context = await client.ProbeAsync("overlay") ?? throw new InvalidOperationException("Carbon menu font overlay unavailable.");
    var id = "fontproof." + Guid.NewGuid().ToString("N");
    var opened = await client.OpenAsync(context, "overlay", id, new { id, leaseSeconds = 15, layout = Layout("title") });
    var session = opened.Session ?? throw new InvalidOperationException("ES did not open the Carbon font proof overlay.");
    try
    {
        await Capture("07-carbon-font-title");
        if (!await session.PatchAsync(new { layout = Layout("body") }))
            throw new InvalidDataException("ES rejected the body font patch.");
        await Capture("07-carbon-font-body");
        if (!await session.PatchAsync(new { layout = Layout("title") }))
            throw new InvalidDataException("ES rejected the restored title font patch.");
        await Capture("07-carbon-font-restored");

        var title = GlyphMask("07-carbon-font-title");
        var body = GlyphMask("07-carbon-font-body");
        var restored = GlyphMask("07-carbon-font-restored");
        if (title.Length != body.Length || title.Length != restored.Length)
            throw new InvalidDataException("The ES screen dimensions changed during the Carbon font comparison.");
        int titlePixels = title.Count(p => p), bodyPixels = body.Count(p => p);
        int different = 0, drift = 0;
        for (int i = 0; i < title.Length; i++)
        {
            if (title[i] != body[i]) different++;
            if (title[i] != restored[i]) drift++;
        }
        if (Math.Min(titlePixels, bodyPixels) < 150 || different < Math.Max(80, titlePixels / 20) || drift > different / 8)
            throw new InvalidDataException($"Carbon menu font comparison failed: title={titlePixels}, body={bodyPixels}, changed={different}, restored drift={drift}.");
        Console.WriteLine($"PASS PresentationMenuFonts: Carbon title/body glyphs changed at {different} pixels, restored title drift={drift}.");
    }
    finally
    {
        if (!await session.CloseAsync()) throw new InvalidOperationException("ES did not close the Carbon font proof overlay.");
    }
}

using (var response = await http.PostAsync("launch", new StringContent(rom))) response.EnsureSuccessStatusCode();
var launch = await Event("game-launching", a => a.Length >= 2 && EsReturnedGame.SamePath(a[0], rom) && a[1] == "nes", 30);
await Wait(() => Process.GetProcessesByName("retroarch").Any(p => { p.Dispose(); return true; }), "RetroArch did not start");
using var stop = new CancellationTokenSource();
var quit = Task.Run(async () =>
{
    using var socket = new UdpClient();
    var packet = Encoding.ASCII.GetBytes("QUIT\n");
    while (!stop.IsCancellationRequested)
    {
        await socket.SendAsync(packet, packet.Length, "127.0.0.1", 55481);
        await Task.Delay(300);
    }
});
try
{
    await Event("frontend-restored", a => a.Length == 3 && a[0] == launch.Sequence.ToString() && EsReturnedGame.SamePath(a[1], rom), 40);
}
finally { stop.Cancel(); await quit; }

var actions = new ConcurrentQueue<string>();
var result = new EcranDeFin("room-17", "coop", "Results", "Pair", "00:12", null,
    [new(1, "Ada", "", null, "", "", "", true, 1, "Victory", []),
     new(2, "Sam", "", null, "", "", "", false, 2, "", [])], null, "Session complete", "Co-op",
    new("Game over", "Winner", "", "Hold", "Rematch", "Exit"), "a", "b")
    { EsReturn = new(epoch, launch.Sequence, "nes", rom), NativeAction = actions.Enqueue };
overlay.OuvrirMultiplayer(style, players with { PleinEcran = true, Fin = result });
var presented = await Event("scene-presented");
await Capture("08-results");
await Input("b");
await Event("scene-closed", a => a[0] == presented.Args[0] && a[2] == "back");
await Wait(() => actions.Count(x => x == "dismiss") == 1, "API did not receive results dismissal");
overlay.Fermer();
Console.WriteLine("PASS: four production panels, routed input and Back, snapshot, toast, dialog, theme, real game return and results.");

sealed class Options(ApiExposeOptions value) : IOptionsMonitor<ApiExposeOptions>
{
    public ApiExposeOptions CurrentValue => value;
    public ApiExposeOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<ApiExposeOptions, string?> listener) => null;
}

sealed class Lifetime : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => default;
    public CancellationToken ApplicationStopping => default;
    public CancellationToken ApplicationStopped => default;
    public void StopApplication() { }
}

static class ProbeWindow
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] internal static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] internal static extern bool GetClientRect(IntPtr hWnd, out Rect rect);
    [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr hWnd, ref Point point);
}

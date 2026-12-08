using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using RetroBat.Api.Infrastructure;
using RetroBat.Api.Multiplayer;
using RetroBat.Api.Leaderboard;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class NativeMultiplayerLaunchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string Rom => Path.Combine(_dir, "Jeu (Europe).zip");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static JsonElement Element(object value) => JsonSerializer.SerializeToElement(value, Json);

    private MultiplayerManifest Manifest(string role = "host")
    {
        var game = new MultiplayerGame { Players = 2, SeatPorts = [[1], [2, 16]] };
        var netplay = role == "host" ? MultiplayerLaunchPlan.ArgumentsHote("Nelfe_12", "player123", "observer123", "madrid")
            : MultiplayerLaunchPlan.ArgumentsInvite("Nelfe_12", new() { Relay = "127.0.0.1", Port = 55436, Session = "session42", PlayerPassword = "player123" });
        var options = MultiplayerLaunchPlan.OptionsDuLancement(game, 2, netplay, 2, "nelfeplay", null, MultiplayerSucces.Hardcore)!;
        return Assert.IsType<MultiplayerManifest>(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", role, game.PortsDeLaPlace(2), options, true));
    }

    private JsonElement State(string system = "snes", string ready = "frontend-ready") => Element(new { epoch = "boot-1", latest = 55, state = new {
        availability = new { @event = ready }, selection = new { @event = "frontend-selection", args = new[] { "gamelist", "favorites", "favorites", system, Rom.Replace('\\', '/') } },
    } });

    [Theory]
    [InlineData("host", "netplay.password")]
    [InlineData("client", "netplaypass")]
    public void Le_descripteur_conserve_la_partie_complete(string role, string passwordKey)
    {
        var m = Manifest(role);
        Assert.Equal(1, m.Version);
        Assert.Equal("libretro", m.Emulator);
        Assert.Equal("snes9x", m.Core);
        Assert.Equal(role, m.Role);
        Assert.Equal(Rom, m.Rom);
        Assert.Equal([2, 16], m.Ports);
        Assert.True(m.RequireProxy);
        Assert.Equal("player123", m.Options[passwordKey]);
        Assert.Equal("Nelfe_12", m.Options["netplay.nickname"]);
        Assert.Equal("1", m.Options["retroachievements.hardcore"]);
        Assert.Equal("nelfeplay", m.Options["bezel"]);
        Assert.Equal("0", m.Options["OnScreenMsg"]);
        Assert.Equal("0", m.Options["autosave"]);
        Assert.DoesNotContain("netplaymode", m.Options.Keys);
        Assert.DoesNotContain("netplay_custom_slot", m.Options.Keys);
        if (role == "client")
        {
            Assert.Equal("session42", m.Options["netplaysession"]);
            Assert.Equal("55436", m.Options["netplayport"]);
        }
        else Assert.Equal("observer123", m.Options["netplay.spectatepassword"]);
    }

    [Fact]
    public void Une_option_non_couverte_ou_une_attribution_incoherente_garde_le_lancement_classique()
    {
        var netplay = MultiplayerLaunchPlan.ArgumentsHote("user", "player", "watch", "madrid");
        var tokens = new List<string>(netplay);
        tokens.AddRange(MultiplayerLaunchPlan.ArgumentsDeLaPlace([2]));
        Assert.NotNull(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", "host", [2], tokens, false));
        Assert.Null(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", "client", [2], tokens, false));
        Assert.Null(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", "host", [2, 12], tokens, false));
        Assert.Null(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", "host", [2], [.. tokens, "-shader", "special"], false));
        Assert.Null(MultiplayerManifest.FromPlan("snes", Rom, "snes9x", "host", [2], [.. tokens, "-netplay.port", "55"], false));
    }

    [Fact]
    public void Il_faut_un_opt_in_et_un_ES_pret_sur_le_meme_jeu_source()
    {
        var options = new ApiExposeOptions();
        Assert.False(NativeMultiplayerLaunch.Enabled(options, 2));
        options.EsController.NativeMultiplayerLaunch = true;
        Assert.False(NativeMultiplayerLaunch.Enabled(options, 2)); // dry-run
        options.EsController.Backend = "keyboard";
        Assert.True(NativeMultiplayerLaunch.Enabled(options, 2));
        Assert.False(NativeMultiplayerLaunch.Enabled(options, 3));
        Assert.False(NativeMultiplayerLaunch.Enabled(options, 1));
        options.TestMode.Enabled = true;
        Assert.False(NativeMultiplayerLaunch.Enabled(options, 2));
        var m = Manifest();
        var caps = JsonSerializer.Deserialize<JsonElement>("""{"LaunchSession":1,"Events":2}""");
        Assert.Equal("boot-1", NativeMultiplayerLaunch.SelectedEpoch(caps, State(), m));
        Assert.Null(NativeMultiplayerLaunch.SelectedEpoch(caps, State("megadrive"), m));
        Assert.Null(NativeMultiplayerLaunch.SelectedEpoch(caps, State(ready: "frontend-unavailable"), m));
        Assert.Null(NativeMultiplayerLaunch.SelectedEpoch(caps, State(), m with { Rom = Rom + ".other" }));
        Assert.Null(NativeMultiplayerLaunch.SelectedEpoch(JsonSerializer.Deserialize<JsonElement>("""{"LaunchSession":2,"Events":2}"""), State(), m));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData("digest", 0, false)]
    [InlineData("classic", 0, false)]
    [InlineData("changed-selection", 0, false)]
    [InlineData("accepted", 1, true)]
    [InlineData("lost-response", 1, true)]
    [InlineData("rejected", 1, true)]
    [InlineData("own-overlay", 1, true)]
    [InlineData("foreign-window", 0, false)]
    [InlineData("focus-then-selection-changes", 0, false)]
    public async Task Pas_de_seconde_commande_apres_la_soumission(string mode, int expectedPosts, bool submitted)
    {
        var exe = Path.Combine(_dir, "emulatorLauncher.exe");
        File.WriteAllText(exe, "test launcher image");
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe)));
        File.WriteAllText(Path.Combine(_dir, "emulatorLauncher.session-v1.sha256"), mode == "digest" ? new string('0', 64) : digest);
        var manifest = Manifest();
        var owner = Path.Combine(_dir, "owner.json");
        var posts = 0;
        var prepared = false;
        var focusRequests = 0;
        var needsFocus = mode is "own-overlay" or "foreign-window" or "focus-then-selection-changes";
        string? message = null;
        string? descriptor = null;
        using var http = new HttpClient(new Handler(req =>
        {
            string body;
            var status = HttpStatusCode.OK;
            if (req.RequestUri!.AbsolutePath == "/caps") body = mode == "classic" ? "{}" : """{"LaunchSession":1,"Events":2}""";
            else if (req.RequestUri.AbsolutePath == "/events") body = State(
                mode == "changed-selection" || (mode == "focus-then-selection-changes" && focusRequests > 0) ? "nes" : "snes",
                needsFocus && focusRequests == 0 ? "frontend-unavailable" : "frontend-ready").GetRawText();
            else
            {
                posts++;
                message = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                descriptor = File.ReadAllText(Path.Combine(_dir, manifest.SessionId + ".json"));
                if (mode == "lost-response") throw new HttpRequestException("connection lost after delivery");
                status = mode == "rejected" ? HttpStatusCode.Conflict : HttpStatusCode.Accepted;
                body = """{"requestId":"req1"}""";
            }
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        })) { BaseAddress = new("http://127.0.0.1/") };
        var native = new NativeMultiplayerLaunch(http, _dir, exe, owner, TimeSpan.Zero, NullLogger.Instance);
        var attempt = await native.TryStartAsync(manifest, "room", () => prepared = true, (_, _) =>
        {
            focusRequests++;
            return mode != "foreign-window";
        });
        Assert.Equal(needsFocus ? 1 : 0, focusRequests);
        Assert.Equal(expectedPosts, posts);
        Assert.Equal(submitted, attempt is not null);
        Assert.Equal(submitted, prepared);
        Assert.False(File.Exists(Path.Combine(_dir, manifest.SessionId + ".json")));
        if (!submitted) { Assert.False(File.Exists(owner)); return; }
        Assert.Null(attempt!.Launcher);
        Assert.Equal(manifest.SessionId, native.ReadOwner()!.SessionId);
        Assert.Contains("player123", descriptor);
        var envelope = JsonSerializer.Deserialize<JsonElement>(message!);
        Assert.Equal(new[] { "epoch", "path", "sessionId", "system" }, envelope.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(Rom, envelope.GetProperty("path").GetString());
        Assert.DoesNotContain("player123", message);
        native.Clean(manifest.SessionId);
        Assert.False(File.Exists(owner));
    }

    [Theory]
    [InlineData(true, true, "room", 1, true)]
    [InlineData(true, true, "room", 2, false)]
    [InlineData(true, true, "other-room", 1, false)]
    [InlineData(true, true, null, 1, false)]
    [InlineData(true, false, "room", 1, false)]
    [InlineData(false, true, "room", 1, false)]
    public void Seule_la_presentation_active_de_cette_salle_cede_sa_propre_fenetre(bool active, bool visible, string? displayed, int foreground, bool expected)
        => Assert.Equal(expected, LeaderboardOverlayService.PeutCederLaPresentation(active, visible, displayed, "room", (IntPtr)foreground, (IntPtr)1));

    [Fact]
    public async Task La_reponse_perdue_apres_la_prise_retrouve_le_processus_et_survit_au_redemarrage()
    {
        var exe = Path.Combine(_dir, "emulatorLauncher.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
        File.WriteAllText(Path.Combine(_dir, "emulatorLauncher.session-v1.sha256"), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe))));
        using var child = Process.Start(new ProcessStartInfo(exe, "/d /q") {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        try
        {
            var m = Manifest("client");
            var owner = Path.Combine(_dir, "owner.json");
            var posts = 0;
            using var http = new HttpClient(new Handler(req =>
            {
                if (req.RequestUri!.AbsolutePath == "/launch-session")
                {
                    posts++;
                    File.Move(Path.Combine(_dir, m.SessionId + ".json"), Path.Combine(_dir, m.SessionId + ".claimed.json"));
                    var identity = new { m.SessionId, launcherPid = child.Id, launcherStartTimeUtc = child.StartTime.ToUniversalTime(), m.System, m.Core, m.Role, m.Ports };
                    File.WriteAllText(Path.Combine(_dir, m.SessionId + ".started.json"), JsonSerializer.Serialize(identity, Json));
                    throw new HttpRequestException("response lost after claim");
                }
                var body = req.RequestUri.AbsolutePath == "/caps" ? """{"LaunchSession":1,"Events":2}""" : State().GetRawText();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            })) { BaseAddress = new("http://127.0.0.1/") };
            var transport = new NativeMultiplayerLaunch(http, _dir, exe, owner, TimeSpan.Zero, NullLogger.Instance);
            var result = await transport.TryStartAsync(m, "room", () => { });
            Assert.Equal(1, posts);
            using var tracked = Assert.IsType<Process>(result!.Launcher);
            Assert.Equal(child.Id, tracked.Id);
            var afterRestart = new NativeMultiplayerLaunch(http, _dir, exe, owner, TimeSpan.Zero, NullLogger.Instance);
            using var same = await afterRestart.TrackAsync(afterRestart.ReadOwner()!.SessionId, null, TimeSpan.Zero);
            Assert.Equal(child.Id, same!.Id);
            Assert.False(same.HasExited);
            await child.StandardInput.WriteLineAsync("exit");
            await same.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            afterRestart.Clean(m.SessionId);
            Assert.Null(transport.ReadOwner());
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Le_recu_lie_la_session_au_PID_et_a_son_instant_de_creation(bool sameGeneration)
    {
        var m = Manifest();
        using var current = Process.GetCurrentProcess();
        using var http = new HttpClient();
        var native = new NativeMultiplayerLaunch(http, _dir, current.MainModule!.FileName, Path.Combine(_dir, "owner.json"), TimeSpan.Zero, NullLogger.Instance);
        var time = current.StartTime.ToUniversalTime();
        var receipt = new { m.SessionId, launcherPid = current.Id, launcherStartTimeUtc = sameGeneration ? time : time.AddSeconds(-1), m.System, m.Core, m.Role, m.Ports };
        File.WriteAllText(Path.Combine(_dir, m.SessionId + ".started.json"), JsonSerializer.Serialize(receipt, Json));
        using var proc = await native.TrackAsync(m.SessionId, m, TimeSpan.Zero);
        Assert.Equal(sameGeneration, proc is not null);
    }
}

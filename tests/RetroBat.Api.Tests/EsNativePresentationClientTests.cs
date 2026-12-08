using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RetroBat.Api.Infrastructure;
using Xunit;

namespace RetroBat.Api.Tests;

public sealed class EsNativePresentationClientTests
{
    private const string Id = "ui.test.1";
    private static object Panel => new { id = Id, title = "Room", dock = "left", gameMenuInstance = 7,
        view = new { id = "seats", type = "grid" }, actions = Array.Empty<object>() };

    private sealed class Frontend : HttpMessageHandler
    {
        public string Epoch = "boot-1";
        public bool HasDock = true, MalformedCaps, LoseReply, Reject, Unresolved, Truncate;
        public string? RacingMenuSelection;
        public int Mutations;
        public ulong Instance;
        public bool HasMenuFonts;
        public List<JsonElement> Layouts = new();
        public string ThemeSubject = "global";
        private readonly List<EsPresentationEvent> _events = [];
        public List<string> Requests { get; } = [];
        public EsNativePresentationClient Client() => new(new HttpClient(this, false) { BaseAddress = new Uri("http://127.0.0.1:1234/") },
            TimeSpan.FromMilliseconds(70), TimeSpan.FromMilliseconds(2));
        public void Emit(string name, params string[] args) => _events.Add(new((ulong)_events.Count + 1, name, args));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath.Trim('/');
            Requests.Add(request.Method + " " + uri.PathAndQuery);
            if (path == "caps")
            {
                object version = MalformedCaps ? "3" : 3;
                return Reply(new { NativePanels = version, Events = 2, DockedPanel = HasDock, InputActionMap = true,
                    DynamicComponentTree = true, PresentationScene = 1, PresentationOverlay = 1, ThemeDataBindings = 1, PresentationMenuFonts = HasMenuFonts });
            }
            if (path == "events")
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                ulong.TryParse(query["after"], out var after);
                var reset = query["epoch"] != Epoch;
                var events = _events.Where(e => !reset && e.Sequence > after).Skip(Truncate ? 1 : 0)
                    .Select(e => new { sequence = e.Sequence, @event = e.Name, args = e.Args });
                return Reply(new { epoch = Epoch, latest = _events.Count, reset, events, state = new
                {
                    selection = new { sequence = 19, @event = "frontend-selection", args = new[] { "gamelist", "nes", "", "nes", "D:/test.nes" } },
                    gameMenu = RacingMenuSelection is not null ? null : new { sequence = 7, @event = "game-options-opened" }
                } });
            }

            var number = (++Mutations).ToString();
            if (Unresolved) throw new HttpRequestException("Response lost");
            string surface = path.Split('/')[0];
            var operation = request.Method == HttpMethod.Delete ? "close" : request.Method == HttpMethod.Patch ? "patch" : "open";
            string error = Reject ? "selection-changed" : "";
            if (!Reject && surface != "theme-data")
            {
                if (operation == "open")
                {
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                    Assert.Equal(Id, body.GetProperty("id").GetString());
                    if (body.TryGetProperty("layout", out var layout)) Layouts.Add(layout);
                    if (RacingMenuSelection is not null)
                        Emit("game-options-opened", "nes", "D:/test.nes", RacingMenuSelection);
                    Emit(surface + "-opened", Id);
                    Instance = (ulong)_events.Count;
                    if (RacingMenuSelection is not null)
                        Emit("game-options-focus", (Instance - 1).ToString(), "menu");
                }
                else
                {
                    Assert.Equal("?instance=" + Instance, uri.Query);
                    if (operation == "patch" && (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).TryGetProperty("layout", out var layout)) Layouts.Add(layout);
                    if (operation == "close") Emit(surface + "-closed", Id, Instance.ToString(), "closed");
                }
            }
            Emit("command-result", number, surface == "theme-data" ? surface : surface + "." + operation,
                surface == "theme-data" ? ThemeSubject : Id, error);
            if (LoseReply) throw new HttpRequestException("Response lost after queuing");
            return Reply(new { requestId = number }, HttpStatusCode.Accepted);
        }
        private static HttpResponseMessage Reply(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value, options: JsonSerializerOptions.Default) };
    }

    [Fact]
    public async Task Missing_or_malformed_capabilities_preserve_the_existing_frontend()
    {
        using var es = new Frontend { MalformedCaps = true };
        var client = es.Client();
        Assert.Null(await client.ProbeAsync("panel"));
        es.MalformedCaps = false;
        var context = Assert.IsType<EsPresentationContext>(await client.ProbeAsync("panel"));
        es.HasDock = false;
        Assert.True((await client.OpenAsync(context, "panel", Id, Panel)).CanFallback);
        Assert.Equal(0, es.Mutations);
        Assert.Equal(19UL, context.SelectionSequence);
        Assert.Equal(7UL, context.GameMenuInstance);
    }

    [Theory]
    [InlineData("panel")]
    [InlineData("scene")]
    [InlineData("overlay")]
    public async Task Lost_reply_is_reconciled_with_the_same_open_and_instance(string surface)
    {
        using var es = new Frontend { LoseReply = true };
        var client = es.Client();
        var context = (await client.ProbeAsync(surface))!;
        var open = await client.OpenAsync(context, surface, Id, new { id = Id });
        Assert.False(open.CanFallback);
        Assert.Equal(es.Instance, Assert.IsType<EsPresentationSession>(open.Session).Instance);
        Assert.Equal(1, es.Mutations);
        es.LoseReply = false;
        Assert.True(await open.Session!.CloseAsync());
        Assert.True(open.Session.Ended);
    }

    [Theory]
    [InlineData(true, "overlay")]
    [InlineData(false, "overlay")]
    [InlineData(true, "scene")]
    [InlineData(false, "scene")]
    public async Task Optional_theme_fonts_follow_the_confirmed_frontend_for_open_and_patch(bool supported, string surface)
    {
        using var es = new Frontend { HasMenuFonts = supported };
        var client = es.Client();
        var context = (await client.ProbeAsync(surface))!;
        var layout = new { elements = new[] { new { id = "title", type = "text", text = "Défi", fontRole = "title" } } };
        var open = await client.OpenAsync(context, surface, Id, new { id = Id, layout });
        var session = Assert.IsType<EsPresentationSession>(open.Session);
        Assert.True(await session.PatchAsync(new { layout }));
        Assert.True(await session.CloseAsync());
        Assert.Equal(2, es.Layouts.Count);
        foreach (var received in es.Layouts)
        {
            var title = received.GetProperty("elements")[0];
            Assert.Equal("Défi", title.GetProperty("text").GetString());
            Assert.Equal(supported, title.TryGetProperty("fontRole", out var role));
            if (supported) Assert.Equal("title", role.GetString());
        }
    }

    [Fact]
    public async Task Ambiguous_open_cannot_activate_both_backends()
    {
        using var es = new Frontend { Unresolved = true };
        var client = es.Client();
        var context = (await client.ProbeAsync("panel"))!;
        var open = await client.OpenAsync(context, "panel", Id, Panel);
        Assert.False(open.CanFallback);
        Assert.Null(open.Session);
        Assert.Equal(1, es.Mutations);
    }

    [Fact]
    public async Task An_explicit_ui_rejection_is_distinct_from_a_lost_result()
    {
        using var es = new Frontend { Reject = true };
        var client = es.Client();
        var context = (await client.ProbeAsync("panel"))!;
        var open = await client.OpenAsync(context, "panel", Id, Panel);
        Assert.True(open.CanFallback);
        Assert.Null(open.Session);
    }

    [Fact]
    public async Task Menu_focus_back_and_row_actions_reach_only_the_matching_consumer_once()
    {
        using var es = new Frontend();
        var client = es.Client();
        var context = (await client.ProbeAsync("panel"))!;
        var session = (await client.OpenAsync(context, "panel", Id, Panel)).Session!;
        es.Emit("game-options-focus", "6", "menu");
        es.Emit("game-options-focus", "7", "panel");
        es.Emit("panel-input", Id, "row", "watch", "press", "999");
        es.Emit("panel-input", Id, "row", "watch", "press", es.Instance.ToString());
        es.Emit("panel-focus", "another-panel", "another-row", es.Instance.ToString());
        Assert.True(await session.PatchAsync(new { keepalive = true }));
        es.Emit("panel-closed", Id, es.Instance.ToString(), "back");
        var events = await session.PollAsync();
        Assert.Equal(new[] { "game-options-focus", "panel-input", "panel-closed" }, events.Select(e => e.Name));
        Assert.Empty(await session.PollAsync());
        Assert.True(session.Ended);
        Assert.False(await session.PatchAsync(new { keepalive = true }));
        Assert.Equal(2, es.Mutations);
    }

    [Theory]
    [InlineData("19", true)]
    [InlineData("18", false)]
    public async Task Dock_binds_only_to_the_menu_that_attached_during_this_open(string menuSelection, bool attached)
    {
        using var es = new Frontend { RacingMenuSelection = menuSelection };
        var client = es.Client();
        var context = (await client.ProbeAsync("panel"))!;
        Assert.Equal(0UL, context.GameMenuInstance);
        var session = (await client.OpenAsync(context, "panel", Id, new { id = Id, dock = "left", selectionSequence = 19 })).Session!;
        Assert.Equal(attached, session.AttachedToGameMenu);
        es.Emit("game-options-focus", "9000", "panel");
        es.Emit("game-options-focus", (session.Instance - 1).ToString(), "panel");
        var events = await session.PollAsync();
        Assert.Equal(attached ? new[] { "menu", "panel" } : Array.Empty<string>(), events.Select(e => e.Args[1]));
        Assert.True(await session.CloseAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_or_a_gap_cannot_replay_input_from_an_old_instance(bool restart)
    {
        using var es = new Frontend();
        var client = es.Client();
        var context = (await client.ProbeAsync("panel"))!;
        var session = (await client.OpenAsync(context, "panel", Id, Panel)).Session!;
        es.Emit("panel-action", Id, "join", es.Instance.ToString());
        if (restart) es.Epoch = "boot-2";
        else es.Truncate = true;
        Assert.Empty(await session.PollAsync());
        Assert.True(session.Ended);
        Assert.False(await session.PatchAsync(new { keepalive = true }));
        Assert.Equal(1, es.Mutations);
    }

    [Fact]
    public async Task Theme_data_is_scoped_to_the_probed_selection_and_epoch()
    {
        using var es = new Frontend { ThemeSubject = "19" };
        var client = es.Client();
        var context = (await client.ProbeAsync("theme-data"))!;
        var values = new Dictionary<string, object> { ["room.visible"] = true };
        Assert.False(await client.ThemeDataAsync(context, new { selectionSequence = 21, values }));
        Assert.True(await client.ThemeDataAsync(context, new { selectionSequence = 19, values }));
        es.Epoch = "boot-2";
        Assert.False(await client.ThemeDataAsync(context, new { selectionSequence = 19, values }));
        Assert.Equal(1, es.Mutations);
    }
}

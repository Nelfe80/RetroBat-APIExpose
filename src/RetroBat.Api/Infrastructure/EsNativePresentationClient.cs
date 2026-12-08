using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RetroBat.Api.Infrastructure;

public sealed record EsPresentationEvent(ulong Sequence, string Name, string[] Args);

public sealed record EsPresentationContext(string Epoch, ulong Latest, JsonElement State)
{
    internal string Surface { get; init; } = "";
    internal bool RichRows { get; init; }
    public ulong SelectionSequence => SequenceOf("selection");
    public ulong GameMenuInstance => SequenceOf("gameMenu");

    private ulong SequenceOf(string key) => State.ValueKind == JsonValueKind.Object &&
        State.TryGetProperty(key, out var ev) && ev.ValueKind == JsonValueKind.Object &&
        ev.TryGetProperty("sequence", out var seq) && seq.ValueKind == JsonValueKind.Number && seq.TryGetUInt64(out var value) ? value : 0;
}

public sealed record EsPresentationOpen(bool CanFallback, EsPresentationSession? Session);

/// <summary>Local ES presentation protocol. The caller supplies a new, unique ID for each opening.</summary>
public sealed class EsNativePresentationClient
{
    private static readonly HttpClient Local = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:1234/"), Timeout = TimeSpan.FromSeconds(2),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly TimeSpan _resultTimeout;
    private readonly TimeSpan _pollInterval;

    public EsNativePresentationClient() : this(Local, TimeSpan.FromSeconds(7), TimeSpan.FromMilliseconds(100)) { }

    internal EsNativePresentationClient(HttpClient http, TimeSpan resultTimeout, TimeSpan pollInterval) =>
        (_http, _resultTimeout, _pollInterval) = (http, resultTimeout, pollInterval);

    public async Task<EsPresentationContext?> ProbeAsync(string surface, CancellationToken ct = default)
    {
        try
        {
            var caps = await _http.GetFromJsonAsync<JsonElement>("caps", Json, ct).ConfigureAwait(false);
            if (!Supports(caps, surface)) return null;
            var page = await ReadSnapshotAsync("events", ct).ConfigureAwait(false);
            return page is null ? null : page.Context with { Surface = surface, RichRows = caps.TryGetProperty("PanelRichRows", out var rich) && rich.ValueKind == JsonValueKind.True };
        }
        catch (Exception ex) when (IsTransportError(ex)) { return null; }
    }

    private static bool Supports(JsonElement caps, string surface)
    {
        bool Version(string name, int expected) => caps.ValueKind == JsonValueKind.Object &&
            caps.TryGetProperty(name, out var raw) && raw.ValueKind == JsonValueKind.Number &&
            raw.TryGetInt32(out var version) && version == expected;
        return Version("Events", 2) && (surface switch
        {
            "panel" => Version("NativePanels", 3),
            "scene" => Version("PresentationScene", 1),
            "overlay" => Version("PresentationOverlay", 1),
            "theme-data" => Version("ThemeDataBindings", 1),
            _ => false
        });
    }

    private static bool AllowsPanel(JsonElement caps, JsonElement body)
    {
        bool Enabled(string name) => caps.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        return (!body.TryGetProperty("dock", out _) || Enabled("DockedPanel")) &&
            (!body.TryGetProperty("view", out _) || Enabled("DynamicComponentTree")) &&
            (!body.TryGetProperty("actions", out _) || Enabled("InputActionMap"));
    }

    public async Task<EsPresentationOpen> OpenAsync(EsPresentationContext context, string surface, string id,
        object definition, CancellationToken ct = default)
    {
        if (context.Surface != surface || surface is not ("panel" or "overlay" or "scene") || !ValidId(id))
            return new(true, null);
        var body = JsonSerializer.SerializeToElement(definition, Json);
        if (body.ValueKind != JsonValueKind.Object || String(body, "id") != id) return new(true, null);
        var lease = 120;
        if (body.TryGetProperty("leaseSeconds", out var duration) &&
            (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out lease) ||
             lease < (surface == "overlay" ? 1 : 5) || lease > 300)) return new(true, null);

        var cursor = new Cursor(context.Epoch, context.Latest);
        var observed = new List<EsPresentationEvent>();
        var dock = surface == "panel" && body.TryGetProperty("dock", out _);
        var explicitMenu = body.TryGetProperty("gameMenuInstance", out var rawMenu) && rawMenu.ValueKind == JsonValueKind.Number
            && rawMenu.TryGetUInt64(out var requestedMenu) ? requestedMenu : 0;
        var selection = context.SelectionSequence.ToString(CultureInfo.InvariantCulture);
        var candidate = context.GameMenuInstance;
        ulong menuAtOpen = 0;
        ulong attachedMenu = explicitMenu;
        bool openedHere = false;
        void ObserveOpening(EsPresentationEvent ev)
        {
            if (dock)
            {
                // ES may open Extended after the HTTP probe, then attach this dock while applying its queued POST.
                // The same UI operation emits panel-opened followed by focus on the attached menu.
                if (ev.Name == "game-options-opened")
                    candidate = ev.Args.Length == 3 && ev.Args[2] == selection ? ev.Sequence : 0;
                else if (ev.Name == "game-options-closed" && ev.Args.Length == 1 &&
                    ev.Args[0] == candidate.ToString(CultureInfo.InvariantCulture)) candidate = 0;
                else if (ev.Name == "panel-opened" && ev.Args.FirstOrDefault() == id)
                {
                    openedHere = true;
                    menuAtOpen = candidate;
                }
                else if (ev.Name == "game-options-focus" && ev.Args.Length == 2)
                {
                    if (openedHere && menuAtOpen != 0 && ev.Args[1] == "menu" &&
                        ev.Args[0] == menuAtOpen.ToString(CultureInfo.InvariantCulture)) attachedMenu = menuAtOpen;
                    observed.Add(ev);
                }
                else if (ev.Name == "command-result" && ev.Args.Length == 4 && ev.Args[1] == "panel.open" && ev.Args[2] == id)
                    openedHere = false;
            }
            if (ev.Args.FirstOrDefault() == id && ev.Name.StartsWith(surface + "-", StringComparison.Ordinal)) observed.Add(ev);
        }
        bool menuFonts;
        try
        {
            var caps = await _http.GetFromJsonAsync<JsonElement>("caps", Json, ct).ConfigureAwait(false);
            if (!Supports(caps, surface) || (surface == "panel" && !AllowsPanel(caps, body)) ||
                !await ReadNewAsync(cursor, ObserveOpening, ct).ConfigureAwait(false))
                return new(true, null);
            menuFonts = caps.TryGetProperty("PresentationMenuFonts", out var flag) && flag.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (IsTransportError(ex)) { return new(true, null); }

        body = NegotiatedLayout(body, menuFonts);
        var outcome = await CommandAsync(HttpMethod.Post, surface, body, surface + ".open", id, cursor,
            ObserveOpening, ct, recoverOpen: true).ConfigureAwait(false);
        var opened = observed.FirstOrDefault(e => e.Name == surface + "-opened");
        if (outcome != Outcome.Done || opened is null) return new(outcome == Outcome.Refused && opened is null, null);
        var session = new EsPresentationSession(this, surface, id, opened.Sequence, attachedMenu, cursor, lease, menuFonts);
        foreach (var ev in observed) session.Observe(ev);
        session.BeginRenewal();
        return new(false, session);
    }

    internal static JsonElement NegotiatedLayout(JsonElement body, bool menuFonts)
    {
        if (menuFonts || body.ValueKind != JsonValueKind.Object ||
            !body.TryGetProperty("layout", out var layout) || layout.ValueKind != JsonValueKind.Object ||
            !layout.TryGetProperty("elements", out var elements) || elements.ValueKind != JsonValueKind.Array ||
            !elements.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("fontRole", out _)))
            return body;
        var legacy = body.Deserialize<JsonObject>()!;
        foreach (var element in legacy["layout"]!["elements"]!.AsArray().OfType<JsonObject>())
            element.Remove("fontRole");
        return JsonSerializer.SerializeToElement(legacy);
    }

    public async Task<bool> ThemeDataAsync(EsPresentationContext context, object definition, CancellationToken ct = default)
    {
        if (context.Surface != "theme-data") return false;
        var body = JsonSerializer.SerializeToElement(definition, Json);
        if (body.ValueKind != JsonValueKind.Object) return false;
        string subject = "global";
        if (body.TryGetProperty("selectionSequence", out var raw))
        {
            if (raw.ValueKind != JsonValueKind.Number || !raw.TryGetUInt64(out var seq) || seq == 0 || seq != context.SelectionSequence) return false;
            subject = seq.ToString(CultureInfo.InvariantCulture);
        }
        var cursor = new Cursor(context.Epoch, context.Latest);
        try
        {
            if (!await ReadNewAsync(cursor, _ => { }, ct).ConfigureAwait(false)) return false;
            return await CommandAsync(HttpMethod.Post, "theme-data", body, "theme-data", subject, cursor, _ => { }, ct)
                .ConfigureAwait(false) == Outcome.Done;
        }
        catch (Exception ex) when (IsTransportError(ex)) { return false; }
    }

    internal sealed class Cursor(string epoch, ulong after)
    {
        internal string Epoch { get; } = epoch;
        internal ulong After { get; set; } = after;
    }

    internal enum Outcome { Done, Refused, Unknown }

    internal async Task<Outcome> CommandAsync(HttpMethod method, string route, JsonElement? body, string operation,
        string id, Cursor cursor, Action<EsPresentationEvent> observe, CancellationToken ct, bool recoverOpen = false)
    {
        if (ct.IsCancellationRequested) return Outcome.Refused;
        string? request = null;
        try
        {
            using var msg = new HttpRequestMessage(method, route);
            if (body.HasValue) msg.Content = JsonContent.Create(body.Value, options: Json);
            using var response = await _http.SendAsync(msg, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or
                HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) return Outcome.Refused;
            if (response.StatusCode == HttpStatusCode.Accepted)
                request = String(await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct).ConfigureAwait(false), "requestId");
        }
        catch (Exception ex) when (IsTransportError(ex))
        {
            // The UI thread can run a queued command even when its HTTP reply was lost.
        }
        if (request is null && !recoverOpen) return Outcome.Unknown;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_resultTimeout);
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                Outcome result = Outcome.Unknown;
                bool valid;
                try
                {
                    valid = await ReadNewAsync(cursor, ev =>
                    {
                        observe(ev);
                        if (ev.Name == "command-result" && ev.Args.Length == 4 && ev.Args[1] == operation &&
                            ev.Args[2] == id && (ev.Args[0] == request || (recoverOpen && request is null)))
                        {
                            // An existing surface or an exception might already own input.
                            result = ev.Args[3] == "" ? Outcome.Done :
                                (ev.Args[3] == "internal-error" || ev.Args[3].EndsWith("-exists", StringComparison.Ordinal)
                                ? Outcome.Unknown : Outcome.Refused);
                        }
                    }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransportError(ex) && !timeout.IsCancellationRequested)
                {
                    // Reads are safe to retry from the last complete snapshot.
                    valid = true;
                }
                if (!valid || result != Outcome.Unknown) return valid ? result : Outcome.Unknown;
                await Task.Delay(_pollInterval, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (IsTransportError(ex)) { }
        return Outcome.Unknown;
    }

    internal async Task<bool> ReadNewAsync(Cursor cursor, Action<EsPresentationEvent> observe, CancellationToken ct)
    {
        var page = await ReadSnapshotAsync("events?epoch=" + Uri.EscapeDataString(cursor.Epoch) +
            "&after=" + cursor.After.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        if (page is null || page.Reset || page.Context.Epoch != cursor.Epoch || page.Context.Latest < cursor.After)
            return false;
        // Validate the whole batch before delivering any inputs. The ES journal is contiguous within its epoch.
        var expected = cursor.After;
        foreach (var ev in page.Events)
            if (ev.Sequence != ++expected) return false;
        if (expected != page.Context.Latest) return false;
        foreach (var ev in page.Events) observe(ev);
        cursor.After = page.Context.Latest;
        return true;
    }

    private sealed record Snapshot(EsPresentationContext Context, bool Reset, List<EsPresentationEvent> Events);

    private async Task<Snapshot?> ReadSnapshotAsync(string route, CancellationToken ct)
    {
        var raw = await _http.GetFromJsonAsync<JsonElement>(route, Json, ct).ConfigureAwait(false);
        if (raw.ValueKind != JsonValueKind.Object || String(raw, "epoch") is not { Length: > 0 and <= 80 } epoch ||
            !raw.TryGetProperty("latest", out var latest) || latest.ValueKind != JsonValueKind.Number ||
            !latest.TryGetUInt64(out var seq) || !raw.TryGetProperty("reset", out var reset) ||
            reset.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !raw.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object ||
            !raw.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array) return null;
        var rows = new List<EsPresentationEvent>();
        foreach (var item in events.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("sequence", out var number) ||
                number.ValueKind != JsonValueKind.Number || !number.TryGetUInt64(out var ordinal) ||
                String(item, "event") is not { Length: > 0 } name || !item.TryGetProperty("args", out var args) ||
                args.ValueKind != JsonValueKind.Array || args.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String))
                return null;
            rows.Add(new(ordinal, name, args.EnumerateArray().Select(a => a.GetString()!).ToArray()));
        }
        return new(new(epoch, seq, state.Clone()), reset.GetBoolean(), rows);
    }

    private static bool ValidId(string id) => id is { Length: > 0 and <= 80 } and not ("." or "..") &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static string? String(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static bool IsTransportError(Exception ex) =>
        ex is HttpRequestException or IOException or OperationCanceledException or JsonException or NotSupportedException;
}

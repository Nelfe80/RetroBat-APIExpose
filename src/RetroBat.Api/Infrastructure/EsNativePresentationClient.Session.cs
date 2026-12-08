using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace RetroBat.Api.Infrastructure;

/// <summary>An open surface belongs to one ES epoch and one instance. Only confirmed, instance-scoped inputs are delivered.</summary>
public sealed class EsPresentationSession
{
    private readonly EsNativePresentationClient _client;
    private readonly string _surface;
    private readonly EsNativePresentationClient.Cursor _cursor;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<EsPresentationEvent> _pending = new();
    private readonly string _instanceText;
    private readonly string? _menuText;
    private readonly TimeSpan _lease;
    private readonly string _route;
    private readonly bool _menuFonts;
    private long _lastRenewal = Stopwatch.GetTimestamp();
    private volatile bool _ended;
    private volatile bool _closing;
    private volatile bool _confirmedClosed;

    public string Id { get; }
    public ulong Instance { get; }
    public bool AttachedToGameMenu => _menuText is not null;
    public bool Ended => _ended;
    public bool ConfirmedClosed => _confirmedClosed;

    internal EsPresentationSession(EsNativePresentationClient client, string surface, string id, ulong instance,
        ulong gameMenu, EsNativePresentationClient.Cursor cursor, int lease, bool menuFonts)
    {
        (_client, _surface, Id, Instance, _cursor) = (client, surface, id, instance, cursor);
        _instanceText = instance.ToString(CultureInfo.InvariantCulture);
        _menuText = gameMenu > 0 ? gameMenu.ToString(CultureInfo.InvariantCulture) : null;
        _lease = TimeSpan.FromSeconds(lease);
        _menuFonts = menuFonts;
        _route = surface + "/" + id + "?instance=" + _instanceText;
    }

    // Passive notifications expire naturally. A held panel or scene needs renewal even with no input.
    internal void BeginRenewal()
    {
        if (_surface != "overlay" && !_ended) _ = RenewAsync();
    }

    private async Task RenewAsync()
    {
        var delay = TimeSpan.FromSeconds(Math.Min(30, _lease.TotalSeconds / 3));
        var body = JsonSerializer.SerializeToElement(new { keepalive = true });
        while (!_ended && !_closing)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (!_ended && !_closing)
                await MutateAsync(HttpMethod.Patch, body, false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal void Observe(EsPresentationEvent ev)
    {
        if (_ended || ev.Sequence <= Instance) return;
        if (ev.Name == "game-options-focus" && _menuText is not null && ev.Args.Length == 2 && ev.Args[0] == _menuText)
        {
            _pending.Add(ev);
            return;
        }
        if (ev.Args.Length < 2 || ev.Args[0] != Id || !ev.Name.StartsWith(_surface + "-", StringComparison.Ordinal)) return;
        if (ev.Name == _surface + "-closed")
        {
            if (ev.Args.Length != 3 || ev.Args[1] != _instanceText) return;
            _pending.Add(ev);
            _confirmedClosed = true;
            _ended = true;
        }
        else if (ev.Args[^1] == _instanceText &&
            ev.Name is "panel-focus" or "panel-input" or "panel-change" or "panel-action" or "scene-presented" or "scene-action")
        {
            _pending.Add(ev);
        }
    }

    private async Task<bool> ReadAsync(CancellationToken ct)
    {
        try
        {
            if (!await _client.ReadNewAsync(_cursor, Observe, ct).ConfigureAwait(false))
            {
                // A gap or a new ES process invalidates this instance. It does not mean the player chose Back.
                _ended = true;
                _pending.Clear();
            }
            return !_ended;
        }
        catch (Exception ex) when (EsNativePresentationClient.IsTransportError(ex))
        {
            if (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(_lastRenewal) >= _lease)
                _ended = true;
            return false;
        }
    }

    public async Task<IReadOnlyList<EsPresentationEvent>> PollAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_ended) await ReadAsync(ct).ConfigureAwait(false);
            var events = _pending.ToArray();
            _pending.Clear();
            return events;
        }
        finally { _gate.Release(); }
    }

    public Task<bool> PatchAsync(object patch, CancellationToken ct = default) =>
        MutateAsync(HttpMethod.Patch, EsNativePresentationClient.NegotiatedLayout(
            JsonSerializer.SerializeToElement(patch, EsNativePresentationClient.Json), _menuFonts), false, ct);

    public Task<bool> CloseAsync(CancellationToken ct = default) => MutateAsync(HttpMethod.Delete, null, true, ct);

    private async Task<bool> MutateAsync(HttpMethod method, JsonElement? patch, bool close, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (close) _closing = true;
            if (_ended || (_closing && !close)) return close && _confirmedClosed;
            if (!await ReadAsync(ct).ConfigureAwait(false)) return close && _confirmedClosed;
            var outcome = await _client.CommandAsync(method, _route, patch, _surface + (close ? ".close" : ".patch"),
                Id, _cursor, Observe, ct).ConfigureAwait(false);
            if (outcome != EsNativePresentationClient.Outcome.Done)
            {
                // An indeterminate close is never followed by another opening or a renewal from this session.
                if (Stopwatch.GetElapsedTime(_lastRenewal) >= _lease) _ended = true;
                return false;
            }
            if (close)
            {
                _confirmedClosed = true;
                _ended = true;
            }
            else _lastRenewal = Stopwatch.GetTimestamp();
            return true;
        }
        finally { _gate.Release(); }
    }
}

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RetroBat.Api.Infrastructure;

/// <summary>A frontend toast leaves input with ES. Its acknowledgement dialog owns input until it closes.</summary>
public sealed class NativePresentationMessages(
    EsNativePresentationClient client, IOptionsMonitor<ApiExposeOptions> options, IHostApplicationLifetime lifetime,
    ILogger<NativePresentationMessages> logger)
{
    private readonly SemaphoreSlim _dialogs = new(1, 1);
    private int _ownsInput;
    internal bool OwnsInput => Volatile.Read(ref _ownsInput) != 0;

    internal async Task<bool> TryShowAsync(bool dialog, string text, CancellationToken ct)
    {
        if (!NativePresentationPolicy.Allows(options.CurrentValue, dialog ? "choices" : "notifications") ||
            Encoding.UTF8.GetByteCount(text) > 2048) return false;
        if (dialog) await _dialogs.WaitAsync(ct).ConfigureAwait(false);
        bool transferred = false;
        try
        {
            var surface = dialog ? "panel" : "overlay";
            var context = await client.ProbeAsync(surface, ct).ConfigureAwait(false);
            if (context is null || !FrontendReady(context.State)) return false;
            var id = (dialog ? "message." : "notify.") + Guid.NewGuid().ToString("N");
            object definition = dialog ? MessageBox(id, text) : Notification(id, text);
            if (dialog) Interlocked.Exchange(ref _ownsInput, 1);
            var opened = await client.OpenAsync(context, surface, id, definition, ct).ConfigureAwait(false);
            if (dialog && !opened.CanFallback)
            {
                transferred = true;
                _ = AwaitAcknowledgementAsync(opened.Session, lifetime.ApplicationStopping);
            }
            return !opened.CanFallback;
        }
        finally
        {
            if (dialog && !transferred) ReleaseInput();
        }
    }

    internal static bool FrontendReady(JsonElement state) => state.ValueKind == JsonValueKind.Object &&
        state.TryGetProperty("availability", out var availability) && availability.ValueKind == JsonValueKind.Object &&
        availability.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.String && ev.ValueEquals("frontend-ready");

    internal static object MessageBox(string id, string text, NelfePlayViewStyle? style = null) => new
    {
        id, title = "APIExpose", fullscreen = (style ?? NelfePlayThemeViews.Get("message")).Flag("fullscreen", false),
        leaseSeconds = 15, components = new object[]
        {
            new { id = "message", type = "text", value = text },
            new { id = "ok", type = "action", label = "OK" }
        }
    };

    internal static object Notification(string id, string text, NelfePlayViewStyle? style = null)
    {
        style ??= NelfePlayThemeViews.Get("notification");
        var box = style.Region("background") ?? new ThemeRegion(.53, .045, .44, .17);
        var label = style.Region("message") ?? new ThemeRegion(.548, .053, .406, .153);
        var message = JsonSerializer.SerializeToNode(new { id = "message", type = "text", x = label.X, y = label.Y, w = label.W, h = label.H, text,
            fontSize = style.Number("fontSize", .028, .01, .25), color = style.Color("text", "FFFFFFFF") })!.AsObject();
        if (style.AssetPath("fonts", "body") is not null) message["fontRole"] = "body";
        return new
        {
            id, leaseSeconds = 8, layout = new { fadeMs = (int)style.Number("fadeMs", 150, 0, 1000), elements = new object[]
            {
                new { id = "background", type = "rect", x = box.X, y = box.Y, w = box.W, h = box.H, color = style.Color("background", "142333F2") },
                message
            } }
        };
    }

    private async Task AwaitAcknowledgementAsync(EsPresentationSession? session, CancellationToken ct)
    {
        try
        {
            if (session is not null)
            {
                while (!session.Ended && !ct.IsCancellationRequested)
                {
                    var events = await session.PollAsync(ct).ConfigureAwait(false);
                    if (events.Any(ev => ev.Name == "panel-action" && ev.Args.Length == 3 && ev.Args[1] == "ok"))
                        break;
                    if (!session.Ended) await Task.Delay(150, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { logger.LogDebug(ex, "Native message box input ended."); }
        finally
        {
            try
            {
                // A lost reply must not give the same button to the cabinet while ES can still own it.
                if ((session is null || !await session.CloseAsync().ConfigureAwait(false)) && !ct.IsCancellationRequested)
                    await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally { ReleaseInput(); }
        }
    }

    private void ReleaseInput()
    {
        Interlocked.Exchange(ref _ownsInput, 0);
        _dialogs.Release();
    }
}

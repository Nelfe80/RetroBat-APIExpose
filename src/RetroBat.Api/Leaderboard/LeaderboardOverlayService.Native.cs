using System.Text.Json;
using Microsoft.Extensions.Options;
using RetroBat.Api.Infrastructure;

namespace RetroBat.Api.Leaderboard;

public sealed partial class LeaderboardOverlayService
{
    private readonly EsNativePresentationClient? _presentation;
    private readonly NativePresentationMessages? _presentationMessages;
    private readonly IOptionsMonitor<ApiExposeOptions>? _presentationOptions;
    private PresentationOwner? _presentationOwner;
    private PresentationOwner? _classicFocusPending;
    private Task _previousPresentation = Task.CompletedTask;
    private long _presentationVersion;

    private sealed class PresentationOwner
    {
        internal CancellationTokenSource Stop { get; } = new();
        internal string Id { get; } = "nelfe." + Guid.NewGuid().ToString("N");
        internal bool WantsFocus;
        internal NativePanelView? Panel;
        internal NativeSceneView? Scene;
    }

    internal bool NativeOwnsInput
    {
        get { lock (_gate) return _presentationOwner is not null || !_previousPresentation.IsCompleted ||
            _classicFocusPending is not null || _presentationMessages?.OwnsInput == true; }
    }

    // A fallback window must be visible before Windows can give it input. Cabinet events
    // stay suspended until the activation and model update have both completed.
    private bool HideClassicWindow
    {
        get { lock (_gate) return _presentationOwner is not null || _presentationMessages?.OwnsInput == true; }
    }

    internal event Action<bool>? ClassicFocusRestored;

    internal NativePanelView? NativeCurrentPanel
    {
        get { lock (_gate) return _presentationOwner?.Panel; }
    }

    internal event Action<EsPresentationEvent>? NativeInput;
    internal event Action<bool>? NativeFocus;
    internal event Action? NativeDismissed;

    internal void RefreshNativePresentation()
    {
        lock (_gate) _presentationVersion++;
    }

    private void CancelPresentationLocked()
    {
        _classicFocusPending = null;
        if (_presentationOwner is null) return;
        _presentationOwner.Stop.Cancel();
        _presentationOwner = null;
        ANousLaMain = false;
    }

    private string PresentationFamilyLocked() => _multiplayer is { PleinEcran: true }
        ? (_multiplayer.Fin?.EsReturn is null ? "" : "scenes")
        : _multiplayer is not null ? _multiplayer.NativeFamily : _defis is not null ? "challenges" : "world-scoring";

    // One presentation owns the device. A replacement waits for the previous instance to close,
    // even if the first open was still awaiting its acknowledgement.
    private bool ChoosePresentationLocked(bool forceWindows = false)
    {
        var wasFocused = ANousLaMain || _presentationOwner?.WantsFocus == true || _classicFocusPending is not null;
        CancelPresentationLocked();
        var previous = _previousPresentation;
        var family = PresentationFamilyLocked();
        var useNative = !forceWindows && _presentation is not null && NativePresentationPolicy.Allows(_presentationOptions?.CurrentValue, family);
        if (!useNative && previous.IsCompleted) return false;
        var owner = new PresentationOwner { WantsFocus = wasFocused };
        // SDL refuses a native panel while the old WinForms pane still has the foreground.
        var returnWindowToEs = useNative && _forme is { IsHandleCreated: true } && EstAuPremierPlan();
        _presentationOwner = owner;
        _forme?.Cacher();
        _previousPresentation = Task.Run(async () =>
        {
            try
            {
                await previous.ConfigureAwait(false);
                if (owner.Stop.IsCancellationRequested) return;
                if (returnWindowToEs && !EmulatorForeground.FocusEmulationStation()) { ShowClassic(owner); return; }
                if (useNative) await RunPresentationAsync(owner, family).ConfigureAwait(false);
                else ShowClassic(owner);
            }
            catch (OperationCanceledException) when (owner.Stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ES : présentation interrompue pour {Family}", family);
                DismissNative(owner);
            }
            finally
            {
                lock (_gate)
                {
                    if (_presentationOwner == owner) _presentationOwner = null;
                    owner.Stop.Dispose();
                }
            }
        });
        return true;
    }

    private void ShowClassic(PresentationOwner owner)
    {
        lock (_gate)
        {
            if (_presentationOwner != owner || !Affiche) return;
            _presentationOwner = null;
            if (owner.WantsFocus || ANousLaMain) _classicFocusPending = owner;
            ANousLaMain = false;
            ShowWindowsPanel();
        }
    }

    private void RestoreClassicFocus(Panneau form)
    {
        PresentationOwner? pending;
        lock (_gate)
        {
            pending = _classicFocusPending;
            if (pending is null || !Affiche || HideClassicWindow) return;
        }
        // Called by the window thread, after Show(), also on the first cold start.
        try
        {
            var focused = form.Imposer();
            lock (_gate)
            {
                if (pending != _classicFocusPending || !Affiche) return;
                ANousLaMain = focused;
                _dernierGeste = DateTime.UtcNow;
            }
            if (!focused) form.RefuserLActivation();
            ClassicFocusRestored?.Invoke(focused);
        }
        finally
        {
            lock (_gate) { if (_classicFocusPending == pending) _classicFocusPending = null; }
        }
    }

    private void DismissNative(PresentationOwner owner)
    {
        if (owner.Stop.IsCancellationRequested) return;
        NativeSceneView? scene;
        lock (_gate)
        {
            if (_presentationOwner != owner) return;
            scene = owner.Scene;
            Affiche = false;
            ANousLaMain = false;
        }
        if (scene is not null) scene.OnAction("lost");
        else NativeDismissed?.Invoke();
    }

    internal static bool MatchesNativeGame(EsPresentationContext context, string rom)
    {
        if (string.IsNullOrWhiteSpace(rom) || context.SelectionSequence == 0 ||
            !context.State.TryGetProperty("selection", out var selection) ||
            !selection.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() != 5 ||
            args[0].ValueKind != JsonValueKind.String || args[0].GetString() != "gamelist" || args[4].ValueKind != JsonValueKind.String)
            return false;
        if (!string.Equals(rom.Replace('\\', '/'), args[4].GetString()?.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
            return false;
        if (context.GameMenuInstance == 0) return true;
        var menu = context.State.GetProperty("gameMenu");
        return menu.TryGetProperty("args", out var m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() == 3
            && m[1].ValueKind == JsonValueKind.String &&
            string.Equals(rom.Replace('\\', '/'), m[1].GetString()?.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && m[2].ValueKind == JsonValueKind.String && ulong.TryParse(m[2].GetString(), out var seq) && seq == context.SelectionSequence;
    }

    internal static bool WaitingForReturn(EsPresentationContext context, EsReturnedGame game)
    {
        if (context.Epoch != game.Epoch || !context.State.TryGetProperty("lifecycle", out var life) ||
            life.ValueKind != JsonValueKind.Object || !life.TryGetProperty("event", out var name) ||
            name.ValueKind != JsonValueKind.String || EsReturnedGame.Args(life, 3) is not { } args ||
            args[0] != game.Session.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            !EsReturnedGame.SamePath(args[1], game.Rom)) return false;
        return name.GetString() switch
        {
            "game-process-starting" => args[2] == game.System,
            "game-process-exited" => true,
            "frontend-restored" => args[2] == game.System &&
                (context.SelectionSequence == 0 || !NativePresentationMessages.FrontendReady(context.State)),
            _ => false
        };
    }

    private sealed record PresentationFrame(object Open, object Patch, NativePanelView? Panel, NativeSceneView? Scene, long Version);

    private PresentationFrame? Frame(PresentationOwner owner, string family, EsPresentationContext context)
    {
        lock (_gate)
        {
            if (_presentationOwner != owner || PresentationFamilyLocked() != family ||
                !NativePresentationPolicy.Allows(_presentationOptions?.CurrentValue, family)) return null;
            if (family == "scenes")
            {
                var scene = NativeSceneViews.Build(_multiplayer!, context, owner.Id);
                return scene is null ? null : new(scene.Definition, scene.Patch, null, scene, _presentationVersion);
            }
            var panel = NativePanelViews.Build(_contenu, _multiplayer, _defis, richRows: context.RichRows);
            if (panel is null || !MatchesNativeGame(context, panel.Rom)) return null;
            var definition = new Dictionary<string,object>
            {
                ["id"] = owner.Id, ["title"] = panel.Title, ["dock"] = "left", ["widthPercent"] = panel.WidthPercent,
                ["leaseSeconds"] = 15, ["view"] = panel.View, ["actions"] = panel.Actions,
                ["selectionSequence"] = context.SelectionSequence
            };
            if (context.GameMenuInstance != 0) definition["gameMenuInstance"] = context.GameMenuInstance;
            var patch = new Dictionary<string,object> { ["view"] = panel.View, ["actions"] = panel.Actions };
            if (!string.IsNullOrEmpty(panel.FocusId))
                definition["focusId"] = patch["focusId"] = panel.FocusId;
            return new(definition, patch, panel, null, _presentationVersion);
        }
    }

    private async Task RunPresentationAsync(PresentationOwner owner, string family)
    {
        var token = owner.Stop.Token;
        var surface = family == "scenes" ? "scene" : "panel";
        var context = await _presentation!.ProbeAsync(surface, token).ConfigureAwait(false);
        // The results model can arrive while emulatorLauncher is still restoring ES.
        // Only wait for the launch that produced it. A different game immediately uses the existing result screen.
        if (surface == "scene")
        {
            EsReturnedGame? returned;
            lock (_gate) returned = _multiplayer?.Fin?.EsReturn;
            var before = System.Diagnostics.Stopwatch.StartNew();
            while (returned is not null && context is not null && before.Elapsed < TimeSpan.FromSeconds(3) &&
                WaitingForReturn(context, returned))
            {
                await Task.Delay(150, token).ConfigureAwait(false);
                context = await _presentation.ProbeAsync(surface, token).ConfigureAwait(false);
            }
        }
        var frame = context is null ? null : Frame(owner, family, context);
        if (context is null || frame is null) { ShowClassic(owner); return; }
        // Once sent, collect the instance even if the originating view closes in the meantime.
        var opened = await _presentation.OpenAsync(context, surface, owner.Id, frame.Open).ConfigureAwait(false);
        if (opened.Session is not { } session)
        {
            if (opened.CanFallback) ShowClassic(owner);
            else
            {
                // UI queue expiry (5 s) + the requested 15 s lease. A late surface cannot overlap its successor.
                await Task.Delay(TimeSpan.FromSeconds(21)).ConfigureAwait(false);
                DismissNative(owner);
            }
            return;
        }

        bool handBack = false;
        try
        {
            if (token.IsCancellationRequested) return;
            lock (_gate) { owner.Panel = frame.Panel; owner.Scene = frame.Scene; }
            if (surface == "panel") SetNativeFocus(owner, !session.AttachedToGameMenu);
            else { lock (_gate) { if (_presentationOwner == owner) { owner.WantsFocus = true; ANousLaMain = true; } } }
            while (!token.IsCancellationRequested)
            {
                var events = await session.PollAsync(token).ConfigureAwait(false);
                foreach (var ev in events)
                {
                    if (token.IsCancellationRequested) break;
                    if (ev.Name == "game-options-focus") SetNativeFocus(owner, ev.Args[1] == "panel");
                    else if (frame.Scene is { } scene)
                    {
                        if (ev.Name == "scene-action") scene.OnAction(ev.Args[1]);
                        else if (ev.Name == "scene-closed" && ev.Args[^1] == "back") scene.OnAction("dismiss");
                    }
                    else if (frame.Panel is { } panel)
                    {
                        // The wire ID is unique per opening; the business router uses a stable view ID.
                        var args = ev.Args.ToArray();
                        args[0] = panel.Id;
                        NativeInput?.Invoke(ev with { Args = args });
                    }
                }
                if (session.Ended || token.IsCancellationRequested) break;
                if (Volatile.Read(ref _presentationVersion) != frame.Version ||
                    !NativePresentationPolicy.Allows(_presentationOptions?.CurrentValue, family))
                {
                    var next = Frame(owner, family, context);
                    if (next is null) { handBack = true; break; }
                    if (!await session.PatchAsync(next.Patch, token).ConfigureAwait(false)) break;
                    frame = next;
                    lock (_gate) { owner.Panel = frame.Panel; owner.Scene = frame.Scene; }
                }
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!session.ConfirmedClosed && !await session.CloseAsync().ConfigureAwait(false))
                await Task.Delay(TimeSpan.FromSeconds(21)).ConfigureAwait(false);
            if (handBack) ShowClassic(owner);
            else DismissNative(owner);
        }
    }

    private void SetNativeFocus(PresentationOwner owner, bool panel)
    {
        lock (_gate)
        {
            if (_presentationOwner != owner || !Affiche) return;
            owner.WantsFocus = panel;
            ANousLaMain = panel;
            _dernierGeste = DateTime.UtcNow;
        }
        NativeFocus?.Invoke(panel);
    }
}

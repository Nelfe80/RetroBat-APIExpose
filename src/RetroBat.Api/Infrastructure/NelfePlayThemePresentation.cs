using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RetroBat.Api.Leaderboard;
using RetroBat.Api.Multiplayer;

namespace RetroBat.Api.Infrastructure;

/// <summary>Publishes the local cabinet's room and invitation counts for the game actually selected in ES.</summary>
public sealed class NelfePlayThemePresentation(EsNativePresentationClient client, MultiplayerSessionService sessions,
    IOptionsMonitor<ApiExposeOptions> options, ILogger<NelfePlayThemePresentation> logger) : BackgroundService
{
    private sealed record Snapshot(string Epoch, ulong Selection, string Values);
    private Snapshot? _published;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var enabled = NativePresentationPolicy.Allows(options.CurrentValue, "theme-data");
            try
            {
                if (enabled || _published is not null) await PublishAsync(enabled, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogDebug(ex, "Could not publish the current NelfePlay theme data."); }
            await Task.Delay(TimeSpan.FromSeconds(enabled ? 3 : 10), stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task PublishAsync(bool enabled, CancellationToken ct)
    {
        var context = await client.ProbeAsync("theme-data", ct).ConfigureAwait(false);
        if (context is null) return;
        // ES clears selection-scoped values on every selection change or restart.
        if (_published?.Epoch != context.Epoch || _published?.Selection != context.SelectionSequence)
            _published = null;
        if (context.SelectionSequence == 0 || !context.State.TryGetProperty("selection", out var selection) ||
            EsReturnedGame.Args(selection, 5) is not { } a || a[0] != "gamelist") return;

        var game = enabled ? sessions.JeuDe(a[4]) : null;
        var values = Values(game, sessions.Etat);
        if (values.Count == 0 && _published is null) return;
        var snapshot = new Snapshot(context.Epoch, context.SelectionSequence, JsonSerializer.Serialize(values));
        if (snapshot == _published) return;
        if (await client.ThemeDataAsync(context, new { selectionSequence = context.SelectionSequence, values }, ct).ConfigureAwait(false))
            _published = values.Count > 0 ? snapshot : null;
    }

    internal static Dictionary<string, object> Values(MultiplayerInstalledGame? selected, MultiplayerEtat state)
    {
        if (selected is null || string.IsNullOrEmpty(selected.Game.Id)) return new();
        var result = new Dictionary<string, object> { ["nelfeplay.game.available"] = true };
        if (Encoding.UTF8.GetByteCount(selected.Game.Name) is > 0 and <= 1024) result["nelfeplay.game.title"] = selected.Game.Name;
        // Unknown/offline never represents a confirmed zero. No names, addresses or session credentials leave APIExpose.
        if (state.Erreur is not null || state.MisAJourUtc is null) return result;
        result["nelfeplay.game.rooms"] = state.Rooms.Count(r => r.Game == selected.Game.Id && r.Content == selected.ContentKey);
        result["nelfeplay.game.invitations"] = state.Invitations.Count(i => i.Game == selected.Game.Id && i.Content == selected.ContentKey);
        return result;
    }
}

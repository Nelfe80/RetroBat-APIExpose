using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using RetroBat.Api.Controllers;
using RetroBat.Api.Infrastructure;
using RetroBat.Domain.Paths;

namespace RetroBat.Api.Multiplayer;

/// <summary>Contrat local LaunchSession v1. Seul le descripteur privé contient les paramètres du netplay.</summary>
internal sealed record MultiplayerManifest(int Version, string SessionId, string System, string Rom, string Emulator, string Core,
    string Role, int[] Ports, bool RequireProxy, Dictionary<string, string> Options)
{
    private static bool NativeName(string value) => CommandsController.NomDeLanceur(value) && value[0] != '.';

    internal static MultiplayerManifest? FromPlan(string system, string rom, string core, string role, IReadOnlyList<int> requestedPorts,
        IReadOnlyList<string> tokens, bool requireProxy)
    {
        if (!NativeName(system) || !NativeName(core)
            || role is not ("host" or "client") || !Path.IsPathFullyQualified(rom) || tokens.Count % 2 != 0
            || requestedPorts.Count == 0 || requestedPorts.Any(p => p is < 1 or > 16)
            || requestedPorts.Distinct().Count() != requestedPorts.Count) return null;

        var ports = requestedPorts.Order().ToArray();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < tokens.Count; i += 2)
        {
            var token = tokens[i];
            if (!token.StartsWith('-') || !values.TryAdd(token[1..], tokens[i + 1])) return null;
        }
        bool Matches(string key, string expected) => values.Remove(key, out var value) && value == expected;
        if (!Matches("netplay", "true") || !Matches("netplaymode", role) ||
            !Matches("netplay_device_layout", "custom_slot") || !Matches("netplay_custom_slot", string.Join('_', ports))) return null;

        string[] needed = role == "host"
            ? ["netplay.nickname", "netplay.password", "netplay.spectatepassword", "netplay.relay", "netplay.port", "netplay_public_announce"]
            : ["netplay.nickname", "netplayip", "netplayport", "netplaysession", "netplaypass"];
        if (!needed.All(values.ContainsKey)) return null;
        foreach (var (key, value) in values)
        {
            if (value.Length is < 1 or > 255 || value[0] == '-' ||
                value.Any(c => c < '!' || c > '~' || c is '"' or '\\')) return null;
            var ok = key switch
            {
                "netplay.port" or "netplayport" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535,
                "netplay_public_announce" => value == "true",
                "netplay.nickname" => CommandsController.NomDeLanceur(value) && value.Length <= 32,
                "netplay.relay" => NativeName(value) && !value.Equals("custom", StringComparison.OrdinalIgnoreCase),
                "netplayip" => Uri.CheckHostName(value) is UriHostNameType.IPv4 or UriHostNameType.IPv6 or UriHostNameType.Dns,
                "retroachievements" or "retroachievements.hardcore" or "OnScreenMsg" => value is "0" or "1",
                "rewind" or "autosave" or "runahead" => value == "0",
                "fastforward_ratio" => value is "1" or "1.000000",
                "bezel" or "netplaysession" => NativeName(value),
                _ => needed.Contains(key, StringComparer.Ordinal) && value.Length is >= 1 and <= 64 &&
                     value[0] != '-' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'),
            };
            if (!ok || (key.StartsWith("netplay", StringComparison.Ordinal) && !needed.Contains(key, StringComparer.Ordinal))) return null;
        }
        return new(1, Guid.NewGuid().ToString("N"), system, rom, "libretro", core, role, ports, requireProxy, values);
    }
}

internal sealed class NativeMultiplayerLaunch
{
    internal sealed record Owner(string SessionId, string Room);
    private sealed record Receipt(string SessionId, int LauncherPid, DateTimeOffset LauncherStartTimeUtc,
        string? System, string? Core, string? Role, int[]? Ports);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HttpClient Frontend = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:1234/"), Timeout = TimeSpan.FromSeconds(2),
        MaxResponseContentBufferSize = 4 * 1024 * 1024,
    };

    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly string _launcher;
    private readonly string _owner;
    private readonly TimeSpan _claimTimeout;
    private readonly ILogger _log;
    private readonly bool _checkFrontendProcess;

    internal NativeMultiplayerLaunch(ILogger log) : this(Frontend,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RetroBat", "launch-sessions"),
        Path.Combine(RetroBatPaths.RetroBatRoot, "emulationstation", "emulatorLauncher.exe"),
        Path.Combine(RetroBatPaths.PluginRoot, "state", "nelfeplay", "multiplayer-native.json"), TimeSpan.FromSeconds(30), log) { _checkFrontendProcess = true; }

    internal NativeMultiplayerLaunch(HttpClient http, string directory, string launcher, string owner, TimeSpan timeout, ILogger log)
        => (_http, _directory, _launcher, _owner, _claimTimeout, _log) = (http, directory, launcher, owner, timeout, log);

    internal static bool Enabled(ApiExposeOptions? options, int players) => players == 2 && options is { TestMode.Enabled: false,
        EsController: { Enabled: true, NativeMultiplayerLaunch: true } es } &&
        !string.Equals(es.Backend, "dry-run", StringComparison.OrdinalIgnoreCase);

    private string Part(string id, string suffix) => Path.Combine(_directory, id + suffix);
    private static bool ValidId(string? id) => Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id;
    private static string? StringValue(JsonElement obj, string key) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Version(JsonElement obj, string key, int version) => obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i == version;

    internal static string? SelectedEpoch(JsonElement caps, JsonElement events, MultiplayerManifest m, string availabilityEvent = "frontend-ready")
    {
        if (!Version(caps, "LaunchSession", 1) || !Version(caps, "Events", 2) ||
            StringValue(events, "epoch") is not { Length: > 0 and <= 80 } epoch ||
            !events.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object ||
            !state.TryGetProperty("availability", out var availability) || StringValue(availability, "event") != availabilityEvent ||
            !state.TryGetProperty("selection", out var selection) || StringValue(selection, "event") != "frontend-selection" ||
            !selection.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array || args.GetArrayLength() != 5 ||
            args.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String) || args[0].GetString() != "gamelist" ||
            args[3].GetString() != m.System || !string.Equals(args[4].GetString()?.Replace('\\', '/'), m.Rom.Replace('\\', '/'), StringComparison.Ordinal)) return null;
        return epoch;
    }

    private static void AtomicJson<T>(string filename, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filename)!);
        var temp = filename + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, Json);
                file.Flush(true);
            }
            File.Move(temp, filename);
        }
        finally { File.Delete(temp); }
    }

    // Null means no POST was attempted. After submission, even a lost response cannot select the direct path.
    internal sealed record Attempt(Process? Launcher, Leaderboard.EsReturnedGame? EsGame = null);
    internal async Task<Attempt?> TryStartAsync(MultiplayerManifest manifest, string room, Action prepare, Func<IntPtr, int, bool>? returnOverlayFocus = null, bool observeGame = false)
    {
        FileStream? image = null;
        var owns = false;
        try
        {
            var marker = Path.Combine(Path.GetDirectoryName(_launcher)!, "emulatorLauncher.session-v1.sha256");
            if (!File.Exists(marker)) return null;
            var frontendWindow = IntPtr.Zero;
            var frontendPid = 0;
            if (_checkFrontendProcess)
            {
                var processes = Process.GetProcessesByName("emulationstation");
                try
                {
                    if (processes.Length != 1 || !string.Equals(Path.GetDirectoryName(processes[0].MainModule?.FileName),
                        Path.GetDirectoryName(_launcher), StringComparison.OrdinalIgnoreCase)) return null;
                    frontendWindow = processes[0].MainWindowHandle;
                    frontendPid = processes[0].Id;
                }
                finally { foreach (var frontend in processes) frontend.Dispose(); }
            }
            image = File.Open(_launcher, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!string.Equals(File.ReadAllText(marker).Trim(), Convert.ToHexString(SHA256.HashData(image)), StringComparison.OrdinalIgnoreCase)) return null;
            var caps = await _http.GetFromJsonAsync<JsonElement>("caps").ConfigureAwait(false);
            if (!Version(caps, "LaunchSession", 1) || !Version(caps, "Events", 2)) return null;
            var events = await _http.GetFromJsonAsync<JsonElement>("events").ConfigureAwait(false);
            var epoch = SelectedEpoch(caps, events, manifest);
            if (epoch is null && SelectedEpoch(caps, events, manifest, "frontend-unavailable") is { } previous &&
                returnOverlayFocus?.Invoke(frontendWindow, frontendPid) == true)
            {
                // The existing selection must settle again in the same ES process after SDL regains focus.
                for (var poll = 0; poll < 5 && epoch is null; poll++)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    events = await _http.GetFromJsonAsync<JsonElement>("events").ConfigureAwait(false);
                    if (StringValue(events, "epoch") != previous) return null;
                    epoch = SelectedEpoch(caps, events, manifest);
                }
            }
            if (epoch is null || !events.TryGetProperty("latest", out var sequence) || sequence.ValueKind != JsonValueKind.Number ||
                !sequence.TryGetUInt64(out var after)) return null;
            // Persist ownership first, so a restart can revoke a queued descriptor or wait for its owner.
            AtomicJson(_owner, new Owner(manifest.SessionId, room));
            owns = true;
            AtomicJson(Part(manifest.SessionId, ".json"), manifest);
            prepare();
            string? requestId = null;
            var patience = _claimTimeout;
            try
            {
                using var response = await _http.PostAsJsonAsync("launch-session", new { sessionId = manifest.SessionId,
                    system = manifest.System, path = manifest.Rom, epoch }).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Accepted)
                    requestId = StringValue(await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false), "requestId");
                else if ((int)response.StatusCode is >= 400 and < 500)
                    patience = TimeSpan.Zero;
                _log.LogInformation("MULTIPLAYER : commande ES {Session}, HTTP {Status}", manifest.SessionId, (int)response.StatusCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException or NotSupportedException)
            {
                _log.LogInformation("MULTIPLAYER : réponse ES inconnue pour {Session}, vérification du reçu local", manifest.SessionId);
            }

            var process = await TrackAsync(manifest.SessionId, manifest, patience,
                requestId is null ? null : () => RejectedAsync(epoch, after, requestId, manifest.SessionId)).ConfigureAwait(false);
            var game = process is not null && observeGame
                ? await ObserveGameAsync(epoch, after, manifest).ConfigureAwait(false) : null;
            return new Attempt(process, game);
        }
        catch (Exception ex) when (!owns && ex is (IOException or UnauthorizedAccessException or JsonException or HttpRequestException or OperationCanceledException or Win32Exception or InvalidOperationException))
        {
            _log.LogDebug("MULTIPLAYER : lancement ES indisponible ({Type})", ex.GetType().Name);
            // An existing recovery journal belongs to a previous launch. Never start over it.
            return File.Exists(_owner) ? new Attempt(null) : null;
        }
        catch (Exception ex) when (owns)
        {
            _log.LogWarning("MULTIPLAYER : préparation ES interrompue ({Type})", ex.GetType().Name);
            var process = await TrackAsync(manifest.SessionId, manifest, TimeSpan.Zero).ConfigureAwait(false);
            return new Attempt(process);
        }
        finally { image?.Dispose(); }
    }

    private async Task<Leaderboard.EsReturnedGame?> ObserveGameAsync(string epoch, ulong after, MultiplayerManifest manifest)
    {
        try
        {
            var page = await _http.GetFromJsonAsync<JsonElement>("events?epoch=" + Uri.EscapeDataString(epoch) +
                "&after=" + after.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            return Leaderboard.EsReturnedGame.FromLaunch(page, epoch, manifest.System, manifest.Rom, manifest.SessionId);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or NotSupportedException)
        {
            // A launch already owned by the verified launcher succeeds independently of its optional results screen.
            return null;
        }
    }

    private async Task<bool> RejectedAsync(string epoch, ulong after, string requestId, string id)
    {
        try
        {
            var url = "events?epoch=" + Uri.EscapeDataString(epoch) + "&after=" + after.ToString(CultureInfo.InvariantCulture);
            var snapshot = await _http.GetFromJsonAsync<JsonElement>(url).ConfigureAwait(false);
            if (StringValue(snapshot, "epoch") != epoch || !snapshot.TryGetProperty("events", out var events) ||
                events.ValueKind != JsonValueKind.Array) return false;
            foreach (var entry in events.EnumerateArray())
            {
                var name = StringValue(entry, "event");
                if (name is not ("command-result" or "launch-session-rejected") ||
                    !entry.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array ||
                    args.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String)) continue;
                if (name == "launch-session-rejected" && args.GetArrayLength() == 2 && args[0].GetString() == id) return true;
                if (args.GetArrayLength() == 4 && args[0].GetString() == requestId && args[1].GetString() == "launch-session" &&
                    args[2].GetString() == id && args[3].GetString() is { Length: > 0 }) return true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or NotSupportedException)
        {
            // Journal reset, ES exit or malformed answer: the exclusive local receipt remains authoritative.
        }
        return false;
    }

    internal Owner? ReadOwner()
    {
        if (!File.Exists(_owner)) return null;
        var owner = JsonSerializer.Deserialize<Owner>(File.ReadAllBytes(_owner), Json);
        return owner is not null && ValidId(owner.SessionId) && !string.IsNullOrEmpty(owner.Room) ? owner :
            throw new InvalidDataException("Journal de lancement natif illisible.");
    }

    // If still queued, revocation races the launcher's exclusive Move to .claimed.json. Exactly one may win.
    private bool Revoke(string id)
    {
        var cancelled = Part(id, ".cancelled.json");
        try { File.Move(Part(id, ".json"), cancelled); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        File.Delete(cancelled);
        return true;
    }

    private Receipt? ReadReceipt(string id, string suffix)
    {
        var path = Part(id, suffix);
        if (!File.Exists(path)) return null;
        var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path), Json);
        return receipt?.SessionId == id ? receipt : null;
    }

    private Process? Resolve(Receipt receipt)
    {
        if (receipt.LauncherPid < 1) return null;
        Process process;
        try { process = Process.GetProcessById(receipt.LauncherPid); }
        catch (ArgumentException) { return null; }
        try
        {
            // Holding the handle pins the process generation across further PID reuse.
            _ = process.Handle;
            if (!process.HasExited && process.StartTime.ToUniversalTime() == receipt.LauncherStartTimeUtc.UtcDateTime &&
                string.Equals(process.MainModule?.FileName, _launcher, StringComparison.OrdinalIgnoreCase)) return process;
        }
        catch (InvalidOperationException) { }
        catch { process.Dispose(); throw; }
        process.Dispose();
        return null;
    }

    internal async Task<Process?> TrackAsync(string id, MultiplayerManifest? manifest, TimeSpan patience, Func<Task<bool>>? rejected = null)
    {
        var elapsed = Stopwatch.StartNew();
        var nextCheck = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                var started = ReadReceipt(id, ".started.json");
                var claim = started ?? ReadReceipt(id, ".claimed-pid.json");
                if (claim is not null)
                {
                    var proc = Resolve(claim);
                    if (proc is null) return null;
                    if (manifest is null) return proc; // Recovery only waits for exit.
                    if (started is not null)
                    {
                        if (started.System == manifest.System && started.Core == manifest.Core && started.Role == manifest.Role &&
                            started.Ports is not null && started.Ports.SequenceEqual(manifest.Ports)) return proc;
                        using (proc) await proc.WaitForExitAsync().ConfigureAwait(false);
                        return null;
                    }
                    using (proc)
                    {
                        if (File.Exists(Part(id, ".finished.json")))
                        {
                            await proc.WaitForExitAsync().ConfigureAwait(false);
                            return null;
                        }
                    }
                }
                if (claim is null && File.Exists(Part(id, ".finished.json"))) return null;
                if (claim is null && rejected is not null && elapsed.Elapsed >= nextCheck)
                {
                    if (await rejected().ConfigureAwait(false)) patience = TimeSpan.Zero;
                    nextCheck = elapsed.Elapsed + TimeSpan.FromSeconds(1);
                }
                if (elapsed.Elapsed >= patience)
                {
                    if (Revoke(id)) return null;
                    // A crash between claiming and recording the PID can leave no receipt.
                    // No later claim is possible once the descriptor has disappeared.
                    var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(_launcher));
                    try { if (claim is null && candidates.Length == 0) return null; }
                    finally { foreach (var candidate in candidates) candidate.Dispose(); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
            {
                _log.LogDebug("MULTIPLAYER : reçu en attente pour {Session} ({Type})", id, ex.GetType().Name);
            }
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    internal void Clean(string id)
    {
        if (!ValidId(id)) return;
        if (Directory.Exists(_directory))
        {
            foreach (var suffix in new[] { ".json", ".claimed.json", ".claimed-pid.json", ".started.json", ".finished.json", ".cancelled.json" })
                File.Delete(Part(id, suffix));
        }
        if (ReadOwner()?.SessionId == id) File.Delete(_owner);
    }
}

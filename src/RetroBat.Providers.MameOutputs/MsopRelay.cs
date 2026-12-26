using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace RetroBat.Providers.MameOutputs;

public sealed record MsopOptions(bool Enabled = false, string? Manifest = null, int Port = 0)
{
    public (string? Version, int Port) Detect()
    {
        int port = Port;
        string? version = null;
        if (File.Exists(Manifest))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Manifest));
            var root = json.RootElement;
            var plugin = root.GetProperty("plugin");
            if (plugin.GetProperty("name").GetString() != "stateoutput")
                throw new InvalidDataException("Expected stateoutput/plugin.json");
            version = plugin.GetProperty("version").GetString();
            if (port == 0 && (plugin.TryGetProperty("relayport",out var field) ||
                root.TryGetProperty("relayport",out field))) port = field.GetInt32();
        }
        if (port == 0) port = 8004;
        if (port is <1024 or >65535 or 8000) throw new InvalidDataException("Invalid MSOP port");
        return (version,port);
    }
}

public partial class MameOutputsProvider
{
    private readonly MsopOptions _msop;
    private volatile string _state = "off";
    private string? _version;
    private int _port;
    private bool _direct;
    public object RelayStatus => new { enabled = _msop.Enabled, version = _version, port = _port, state = _state };

    private async Task ListenAsync(CancellationToken token)
    {
        try
        {
            (_version,_port) = _msop.Detect();
            if (!_msop.Enabled) return;
            using var server = new TcpListener(IPAddress.Loopback,_port) { ExclusiveAddressUse = true };
            server.Start(1);
            _logger?.LogInformation("MSOP listening on loopback:{Port}, manifest version {Version}",_port,_version);
            while (!token.IsCancellationRequested)
            {
                _state = "listening";
                using var client = await server.AcceptTcpClientAsync(token);
                try
                {
                    _state = "connected";
                    await ReadFramesAsync(client,true,token);
                }
                catch (Exception ex) when (ex is IOException or SocketException)
                {
                    _logger?.LogDebug(ex,"MSOP disconnected");
                }
                finally
                {
                    lock (_inputLock)
                        if (_direct) ProcessLine("mame_stop = 1",true);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _state = ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? "port-in-use" : "unavailable";
            _logger?.LogWarning(ex,"MSOP listener unavailable, retaining MAME network client");
            return;
        }
        if (_msop.Enabled) _state = "stopped";
    }
}

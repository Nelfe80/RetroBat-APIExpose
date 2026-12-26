using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;

namespace RetroBat.Providers.MameOutputs;

public partial class MameOutputsProvider : IProvider
{
    private readonly bool _uShoot;
    private string NetworkSource => _uShoot ? "ushoot.network" : "mame.network";
    private readonly IEventBus _eventBus;
    private readonly ILogger<MameOutputsProvider>? _logger;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, MameSignal> _signals = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announcedSignals = new(StringComparer.OrdinalIgnoreCase);
    private string _networkRom = "";
    private string _machineName = string.Empty;
    private bool _hadActiveConnection;
    private bool _waitingForServerLogged;
    private bool _serverUnavailableLogged;

    public MameOutputsProvider(IEventBus eventBus, ILogger<MameOutputsProvider>? logger = null, MsopOptions? msop = null, bool uShoot = false)
    {
        _eventBus = eventBus;
        _uShoot = uShoot;
        _logger = logger;
        _msop = msop ?? new();
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _workerTask = Task.WhenAll(RunAsync(_cts.Token), ListenAsync(_cts.Token));
        _logger?.LogInformation("MameOutputsProvider started in client mode for 127.0.0.1:8000");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts != null)
        {
            _cts.Cancel();
        }

        if (_workerTask != null)
        {
            try
            {
                await Task.WhenAny(_workerTask, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken));
            }
            catch
            {
                // Ignore exceptions during shutdown
            }
        }
        
        _logger?.LogInformation("MameOutputsProvider stopped");
    }

    public bool IsHealthy() => _workerTask != null && !_workerTask.IsCompleted;

    public MameOutputEvent GetSnapshot()
    {
        lock (_stateLock)
        {
            return new MameOutputEvent
            {
                Source = _direct ? "msop.relay" : NetworkSource,
                Port = _direct ? _port : 8000,
                MachineName = _machineName,
                Signals = _signals.Values
                    .OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(s => new MameSignal
                    {
                        Key = s.Key, UShoot = s.UShoot,
                        Value = s.Value,
                        Ts = s.Ts
                    })
                    .ToList()
            };
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient();
                if (!_waitingForServerLogged)
                {
                    _logger?.LogInformation("Connecting to MAME output server on 127.0.0.1:8000");
                    _waitingForServerLogged = true;
                }

                await client.ConnectAsync("127.0.0.1", 8000, token);
                _logger?.LogInformation("Connected to MAME output server");
                _hadActiveConnection = true;
                _waitingForServerLogged = false;
                _serverUnavailableLogged = false;

                try { await ReadFramesAsync(client,false,token); }
                finally
                {
                    lock (_inputLock)
                    {
                        _networkRom = "";
                        if (_uShoot && !_direct) ProcessLine("mame_stop = 1",false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                if (_hadActiveConnection)
                {
                    _logger?.LogInformation("Disconnected from MAME output server");
                    _hadActiveConnection = false;
                    _waitingForServerLogged = false;
                }

                // No game with output-network is running: this is expected and should stay quiet.
                if (!_serverUnavailableLogged)
                {
                    _logger?.LogDebug("MAME output server not available on 127.0.0.1:8000");
                    _serverUnavailableLogged = true;
                }
            }
            catch (IOException ex) when (ex.InnerException is SocketException socketEx && socketEx.SocketErrorCode == SocketError.ConnectionReset)
            {
                if (_hadActiveConnection)
                {
                    _logger?.LogInformation("MAME output server closed the connection");
                    _hadActiveConnection = false;
                    _waitingForServerLogged = false;
                    _serverUnavailableLogged = false;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _hadActiveConnection = false;
                _waitingForServerLogged = false;
                _serverUnavailableLogged = false;
                _logger?.LogWarning(ex, "Error reading MAME output stream");
            }

            if (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private readonly object _inputLock = new();

    private async Task ReadFramesAsync(TcpClient client, bool direct, CancellationToken token)
    {
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        // MAME can terminate a signal with CR alone. ReadLineAsync can
        // wait for the next signal to decide whether LF follows it.
        var buffer = new char[1024];
        var line = new StringBuilder();
        bool overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                var c = buffer[i];
                if (c is '\r' or '\n')
                {
                    if (!overflow && line.Length > 0) lock (_inputLock) ProcessLine(line.ToString(),direct);
                    line.Clear();
                    overflow = false;
                }
                else if (line.Length < 4096) line.Append(c);
                else overflow = true;
            }
        }
        if (!overflow && line.Length > 0) lock (_inputLock) ProcessLine(line.ToString(),direct);
    }

    private void ProcessLine(string line, bool direct)
    {
        var parts = line.Split('=', 2);
        if (parts.Length != 2)
        {
            return;
        }

        var key = parts[0].Trim();
        var rawValue = parts[1].Trim();

        bool start = key.Equals("mame_start", StringComparison.OrdinalIgnoreCase);
        bool stop = key.Equals("mame_stop", StringComparison.OrdinalIgnoreCase);
        if (!direct && start && rawValue == "___empty")
        {
            start = false;
            stop = true;
        }
        // A live relay owns the session. Network may complement it only for the same ROM.
        if (!direct && start) _networkRom = rawValue;
        if (!direct && stop) _networkRom = "";
        if (!direct && _direct && (start || stop || _networkRom != _machineName)) return;
        if (direct && !start && !_direct) return;
        string source = direct ? "msop.relay" : NetworkSource;
        int port = direct ? _port : 8000;
        if (start)
        {
            lock (_stateLock)
            {
                bool sameNetworkGame = direct && !_direct && rawValue == _machineName;
                _direct = direct;
                if (sameNetworkGame) return;
                _machineName = rawValue;
                _signals.Clear();
                _announcedSignals.Clear();
            }

            _logger?.LogInformation("MAME output session started for {MachineName}", rawValue);

            _eventBus.PublishAsync(new EventEnvelope
            {
                Type = "mame.session.started",
                Payload = new
                {
                    source, port,
                    machineName = rawValue,
                    ts = DateTime.Now
                }
            });
            return;
        }

        if (stop)
        {
            lock (_stateLock)
            {
                _direct = false;
                _machineName = string.Empty;
                _signals.Clear();
                _announcedSignals.Clear();
            }
            return;
        }

        if (key.Length > 0 && int.TryParse(rawValue, out var val))
        {
            if (!direct && _uShoot && _networkRom == "") return;
            var metadata = !direct && _uShoot ? UShootOutput.Parse(key) : null;
            var discoveredNow = false;

            lock (_stateLock)
            {
                discoveredNow = _announcedSignals.Add(key);
                _signals[key] = new MameSignal { Key = key, Value = val, UShoot = metadata, Ts = DateTime.Now };
            }

            if (discoveredNow)
            {
                _logger?.LogInformation("Detected MAME output signal {SignalKey}; listening for updates", key);
            }

            var payload = new MameOutputEvent
            {
                Source = source,
                Port = port,
                MachineName = GetMachineName(),
                Signals = new List<MameSignal>
                {
                    new MameSignal { Key = key, Value = val, UShoot = metadata, Ts = DateTime.Now }
                }
            };

            var evt = new EventEnvelope
            {
                Type = "mame.output.changed",
                Payload = payload
            };

            _eventBus.PublishAsync(evt);
        }
    }

    private string GetMachineName()
    {
        lock (_stateLock)
        {
            return _machineName;
        }
    }
}

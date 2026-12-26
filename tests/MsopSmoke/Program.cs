using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Providers.MameOutputs;

if (args is ["--plugin"])
{
    var capture = new Capture();
    var receiver = new MameOutputsProvider(capture, msop: new MsopOptions(true));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await receiver.StartAsync(deadline.Token);
    try
    {
        if (!JsonSerializer.Serialize(receiver.RelayStatus).Contains("listening"))
            throw new Exception("Free port 8004 before running this test");
        Console.WriteLine("READY MSOP");
        bool version = false;
        while (true)
        {
            var evt = await capture.Events.Reader.ReadAsync(deadline.Token);
            if (evt.Payload is not MameOutputEvent sample) continue;
            if (sample.MachineName != "le2" || sample.Source != "msop.relay") throw new Exception("unexpected source");
            var sig = sample.Signals.Single();
            if (sig.Key == "MSOP_Plugin_Version" && sig.Value == 945) version = true;
            if (sig.Key == "pause" && sig.Value == 1 && version) break;
        }
        while (receiver.GetSnapshot().Signals.Count != 0) await Task.Delay(20,deadline.Token);
        Console.WriteLine("MSOP 9.4.5 plugin TCP probe OK");
    }
    finally { await receiver.StopAsync(); }
    return;
}

// Reserve the port before starting the provider. Never send to a live emulator.
using var server = new TcpListener(IPAddress.Loopback, 8000);
server.Start();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = timeout.Token;
var bus = new Capture();
var provider = new MameOutputsProvider(bus);
await provider.StartAsync(token);
try
{
    using var client = await server.AcceptTcpClientAsync(token);
    using var writer = new StreamWriter(client.GetStream()) { AutoFlush = true, NewLine = "\r" };
    await writer.WriteLineAsync("mame_start = demo");
    await writer.WriteLineAsync("lamp0 = 1");
    await writer.WriteAsync("MSOP_P2_");
    await writer.WriteLineAsync("Ammo = 7");
    await writer.WriteLineAsync("MSOP_Credits = 3");
    await writer.WriteLineAsync("MSOP_P1_Recoil = invalid");
    await writer.WriteLineAsync("MSOP_P1_Recoil = 0");
    if ((await bus.Events.Reader.ReadAsync(token)).Type != "mame.session.started")
        throw new Exception("session");
    foreach (var (key, value, metadata) in new (string, int, MsopOutput?)[]
    {
        ("lamp0", 1, null), ("MSOP_P2_Ammo", 7, new(2, "Ammo")),
        ("MSOP_Credits", 3, new(null, "Credits")), ("MSOP_P1_Recoil", 0, new(1, "Recoil"))
    })
    {
        var evt = await bus.Events.Reader.ReadAsync(token);
        var signal = ((MameOutputEvent)evt.Payload!).Signals.Single();
        if (evt.Type != "mame.output.changed" || signal.Key != key ||
            signal.Value != value || signal.Msop != metadata ||
            JsonSerializer.Serialize(signal).Contains("\"Msop\"") != (metadata != null))
            throw new Exception(key);
    }
    var snap = provider.GetSnapshot();
    if (snap.Signals.Count != 4 || snap.Signals.Count(s => s.Msop != null) != 3 ||
        MsopOutput.Parse("MSOP_P1_FFB_Spring") != new MsopOutput(1, "FFB_Spring") ||
        MsopOutput.Parse("MSOP_P0_Ammo") != null) throw new Exception("snapshot");
    await writer.WriteLineAsync("mame_stop = 1");
    while (provider.GetSnapshot().MachineName != "") await Task.Delay(10, token);
    if (provider.GetSnapshot().Signals.Count != 0 || bus.Events.Reader.TryRead(out _))
        throw new Exception("stale or duplicate event");
    Console.WriteLine("MSOP TCP smoke OK");
}
finally { await provider.StopAsync(); }

// Simulate MSOP 9.4.5 as a TCP CLIENT. No MESH or modified plugin.
var guns = new MameOutputsProvider(bus,uShoot:true);
await guns.StartAsync(token);
try
{
    using var client = await server.AcceptTcpClientAsync(token);
    var stream = client.GetStream();
    await stream.WriteAsync("mame_start = ___empty\rmame_stop = 1\rmame_start = vcop2\rP2_Ammo = 6\r"u8.ToArray(),token);
    await bus.Events.Reader.ReadAsync(token);
    var evt = (MameOutputEvent)(await bus.Events.Reader.ReadAsync(token)).Payload!;
    if (evt.Source != "ushoot.network" || evt.MachineName != "vcop2" ||
        evt.Signals.Single().UShoot != new UShootOutput(2,"Ammo") ||
        guns.GetSnapshot().Signals.Single().Value != 6) throw new Exception("U-Shoot delta");
    await stream.WriteAsync("mame_stop = 1\rmame_start = ___empty\r"u8.ToArray(),token);
    while (guns.GetSnapshot().MachineName != "") await Task.Delay(10,token);
    if (bus.Events.Reader.TryRead(out _)) throw new Exception("phantom session");
    Console.WriteLine("U-Shoot TCP OK");
}
finally { await guns.StopAsync(); }
server.Stop();
var manifest = Path.GetTempFileName();
try
{
    using var reservation = new TcpListener(IPAddress.Loopback,0);
    reservation.Start();
    var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    File.WriteAllText(manifest, $$"""{"plugin":{"name":"stateoutput","version":"9.4.5","relayport":{{port}}} }""");
    var options = new MsopOptions(true,manifest);
    if (options.Detect() != ("9.4.5",port)) throw new Exception("manifest");
    var blocked = new MameOutputsProvider(bus,msop:options);
    await blocked.StartAsync(token);
    if (!JsonSerializer.Serialize(blocked.RelayStatus).Contains("port-in-use")) throw new Exception("listener conflict");
    await blocked.StopAsync();
    reservation.Stop();
    var direct = new MameOutputsProvider(bus,msop:options);
    await direct.StartAsync(token);
    try
    {
        for (int pass=0; pass<2; pass++)
        {
            using var plugin = new TcpClient();
            await plugin.ConnectAsync(IPAddress.Loopback,port,token);
            var stream = plugin.GetStream();
            await stream.WriteAsync("mame_start = demo\r\nMSOP_P1_Am"u8.ToArray(),token);
            await stream.WriteAsync("mo = 42\r\nlamp0 = 1\r\n"u8.ToArray(),token);
            if ((await bus.Events.Reader.ReadAsync(token)).Type != "mame.session.started") throw new Exception("start");
            var sample = (MameOutputEvent)(await bus.Events.Reader.ReadAsync(token)).Payload!;
            if (sample.Source != "msop.relay" || sample.Port != port || sample.Signals.Single().Msop != new MsopOutput(1,"Ammo"))
                throw new Exception("relay metadata");
            await bus.Events.Reader.ReadAsync(token);
            if (direct.GetSnapshot().Signals.Count != 2) throw new Exception("relay snapshot");
            if (pass == 0) await stream.WriteAsync("mame_stop = 1\r\n"u8.ToArray(),token);
            plugin.Close();
            while (direct.GetSnapshot().Signals.Count > 0) await Task.Delay(10,token);
        }
        Console.WriteLine("Direct MSOP, conflict, stop, disconnect and reconnect OK");
    }
    finally { await direct.StopAsync(); }
}
finally { File.Delete(manifest); }

sealed class Capture : IEventBus
{
    internal Channel<EventEnvelope> Events { get; } = Channel.CreateUnbounded<EventEnvelope>();
    public Task PublishAsync<T>(T evt) where T : class =>
        Events.Writer.WriteAsync((EventEnvelope)(object)evt).AsTask();
    public IDisposable Subscribe<T>(Action<T> handler) where T : class => throw new NotSupportedException();
}

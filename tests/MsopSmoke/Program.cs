using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Channels;
using RetroBat.Domain.Events;
using RetroBat.Domain.Interfaces;
using RetroBat.Providers.MameOutputs;

// Reserve the port before starting the provider. Never send to a live emulator.
using var server = new TcpListener(IPAddress.Loopback, 8000);
server.Start();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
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

sealed class Capture : IEventBus
{
    internal Channel<EventEnvelope> Events { get; } = Channel.CreateUnbounded<EventEnvelope>();
    public Task PublishAsync<T>(T evt) where T : class =>
        Events.Writer.WriteAsync((EventEnvelope)(object)evt).AsTask();
    public IDisposable Subscribe<T>(Action<T> handler) where T : class => throw new NotSupportedException();
}

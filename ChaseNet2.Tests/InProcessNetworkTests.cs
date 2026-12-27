using System.Diagnostics;
using ChaseNet2.Transport;
using Xunit;

namespace ChaseNet2.Tests;

public class InProcessNetworkTests
{
    [Fact]
    public async Task ThreadedManagersExchangeLargeMessagesWithoutASocket()
    {
        var network = new InProcessNetwork();
        using var server = new ConnectionManager(new TransportSettings { TicketKey = TicketKey.Generate(), TargetUpdateRate = 60 }, network);
        using var client = new ConnectionManager(new TransportSettings { TargetUpdateRate = 60 }, network);
        server.Serializer.RegisterType<DummyMessage>();
        client.Serializer.RegisterType<DummyMessage>();
        server.Start();
        client.Start();

        var connection = Helpers.Join(client, server);
        var content = new DummyMessage(1024 * 1024);
        var message = connection.EnqueueMessage(MessageType.Reliable, 1000, content);

        Assert.True(await connection.WaitForDeliveryAsync(message).WaitAsync(TimeSpan.FromSeconds(10)));
        server.Dispatch();
        Assert.True(Assert.Single(server.Connections).IncomingMessages.TryDequeue(out var received));
        Assert.True(received.As<DummyMessage>() == content);
    }

    [Fact]
    public async Task NetworksDoNotReachEachOther()
    {
        using var server = new ConnectionManager(new TransportSettings { TicketKey = TicketKey.Generate() }, new InProcessNetwork());
        using var client = new ConnectionManager(new TransportSettings { ConnectTimeout = TimeSpan.FromMilliseconds(200) }, new InProcessNetwork());

        var connection = Helpers.Join(client, server);

        Assert.True(await Helpers.UpdateUntil(() => connection.CloseReason == CloseReason.NoAnswer, server, client));
    }

    [Fact]
    public async Task WaitingForAPacketSleepsUntilOneArrives()
    {
        var network = new InProcessNetwork();
        using var receiver = network.Open(1000);
        using var sender = network.Open(1000);

        // even the shortest wait really waits, so an idle network thread does not spin
        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            Assert.False(receiver.WaitForPacket(100));
        }
        Assert.True(stopwatch.ElapsedMilliseconds >= 25, $"50 waits took {stopwatch.ElapsedMilliseconds} ms");

        stopwatch.Restart();
        var waiting = Task.Run(() => receiver.WaitForPacket(5_000_000));
        await Task.Delay(50);
        sender.Send(new byte[] { 1, 2 }, receiver.LocalEndPoint!);
        Assert.True(await waiting);
        Assert.True(stopwatch.ElapsedMilliseconds < 3000);
        Assert.Equal(new byte[] { 1, 2 }, receiver.Receive(out var from));
        Assert.Equal(sender.LocalEndPoint, from);
        Assert.False(receiver.HasPacket);
    }

    [Fact]
    public void FullReceiverLosesPackets()
    {
        var network = new InProcessNetwork();
        using var receiver = network.Open(1000);
        using var sender = network.Open(1000);

        for (int i = 0; i < 5; i++)
        {
            sender.Send(new byte[300], receiver.LocalEndPoint!);
        }

        int arrived = 0;
        while (receiver.HasPacket)
        {
            Assert.NotNull(receiver.Receive(out _));
            arrived++;
        }
        Assert.Equal(3, arrived);
    }
}

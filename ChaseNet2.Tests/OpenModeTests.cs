using ChaseNet2.Transport;
using Xunit;

namespace ChaseNet2.Tests;

/// <summary>Clients without a ticket, where the server allows them.</summary>
public class OpenModeTests
{
    private static ConnectionManager Manager(InProcessNetwork network, Action<TransportSettings>? configure = null)
    {
        var settings = new TransportSettings { ConnectTimeout = TimeSpan.FromMilliseconds(500), ConnectRetryInterval = TimeSpan.FromMilliseconds(30) };
        configure?.Invoke(settings);
        var manager = new ConnectionManager(settings, network);
        manager.Serializer.RegisterType<DummyMessage>();
        return manager;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NobodyGetsInWithoutATicketUnlessTheServerAllowsIt(bool serverHasKey)
    {
        Assert.False(new TransportSettings().AllowUnauthenticated);
        var network = new InProcessNetwork();
        using var server = Manager(network, s => s.TicketKey = serverHasKey ? TicketKey.Generate() : null);
        using var client = Manager(network);

        var connection = client.CreateConnection(server.LocalEndPoint!);
        Assert.True(await Helpers.UpdateUntil(() => connection.CloseReason != CloseReason.None, server, client));

        Assert.Equal(CloseReason.NoAnswer, connection.CloseReason);
        Assert.Empty(server.Connections);
        Assert.Equal(0, server.Statistics.PacketsSent);
        Assert.True(server.Statistics.RejectedPackets > 0);
    }

    [Fact]
    public async Task ClientWithoutATicketTalksBothWaysAndHasNoPlayerId()
    {
        var network = new InProcessNetwork();
        using var server = Manager(network, s => s.AllowUnauthenticated = true);
        using var client = Manager(network);

        var connection = client.CreateConnection(server.LocalEndPoint!);
        // waits until there is a key
        var early = connection.EnqueueMessage(MessageType.Reliable, 7, new DummyMessage());
        Assert.True(await Helpers.UpdateUntil(() => early.State == MessageState.Delivered, server, client));
        var accepted = Assert.Single(server.Connections);
        Assert.Null(accepted.PlayerId);
        Assert.Equal(connection.ConnectionId, accepted.ConnectionId);
        var back = accepted.EnqueueMessage(MessageType.Reliable, 7, new DummyMessage());
        Assert.True(await Helpers.UpdateUntil(() => back.State == MessageState.Delivered, server, client));
        Assert.Equal(ConnectionState.Connected, connection.State);

        client.RemoveConnection(connection.ConnectionId);
        Assert.True(await Helpers.UpdateUntil(() => accepted.CloseReason == CloseReason.ClosedByPeer, server, client));
    }

    [Fact]
    public async Task TicketsStillWorkBesideIt()
    {
        var network = new InProcessNetwork();
        using var server = Manager(network, s => (s.TicketKey, s.AllowUnauthenticated) = (TicketKey.Generate(), true));
        using var client = Manager(network);

        var known = Helpers.Join(client, server, "alice");
        var unknown = client.CreateConnection(server.LocalEndPoint!);
        Assert.True(await Helpers.UpdateUntil(() => known.State == ConnectionState.Connected && unknown.State == ConnectionState.Connected, server, client));

        Assert.Equal(new[] { "alice", null }, server.Connections.Select(c => c.PlayerId).OrderBy(id => id is null));
    }

    [Fact]
    public async Task FullServerSaysSo()
    {
        var network = new InProcessNetwork();
        using var server = Manager(network, s => (s.AllowUnauthenticated, s.MaximumConnections) = (true, 1));
        using var client = Manager(network);

        var first = client.CreateConnection(server.LocalEndPoint!);
        Assert.True(await Helpers.UpdateUntil(() => first.State == ConnectionState.Connected, server, client));
        var second = client.CreateConnection(server.LocalEndPoint!);
        Assert.True(await Helpers.UpdateUntil(() => second.CloseReason != CloseReason.None, server, client));

        Assert.Equal(CloseReason.ServerFull, second.CloseReason);
        Assert.Single(server.Connections);
    }

    [Fact]
    public async Task ConnectsWhenPacketsGetLost()
    {
        var network = new InProcessNetwork();
        void Lossy(TransportSettings settings) => (settings.AllowUnauthenticated, settings.SimulatedPacketLoss, settings.ConnectRetryInterval, settings.ConnectTimeout) =
            (true, 0.5f, TimeSpan.FromMilliseconds(50), Helpers.DefaultTimeout);
        using var server = Manager(network, Lossy);
        using var client = Manager(network, Lossy);

        var connections = Enumerable.Range(0, 8).Select(_ => client.CreateConnection(server.LocalEndPoint!)).ToArray();

        Assert.True(await Helpers.UpdateUntil(() => connections.All(c => c.State == ConnectionState.Connected), server, client));
        Assert.Equal(8, server.Connections.Count);

        // Both ends came to the same keys. Without loss, because a reliable message gives up after five tries.
        server.Settings.SimulatedPacketLoss = client.Settings.SimulatedPacketLoss = 0;
        foreach (var connection in connections) connection.EnqueueMessage(MessageType.Reliable, 7, new DummyMessage());
        Assert.True(await Helpers.UpdateUntil(() => server.Connections.All(c => c.IncomingMessages.Count == 1), server, client));
    }

    [Fact]
    public void ChangedHandshakeIsNotAccepted()
    {
        using var keyPair = OpenHandshake.CreateKeyPair();
        var hello = OpenHandshake.CreateHello(keyPair, new byte[Handshake.SaltSize]);
        Assert.True(OpenHandshake.TryAnswer(hello, CloseReason.None, out var serverKey, out var answer));
        Assert.True(OpenHandshake.TryReadAnswer(answer, keyPair, hello, out var clientKey, out _));
        Assert.Equal(serverKey, clientKey);
        // no more traffic out than in
        Assert.True(answer.Length <= hello.Length);

        for (int i = 9; i < answer.Length; i++)
        {
            var changed = (byte[])answer.Clone();
            changed[i] ^= 1;
            Assert.False(OpenHandshake.TryReadAnswer(changed, keyPair, hello, out _, out _));
        }
        // not a point on the curve
        var bad = (byte[])hello.Clone();
        bad.AsSpan(1 + Handshake.SaltSize, 64).Fill(0xFF);
        Assert.False(OpenHandshake.TryAnswer(bad, CloseReason.None, out _, out _));
    }

    [Fact]
    public async Task LateCopyOfAHelloDoesNotComeBackAsAConnection()
    {
        var network = new InProcessNetwork();
        using var server = Manager(network, s => s.AllowUnauthenticated = true);
        using var client = Manager(network);
        using var keyPair = OpenHandshake.CreateKeyPair();
        var hello = OpenHandshake.CreateHello(keyPair, new byte[Handshake.SaltSize]);

        client.SendPacket(hello, server.LocalEndPoint!);
        Assert.True(await Helpers.UpdateUntil(() => server.Connections.Count == 1, server, client));
        client.SendPacket(hello, server.LocalEndPoint!);
        await Helpers.UpdateManagers(server, client);
        Assert.Single(server.Connections);

        server.RemoveConnection(server.Connections[0].ConnectionId);
        client.SendPacket(hello, server.LocalEndPoint!);
        await Helpers.UpdateManagers(server, client);
        Assert.Empty(server.Connections);
    }
}

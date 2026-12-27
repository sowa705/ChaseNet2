using System.Net;
using System.Net.Sockets;
using ChaseNet2.Transport;
using Xunit;

namespace ChaseNet2.Tests;

/// <summary>Who may connect, and what happens to packets that are not genuine.</summary>
public class SecurityTests
{
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static ConnectionManager Server(InProcessNetwork network, Action<TransportSettings>? configure = null)
    {
        var settings = new TransportSettings { TicketKey = TicketKey.Generate() };
        configure?.Invoke(settings);
        return WithTypes(new ConnectionManager(settings, network));
    }

    private static ConnectionManager Client(InProcessNetwork network) =>
        WithTypes(new ConnectionManager(new TransportSettings { ConnectTimeout = TimeSpan.FromMilliseconds(500), ConnectRetryInterval = TimeSpan.FromMilliseconds(50) }, network));

    private static ConnectionManager WithTypes(ConnectionManager manager)
    {
        manager.Serializer.RegisterType<DummyMessage>();
        return manager;
    }

    [Fact]
    public void TicketTellsTheServerWhoAndWithWhichKey()
    {
        var key = TicketKey.Generate();
        var grant = key.Issue("auth0|żółw", Minute);

        Assert.True(TicketKey.FromBase64(key.ToBase64()).TryOpen(grant.Ticket, out var ticket));
        Assert.Equal("auth0|żółw", ticket.PlayerId);
        Assert.Equal(grant.SessionKey, ticket.SessionKey);
        Assert.InRange(ticket.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromSeconds(50), Minute);
        Assert.Equal(-1, grant.Ticket.AsSpan().IndexOf(grant.SessionKey));
    }

    [Fact]
    public void ChangedOrForeignTicketDoesNotOpen()
    {
        var key = TicketKey.Generate();
        var ticket = key.Issue("player", Minute).Ticket;

        Assert.False(TicketKey.Generate().TryOpen(ticket, out _));
        Assert.False(key.TryOpen(ticket[..^1], out _));
        Assert.False(key.TryOpen(Array.Empty<byte>(), out _));
        for (int i = 0; i < ticket.Length; i++)
        {
            var changed = (byte[])ticket.Clone();
            changed[i] ^= 1;
            Assert.False(key.TryOpen(changed, out _));
        }
    }

    [Fact]
    public async Task ServerLearnsThePlayerFromTheTicket()
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var client = Client(network);

        var connection = Helpers.Join(client, server, "alice");
        Assert.True(await Helpers.UpdateUntil(() => connection.State == ConnectionState.Connected, server, client));

        var accepted = Assert.Single(server.Connections);
        Assert.Equal("alice", accepted.PlayerId);
        Assert.Equal(connection.ConnectionId, accepted.ConnectionId);
        Assert.Equal(ConnectionState.Connected, accepted.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerDoesNotAnswerWithoutAValidTicket(bool serverHasKey)
    {
        var network = new InProcessNetwork();
        using var server = Server(network, s => s.TicketKey = serverHasKey ? s.TicketKey : null);
        using var client = Client(network);

        var connection = client.CreateConnection(server.LocalEndPoint!, TicketKey.Generate().Issue("player", Minute));
        Assert.True(await Helpers.UpdateUntil(() => connection.CloseReason != CloseReason.None, server, client));

        Assert.Equal(CloseReason.NoAnswer, connection.CloseReason);
        Assert.Empty(client.Connections);
        Assert.Empty(server.Connections);
        Assert.Equal(0, server.Statistics.PacketsSent);
        Assert.True(server.Statistics.RejectedPackets > 0);
    }

    [Fact]
    public async Task TicketWithoutItsSessionKeyIsWorthless()
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var client = Client(network);

        var stolen = server.Settings.TicketKey!.Issue("player", Minute) with { SessionKey = new byte[32] };
        var connection = client.CreateConnection(server.LocalEndPoint!, stolen);
        Assert.True(await Helpers.UpdateUntil(() => connection.CloseReason != CloseReason.None, server, client));

        Assert.Equal(CloseReason.NoAnswer, connection.CloseReason);
        Assert.Empty(server.Connections);
    }

    [Fact]
    public async Task TicketWorksOnce()
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var first = Client(network);
        using var second = Client(network);
        var grant = server.Settings.TicketKey!.Issue("player", Minute);

        var joined = first.CreateConnection(server.LocalEndPoint!, grant);
        Assert.True(await Helpers.UpdateUntil(() => joined.State == ConnectionState.Connected, server, first));

        // while the first is connected
        var copy = second.CreateConnection(server.LocalEndPoint!, grant);
        Assert.True(await Helpers.UpdateUntil(() => copy.CloseReason != CloseReason.None, server, first, second));
        Assert.Equal(CloseReason.TicketUsed, copy.CloseReason);
        Assert.Equal(ConnectionState.Connected, joined.State);

        // and after it left
        first.RemoveConnection(joined.ConnectionId);
        Assert.True(await Helpers.UpdateUntil(() => server.Connections.Count == 0, server, first));
        copy = second.CreateConnection(server.LocalEndPoint!, grant);
        Assert.True(await Helpers.UpdateUntil(() => copy.CloseReason != CloseReason.None, server, second));
        Assert.Equal(CloseReason.TicketUsed, copy.CloseReason);
    }

    [Fact]
    public async Task ExpiredTicketIsRefused()
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var client = Client(network);

        var connection = client.CreateConnection(server.LocalEndPoint!, server.Settings.TicketKey!.Issue("player", TimeSpan.FromSeconds(-1)));
        Assert.True(await Helpers.UpdateUntil(() => connection.CloseReason != CloseReason.None, server, client));

        Assert.Equal(CloseReason.TicketExpired, connection.CloseReason);
        Assert.Empty(server.Connections);
    }

    [Fact]
    public async Task FullServerRefusesButLeavesTheTicketUsable()
    {
        var network = new InProcessNetwork();
        using var server = Server(network, s => s.MaximumConnections = 1);
        using var first = Client(network);
        using var second = Client(network);

        var joined = Helpers.Join(first, server);
        Assert.True(await Helpers.UpdateUntil(() => joined.State == ConnectionState.Connected, server, first));

        var grant = server.Settings.TicketKey!.Issue("late", Minute);
        var late = second.CreateConnection(server.LocalEndPoint!, grant);
        Assert.True(await Helpers.UpdateUntil(() => late.CloseReason != CloseReason.None, server, first, second));
        Assert.Equal(CloseReason.ServerFull, late.CloseReason);

        first.RemoveConnection(joined.ConnectionId);
        Assert.True(await Helpers.UpdateUntil(() => server.Connections.Count == 0, server, first));
        late = second.CreateConnection(server.LocalEndPoint!, grant);
        Assert.True(await Helpers.UpdateUntil(() => late.State == ConnectionState.Connected, server, second));
    }

    [Fact]
    public async Task ChangedAndRepeatedPacketsAreDropped()
    {
        // a relay between the two that hands every packet over three times: changed, as it is, and repeated
        using var server = new ConnectionManager(new TransportSettings { ReceiveBufferSize = 212992, TicketKey = TicketKey.Generate() }, 0);
        using var client = new ConnectionManager(new TransportSettings { ReceiveBufferSize = 212992 });
        WithTypes(server);
        WithTypes(client);
        using var toServer = new UdpClient(0);
        using var toClient = new UdpClient(0);
        IPEndPoint? clientEndPoint = null;
        var serverEndPoint = new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port);

        void Relay()
        {
            var sender = new IPEndPoint(IPAddress.Any, 0);
            while (toClient.Available > 0)
            {
                var packet = toClient.Receive(ref sender);
                clientEndPoint = sender;
                Pass(packet, toServer, serverEndPoint);
            }
            while (toServer.Available > 0)
            {
                Pass(toServer.Receive(ref sender), toClient, clientEndPoint!);
            }
        }

        static void Pass(byte[] packet, UdpClient from, IPEndPoint to)
        {
            var changed = (byte[])packet.Clone();
            changed[Random.Shared.Next(packet.Length)] ^= (byte)(1 << Random.Shared.Next(8));
            from.Send(changed, to);
            from.Send(packet, to);
            from.Send(packet, to);
        }

        var connection = client.CreateConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)toClient.Client.LocalEndPoint!).Port),
            server.Settings.TicketKey!.Issue("player", Minute));
        Assert.True(await Helpers.UpdateUntil(() => { Relay(); return connection.State == ConnectionState.Connected; }, server, client));

        var accepted = Assert.Single(server.Connections);
        // a few at a time: three times everything at once does not fit into the socket buffers of Linux, and what is unreliable is lost then
        for (int sent = 20; sent <= 200; sent += 20)
        {
            for (int i = 0; i < 20; i++)
            {
                connection.EnqueueMessage(MessageType.Unreliable, 1000, new DummyMessage(300));
                accepted.EnqueueMessage(MessageType.Unreliable, 1000, new DummyMessage(300));
            }
            Assert.True(await Helpers.UpdateUntil(() => { Relay(); return accepted.IncomingMessages.Count >= sent && connection.IncomingMessages.Count >= sent; },
                server, client));
        }
        for (int i = 0; i < 5; i++)
        {
            Relay();
            await Helpers.UpdateManagers(server, client);
        }

        Assert.Equal(200, accepted.IncomingMessages.Count);
        Assert.Equal(200, connection.IncomingMessages.Count);
        Assert.True(server.Statistics.RejectedPackets > 50, $"{server.Statistics.RejectedPackets} rejected");
        Assert.True(client.Statistics.RejectedPackets > 50, $"{client.Statistics.RejectedPackets} rejected");
        Assert.Equal(ConnectionState.Connected, connection.State);
    }

    [Fact]
    public void PacketsOpenOnlyInTheirDirectionAndOnce()
    {
        var key = new byte[32];
        var salt = new byte[16];
        using var client = new PacketCipher(key, salt, isInitiator: true);
        using var server = new PacketCipher(key, salt, isInitiator: false);
        using var other = new PacketCipher(key, new byte[] { 1 }, isInitiator: false);

        var packet = client.Seal(PacketType.Data, 7, "hello"u8);

        Assert.Equal(-1, packet.AsSpan().IndexOf("hello"u8));
        Assert.False(client.TryOpen(packet, out _, out _));
        Assert.False(other.TryOpen(packet, out _, out _));
        Assert.True(server.TryOpen(packet, out var content, out var isNewest));
        Assert.True(isNewest);
        Assert.Equal("hello"u8.ToArray(), content);
        Assert.False(server.TryOpen(packet, out _, out _));
    }

    [Fact]
    public void ReplayWindowMatchesARememberedSet()
    {
        var window = new ReplayWindow();
        var seen = new HashSet<ulong>();
        var random = new Random(1);
        ulong highest = 1_000_000;
        window.Add(highest);
        seen.Add(highest);

        for (int i = 0; i < 200_000; i++)
        {
            // mostly around the newest, sometimes far ahead or too old
            var number = random.Next(1000) == 0 ? highest + (ulong)random.Next(10_000) : highest + 20 - (ulong)random.Next(ReplayWindow.Size + 100);
            bool isNew = number > highest || (highest - number < ReplayWindow.Size && !seen.Contains(number));
            Assert.Equal(isNew, window.IsNew(number));
            if (isNew)
            {
                Assert.Equal(number > highest, window.Add(number));
                seen.Add(number);
                highest = Math.Max(highest, number);
            }
        }
    }

    [Fact]
    public async Task HighestPacketNumberDoesNotStopTheReceiver()
    {
        var window = new ReplayWindow();
        window.Add(ulong.MaxValue - 1);

        // on a thread of its own: this once never came back
        Assert.True(await Task.Run(() => window.Add(ulong.MaxValue)).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(window.IsNew(ulong.MaxValue));
        Assert.False(window.IsNew(ulong.MaxValue - 1));
        Assert.True(window.IsNew(ulong.MaxValue - 2));
    }

    [Fact]
    public async Task PeerThatIsAttachedAgainTakesNoOldPacketsAndRepeatsNoNumber()
    {
        var network = new InProcessNetwork();
        using var manager = Client(network);
        using var peer = network.Open(100_000);
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var target = new ConnectionTarget { ConnectionId = 5, EndPoint = peer.LocalEndPoint!, SessionKey = key, IsInitiator = true };
        using var cipher = new PacketCipher(key, ReadOnlySpan<byte>.Empty, isInitiator: false);
        var recorded = cipher.Seal(PacketType.Goodbye, 5, ReadOnlySpan<byte>.Empty);
        var numbers = new List<ulong>();

        for (int attached = 0; attached < 3; attached++)
        {
            var connection = await manager.AttachConnectionAsync(target);
            // the first genuine packet is enough, without waiting for an answer to a ping
            peer.Send(cipher.Seal(PacketType.Data, 5, ReadOnlySpan<byte>.Empty), manager.LocalEndPoint!);
            connection.EnqueueMessage(MessageType.Unreliable, 1000, new DummyMessage(10));
            await manager.Update();
            Assert.Equal(ConnectionState.Connected, connection.State);

            peer.Send(recorded, manager.LocalEndPoint!);
            await manager.Update();
            Assert.Equal(attached == 0 ? CloseReason.ClosedByPeer : CloseReason.None, connection.CloseReason);
            manager.RemoveConnection(5);
            await manager.Update();

            while (peer.HasPacket)
            {
                numbers.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(peer.Receive(out _).AsSpan(9)));
            }
        }
        Assert.True(numbers.Count >= 3);
        Assert.Equal(numbers.Count, numbers.Distinct().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedHelloIsAnsweredWhereItCameFrom(bool ticket)
    {
        var network = new InProcessNetwork();
        using var server = Server(network, s => s.AllowUnauthenticated = true);
        using var before = network.Open(10_000);
        using var after = network.Open(10_000);
        using var keyPair = OpenHandshake.CreateKeyPair();
        var salt = new byte[Handshake.SaltSize];
        var hello = ticket ? Handshake.CreateHello(server.Settings.TicketKey!.Issue("player", Minute), salt) : OpenHandshake.CreateHello(keyPair, salt);

        before.Send(hello, server.LocalEndPoint!);
        await server.Update();
        Assert.True(before.HasPacket);
        after.Send(hello, server.LocalEndPoint!);
        await server.Update();

        Assert.True(after.HasPacket);
        Assert.Equal((byte)(ticket ? PacketType.Welcome : PacketType.OpenAnswer), after.Receive(out _)![0]);
        // a copy of a hello proves nothing about where the client is
        Assert.Equal(before.LocalEndPoint, Assert.Single(server.Connections).RemoteEndpoint);
    }

    [Fact]
    public void UnusableGrantIsRefusedAtOnce()
    {
        using var client = Client(new InProcessNetwork());
        var server = new IPEndPoint(IPAddress.Loopback, 1);
        var grant = TicketKey.Generate().Issue("player", Minute);

        Assert.Throws<ArgumentNullException>(() => client.CreateConnection(server, null!));
        Assert.Throws<ArgumentException>(() => client.CreateConnection(server, grant with { SessionKey = new byte[31] }));
        Assert.Throws<ArgumentException>(() => client.CreateConnection(server, grant with { Ticket = Array.Empty<byte>() }));
        Assert.Throws<ArgumentException>(() => client.CreateConnection(server, grant with { Ticket = new byte[5000] }));
        client.CreateConnection(server, grant);
        Assert.Throws<InvalidOperationException>(() => client.CreateConnection(server, grant));
        Assert.Single(client.Connections);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovalIsTheLastThingHandlersHearOfAConnection(bool dispose)
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var client = Client(network);
        var connection = Helpers.Join(client, server);
        Assert.True(await Helpers.UpdateUntil(() => connection.State == ConnectionState.Connected, server, client));
        var accepted = Assert.Single(server.Connections);
        var removed = new List<Connection>();
        server.ConnectionRemoved += removed.Add;

        if (dispose)
        {
            server.Dispose();
        }
        else
        {
            server.RemoveConnection(accepted.ConnectionId);
        }
        // as from a packet that was being read meanwhile
        server.EnqueueForDispatch(accepted, new NetworkMessage(1, 1000, MessageType.Reliable, new DummyMessage(1)));
        server.Dispatch();

        Assert.Equal(accepted, Assert.Single(removed));
        Assert.Empty(accepted.IncomingMessages);
        Assert.Empty(server.Connections);
        Assert.Equal(0, server.Statistics.ConnectionCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PeerLearnsAtOnceThatAConnectionWasClosed(bool dispose)
    {
        var network = new InProcessNetwork();
        using var server = Server(network);
        using var client = Client(network);
        var connection = Helpers.Join(client, server);
        Assert.True(await Helpers.UpdateUntil(() => connection.State == ConnectionState.Connected, server, client));
        var accepted = Assert.Single(server.Connections);
        var removed = new List<Connection>();
        server.ConnectionRemoved += removed.Add;

        if (dispose)
        {
            client.Dispose();
        }
        else
        {
            client.RemoveConnection(connection.ConnectionId);
            await client.Update();
        }
        await server.Update();

        Assert.Equal(accepted, Assert.Single(removed));
        Assert.Empty(server.Connections);
        Assert.Equal(CloseReason.ClosedByPeer, accepted.CloseReason);
        Assert.Equal(CloseReason.ClosedHere, connection.CloseReason);
    }

    [Fact]
    public async Task ConnectionFollowsAClientWhoseAddressChanges()
    {
        using var server = new ConnectionManager(new TransportSettings { ReceiveBufferSize = 212992, TicketKey = TicketKey.Generate() }, 0);
        var clientSettings = new TransportSettings { ReceiveBufferSize = 212992, PingInterval = TimeSpan.FromMilliseconds(50) };
        using var client = new ConnectionManager(clientSettings);
        using var entrance = new UdpClient(0);
        using var before = new UdpClient(0);
        using var after = new UdpClient(0);
        var way = before;
        IPEndPoint? clientEndPoint = null;
        var serverEndPoint = new IPEndPoint(IPAddress.Loopback, server.LocalEndPoint!.Port);

        void Relay()
        {
            var sender = new IPEndPoint(IPAddress.Any, 0);
            while (entrance.Available > 0)
            {
                var packet = entrance.Receive(ref sender);
                clientEndPoint = sender;
                way.Send(packet, serverEndPoint);
            }
            while (way.Available > 0)
            {
                entrance.Send(way.Receive(ref sender), clientEndPoint!);
            }
        }

        var connection = client.CreateConnection(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)entrance.Client.LocalEndPoint!).Port),
            server.Settings.TicketKey!.Issue("player", Minute));
        Assert.True(await Helpers.UpdateUntil(() => { Relay(); return connection.State == ConnectionState.Connected; }, server, client));
        var accepted = Assert.Single(server.Connections);

        way = after;
        var port = ((IPEndPoint)after.Client.LocalEndPoint!).Port;
        Assert.True(await Helpers.UpdateUntil(() => { Relay(); return accepted.RemoteEndpoint.Port == port; }, server, client));

        var seen = connection.LastReceivedPong;
        Assert.True(await Helpers.UpdateUntil(() => { Relay(); return connection.LastReceivedPong > seen; }, server, client));
    }
}

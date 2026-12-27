using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ChaseNet2.Extensions;
using ChaseNet2.Serialization;
using Serilog;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// Owns the socket and all connections.
    /// <para>
    /// Two ways to run it, sharing one core:
    /// <list type="bullet">
    /// <item><b>Manual</b>: call <see cref="Update"/> regularly. Each call pumps the network (receive, acks, resends,
    /// pings, send) and then dispatches received messages and handler callbacks, all on the calling thread.</item>
    /// <item><b>Threaded</b>: call <see cref="Start"/> once. A dedicated network thread pumps the network on its own, so
    /// pings are answered and connections stay alive even when the application thread stalls. The application thread
    /// calls <see cref="Dispatch"/> (or <see cref="Update"/>, which then only dispatches) to run queued message handlers,
    /// <see cref="ConnectionHandler"/> callbacks and the <see cref="ConnectionAttached"/>/<see cref="ConnectionRemoved"/> events.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Callable from any thread: <see cref="CreateConnection"/>, <see cref="AttachConnectionAsync"/>, <see cref="RemoveConnection"/>,
    /// <see cref="AttachHandler"/>, <see cref="DetachHandler"/>, <see cref="Connections"/>, <see cref="Statistics"/>,
    /// <see cref="Serializer"/> and <see cref="Connection.EnqueueMessage"/>. Only one thread may dispatch at a time.
    /// </para>
    /// </summary>
    public class ConnectionManager : IDisposable
    {
        private const int MaxPacketsPerReceiveBatch = 64;
        private const int MaxPacketsPerPump = 1024;

        // a lost goodbye leaves the peer waiting for its pong timeout, and nobody is left to repeat it
        private const int GoodbyeCopies = 3;

        private readonly IPacketSocket _socket;

        private readonly object _connectionsLock = new object();
        private volatile ImmutableList<Connection> _connections = ImmutableList<Connection>.Empty;
        private readonly object _handlersLock = new object();
        private volatile ImmutableList<ConnectionHandler> _handlers = ImmutableList<ConnectionHandler>.Empty;

        /// <summary>
        /// Snapshot of the current connections. Safe to enumerate from any thread; it does not change underneath you.
        /// </summary>
        public ImmutableList<Connection> Connections => _connections;

        /// <summary>
        /// Snapshot of the attached handlers.
        /// </summary>
        public ImmutableList<ConnectionHandler> Handlers => _handlers;

        public NetworkStatistics Statistics { get; private set; }
        public SerializationManager Serializer { get; private set; }

        public TransportSettings Settings { get; set; }

        /// <summary>
        /// Raised on the dispatching thread when a connection is attached: an accepted incoming connection or
        /// <see cref="AttachConnectionAsync"/>. Not raised for <see cref="CreateConnection"/>.
        /// </summary>
        public event Action<Connection>? ConnectionAttached;

        /// <summary>
        /// Raised on the dispatching thread after a connection left <see cref="Connections"/>;
        /// <see cref="Connection.CloseReason"/> says why.
        /// </summary>
        public event Action<Connection>? ConnectionRemoved;

        // --- network thread state ---
        private readonly ConcurrentQueue<Connection> _closingConnections = new ConcurrentQueue<Connection>();
        /// <summary>For how long a hello without a ticket works only once.</summary>
        private static readonly TimeSpan OpenHelloMemory = TimeSpan.FromMinutes(1);
        // connection IDs of the tickets that let somebody in, until the ticket expires; also those of recent hellos without one
        private readonly Dictionary<ulong, DateTimeOffset> _usedTickets = new Dictionary<ulong, DateTimeOffset>();
        // by session key and side; a key may come back as long as this manager lives
        private readonly ConcurrentDictionary<(ulong, bool), PacketNumbers> _peerNumbers = new ConcurrentDictionary<(ulong, bool), PacketNumbers>();
        private readonly Stopwatch _statisticsStopwatch = Stopwatch.StartNew();
        private long _lastSentBytes;
        private long _lastReceivedBytes;

        // --- threaded mode ---
        private readonly object _lifecycleLock = new object();
        private Thread? _networkThread;
        private volatile bool _stopRequested;
        private volatile bool _disposed;
        private CancellationTokenSource? _legacyDispatchLoop;

        // --- dispatch queue ---
        private readonly object _dispatchLock = new object();
        private List<DispatchItem> _dispatchQueue = new List<DispatchItem>();
        private readonly Dictionary<(Connection, ulong), DispatchItem> _pendingSequenced = new Dictionary<(Connection, ulong), DispatchItem>();
        private readonly object _dispatchGate = new object();
        private bool _queueFullWarned;

        /// <summary>Sends and receives over UDP.</summary>
        /// <param name="port">The port to listen on; 0 lets the system choose one, and null opens one on the first send.</param>
        public ConnectionManager(int? port = null) : this(new TransportSettings(), port)
        {
        }

        /// <inheritdoc cref="ConnectionManager(int?)"/>
        public ConnectionManager(TransportSettings settings, int? port = null)
            : this(settings, new UdpPacketSocket(port, settings.ReceiveBufferSize))
        {
        }

        /// <summary>Reaches only the managers of the same <see cref="InProcessNetwork"/> and opens no socket.</summary>
        public ConnectionManager(TransportSettings settings, InProcessNetwork network)
            : this(settings, network.Open(settings.ReceiveBufferSize))
        {
        }

        private ConnectionManager(TransportSettings settings, IPacketSocket socket)
        {
            Settings = settings;
            _socket = socket;

            Statistics = new NetworkStatistics();
            Serializer = new SerializationManager();
            Serializer.RegisterChaseNetTypes();
        }

        /// <summary>
        /// The endpoint the manager listens on. Null over UDP while no port is open.
        /// </summary>
        public IPEndPoint? LocalEndPoint => _socket.LocalEndPoint;

        /// <summary>
        /// True while the dedicated network thread runs (see <see cref="Start"/>).
        /// </summary>
        public bool IsRunning
        {
            get
            {
                lock (_lifecycleLock)
                {
                    return _networkThread != null;
                }
            }
        }

        /// <summary>
        /// Add a connection to a peer that was given the same session key (for example by a tracker). Callable from any thread.
        /// Handlers' <see cref="ConnectionHandler.OnManagerConnect"/> and <see cref="ConnectionAttached"/> run on the
        /// next dispatch; the returned task completes immediately.
        /// </summary>
        public Task<Connection> AttachConnectionAsync(ConnectionTarget target)
        {
            ThrowIfDisposed();
            var c = Connection.ToPeer(this, target);
            AddConnection(c, announce: true);
            return Task.FromResult(c);
        }

        /// <summary>
        /// The packet numbers used with a peer's key so far. The first one comes from the clock, for a key that was used
        /// before this manager was there.
        /// </summary>
        internal PacketNumbers NumbersForPeer(ConnectionTarget target) =>
            _peerNumbers.GetOrAdd((SessionKey.ConnectionId(target.SessionKey), target.IsInitiator),
                _ => new PacketNumbers((ulong)(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMicrosecond)));

        /// <summary>
        /// Close a connection. Callable from any thread. It disappears from <see cref="Connections"/> immediately,
        /// its undelivered reliable messages fail, the peer is told, and handlers are notified on the next dispatch.
        /// </summary>
        public void RemoveConnection(ulong connectionId)
        {
            if (_connections.Find(c => c.ConnectionId == connectionId) is { } connection)
            {
                Close(connection, CloseReason.ClosedHere);
            }
        }

        /// <summary>
        /// Any thread: the one way a connection ends.
        /// </summary>
        internal void Close(Connection connection, CloseReason reason)
        {
            lock (_connectionsLock)
            {
                if (!_connections.Contains(connection))
                {
                    return;
                }
                _connections = _connections.Remove(connection);
                Statistics.ConnectionCount = _connections.Count;
            }

            connection.MarkClosed(reason);
            // the rest of its state belongs to the network thread
            _closingConnections.Enqueue(connection);
            EnqueueDispatchEvent(DispatchKind.ConnectionRemoved, connection);
        }

        /// <summary>
        /// Join the server at <paramref name="endPoint"/> with a ticket issued for it. Callable from any thread; the
        /// network thread does the rest. When it fails the connection closes with a <see cref="Connection.CloseReason"/>.
        /// </summary>
        public Connection CreateConnection(IPEndPoint endPoint, ConnectionGrant grant)
        {
            ThrowIfDisposed();
            var c = Connection.ToServer(this, endPoint, grant);
            AddConnection(c);

            Log.Logger.Information("Created connection to {0} with id {1}", endPoint, c.ConnectionId);

            return c;
        }

        /// <summary>
        /// Join a server that lets in clients without a ticket (<see cref="TransportSettings.AllowUnauthenticated"/>). The
        /// connection is encrypted, but nobody proves who they are. A server that does not allow it does not answer.
        /// Callable from any thread.
        /// </summary>
        public Connection CreateConnection(IPEndPoint endPoint)
        {
            ThrowIfDisposed();
            var c = Connection.ToOpenServer(this, endPoint);
            AddConnection(c);

            Log.Logger.Information("Created connection to {0} with id {1}, without a ticket", endPoint, c.ConnectionId);

            return c;
        }

        /// <param name="announce">Handlers learn about it, before any of its messages and before its removal.</param>
        private void AddConnection(Connection c, bool announce = false)
        {
            lock (_connectionsLock)
            {
                if (_connections.Exists(x => x.ConnectionId == c.ConnectionId))
                {
                    // packets find their connection by the ID, so the second one would never get any
                    throw new InvalidOperationException($"There is a connection with the ID {c.ConnectionId} already; a grant is for one connection");
                }
                if (announce)
                {
                    EnqueueDispatchEvent(DispatchKind.ConnectionAttached, c);
                }
                _connections = _connections.Add(c);
                Statistics.ConnectionCount = _connections.Count;
            }
        }

        public void AttachHandler(ConnectionHandler connectionHandler)
        {
            lock (_handlersLock)
            {
                _handlers = _handlers.Add(connectionHandler);
            }
            connectionHandler.OnAttached(this).Wait();
        }

        public void DetachHandler(ConnectionHandler connectionHandler)
        {
            lock (_handlersLock)
            {
                _handlers = _handlers.Remove(connectionHandler);
            }
        }

        #region Threaded mode

        /// <summary>
        /// Start the dedicated network thread. From now on the network is pumped in the background and the
        /// application calls <see cref="Dispatch"/> (or <see cref="Update"/>) to receive messages and callbacks.
        /// </summary>
        public void Start()
        {
            lock (_lifecycleLock)
            {
                ThrowIfDisposed();
                if (_networkThread != null)
                {
                    throw new InvalidOperationException("The network thread is already running");
                }

                _stopRequested = false;
                _networkThread = new Thread(NetworkThreadLoop)
                {
                    IsBackground = true,
                    Name = "ChaseNet2 network",
                };
                _networkThread.Start();
            }
        }

        /// <summary>
        /// Stop the network thread and wait for it to exit. The manager can then be pumped manually again.
        /// </summary>
        public void Stop()
        {
            Thread? thread;
            lock (_lifecycleLock)
            {
                thread = _networkThread;
                if (thread == null)
                {
                    return;
                }
                _stopRequested = true;
            }

            if (thread != Thread.CurrentThread)
            {
                thread.Join();
            }

            lock (_lifecycleLock)
            {
                if (_networkThread == thread)
                {
                    _networkThread = null;
                }
            }
        }

        /// <summary>
        /// Runs the network on a dedicated thread and handler dispatch on a thread-pool loop at
        /// <see cref="TransportSettings.TargetUpdateRate"/>.
        /// </summary>
        [Obsolete("Use Start() and call Dispatch() (or Update()) from the thread that should run message handlers.")]
        public void StartBackgroundThread()
        {
            Start();

            var cts = new CancellationTokenSource();
            _legacyDispatchLoop = cts;
            Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested && !_disposed)
                {
                    Dispatch();
                    await Task.Delay(TimeSpan.FromSeconds(1f / Math.Max(1f, Settings.TargetUpdateRate)), cts.Token);
                }
            }, cts.Token).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Log.Logger.Error("Background dispatch loop crashed: {0}", t.Exception);
                }
            });
        }

        private void NetworkThreadLoop()
        {
            var clock = Stopwatch.StartNew();
            var nextTick = TimeSpan.Zero;

            try
            {
                while (!_stopRequested)
                {
                    if (clock.Elapsed >= nextTick)
                    {
                        try
                        {
                            Pump();
                        }
                        catch (ObjectDisposedException)
                        {
                            break;
                        }
                        catch (Exception e)
                        {
                            Log.Logger.Error(e, "Network update failed");
                        }

                        var interval = TimeSpan.FromSeconds(1.0 / Math.Max(1f, Settings.TargetUpdateRate));
                        nextTick += interval;
                        if (nextTick < clock.Elapsed)
                        {
                            // fell behind (slow tick or a debugger pause); do not try to catch up with a burst
                            nextTick = clock.Elapsed + interval;
                        }
                    }

                    // Wait for the next tick, but read packets as soon as they arrive so pings are answered and the
                    // socket buffer is drained promptly. The cap keeps Stop() responsive.
                    var remaining = nextTick - clock.Elapsed;
                    if (remaining > TimeSpan.Zero)
                    {
                        var micro = (int)Math.Min(remaining.TotalMicroseconds, 50_000);
                        if (micro > 0 && _socket.WaitForPacket(micro))
                        {
                            // bounded, so a steady inflow cannot starve the tick that sends acks; the loop comes
                            // straight back here (it returns at once) while the tick is not due
                            ReceiveAvailable(readAtLeastOne: true, MaxPacketsPerReceiveBatch);
                        }
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // socket closed under us during shutdown
            }
            catch (Exception e)
            {
                Log.Logger.Fatal(e, "Network thread crashed");
            }
            finally
            {
                lock (_lifecycleLock)
                {
                    if (_networkThread == Thread.CurrentThread)
                    {
                        _networkThread = null;
                    }
                }
            }
        }

        #endregion

        #region Pump and dispatch

        /// <summary>
        /// Manual mode: pump the network and dispatch on the calling thread.
        /// Threaded mode (after <see cref="Start"/>): only dispatch; the network thread does the pumping.
        /// </summary>
        /// <returns>The time the network pump took (zero in threaded mode).</returns>
        public Task<TimeSpan> Update()
        {
            ThrowIfDisposed();
            var elapsed = TimeSpan.Zero;
            if (!IsRunning)
            {
                elapsed = Pump();
            }
            Dispatch();
            return Task.FromResult(elapsed);
        }

        /// <summary>
        /// Run everything queued for the application thread: <see cref="ConnectionHandler.OnManagerConnect"/>,
        /// <see cref="ConnectionAttached"/>, queued message handlers (messages without a handler go to
        /// <see cref="Connection.IncomingMessages"/>), <see cref="ConnectionHandler.OnManagerDisconnect"/>,
        /// <see cref="ConnectionRemoved"/>, then <see cref="ConnectionHandler.ConnectionUpdate"/> and
        /// <see cref="ConnectionHandler.Update"/>. Items run in arrival order.
        /// </summary>
        /// <returns>Number of queued events and messages dispatched.</returns>
        public int Dispatch()
        {
            if (!Monitor.TryEnter(_dispatchGate))
            {
                throw new InvalidOperationException("Dispatch is already running on another thread; only one thread may dispatch.");
            }

            try
            {
                List<DispatchItem> items;
                lock (_dispatchLock)
                {
                    items = _dispatchQueue;
                    if (items.Count > 0)
                    {
                        _dispatchQueue = new List<DispatchItem>();
                        _pendingSequenced.Clear();
                        _queueFullWarned = false;
                    }
                }

                if (items.Count > 0)
                {
                    var handlers = _handlers;
                    foreach (var item in items)
                    {
                        DispatchOne(item, handlers);
                    }
                }

                var connections = _connections;
                foreach (var handler in _handlers)
                {
                    foreach (var connection in connections)
                    {
                        if (handler.ShouldHandle(connection.ConnectionId))
                        {
                            handler.ConnectionUpdate(connection);
                        }
                    }
                }

                foreach (var handler in _handlers)
                {
                    handler.Update();
                }

                return items.Count;
            }
            finally
            {
                Monitor.Exit(_dispatchGate);
            }
        }

        private void DispatchOne(DispatchItem item, ImmutableList<ConnectionHandler> handlers)
        {
            var connection = item.Connection;
            switch (item.Kind)
            {
                case DispatchKind.Message:
                    connection.DeliverQueuedMessage(item.Message!);
                    break;

                case DispatchKind.ConnectionAttached:
                    foreach (var handler in handlers)
                    {
                        try
                        {
                            var task = handler.OnManagerConnect(connection);
                            if (!task.IsCompleted)
                            {
                                task.ContinueWith(t => Log.Logger.Error(t.Exception, "OnManagerConnect failed"), TaskContinuationOptions.OnlyOnFaulted);
                            }
                            else if (task.IsFaulted)
                            {
                                Log.Logger.Error(task.Exception, "OnManagerConnect failed");
                            }
                        }
                        catch (Exception e)
                        {
                            Log.Logger.Error(e, "OnManagerConnect failed");
                        }
                    }
                    InvokeEvent(ConnectionAttached, connection);
                    break;

                case DispatchKind.ConnectionRemoved:
                    foreach (var handler in handlers)
                    {
                        try
                        {
                            handler.OnManagerDisconnect(connection);
                        }
                        catch (Exception e)
                        {
                            Log.Logger.Error(e, "OnManagerDisconnect failed");
                        }
                    }
                    InvokeEvent(ConnectionRemoved, connection);
                    break;
            }
        }

        private static void InvokeEvent(Action<Connection>? handler, Connection connection)
        {
            if (handler == null)
            {
                return;
            }
            try
            {
                handler(connection);
            }
            catch (Exception e)
            {
                Log.Logger.Error(e, "Connection event handler failed");
            }
        }

        /// <summary>
        /// Network thread: queue a received message for the dispatching thread.
        /// </summary>
        internal void EnqueueForDispatch(Connection connection, NetworkMessage message)
        {
            lock (_dispatchLock)
            {
                if (connection.IsRemovalQueued)
                {
                    // another thread closed it while the network thread was reading this packet
                    return;
                }

                bool sequenced = message.Type.HasFlag(MessageType.Sequenced);
                if (sequenced && _pendingSequenced.TryGetValue((connection, message.ChannelID), out var pending))
                {
                    // only the newest state matters; replace the queued one in place
                    pending.Message = message;
                    return;
                }

                if (!message.Type.HasFlag(MessageType.Reliable) && _dispatchQueue.Count >= Settings.MaxPendingDispatchItems)
                {
                    Statistics.AddDroppedReceivedMessage();
                    if (!_queueFullWarned)
                    {
                        _queueFullWarned = true;
                        Log.Logger.Warning("Dispatch queue is full ({Count} items); dropping unreliable messages until Dispatch() runs", _dispatchQueue.Count);
                    }
                    return;
                }

                var item = new DispatchItem(DispatchKind.Message, connection, message);
                _dispatchQueue.Add(item);
                if (sequenced)
                {
                    _pendingSequenced[(connection, message.ChannelID)] = item;
                }
            }
        }

        private void EnqueueDispatchEvent(DispatchKind kind, Connection connection)
        {
            lock (_dispatchLock)
            {
                connection.IsRemovalQueued |= kind == DispatchKind.ConnectionRemoved;
                _dispatchQueue.Add(new DispatchItem(kind, connection, null));
            }
        }

        /// <summary>
        /// One network step on the calling thread: read all available packets, then update every connection
        /// (resends, pings, timeouts, sending).
        /// </summary>
        private TimeSpan Pump()
        {
            var stopwatch = Stopwatch.StartNew();

            ShutDownClosedConnections();

            // bounded so connection updates (acks, resends, sends) always run, even under a flood
            ReceiveAvailable(readAtLeastOne: false, MaxPacketsPerPump);

            var connections = _connections;
            foreach (var connection in connections)
            {
                try
                {
                    connection.Update();
                }
                catch (Exception e) when (e is not ObjectDisposedException)
                {
                    Log.Logger.Error(e, "Failed to update connection {ConnectionId}", connection.ConnectionId);
                }
            }

            stopwatch.Stop();

            var average = Statistics.AverageUpdateTime;
            Statistics.AverageUpdateTime = (average + stopwatch.Elapsed) / 2;
            if (connections.Count > 0)
            {
                Statistics.AveragePing = connections.Average(x => x.AveragePing);
            }

            var statisticsElapsed = _statisticsStopwatch.Elapsed.TotalSeconds;
            if (statisticsElapsed >= 1)
            {
                _statisticsStopwatch.Restart();
                var sent = Statistics.BytesSent;
                var received = Statistics.BytesReceived;
                Statistics.BitsSentPerSecond = (float)((sent - _lastSentBytes) * 8 / statisticsElapsed);
                Statistics.BitsReceivedPerSecond = (float)((received - _lastReceivedBytes) * 8 / statisticsElapsed);
                _lastSentBytes = sent;
                _lastReceivedBytes = received;

                var time = DateTimeOffset.UtcNow;
                _usedTickets.RemoveAll((_, expiresAt) => expiresAt < time);
            }

            return stopwatch.Elapsed;
        }

        private void ShutDownClosedConnections()
        {
            while (_closingConnections.TryDequeue(out var closing))
            {
                closing.ShutDown(GoodbyeCopies);
            }
        }

        private void ReceiveAvailable(bool readAtLeastOne, int maxPackets)
        {
            // readAtLeastOne: the socket reported it is readable, which can also mean an empty datagram or a pending
            // error with nothing available; one Receive consumes it so the next wait does not return immediately again.
            for (int received = 0; received < maxPackets && (readAtLeastOne || _socket.HasPacket); received++)
            {
                readAtLeastOne = false;

                if (_socket.Receive(out var sender) is { } packet)
                {
                    ProcessIncomingPacket(packet, sender);
                }
            }
        }

        private void ProcessIncomingPacket(byte[] packet, IPEndPoint sender)
        {
            if (packet.Length < PacketCipher.HeaderSize)
            {
                return;
            }

            Statistics.AddReceivedPacket(packet.Length);

            try
            {
                if (packet[0] == (byte)PacketType.Hello)
                {
                    HandleHello(packet, sender);
                    return;
                }
                if (packet[0] == (byte)PacketType.OpenHello)
                {
                    HandleOpenHello(packet, sender);
                    return;
                }

                var connectionId = BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(1));
                var connection = _connections.Find(x => x.ConnectionId == connectionId);
                if (connection != null && !connection.HandlePacket(packet, sender))
                {
                    Statistics.AddRejectedPacket();
                    Log.Logger.Debug("Rejected a packet from {EndPoint} for connection {ConnectionId}", sender, connectionId);
                }
            }
            catch (Exception e)
            {
                Log.Logger.Error(e, "Error processing packet from {EndPoint}", sender);
            }
        }

        private void HandleHello(byte[] packet, IPEndPoint sender)
        {
            // Nothing is answered to somebody without a valid ticket: they learn nothing, and cannot aim an answer at others.
            if (Settings.TicketKey is not { } key || !Handshake.TryReadHello(packet, key, out var ticket, out var salt))
            {
                Statistics.AddRejectedPacket();
                Log.Logger.Debug("Rejected a hello without a valid ticket from {EndPoint}", sender);
                return;
            }

            var id = SessionKey.ConnectionId(ticket.SessionKey);
            var existing = _connections.Find(x => x.ConnectionId == id);
            if (existing != null && existing.IsRepeatedHello(salt))
            {
                // our answer was lost and the peer retried
                existing.SendWelcome(sender);
                return;
            }

            var refusal =
                ticket.ExpiresAt < DateTimeOffset.UtcNow ? CloseReason.TicketExpired :
                existing != null || _usedTickets.ContainsKey(id) ? CloseReason.TicketUsed :
                _connections.Count >= Settings.MaximumConnections ? CloseReason.ServerFull :
                CloseReason.None;
            if (refusal != CloseReason.None)
            {
                Log.Logger.Warning("Refused a connection from {EndPoint}: {Reason}", sender, refusal);
                SendPacket(Handshake.CreateRefusal(ticket.SessionKey, salt, refusal), sender);
                return;
            }

            _usedTickets.Add(id, ticket.ExpiresAt);
            Welcome(Connection.FromClient(this, sender, ticket, salt));
        }

        private void HandleOpenHello(byte[] packet, IPEndPoint sender)
        {
            if (!Settings.AllowUnauthenticated || !OpenHandshake.IsHello(packet))
            {
                Statistics.AddRejectedPacket();
                Log.Logger.Debug("Rejected a hello without a ticket from {EndPoint}", sender);
                return;
            }

            var id = OpenHandshake.ConnectionId(packet);
            var salt = OpenHandshake.SaltOf(packet);
            var existing = _connections.Find(x => x.ConnectionId == id);
            if (existing != null && existing.IsRepeatedHello(salt))
            {
                existing.SendWelcome(sender);
                return;
            }
            // a late copy from a client that has already left
            if (existing != null || _usedTickets.ContainsKey(id))
            {
                Statistics.AddRejectedPacket();
                return;
            }

            var refusal = _connections.Count >= Settings.MaximumConnections ? CloseReason.ServerFull : CloseReason.None;
            if (!OpenHandshake.TryAnswer(packet, refusal, out var sessionKey, out var answer))
            {
                Statistics.AddRejectedPacket();
                return;
            }
            if (refusal != CloseReason.None)
            {
                Log.Logger.Warning("Refused a connection from {EndPoint}: {Reason}", sender, refusal);
                SendPacket(answer, sender);
                return;
            }

            _usedTickets.Add(id, DateTimeOffset.UtcNow + OpenHelloMemory);
            Welcome(Connection.FromOpenClient(this, sender, id, sessionKey, salt, answer));
        }

        private void Welcome(Connection connection)
        {
            AddConnection(connection, announce: true);
            connection.SendWelcome(connection.RemoteEndpoint);

            Log.Logger.Information("Accepted a connection from {EndPoint} with id {ConnectionId}", connection.RemoteEndpoint, connection.ConnectionId);
        }

        /// <summary>
        /// Network thread: send one datagram.
        /// </summary>
        internal void SendPacket(byte[] packet, IPEndPoint receiver)
        {
            if (Settings.SimulatedPacketLoss <= 0 || Random.Shared.NextDouble() >= Settings.SimulatedPacketLoss)
            {
                _socket.Send(packet, receiver);
            }
            else
            {
                Log.Logger.Debug("Dropping packet to {EndPoint}", receiver);
            }

            Statistics.AddSentPacket(packet.Length);
        }

        #endregion

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(ConnectionManager));
            }
        }

        /// <summary>
        /// Tell every peer goodbye, stop the network thread, close the socket and fail every undelivered reliable message.
        /// Handlers learn about the closed connections when <see cref="Dispatch"/> is called once more.
        /// </summary>
        public void Dispose()
        {
            lock (_lifecycleLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
            }

            _legacyDispatchLoop?.Cancel();
            Stop();

            // the network thread is gone (unless Dispose was called from it), so its state can be touched here
            foreach (var connection in _connections)
            {
                Close(connection, CloseReason.ClosedHere);
            }
            ShutDownClosedConnections();
            _socket.Dispose();

            GC.SuppressFinalize(this);
        }

        private enum DispatchKind
        {
            Message,
            ConnectionAttached,
            ConnectionRemoved,
        }

        private sealed class DispatchItem
        {
            public DispatchKind Kind { get; }
            public Connection Connection { get; }
            public NetworkMessage? Message { get; set; }

            public DispatchItem(DispatchKind kind, Connection connection, NetworkMessage? message)
            {
                Kind = kind;
                Connection = connection;
                Message = message;
            }
        }
    }
}

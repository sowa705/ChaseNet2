using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using Serilog;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// What a <see cref="ConnectionManager"/> sends and receives datagrams with.
    /// </summary>
    internal interface IPacketSocket : IDisposable
    {
        IPEndPoint? LocalEndPoint { get; }

        bool HasPacket { get; }

        /// <summary>Returns as soon as there may be something to receive, or after the time is up.</summary>
        bool WaitForPacket(int microseconds);

        /// <summary>Null when what arrived was an error and not a packet.</summary>
        byte[]? Receive(out IPEndPoint sender);

        void Send(byte[] packet, IPEndPoint receiver);
    }

    internal sealed class UdpPacketSocket : IPacketSocket
    {
        private readonly UdpClient _client;

        public UdpPacketSocket(int? port, int receiveBufferSize)
        {
            _client = port == null ? new UdpClient() : new UdpClient(port.Value);
            _client.Client.ReceiveBufferSize = receiveBufferSize;

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Without this, an ICMP "port unreachable" from a peer that went away makes the next Receive throw
                // and keeps the socket readable, which would spin the network thread.
                const int SIO_UDP_CONNRESET = -1744830452;
                try
                {
                    _client.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch (Exception e)
                {
                    Log.Logger.Debug("Could not disable UDP connection reset reporting ({e})", e.Message);
                }
            }
        }

        public IPEndPoint? LocalEndPoint => _client.Client.LocalEndPoint as IPEndPoint;

        public bool HasPacket => _client.Available > 0;

        public bool WaitForPacket(int microseconds) => _client.Client.Poll(microseconds, SelectMode.SelectRead);

        public byte[]? Receive(out IPEndPoint sender)
        {
            sender = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                return _client.Receive(ref sender);
            }
            catch (SocketException e)
            {
                Log.Logger.Debug("Error receiving packet: {0}", e.Message);
                return null;
            }
        }

        public void Send(byte[] packet, IPEndPoint receiver)
        {
            try
            {
                _client.Send(packet, packet.Length, receiver);
            }
            catch (SocketException e)
            {
                Log.Logger.Warning("Failed to send packet to {EndPoint}: {Error}", receiver, e.Message);
            }
        }

        public void Dispose() => _client.Dispose();
    }

    /// <summary>
    /// Connects <see cref="ConnectionManager"/>s inside one process without opening a socket, for example the client and
    /// the server of a singleplayer game. Everything above the socket works as it does over UDP.
    /// Each manager gets a made-up <see cref="ConnectionManager.LocalEndPoint"/> that is valid only in this network.
    /// </summary>
    public sealed class InProcessNetwork
    {
        private readonly object _lock = new object();
        private readonly Dictionary<IPEndPoint, InProcessSocket> _sockets = new Dictionary<IPEndPoint, InProcessSocket>();
        private int _lastPort;

        internal IPacketSocket Open(int receiveBufferSize)
        {
            lock (_lock)
            {
                var socket = new InProcessSocket(this, new IPEndPoint(IPAddress.Loopback, ++_lastPort), receiveBufferSize);
                _sockets.Add(socket.LocalEndPoint, socket);
                return socket;
            }
        }

        private void Deliver(byte[] packet, IPEndPoint sender, IPEndPoint receiver)
        {
            InProcessSocket? socket;
            lock (_lock)
            {
                _sockets.TryGetValue(receiver, out socket);
            }
            socket?.Accept(packet, sender);
        }

        private void Close(InProcessSocket socket)
        {
            lock (_lock)
            {
                _sockets.Remove(socket.LocalEndPoint);
            }
        }

        private sealed class InProcessSocket : IPacketSocket
        {
            private readonly InProcessNetwork _network;
            private readonly int _receiveBufferSize;
            private readonly Queue<(byte[] Packet, IPEndPoint Sender)> _arrived = new Queue<(byte[] Packet, IPEndPoint Sender)>();
            private int _arrivedBytes;

            public InProcessSocket(InProcessNetwork network, IPEndPoint localEndPoint, int receiveBufferSize)
            {
                _network = network;
                LocalEndPoint = localEndPoint;
                _receiveBufferSize = receiveBufferSize;
            }

            public IPEndPoint LocalEndPoint { get; }

            public bool HasPacket
            {
                get
                {
                    lock (_arrived)
                    {
                        return _arrived.Count > 0;
                    }
                }
            }

            public bool WaitForPacket(int microseconds)
            {
                lock (_arrived)
                {
                    if (_arrived.Count == 0)
                    {
                        // Monitor counts whole milliseconds; rounding down would spin through the last one
                        Monitor.Wait(_arrived, (microseconds + 999) / 1000);
                    }
                    return _arrived.Count > 0;
                }
            }

            public byte[]? Receive(out IPEndPoint sender)
            {
                lock (_arrived)
                {
                    if (!_arrived.TryDequeue(out var next))
                    {
                        sender = LocalEndPoint;
                        return null;
                    }
                    _arrivedBytes -= next.Packet.Length;
                    sender = next.Sender;
                    return next.Packet;
                }
            }

            public void Send(byte[] packet, IPEndPoint receiver) => _network.Deliver(packet, LocalEndPoint, receiver);

            public void Accept(byte[] packet, IPEndPoint sender)
            {
                lock (_arrived)
                {
                    // like a UDP socket whose owner does not read: what does not fit is lost
                    if (_arrivedBytes + packet.Length > _receiveBufferSize)
                    {
                        return;
                    }
                    _arrived.Enqueue((packet, sender));
                    _arrivedBytes += packet.Length;
                    Monitor.Pulse(_arrived);
                }
            }

            public void Dispose() => _network.Close(this);
        }
    }
}

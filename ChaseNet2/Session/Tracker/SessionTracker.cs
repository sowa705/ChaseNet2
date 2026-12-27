using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ChaseNet2.Transport;
using ChaseNet2.Transport.Messages;
using Serilog;

namespace ChaseNet2.Session
{
    public class SessionTracker : ConnectionHandler
    {
        public ConnectionManager ConnectionManager { get; set; }
        public string SessionName { get; set; }

        public List<TrackerConnection> Connections { get; set; }

        // one secret for every two peers, so that no other peer can listen or take part
        private readonly Dictionary<ulong, byte[]> _pairKeys = new Dictionary<ulong, byte[]>();

        public SessionTracker()
        {
            Connections = new List<TrackerConnection>();
        }

        public override Task OnAttached(ConnectionManager manager)
        {
            ConnectionManager = manager;
            return Task.CompletedTask;
        }

        public override async Task OnManagerConnect(Connection connection)
        {
            var c = new TrackerConnection() { Connection = connection, SessionTracker = this };
            Connections.Add(c);
            AddConnection(connection.ConnectionId);
            c.HandleNewConnection();
        }

        public override void OnManagerDisconnect(Connection connection)
        {
            Connections.RemoveAll(x => x.Connection == connection);
            RemoveConnection(connection.ConnectionId);
            foreach (var remaining in Connections)
            {
                _pairKeys.Remove(PairId(connection, remaining.Connection));
            }
        }

        // the same for both peers, which know their connection to each other by it
        internal static ulong PairId(Connection a, Connection b) => a.ConnectionId ^ b.ConnectionId;

        internal byte[] PairKey(ulong pairId)
        {
            if (!_pairKeys.TryGetValue(pairId, out var key))
            {
                key = RandomNumberGenerator.GetBytes(32);
                _pairKeys.Add(pairId, key);
            }
            return key;
        }

        public override void ConnectionUpdate(Connection connection)
        {
            var trackerConnection = Connections.Find(c => c.Connection == connection);

            if (trackerConnection != null)
            {
                trackerConnection.Update();
            }
        }

        public override void Update()
        {
            // OnManagerDisconnect forgets them
            foreach (var connection in Connections.Where(x => x.Connection.State == ConnectionState.Disconnected))
            {
                ConnectionManager.RemoveConnection(connection.Connection.ConnectionId);
            }
        }
    }
}
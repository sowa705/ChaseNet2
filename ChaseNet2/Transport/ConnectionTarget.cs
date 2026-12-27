using System.Net;
using ProtoBuf;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// A peer to connect to directly, without a ticket: somebody both peers trust (a tracker) gave each of them the same
    /// session key.
    /// </summary>
    [ProtoContract]
    public class ConnectionTarget
    {
        [ProtoMember(1)]
        public ulong ConnectionId { get; set; }

        [ProtoMember(2)]
        public IPEndPoint EndPoint { get; set; } = null!;

        /// <summary>32 random bytes only these two peers get.</summary>
        [ProtoMember(3)]
        public byte[] SessionKey { get; set; } = null!;

        /// <summary>True for exactly one of the two peers; it decides which key each direction uses.</summary>
        [ProtoMember(4)]
        public bool IsInitiator { get; set; }
    }
}

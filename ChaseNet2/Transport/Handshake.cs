using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// The two packets that are not sealed. Both end with a proof (HMAC) made from the session key.
    /// </summary>
    internal static class Handshake
    {
        public const int SaltSize = 16;
        private const int ProofSize = 16;
        private const int RefusalSize = 1 + 8 + 1 + ProofSize;

        /// <summary>Type (1), salt (16), ticket, proof (16).</summary>
        public static byte[] CreateHello(ConnectionGrant grant, byte[] salt)
        {
            var packet = new byte[1 + SaltSize + grant.Ticket.Length + ProofSize];
            packet[0] = (byte)PacketType.Hello;
            salt.CopyTo(packet, 1);
            grant.Ticket.CopyTo(packet, 1 + SaltSize);
            WriteProof(packet, grant.SessionKey, salt, "hello");
            return packet;
        }

        /// <returns>False when the ticket is not for this server, or the sender does not hold its session key.</returns>
        public static bool TryReadHello(ReadOnlySpan<byte> packet, TicketKey key, [NotNullWhen(true)] out ConnectionTicket? ticket, out byte[] salt)
        {
            ticket = null;
            salt = Array.Empty<byte>();
            if (packet.Length < 1 + SaltSize + ProofSize || !key.TryOpen(packet[(1 + SaltSize)..^ProofSize], out var opened))
            {
                return false;
            }
            salt = packet.Slice(1, SaltSize).ToArray();
            if (!HasProof(packet, opened.SessionKey, salt, "hello"))
            {
                return false;
            }
            ticket = opened;
            return true;
        }

        /// <summary>Type (1), connection ID (8), reason (1), proof (16).</summary>
        public static byte[] CreateRefusal(byte[] sessionKey, byte[] salt, CloseReason reason)
        {
            var packet = new byte[RefusalSize];
            packet[0] = (byte)PacketType.Refusal;
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(1), SessionKey.ConnectionId(sessionKey));
            packet[9] = (byte)reason;
            WriteProof(packet, sessionKey, salt, "refusal");
            return packet;
        }

        public static bool TryReadRefusal(ReadOnlySpan<byte> packet, byte[] sessionKey, byte[] salt, out CloseReason reason)
        {
            reason = CloseReason.None;
            if (packet.Length != RefusalSize || !HasProof(packet, sessionKey, salt, "refusal"))
            {
                return false;
            }
            reason = (CloseReason)packet[9];
            return true;
        }

        private static void WriteProof(Span<byte> packet, byte[] sessionKey, byte[] salt, string purpose) =>
            Proof(packet[..^ProofSize], sessionKey, salt, purpose).CopyTo(packet[^ProofSize..]);

        private static bool HasProof(ReadOnlySpan<byte> packet, byte[] sessionKey, byte[] salt, string purpose) =>
            CryptographicOperations.FixedTimeEquals(packet[^ProofSize..], Proof(packet[..^ProofSize], sessionKey, salt, purpose));

        private static ReadOnlySpan<byte> Proof(ReadOnlySpan<byte> content, byte[] sessionKey, byte[] salt, string purpose) =>
            HMACSHA256.HashData(SessionKey.Derive(sessionKey, salt, purpose), content).AsSpan(0, ProofSize);
    }
}

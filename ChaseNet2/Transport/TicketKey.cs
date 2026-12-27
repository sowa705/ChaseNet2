using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// The secret shared by a server and whoever decides who may join it (a backend, a tracker, the server itself).
    /// The holder issues tickets; the server opens them. A server without a key accepts nobody
    /// (<see cref="TransportSettings.TicketKey"/>).
    /// <para>
    /// Give every server its own key, and preferably a new one every time it starts: a server remembers which tickets
    /// were used only while it runs. Thread-safe.
    /// </para>
    /// </summary>
    public sealed class TicketKey
    {
        public const int Size = 32;
        public const int MaxPlayerIdBytes = 128;

        private const int NonceSize = 12;
        private const int TagSize = 16;
        private const int FixedContentSize = SessionKey.Size + sizeof(long);
        internal const int MaxTicketSize = NonceSize + FixedContentSize + MaxPlayerIdBytes + TagSize;

        private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("ChaseNet2 ticket 1");

        private readonly byte[] _key;

        public TicketKey(ReadOnlySpan<byte> key)
        {
            if (key.Length != Size)
            {
                throw new ArgumentException($"A ticket key has {Size} bytes, not {key.Length}", nameof(key));
            }
            _key = key.ToArray();
        }

        public static TicketKey Generate() => new TicketKey(RandomNumberGenerator.GetBytes(Size));

        public static TicketKey FromBase64(string key) => new TicketKey(Convert.FromBase64String(key));

        public string ToBase64() => Convert.ToBase64String(_key);

        /// <summary>
        /// Issues a ticket that lets one connection join, once, until it expires.
        /// </summary>
        /// <param name="playerId">Who joins. The server reads it from the ticket (<see cref="Connection.PlayerId"/>), so
        /// the client can neither choose nor change it.</param>
        /// <param name="lifetime">Time left to join; the connection itself may last longer.</param>
        public ConnectionGrant Issue(string playerId, TimeSpan lifetime)
        {
            var player = Encoding.UTF8.GetBytes(playerId);
            if (player.Length > MaxPlayerIdBytes)
            {
                throw new ArgumentException($"A player ID may have {MaxPlayerIdBytes} bytes, not {player.Length}", nameof(playerId));
            }

            var sessionKey = RandomNumberGenerator.GetBytes(SessionKey.Size);
            var content = new byte[FixedContentSize + player.Length];
            sessionKey.CopyTo(content, 0);
            BinaryPrimitives.WriteInt64LittleEndian(content.AsSpan(SessionKey.Size), DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeMilliseconds());
            player.CopyTo(content, FixedContentSize);

            var ticket = new byte[NonceSize + content.Length + TagSize];
            var nonce = ticket.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(_key, TagSize);
            aes.Encrypt(nonce, content, ticket.AsSpan(NonceSize, content.Length), ticket.AsSpan(NonceSize + content.Length), Purpose);
            return new ConnectionGrant(sessionKey, ticket);
        }

        /// <summary>
        /// Reads a ticket. False when it was not issued with this key or was changed. An expired ticket still opens.
        /// </summary>
        public bool TryOpen(ReadOnlySpan<byte> ticket, [NotNullWhen(true)] out ConnectionTicket? opened)
        {
            opened = null;
            var contentSize = ticket.Length - NonceSize - TagSize;
            if (contentSize < FixedContentSize || ticket.Length > MaxTicketSize)
            {
                return false;
            }

            var content = new byte[contentSize];
            using var aes = new AesGcm(_key, TagSize);
            try
            {
                aes.Decrypt(ticket[..NonceSize], ticket.Slice(NonceSize, contentSize), ticket[(NonceSize + contentSize)..], content, Purpose);
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }

            opened = new ConnectionTicket(
                content[..SessionKey.Size],
                Encoding.UTF8.GetString(content.AsSpan(FixedContentSize)),
                DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(content.AsSpan(SessionKey.Size))));
            return true;
        }
    }

    /// <summary>
    /// What a client needs to join a server: a session key only for this connection, and a ticket that tells the server
    /// the same key. The client cannot read the ticket. Hand both to the client over a secure channel (HTTPS).
    /// </summary>
    public sealed record ConnectionGrant(byte[] SessionKey, byte[] Ticket);

    /// <summary>
    /// The contents of a ticket, which only the server and the issuer can read.
    /// </summary>
    public sealed record ConnectionTicket(byte[] SessionKey, string PlayerId, DateTimeOffset ExpiresAt);
}

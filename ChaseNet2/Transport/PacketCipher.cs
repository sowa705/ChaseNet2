using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace ChaseNet2.Transport
{
    internal enum PacketType : byte
    {
        /// <summary>Client to server, not sealed: salt, ticket, proof that the sender holds the ticket's session key.</summary>
        Hello = 1,
        /// <summary>Server to client, sealed: the hello was accepted.</summary>
        Welcome = 2,
        /// <summary>Server to client, not sealed: connection ID, <see cref="CloseReason"/>, proof.</summary>
        Refusal = 3,
        /// <summary>Sealed: a list of messages.</summary>
        Data = 4,
        /// <summary>Sealed: the sender closed the connection.</summary>
        Goodbye = 5,
        /// <summary>Client to server, not sealed: a hello without a ticket, see <see cref="OpenHandshake"/>.</summary>
        OpenHello = 6,
        /// <summary>Server to client, not sealed: the answer to it, whether good or bad.</summary>
        OpenAnswer = 7,
    }

    /// <summary>
    /// Seals and opens the packets of one connection with AES-256-GCM: nobody without the session key can read, change,
    /// forge or repeat one. Each direction has its own key, and the packet number is the nonce.
    /// Owned by the network thread.
    /// <para>Sealed packet: type (1), connection ID (8), packet number (8), encrypted content, tag (16).</para>
    /// </summary>
    internal sealed class PacketCipher : IDisposable
    {
        private const int TagSize = 16;
        public const int HeaderSize = 1 + 8 + 8;
        public const int Overhead = HeaderSize + TagSize;

        private readonly AesGcm _seal;
        private readonly AesGcm _open;
        private readonly PacketNumbers _numbers;

        /// <param name="numbers">
        /// The same key, salt and direction must never see a number twice: who uses them again has to pass the numbers used
        /// so far. Null counts from 0.
        /// </param>
        public PacketCipher(byte[] sessionKey, ReadOnlySpan<byte> salt, bool isInitiator, PacketNumbers? numbers = null)
        {
            var fromInitiator = new AesGcm(SessionKey.Derive(sessionKey, salt, "from initiator"), TagSize);
            var toInitiator = new AesGcm(SessionKey.Derive(sessionKey, salt, "to initiator"), TagSize);
            _seal = isInitiator ? fromInitiator : toInitiator;
            _open = isInitiator ? toInitiator : fromInitiator;
            _numbers = numbers ?? new PacketNumbers(0);
        }

        public byte[] Seal(PacketType type, ulong connectionId, ReadOnlySpan<byte> content)
        {
            var number = _numbers.Next++;
            var packet = new byte[Overhead + content.Length];
            packet[0] = (byte)type;
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(1), connectionId);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(9), number);

            Span<byte> nonce = stackalloc byte[12];
            WriteNonce(nonce, number);
            _seal.Encrypt(nonce, content, packet.AsSpan(HeaderSize, content.Length), packet.AsSpan(HeaderSize + content.Length), packet.AsSpan(0, HeaderSize));
            return packet;
        }

        /// <param name="isNewest">True when no packet with a higher number arrived before.</param>
        /// <returns>False when the packet is forged, damaged or arrived before.</returns>
        public bool TryOpen(ReadOnlySpan<byte> packet, [NotNullWhen(true)] out byte[]? content, out bool isNewest)
        {
            content = null;
            isNewest = false;
            if (packet.Length < Overhead)
            {
                return false;
            }

            var number = BinaryPrimitives.ReadUInt64LittleEndian(packet[9..]);
            if (!_numbers.Received.IsNew(number))
            {
                return false;
            }

            Span<byte> nonce = stackalloc byte[12];
            WriteNonce(nonce, number);
            var opened = new byte[packet.Length - Overhead];
            try
            {
                _open.Decrypt(nonce, packet.Slice(HeaderSize, opened.Length), packet[^TagSize..], opened, packet[..HeaderSize]);
            }
            catch (AuthenticationTagMismatchException)
            {
                return false;
            }

            // only a genuine packet may move the window
            isNewest = _numbers.Received.Add(number);
            content = opened;
            return true;
        }

        private static void WriteNonce(Span<byte> nonce, ulong number)
        {
            nonce.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], number);
        }

        public void Dispose()
        {
            _seal.Dispose();
            _open.Dispose();
        }
    }

    /// <summary>
    /// The packet numbers one side of a connection has sent and received. Owned by the network thread.
    /// </summary>
    internal sealed class PacketNumbers
    {
        public PacketNumbers(ulong first) => Next = first;

        public ulong Next { get; set; }
        public ReplayWindow Received { get; } = new ReplayWindow();
    }

    /// <summary>
    /// Remembers which of the last <see cref="Size"/> packet numbers arrived. Older ones count as repeated.
    /// </summary>
    internal sealed class ReplayWindow
    {
        public const int Size = 2048;

        private readonly ulong[] _seen = new ulong[Size / 64];
        private ulong _highest;
        private bool _any;

        public bool IsNew(ulong number)
        {
            if (!_any || number > _highest)
            {
                return true;
            }
            return _highest - number < Size && (_seen[Word(number)] & Bit(number)) == 0;
        }

        /// <returns>True when the number is the highest so far.</returns>
        public bool Add(ulong number)
        {
            bool newest = !_any || number > _highest;
            if (newest)
            {
                // forget what the window leaves behind; each slot is reused for the number Size later
                if (!_any || number - _highest >= Size)
                {
                    Array.Clear(_seen);
                }
                else
                {
                    // downwards: counting up past the highest number there is would never end
                    for (ulong skipped = number; skipped > _highest; skipped--)
                    {
                        _seen[Word(skipped)] &= ~Bit(skipped);
                    }
                }
                _any = true;
                _highest = number;
            }
            _seen[Word(number)] |= Bit(number);
            return newest;
        }

        private static int Word(ulong number) => (int)(number % Size / 64);

        private static ulong Bit(ulong number) => 1UL << (int)(number % 64);
    }
}

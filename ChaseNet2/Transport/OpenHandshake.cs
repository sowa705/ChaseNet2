using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// The handshake without a ticket (<see cref="TransportSettings.AllowUnauthenticated"/>). Both sides make a key pair
    /// for this one connection and agree on a session key (ECDH, P-256). Somebody who only listens cannot read the
    /// connection, but neither side knows who the other one is, so somebody in between could pose as both.
    /// </summary>
    internal static class OpenHandshake
    {
        private const int CoordinateSize = 32;
        private const int PublicKeySize = 2 * CoordinateSize;
        private const int ProofSize = 16;
        private const int AnswerSize = 1 + 8 + 1 + PublicKeySize + ProofSize;
        private const int PublicKeyOffset = 1 + Handshake.SaltSize;
        /// <summary>As long as the answer, so that a server cannot be used to multiply traffic against a forged sender.</summary>
        private const int HelloSize = AnswerSize;

        public static ECDiffieHellman CreateKeyPair() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

        /// <summary>Type (1), salt (16), public key (64), padding.</summary>
        public static byte[] CreateHello(ECDiffieHellman keyPair, byte[] salt)
        {
            var packet = new byte[HelloSize];
            packet[0] = (byte)PacketType.OpenHello;
            salt.CopyTo(packet, 1);
            WritePublicKey(keyPair, packet.AsSpan(PublicKeyOffset));
            return packet;
        }

        public static bool IsHello(ReadOnlySpan<byte> packet) => packet.Length == HelloSize && packet[0] == (byte)PacketType.OpenHello;

        public static byte[] SaltOf(ReadOnlySpan<byte> hello) => hello.Slice(1, Handshake.SaltSize).ToArray();

        /// <summary>The connection's ID on the wire. There is no key yet when the client needs it, so it follows from the hello.</summary>
        public static ulong ConnectionId(byte[] hello) => SessionKey.ConnectionId(hello);

        /// <summary>
        /// Type (1), connection ID (8), reason (1), public key (64), proof (16). <see cref="CloseReason.None"/> lets the
        /// client in.
        /// </summary>
        /// <returns>False when the hello has no valid public key.</returns>
        public static bool TryAnswer(byte[] hello, CloseReason reason, [NotNullWhen(true)] out byte[]? sessionKey, [NotNullWhen(true)] out byte[]? answer)
        {
            sessionKey = null;
            answer = null;
            using var keyPair = CreateKeyPair();
            var packet = new byte[AnswerSize];
            packet[0] = (byte)PacketType.OpenAnswer;
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(1), ConnectionId(hello));
            packet[9] = (byte)reason;
            WritePublicKey(keyPair, packet.AsSpan(10));
            if (!TryAgree(keyPair, hello.AsSpan(PublicKeyOffset, PublicKeySize), hello, packet.AsSpan(10, PublicKeySize), out var agreed))
            {
                return false;
            }
            Proof(packet, agreed).CopyTo(packet.AsSpan(AnswerSize - ProofSize));
            (sessionKey, answer) = (agreed, packet);
            return true;
        }

        /// <returns>False when the answer is damaged or is not for this hello.</returns>
        public static bool TryReadAnswer(ReadOnlySpan<byte> packet, ECDiffieHellman keyPair, byte[] hello, [NotNullWhen(true)] out byte[]? sessionKey, out CloseReason reason)
        {
            sessionKey = null;
            reason = CloseReason.None;
            if (packet.Length != AnswerSize ||
                !TryAgree(keyPair, packet.Slice(10, PublicKeySize), hello, packet.Slice(10, PublicKeySize), out var agreed) ||
                !CryptographicOperations.FixedTimeEquals(packet[^ProofSize..], Proof(packet, agreed)))
            {
                return false;
            }
            reason = (CloseReason)packet[9];
            sessionKey = agreed;
            return true;
        }

        /// <summary>The key depends on everything both sides said, so it differs when somebody changed any of it.</summary>
        private static bool TryAgree(ECDiffieHellman own, ReadOnlySpan<byte> peer, byte[] hello, ReadOnlySpan<byte> serverKey, [NotNullWhen(true)] out byte[]? sessionKey)
        {
            sessionKey = null;
            try
            {
                using var other = ECDiffieHellman.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = peer[..CoordinateSize].ToArray(), Y = peer[CoordinateSize..].ToArray() }
                });
                var secret = own.DeriveRawSecretAgreement(other.PublicKey);
                var said = new byte[hello.Length + serverKey.Length];
                hello.CopyTo(said, 0);
                serverKey.CopyTo(said.AsSpan(hello.Length));
                sessionKey = SessionKey.Derive(secret, said, "open session");
                return true;
            }
            catch (CryptographicException)
            {
                // not a point on the curve
                return false;
            }
        }

        private static ReadOnlySpan<byte> Proof(ReadOnlySpan<byte> answer, byte[] sessionKey) =>
            HMACSHA256.HashData(SessionKey.Derive(sessionKey, ReadOnlySpan<byte>.Empty, "open answer"), answer[..^ProofSize]).AsSpan(0, ProofSize);

        private static void WritePublicKey(ECDiffieHellman keyPair, Span<byte> target)
        {
            var point = keyPair.ExportParameters(false).Q;
            point.X!.CopyTo(target);
            point.Y!.CopyTo(target[CoordinateSize..]);
        }
    }
}

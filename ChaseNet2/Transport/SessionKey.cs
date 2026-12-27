using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ChaseNet2.Transport
{
    /// <summary>
    /// Everything derived from the session key both ends of a connection hold.
    /// </summary>
    internal static class SessionKey
    {
        public const int Size = 32;

        /// <summary>
        /// The connection's ID on the wire. It follows from the key, so nobody chooses it and it gives nothing away.
        /// </summary>
        public static ulong ConnectionId(byte[] sessionKey) =>
            BinaryPrimitives.ReadUInt64LittleEndian(Derive(sessionKey, ReadOnlySpan<byte>.Empty, "connection id"));

        public static byte[] Derive(byte[] sessionKey, ReadOnlySpan<byte> salt, string purpose)
        {
            var key = new byte[Size];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey, key, salt, Encoding.ASCII.GetBytes("ChaseNet2 " + purpose));
            return key;
        }
    }
}

using System.Diagnostics.CodeAnalysis;
using System;
using System.Security.Cryptography;

namespace Microsoft.Xna.Framework.Net
{
    /// <summary>
    /// Protects every datagram on one host-to-client link with the key the host issued that client:
    /// nobody who lacks the key can forge a datagram on the link (it fails authentication and is dropped),
    /// and, when the key was handed over under a session password, nobody can read it either.
    /// </summary>
    /// <remarks>
    /// Frame: <c>[FrameType][nonce 12][ciphertext][tag 16]</c>, 29 bytes of overhead. The direction (host to
    /// client or back) is authenticated, so a datagram cannot be reflected at its own sender. Without a
    /// password the key travels in the clear, so this keeps off-path forgers out but not somebody who can
    /// read the LAN. Replayed datagrams are not rejected here (the channel discards duplicates).
    /// </remarks>
    internal sealed class LinkProtector : IDisposable
    {
        /// <summary>The first byte of a protected datagram.</summary>
        public const byte FrameType = 0x27;

        public const int Overhead = 1 + 12 + 16;

        private readonly AesGcm aes;
        private readonly object gate = new object();
        // the associated data is one byte, the direction: two arrays made once, not one per datagram
        private static readonly byte[] HostToClient = { 0 };
        private static readonly byte[] ClientToHost = { 1 };

        private readonly byte[] sendDirection;
        private readonly byte[] receiveDirection;

        public LinkProtector(byte[] key, bool weAreTheHost)
        {
            aes = new AesGcm(key, 16);
            sendDirection = weAreTheHost ? HostToClient : ClientToHost;
            receiveDirection = weAreTheHost ? ClientToHost : HostToClient;
        }

        public byte[] Protect(byte[] plain, int length)
        {
            var frame = new byte[Overhead + length];
            Protect(plain, length, frame);
            return frame;
        }

        /// <summary>
        /// Protects the first <paramref name="length"/> bytes of <paramref name="plain"/> into <paramref name="frame"/>, which must
        /// hold at least <c>Overhead + length</c> bytes (the caller's to reuse), and returns how many bytes of it are the frame.
        /// </summary>
        public int Protect(byte[] plain, int length, byte[] frame)
        {
            frame[0] = FrameType;
            RandomNumberGenerator.Fill(frame.AsSpan(1, 12));
            lock (gate)
                aes.Encrypt(frame.AsSpan(1, 12), plain.AsSpan(0, length), frame.AsSpan(13, length), frame.AsSpan(13 + length, 16), sendDirection);
            return Overhead + length;
        }

        public bool TryUnprotect(byte[] frame, int length, [NotNullWhen(true)] out byte[]? plain)
        {
            plain = null;
            if (length < Overhead || frame[0] != FrameType)
                return false;

            var result = new byte[length - Overhead];
            if (!TryUnprotect(frame, length, result))
                return false;

            plain = result;
            return true;
        }

        /// <summary>
        /// Unprotects into <paramref name="plain"/>, which must hold at least <c>length - Overhead</c> bytes (the caller's
        /// to reuse), so a datagram costs no array. The plain bytes are the first <c>length - Overhead</c> of it.
        /// </summary>
        public bool TryUnprotect(byte[] frame, int length, byte[] plain)
        {
            if (length < Overhead || frame[0] != FrameType)
                return false;

            int bodyLength = length - Overhead;
            try
            {
                lock (gate)
                    aes.Decrypt(frame.AsSpan(1, 12), frame.AsSpan(13, bodyLength), frame.AsSpan(13 + bodyLength, 16), plain.AsSpan(0, bodyLength), receiveDirection);
            }
            catch (CryptographicException)
            {
                return false;
            }
            return true;
        }

        public void Dispose() => aes.Dispose();
    }
}

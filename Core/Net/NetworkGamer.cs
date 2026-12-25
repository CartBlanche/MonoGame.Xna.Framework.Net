using Microsoft.Xna.Framework.GamerServices;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;

namespace Microsoft.Xna.Framework.Net
{
    /// <summary>
    /// Represents a player in a network session.
    /// </summary>
    public class NetworkGamer : Gamer
    {
        private readonly NetworkSession session;
        private readonly string id;
        private byte? shortId;
        private readonly bool isLocal;
        private readonly bool isHost;
        private string gamertag;
        private bool isReady;

        // Network performance properties
        private TimeSpan roundtripTime = TimeSpan.Zero;

        /// <summary>
        /// Gets the identifier for this gamer within the session, as XNA does: a byte, unique among the
        /// gamers of this session as this machine sees them.
        /// </summary>
        public byte Id
        {
            get
            {
                if (shortId == null)
                    shortId = session?.AllocateGamerId() ?? 0;
                return shortId.Value;
            }
        }

        /// <summary>
        /// Gets the globally unique identifier for this gamer, the one that goes on the wire.
        /// </summary>
        public string GamerId => id;

        internal bool HasShortId => shortId != null;

        // the host decides everyone's id; other machines adopt it
        internal void AssignId(byte id) => shortId = id;

        /// <summary>
        /// Gets whether this gamer is the local player.
        /// </summary>
        public bool IsLocal => isLocal;

        /// <summary>
        /// Gets whether this gamer is the host of the session.
        /// </summary>
        public bool IsHost => isHost;

        /// <summary>
        /// Gets the gamertag for this gamer.
        /// </summary>
        public override string Gamertag => gamertag;

        /// <summary>
        /// Gets whether the session this gamer was in has been disposed.
        /// </summary>
        public override bool IsDisposed => session?.IsDisposed ?? false;

        /// <summary>
        /// Gets or sets whether this gamer is ready to start the game.
        /// </summary>
        public bool IsReady
        {
            get => isReady;
            set
            {
                if (isReady != value)
                {
                    isReady = value;
                    // Notify session of readiness change if this is the local gamer
                    if (isLocal)
                    {
                        session?.NotifyReadinessChanged(this);
                    }
                }
            }
        }

        /// <summary>
        /// Gets the machine for this network gamer.
        /// </summary>
        public NetworkMachine? Machine => session?.MachineOf(this);

        /// <summary>
        /// Gets whether data is available to be received from this gamer.
        /// </summary>
        public bool IsDataAvailable
        {
            get
            {
                lock (incomingPackets)
                {
                    return incomingPackets.Count > 0;
                }
            }
        }

        /// <summary>
        /// Gets the SignedInGamer associated with this NetworkGamer.
        /// </summary>
        public SignedInGamer? SignedInGamer => isLocal ? SignedInGamer.Current : null;

        /// <summary>
        /// Gets whether this gamer is muted by the local user.
        /// </summary>
        public bool IsMutedByLocalUser => false; // Mock implementation

        /// <summary>
        /// Gets whether this gamer is currently talking.
        /// </summary>
        public bool IsTalking => false; // Mock implementation

        /// <summary>
        /// Gets whether this gamer has voice capabilities.
        /// </summary>
        public bool HasVoice => false; // Mock implementation

        // Add to NetworkGamer class
        // A packet waiting for ReceiveData. Pooled: Data came from ArrayPool and goes back to it once the game has read it.
        // (Length is how much of Data is the packet; a pooled array is usually longer.)
        private readonly struct IncomingPacket
        {
            public readonly byte[] Data;
            public readonly int Length;
            public readonly NetworkGamer Sender;
            public readonly bool Pooled;

            public IncomingPacket(byte[] data, int length, NetworkGamer sender, bool pooled)
            {
                Data = data; Length = length; Sender = sender; Pooled = pooled;
            }

            public void Release()
            {
                if (Pooled)
                    System.Buffers.ArrayPool<byte>.Shared.Return(Data);
            }
        }

        private readonly Queue<IncomingPacket> incomingPackets = new Queue<IncomingPacket>();

        internal NetworkGamer(NetworkSession session, string id, bool isLocal, bool isHost, string gamertag)
        {
            this.session = session;
            this.id = id;
            this.isLocal = isLocal;
            this.isHost = isHost;
            this.gamertag = gamertag;
        }

        /// <summary>
        /// Receives data from this gamer.
        /// </summary>
        /// <param name="data">Array to receive the data into.</param>
        /// <param name="sender">The gamer who sent the data.</param>
        /// <returns>The number of bytes received.</returns>
        public int ReceiveData(byte[] data, out NetworkGamer? sender)
        {
            ArgumentNullException.ThrowIfNull(data);

            sender = null;

            if (!TryDequeueIncomingPacket(out var packet, data.Length))
                return 0;

            sender = packet.Sender;
            Array.Copy(packet.Data, data, packet.Length);
            packet.Release();
            return packet.Length;
        }

        /// <summary>
        /// Receives data from this gamer into <paramref name="data"/>, starting at <paramref name="offset"/>.
        /// Returns 0 and sets <paramref name="sender"/> to null when nothing is waiting.
        /// </summary>
        /// <param name="data">Array to receive the data into.</param>
        /// <param name="offset">Index in <paramref name="data"/> at which to start writing.</param>
        /// <param name="sender">The gamer who sent the data, or null if nothing was received.</param>
        /// <returns>The number of bytes received.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/> is not inside <paramref name="data"/>.</exception>
        public int ReceiveData(byte[] data, int offset, out NetworkGamer? sender)
        {
            ArgumentNullException.ThrowIfNull(data);

            if (offset < 0 || offset >= data.Length)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset must be within the bounds of the data array.");

            sender = null;

            if (!TryDequeueIncomingPacket(out var packet, data.Length - offset))
                return 0;

            sender = packet.Sender;
            Array.Copy(packet.Data, 0, data, offset, packet.Length);
            packet.Release();
            return packet.Length;
        }

        /// <summary>
        /// Receives the next packet from this gamer into a <see cref="PacketReader"/>.
        /// </summary>
        /// <param name="reader">The reader to load the packet into.</param>
        /// <param name="sender">The gamer who sent the data.</param>
        /// <returns>The number of bytes received.</returns>
        public int ReceiveData(PacketReader reader, out NetworkGamer? sender)
        {
            // Ensure the session is valid
            if (session == null)
                throw new InvalidOperationException("Network session is not initialized.");

            ArgumentNullException.ThrowIfNull(reader);
            sender = null;

            if (!TryDequeueIncomingPacket(out var packet))
                return 0;

            sender = packet.Sender;
            reader.Reset(packet.Data, packet.Length);
            packet.Release();
            return packet.Length;
        }

        /// <summary>
        /// Sends data to all gamers in the session, which includes this gamer, as in XNA: it receives its own data
        /// like any other, with itself as the sender (<see cref="IsLocal"/> is true), so games discard it.
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        public void SendData(byte[] data, SendDataOptions options)
        {
            ArgumentNullException.ThrowIfNull(data);

            if (!IsValid(options))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid send data option.");

            SendDataInternal(data, options, session.AllGamers);
        }

        /// <summary>
        /// Sends data to specific gamers in the session.
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        /// <param name="recipients">The gamers to send to.</param>
        public void SendData(byte[] data, SendDataOptions options, IEnumerable<NetworkGamer> recipients)
        {
            ArgumentNullException.ThrowIfNull(data);

            if (!IsValid(options))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid send data option.");

            SendDataInternal(data, options, recipients);
        }

        /// <summary>
        /// Sends data using PacketWriter to specific recipients.
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        /// <param name="recipients">The gamers to send to.</param>
        public void SendData(PacketWriter data, SendDataOptions options, IEnumerable<NetworkGamer> recipients)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data), "PacketWriter cannot be null.");

            if (!IsValid(options))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid send data option.");

            ArgumentNullException.ThrowIfNull(recipients);

            int serializedLength;
            byte[] serializedData = data.RentData(out serializedLength);
            try
            {
                SendDataInternal(serializedData, serializedLength, options, recipients);
            }
            finally
            {
                PacketWriter.ReturnRentedData(serializedData);
            }

            data.Clear(); // empty the writer after sending, as XNA does, so it can be reused for a shorter packet
        }

        /// <summary>
        /// Sends data using PacketWriter to all gamers in the session, this gamer included (see <see cref="SendData(byte[], SendDataOptions)"/>).
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        public void SendData(PacketWriter data, SendDataOptions options)
        {
            SendData(data, options, session.AllGamers);
        }

        /// <summary>
        /// Sends data using PacketWriter to a specific recipient.
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        /// <param name="recipient">The gamer to send to.</param>
        public void SendData(PacketWriter data, SendDataOptions options, NetworkGamer recipient)
        {
            if (data == null)
                throw new ArgumentNullException(nameof(data), "PacketWriter cannot be null.");

            if (!IsValid(options))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid send data option.");

            int serializedLength;
            byte[] serializedData = data.RentData(out serializedLength);
            try
            {
                SendDataInternal(serializedData, serializedLength, options, recipient);
            }
            finally
            {
                PacketWriter.ReturnRentedData(serializedData);
            }

            data.Clear(); // empty the writer after sending, as XNA does, so it can be reused for a shorter packet
        }

        /// <summary>
        /// Sends byte array data to a specific recipient.
        /// </summary>
        /// <param name="data">The data to send.</param>
        /// <param name="options">Send options.</param>
        /// <param name="recipient">The gamer to send to.</param>
        public void SendData(byte[] data, SendDataOptions options, NetworkGamer recipient)
        {
            ArgumentNullException.ThrowIfNull(data);

            if (!IsValid(options))
                throw new ArgumentOutOfRangeException(nameof(options), "Invalid send data option.");

            SendDataInternal(data, data.Length, options, recipient);
        }

        /// <summary>
        /// Gets the current round-trip time for network communication with this gamer.
        /// </summary>
        public TimeSpan RoundtripTime => roundtripTime;

        /// <summary>
        /// How long the oldest reliable data sent to this gamer has been waiting for an
        /// acknowledgement (zero when nothing is waiting). A large value means the gamer has
        /// stopped answering.
        /// </summary>
        public TimeSpan UnacknowledgedAge => session.GetUnacknowledgedAge(this);

        /// <summary>
        /// How long it is since anything was heard from this gamer: game data, a heartbeat, anything. Every
        /// machine sends a heartbeat every 3 seconds, so for a gamer whose connection is healthy this stays
        /// under about 3 seconds even when the game has nothing to say. Zero for a local gamer, and for a
        /// session that does not watch its connections (a <see cref="NetworkSessionType.Local"/> session).
        /// See <see cref="NetworkSession.NotRespondingTimeout"/> and <see cref="NetworkSession.GamerNotResponding"/>.
        /// </summary>
        public TimeSpan TimeSinceLastHeard => session.GetTimeSinceLastHeard(this);

        /// <summary>
        /// Updates the round-trip time (internal use).
        /// </summary>
        internal void UpdateRoundtripTime(TimeSpan newRoundtripTime)
        {
            roundtripTime = newRoundtripTime;
        }

        /// <summary>Returns the gamertag with whether the gamer is local or remote and host or player, for example <c>Alice (Local, Host)</c>.</summary>
        public override string ToString()
        {
            return $"{Gamertag} ({(IsLocal ? "Local" : "Remote")}, {(IsHost ? "Host" : "Player")})";
        }

        /// <summary>Two gamers are equal when their <see cref="GamerId"/> is the same.</summary>
        public override bool Equals(object? obj)
        {
            return obj is NetworkGamer other && GamerId == other.GamerId;
        }

        /// <summary>Returns a hash code based on <see cref="GamerId"/>.</summary>
        public override int GetHashCode()
        {
            return GamerId.GetHashCode();
        }

        /// <summary>
        /// Implicit conversion from NetworkGamer to SignedInGamer.
        /// </summary>
        public static implicit operator SignedInGamer?(NetworkGamer? gamer)
        {
            return gamer?.SignedInGamer;
        }

        // every combination of the defined flags is allowed; anything else is a mistake
        private static bool IsValid(SendDataOptions options) =>
            (options & ~(SendDataOptions.ReliableInOrder | SendDataOptions.Chat)) == 0;

        private void SendDataInternal(byte[] data, SendDataOptions options, IEnumerable<NetworkGamer> recipients)
        {
            SendDataInternal(data, data?.Length ?? 0, options, recipients);
        }

        private void SendDataInternal(byte[] data, int dataLength, SendDataOptions options, IEnumerable<NetworkGamer> recipients)
        {
            switch (session.SessionType)
            {
                // sessions that talk over a transport: SystemLink, PlayerMatch and Ranked differ in who
                // can find them, not in how data travels
                case NetworkSessionType.SystemLink:
                case NetworkSessionType.PlayerMatch:
                case NetworkSessionType.Ranked:
                    // Data for all gamers includes the sender, and any other local gamer: XNA documents it so, and
                    // its samples discard what local gamers sent. That data never leaves the machine.
                    if (recipients is IList<NetworkGamer> list)
                    {
                        // a list is walked by index: an interface-typed foreach would allocate its enumerator, and a set to
                        // spot a local gamer named twice would be another allocation, for what a look back does
                        for (int i = 0; i < list.Count; i++)
                        {
                            NetworkGamer? recipient = list[i];
                            if (recipient == null)
                                continue;

                            if (recipient.IsLocal)
                            {
                                if (!NamedEarlier(list, i))
                                    DeliverLocally(recipient, data, dataLength);
                                continue;
                            }

                            session.SendDataToGamer(recipient, data, dataLength, options);
                        }
                        break;
                    }

                    var local = new HashSet<NetworkGamer>();
                    foreach (var recipient in recipients)
                    {
                        if (recipient == null)
                            continue;

                        if (recipient.IsLocal)
                        {
                            if (local.Add(recipient))
                                DeliverLocally(recipient, data, dataLength);
                            continue;
                        }

                        session.SendDataToGamer(recipient, data, dataLength, options);
                    }
                    break;

                case NetworkSessionType.Local:
                    // Direct in-process delivery to every local gamer (split-screen scenario).
                    // Reliable/in-order semantics are trivially satisfied.
                    if (recipients is IList<NetworkGamer> localList)
                    {
                        for (int i = 0; i < localList.Count; i++)
                        {
                            NetworkGamer? recipient = localList[i];
                            if (recipient == null || !recipient.IsLocal)
                                continue;
                            if (NamedEarlier(localList, i))
                                continue; // avoid duplicate enqueue if recipients enumerates same gamer twice

                            DeliverLocally(recipient, data, dataLength);
                        }
                        break;
                    }

                    var delivered = new HashSet<NetworkGamer>();
                    foreach (var recipient in recipients)
                    {
                        if (recipient == null || !recipient.IsLocal)
                            continue;
                        if (!delivered.Add(recipient))
                            continue; // avoid duplicate enqueue if recipients enumerates same gamer twice

                        DeliverLocally(recipient, data, dataLength);
                    }
                    break;

                default:
                    throw new ArgumentOutOfRangeException(null, $"Unsupported session type: {session.SessionType}");
            }
        }

        // true if the gamer at list[index] is also named at an earlier place (recipient lists are short)
        private static bool NamedEarlier(IList<NetworkGamer> list, int index)
        {
            NetworkGamer? gamer = list[index];
            for (int i = 0; i < index; i++)
            {
                if (ReferenceEquals(list[i], gamer))
                    return true;
            }
            return false;
        }

        // to one gamer: the same as a list holding just that gamer, without making the list
        private void SendDataInternal(byte[] data, int dataLength, SendDataOptions options, NetworkGamer? recipient)
        {
            switch (session.SessionType)
            {
                case NetworkSessionType.SystemLink:
                case NetworkSessionType.PlayerMatch:
                case NetworkSessionType.Ranked:
                    if (recipient == null)
                        break;
                    if (recipient.IsLocal)
                        DeliverLocally(recipient, data, dataLength);
                    else
                        session.SendDataToGamer(recipient, data, dataLength, options);
                    break;

                case NetworkSessionType.Local:
                    if (recipient != null && recipient.IsLocal)
                        DeliverLocally(recipient, data, dataLength);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(null, $"Unsupported session type: {session.SessionType}");
            }
        }

        // puts a copy of the data in a local gamer's own queue, as if it had arrived, with this gamer as the sender
        private void DeliverLocally(NetworkGamer recipient, byte[] data, int dataLength)
        {
            byte[] copy = System.Buffers.ArrayPool<byte>.Shared.Rent(dataLength);
            Buffer.BlockCopy(data, 0, copy, 0, dataLength);
            recipient.EnqueueIncomingPacket(copy, dataLength, this, pooled: true);
        }

        /// <summary>
        /// The most packets held for a gamer that never calls ReceiveData. Past this the oldest are dropped.
        /// </summary>
        internal const int MaxIncomingPackets = 8192;

        internal void EnqueueIncomingPacket(byte[] data, NetworkGamer sender) =>
            EnqueueIncomingPacket(data, data.Length, sender, pooled: false);

        /// <summary>
        /// Queues a packet for ReceiveData: the first <paramref name="length"/> bytes of <paramref name="data"/>. With
        /// <paramref name="pooled"/> the array is from <see cref="System.Buffers.ArrayPool{T}.Shared"/> and this gamer
        /// owns it from here on, returning it to the pool after the game has read the packet (or dropped it).
        /// </summary>
        internal void EnqueueIncomingPacket(byte[] data, int length, NetworkGamer sender, bool pooled)
        {
            IncomingPacket? dropped = null;
            lock (incomingPackets)
            {
                if (incomingPackets.Count >= MaxIncomingPackets)
                    dropped = incomingPackets.Dequeue();   // the oldest is the least useful to a game that has fallen behind
                incomingPackets.Enqueue(new IncomingPacket(data, length, sender, pooled));
            }

            if (dropped != null)
            {
                dropped.Value.Release();
                session?.Diagnostics?.RecordPacketDropped();
            }
        }

        // room is how many bytes the caller can take. A packet that does not fit is left in the queue
        // and an exception says how big a buffer it needs: truncating would hand the game corrupt data.
        private bool TryDequeueIncomingPacket(out IncomingPacket packet, int room = int.MaxValue)
        {
            lock (incomingPackets)
            {
                if (incomingPackets.Count == 0)
                {
                    packet = default;
                    return false;
                }

                int needed = incomingPackets.Peek().Length;
                if (needed > room)
                    throw new ArgumentException(
                        $"The buffer holds {room} bytes but the next packet is {needed} bytes. It stays queued; read it with a larger buffer.");

                packet = incomingPackets.Dequeue();
                return true;
            }
        }
    }
}
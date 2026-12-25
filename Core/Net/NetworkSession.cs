using System;
using System.Buffers;
using System.Threading.Channels;
using System.Collections.Concurrent;
using System.Net;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.GamerServices;
using System.IO;

namespace Microsoft.Xna.Framework.Net
{
    /// <summary>
    /// Represents a network session for multiplayer gaming.
    /// </summary>
    public class NetworkSession : IDisposable, IAsyncDisposable, ISessionAdvertiser
    {
        // Event for received messages
        /// <summary>Raised, from <see cref="Update"/> unless <see cref="EventDispatchMode"/> says otherwise, for each network message that arrives, protocol messages included.</summary>
        public event EventHandler<MessageReceivedEventArgs>? MessageReceived;
        private readonly List<NetworkGamer> gamers;
        private readonly NetworkSessionType sessionType;
        private readonly int maxGamers;
        private readonly int privateGamerSlots;
        private readonly Dictionary<string, PeerId> gamerPeers;

        // Reliable delivery over UDP: one channel per remote gamer (see ReliableChannel). Everything sent
        // to a gamer goes through it, as reliable or unreliable, and is unwrapped again on arrival.
        private readonly Dictionary<string, ReliableChannel> reliableChannels = new Dictionary<string, ReliableChannel>();
        private readonly object reliableLock = new object();
        private readonly Stopwatch reliableClock = Stopwatch.StartNew();
        private Timer? reliableTimer;
        private const int ReliableTickMilliseconds = 50;
        private readonly object lockObject = new object();

        private LocalNetworkGamer localGamer;
        private NetworkMachine? localMachine;
        private readonly Dictionary<string, NetworkMachine> remoteMachines = new Dictionary<string, NetworkMachine>();
        private IPeerTransport networkTransport;
        private IDisposable? backendMembership;   // e.g. the back-end's lobby, left when the session ends
        internal NetworkSessionState sessionState;
        internal bool disposed;
        private bool isHost;
        internal string sessionId;
        private readonly string sessionGameId = GameId;   // what GameId was when this session was made
        private Task? receiveTask;
        private CancellationTokenSource cancellationTokenSource;

        private ConnectionHealthMonitor connectionMonitor;
        internal ConnectionHealthMonitor ConnectionMonitor => connectionMonitor;
        private NetworkDiagnostics diagnostics;
        private INetworkLogger logger;

        // Events raised by the network and timer threads are queued here and raised from Update()
        // What the network threads hand to Update(): an event to raise, or game data to give the local gamers. Game data
        // is the common case, so it is a struct of its own and costs no closure.
        private readonly struct PendingEvent
        {
            public readonly Action? Action;
            public readonly byte[]? Data;       // pooled: owned by whoever gets the event
            public readonly int Length;
            public readonly NetworkGamer? Sender;
            public readonly LocalNetworkGamer? Target;   // null: every local gamer

            public PendingEvent(Action action) { Action = action; Data = null; Length = 0; Sender = null; Target = null; }
            public PendingEvent(byte[] data, int length, NetworkGamer? sender, LocalNetworkGamer? target)
            {
                Action = null; Data = data; Length = length; Sender = sender; Target = target;
            }
        }

        private readonly ConcurrentQueue<PendingEvent> pendingEvents = new ConcurrentQueue<PendingEvent>();
        private int sessionEndedRaised;

        /// <summary>
        /// Gets or sets whether events are raised from <see cref="Update"/> (the default, as XNA did) or
        /// straight away on the thread that produced them.
        /// </summary>
        public EventDispatchMode EventDispatchMode { get; set; } = EventDispatchMode.OnUpdate;

        // Events
        /// <summary>Raised, from <see cref="Update"/>, when the session moves from the lobby to playing: on the host when <see cref="StartGame"/> is called, on the others when the host's state change arrives.</summary>
        public event EventHandler<GameStartedEventArgs>? GameStarted;
        /// <summary>Raised, from <see cref="Update"/>, when the session moves from playing back to the lobby: on the host when <see cref="EndGame"/> is called, on the others when the host's state change arrives.</summary>
        public event EventHandler<GameEndedEventArgs>? GameEnded;

        /// <summary>
        /// Raised, from <see cref="Update"/>, for each gamer that joins. A gamer who joined before
        /// <see cref="Update"/> first ran, the local gamers included, is raised by that first call; one who
        /// is already in the session when a handler is added is not raised again.
        /// </summary>
        public event EventHandler<GamerJoinedEventArgs>? GamerJoined;

        /// <summary>Raised, from <see cref="Update"/>, for each gamer that leaves the session.</summary>
        public event EventHandler<GamerLeftEventArgs>? GamerLeft;

        /// <summary>
        /// Raised, from <see cref="Update"/>, once when nothing has been heard from a remote gamer for longer than
        /// <see cref="NotRespondingTimeout"/>. A game can tell the player ("Anna is not responding..."), or ignore it.
        /// The session itself gives up on a gamer who stays quiet for about 9 seconds and raises <see cref="GamerLeft"/>
        /// (or, on a client that loses the host, <see cref="SessionEnded"/> with <see cref="NetworkSessionEndReason.Disconnected"/>);
        /// <see cref="GamerResponding"/> is raised instead if the gamer is heard from again first. It is not raised
        /// again for the same gamer until that has happened. This is not part of XNA.
        /// </summary>
        public event EventHandler<GamerNotRespondingEventArgs>? GamerNotResponding;

        /// <summary>Raised, from <see cref="Update"/>, when a gamer who had been reported by <see cref="GamerNotResponding"/> is heard from again. It is not raised for one who left. This is not part of XNA.</summary>
        public event EventHandler<GamerRespondingEventArgs>? GamerResponding;

        private TimeSpan notRespondingTimeout = TimeSpan.FromSeconds(5);
        private readonly HashSet<string> notResponding = new HashSet<string>();
        private readonly object notRespondingLock = new object();

        /// <summary>
        /// How long a remote gamer may be silent (<see cref="NetworkGamer.TimeSinceLastHeard"/>) before
        /// <see cref="GamerNotResponding"/> is raised. The default is 5 seconds. Heartbeats arrive every 3 seconds,
        /// so a value under about 4 seconds reports healthy connections; a value of 9 seconds or more never
        /// fires, because the session drops the gamer first. This is not part of XNA.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
        public TimeSpan NotRespondingTimeout
        {
            get => notRespondingTimeout;
            set
            {
                if (value <= TimeSpan.Zero)
                    throw new ArgumentOutOfRangeException(nameof(value), "The timeout must be longer than zero.");
                notRespondingTimeout = value;
            }
        }

        /// <summary>
        /// XNA raises this when host migration picks a new host. Host migration is not built (see
        /// <see cref="AllowHostMigration"/>), so nothing raises it yet; it is here so code that subscribes compiles.
        /// </summary>
#pragma warning disable CS0067 // never raised until host migration exists; kept so XNA code that subscribes compiles
        public event EventHandler<HostChangedEventArgs>? HostChanged;
#pragma warning restore CS0067
        /// <summary>Raised once, from <see cref="Update"/>, when the session ends, with the reason. A session that is disposed raises it straight away on the disposing thread instead.</summary>
        public event EventHandler<NetworkSessionEndedEventArgs>? SessionEnded;

        private static string gameId = string.Empty;

        /// <summary>
        /// Names the game, so that on a local network a game finds only its own sessions and not those of
        /// another game that uses this library. Set it once, before creating or finding a session, to the
        /// same text in every build of the game (all platforms), for example <c>"NetRumble"</c>. A session
        /// takes the value it finds when it is created.
        /// </summary>
        /// <remarks>
        /// Empty by default, which finds only sessions that also have no id: games that never set it see
        /// one another, as before. Only the LAN (<see cref="NetworkSessionType.SystemLink"/>) uses it. Steam and
        /// Epic Online Services keep sessions apart by the game's own id with the platform. Colons are replaced
        /// by underscores and the text is cut to 64 characters.
        /// </remarks>
        public static string GameId
        {
            get => gameId;
            set => gameId = NormalizeGameId(value);
        }

        internal static string NormalizeGameId(string? value)
        {
            string text = (value ?? string.Empty).Trim().Replace(':', '_');
            return text.Length > 64 ? text.Substring(0, 64) : text;
        }

        // Static event for invite acceptance
        /// <summary>
        /// Raised when the local user accepts an invitation in the platform's own UI. Static, because it can arrive
        /// with no session. Raised on the game's thread from <see cref="Update"/> or <c>GamerServicesComponent.Update()</c>, whichever runs first, as in XNA.
        /// </summary>
        public static event EventHandler<InviteAcceptedEventArgs>? InviteAccepted;

        /// <summary>
        /// Allows changing the network transport implementation.
        /// </summary>
        public IPeerTransport NetworkTransport
        {
            get => networkTransport;
            set => networkTransport = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// Gets network diagnostics for this session.
        /// </summary>
        public NetworkDiagnostics Diagnostics => diagnostics;

        /// <summary>
        /// Gets or sets the network logger.
        /// </summary>
        public INetworkLogger Logger
        {
            get => logger;
            set => logger = value ?? new NullNetworkLogger();
        }

        /// <summary>
        /// Initializes a new NetworkSession.
        /// </summary>
        private NetworkSession(NetworkSessionType sessionType, int maxGamers, int privateGamerSlots, bool isHost, IPeerTransport? transport = null)
        {
            this.sessionType = sessionType;
            this.maxGamers = maxGamers;
            this.privateGamerSlots = privateGamerSlots;
            this.isHost = isHost;
            this.sessionId = Guid.NewGuid().ToString();
            this.sessionState = NetworkSessionState.Creating;
            TrackLive(this);

            gamers = new List<NetworkGamer>();
            gamerPeers = new Dictionary<string, PeerId>();

            networkTransport = transport ?? new UdpTransport(SystemLinkSessionManager.GamePort);
            cancellationTokenSource = new CancellationTokenSource();

            // Initialize diagnostics and logging
            diagnostics = new NetworkDiagnostics();
            logger = NetworkLogging.Current;
            connectionMonitor = new ConnectionHealthMonitor();

            // Add local gamer
            var gamerGuid = Guid.NewGuid().ToString();
            var localGamer = new LocalNetworkGamer(this, gamerGuid, isHost, $"{SignedInGamer.Current?.Gamertag ?? "Player"}_{gamerGuid.Substring(0, 8)}");
            this.localGamer = localGamer;
            AddGamer(localGamer);

            // Start the receive loop for every session that talks to others over a transport
            if (sessionType != NetworkSessionType.Local)
            {
                // Bind immediately so our address is stable and reachable
                if (!networkTransport.IsBound)
                {
                    try { networkTransport.Bind(); } catch { }
                }
                receiveTask = Task.Run(() => ReceiveLoopAsync(cancellationTokenSource.Token));
            }
        }

        // Internal constructor for SystemLink join
        internal NetworkSession(NetworkSessionType sessionType, int maxGamers, int privateGamerSlots, bool isHost, string sessionId, IPeerTransport? transport = null)
            : this(sessionType, maxGamers, privateGamerSlots, isHost, transport)
        {
            this.sessionId = sessionId;
            // Don't set state here - let JoinSessionAsync set it to Joining, then acceptance sets it to Lobby
            // The main constructor already starts the receive loop for SystemLink sessions
        }

        /// <summary>
        /// Gets all gamers in the session, as a snapshot: it does not change while you walk it, so read the property again to see gamers who joined or left.
        /// </summary>
        public GamerCollection AllGamers
        {
            // A snapshot, rebuilt only when a gamer joins or leaves: it is safe to walk while the network thread adds
            // or removes gamers, and reading it every frame allocates nothing. Read the property again to see changes.
            get
            {
                GamerCollection? view = allGamersView;
                if (view != null)
                    return view;
                lock (lockObject)
                    return allGamersView ??= new GamerCollection(gamers.ToList());
            }
        }

        /// <summary>
        /// Gets local gamers in the session.
        /// </summary>
        public LocalGamerCollection LocalGamers
        {
            get
            {
                // a snapshot, rebuilt only when a gamer joins or leaves, so reading it every frame allocates nothing
                LocalGamerCollection? view = localGamersView;
                if (view != null)
                    return view;
                lock (lockObject)
                    return localGamersView ??= new LocalGamerCollection(gamers.Where(g => g.IsLocal).OfType<LocalNetworkGamer>().ToList());
            }
        }

        private volatile LocalGamerCollection? localGamersView;
        private volatile GamerCollection? remoteGamersView;
        private volatile GamerCollection? allGamersView;

        // call with lockObject held, after changing the gamer list
        private void InvalidateGamerViews()
        {
            localGamersView = null;
            remoteGamersView = null;
            allGamersView = null;
        }

        /// <summary>
        /// Gets remote gamers in the session.
        /// </summary>
        public GamerCollection RemoteGamers
        {
            get
            {
                GamerCollection? view = remoteGamersView;
                if (view != null)
                    return view;
                lock (lockObject)
                    return remoteGamersView ??= new GamerCollection(gamers.Where(g => !g.IsLocal).ToList());
            }
        }

        /// <summary>
        /// Gets the host gamer.
        /// </summary>
        public NetworkGamer? Host => AllGamers.Host;

        /// <summary>
        /// Gets whether this session has been disposed.
        /// </summary>
        public bool IsDisposed => disposed;

        /// <summary>
        /// Looks up the gamer with this <see cref="NetworkGamer.Id"/>; null if there is none.
        /// </summary>
        public NetworkGamer? FindGamerById(byte gamerId) => AllGamers.FindGamerById(gamerId);

        /// <summary>
        /// Gets whether this machine is the host.
        /// </summary>
        public bool IsHost => isHost;

        /// <summary>
        /// Gets whether everyone is ready to start the game.
        /// </summary>
        public bool IsEveryoneReady => AllGamers.All(g => g.IsReady);

        /// <summary>
        /// Gets the maximum number of gamers.
        /// </summary>
        public int MaxGamers => maxGamers;

        /// <summary>
        /// Gets the number of private gamer slots.
        /// </summary>
        public int PrivateGamerSlots => privateGamerSlots;

        /// <summary>
        /// Gets the session type.
        /// </summary>
        public NetworkSessionType SessionType => sessionType;

        /// <summary>
        /// Gets the current session state.
        /// </summary>
        public NetworkSessionState SessionState => sessionState;

        /// <summary>
        /// Gets the bytes per second being sent.
        /// </summary>
        public int BytesPerSecondSent
        {
            get
            {
                var uptime = diagnostics?.Uptime.TotalSeconds ?? 0;
                if (uptime <= 0)
                    return 0;
                return (int)(diagnostics!.BytesSent / uptime);   // uptime > 0 means diagnostics is set
            }
        }

        /// <summary>
        /// Gets the bytes per second being received.
        /// </summary>
        public int BytesPerSecondReceived
        {
            get
            {
                var uptime = diagnostics?.Uptime.TotalSeconds ?? 0;
                if (uptime <= 0)
                    return 0;
                return (int)(diagnostics!.BytesReceived / uptime);   // uptime > 0 means diagnostics is set
            }
        }

        /// <summary>
        /// Gets or sets whether the session may pick a new host when the host goes. Host migration is not
        /// implemented, so whatever this is set to, clients end the session with
        /// <see cref="NetworkSessionEndReason.HostEndedSession"/> when the host leaves.
        /// </summary>
        public bool AllowHostMigration { get; set; } = false;

        /// <summary>
        /// Gets or sets whether the session allows gamers to join during gameplay. When false,
        /// the host refuses new gamers once <see cref="StartGame"/> has been called (they fail to
        /// join with <see cref="NetworkSessionJoinError.SessionNotJoinable"/>). Defaults to true.
        /// </summary>
        public bool AllowJoinInProgress { get; set; } = true;

        // set when the host answers our join request with a rejection (see JoinSessionAsync)
        internal volatile string? joinRejectedReason;
        internal NetworkSessionJoinError joinRejectedError;

        private IDictionary<string, object> sessionProperties = new Dictionary<string, object>();
        /// <summary>
        /// Gets or sets custom session properties.
        /// </summary>
        public IDictionary<string, object> SessionProperties
        {
            get => sessionProperties;
            set
            {
                sessionProperties = value ?? throw new ArgumentNullException(nameof(value));

                // Automatically broadcast changes if this machine is the host
                if (IsHost)
                {
                    BroadcastSessionProperties();
                }
            }
        }

        // Simulation properties for testing network conditions
        private TimeSpan simulatedLatency = TimeSpan.Zero;
        private float simulatedPacketLoss = 0.0f;

        /// <summary>
        /// Gets or sets the simulated network latency for testing: every datagram this machine sends is held back
        /// by this long. Datagrams from the other machines are not delayed, so a round trip between two machines that
        /// both set it takes twice as long.
        /// </summary>
        public TimeSpan SimulatedLatency
        {
            get => simulatedLatency;
            set => simulatedLatency = value;
        }

        /// <summary>
        /// Gets or sets the simulated packet loss for testing, from 0 (none) to 1 (everything): this fraction of the
        /// datagrams this machine sends is dropped. Reliable data is resent as it would be after a real loss.
        /// </summary>
        public float SimulatedPacketLoss
        {
            get => simulatedPacketLoss;
            set => simulatedPacketLoss = Math.Max(0.0f, Math.Min(1.0f, value));
        }

        /// <summary>
        /// Cancels all ongoing async operations for this session.
        /// </summary>
        public void Cancel()
        {
            cancellationTokenSource?.Cancel();
        }

        /// <summary>
        /// Creates a session that joiners need a password for. The password never crosses the network; see
        /// <see cref="Password"/>.
        /// </summary>
        public static Task<NetworkSession> CreateAsync(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers, int privateGamerSlots, IDictionary<string, object>? sessionProperties, string? password, CancellationToken cancellationToken = default)
        {
            return CreateCoreAsync(sessionType, maxLocalGamers, maxGamers, privateGamerSlots, sessionProperties, password, cancellationToken);
        }

        /// <summary>
        /// Creates a session without a password. See the overload taking a password for the other parameters.
        /// <paramref name="sessionProperties"/> may be null.
        /// </summary>
        public static Task<NetworkSession> CreateAsync(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers, int privateGamerSlots, IDictionary<string, object>? sessionProperties, CancellationToken cancellationToken = default)
        {
            return CreateCoreAsync(sessionType, maxLocalGamers, maxGamers, privateGamerSlots, sessionProperties, null, cancellationToken);
        }

        private static async Task<NetworkSession> CreateCoreAsync(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers, int privateGamerSlots, IDictionary<string, object>? sessionProperties, string? password, CancellationToken cancellationToken)
        {
            if (maxLocalGamers < 1 || maxLocalGamers > 4)
                throw new ArgumentOutOfRangeException(nameof(maxLocalGamers));
            if (privateGamerSlots < 0 || privateGamerSlots > maxGamers)
                throw new ArgumentOutOfRangeException(nameof(privateGamerSlots));

            NetworkSession session;
            if (sessionType == NetworkSessionType.Local)
            {
                // Local session: in-memory only
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                session = new NetworkSession(sessionType, maxGamers, privateGamerSlots, true);
                session.sessionState = NetworkSessionState.Lobby;
                // Register in local session list for FindAsync
                LocalSessionRegistry.RegisterSession(session);
            }
            else
            {
                // Every other type is carried by the back-end, which supplies the transport and makes the
                // session discoverable
                var backend = RequireBackendFor(sessionType);
                session = new NetworkSession(sessionType, maxGamers, privateGamerSlots, true, backend.CreateTransport());
                session.sessionState = NetworkSessionState.Lobby;
                session.StartConnectionMonitoring();
                session.logger?.LogInfo($"Started connection monitoring for session {session.sessionId}");

                // set before advertising: the advertisement carries them (and says whether there is a password)
                if (!string.IsNullOrEmpty(password))
                    session.Password = password;
                if (sessionProperties != null)
                    foreach (var kvp in sessionProperties)
                        session.SessionProperties[kvp.Key] = kvp.Value;

                try
                {
                    // the session's own token, so advertising stops when the session does
                    await backend.AdvertiseAsync(session, session.networkTransport, session.cancellationTokenSource.Token).ConfigureAwait(false);
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }

            // what the host asked for is what searches see and what joiners get
            if (sessionProperties != null)
                foreach (var kvp in sessionProperties)
                    session.SessionProperties[kvp.Key] = kvp.Value;
            return session;
        }

        /// <summary>
        /// Synchronous wrapper for CreateAsync (for XNA compatibility).
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until the asynchronous version finishes, as XNA's blocking calls did. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static NetworkSession Create(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers, int privateGamerSlots, NetworkSessionProperties sessionProperties)
        {
            return CreateAsync(sessionType, maxLocalGamers, maxGamers, privateGamerSlots, sessionProperties?.ToDictionary()).GetAwaiter().GetResult();
        }

        // A search matches a session that has every property the search sets, with the same value. No
        // properties (null or empty) matches everything.
        private static bool MatchesSearch(AvailableNetworkSession session, IDictionary<string, object>? search)
        {
            if (search == null)
                return true;
            foreach (var wanted in search)
            {
                if (!session.SessionProperties.TryGetValue(wanted.Key, out var actual) || !Equals(actual, wanted.Value))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Asynchronously finds available network sessions.
        /// </summary>
        public static async Task<AvailableNetworkSessionCollection> FindAsync(NetworkSessionType sessionType, int maxLocalGamers, IDictionary<string, object>? sessionProperties, CancellationToken cancellationToken = default)
        {
            if (sessionType == NetworkSessionType.Local)
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                // Return sessions in local registry
                var localSessions = LocalSessionRegistry.FindSessions(maxLocalGamers).Where(s => MatchesSearch(s, sessionProperties)).ToList();
                return new AvailableNetworkSessionCollection(localSessions);
            }

            var backend = RequireBackendFor(sessionType);
            var found = await backend.FindAsync(sessionType, maxLocalGamers, cancellationToken).ConfigureAwait(false);
            // the back-end lists what it has; the search properties narrow it
            return new AvailableNetworkSessionCollection(found.Where(s => s.SessionType == sessionType && MatchesSearch(s, sessionProperties)).ToList());
        }

        private static INetworkBackend RequireBackendFor(NetworkSessionType sessionType)
        {
            var backend = NetworkServiceProvider.Backend;
            if (!backend.SupportsSessionType(sessionType))
                throw new NotSupportedException($"The {backend.Name} back-end does not support {sessionType} sessions.");
            return backend;
        }

        /// <summary>
        /// Synchronous wrapper for FindAsync (for XNA compatibility).
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until the asynchronous version finishes, as XNA's blocking calls did. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static AvailableNetworkSessionCollection Find(NetworkSessionType sessionType, int maxLocalGamers, NetworkSessionProperties searchProperties)
        {
            return FindAsync(sessionType, maxLocalGamers, searchProperties?.ToDictionary()).GetAwaiter().GetResult();
        }


        /// <summary>
        /// Asynchronously joins an available network session.
        /// </summary>
        public static Task<NetworkSession> JoinAsync(AvailableNetworkSession availableSession, CancellationToken cancellationToken = default)
        {
            return JoinAsync(availableSession, null, cancellationToken);
        }

        /// <summary>
        /// Joins a session, giving the password it asks for (see <see cref="AvailableNetworkSession.IsPasswordProtected"/>).
        /// The password is never sent: the host challenges and the joiner proves it knows it.
        /// </summary>
        /// <exception cref="NetworkSessionJoinException">Thrown with <see cref="NetworkSessionJoinError.PasswordRequired"/>
        /// or <see cref="NetworkSessionJoinError.WrongPassword"/>.</exception>
        public static async Task<NetworkSession> JoinAsync(AvailableNetworkSession availableSession, string? password, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(availableSession);

            if (availableSession.SessionType == NetworkSessionType.Local)
            {
                // Attach to local session
                var localSession = LocalSessionRegistry.GetSessionById(availableSession.SessionId);
                if (localSession == null)
                    throw new NetworkSessionJoinException(NetworkSessionJoinError.SessionNotFound);

                // Add local gamer
                var localGamer = new LocalNetworkGamer(localSession, Guid.NewGuid().ToString(), false, SignedInGamer.Current?.Gamertag ?? "Player");
                localSession.AddGamer(localGamer);
                return localSession;
            }

            // Connect to the host through the back-end
            var backend = RequireBackendFor(availableSession.SessionType);
            var joinTransport = backend.CreateTransport();
            IDisposable? membership = null;
            NetworkSession joinedSession;
            try
            {
                membership = await backend.PrepareJoinAsync(availableSession, joinTransport, cancellationToken).ConfigureAwait(false);
                joinedSession = await SystemLinkSessionManager.JoinSessionAsync(availableSession, joinTransport, cancellationToken, password).ConfigureAwait(false);
                if (joinedSession == null)
                    throw new NetworkSessionJoinException(NetworkSessionJoinError.SessionNotFound);
            }
            catch
            {
                membership?.Dispose();
                joinTransport.Dispose();
                throw;
            }

            joinedSession.backendMembership = membership;
            return joinedSession;
        }

        /// <summary>
        /// Joins the session the user was invited to: the invitation they last accepted in the platform's
        /// own UI, which is announced by <see cref="InviteAccepted"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">There is no invitation waiting.</exception>
        public static Task<NetworkSession> JoinInvitedAsync(IEnumerable<SignedInGamer> localGamers, object? state = null, CancellationToken cancellationToken = default)
        {
            if (localGamers == null || !localGamers.Any())
                throw new ArgumentException("At least one local gamer must be provided.", nameof(localGamers));

            AvailableNetworkSession invite = NetworkServiceProvider.TakePendingInvite()
                ?? throw new InvalidOperationException("There is no invitation to join. Wait for NetworkSession.InviteAccepted.");

            return JoinAsync(invite, cancellationToken);
        }

        // sessions that are alive on this machine, to tell whether an invitation is to one we are already in
        private static readonly List<WeakReference<NetworkSession>> liveSessions = new List<WeakReference<NetworkSession>>();

        private static void TrackLive(NetworkSession session)
        {
            lock (liveSessions)
            {
                liveSessions.RemoveAll(w => !w.TryGetTarget(out var s) || s.disposed);
                liveSessions.Add(new WeakReference<NetworkSession>(session));
            }
        }

        /// <summary>
        /// Raises <see cref="InviteAccepted"/> for an invitation. Returns true if it is to a session this
        /// machine is already in.
        /// </summary>
        internal static bool RaiseInviteAccepted(AvailableNetworkSession invite)
        {
            bool isCurrent;
            lock (liveSessions)
                isCurrent = liveSessions.Any(w => w.TryGetTarget(out var s) && !s.disposed && s.sessionId == invite.SessionId);

            InviteAccepted?.Invoke(null, new InviteAcceptedEventArgs(SignedInGamer.Current, isCurrent));
            return isCurrent;
        }

        /// <summary>
        /// Creates a new network session synchronously with default properties.
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until the asynchronous version finishes, as XNA's blocking calls did. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static NetworkSession Create(NetworkSessionType sessionType, int maxLocalGamers, int maxGamers)
        {
            return CreateAsync(sessionType, maxLocalGamers, maxGamers, 0, new Dictionary<string, object>()).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Finds available network sessions synchronously with default properties.
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until the asynchronous version finishes, as XNA's blocking calls did. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static AvailableNetworkSessionCollection Find(NetworkSessionType sessionType, int maxLocalGamers)
        {
            return FindAsync(sessionType, maxLocalGamers, new Dictionary<string, object>()).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Joins an available network session synchronously.
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until the asynchronous version finishes, as XNA's blocking calls did. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static NetworkSession Join(AvailableNetworkSession availableSession)
        {
            return JoinAsync(availableSession).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Joins the session the user was invited to, synchronously.
        /// </summary>
        /// <remarks>
        /// Blocks the calling thread until <see cref="JoinInvitedAsync"/> finishes. The framework's own awaits
        /// use <c>ConfigureAwait(false)</c>, so this does not deadlock on a thread with a synchronization context, but the thread is
        /// stalled meanwhile: prefer the asynchronous version where you can.
        /// </remarks>
        public static NetworkSession JoinInvited(IEnumerable<SignedInGamer> localGamers, object? state = null)
        {
            return JoinInvitedAsync(localGamers, state).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Updates the network session.
        /// </summary>
        public void Update()
        {
            // an invitation accepted in the platform's UI is raised from any session's Update
            NetworkServiceProvider.DispatchInvites();

            if (disposed)
                return;

            // Process any pending in-memory messages only for Local sessions
            if (sessionType == NetworkSessionType.Local)
                ProcessIncomingMessages();

            if (sessionState != NetworkSessionState.Ended)
                CheckResponsiveness(timeSinceLastHeard);

            DrainEvents();
        }

        // Tells the game about each remote gamer who has gone quiet, or is back, since the last call. The silence is
        // passed in so that a test can supply it.
        internal void CheckResponsiveness(Func<NetworkGamer, TimeSpan> silenceOf)
        {
            GamerCollection remotes = RemoteGamers;   // a snapshot: safe to walk while gamers join or leave

            TimeSpan limit = notRespondingTimeout;
            for (int i = 0; i < remotes.Count; i++)
            {
                NetworkGamer gamer = remotes[i];
                TimeSpan silence = silenceOf(gamer);
                bool silent = silence > limit;

                bool changed;
                lock (notRespondingLock)
                    changed = silent ? notResponding.Add(gamer.GamerId) : notResponding.Remove(gamer.GamerId);
                if (!changed)
                    continue;

                if (silent)
                    RaiseNotResponding(gamer, silence);
                else
                    RaiseResponding(gamer);
            }
        }

        // separate methods, so that the closures are only built when an event is raised and not on every check
        private void RaiseNotResponding(NetworkGamer gamer, TimeSpan silence) =>
            Raise(() => GamerNotResponding?.Invoke(this, new GamerNotRespondingEventArgs(gamer, silence)));

        private void RaiseResponding(NetworkGamer gamer) =>
            Raise(() => GamerResponding?.Invoke(this, new GamerRespondingEventArgs(gamer)));

        // made once: passing the method name would allocate a new delegate on every Update
        private Func<NetworkGamer, TimeSpan>? timeSinceLastHeardDelegate;
        private Func<NetworkGamer, TimeSpan> timeSinceLastHeard => timeSinceLastHeardDelegate ??= GetTimeSinceLastHeard;

        internal TimeSpan GetTimeSinceLastHeard(NetworkGamer gamer)
        {
            // a Local session is in memory: nobody there can go quiet
            if (gamer.IsLocal || sessionType == NetworkSessionType.Local)
                return TimeSpan.Zero;
            return connectionMonitor?.TimeSinceActivity(gamer.GamerId) ?? TimeSpan.Zero;
        }

        // Runs what the network threads queued, on the caller's thread. A handler may dispose the
        // session, so stop as soon as that happens.
        private void DrainEvents()
        {
            while (!disposed && pendingEvents.TryDequeue(out PendingEvent pending))
            {
                try
                {
                    if (pending.Action != null)
                        pending.Action();
                    else
                        DeliverToLocalGamers(pending.Data!, pending.Length, pending.Sender, pending.Target);
                }
                catch (Exception ex)
                {
                    logger?.LogError("A session event handler threw", ex);
                }
            }
        }

        // Queues an event, game data delivery included, for Update(); or runs it now in Immediate mode
        private void Raise(Action action)
        {
            if (EventDispatchMode == EventDispatchMode.Immediate)
                action();
            else
                pendingEvents.Enqueue(new PendingEvent(action));
        }

        // Queues game data for the local gamers, to be read with ReceiveData(); or hands it over now in Immediate mode
        // `data` is a pooled buffer holding `length` bytes, which the event owns from here on
        private void RaiseData(byte[] data, int length, NetworkGamer? sender, LocalNetworkGamer? target = null)
        {
            if (EventDispatchMode == EventDispatchMode.Immediate)
                DeliverToLocalGamers(data, length, sender, target);
            else
                pendingEvents.Enqueue(new PendingEvent(data, length, sender, target));
        }

        // Copies game data (the `length` bytes of `source` from `offset`) into a pooled buffer for the local gamers
        private void RaiseDataCopy(byte[] source, int offset, int length, NetworkGamer? sender, LocalNetworkGamer? target = null)
        {
            byte[] copy = ArrayPool<byte>.Shared.Rent(length);
            Buffer.BlockCopy(source, offset, copy, 0, length);
            RaiseData(copy, length, sender, target);
        }

        // Each local gamer owns the buffer it queues, so with more than one (split screen) the others get a copy
        private void DeliverToLocalGamers(byte[] data, int length, NetworkGamer? sender, LocalNetworkGamer? target)
        {
            if (target != null)
            {
                target.EnqueueIncomingPacket(data, length, sender!, pooled: true);
                return;
            }

            LocalGamerCollection locals = LocalGamers;
            if (locals.Count == 0)
            {
                ArrayPool<byte>.Shared.Return(data);
                return;
            }

            for (int i = 0; i < locals.Count - 1; i++)
            {
                byte[] copy = ArrayPool<byte>.Shared.Rent(length);
                Buffer.BlockCopy(data, 0, copy, 0, length);
                locals[i].EnqueueIncomingPacket(copy, length, sender!, pooled: true);
            }
            locals[locals.Count - 1].EnqueueIncomingPacket(data, length, sender!, pooled: true);
        }

        /// <summary>
        /// Sends your own <see cref="INetworkMessage"/> to every gamer this machine is connected to directly:
        /// the host reaches every client, and a client reaches the host. The other side receives it through
        /// <see cref="MessageReceived"/>. Register the type first with <see cref="NetworkMessageRegistry.Register{T}(byte)"/>.
        /// </summary>
        /// <param name="message">The message. Its <see cref="INetworkMessage.MessageType"/> must be 128 or more.</param>
        /// <param name="options">How to deliver it.</param>
        /// <exception cref="ArgumentException">The message type is below 128, or <see cref="INetworkMessage.Serialize"/> does not write it first.</exception>
        public void SendMessage(INetworkMessage message, SendDataOptions options)
        {
            byte[] data = SerializeCustomMessage(message);
            NetworkGamer[] recipients;
            lock (lockObject)
                recipients = gamers.Where(g => !g.IsLocal && (IsHost || PeerOf(g) != null)).ToArray();

            foreach (NetworkGamer gamer in recipients)
                SendMessageToGamer(gamer, data, options);
        }

        /// <summary>
        /// Sends your own <see cref="INetworkMessage"/> to one gamer. Machines connect through the host, so a
        /// client can send a message to the host, and the host to anyone; a client cannot send one to another client.
        /// </summary>
        /// <param name="message">The message. Its <see cref="INetworkMessage.MessageType"/> must be 128 or more.</param>
        /// <param name="options">How to deliver it.</param>
        /// <param name="recipient">The gamer to send it to.</param>
        /// <exception cref="ArgumentException">The message type is below 128, or <see cref="INetworkMessage.Serialize"/> does not write it first.</exception>
        /// <exception cref="InvalidOperationException">The recipient is local, or this client has no direct connection to it.</exception>
        public void SendMessage(INetworkMessage message, SendDataOptions options, NetworkGamer recipient)
        {
            ArgumentNullException.ThrowIfNull(recipient);
            byte[] data = SerializeCustomMessage(message);

            if (recipient.IsLocal)
                throw new InvalidOperationException("A message cannot be sent to a gamer on this machine.");
            if (!IsHost && PeerOf(recipient) == null)
                throw new InvalidOperationException("A client can only send a message to the host, not to another client.");

            SendMessageToGamer(recipient, data, options);
        }

        private static byte[] SerializeCustomMessage(INetworkMessage message)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.MessageType < NetworkMessageRegistry.FirstCustomId)
                throw new ArgumentException(
                    $"Message type {message.MessageType} is the framework's own; use {NetworkMessageRegistry.FirstCustomId} to 255.", nameof(message));

            using (var writer = new PacketWriter())
            {
                message.Serialize(writer);
                byte[] data = writer.GetData();
                if (data.Length == 0 || data[0] != message.MessageType)
                    throw new ArgumentException("Serialize must write MessageType as its first byte.", nameof(message));
                return data;
            }
        }

        /// <summary>
        /// Sends data to all gamers in the session.
        /// </summary>
        public void SendToAll(PacketWriter writer, SendDataOptions options)
        {
            SendToAll(writer, options, localGamer);
        }

        /// <summary>
        /// Sends data to all gamers except the specified sender.
        /// </summary>
        public void SendToAll(PacketWriter writer, SendDataOptions options, NetworkGamer sender)
        {
            ArgumentNullException.ThrowIfNull(writer);

            int payloadLength;
            var payload = writer.RentData(out payloadLength);
            try
            {
                lock (lockObject)
                {
                    foreach (var gamer in gamers)
                    {
                        if (gamer != sender && !gamer.IsLocal)
                        {
                            SendDataToGamer(gamer, payload, payloadLength, options);
                        }
                    }
                }
            }
            finally
            {
                PacketWriter.ReturnRentedData(payload);
            }

            writer.Clear(); // empty the writer after sending, as NetworkGamer.SendData does, so it can be reused for a shorter packet
        }

        /// <summary>
        /// Broadcasts session state change to all gamers.
        /// </summary>
        private void BroadcastSessionState(NetworkSessionState newState, string reason)
        {
            if (!IsHost)
                return; // Only host broadcasts state changes

            logger?.LogInfo($"Broadcasting session state change: {newState} - {reason}");

            var stateMessage = new SessionStateMessage
            {
                NewState = newState,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Reason = reason
            };

            var writer = new PacketWriter();
            stateMessage.Serialize(writer);
            SendMessageToAll(writer, SendDataOptions.Reliable, null);
        }

        /// <summary>
        /// Starts the game.
        /// </summary>
        public void StartGame()
        {
            if (sessionState == NetworkSessionState.Lobby)
            {
                sessionState = NetworkSessionState.Playing;
                OnGameStarted();

                // Broadcast state change
                if (IsHost)
                {
                    BroadcastSessionState(NetworkSessionState.Playing, "Host started game");
                }
            }
        }

        /// <summary>
        /// Ends the game and returns to lobby.
        /// </summary>
        public void EndGame()
        {
            if (sessionState == NetworkSessionState.Playing)
            {
                sessionState = NetworkSessionState.Lobby;
                OnGameEnded();

                // Broadcast state change
                if (IsHost)
                {
                    BroadcastSessionState(NetworkSessionState.Lobby, "Game ended");
                }
            }
        }

        /// <summary>
        /// Marks every gamer in the session as not ready, for the host to call when it wants everybody to
        /// confirm again. The change is sent to every machine.
        /// </summary>
        /// <exception cref="ObjectDisposedException">The session has been disposed.</exception>
        /// <exception cref="InvalidOperationException">This machine is not the host.</exception>
        public void ResetReady()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!IsHost)
                throw new InvalidOperationException("Only the host can reset readiness.");

            foreach (var gamer in gamers.Where(g => g.IsReady).ToArray())
            {
                bool local = gamer.IsLocal;
                gamer.IsReady = false;   // a local gamer announces its own change

                if (!local)
                {
                    // a remote gamer's flag changes silently here, so the host says it for them
                    var writer = new PacketWriter();
                    new ReadinessUpdateMessage { GamerId = gamer.GamerId, IsReady = false }.Serialize(writer);
                    SendMessageToAll(writer, SendDataOptions.Reliable, null);
                }
            }
        }

        /// <summary>
        /// Notifies when a gamer's readiness changes.
        /// </summary>
        internal void NotifyReadinessChanged(NetworkGamer gamer)
        {
            if (gamer == null) return;

            // Build message once
            var msg = new ReadinessUpdateMessage { GamerId = gamer.GamerId, IsReady = gamer.IsReady };
            var writer = new PacketWriter();
            msg.Serialize(writer);

            if (IsHost)
            {
                // Host applies locally and broadcasts to all others
                ApplyReadinessUpdate(msg);
                SendMessageToAll(writer, SendDataOptions.Reliable, gamer);
            }
            else
            {
                // Client sends to host only
                var host = gamers.FirstOrDefault(g => g.IsHost);
                if (host != null)
                {
                    SendMessageToGamer(host, writer.GetData(), SendDataOptions.Reliable);
                }
            }
        }

        private void ApplyReadinessUpdate(ReadinessUpdateMessage update)
        {
            if (update == null) return;
            var target = gamers.FirstOrDefault(g => g.GamerId == update.GamerId);
            if (target != null)
            {
                // Set without re-notifying session for remote gamers
                target.IsReady = update.IsReady;
            }
        }

        private void OnMessageReceived(MessageReceivedEventArgs e)
        {
            // who sent it, as far as the address says: nobody yet for a join request, which comes before the gamer is known
            e.Sender ??= GamerAt(e.RemotePeer);

            if (e.Message is JoinRequestMessage joinRequest)
            {
                // Anybody can send these, from addresses they made up, and every one costs the host work and
                // earns a reply. Each address gets a burst and then a trickle, and the host as a whole has a
                // ceiling; what is over is dropped without an answer, so the host is not a megaphone either.
                if (!joinRateLimitPerPeer.TryAcquire(e.RemotePeer.ToString()) || !joinRateLimitOverall.TryAcquire("all"))
                {
                    logger?.LogWarning($"Dropped a join request from {e.RemotePeer}: too many");
                    return;
                }

                // Check protocol version
                if (joinRequest.ProtocolVersion != JoinRequestMessage.CURRENT_PROTOCOL_VERSION)
                {
                    logger?.LogWarning($"Join request from {joinRequest.Gamertag} has protocol version {joinRequest.ProtocolVersion}, expected {JoinRequestMessage.CURRENT_PROTOCOL_VERSION}");
                    
                    var rejection = new JoinRejectedMessage
                    {
                        ErrorCode = NetworkSessionJoinError.ProtocolVersionMismatch,
                        Reason = $"Protocol version mismatch. Host: v{JoinRequestMessage.CURRENT_PROTOCOL_VERSION}, Client: v{joinRequest.ProtocolVersion}"
                    };
                    var rejectWriter = new PacketWriter();
                    rejection.Serialize(rejectWriter);
                    SendTo(e.RemotePeer, rejectWriter.GetData());
                    return;
                }

                // The host asked for no new players once the game has started (AllowJoinInProgress).
                // Somebody who is already in and merely repeats their request (a lost acceptance)
                // is still let through.
                if (!AllowJoinInProgress && sessionState == NetworkSessionState.Playing)
                {
                    bool alreadyJoined;
                    lock (lockObject)
                        alreadyJoined = gamers.Any(g => g.GamerId == joinRequest.GamerId);

                    if (!alreadyJoined)
                    {
                        logger?.LogWarning($"Join request from {joinRequest.Gamertag} rejected: the game has already started");

                        var rejection = new JoinRejectedMessage
                        {
                            ErrorCode = NetworkSessionJoinError.SessionNotJoinable,
                            Reason = "The game has already started"
                        };
                        var rejectWriter = new PacketWriter();
                        rejection.Serialize(rejectWriter);
                        SendTo(e.RemotePeer, rejectWriter.GetData());
                        return;
                    }
                }

                // Check if session is full
                if (AllGamers.Count >= MaxGamers)
                {
                    logger?.LogWarning($"Join request from {joinRequest.Gamertag} rejected: session is full ({AllGamers.Count}/{MaxGamers})");
                    
                    var rejection = new JoinRejectedMessage
                    {
                        ErrorCode = NetworkSessionJoinError.SessionFull,
                        Reason = "Session is full"
                    };
                    var rejectWriter = new PacketWriter();
                    rejection.Serialize(rejectWriter);
                    SendTo(e.RemotePeer, rejectWriter.GetData());
                    return;
                }

                // A password-protected session lets nobody in who cannot prove they know the password: the
                // first request is answered with a challenge, the second must answer it. Somebody already in
                // who repeats a lost request (from their own address) is not asked again.
                byte[]? admissionNonce = null;
                if (IsPasswordProtected)
                {
                    bool alreadyIn;
                    lock (lockObject)
                        alreadyIn = gamers.Any(g => g.GamerId == joinRequest.GamerId);

                    if (!alreadyIn)
                    {
                        string peerKey = e.RemotePeer.ToString();
                        byte[]? outstanding = TakeChallenge(peerKey);
                        if (joinRequest.Proof == null || joinRequest.Proof.Length == 0 || outstanding == null)
                        {
                            var nonce = JoinCredentials.RandomBytes(JoinCredentials.NonceLength);
                            StoreChallenge(peerKey, nonce);
                            byte[] salt;
                            lock (securityLock) salt = passwordSalt ?? Array.Empty<byte>();   // there is a salt whenever there is a password
                            var challenge = new PacketWriter();
                            new PasswordChallengeMessage { Salt = salt, Nonce = nonce }.Serialize(challenge);
                            SendTo(e.RemotePeer, challenge.GetData());
                            return;
                        }

                        byte[] expected;
                        lock (securityLock) expected = JoinCredentials.Proof(passwordKey ?? Array.Empty<byte>(), joinRequest.GamerId, outstanding);
                        if (!JoinCredentials.ProofMatches(expected, joinRequest.Proof))
                        {
                            logger?.LogWarning($"Join request from {joinRequest.Gamertag} refused: wrong password");
                            var wrong = new PacketWriter();
                            new JoinRejectedMessage { ErrorCode = NetworkSessionJoinError.WrongPassword, Reason = "Wrong password" }.Serialize(wrong);
                            SendTo(e.RemotePeer, wrong.GetData());
                            return;
                        }
                        admissionNonce = outstanding;
                    }
                }

                // Check if gamer already exists (from previous retry)
                // CRITICAL: Keep the check and add in the same lock to prevent race conditions
                NetworkGamer? existingGamer = null;
                bool isNewGamer = false;
                
                logger?.LogInfo($"Processing join request from {joinRequest.Gamertag} (ID: {joinRequest.GamerId}), gamer count: {AllGamers.Count}");
                
                lock (lockObject)
                {
                    existingGamer = gamers.FirstOrDefault(g => g.GamerId == joinRequest.GamerId);
                    
                    if (existingGamer == null)
                    {
                        // New gamer - create and add atomically while holding lock
                        logger?.LogInfo($"Accepting join request from {joinRequest.Gamertag} (ID: {joinRequest.GamerId})");
                        var newGamer = new NetworkGamer(this, joinRequest.GamerId, isLocal: false, isHost: false, gamertag: joinRequest.Gamertag);
                        gamers.Add(newGamer);
                        InvalidateGamerViews();
                        existingGamer = newGamer;
                        isNewGamer = true;
                    }
                    else
                    {
                        // Gamer already joined (this is a retry) - just resend acceptance
                        logger?.LogInfo($"Join request from {joinRequest.Gamertag} is a retry (gamer already exists), resending acceptance");
                    }
                }

                // A retry must come from the address the gamer joined from. Otherwise anybody who knew a
                // gamer's id (it is in everyone's roster) could take over that gamer's connection.
                if (!isNewGamer && PeerOf(existingGamer) != e.RemotePeer)
                {
                    logger?.LogWarning($"Join request for {existingGamer.Gamertag} from {e.RemotePeer} refused: that gamer joined from another address");
                    var taken = new PacketWriter();
                    new JoinRejectedMessage { ErrorCode = NetworkSessionJoinError.SessionNotJoinable, Reason = "A gamer with that id is already in the session" }.Serialize(taken);
                    SendTo(e.RemotePeer, taken.GetData());
                    return;
                }
                
                // Register endpoint outside lock (uses its own lock internally)
                RegisterGamerEndpoint(existingGamer, e.RemotePeer);
                
                // Notify connection monitor for new gamers only
                if (isNewGamer)
                {
                    connectionMonitor?.OnGamerJoined(existingGamer);
                    OnGamerJoined(existingGamer);
                }

                // Tell the gamers already here about the newcomer, so every machine knows every gamer
                if (isNewGamer)
                {
                    var announce = new PacketWriter();
                    new GamerJoinedMessage { Id = existingGamer.Id, GamerId = existingGamer.GamerId, Gamertag = existingGamer.Gamertag }.Serialize(announce);
                    SendMessageToAll(announce, SendDataOptions.Reliable, existingGamer);
                }

                // Send JoinAcceptedMessage back to the sender (always send, even on retry), with the
                // ids the host chose and who else is in the session
                var hostGamer = Host ?? throw new InvalidOperationException("The session has no host gamer.");
                var joinAccepted = new JoinAcceptedMessage
                {
                    SessionId = sessionId,
                    HostGamerId = hostGamer.GamerId,
                    HostGamertag = hostGamer.Gamertag,
                    HostId = hostGamer.Id,
                    YourId = existingGamer.Id
                };

                // the key for this gamer's link: made on the first request, the same one on every retry
                if (ProtectLinks)
                {
                    byte[] linkKey = ProtectorFor(existingGamer.GamerId) == null ? CreateLinkKey(existingGamer.GamerId) : GetLinkKey(existingGamer.GamerId) ?? CreateLinkKey(existingGamer.GamerId);
                    byte[]? nonceUsed;
                    lock (securityLock)
                    {
                        if (admissionNonce != null)
                            admissionNonces[existingGamer.GamerId] = admissionNonce;
                        admissionNonces.TryGetValue(existingGamer.GamerId, out nonceUsed);
                    }

                    if (IsPasswordProtected && nonceUsed != null)
                    {
                        // under the password: only somebody who knows it can open this
                        byte[] wrap;
                        lock (securityLock) wrap = JoinCredentials.WrapKey(passwordKey ?? Array.Empty<byte>(), nonceUsed);
                        joinAccepted.KeyIsSealed = true;
                        joinAccepted.LinkKey = JoinCredentials.Seal(wrap, linkKey, System.Text.Encoding.UTF8.GetBytes(existingGamer.GamerId));
                    }
                    else
                    {
                        joinAccepted.LinkKey = linkKey;
                    }
                }
                lock (lockObject)
                {
                    foreach (var other in gamers.Where(g => !g.IsHost && g != existingGamer))
                        joinAccepted.Others.Add(new JoinAcceptedMessage.RosterEntry { Id = other.Id, GamerId = other.GamerId, Gamertag = other.Gamertag });
                }
                var writer = new PacketWriter();
                joinAccepted.Serialize(writer);
                SendTo(e.RemotePeer, writer.GetData());
                logger?.LogInfo($"Sent JoinAcceptedMessage to {joinRequest.Gamertag}");
            }
            else if (e.Message is JoinAcceptedMessage joinAccepted)
            {
                // Client receives confirmation from host; ensure host is present and mapped. Only the
                // address the request went to may answer it: anybody else's "acceptance" is a forgery.
                if (!IsHost && (!JoinTargetPeer.IsValid || e.RemotePeer == JoinTargetPeer))
                {
                    logger?.LogInfo($"Received JoinAcceptedMessage from host {joinAccepted.HostGamertag}");

                    // the key for our link to the host, opened with the password if it was sealed under it. Done
                    // first: an acceptance whose key does not open is a forgery, and changes nothing.
                    LinkProtector? hostLink = null;
                    if (ProtectLinks)
                    {
                        byte[]? key = null;
                        if (joinAccepted.KeyIsSealed)
                        {
                            byte[]? passwordKeyHere = challengedPasswordKey, nonceHere = challengeNonce;
                            if (passwordKeyHere == null || nonceHere == null
                                || !JoinCredentials.TryOpen(JoinCredentials.WrapKey(passwordKeyHere, nonceHere), joinAccepted.LinkKey,
                                    System.Text.Encoding.UTF8.GetBytes(LocalGamers[0].GamerId), out key))
                            {
                                logger?.LogWarning("Ignored a join acceptance whose key does not open");
                                return;
                            }
                        }
                        else
                        {
                            key = joinAccepted.LinkKey;
                        }

                        if (key == null || key.Length != JoinCredentials.LinkKeyLength)
                        {
                            logger?.LogWarning("Ignored a join acceptance without a usable key");
                            return;
                        }
                        hostLink = new LinkProtector(key, weAreTheHost: false);
                    }
                    
                    var existingHost = gamers.FirstOrDefault(g => g.IsHost);
                    if (existingHost != null && existingHost.GamerId != joinAccepted.HostGamerId)
                    {
                        // Remove synthetic host
                        RemoveGamer(existingHost);
                        existingHost = null;
                    }

                    var host = existingHost ?? new NetworkGamer(this, joinAccepted.HostGamerId, isLocal: false, isHost: true, gamertag: joinAccepted.HostGamertag);
                    host.AssignId(joinAccepted.HostId);
                    foreach (var mine in LocalGamers)
                        mine.AssignId(joinAccepted.YourId);
                    if (existingHost == null)
                        AddGamer(host);
                    RegisterGamerEndpoint(host, e.RemotePeer);
                    if (hostLink != null)
                    {
                        lock (securityLock)
                        {
                            if (linkProtectors.TryGetValue(host.GamerId, out var previous))
                                previous.Dispose();
                            linkProtectors[host.GamerId] = hostLink;
                        }
                    }

                    foreach (var entry in joinAccepted.Others)
                        AddPeer(entry.Id, entry.GamerId, entry.Gamertag);
                    
                    // Transition to Lobby state when join is accepted
                    sessionState = NetworkSessionState.Lobby;
                    logger?.LogInfo("Successfully joined session, now in Lobby state");
                }
            }
            else if (e.Message is PasswordChallengeMessage challenge)
            {
                // The host wants proof we know the session password. Only the host we asked may ask.
                if (IsHost || sessionState != NetworkSessionState.Joining || (JoinTargetPeer.IsValid && e.RemotePeer != JoinTargetPeer))
                    return;
                if (challenge.Salt?.Length != JoinCredentials.SaltLength || challenge.Nonce?.Length != JoinCredentials.NonceLength)
                    return;

                if (string.IsNullOrEmpty(JoinPassword))
                {
                    joinRejectedError = NetworkSessionJoinError.PasswordRequired;
                    joinRejectedReason = "The session needs a password";        // written last: readers check this one
                    return;
                }

                var local = LocalGamers[0];
                byte[] key = JoinCredentials.DeriveKey(JoinPassword, challenge.Salt);
                challengedPasswordKey = key;
                challengeNonce = challenge.Nonce;

                var answer = new PacketWriter();
                new JoinRequestMessage
                {
                    GamerId = local.GamerId,
                    Gamertag = local.Gamertag,
                    ProtocolVersion = JoinRequestMessage.CURRENT_PROTOCOL_VERSION,
                    Proof = JoinCredentials.Proof(key, local.GamerId, challenge.Nonce)
                }.Serialize(answer);
                SendTo(e.RemotePeer, answer.GetData());
            }
            else if (e.Message is JoinRejectedMessage joinRejected)
            {
                // Handle join rejection
                logger?.LogError($"Join rejected: {joinRejected.Reason} (Error: {joinRejected.ErrorCode})");

                // Session state remains in Joining; JoinSessionAsync notices the rejection and
                // fails with the host's reason instead of waiting for a timeout
                if (sessionState == NetworkSessionState.Joining && (!JoinTargetPeer.IsValid || e.RemotePeer == JoinTargetPeer))
                {
                    joinRejectedError = joinRejected.ErrorCode;
                    joinRejectedReason = joinRejected.Reason;       // written last: readers check this one
                }
            }
            else if (e.Message is ReadinessUpdateMessage readiness)
            {
                // A client may only say it is ready itself; the host may say it of anyone (it relays them).
                var readinessSender = GamerAt(e.RemotePeer);
                bool allowed = IsHost
                    ? readinessSender != null && readinessSender.GamerId == readiness.GamerId
                    : IsFromHost(e.RemotePeer);
                if (!allowed)
                {
                    logger?.LogWarning($"Ignored a readiness update for {readiness.GamerId} from {e.RemotePeer}");
                    return;
                }

                // Apply update and, if host, rebroadcast to others
                ApplyReadinessUpdate(readiness);
                if (IsHost)
                {
                    var writer = new PacketWriter();
                    readiness.Serialize(writer);

                    // Determine sender gamer from endpoint mapping (if available)
                    NetworkGamer? sourceGamer = null;
                    lock (lockObject)
                    {
                        if (e.RemotePeer.IsValid)
                            sourceGamer = gamers.FirstOrDefault(g => gamerPeers.TryGetValue(g.GamerId, out var ep) && ep == e.RemotePeer);
                    }
                    SendMessageToAll(writer, SendDataOptions.Reliable, sourceGamer);
                }
            }
            else if (e.Message is HeartbeatMessage heartbeat)
            {
                // A heartbeat keeps its sender alive, so it must be the sender's own: not a stranger's, and
                // not one claiming to be somebody else.
                if (GamerAt(e.RemotePeer)?.GamerId == heartbeat.GamerId)
                    connectionMonitor?.OnHeartbeatReceived(heartbeat.GamerId, heartbeat);
            }
            else if (e.Message is HeartbeatReplyMessage heartbeatReply)
            {
                if (GamerAt(e.RemotePeer)?.GamerId == heartbeatReply.GamerId)
                {
                    // Handle heartbeat reply for RTT calculation
                    connectionMonitor?.OnHeartbeatReplyReceived(heartbeatReply.GamerId, heartbeatReply);

                    // Update diagnostics
                    var rtt = ConnectionHealthMonitor.RoundtripSince(heartbeatReply.RequestTimestamp);
                    if (rtt.HasValue)
                        diagnostics?.RecordRtt(rtt.Value);
                }
            }
            else if (e.Message is GamerJoinedMessage gamerJoined)
            {
                // the host tells us about a gamer who joined after us
                if (!IsHost && IsFromHost(e.RemotePeer))
                    AddPeer(gamerJoined.Id, gamerJoined.GamerId, gamerJoined.Gamertag);
            }
            else if (e.Message is GamerLeavingMessage leaveMessage)
            {
                // Handle graceful leave - immediate gamer removal
                logger?.LogInfo($"Received leave notification from gamer {leaveMessage.GamerId}: {leaveMessage.Reason}");
                
                NetworkGamer? leavingGamer = null;
                lock (lockObject)
                {
                    leavingGamer = gamers.FirstOrDefault(g => g.GamerId == leaveMessage.GamerId);
                }
                
                // Only a gamer may announce its own departure (to the host), or the host a gamer's (to the
                // clients): nobody can remove somebody else
                bool authorised = leavingGamer != null && !leavingGamer.IsLocal &&
                    (IsHost ? PeerOf(leavingGamer) == e.RemotePeer : IsFromHost(e.RemotePeer));

                if (leavingGamer != null && !authorised)
                {
                    logger?.LogWarning($"Ignored a leave notice for {leavingGamer.Gamertag} from {e.RemotePeer}");
                }
                else if (leavingGamer != null)
                {
                    logger?.LogInfo($"Removing {leavingGamer.Gamertag} from session (graceful leave)");
                    // EvictGamer also ends the session on a client whose host is the one leaving
                    EvictGamer(leavingGamer);
                }
                else
                {
                    logger?.LogWarning($"Received leave notification for unknown gamer {leaveMessage.GamerId}");
                }
            }
            else if (e.Message is RemovedFromSessionMessage)
            {
                if (!IsHost && IsFromHost(e.RemotePeer))
                {
                    logger?.LogWarning("The host removed this machine from the session");
                    OnSessionEnded(NetworkSessionEndReason.RemovedByHost);
                }
            }
            else if (e.Message is SessionStateMessage stateMessage)
            {
                // Handle session state synchronization from host. Only the host decides the
                // state; a forged "the game has started" from anybody else is ignored.
                if (!IsHost && IsFromHost(e.RemotePeer))
                {
                    logger?.LogInfo($"Received session state update: {stateMessage.NewState} - {stateMessage.Reason}");
                    
                    // Update local session state to match host
                    var previousState = sessionState;
                    sessionState = stateMessage.NewState;
                    
                    // Raise appropriate events based on state transition
                    if (previousState == NetworkSessionState.Lobby && stateMessage.NewState == NetworkSessionState.Playing)
                    {
                        OnGameStarted();
                    }
                    else if (previousState == NetworkSessionState.Playing && stateMessage.NewState == NetworkSessionState.Lobby)
                    {
                        OnGameEnded();
                    }
                    
                    logger?.LogInfo($"Session state changed from {previousState} to {sessionState}");
                }
            }

            // Raise the MessageReceived event
            Raise(() => MessageReceived?.Invoke(this, e));
        }

        private void OnGameStarted()
        {
            Raise(() => GameStarted?.Invoke(this, new GameStartedEventArgs()));
        }

        private void OnGameEnded()
        {
            Raise(() => GameEnded?.Invoke(this, new GameEndedEventArgs()));
        }

        private void OnGamerJoined(NetworkGamer gamer)
        {
            Raise(() => GamerJoined?.Invoke(this, new GamerJoinedEventArgs(gamer)));
        }

        private void OnGamerLeft(NetworkGamer gamer)
        {
            Raise(() => GamerLeft?.Invoke(this, new GamerLeftEventArgs(gamer)));
        }

        // The session ends once: whichever reason gets here first is the one reported.
        // A session the caller disposes raises it on their own thread, so it is never queued.
        private void OnSessionEnded(NetworkSessionEndReason reason, bool callerThread = false)
        {
            sessionState = NetworkSessionState.Ended;
            if (Interlocked.Exchange(ref sessionEndedRaised, 1) != 0)
                return;

            void Notify() => SessionEnded?.Invoke(this, new NetworkSessionEndedEventArgs(reason));
            if (callerThread)
                Notify();
            else
                Raise(Notify);
        }

        // why we are going, for the goodbye that disposing sends
        private string? leaveReason;

        /// <summary>
        /// Tells every other machine this gamer is going, so they need not wait for a timeout to find out. One
        /// datagram each, outside the reliable channel (which is going away); if one is lost the timeout still
        /// catches it. Nothing is sent for a session that has already ended or never used the network.
        /// </summary>
        private void SayGoodbye()
        {
            if (sessionState == NetworkSessionState.Ended || sessionType == NetworkSessionType.Local)
                return;

            var localGamer = LocalGamers.FirstOrDefault();
            if (localGamer == null || networkTransport == null || !networkTransport.IsBound)
                return;

            var writer = new PacketWriter();
            new GamerLeavingMessage { GamerId = localGamer.GamerId, Reason = leaveReason ?? "Session disposed" }.Serialize(writer);
            byte[] data = writer.GetData();

            string[] recipients;
            lock (lockObject)
                recipients = gamers.Where(g => !g.IsLocal && gamerPeers.ContainsKey(g.GamerId)).Select(g => g.GamerId).ToArray();

            foreach (string gamerId in recipients)
            {
                try { SendRawToGamer(gamerId, data, immediate: true); }
                catch (Exception ex) { logger?.LogError($"Failed to send leave notification to {gamerId}", ex); }
            }
        }

        /// <summary>
        /// Gracefully leaves the session with immediate notification to all gamers.
        /// Sends GamerLeavingMessage to all remote gamers before disposing.
        /// </summary>
        /// <param name="reason">Optional reason for leaving (e.g., "User quit").</param>
        public void Leave(string reason = "User left session")
        {
            if (disposed)
                return;

            logger?.LogInfo($"Leaving session: {reason}");
            leaveReason = reason;

            // disposing says goodbye, with this reason
            Dispose();
        }

        /// <summary>
        /// Disposes the network session.
        /// </summary>
        public void Dispose()
        {
            GC.SuppressFinalize(this);
            if (!disposed)
            {
                // tell the others while the transport still works: they would otherwise wait out a timeout
                try { SayGoodbye(); } catch { /* best effort */ }

                disposed = true; // Set BEFORE cleanup to prevent re-entry
                
                try { cancellationTokenSource?.Cancel(); } catch { /* Already disposed */ }
                
                // Stop connection monitoring
                connectionMonitor?.StopMonitoring();
                StopReliableChannels();
                
                // Dispose transport first to unblock ReceiveAsync
                networkTransport?.Dispose();
                try { backendMembership?.Dispose(); } catch { /* the back-end's lobby is best effort */ }
                
                try { receiveTask?.Wait(1000); } catch { /* ignore */ }
                
                try { cancellationTokenSource?.Dispose(); } catch { /* Already disposed */ }
                
                // Raise SessionEnded event (may cause re-entrant Dispose call, now safe)
                OnSessionEnded(NetworkSessionEndReason.ClientSignedOut, callerThread: true);
            }
        }

        /// <summary>Ends the session as <see cref="Dispose()"/> does, but waits for an asynchronous transport to dispose asynchronously.</summary>
        public async ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            if (!disposed)
            {
                try { SayGoodbye(); } catch { /* best effort */ }

                disposed = true; // Set BEFORE cleanup to prevent re-entry
                
                try { cancellationTokenSource?.Cancel(); } catch { /* Already disposed */ }
                
                // Stop connection monitoring
                connectionMonitor?.StopMonitoring();
                StopReliableChannels();
                
                // Dispose transport first to unblock any pending ReceiveAsync
                if (networkTransport is IAsyncDisposable asyncTransport)
                    await asyncTransport.DisposeAsync().ConfigureAwait(false);
                else
                    networkTransport?.Dispose();
                try { backendMembership?.Dispose(); } catch { /* the back-end's lobby is best effort */ }
                    
                if (receiveTask != null)
                {
                    await Task.WhenAny(receiveTask, Task.Delay(1000)).ConfigureAwait(false);
                }
                
                try { cancellationTokenSource?.Dispose(); } catch { /* Already disposed */ }
                
                // Raise SessionEnded event (may cause re-entrant Dispose call, now safe)
                OnSessionEnded(NetworkSessionEndReason.ClientSignedOut, callerThread: true);
            }
        }

        internal byte[] SerializeSessionPropertiesBinary() => SerializePropertiesBinary(SessionProperties);

        internal static byte[] SerializePropertiesBinary(IEnumerable<KeyValuePair<string, object>> properties)
        {
            var list = properties.ToList();
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(list.Count);
                foreach (var kvp in list)
                {
                    writer.Write(kvp.Key);
                    // Write type info and value
                    if (kvp.Value is int i)
                    {
                        writer.Write((byte)1); // type marker
                        writer.Write(i);
                    }
                    else if (kvp.Value is bool b)
                    {
                        writer.Write((byte)2);
                        writer.Write(b);
                    }
                    else if (kvp.Value is string s)
                    {
                        writer.Write((byte)3);
                        writer.Write(s ?? "");
                    }
                    // Add more types as needed
                    else
                    {
                        writer.Write((byte)255); // unknown type
                        writer.Write(kvp.Value?.ToString() ?? "");
                    }
                }
                return ms.ToArray();
            }
        }

        internal void DeserializeSessionPropertiesBinary(byte[] data)
        {
            var parsed = DeserializeSessionPropertiesStatic(data);
            SessionProperties.Clear();
            foreach (var kvp in parsed)
                SessionProperties[kvp.Key] = kvp.Value;
        }

        internal static Dictionary<string, object> DeserializeSessionPropertiesStatic(byte[] data)
        {
            var result = new Dictionary<string, object>();
            if (data == null || data.Length < 4)
                return result;
            using (var ms = new MemoryStream(data))
            using (var reader = new BinaryReader(ms))
            {
                int count = reader.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    string key = reader.ReadString();
                    byte type = reader.ReadByte();
                    object? value = null;
                    switch (type)
                    {
                        case 1: value = reader.ReadInt32(); break;
                        case 2: value = reader.ReadBoolean(); break;
                        case 3: value = reader.ReadString(); break;
                        default: value = reader.ReadString(); break;
                    }
                    result[key] = value;
                }
            }
            return result;
        }

        private void BroadcastSessionProperties()
        {
            if (sessionType == NetworkSessionType.Local)
            {
                var writer = new PacketWriter();
                writer.Write("SessionPropertiesUpdate");
                writer.WriteLengthPrefixed(SerializeSessionPropertiesBinary());
                SendToAll(writer, SendDataOptions.Reliable);
            }
        }

        private void ProcessIncomingMessages()
        {
            foreach (var gamer in gamers)
            {
                while (gamer.IsDataAvailable)
                {
                    var reader = new PacketReader();
                    gamer.ReceiveData(reader, out var sender);

                    var messageType = reader.ReadString();
                    if (messageType == "SessionPropertiesUpdate")
                    {
                        var propertiesData = reader.ReadLengthPrefixedBytes();
                        DeserializeSessionPropertiesBinary(propertiesData);
                    }
                }
            }
        }
        internal void AcceptGamer(NetworkGamer gamer)
        {
            AddGamer(gamer);
        }

        internal void EvictGamer(NetworkGamer gamer, NetworkSessionEndReason hostGoneReason = NetworkSessionEndReason.HostEndedSession)
        {
            if (gamer == null)
            {
                return;
            }

            var wasHost = gamer.IsHost;
            var wasLocal = gamer.IsLocal;

            RemoveGamer(gamer);

            if (sessionState == NetworkSessionState.Ended)
            {
                return;
            }

            // Host migration is currently not implemented. If a non-local host is removed
            // (disconnect/timeout), non-host clients end the session deterministically.
            if (wasHost && !wasLocal && !IsHost)
            {
                if (AllowHostMigration)
                {
                    logger?.LogWarning("AllowHostMigration is enabled, but host migration is not implemented. Ending session with HostEndedSession.");
                }

                OnSessionEnded(hostGoneReason);
            }
        }

        internal void RemoveMachine(NetworkMachine machine)
        {
            if (!IsHost)
                throw new InvalidOperationException("Only the host can remove a machine from the session.");
            if (machine.IsLocal)
                throw new InvalidOperationException("The host cannot remove itself; leave the session instead.");

            var removed = new PacketWriter();
            new RemovedFromSessionMessage { Reason = "Removed by the host" }.Serialize(removed);
            byte[] notice = removed.GetData();

            foreach (NetworkGamer gamer in machine.Gamers.ToList())
            {
                // outside the channel, as a plain datagram, because the channel goes with the gamer.
                // A few copies, since nothing resends it.
                for (int i = 0; i < 3; i++)
                    SendRawToGamer(gamer.GamerId, notice);
                RemoveGamer(gamer);
            }
        }

        /// <summary>
        /// What a back-end advertising this session needs to tell the world.
        /// </summary>
        SessionAdvertisement ISessionAdvertiser.GetAdvertisement()
        {
            int count;
            string? hostName;
            lock (lockObject)
            {
                count = gamers.Count;
                hostName = gamers.FirstOrDefault(g => g.IsHost)?.Gamertag;
            }

            return new SessionAdvertisement
            {
                SessionId = sessionId,
                GameId = sessionGameId,
                SessionType = sessionType,
                HostGamertag = hostName,
                MaxGamers = maxGamers,
                PrivateGamerSlots = privateGamerSlots,
                CurrentGamerCount = count,
                Properties = new Dictionary<string, object>(SessionProperties),
                IsPasswordProtected = IsPasswordProtected,
                // a full session stops being advertised, as does one that has ended
                IsClosed = disposed || sessionState == NetworkSessionState.Ended || count >= maxGamers
            };
        }

        internal void StartConnectionMonitoring()
        {
            connectionMonitor?.StartMonitoring(this);
        }

        internal void DispatchIncomingMessage(MessageReceivedEventArgs e)
        {
            OnMessageReceived(e);
        }

        private void AddGamer(NetworkGamer gamer)
        {
            if (gamer == null) return;
            lock (lockObject)
            {
                gamers.Add(gamer);
                InvalidateGamerViews();
            }
            OnGamerJoined(gamer);
        }

        // The next free byte id: ids are not reused while the gamer holding one is in the session
        private byte nextGamerId;
        internal byte AllocateGamerId()
        {
            lock (lockObject)
            {
                for (int attempts = 0; attempts < 256; attempts++)
                {
                    byte candidate = nextGamerId++;
                    if (!gamers.Any(g => g.HasShortId && g.Id == candidate))
                        return candidate;
                }
                throw new InvalidOperationException("All 256 gamer ids are in use.");
            }
        }

        // One machine for all the local gamers, and one per remote gamer
        internal NetworkMachine MachineOf(NetworkGamer gamer)
        {
            lock (lockObject)
            {
                if (gamer.IsLocal)
                    return localMachine ??= new NetworkMachine(this, isLocal: true);
                if (!remoteMachines.TryGetValue(gamer.GamerId, out var machine))
                    remoteMachines[gamer.GamerId] = machine = new NetworkMachine(this, isLocal: false);
                return machine;
            }
        }

        private void RemoveGamer(NetworkGamer gamer)
        {
            if (gamer == null) return;
            lock (lockObject)
            {
                gamers.Remove(gamer);
                InvalidateGamerViews();
                gamerPeers.Remove(gamer.GamerId);
                remoteMachines.Remove(gamer.GamerId);
                DropLinkKey(gamer.GamerId);
            }
            lock (reliableLock)
                reliableChannels.Remove(gamer.GamerId);
            lock (notRespondingLock)
                notResponding.Remove(gamer.GamerId);
            // Notify connection monitor
            connectionMonitor?.OnGamerLeft(gamer);
            OnGamerLeft(gamer);

            // the other clients cannot see this gamer's connection drop, so the host tells them
            if (IsHost && !gamer.IsLocal && !disposed && sessionState != NetworkSessionState.Ended)
            {
                var notice = new PacketWriter();
                new GamerLeavingMessage { GamerId = gamer.GamerId, Reason = "Left the session" }.Serialize(notice);
                SendMessageToAll(notice, SendDataOptions.Reliable, gamer);
            }
        }

        /// <summary>
        /// Sends data to a specific gamer.
        /// </summary>
        internal void SendDataToGamer(NetworkGamer gamer, PacketWriter writer, SendDataOptions options)
        {
            if (gamer == null || writer == null) return;

            int length;
            var rented = writer.RentData(out length);
            try
            {
                SendDataToGamer(gamer, rented, length, options);
            }
            finally
            {
                PacketWriter.ReturnRentedData(rented);
            }
        }

        internal void SendDataToGamer(NetworkGamer gamer, byte[] data, SendDataOptions options)
        {
            SendDataToGamer(gamer, data, data?.Length ?? 0, options);
        }

        /// <summary>
        /// Sends game data (what the game passed to SendData) to a gamer. The framework never looks inside it.
        /// </summary>
        internal void SendDataToGamer(NetworkGamer gamer, byte[] data, int dataLength, SendDataOptions options)
        {
            SendPayload(gamer, PayloadKind.Application, data, dataLength, options);
        }

        /// <summary>
        /// Sends a serialized INetworkMessage (the framework's own messages, and registered custom ones) to a gamer.
        /// </summary>
        internal void SendMessageToGamer(NetworkGamer gamer, byte[] data, SendDataOptions options)
        {
            SendPayload(gamer, PayloadKind.Message, data, data?.Length ?? 0, options);
        }

        /// <summary>
        /// Sends a serialized INetworkMessage to every remote gamer except one.
        /// </summary>
        internal void SendMessageToAll(PacketWriter writer, SendDataOptions options, NetworkGamer? except)
        {
            ArgumentNullException.ThrowIfNull(writer);

            int length;
            byte[] data = writer.RentData(out length);
            try
            {
                NetworkGamer[] recipients;
                lock (lockObject)
                    recipients = gamers.Where(g => g != except && !g.IsLocal).ToArray();

                foreach (NetworkGamer gamer in recipients)
                    SendPayload(gamer, PayloadKind.Message, data, length, options);
            }
            finally
            {
                PacketWriter.ReturnRentedData(data);
            }
        }

        private PeerId? PeerOf(NetworkGamer gamer)
        {
            lock (lockObject)
                return gamerPeers.TryGetValue(gamer.GamerId, out var peer) ? peer : (PeerId?)null;
        }

        // a datagram as it is, outside any channel, to a peer
        private void SendTo(PeerId peer, byte[] data)
        {
            Transmit(peer, data);
        }

        // Every datagram leaves through here, so the simulated latency and loss apply to all of them.
        // (`immediate` is for the goodbye of a session that is going away: it must leave before the transport does)
        private void Transmit(PeerId peer, byte[] data, bool immediate = false) => Transmit(peer, data, data.Length, immediate);

        // only the first `length` bytes of `data` are the datagram: it may be a pooled buffer, which the caller reuses
        private void Transmit(PeerId peer, byte[] data, int length, bool immediate)
        {
            float loss = immediate ? 0 : simulatedPacketLoss;
            if (loss > 0 && Random.Shared.NextDouble() < loss)
                return;

            TimeSpan latency = immediate ? TimeSpan.Zero : simulatedLatency;
            // while anything is still waiting, new datagrams queue behind it even if the latency has since been lowered
            bool queued = delayedSends != null && delayedSends.Reader.TryPeek(out _);
            if (latency <= TimeSpan.Zero && (immediate || !queued))
            {
                networkTransport.Send(peer, data, length);
                return;
            }

            // the buffer may be reused by the caller once we return
            byte[] copy = data.AsSpan(0, length).ToArray();
            lock (delayedLock)
            {
                if (delayedSends == null)
                {
                    delayedSends = Channel.CreateUnbounded<(DateTime Due, PeerId Peer, byte[] Data)>(new UnboundedChannelOptions { SingleReader = true });
                    _ = Task.Run(() => PumpDelayedSendsAsync(delayedSends.Reader, networkTransport, cancellationTokenSource.Token));
                }
                delayedSends.Writer.TryWrite((DateTime.UtcNow + latency, peer, copy));
            }
        }

        // The delayed datagrams of this session, sent one by one in the order they were handed over: a fixed latency
        // delays everything by the same time and must not reorder it (separate timers would, and in-order data would
        // then be dropped as stale).
        private Channel<(DateTime Due, PeerId Peer, byte[] Data)>? delayedSends;
        private readonly object delayedLock = new();

        private async Task PumpDelayedSendsAsync(ChannelReader<(DateTime Due, PeerId Peer, byte[] Data)> reader, IPeerTransport transport, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (var item in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    TimeSpan wait = item.Due - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero)
                        await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                    if (disposed)
                        return;
                    try { transport.Send(item.Peer, item.Data, item.Data.Length); }
                    catch (Exception ex) { logger?.LogWarning($"A delayed datagram could not be sent: {ex.Message}"); }
                }
            }
            catch (OperationCanceledException)
            {
                // the session is going away
            }
        }

        private bool IsFromHost(PeerId endpoint)
        {
            if (!endpoint.IsValid)
                return false;
            NetworkGamer? host;
            lock (lockObject)
                host = gamers.FirstOrDefault(g => g.IsHost && !g.IsLocal);
            return host != null && PeerOf(host) == endpoint;
        }

        // the gamer a datagram came from, going by the address it came from, or null if nobody here has that address
        private NetworkGamer? GamerAt(PeerId peer)
        {
            if (!peer.IsValid)
                return null;
            lock (lockObject)
                return gamers.FirstOrDefault(g => !g.IsLocal && gamerPeers.TryGetValue(g.GamerId, out var p) && p == peer);
        }

        // --- link security (plan phase 6) ---

        // On by default. Only tests that feed raw channel datagrams to a session switch it off.
        internal bool ProtectLinks { get; set; } = true;

        // the first byte of the messages that may arrive unprotected: the handshake, before there is a key
        private static bool IsHandshakeType(byte first) => first == 2 || first == 3 || first == 6 || first == 13;

        private readonly Dictionary<string, LinkProtector> linkProtectors = new Dictionary<string, LinkProtector>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> linkKeys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly object securityLock = new object();

        // host: the password, as a salt and the key made from it; challenges issued; the nonce each gamer was admitted under
        private string? sessionPassword;
        private byte[]? passwordSalt;
        private byte[]? passwordKey;
        private readonly Dictionary<string, (byte[] Nonce, double IssuedAt)> pendingChallenges = new Dictionary<string, (byte[], double)>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> admissionNonces = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private const double ChallengeLifetimeSeconds = 30;
        private const int MaxPendingChallenges = 256;

        // joiner: the password it was given, and what a challenge turned it into
        internal string? JoinPassword { get; set; }
        private byte[]? challengedPasswordKey;
        private byte[]? challengeNonce;

        /// <summary>
        /// The password a joiner must give, or null for none. Only the host sets it, and it can change
        /// while the session runs (gamers already in stay in). It never crosses the network: joiners prove
        /// they know it, and are given a key for their link to the host under it.
        /// </summary>
        public string? Password
        {
            get { lock (securityLock) return sessionPassword; }
            set
            {
                if (!IsHost)
                    throw new InvalidOperationException("Only the host can set the session password.");
                lock (securityLock)
                {
                    sessionPassword = string.IsNullOrEmpty(value) ? null : value;
                    passwordSalt = sessionPassword == null ? null : JoinCredentials.RandomBytes(JoinCredentials.SaltLength);
                    passwordKey = sessionPassword == null || passwordSalt == null ? null : JoinCredentials.DeriveKey(sessionPassword, passwordSalt);
                    pendingChallenges.Clear();
                }
            }
        }

        /// <summary>Gets whether joiners must know a password.</summary>
        public bool IsPasswordProtected
        {
            get { lock (securityLock) return sessionPassword != null; }
        }

        private LinkProtector? ProtectorFor(string gamerId)
        {
            lock (securityLock)
                return linkProtectors.TryGetValue(gamerId, out var protector) ? protector : null;
        }

        // gives a gamer its link key; returns it so it can be handed over
        private byte[] CreateLinkKey(string gamerId)
        {
            var key = JoinCredentials.RandomBytes(JoinCredentials.LinkKeyLength);
            lock (securityLock)
            {
                linkProtectors.TryGetValue(gamerId, out var old);
                old?.Dispose();
                linkProtectors[gamerId] = new LinkProtector(key, weAreTheHost: true);
                linkKeys[gamerId] = key;
            }
            return key;
        }

        private byte[]? GetLinkKey(string gamerId)
        {
            lock (securityLock)
                return linkKeys.TryGetValue(gamerId, out var key) ? key : null;
        }

        // forgets a gamer's key, so nothing more is accepted on its link
        private void DropLinkKey(string gamerId)
        {
            lock (securityLock)
            {
                if (linkProtectors.TryGetValue(gamerId, out var protector))
                {
                    protector.Dispose();
                    linkProtectors.Remove(gamerId);
                }
                linkKeys.Remove(gamerId);
                admissionNonces.Remove(gamerId);
            }
        }

        private byte[]? TakeChallenge(string peerKey)
        {
            lock (securityLock)
            {
                if (!pendingChallenges.TryGetValue(peerKey, out var issued))
                    return null;
                pendingChallenges.Remove(peerKey);
                return ReliableNow - issued.IssuedAt <= ChallengeLifetimeSeconds ? issued.Nonce : null;
            }
        }

        private void StoreChallenge(string peerKey, byte[] nonce)
        {
            lock (securityLock)
            {
                if (pendingChallenges.Count >= MaxPendingChallenges)
                {
                    // the oldest half: a flood of made-up addresses cannot grow this without limit
                    foreach (var old in pendingChallenges.OrderBy(c => c.Value.IssuedAt).Take(MaxPendingChallenges / 2).Select(c => c.Key).ToList())
                        pendingChallenges.Remove(old);
                }
                pendingChallenges[peerKey] = (nonce, ReliableNow);
            }
        }

        // a join request is answered by a bigger message, so unanswered floods matter: 5 at once per address
        // then one a second (a real client retries three times in about a second), 30 a second overall
        private readonly RateLimiter joinRateLimitPerPeer = new RateLimiter(burst: 5, perSecond: 1);
        private readonly RateLimiter joinRateLimitOverall = new RateLimiter(burst: 30, perSecond: 30, maxKeys: 1);

        // the address a joiner sent its join request to: the only one that may answer it
        internal PeerId JoinTargetPeer { get; set; }

        // a gamer the host told us about: not directly connected, reached through the host
        private void AddPeer(byte id, string gamerId, string gamertag)
        {
            NetworkGamer peer;
            lock (lockObject)
            {
                var existing = gamers.FirstOrDefault(g => g.GamerId == gamerId);
                if (existing != null)
                {
                    existing.AssignId(id);
                    return;
                }
                peer = new NetworkGamer(this, gamerId, isLocal: false, isHost: false, gamertag: gamertag);
                peer.AssignId(id);
                gamers.Add(peer);
                InvalidateGamerViews();
            }
            OnGamerJoined(peer);
        }

        // The payload starts with its kind, so game data and framework messages can never be mistaken
        // for each other, whatever the first byte of the game data is.
        private void SendPayload(NetworkGamer gamer, byte kind, byte[] data, int dataLength, SendDataOptions options)
        {
            if (gamer == null || data == null) return;

            // A gamer we have no address for is another client, only reachable through the host. Game data
            // is passed on by the host; the framework's own messages are only ever sent to a direct peer.
            if (!IsHost && !gamer.IsLocal && PeerOf(gamer) == null)
            {
                NetworkGamer? host = FindRemoteHost();

                if (kind == PayloadKind.Application && host != null)
                {
                    Span<byte> relay = stackalloc byte[3];
                    relay[0] = PayloadKind.Relay;
                    relay[1] = (byte)options;
                    relay[2] = gamer.Id;
                    SendFramed(host, relay, data, 0, dataLength, options);
                }
                return;
            }

            Span<byte> header = stackalloc byte[1];
            header[0] = kind;
            SendFramed(gamer, header, data, 0, dataLength, options);
        }

        private NetworkGamer? FindRemoteHost()
        {
            GamerCollection all = AllGamers;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].IsHost && !all[i].IsLocal)
                    return all[i];
            }
            return null;
        }

        // Sends `prefix` then the first `dataLength` bytes of `data` as one payload. UDP gives no delivery guarantees, so it
        // goes through the gamer's channel, which resends reliable data until it is acknowledged and delivers it once and
        // in order. Unreliable and in-order data is put together in a pooled buffer; reliable data has to be kept for
        // resending, so it gets an array of its own.
        private void SendFramed(NetworkGamer gamer, ReadOnlySpan<byte> prefix, byte[] data, int dataOffset, int dataLength, SendDataOptions options)
        {
            ReliableChannel channel = GetReliableChannel(gamer);
            if ((options & SendDataOptions.Reliable) != 0)
            {
                byte[] payload = new byte[prefix.Length + dataLength];
                prefix.CopyTo(payload);
                Buffer.BlockCopy(data, dataOffset, payload, prefix.Length, dataLength);
                channel.SendReliable(payload, payload.Length, ReliableNow);
            }
            else if ((options & SendDataOptions.InOrder) != 0)
                channel.SendSequenced(prefix, data, dataOffset, dataLength);
            else
                channel.SendUnreliable(prefix, data, dataOffset, dataLength);
        }

        // sends a datagram as it is, to the endpoint of the gamer with this id
        private void SendRawToGamer(string gamerId, byte[] data, bool immediate = false) =>
            SendRawToGamer(gamerId, data, data.Length, immediate);

        // The first `length` bytes of `data` are the datagram (`data` may be a pooled buffer). It is protected into a
        // pooled buffer of its own, so sending allocates nothing.
        private void SendRawToGamer(string gamerId, byte[] data, int length, bool immediate = false)
        {
            PeerId endpoint;
            lock (lockObject)
            {
                if (!gamerPeers.TryGetValue(gamerId, out endpoint))
                    return;
            }

            byte[]? frame = null;
            try
            {
                int sentLength = length;
                if (ProtectLinks)
                {
                    var protector = ProtectorFor(gamerId);
                    if (protector == null)
                    {
                        logger?.LogWarning($"Not sending to {gamerId}: there is no link key for them yet");
                        return;
                    }
                    frame = ArrayPool<byte>.Shared.Rent(LinkProtector.Overhead + length);
                    sentLength = protector.Protect(data, length, frame);
                    data = frame;
                }

                Transmit(endpoint, data, sentLength, immediate);
                // Record sent packet in diagnostics
                diagnostics?.RecordPacketSent(sentLength);
            }
            catch (Exception ex)
            {
                // Use logger
                logger?.LogError($"Failed to send data to gamer {gamerId}: {ex.Message}", ex);
            }
            finally
            {
                if (frame != null)
                    ArrayPool<byte>.Shared.Return(frame);
            }
        }

        private double ReliableNow => reliableClock.Elapsed.TotalSeconds;

        private ReliableChannel GetReliableChannel(NetworkGamer gamer)
        {
            lock (reliableLock)
            {
                // the lambdas that wire up a new channel are in CreateReliableChannel: if they were here, the compiler
                // would build the closure they share at the top of every call, once per datagram sent or received
                return reliableChannels.TryGetValue(gamer.GamerId, out ReliableChannel? channel) ? channel : CreateReliableChannel(gamer);
            }
        }

        // call with reliableLock held
        private ReliableChannel CreateReliableChannel(NetworkGamer gamer)
        {
            string id = gamer.GamerId;
            var channel = new ReliableChannel((buffer, length) => SendRawToGamer(id, buffer, length));
            channel.Faulted += reason => OnChannelFaulted(id, reason);
            channel.RoundtripMeasured += seconds => gamer.UpdateRoundtripTime(TimeSpan.FromSeconds(seconds));
            reliableChannels[id] = channel;

            // resends and acknowledgements need a clock; start it with the first channel
            if (reliableTimer == null && !disposed)
                reliableTimer = new Timer(_ => TickReliableChannels(), null,
                    ReliableTickMilliseconds, ReliableTickMilliseconds);
            return channel;
        }

        // the channel gave up on a gamer (stopped acknowledging, or broke the protocol): it is as good as gone
        private void OnChannelFaulted(string gamerId, string reason)
        {
            NetworkGamer? gamer;
            lock (lockObject)
                gamer = gamers.FirstOrDefault(g => g.GamerId == gamerId);

            if (gamer == null || disposed)
                return;

            logger?.LogWarning($"Removing {gamer.Gamertag}: {reason}");
            EvictGamer(gamer, NetworkSessionEndReason.Disconnected);
        }

        private void TickReliableChannels()
        {
            if (disposed)
                return;

            ReliableChannel[] channels;
            lock (reliableLock)
                channels = reliableChannels.Values.ToArray();

            double now = ReliableNow;
            foreach (ReliableChannel channel in channels)
            {
                try { channel.Update(now); }
                catch (Exception ex) { logger?.LogError($"Reliable channel update failed: {ex.Message}", ex); }
            }
        }

        private void StopReliableChannels()
        {
            lock (reliableLock)
            {
                reliableTimer?.Dispose();
                reliableTimer = null;
                reliableChannels.Clear();
            }

            lock (securityLock)
            {
                foreach (var protector in linkProtectors.Values)
                    protector.Dispose();
                linkProtectors.Clear();
                linkKeys.Clear();
            }
        }

        /// <summary>
        /// How long the oldest reliable data sent to a gamer has been waiting to be acknowledged
        /// (zero when nothing is waiting). A large value means the gamer has stopped answering.
        /// </summary>
        internal TimeSpan GetUnacknowledgedAge(NetworkGamer gamer)
        {
            lock (reliableLock)
            {
                return reliableChannels.TryGetValue(gamer.GamerId, out ReliableChannel? channel)
                    ? TimeSpan.FromSeconds(channel.OldestUnackedAge(ReliableNow))
                    : TimeSpan.Zero;
            }
        }

        /// <summary>
        /// Internally associates a remote gamer with an endpoint (used by SystemLink join/handshake).
        /// </summary>
        internal void RegisterGamerEndpoint(NetworkGamer gamer, PeerId endpoint)
        {
            if (gamer == null || !endpoint.IsValid) return;
            lock (lockObject)
            {
                gamerPeers[gamer.GamerId] = endpoint;
            }
        }

        /// <summary>
        /// Handles one datagram from the network: unwraps the reliable channel it belongs to, then
        /// treats what comes out as a framework message or as game data, according to its kind.
        /// </summary>
        internal void ProcessIncomingDatagram(byte[] data, PeerId senderEndpoint)
        {
            if (data == null)
                return;
            ProcessIncomingDatagram(data, data.Length, senderEndpoint);
        }

        /// <summary>
        /// The same for the first <paramref name="length"/> bytes of <paramref name="data"/>, which the caller reuses
        /// for the next datagram: nothing here may keep it past the call.
        /// </summary>
        internal void ProcessIncomingDatagram(byte[] data, int length, PeerId senderEndpoint)
        {
            if (data == null || length <= 0)
                return;

            byte[]? scratch = null;
            try
            {
                ProcessIncomingDatagramCore(data, length, senderEndpoint, ref scratch);
            }
            finally
            {
                if (scratch != null)
                    unprotectScratch = scratch;   // for the next datagram
            }
        }

        // where a protected datagram is unprotected: taken for the datagram and given back after it, so a second caller at
        // the same time (a test) makes its own, and the receive loop makes none
        private byte[]? unprotectScratch;

        private void ProcessIncomingDatagramCore(byte[] data, int length, PeerId senderEndpoint, ref byte[]? scratch)
        {

            // Identify sender by endpoint mapping
            NetworkGamer? senderGamer = null;
            lock (lockObject)
            {
                GamerCollection all = AllGamers;   // a snapshot, so this walk allocates nothing
                for (int i = 0; i < all.Count; i++)
                {
                    if (gamerPeers.TryGetValue(all[i].GamerId, out PeerId ep) && ep == senderEndpoint)
                    {
                        senderGamer = all[i];
                        break;
                    }
                }
            }

            if (ProtectLinks)
            {
                if (data[0] == LinkProtector.FrameType)
                {
                    // protected: only a gamer we gave a key to can have sent it, and only with that key
                    var protector = senderGamer == null ? null : ProtectorFor(senderGamer.GamerId);
                    scratch ??= Interlocked.Exchange(ref unprotectScratch, null) ?? new byte[MaxDatagramSize];
                    if (protector == null || !protector.TryUnprotect(data, length, scratch))
                    {
                        diagnostics?.RecordPacketRejected();
                        return;
                    }
                    length -= LinkProtector.Overhead;
                    data = scratch;
                    if (length == 0)
                        return;
                }
                else if (!IsHandshakeType(data[0]))
                {
                    // everything but the handshake must be protected: this is a forgery, or an old peer
                    diagnostics?.RecordPacketRejected();
                    return;
                }
            }

            // anything from a gamer shows they are still connected
            if (senderGamer != null)
                connectionMonitor?.OnPeerActivity(senderGamer.GamerId);

            if (senderGamer != null && ReliableChannel.IsChannelByte(data[0]))
            {
                GetReliableChannel(senderGamer).Receive(data, length, ReliableNow, (Session: this, Endpoint: senderEndpoint, Gamer: senderGamer),
                    DeliverPayload);
            }
            else
            {
                // the handshake (join request, acceptance, rejection) and the leave notice are sent
                // as they are, outside the channel: a registered message and nothing else
                ProcessMessage(length == data.Length ? data : data.AsSpan(0, length).ToArray(), 0, senderEndpoint);
            }
        }

        // made once: a lambda that captures nothing is cached, so receiving a datagram builds no delegate
        private static readonly ReliableChannel.PayloadHandler<(NetworkSession Session, PeerId Endpoint, NetworkGamer Gamer)> DeliverPayload =
            static (buffer, offset, length, from) => from.Session.ProcessPayload(buffer, offset, length, from.Endpoint, from.Gamer);

        // `buffer` holds the payload from `offset` for `length` bytes, and may be the receive buffer: nothing here keeps
        // it past the call, so whatever is kept is copied
        private void ProcessPayload(byte[] buffer, int offset, int length, PeerId senderEndpoint, NetworkGamer senderGamer)
        {
            if (length == 0)
                return;

            switch (buffer[offset])
            {
                case PayloadKind.Application:
                    // game data, handed to the game as it was sent. Enqueue for all local gamers
                    // so they can receive it via ReceiveData()
                    RaiseDataCopy(buffer, offset + 1, length - 1, senderGamer);
                    break;

                case PayloadKind.Message:
                    // a framework message is read from an array of its own (these are not the per-frame traffic)
                    ProcessMessage(offset == 0 && length == buffer.Length ? buffer : buffer.AsSpan(offset, length).ToArray(), 1, senderEndpoint);
                    break;

                case PayloadKind.Relay:
                    // a client asks us, the host, to pass data on to another client
                    if (IsHost && length >= 3)
                        RelayToGamer(senderGamer, (SendDataOptions)buffer[offset + 1], buffer[offset + 2], buffer, offset + 3, length - 3);
                    break;

                case PayloadKind.Forwarded:
                    // the host passes on data from another client
                    if (!IsHost && senderGamer != null && senderGamer.IsHost && length >= 2)
                    {
                        NetworkGamer? from;
                        lock (lockObject)
                            from = FindGamerByShortId(buffer[offset + 1], remoteOnly: true);
                        if (from == null)
                            break;
                        RaiseDataCopy(buffer, offset + 2, length - 2, from);
                    }
                    break;

                default:
                    logger?.LogWarning($"Dropped a packet of unknown kind 0x{buffer[offset]:X2} from {senderGamer?.Gamertag}");
                    break;
            }
        }

        // the gamer with this short id, found without allocating (a closure per lookup would be one per relayed datagram)
        private NetworkGamer? FindGamerByShortId(byte id, bool remoteOnly)
        {
            GamerCollection all = AllGamers;
            for (int i = 0; i < all.Count; i++)
            {
                NetworkGamer g = all[i];
                if (g.HasShortId && g.Id == id && !(remoteOnly && g.IsLocal))
                    return g;
            }
            return null;
        }

        // The host passes a client's game data (the `length` bytes of `payload` from `offset`) on to its target: to a client
        // as Forwarded, or to the host's own gamer
        private void RelayToGamer(NetworkGamer from, SendDataOptions options, byte targetId, byte[] payload, int offset, int length)
        {
            if (from == null || from.IsLocal)
                return;

            NetworkGamer? target;
            lock (lockObject)
                target = FindGamerByShortId(targetId, remoteOnly: false);
            if (target == null || target == from)
                return;

            if (target.IsLocal)
            {
                RaiseDataCopy(payload, offset, length, from, (LocalNetworkGamer)target);
                return;
            }

            Span<byte> forwarded = stackalloc byte[2];
            forwarded[0] = PayloadKind.Forwarded;
            forwarded[1] = from.Id;
            SendFramed(target, forwarded, payload, offset, length, options);
        }

        // a registered message starting at offset: the first byte is its type id and it must use up every byte
        private void ProcessMessage(byte[] data, int offset, PeerId senderEndpoint)
        {
            if (data.Length <= offset)
                return;

            var message = NetworkMessageRegistry.CreateMessage(data[offset]);
            if (message == null)
            {
                logger?.LogWarning($"Dropped a message of unknown type {data[offset]} from {senderEndpoint}");
                return;
            }

            try
            {
                var reader = new PacketReader(data);
                reader.Position = offset + 1;
                message.Deserialize(reader);
                if (reader.BytesRemaining != 0)
                {
                    logger?.LogWarning($"Dropped a {message.GetType().Name} from {senderEndpoint}: {reader.BytesRemaining} unexpected bytes");
                    return;
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning($"Dropped a malformed {message.GetType().Name} from {senderEndpoint}: {ex.Message}");
                return;
            }

            OnMessageReceived(new MessageReceivedEventArgs(message, senderEndpoint));
        }

        // Modern async receive loop for SystemLink
        // a transport that keeps failing is as good as gone: this many failures in a row end the session
        private const int MaxConsecutiveReceiveFailures = 10;

        // the most a UDP datagram can carry
        private const int MaxDatagramSize = 65535;

        private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
        {
            int failures = 0;
            byte[] data = new byte[MaxDatagramSize];   // every datagram is received into this one buffer
            while (!cancellationToken.IsCancellationRequested)
            {
                int length;
                PeerId sender;
                try
                {
                    // Ensure the network transport is bound before receiving data
                    if (!networkTransport.IsBound)
                    {
                        networkTransport.Bind();
                    }

                    (length, sender) = await networkTransport.ReceiveAsync(data).ConfigureAwait(false);
                    failures = 0;
                }
                catch (ObjectDisposedException)
                {
                    // Session disposed - exit gracefully
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Cancellation token triggered - exit gracefully
                    break;
                }
                catch (System.Net.Sockets.SocketException sex) when (sex.SocketErrorCode == System.Net.Sockets.SocketError.OperationAborted)
                {
                    // Socket operation canceled during shutdown - exit gracefully
                    break;
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    logger?.LogError($"ReceiveLoop error: {ex.Message}", ex);
                    if (++failures >= MaxConsecutiveReceiveFailures)
                    {
                        logger?.LogError("The transport keeps failing: ending the session");
                        if (sessionState != NetworkSessionState.Ended)
                            OnSessionEnded(NetworkSessionEndReason.NetworkError);
                        break;
                    }

                    // back off, so a transport that fails at once does not become a busy loop
                    try { await Task.Delay(50 * failures, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                if (length == 0)
                    continue;

                try
                {
                    // Record received packet in diagnostics
                    diagnostics?.RecordPacketReceived(length);

                    ProcessIncomingDatagram(data, length, sender);
                }
                catch (Exception ex)
                {
                    // one bad datagram must not end the session
                    logger?.LogError($"Processing a datagram failed: {ex.Message}", ex);
                }
            }
        }
    }
}
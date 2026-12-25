using NUnit.Framework;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.Net;
using System.Collections.Generic;
using System;
using System.Net;
using System.Threading;
using System.Linq;
using System.Reflection;

namespace Microsoft.Xna.Framework.Net.Tests
{
    [TestFixture]
    public class NetworkSessionTests
    {
        private sealed class FakeNetworkTransport : IPeerTransport
        {
            private readonly Queue<(byte[] data, PeerId sender)> receiveQueue = new Queue<(byte[] data, PeerId sender)>();
            private readonly object gate = new object();

            public List<(byte[] data, int length, PeerId endpoint)> SentPackets { get; } = new List<(byte[] data, int length, PeerId endpoint)>();

            public bool IsBound { get; private set; }
            public PeerId LocalPeer => PeerId.None; // Not needed for tests

            public void Bind()
            {
                IsBound = true;
            }

            public void Send(PeerId peer, byte[] data, int length)
            {
                if (data == null) throw new ArgumentNullException(nameof(data));
                if (!peer.IsValid) throw new ArgumentException("No peer.", nameof(peer));
                if (length < 0 || length > data.Length) throw new ArgumentOutOfRangeException(nameof(length));

                var copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);
                lock (gate)
                {
                    SentPackets.Add((copy, length, peer));
                }
            }

            public Task<(byte[] Data, PeerId Sender)> ReceiveAsync()
            {
                lock (gate)
                {
                    if (receiveQueue.Count == 0)
                        return Task.FromResult((Array.Empty<byte>(), Peer(0)));

                    var next = receiveQueue.Dequeue();
                    return Task.FromResult((next.data, next.sender));
                }
            }

            public void EnqueueInbound(byte[] data, PeerId sender)
            {
                lock (gate)
                {
                    receiveQueue.Enqueue((data, sender));
                }
            }

            public void Dispose()
            {
            }
        }

        // a UDP peer on loopback: what the tests use for a remote machine
        private static PeerId Peer(int port) => UdpTransport.ToPeer(new IPEndPoint(IPAddress.Loopback, port));

        [Test]
        public async Task MessageReceived_EventIsFired_ThroughDispatch()
        {
            var session = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var tcs = new TaskCompletionSource<MessageReceivedEventArgs>();

            session.MessageReceived += (sender, args) =>
            {
                tcs.TrySetResult(args);
            };

            session.DispatchIncomingMessage(new MessageReceivedEventArgs(new HeartbeatMessage
            {
                GamerId = "remote",
                SequenceNumber = 1,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }, default));

            session.Update();
            var result = await tcs.Task;
            Assert.IsNotNull(result);
            Assert.IsInstanceOf<HeartbeatMessage>(result.Message);

            await session.DisposeAsync();
        }

        [Test]
        public async Task HostProcessesJoinRequest_AndSendsAcceptance()
        {
            var hostSession = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            hostSession.NetworkTransport = transport;
            hostSession.ProtectLinks = false;

            var joinRequest = new JoinRequestMessage
            {
                GamerId = "Player2",
                Gamertag = "PlayerTwo"
            };

            var remoteEndpoint = Peer(12345);
            hostSession.DispatchIncomingMessage(new MessageReceivedEventArgs(joinRequest, remoteEndpoint));

            Assert.IsTrue(hostSession.AllGamers.Any(g => g.Gamertag == "PlayerTwo"));
            Assert.That(transport.SentPackets.Count, Is.EqualTo(1));

            await hostSession.DisposeAsync();
        }

        // ---- not responding: a gamer who has gone quiet is reported once, and again when heard from ----

        static async Task<(NetworkSession host, NetworkGamer remote)> HostWithRemoteAsync()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            host.NetworkTransport = new FakeNetworkTransport();
            host.ProtectLinks = false;
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(
                new JoinRequestMessage { GamerId = "Player2", Gamertag = "PlayerTwo" }, Peer(12345)));
            host.Update();
            // events are raised as they happen, so that Update(), which runs the real check, does not mix in
            host.EventDispatchMode = EventDispatchMode.Immediate;
            return (host, host.RemoteGamers.Single());
        }

        [Test]
        public async Task NotResponding_DefaultsToFiveSeconds_AndRejectsZero()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());

            Assert.That(host.NotRespondingTimeout, Is.EqualTo(TimeSpan.FromSeconds(5)));
            Assert.Throws<ArgumentOutOfRangeException>(() => host.NotRespondingTimeout = TimeSpan.Zero);
            Assert.Throws<ArgumentOutOfRangeException>(() => host.NotRespondingTimeout = TimeSpan.FromSeconds(-1));

            host.NotRespondingTimeout = TimeSpan.FromSeconds(4);
            Assert.That(host.NotRespondingTimeout, Is.EqualTo(TimeSpan.FromSeconds(4)));

            await host.DisposeAsync();
        }

        [Test]
        public async Task TimeSinceLastHeard_IsZero_ForLocalGamersAndLocalSessions()
        {
            var (host, remote) = await HostWithRemoteAsync();

            Assert.That(host.LocalGamers[0].TimeSinceLastHeard, Is.EqualTo(TimeSpan.Zero));
            Assert.That(remote.TimeSinceLastHeard, Is.EqualTo(TimeSpan.Zero), "a Local session does not watch its connections");

            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerNotResponding_IsRaisedOnce_WhenSilentLongerThanTheTimeout()
        {
            var (host, remote) = await HostWithRemoteAsync();
            var quiet = new List<GamerNotRespondingEventArgs>();
            host.GamerNotResponding += (s, e) => quiet.Add(e);

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(4.9));
            Assert.That(quiet, Is.Empty, "within the 5 second timeout");

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(5.5));
            host.CheckResponsiveness(g => TimeSpan.FromSeconds(6.5));

            Assert.That(quiet.Count, Is.EqualTo(1), "raised once, not on every check");
            Assert.That(quiet[0].Gamer, Is.SameAs(remote));
            Assert.That(quiet[0].SilentFor, Is.EqualTo(TimeSpan.FromSeconds(5.5)));

            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerResponding_IsRaised_WhenAQuietGamerIsHeardAgain_ThenNotNotRespondingAgainUntilQuietAgain()
        {
            var (host, remote) = await HostWithRemoteAsync();
            int quiet = 0, back = 0;
            host.GamerNotResponding += (s, e) => quiet++;
            host.GamerResponding += (s, e) => { back++; Assert.That(e.Gamer, Is.SameAs(remote)); };

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(6));
            host.CheckResponsiveness(g => TimeSpan.FromSeconds(0.2));
            host.CheckResponsiveness(g => TimeSpan.FromSeconds(0.4));
            Assert.That((quiet, back), Is.EqualTo((1, 1)), "back is raised once, and only after a gamer was reported quiet");

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(7));
            Assert.That((quiet, back), Is.EqualTo((2, 1)), "a second silence is reported again");

            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerResponding_IsNotRaised_ForAGamerWhoNeverWentQuiet()
        {
            var (host, remote) = await HostWithRemoteAsync();
            int back = 0;
            host.GamerResponding += (s, e) => back++;

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(1));
            host.CheckResponsiveness(g => TimeSpan.FromSeconds(2));

            Assert.That(back, Is.EqualTo(0));

            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerNotResponding_UsesTheTimeoutThatWasSet()
        {
            var (host, remote) = await HostWithRemoteAsync();
            int quiet = 0;
            host.GamerNotResponding += (s, e) => quiet++;
            host.NotRespondingTimeout = TimeSpan.FromSeconds(2);

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(1.9));
            Assert.That(quiet, Is.EqualTo(0));
            host.CheckResponsiveness(g => TimeSpan.FromSeconds(2.1));
            Assert.That(quiet, Is.EqualTo(1));

            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerNotResponding_IsNotRaisedForALocalGamer()
        {
            var (host, remote) = await HostWithRemoteAsync();
            var who = new List<NetworkGamer>();
            host.GamerNotResponding += (s, e) => who.Add(e.Gamer);

            host.CheckResponsiveness(g => TimeSpan.FromSeconds(60));

            Assert.That(who, Is.EqualTo(new[] { remote }), "only the remote gamer is watched");

            await host.DisposeAsync();
        }

        static JoinRequestMessage JoinRequest(string id)
        {
            return new JoinRequestMessage { GamerId = id, Gamertag = "Player " + id };
        }

        static JoinRejectedMessage LastRejection(FakeNetworkTransport transport)
        {
            // parsed the way the session parses framework messages: type id, then the body
            var sent = transport.SentPackets.Last().data;
            var reader = new PacketReader(sent);
            var message = NetworkMessageRegistry.CreateMessage(reader.ReadByte());
            message.Deserialize(reader);
            return message as JoinRejectedMessage;
        }

        [Test]
        public async Task Host_RefusesNewPlayers_AfterStart_WhenJoinInProgressIsNotAllowed()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            host.NetworkTransport = transport;
            host.ProtectLinks = false;
            host.AllowJoinInProgress = false;
            host.StartGame();
            transport.SentPackets.Clear();

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("late"), Peer(12345)));

            Assert.IsFalse(host.AllGamers.Any(g => g.GamerId == "late"), "the latecomer must not be added");
            var rejection = LastRejection(transport);
            Assert.IsNotNull(rejection);
            Assert.That(rejection.ErrorCode, Is.EqualTo(NetworkSessionJoinError.SessionNotJoinable));

            await host.DisposeAsync();
        }

        [Test]
        public async Task Host_AcceptsNewPlayers_AfterStart_ByDefault()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            host.NetworkTransport = new FakeNetworkTransport();
            host.ProtectLinks = false;
            host.StartGame();

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("late"), Peer(12345)));

            Assert.IsTrue(host.AllGamers.Any(g => g.GamerId == "late"));
            await host.DisposeAsync();
        }

        [Test]
        public async Task Host_AcceptsNewPlayers_InTheLobby_EvenWhenJoinInProgressIsNotAllowed()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            host.NetworkTransport = new FakeNetworkTransport();
            host.ProtectLinks = false;
            host.AllowJoinInProgress = false;

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("early"), Peer(12345)));

            Assert.IsTrue(host.AllGamers.Any(g => g.GamerId == "early"));
            await host.DisposeAsync();
        }

        [Test]
        public async Task Host_StillAnswersARepeatedRequest_FromSomebodyAlreadyIn_AfterStart()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            host.NetworkTransport = transport;
            host.ProtectLinks = false;
            host.AllowJoinInProgress = false;
            var endpoint = Peer(12345);

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("early"), endpoint));
            host.StartGame();
            transport.SentPackets.Clear();
            int gamersBefore = host.AllGamers.Count;

            // the acceptance was lost, so the client asks again
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("early"), endpoint));

            Assert.That(host.AllGamers.Count, Is.EqualTo(gamersBefore), "no duplicate gamer");
            Assert.IsNull(LastRejection(transport), "it must be accepted again, not refused");
            await host.DisposeAsync();
        }

        [Test]
        public void Client_RemembersWhyTheHostRefusedIt_WhileJoining()
        {
            var client = new NetworkSession(NetworkSessionType.SystemLink, 4, 0, false, "session", new FakeNetworkTransport());
            client.sessionState = NetworkSessionState.Joining;

            client.DispatchIncomingMessage(new MessageReceivedEventArgs(new JoinRejectedMessage
            {
                ErrorCode = NetworkSessionJoinError.SessionNotJoinable,
                Reason = "The game has already started"
            }, default));

            Assert.That(client.joinRejectedReason, Is.EqualTo("The game has already started"));
            Assert.That(client.joinRejectedError, Is.EqualTo(NetworkSessionJoinError.SessionNotJoinable));
            client.Dispose();
        }

        // a host with one remote gamer ("p2") who has joined from the given endpoint
        private static async Task<(NetworkSession host, FakeNetworkTransport transport, NetworkGamer gamer, PeerId endpoint)> HostWithGamer()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            host.NetworkTransport = transport;
            host.ProtectLinks = false;
            var endpoint = Peer(12345);

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("p2"), endpoint));
            transport.SentPackets.Clear();

            host.Update();          // the join's own events are not what these tests are about
            return (host, transport, host.RemoteGamers.Single(g => g.GamerId == "p2"), endpoint);
        }

        [Test]
        public async Task ReliableData_IsSentOnTheReliableChannel()
        {
            var (host, transport, gamer, _) = await HostWithGamer();

            host.SendDataToGamer(gamer, new byte[] { 0x50, 1, 2 }, SendDataOptions.Reliable);

            Assert.That(transport.SentPackets.First().data, Is.EqualTo(new byte[] { ReliableChannel.ChannelReliable, 0, 0, PayloadKind.Application, 0x50, 1, 2 }));
            await host.DisposeAsync();
        }

        [Test]
        public async Task SendData_EmptiesThePacketWriter_SoAShorterPacketIsNotSentWithTheTailOfALongerOne()
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var local = host.LocalGamers[0];
            var writer = new PacketWriter();
            var buffer = new byte[64];

            writer.Write(new byte[] { 0x50, 1, 2, 3, 4, 5, 6, 7, 8 });
            local.SendData(writer, SendDataOptions.None, local);
            Assert.That(writer.Length, Is.Zero, "sending empties the writer, as in XNA");
            Assert.That(writer.Position, Is.Zero);
            Assert.That(local.ReceiveData(buffer, out _), Is.EqualTo(9));

            writer.Write(new byte[] { 0x50, 9 });
            local.SendData(writer, SendDataOptions.None, local);

            Assert.That(local.ReceiveData(buffer, out _), Is.EqualTo(2), "only the new bytes, not the tail of the longer packet");
            Assert.That(buffer.Take(2), Is.EqualTo(new byte[] { 0x50, 9 }));
            await host.DisposeAsync();
        }

        [Test]
        public async Task UnreliableData_IsSentOnTheUnreliableChannel()
        {
            var (host, transport, gamer, _) = await HostWithGamer();

            host.SendDataToGamer(gamer, new byte[] { 0x50, 1, 2 }, SendDataOptions.None);

            Assert.That(transport.SentPackets.Single().data, Is.EqualTo(new byte[] { ReliableChannel.ChannelUnreliable, PayloadKind.Application, 0x50, 1, 2 }));
            await host.DisposeAsync();
        }

        [Test]
        public async Task InOrderData_WithoutReliable_IsSentOnTheSequencedChannel()
        {
            var (host, transport, gamer, _) = await HostWithGamer();

            host.SendDataToGamer(gamer, new byte[] { 0x50, 1 }, SendDataOptions.InOrder);
            host.SendDataToGamer(gamer, new byte[] { 0x50, 2 }, SendDataOptions.ReliableInOrder);

            var sent = transport.SentPackets.Select(p => p.data).ToList();
            Assert.That(sent[0][0], Is.EqualTo(ReliableChannel.ChannelSequenced));
            Assert.That(sent[1][0], Is.EqualTo(ReliableChannel.ChannelReliable));
            Assert.That(host.LocalGamers[0].IsDataAvailable, Is.False);
            await host.DisposeAsync();
        }

        [Test]
        public async Task AGamerThatStopsAcknowledging_IsRemovedWhenTheSendQueueOverflows()
        {
            var (host, transport, gamer, _) = await HostWithGamer();
            var left = new List<NetworkGamer>();
            host.GamerLeft += (s, e) => left.Add((NetworkGamer)e.Gamer);

            for (int i = 0; i < ReliableChannel.SendWindow + ReliableChannel.MaxQueuedPackets + 10; i++)
                host.SendDataToGamer(gamer, new byte[] { 0x50 }, SendDataOptions.Reliable);

            host.Update();
            Assert.That(left.Count, Is.EqualTo(1));
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(0));
            await host.DisposeAsync();
        }

        [Test]
        public async Task ADataQueueNobodyReads_IsBoundedAndCountsWhatItDrops()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            var local = host.LocalGamers[0];

            for (int i = 0; i < NetworkGamer.MaxIncomingPackets + 5; i++)
                local.EnqueueIncomingPacket(new byte[] { (byte)i }, gamer);

            Assert.That(host.Diagnostics.PacketsDropped, Is.EqualTo(5));
            int count = 0;
            var buffer = new byte[4];
            while (local.IsDataAvailable)
            {
                local.ReceiveData(buffer, out _);
                count++;
            }
            Assert.That(count, Is.EqualTo(NetworkGamer.MaxIncomingPackets));
            await host.DisposeAsync();
        }

        [Test]
        public async Task ReceiveData_WithABufferThatIsTooSmall_ThrowsAndKeepsThePacket()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            var local = host.LocalGamers[0];
            local.EnqueueIncomingPacket(new byte[] { 1, 2, 3, 4, 5, 6 }, gamer);

            var ex = Assert.Throws<ArgumentException>(() => local.ReceiveData(new byte[4], out _));
            Assert.That(ex.Message, Does.Contain("6"));
            Assert.That(local.IsDataAvailable, Is.True, "the packet must still be there");

            var big = new byte[8];
            Assert.That(local.ReceiveData(big, out _), Is.EqualTo(6));
            Assert.That(big.Take(6), Is.EqualTo(new byte[] { 1, 2, 3, 4, 5, 6 }));
            await host.DisposeAsync();
        }

        [Test]
        public async Task ALeaveNotice_IsOnlyHonouredFromTheGamerItNamesOrTheHost()
        {
            var (host, transport, p2, p2Endpoint) = await HostWithGamer();
            var p3Endpoint = Peer(12346);
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("p3"), p3Endpoint));
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(2));

            // p2 claims p3 is leaving
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(new GamerLeavingMessage { GamerId = "p3", Reason = "spoofed" }, p2Endpoint));
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(2), "one gamer removed another");

            // p3 says it is leaving itself
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(new GamerLeavingMessage { GamerId = "p3", Reason = "bye" }, p3Endpoint));
            Assert.That(host.RemoteGamers.Select(g => g.GamerId), Is.EqualTo(new[] { "p2" }));
            await host.DisposeAsync();
        }

        [Test]
        public async Task TheHost_TellsEveryoneElse_WhenAGamerJoins()
        {
            var (host, transport, p2, p2Endpoint) = await HostWithGamer();
            transport.SentPackets.Clear();

            host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("p3"), Peer(12346)));

            // p2 hears about p3 through its channel
            Assert.That(transport.SentPackets.Any(p => p.endpoint.Equals(p2Endpoint) && p.data[0] == ReliableChannel.ChannelReliable),
                "the existing gamer was not told");
            await host.DisposeAsync();
        }

        [Test]
        public async Task GamerIds_AreBytes_UniqueWithinTheSession_AndStable()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();

            byte hostId = host.LocalGamers[0].Id;
            byte peerId = gamer.Id;

            Assert.That(hostId, Is.Not.EqualTo(peerId));
            Assert.That(gamer.Id, Is.EqualTo(peerId), "an id must not change");
            Assert.That(host.AllGamers.FindGamerById(peerId), Is.SameAs(gamer));
            await host.DisposeAsync();
        }

        [Test]
        public async Task ReliableData_IsResentUntilAcknowledged()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();

            host.SendDataToGamer(gamer, new byte[] { 0x50 }, SendDataOptions.Reliable);
            Thread.Sleep(500);          // several resend intervals

            int reliableSends() => transport.SentPackets.Count(p => p.data[0] == ReliableChannel.ChannelReliable);
            Assert.That(reliableSends(), Is.GreaterThan(1), "it should have been resent");
            Assert.That(gamer.UnacknowledgedAge, Is.GreaterThan(TimeSpan.Zero));

            // the peer acknowledges: it expects sequence 1 next
            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelAck, 1, 0 }, endpoint);
            int afterAck = reliableSends();
            Thread.Sleep(300);

            Assert.That(reliableSends(), Is.EqualTo(afterAck), "an acknowledged message is not resent");
            Assert.That(gamer.UnacknowledgedAge, Is.EqualTo(TimeSpan.Zero));
            await host.DisposeAsync();
        }

        [Test]
        public async Task ReliableData_FromAPeer_IsDeliveredOnceEvenIfDuplicated()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            byte[] datagram = { ReliableChannel.ChannelReliable, 0, 0, PayloadKind.Application, 0x50, 9, 9 };

            host.ProcessIncomingDatagram(datagram, endpoint);
            host.ProcessIncomingDatagram(datagram, endpoint);       // the network duplicated it

            host.Update();
            var local = host.LocalGamers[0];
            var buffer = new byte[64];
            Assert.That(local.IsDataAvailable, Is.True);
            int length = local.ReceiveData(buffer, out NetworkGamer sender);
            Assert.That(buffer.Take(length), Is.EqualTo(new byte[] { 0x50, 9, 9 }));
            Assert.That(sender.GamerId, Is.EqualTo("p2"));
            Assert.That(local.IsDataAvailable, Is.False, "the duplicate must not be delivered");
            await host.DisposeAsync();
        }

        [Test]
        public async Task ReliableData_FromAPeer_IsAcknowledged()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();

            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelReliable, 0, 0, PayloadKind.Application, 0x50 }, endpoint);
            Thread.Sleep(300);          // the resend timer sends the acknowledgement

            Assert.That(transport.SentPackets.Any(p => p.data[0] == ReliableChannel.ChannelAck && p.data[1] == 1),
                "the peer should be told that sequence 0 arrived and 1 is next");
            await host.DisposeAsync();
        }

        [Test]
        public async Task OutOfOrderReliableData_IsHeldBackUntilTheGapIsFilled()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();

            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelReliable, 1, 0, PayloadKind.Application, 0x50, 2 }, endpoint);
            Assert.That(host.LocalGamers[0].IsDataAvailable, Is.False, "sequence 1 must wait for sequence 0");

            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelReliable, 0, 0, PayloadKind.Application, 0x50, 1 }, endpoint);

            host.Update();
            var local = host.LocalGamers[0];
            var buffer = new byte[64];
            local.ReceiveData(buffer, out _);
            Assert.That(buffer[1], Is.EqualTo(1));
            local.ReceiveData(buffer, out _);
            Assert.That(buffer[1], Is.EqualTo(2));
            await host.DisposeAsync();
        }

        [Test]
        public async Task AnyDatagramFromAGamer_CountsAsProofTheyAreStillThere()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            Thread.Sleep(200);
            Assert.That(host.ConnectionMonitor.TimeSinceActivity("p2").Value, Is.GreaterThan(TimeSpan.FromMilliseconds(150)));

            // game data, not a heartbeat
            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelUnreliable, PayloadKind.Application, 0x50, 1 }, endpoint);

            Assert.That(host.ConnectionMonitor.TimeSinceActivity("p2").Value, Is.LessThan(TimeSpan.FromMilliseconds(100)));
            await host.DisposeAsync();
        }

        [Test]
        public async Task DatagramsFromAnUnknownEndpoint_DoNotKeepAGamerAlive()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            Thread.Sleep(200);

            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelUnreliable, PayloadKind.Application, 0x50, 1 }, Peer(54321));

            Assert.That(host.ConnectionMonitor.TimeSinceActivity("p2").Value, Is.GreaterThan(TimeSpan.FromMilliseconds(150)));
            await host.DisposeAsync();
        }

        [Test]
        public async Task PlainDatagrams_AreOnlyEverRegisteredMessages_NeverGameData()
        {
            // join requests and replies are sent without a channel, so a plain datagram is a framework
            // message or nothing: it must never come out as game data
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            var received = new List<INetworkMessage>();
            host.MessageReceived += (s, e) => received.Add(e.Message);

            host.ProcessIncomingDatagram(new byte[] { 0x50, 7 }, endpoint);          // unregistered type id
            var heartbeat = new PacketWriter();
            new HeartbeatMessage { GamerId = "p2", SequenceNumber = 1, Timestamp = 1 }.Serialize(heartbeat);
            host.ProcessIncomingDatagram(heartbeat.GetData(), endpoint);             // a registered message

            host.Update();
            Assert.That(host.LocalGamers[0].IsDataAvailable, Is.False);
            Assert.That(received.Count, Is.EqualTo(1));
            Assert.That(received[0], Is.InstanceOf<HeartbeatMessage>());
            await host.DisposeAsync();
        }

        [Test]
        public async Task GameData_ThatLooksLikeAFrameworkMessage_IsStillGameData()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            var received = new List<INetworkMessage>();
            host.MessageReceived += (s, e) => received.Add(e.Message);

            // every framework message id as the first byte, sized so that some of them would parse
            for (byte id = 1; id <= 12; id++)
                host.ProcessIncomingDatagram(
                    new byte[] { ReliableChannel.ChannelUnreliable, PayloadKind.Application, id, 0, 0, 0 }, endpoint);

            host.Update();
            var local = host.LocalGamers[0];
            var buffer = new byte[16];
            for (byte id = 1; id <= 12; id++)
            {
                Assert.That(local.IsDataAvailable, Is.True, "game packet starting with " + id + " was swallowed");
                int length = local.ReceiveData(buffer, out _);
                Assert.That(buffer.Take(length), Is.EqualTo(new byte[] { id, 0, 0, 0 }));
            }
            Assert.That(received, Is.Empty, "game data must not be treated as a framework message");
            await host.DisposeAsync();
        }

        [Test]
        public async Task FrameworkMessages_ArriveThroughTheChannel_AsMessages_NotGameData()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();
            var received = new List<INetworkMessage>();
            host.MessageReceived += (s, e) => received.Add(e.Message);
            var writer = new PacketWriter();
            new HeartbeatMessage { GamerId = "p2", SequenceNumber = 1, Timestamp = 1 }.Serialize(writer);
            byte[] message = writer.GetData();
            byte[] datagram = new byte[message.Length + 2];
            datagram[0] = ReliableChannel.ChannelUnreliable;
            datagram[1] = PayloadKind.Message;
            Buffer.BlockCopy(message, 0, datagram, 2, message.Length);

            host.ProcessIncomingDatagram(datagram, endpoint);

            host.Update();
            Assert.That(received.Count, Is.EqualTo(1));
            Assert.That(host.LocalGamers[0].IsDataAvailable, Is.False);
            await host.DisposeAsync();
        }

        [Test]
        public async Task ChannelDatagrams_FromAnUnknownSender_AreDropped()
        {
            var (host, transport, gamer, endpoint) = await HostWithGamer();

            host.ProcessIncomingDatagram(new byte[] { ReliableChannel.ChannelReliable, 0, 0, PayloadKind.Application, 0x50 }, Peer(54321));

            Assert.That(host.LocalGamers[0].IsDataAvailable, Is.False);
            await host.DisposeAsync();
        }

        [Test]
        [TestCase(0)]
        [TestCase(2)]
        [TestCase(255)]
        public async Task Host_RejectsAnyOtherProtocolVersion(byte clientVersion)
        {
            var host = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            host.NetworkTransport = transport;
            host.ProtectLinks = false;

            // peers must be on the same protocol, older or newer: the first published one is 1, and anything else cannot talk to it
            host.DispatchIncomingMessage(new MessageReceivedEventArgs(
                new JoinRequestMessage { GamerId = "old", Gamertag = "Old", ProtocolVersion = clientVersion },
                Peer(12345)));

            Assert.IsFalse(host.AllGamers.Any(g => g.GamerId == "old"));
            JoinRejectedMessage rejection = LastRejection(transport);
            Assert.That(rejection.ErrorCode, Is.EqualTo(NetworkSessionJoinError.ProtocolVersionMismatch));
            Assert.That(rejection.Reason, Does.Contain($"Host: v{JoinRequestMessage.CURRENT_PROTOCOL_VERSION}").And.Contain($"Client: v{clientVersion}"), "the player should be told both numbers");
            await host.DisposeAsync();
        }

        [Test]
        public async Task SendToAll_UsesFakeTransportForRemoteGamers()
        {
            var session = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            session.NetworkTransport = transport;
            session.ProtectLinks = false;

            var remote = new NetworkGamer(session, "remote-1", false, false, "RemoteOne");
            session.AcceptGamer(remote);
            session.RegisterGamerEndpoint(remote, Peer(54321));

            var writer = new PacketWriter();
            writer.Write("payload");

            session.SendToAll(writer, SendDataOptions.Reliable);

            Assert.That(transport.SentPackets.Count, Is.EqualTo(1));
            Assert.That(transport.SentPackets[0].length, Is.GreaterThan(0));

            await session.DisposeAsync();
        }

        [Test]
        public async Task SendToAll_EmptiesThePacketWriter_SoAShorterPacketIsNotSentWithTheTailOfALongerOne()
        {
            var session = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var transport = new FakeNetworkTransport();
            session.NetworkTransport = transport;
            session.ProtectLinks = false;
            var remote = new NetworkGamer(session, "remote-1", false, false, "RemoteOne");
            session.AcceptGamer(remote);
            session.RegisterGamerEndpoint(remote, Peer(54321));
            var writer = new PacketWriter();

            writer.Write(new byte[] { 0x50, 1, 2, 3, 4, 5, 6, 7, 8 });
            session.SendToAll(writer, SendDataOptions.None);
            Assert.That(writer.Length, Is.Zero, "sending empties the writer, as in XNA");
            transport.SentPackets.Clear();

            writer.Write(new byte[] { 0x50, 9 });
            session.SendToAll(writer, SendDataOptions.None);

            Assert.That(transport.SentPackets.Single().data, Is.EqualTo(new byte[] { ReliableChannel.ChannelUnreliable, PayloadKind.Application, 0x50, 9 }));
            await session.DisposeAsync();
        }

        [Test]
        public async Task DisposeAsync_CleansUpResources()
        {
            var session = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            Assert.DoesNotThrowAsync(async () => await session.DisposeAsync());
        }

        [Test]
        public async Task EvictGamer_WhenRemoteHostRemoved_ClientEndsSession()
        {
            var session = CreateNonHostSessionForTests();
            var remoteHost = new NetworkGamer(session, "remote-host", isLocal: false, isHost: true, gamertag: "Host");
            session.AcceptGamer(remoteHost);
            session.AllowHostMigration = true;

            NetworkSessionEndReason? endReason = null;
            session.SessionEnded += (_, args) => endReason = args.EndReason;

            session.EvictGamer(remoteHost);

            Assert.That(session.SessionState, Is.EqualTo(NetworkSessionState.Ended));
            session.Update();
            Assert.That(endReason, Is.EqualTo(NetworkSessionEndReason.HostEndedSession));

            await session.DisposeAsync();
        }

        [Test]
        public async Task EvictGamer_WhenRemotePeerRemoved_HostStaysActive()
        {
            var session = await NetworkSession.CreateAsync(NetworkSessionType.Local, 1, 4, 0, new Dictionary<string, object>());
            var remotePeer = new NetworkGamer(session, "remote-peer", isLocal: false, isHost: false, gamertag: "Peer");
            session.AcceptGamer(remotePeer);

            session.EvictGamer(remotePeer);

            Assert.That(session.SessionState, Is.Not.EqualTo(NetworkSessionState.Ended));
            Assert.That(session.AllGamers.Any(g => g.Id == remotePeer.Id), Is.False);

            await session.DisposeAsync();
        }

        [Test]
        public async Task SendData_ToAll_DoesNotThrow_WhileGamersJoin()
        {
            // SendData walked the live gamer list, so a join on the network thread made it throw "Collection was modified"
            for (int round = 0; round < 20; round++)
            {
                var host = await NetworkSession.CreateAsync(NetworkSessionType.SystemLink, 1, 40, 0, new Dictionary<string, object>());
                host.NetworkTransport = new FakeNetworkTransport();
                host.ProtectLinks = false;
                LocalNetworkGamer me = host.LocalGamers[0];
                Exception? failure = null;
                bool joining = true;

                var sender = new Thread(() =>
                {
                    var writer = new PacketWriter();
                    try
                    {
                        while (Volatile.Read(ref joining))
                        {
                            writer.Write((byte)1);
                            me.SendData(writer, SendDataOptions.None);
                        }
                    }
                    catch (Exception ex) { failure = ex; }
                });
                sender.Start();

                for (int i = 0; i < 30; i++)
                    host.DispatchIncomingMessage(new MessageReceivedEventArgs(JoinRequest("p" + i), Peer(20000 + i)));

                Volatile.Write(ref joining, false);
                sender.Join();
                await host.DisposeAsync();

                Assert.That(failure, Is.Null, failure?.ToString());
            }
        }

        private static NetworkSession CreateNonHostSessionForTests()
        {
            var ctor = typeof(NetworkSession).GetConstructor(
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(NetworkSessionType), typeof(int), typeof(int), typeof(bool), typeof(IPeerTransport) },
                modifiers: null);

            Assert.That(ctor, Is.Not.Null, "Expected internal NetworkSession constructor for test setup.");

            var session = (NetworkSession)ctor.Invoke(new object[]
            {
                NetworkSessionType.Local,
                4,
                0,
                false,
                new FakeNetworkTransport()
            });

            return session;
        }
    }
}
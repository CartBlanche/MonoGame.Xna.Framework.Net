using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Microsoft.Xna.Framework.Net.CompatTests
{
    /// <summary>
    /// Session lifecycle over real UDP: create, find, join, ready, start, leave, end.
    /// The shape follows what the NetworkStateManagement sample and ShipGame do.
    /// </summary>
    [TestFixture]
    public class LanSessionTests
    {
        SessionHarness lan;

        [SetUp]
        public void SetUp() => lan = new SessionHarness();

        [TearDown]
        public void TearDown() => lan.Dispose();

        [Test]
        public async Task TwoHostsOnOneMachine_AreEachJoinedAtTheirOwnAddress()
        {
            // the second host cannot have the usual game port, so it binds another; it has to announce that one,
            // or its joiners end up knocking on the first host's door
            NetworkSession first = await lan.StartHostAsync();
            NetworkSession second = await NetworkSession.CreateAsync(NetworkSessionType.SystemLink, 1, 4, 0, new Dictionary<string, object>());
            try
            {
                string secondName = SessionHarness.LocalOf(second).Gamertag;
                AvailableNetworkSession target = null;
                DateTime deadline = DateTime.UtcNow.AddSeconds(8);
                while (target == null && DateTime.UtcNow < deadline)
                {
                    using (AvailableNetworkSessionCollection found =
                        await NetworkSession.FindAsync(NetworkSessionType.SystemLink, 1, new Dictionary<string, object>()))
                        target = found.FirstOrDefault(s => s.HostGamertag == secondName);
                }
                Assert.That(target, Is.Not.Null, "the second host was never listed");

                using (NetworkSession client = await NetworkSession.JoinAsync(target))
                {
                    Assert.That(await lan.WaitUntilAsync(() => second.AllGamers.Count == 2), "the second host never saw the client");
                    Assert.That(first.AllGamers.Count, Is.EqualTo(1), "the client joined the first host instead");
                    Assert.That(client.Host.Gamertag, Is.EqualTo(secondName));
                }
            }
            finally
            {
                second.Dispose();
            }
        }

        [Test]
        public async Task CreatedSession_IsInTheLobby_WithTheHostAsItsOnlyGamer()
        {
            NetworkSession host = await lan.StartHostAsync();

            Assert.That(host.IsHost, Is.True);
            Assert.That(host.SessionState, Is.EqualTo(NetworkSessionState.Lobby));
            Assert.That(host.SessionType, Is.EqualTo(NetworkSessionType.SystemLink));
            Assert.That(host.MaxGamers, Is.EqualTo(4));
            Assert.That(host.AllGamers.Count, Is.EqualTo(1));
            Assert.That(host.LocalGamers.Count, Is.EqualTo(1));
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(0));
            Assert.That(host.Host, Is.SameAs(host.LocalGamers[0]));
        }

        [Test]
        public async Task FindingSessions_ListsTheHostedSession()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);

            AvailableNetworkSession found = await lan.FindHostAsync();

            Assert.That(found.SessionType, Is.EqualTo(NetworkSessionType.SystemLink));
            Assert.That(found.HostGamertag, Is.EqualTo(host.LocalGamers[0].Gamertag));
            Assert.That(found.CurrentGamerCount, Is.EqualTo(1));
            Assert.That(found.OpenPublicGamerSlots, Is.EqualTo(3));
        }

        [Test]
        public async Task JoiningAClient_AddsItToHostAndClient_AndRaisesGamerJoinedOnTheHost()
        {
            NetworkSession host = await lan.StartHostAsync();
            var joined = new List<NetworkGamer>();
            host.GamerJoined += (s, e) => { lock (joined) joined.Add((NetworkGamer)e.Gamer); };

            NetworkSession client = await lan.JoinClientAsync();

            Assert.That(client.IsHost, Is.False);
            Assert.That(client.SessionState, Is.EqualTo(NetworkSessionState.Lobby));
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2), "host never saw the client");
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(1));
            Assert.That(client.Host, Is.Not.Null);
            Assert.That(client.Host.IsHost, Is.True);
            Assert.That(client.LocalGamers.Count, Is.EqualTo(1));

            // note: subscribing in the lobby also replays the gamers already in the session (the host
            // itself), see plan task 3.14, so look for the client rather than counting
            Assert.That(await lan.WaitUntilAsync(() => { lock (joined) return joined.Any(g => !g.IsLocal); }),
                "GamerJoined was not raised on the host for the client");
        }

        [Test]
        public async Task FourInstances_AllJoinTheSameSession()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            for (int i = 0; i < 3; i++)
                await lan.JoinClientAsync();

            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 4), "host did not reach 4 gamers");
            Assert.That(host.RemoteGamers.Count, Is.EqualTo(3));
            foreach (NetworkSession client in lan.Clients)
                Assert.That(client.Host.Gamertag, Is.EqualTo(host.LocalGamers[0].Gamertag));
        }

        [Test]
        public async Task AClientReady_IsSeenByTheHost_AndStartGameReachesEveryone()
        {
            NetworkSession host = await lan.StartHostAsync();
            NetworkSession client = await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2));

            int hostStarted = 0, clientStarted = 0;
            host.GameStarted += (s, e) => hostStarted++;
            client.GameStarted += (s, e) => clientStarted++;

            Assert.That(host.IsEveryoneReady, Is.False);
            host.LocalGamers[0].IsReady = true;
            client.LocalGamers[0].IsReady = true;

            Assert.That(await lan.WaitUntilAsync(() => host.IsEveryoneReady), "host never saw everyone ready");

            host.StartGame();

            Assert.That(await lan.WaitUntilAsync(() => client.SessionState == NetworkSessionState.Playing),
                "client never saw the game start");
            Assert.That(host.SessionState, Is.EqualTo(NetworkSessionState.Playing));
            // the state changes at once but events are raised by the next Update(), so wait for them
            Assert.That(await lan.WaitUntilAsync(() => hostStarted == 1 && clientStarted == 1),
                $"GameStarted was raised {hostStarted} times on the host and {clientStarted} on the client");

            host.EndGame();
            Assert.That(await lan.WaitUntilAsync(() => client.SessionState == NetworkSessionState.Lobby),
                "client never saw the game end");
        }

        [Test]
        public async Task EveryGamer_CanSeeEveryOtherGamer()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            for (int i = 0; i < 2; i++)
                await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 3));

            foreach (NetworkSession client in lan.Clients)
                Assert.That(await lan.WaitUntilAsync(() => client.AllGamers.Count == 3, 3000),
                    "a client does not see all three gamers (sees " + client.AllGamers.Count + ")");
        }

        [Test]
        public async Task AClientLeaving_RaisesGamerLeftOnTheHost()
        {
            NetworkSession host = await lan.StartHostAsync();
            NetworkSession client = await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2));
            var left = new List<NetworkGamer>();
            host.GamerLeft += (s, e) => { lock (left) left.Add((NetworkGamer)e.Gamer); };

            client.Leave();

            Assert.That(await lan.WaitUntilAsync(() => { lock (left) return left.Count == 1; }),
                "GamerLeft was not raised on the host");
            Assert.That(host.AllGamers.Count, Is.EqualTo(1));
            Assert.That(host.SessionState, Is.Not.EqualTo(NetworkSessionState.Ended));
        }

        [Test]
        public async Task TheHostLeaving_EndsTheSessionOnClients()
        {
            NetworkSession host = await lan.StartHostAsync();
            NetworkSession client = await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2));
            NetworkSessionEndReason? reason = null;
            client.SessionEnded += (s, e) => reason = e.EndReason;

            host.Leave();

            Assert.That(await lan.WaitUntilAsync(() => reason != null), "SessionEnded was not raised on the client");
            Assert.That(reason, Is.EqualTo(NetworkSessionEndReason.HostEndedSession));
            Assert.That(client.SessionState, Is.EqualTo(NetworkSessionState.Ended));
        }

        [Test]
        public async Task FindingASession_ReportsTheCurrentGamerCount()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2));

            AvailableNetworkSession found = await lan.FindHostAsync();

            Assert.That(found.CurrentGamerCount, Is.EqualTo(2));
            Assert.That(found.OpenPublicGamerSlots, Is.EqualTo(2));
        }

        [Test]
        public async Task AFullSession_StopsBeingAdvertised()
        {
            await lan.StartHostAsync(maxGamers: 2);
            await lan.JoinClientAsync();

            Assert.ThrowsAsync<TimeoutException>(() => lan.FindHostAsync(),
                "a full session should no longer be advertised");
        }

        [Test]
        public async Task WhenJoinInProgressIsNotAllowed_JoiningAStartedGameIsRefused()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            host.AllowJoinInProgress = false;
            AvailableNetworkSession found = await lan.FindHostAsync();
            host.StartGame();

            NetworkSessionJoinException ex = Assert.ThrowsAsync<NetworkSessionJoinException>(
                () => NetworkSession.JoinAsync(found));

            Assert.That(ex.JoinError, Is.EqualTo(NetworkSessionJoinError.SessionNotJoinable));
            Assert.That(host.AllGamers.Count, Is.EqualTo(1));
        }

        [Test]
        public async Task HealthyConnections_AreNeverReportedAsNotResponding()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            NetworkSession client = await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2 && client.AllGamers.Count == 2));

            int reports = 0;
            TimeSpan longest = TimeSpan.Zero;
            host.GamerNotResponding += (s, e) => reports++;
            client.GamerNotResponding += (s, e) => reports++;

            // long enough for several heartbeats (one every 3 seconds) with the game saying nothing
            DateTime until = DateTime.UtcNow.AddSeconds(8);
            await lan.WaitUntilAsync(() =>
            {
                TimeSpan now = host.RemoteGamers[0].TimeSinceLastHeard;
                if (now > longest) longest = now;
                return DateTime.UtcNow > until;
            }, 10000);

            Assert.That(reports, Is.EqualTo(0), "a connection that is fine was reported as not responding");
            Assert.That(longest, Is.LessThan(TimeSpan.FromSeconds(5)), "the longest silence seen on a healthy connection");
        }

        [Test]
        public async Task AGamerWhoIsHeardOnlyEveryFewSeconds_IsReportedQuietAndThenBack()
        {
            NetworkSession host = await lan.StartHostAsync(maxGamers: 4);
            NetworkSession client = await lan.JoinClientAsync();
            Assert.That(await lan.WaitUntilAsync(() => host.AllGamers.Count == 2 && client.AllGamers.Count == 2));

            // with nothing but heartbeats (every 3 seconds) a one second timeout is passed between each pair
            host.NotRespondingTimeout = TimeSpan.FromSeconds(1);
            bool quiet = false, back = false;
            NetworkGamer who = null;
            host.GamerNotResponding += (s, e) => { quiet = true; who = e.Gamer; };
            host.GamerResponding += (s, e) => { if (quiet) back = true; };

            Assert.That(await lan.WaitUntilAsync(() => quiet, 12000), "never reported as not responding");
            Assert.That(who, Is.SameAs(host.RemoteGamers[0]));
            Assert.That(await lan.WaitUntilAsync(() => back, 12000), "never reported as back");
        }
    }
}

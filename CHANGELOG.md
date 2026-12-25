# Changelog

Newest first. See `VERSIONING.md` for what a version number means.

## 1.0.0-preview.3 (2026-12-25)

Wire protocol **1**, unchanged: nothing new goes on the wire. The packages carry this version together, as before.

### Changed

- **`NetworkSession.AllGamers`, `LocalGamers` and `RemoteGamers` are now snapshots.** Each is rebuilt only when a gamer joins or leaves and
  is read-only, so a game can loop over it while the network thread adds a gamer. Code that cast the result to a list and changed it will
  no longer compile or run.
- **`IPeerTransport` gains a default `ReceiveAsync(byte[] buffer)`** that receives into a buffer the caller owns. `UdpTransport` overrides
  it; a custom transport keeps working without changes.

### Fixed

- **`NetworkGamer.SendData` to all gamers could throw "Collection was modified"** when a gamer joined during the call.

### Performance

- Steady-state `Update()`, sending and receiving no longer allocate per packet: datagrams are received into one reused buffer, built and
  protected in pooled buffers, and delivered through pooled copies that `ReceiveData` hands back after reading. Reliable sends still
  allocate.

## 1.0.0-preview.2 (2026-12-10)

Wire protocol **1**, unchanged: nothing new goes on the wire. The packages carry this version together, as before.

### Added

- **A gamer who has gone quiet can be reported to the player.** The session already sends a heartbeat every 3 seconds and drops a gamer
  after about 9 seconds without hearing from them. Now a game can also be told earlier, and decide whether to tell the player:
  - `NetworkGamer.TimeSinceLastHeard`: how long since anything (game data or a heartbeat) came from this gamer. Zero for a local gamer
    and in a `Local` session.
  - `NetworkSession.NotRespondingTimeout` (default 5 seconds, must be above zero): how long a remote gamer may be silent first.
    Under about 4 seconds it would report healthy connections; 9 seconds or more never fires, because the session drops the gamer first.
  - `NetworkSession.GamerNotResponding` (`GamerNotRespondingEventArgs`: `Gamer`, `SilentFor`), raised once from `Update()` when the
    timeout passes, and `NetworkSession.GamerResponding` (`GamerRespondingEventArgs`: `Gamer`), raised when a gamer who was reported
    is heard from again. A gamer who leaves instead gets `GamerLeft` as before, and no `GamerResponding`.
  - A game that needs no message does nothing: nothing changes unless it subscribes. This is not part of XNA. A game no longer needs to
    send its own pings to find out, which `UnacknowledgedAge` required (it only grows while reliable data is waiting for an answer).

## 1.0.0-preview.1 (2026-11-12)

Wire protocol **1**. Nothing has been published before this, so the breaking changes below are relative to the development builds the
playground games were written against (labelled 0.3.1 in the project files), and matter to those games, not to anyone else.
Development builds used protocol numbers 1 to 5 for formats that never shipped; do not mix them with this release.

### Fixed

- `NetworkGamer.SendData(PacketWriter, ...)` empties the writer after sending, as XNA does. It used to move only the position back, so a
  writer reused for a shorter packet sent the new bytes followed by the stale tail of the longest packet written before. `NetworkSession.SendToAll(PacketWriter, ...)`
  did not rewind or empty the writer at all, and now empties it too.

### Breaking changes

- The framework's own wire messages (`JoinRequestMessage`, `JoinAcceptedMessage`, `JoinRejectedMessage`, `ReadinessUpdateMessage`,
  `PasswordChallengeMessage`, `GamerJoinedMessage`, `RemovedFromSessionMessage`, `HeartbeatMessage`, `HeartbeatReplyMessage`), the LAN
  discovery types (`DiscoveryPacket`, `DiscoveryPayload`) and `ConnectionHealthMonitor` are internal. Games and back-ends add their own
  messages with `INetworkMessage`, `NetworkMessageRegistry` and `NetworkSession.SendMessage` (ids 128 to 255).

- `NetworkGamer.Id` is XNA's `byte`. The string that used to be `Id` is `GamerId`. Code that passed `gamer.Id` to something taking
  any object (`Array.IndexOf`, `Contains`, `Equals`, string concatenation) still compiles but no longer matches.
- `NetworkGamer` derives from `Gamer`; its `Gamertag` is read-only.
- `AvailableNetworkSession` takes a `PeerId` for the host (`UdpTransport.ToPeer(endpoint)`), not an `IPEndPoint`.
- `PacketWriter.Write(byte[])` writes the raw bytes, as XNA does. Use `WriteLengthPrefixed` and `ReadLengthPrefixedBytes` for the old behaviour.
- `INetworkSession`, the `Begin*`/`End*` session methods and the per-platform session classes are gone. Games use `NetworkSession`;
  a platform supplies an `INetworkBackend` (`NetworkServiceProvider.SetBackend`, or the platform's `...PlatformBootstrap.Configure`).
- `QualityOfService` uses XNA's names (`AverageRoundtripTime`, `MinimumRoundtripTime`, `BytesPerSecondDownstream`, `BytesPerSecondUpstream`).
- `NetworkException`, `GamerPrivilegeException` and `InviteAcceptedEventArgs` moved from `Microsoft.Xna.Framework.Net` to `Microsoft.Xna.Framework.GamerServices`.
- `SteamBackend` and `SteamP2PTransport` moved into `Microsoft.Xna.Framework.Net.Steam`, as the other back-ends' types are.
- `SendDataOptions` is a `[Flags]` enum and has `Chat`.
- A session's default logger writes to the debugger output, not the console (`NetworkLogging.Logger`).
- A session refuses datagrams that are not authenticated for their link.
- Events are raised from `Update()`.

### Added

- Session passwords (`CreateAsync(..., password)`, `JoinAsync(session, password)`) and authenticated links: every datagram between the host
  and a client is protected with AES-GCM, and unreadable to someone watching if a password is set.
- A hardened receive path: malformed datagrams are dropped, senders are checked, join requests are rate-limited.
- Online session types (`PlayerMatch`, `Ranked`) on Steam, EOS and iOS; session properties in lobbies; real invitations; session end reasons.
- `NetworkLogging.Logger`, `NetworkSession.ResetReady`, `FindGamerById`, `IsDisposed`, `HostChanged` (never raised: no host migration),
  `GamerServicesDispatcher`, `Gamer.IsDisposed`.
- `SimulatedLatency` and `SimulatedPacketLoss` take effect on what a machine sends (a fixed latency keeps datagrams in order).
- Nullable reference types and analyzers on the core package.
- `NetworkSession.GameId` (and `SessionAdvertisement.GameId`): names the game, so that on a LAN a game finds only its own
  sessions. Without it every game that uses the library listed, and could join, every other game's sessions. Empty by default;
  set it to the same text in every build of the game.
- `NetworkSession.SendMessage` (two overloads) and `NetworkMessageRegistry.FirstCustomId`: games and back-ends can send their own
  `INetworkMessage` types and receive them through `MessageReceived`. Custom ids are 128 to 255; `Register` rejects lower ones with
  `ArgumentOutOfRangeException` (it used to throw `InvalidOperationException` for the framework's own ids).
  `MessageReceivedEventArgs.Sender` is now set (it was always `null`): the host for a client, the client's gamer for the host.
- `COMPATIBILITY.md` and `Samples/DataPath`, a data-path acceptance test.

### Fixed

- `SendData` to everyone did not deliver to the sender, but XNA's does ("This includes the gamer sending the packet"). A game that
  sets itself up from the packet it sends to everyone (NetRumble's host does) never started. Games that discard packets from local
  gamers, as XNA's samples do, are unaffected; a game written against the old behaviour must now skip `sender.IsLocal`.
- A LAN host announced the usual game port even when its transport had to bind another because a second session on the machine had
  the first, so the second host's joiners were sent to the first host (and rejected, or joined the wrong game).
- Disposing a session now tells the other machines at once (it used to be `Leave()` only).
- `SignedInGamer.Privileges` was never assigned.
- The local achievement and leaderboard files are written with source-generated JSON (reflection is unsafe once an iOS app is trimmed).
- `Guide.ShowMessageBox` could deadlock on a thread with a synchronization context.
- The EOS native library could not be found when running from source.

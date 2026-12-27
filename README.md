# ChaseNet2
Peer to peer networking library written in pure C#

## Advantages

* Real P2P system
* Powerful serialization system
* Custom protocol
  * Low latency - UDP based
  * Message acknowledgement and retransmission
  * Every packet is encrypted and authenticated (AES-256-GCM); changed, forged and repeated packets are dropped
* Only invited clients can connect: a backend or the server itself issues tickets. A server can also allow everybody
* Also runs inside one process without opening a socket, for example for a singleplayer game

## Basic Usage

Most important classes are `ConnectionManager` and `Connection`. ConnectionManager is used to create connections and listen for incoming connections. Connection is a point to point connection between two ConnectionManagers.

```csharp
// Create a connection manager
using var connectionManager = new ConnectionManager(); // optionally pass a port number to listen on
connectionManager.Start(); // run the network on its own thread

// Join a server. Whoever holds the server's key issues the grant; see "Who may connect"
ConnectionGrant grant = ...;
var connection = connectionManager.CreateConnection(IPEndPoint.Parse("127.0.0.1:1234"), grant);

// Register the message class with the serialization system (any [ProtoContract] class)
connectionManager.Serializer.RegisterType<ChatMessage>();

// Send a message from any thread. The content is serialized right away.
// (message type, channel ID, message content)
var sentMessage = connection.EnqueueMessage(MessageType.Reliable | MessageType.Priority, 1234, new ChatMessage("Hello !"));
bool delivered = await connection.WaitForDeliveryAsync(sentMessage);

// Handle messages on a channel; Queued handlers run inside Dispatch()
connection.RegisterMessageHandler(1234, myHandler);

// In your game/app loop: run queued handlers and ConnectionHandler callbacks on this thread.
// Messages on channels without a handler land in connection.IncomingMessages.
connectionManager.Dispatch();
```

### Who may connect

A server accepts only clients with a ticket made with its own secret key:

```csharp
// Server. Without a key it accepts nobody.
var key = TicketKey.Generate(); // a new one for every start; tell the backend
server.Settings.TicketKey = key;

// Backend (or anybody who holds the key): decide whether this player may join, then
ConnectionGrant grant = key.Issue(playerId: "alice", lifetime: TimeSpan.FromSeconds(60));
// and send grant.SessionKey and grant.Ticket to the client over HTTPS

// Client
var connection = client.CreateConnection(serverEndPoint, grant);

// Server, once it is connected
connection.PlayerId // "alice", taken from the ticket
```

* The ticket holds the player ID, the session key and when it expires, encrypted for the server. The client cannot read
  or change it.
* It lets one connection in, once. The server remembers used tickets only while it runs, so use a new key at every start.
* A server does not answer somebody without a valid ticket. A client with one learns why it was refused:
  `Connection.CloseReason` is `ServerFull`, `TicketExpired` or `TicketUsed`; without any answer it is `NoAnswer`.
* A connection that is over leaves `Connections`, and handlers get `OnManagerDisconnect`. The peer is told at once when
  this side calls `RemoveConnection` or `Dispose`; when it vanishes without a word, its state becomes `Disconnected`
  after `TransportSettings.PongTimeout`, and it may still come back.
* The holder of the ticket key could decrypt recorded traffic: there is no forward secrecy.
* The tracker gives every two peers a session key of their own, so peers need no tickets for each other
  (`AttachConnectionAsync`). The tracker itself could read their traffic.

### Without tickets

A server may let in everybody who reaches its port. This is off unless the server asks for it:

```csharp
server.Settings.AllowUnauthenticated = true;

var connection = client.CreateConnection(serverEndPoint);
```

* Both sides agree on a key for this connection (ECDH, P-256), and its packets are sealed like any other. Somebody who
  only listens cannot read them. Nobody proves who they are, though: somebody in between could pose as the server.
* `Connection.PlayerId` is null on the server. Clients with a ticket still get in, with their player ID, when the server
  has a `TicketKey` too.
* A server that does not allow it does not answer, so the connection ends with `NoAnswer`.
* Anybody can take up connections, also with forged sender addresses, until `MaximumConnections` is reached. Use it on
  a local network, for development, or where that does not matter.

### Without a socket

```csharp
var network = new InProcessNetwork();
var server = new ConnectionManager(new TransportSettings { TicketKey = key }, network);
var client = new ConnectionManager(new TransportSettings(), network);
client.CreateConnection(server.LocalEndPoint, key.Issue("player", TimeSpan.FromMinutes(1)));
```

### Threading

* **Threaded mode** (`Start()`): a dedicated network thread owns the socket and all transport state (receive, acks,
  resends, pings, split messages, handshakes). Connections stay alive and reliable messages keep being acknowledged even
  when the application thread stalls for longer than `TransportSettings.PongTimeout`. The application calls `Dispatch()`
  (or `Update()`, which only dispatches while the thread runs) to receive messages and callbacks on its own thread.
  `Stop()` returns to manual mode; `Dispose()` stops the thread, closes the socket and fails undelivered reliable messages.
* **Manual mode** (no `Start()`): call `Update()` regularly; it pumps the network and dispatches on the calling thread.
* `RegisterMessageHandler(channel, handler, MessageDispatchMode.Queued)` (default) runs the handler on the dispatching
  thread. `MessageDispatchMode.Inline` runs it on the network thread: it must be thread-safe and must not block.
* While queued, sequenced messages are coalesced (only the newest per connection and channel is dispatched), and
  unreliable messages are dropped once `TransportSettings.MaxPendingDispatchItems` is reached.
* `Connections` is an immutable snapshot; `CreateConnection`, `AttachConnectionAsync`, `RemoveConnection`,
  `EnqueueMessage`, handler registration and type registration may be called from any thread.

## Projects included

* ChaseNet2 - Main library
* ChaseNet2.SimpleTracker - Simple tracker implementation
* ChaseNet2.FileTransfer - File transfer demo
* ChaseNet2.Tests - Unit tests

## TODO
* More tracker features
* Documentation

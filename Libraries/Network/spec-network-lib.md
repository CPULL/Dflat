# High level and preliminary specification of a library to handle networking communications
Version 0.0.4 2026/12/8 by CPU

Mostly based on BSD sockets model.
namespace will be `network`

`public enum Network.IPVersion { IPv4, IPv6 }`



## Address Resolution & IP Representation
we need a way to store an `IPAddress`.
`IPAddress` is a struct of plain values (no strings, no objects): it is copied like a number, so it can be part of what a promise carries (spec 20.18).
It should be able to store IPv4 and v6 addresses and have a method like: Network.IPVersion v = myIPAddress.version


| Definition | Type | Mode | Description |
|---|---|---|
| `arr<byte>[16] ipAddr` | Prop | Private | Actual IP address as 16 bytes in network order (stored inline in the struct, spec 11.1.5.4); IPv4 uses only the last 4 bytes |
| `Network.IPVersion version` | Read only | Version of the IP address |
|  |  |  |

```
public struct IPAddress {
	public arr<byte>[16] ipAddr
	public Network.IPVersion version
	public static fun IPAddress fromBytes(arr<byte> bytes) {}   // 16 bytes (IPv6) or 4 (IPv4), in network order
	public static fun IPAddress fromNumbers(u32 addressNumeric) {}
	public static fun IPAddress fromNumbers(u8 addr1, u8 addr2, u8 addr3, u8 addr4) {}
	public static fun IPAddress resolveAddress(string address[, options])
	public static fun IPAddress resolveAddress(string address, IPAddress dnsIp[, options])   // on hold (DNS)
}
```

### EndPoint
We need a way to store an `EndPoint`, an endpoint is an `IpAddress` with a port.
It needs a port, as u32, reserving values above 65535 to invalid statuses


| Definition | Type | Mode | Description |
|---|---|---|
| `IPAddress ipAddr` | Prop | Private | The IP address of the endpoint |
| `u32 port` | Prop | Read only | Port associated with the address, u32.MAX if none

```
public struct EndPoint {
	IPAddress ipAddr
	u32 port
	public static fun EndPoint fromAddress(IPAddress address, u32 port) {}
	public static fun EndPoint fromAddress(string address, u32 port) {}
	public static fun EndPoint fromAddress(string address, u32 port, IPAddress dnsIp) {}   // on hold (DNS)
	public static fun EndPoint fromBytes(arr<byte> bytes, u32 port) {}   // 16 bytes (IPv6) or 4 (IPv4), in network order
	public static fun EndPoint fromNumbers(u32 addressNumeric, u32 port) {}
}
```
An `EndPoint` holds one address: when the DNS gives several, `fromAddress` takes the first. A connection made from a host name (`TCPStream(host, port)`, `connectAsync(host, port)`, `connectAsync("host:port")`, `WebSocket(url)`) tries each address of the host in turn until one connects (`localhost` gives `::1` and `127.0.0.1`, and a server may listen on only one of them); when none connects it fails with the exception of the last one.

## DNS
```
public class DNS {
	public readonly IPAddress primary
	public readonly IPAddress secondary

	public static fun defineDNSAddress(IPAddress address, bool primary = true)
	public static fun getDNSAddressFromOS() // Can raise DNSNotConfiguredException
	public static fun ->arr<IPAddress> resolveIPAddresses(string address, arr<IPAddress> dns)
	public static fun ->arr<IPAddress> resolveIPAddresses(string address, IPAddress dns)
	public static fun ->arr<IPAddress> resolveIPAddresses(string address) // Uses the OS defined one, raises DNSNotConfiguredException if none is defined
}
```
Called as `DNS.resolveIPAddresses("www.google.com")`.

On hold: everything that names a DNS server needs DNS queries of the library itself, over UDP (the resolver of the OS always asks the servers the OS is configured with). These forms wait: `primary`, `secondary`, `defineDNSAddress`, `getDNSAddressFromOS`, `resolveIPAddresses` with `dns`, `IPAddress.resolveAddress` and `EndPoint.fromAddress` with `dnsIp`, the `TCPStream` constructors with `IPAddress dns`. The forms without a DNS server use the resolver of the OS.

DNS calls can raise these exceptions:
- `DNSServerCannotBeContactedException`: When the defined DNS does not answer
- `NoAvailableNetworkException`: Global exception when the environment is totally missing a network connection
- `DNSNotConfiguredException`: when the resolving is delegated to the OS and there none is configured
- `CannotResolveAddressException`: When the passed address is unknown


## Async operations (spec 20)

The library follows the multitasking rules of spec 20: there are no callbacks. Sockets do not call code when something arrives, they are waited on (20.2).
- Every operation that can wait has a blocking form and an async form. The async form ends with `Async` and gives a `promise<T>` (20.18); a `wait` takes it. A new operation gives a new promise.
- Timeouts: the `wait` has the timeout, the async operations have none of their own (20.2.8). The `timeOut` properties apply only to the blocking forms, and only those raise `ReadWriteTimedOutException`. `ConnectionTimedOutException` can also fail a `connectAsync` promise: the OS gives up a connection that gets no answer, whatever the timeout of the wait.
- Errors: a failed async operation makes its promise fail with the network exception; it is caught with `catch E on p` in the `wait` (20.2.7).
- Buffers: an async read receives a buffer lent with `&`; it is locked for writing until the promise fires, as for `Stream.readAsync` (stdlib).
- When a read promise fires: as `Stream.readAsync`, once at least `readAtLeast` bytes arrived, `null` at the end of the stream (spec 20.18: each operation says when its promise fires).
- The blocking forms are for simple programs: a task that blocks in one of them does not reach its checkpoints (calls through its handle, cancel, 20.8) until it returns.
- Async forms need `import Root.Tasks`, since only a `wait` takes a promise.

A server that serves one client stream and accepts new clients:

```
import Root.Tasks
import lib Network

TCPListener listener = TCPListener(EndPoint.fromAddress("0.0.0.0", 8080))
TCPStream tcp = listener.accept()
arr<byte> buff = arr<byte>[4096]
promise<uns?> reading = tcp.readAsync(&buff)
promise<TCPStream> incoming = listener.acceptAsync()
#again#
wait
  on reading as n {
    if n == null then return               // the client closed the connection
    process(buff, n)
    reading = tcp.readAsync(&buff)
  }
  on incoming as conn {
    Task(Client, ->conn).start()           // each new client in its own task
    incoming = listener.acceptAsync()
  }
  catch ConnectionResetByPeerException on reading { return }
  timeout 30000 { sendKeepAlive(tcp) }
jump #again#
```

## TCPStream
Used to connect to another endpoint and have TCP communications.

TCPStream tcp = TCPStream("192.168.1.123", 12345)
catch ConnectionRefusedException ex { }
catch ConnectionTimedOutException ex { }
catch NetworkInvalidAddressException ex { }

TCPStream tcp = TCPStream(anEndPoint, timeOut: 6000) atEnd { tcp.close() }

The async form of the connection: `promise<TCPStream> TCPStream.connectAsync(EndPoint endPoint)` and `promise<TCPStream> TCPStream.connectAsync(string address)`. The promise gives the connected stream, or fails with `ConnectionRefusedException`, `NetworkInvalidAddressException`, ... The waiter owns the stream it receives.


```
public class TCPStream : Root.IO.Stream {
	public TCPStream(EndPoint endPoint, u32 timeOut = 30000)
	public TCPStream(string host, u32 port, u32 timeOut = 30000)
	public TCPStream(string endPoint, IPAddress dns, u32 timeOut = 30000)          // on hold (DNS)
	public TCPStream(string host, u32 port, IPAddress dns, u32 timeOut = 30000)   // on hold (DNS)
	public TCPStream(IPAddress address, u32 port, u32 timeOut = 30000)

	// Async connection (static methods, add to Methods table)
	public static fun ->promise<TCPStream> connectAsync(EndPoint endPoint)
	public static fun ->promise<TCPStream> connectAsync(string endPoint)
	public static fun ->promise<TCPStream> connectAsync(string host, u32 port)
	public static fun ->promise<TCPStream> connectAsync(IPAddress address, u32 port)
}
```

These exceptions can be generated:
- `CannotCreateTCPStreamException` When the costruction of the class itself fails
- `ConnectionRefusedException` The other endpoint refused the connection
- `ConnectionTimedOutException` No answer from the other endpoint inside the timeout period
- `NetworkInvalidAddressException` The IP Address is invalid


### Properties
```
public readonly bool isConnected // true if there is a connection
public u32 timeOut // timeout in milliseconds of the blocking operations (the constructor, read, write); the async ones use the timeout of the wait. 0 raises InvalidZeroTimeoutException (15.3): there is no infinite wait
public const EndPoint endPoint // connected endpoint
public readonly EndPoint localPoint // local endpoint
public readonly bool isClosed // To check if the connection was already closed
```

### Methods
Some methods are inherited from Root.IO.Stream

| Definition | Description |
|---|---|
| `uns? read(arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>, uns readAtLeast = 0)` | Reads into the buffer; returns the number of bytes read, `0` if nothing is available, `null` at the end of the stream. When readAtLeast is 0 read is a non blocking call |
| `promise<uns?> readAsync(&arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>, uns readAtLeast = 1)` | From Root.IO.Stream: reads into the buffer without blocking; the promise fires with the number of bytes read once at least `readAtLeast` bytes arrived, or with `null` at the end of the stream; a network error makes the promise fail with its exception |
| `promise<uns> writeAsync(&arr<byte> buffer, uns start = 0, uns length = uns.MAX, uns writeAtLeast = <length>)` | Writes from the buffer without blocking; buffer is locked until the promise fires with the number of bytes written (once at least writeAtLeast bytes are accepted). Fails with a network exception (`ConnectionResetByPeerException`, `UsingClosedSocketException`, `UsingPeerClosedConnectionException`, etc.) on error. |
| `uns write(arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>, uns writeAtLeast = 0)` | Writes from the buffer; returns the number of bytes written |
| `byte? readByte()` | Reads one byte; `null` at the end of the stream |
| `bool writeByte(byte value)` | Writes one byte; true if the byte was written |
| `flush()` | Sends pending outgoing data immediately, checks if any wait is pending and can be completed. |
| `close()` | Terminate gracefully the connection, the connection can be reconnected later as new connection |
| `reconnect()` | Tries to reconnect with a closed connection. If invoked on incoming connections (from `TCPListener` it thrown the error `CannotReconnectAnIncomingTCPStreamException`)
`reconnect()` is a convenience operation.
It closes the current socket if needed and creates a new connection
using the original connection parameters. |

### Network exceptions

| id | name | descrition |
|---|---|---|
|  | NetworkException | The parent exception class for all network exception |
|  | ConnectionRefusedException | The endpoint is either not running, not listening on that specific port, or actively rejecting connections. |
|  | NetworkTimedOutException | The parent of the two timeouts: `catch NetworkTimedOutException ex { }` takes both. |
|  | ConnectionTimedOutException | (parent NetworkTimedOutException) The endpoint didn't respond within the allotted time (e.g., the IP address is dead, a firewall is silently dropping packets, or there's severe network congestion). |
|  | NetworkUnreachableException | The local machine has no route to the destination network (e.g., the computer is completely offline or lacks an active gateway). |
|  | HostUnreachableException | The local machine can reach the router/gateway, but the target host cannot be reached. |
|  | AddressAlreadyInUseException | (More common on binding) the address/port is already in use or it is saturated |
|  | ConnectionResetByPeerException | The remote side abruptly terminated the connection (e.g., the server crashed, forcefully killed the process, or closed the socket while data was still expected). |
|  | UsingClosedSocketException | Trying to write to a socket that has already been closed locally. |
|  | UsingPeerClosedConnectionException | Trying to write to a socket that has already been closed by the remote peer. (On some operating systems, writing to a broken pipe also triggers a fatal signal unless handled). |
|  | ReadWriteTimedOutException | (parent NetworkTimedOutException) A blocking read or write operation exceeded the socket's configured timeout limit because the connection stalled or the peer stopped responding. |
|  | WebSocketHandshakeException | Problems, during the handshake, in the establishing a web socket connection |
|  | WrongWebSocketMessageTypeException | The parent of the two below: a typed receive found a message of the other kind next. The blocking forms leave the message for the next receive. From an async form its field `arr<byte> received` holds the message it found: the bytes of the binary message (`receiveTextAsync`), the UTF-8 bytes of the text (`receiveBinaryAsync`) |
|  | UnexpectedWebSocketTextInsteadOfBinaryException | (parent WrongWebSocketMessageTypeException) `receiveBinary` or `receiveBinaryAsync` found a text message next. |
|  | UnexpectedWebSocketBinaryInsteadOfTextException | (parent WrongWebSocketMessageTypeException) `receiveText` or `receiveTextAsync` found a binary message next. |
|  | NetworkInvalidAddressException | The IP address, the host name or the endpoint text is invalid. |
|  | DNSNotConfiguredException | No DNS server is defined by the OS, when a name is resolved without giving one. |
|  | CannotCreateTCPStreamException | The construction of the TCPStream itself fails. |
|  | CannotReconnectAnIncomingTCPStreamException | `reconnect()` on a stream that came from a `TCPListener`. |
|  | DNSServerCannotBeContactedException | The DNS server that was given or defined does not answer. |
|  | NoAvailableNetworkException | The environment has no network connection at all. |
|  | CannotResolveAddressException | The DNS does not know the address that was passed. |
|  | AcceptingConnectionsTimeoutException | (parent NetworkTimedOutException, silent) No connection came to `accept` within its timeout: `accept` gives `null`. |
|  |  |  |



## TCPListener
Used to create listeners for incoming connections.

```
class TCPListener {
	public readonly bool isListening
	public readonly EndPoint localEndpoint

	TCPListener TCPListener(EndPoint endPoint, u32 backlog = 0) // backlog: the connections the OS keeps waiting for accept; 0 is the largest the OS allows
	TCPListener TCPListener(string endPoint)                    // "host:port", with the largest backlog
	TCPListener TCPListener(string endPoint, u32 port, u32 backlog = 0)

	fun TCPStream accept(u32 timeOut = 720000) // Waits for an incoming connection (blocking), at most timeOut milliseconds (12 minutes by default): then the silent AcceptingConnectionsTimeoutException and null. 0 raises InvalidZeroTimeoutException (15.3)
	fun ->promise<TCPStream> acceptAsync() // The next incoming connection; the waiter owns the stream it receives
	fun close() // Stops listening; the streams it accepted stay open
}
```

A server that waits for clients and notes the quiet periods:

```
while stillAlive {
  TCPStream tcp = listener.accept(timeOut: 30000)
  if tcp == null {
    logger.add("No connections for 30 seconds")
    numSkippedConnection++
    continue
  }
  doSomething(tcp)
}
```



## UDPSocket

```
public readonly bool isBound // true if the socket is bound to a local port
public readonly EndPoint localEndpoint // local endpoint
public u32 timeOut = 30000 // timeout in milliseconds of the blocking operations (read, write); the async ones use the timeout of the wait. 0 raises InvalidZeroTimeoutException (15.3): there is no infinite wait

UDPSocket UDPSocket() // Creates an unbound socket (useful just for sending). Reading it before its first write raises NetworkException: nothing can arrive
UDPSocket UDPSocket(string endPoint) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(string endPoint, u32 port) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(IPAddress address) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(IPAddress address, u32 port) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(EndPoint endPoint) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.

```

| Definition | Description |
|---|---|
| `Datagram read(&arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>)` | Reads the next datagram into the buffer; gives its length and its sender, the same result as `receiveAsync`. Raises `ReadWriteTimedOutException` when no datagram arrives within `timeOut`. When length is 0 read does not block: it only checks whether a datagram can be taken, and gives `length` 0 and the sender when one is waiting, `length` `null` when none is |
| `write(EndPoint destination, arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>)` | Writes the slice as a single datagram to destination; raises `ReadWriteTimedOutException` when it cannot be sent within `timeOut` An unbound socket gets its local port from the OS at its first write; from then on the answers to it can be read | 
| `flush()` | Does nothing on UDP: a datagram is sent whole by `write`. It is there because `flush()` is expected on a socket |
| `close()` | Closes the socket and releases its resources |
| `promise<Datagram> receiveAsync(&arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>)` | Receives the next datagram into the buffer without blocking; the promise fires with its length and its sender. A length of 0 has no special meaning here (the check of `read` with length 0 is only for the blocking form) |
| `promise<uns> writeAsync(EndPoint destination, &arr<byte> buffer, uns start = 0, uns length = uns.MAX)` | Sends the slice as a single datagram to destination without blocking; buffer is locked until the promise fires with the number of bytes sent. Fails with a network exception on error. |

`struct Datagram { uns? length, EndPoint sender }`: what `read` and `receiveAsync` give; a struct of plain values, so a promise carries it.

## WebSocket
WebSockets run on top of TCP (usually initiated via an HTTP handshake on ports 80 or 443, or ws:// / wss://). Since it's message-oriented rather than raw byte-stream-oriented, the API sends and receives whole messages, text or binary (a message travels as one or more frames: the library joins the frames it receives and sends each message as one frame).

### Properties & Methods

```
public readonly bool isConnected // true if the WebSocket handshake completed successfully
public readonly string url // the target ws:// URL
public readonly EndPoint address // The ip and port of the connection
public u32 timeOut = 30000 // timeout in milliseconds of the blocking operations (the constructor, receives, sends); the async ones use the timeout of the wait. 0 raises InvalidZeroTimeoutException (15.3)

WebSocket WebSocket(string url, u32 timeOut = 30000) // Connects to a WebSocket server, handling the underlying TCP connection and HTTP upgrade handshake.
static ->promise<WebSocket> connectAsync(string url) // Connects without blocking; the waiter owns the WebSocket it receives
```

A blocking operation that runs past `timeOut` raises `ReadWriteTimedOutException` (`ConnectionTimedOutException` while connecting). When the server closes the connection, the receives give `null` (an array can be null without `?`), as `read` at the end of a stream, and `isConnected` becomes false when a blocking receive gives that `null` (an async receive cannot tell the WebSocket; its next receive gives `null` again). A blocking receive that times out leaves the message it waited for on its way: the next receive, blocking or async, gets it.

Exceptions: Can throw ConnectionRefusedException, ConnectionTimedOutException, or WebSocketHandshakeException. A `wss://` url raises NetworkInvalidAddressException until TLS is there (parked, see the end).

Text and binary messages arrive on the same connection, in the order they were sent. `receive` takes the next message of either kind; the typed calls expect one kind and raise `UnexpectedWebSocketBinaryInsteadOfTextException` (`receiveText`) or `UnexpectedWebSocketTextInsteadOfBinaryException` (`receiveBinary`), both `WrongWebSocketMessageTypeException`, when the next message is of the other kind: that message is not taken, the next `receive` gives it. An async typed form keeps nothing for the next receive: `receiveTextAsync` fails its promise with the exception, which holds the bytes of the binary message in its field `received`; `receiveBinaryAsync` does the same with the UTF-8 bytes of the text. Every receive gives a whole message.

Pings of the server are answered inside the receive calls, with nothing in the API.

`class WebSocketMessage { readonly WebSocketMessageKind kind, readonly string? text, readonly arr<byte> data }`, `enum WebSocketMessageKind { Text, Binary }`: what `receive` gives; `text` is set for a text message, `data` for a binary one.

| Definition | Description |
|---|---|
| `WebSocketMessage? receive()` | Blocks until the next message, text or binary, is received. |
| `promise<WebSocketMessage?> receiveAsync()` | The next message, text or binary, without blocking. |
| `string? receiveText()` | Blocks until a text message is received from the server. |
| `promise<string?> receiveTextAsync()` | The next text message, without blocking. |
| `arr<byte> receiveBinary()` | Blocks until a binary message is received. |
| `promise<arr<byte>> receiveBinaryAsync()` | The next binary message, whole, without blocking; `null` when the server closed the connection. |

| `sendText(string message)` | Sends a text message; raises the network exception on failure. |
| `promise<u64> sendTextAsync(string message)` | Sends a text message without blocking; the promise fires with the bytes of the message once the whole frame is handed to the OS. |
| `sendBinary(arr<byte> buffer, uns start = 0, uns length = <rest of buffer>)` | Sends a binary message; raises the network exception on failure. |
| `promise<u64> sendBinaryAsync(&arr<byte> buffer, uns start = 0, uns length = <rest of buffer>)` | Sends a binary message without blocking; the bytes are copied into the masked frame at once, so `buffer` is free again when the call returns; the promise fires with the bytes sent, once the whole frame is handed to the OS. |
| `close(u16 statusCode = 1000, string reason = "")` | Sends a WebSocket close frame and terminates the underlying TCP connection gracefully. |

## TLSStream
Inherits from `Root.IO.Stream`. Provides encrypted TLS communications on top of a `TCPStream`, using the OS certificate store by default to verify the peer.

```
TLSStream tls = TLSStream("example.com:443")
catch ConnectionRefusedException ex { }
catch ConnectionTimedOutException ex { }
catch NetworkInvalidAddressException ex { }
catch TLSCertificateException ex { }
catch TLSHandshakeException ex { }

TLSStream tls = TLSStream(anEndPoint, "example.com", timeOut: 6000) atEnd { tls.close() }

// Upgrade an existing TCPStream (takes ownership of tcp)
TLSStream tls = TLSStream(->tcp, "example.com")
```

The async forms of the connection:
- `promise<TLSStream> TLSStream.connectAsync(string address, bool verifyCert = true)`
- `promise<TLSStream> TLSStream.connectAsync(EndPoint endPoint, string serverName, bool verifyCert = true)`
- `promise<TLSStream> TLSStream.connectAsync(->TCPStream stream, string serverName, bool verifyCert = true)`

The promise gives the connected and handshaked `TLSStream`, or fails with `ConnectionRefusedException`, `NetworkInvalidAddressException`, `TLSCertificateException`, `TLSHandshakeException`, ... The waiter owns the stream it receives.

### Properties
```
public readonly bool isConnected // true if the TCP connection and TLS handshake succeeded
public u32 timeOut // timeout in milliseconds of the blocking operations (constructor/handshake, read, write); async ones use the wait timeout
public readonly EndPoint endPoint // connected endpoint
public readonly EndPoint localPoint // local endpoint
public readonly string serverName // SNI / expected certificate host name
public readonly bool isClosed // true if the connection was closed
```

### Methods
Some methods are inherited from `Root.IO.Stream`.

| Definition | Description |
|---|---|
| `uns? read(arr<byte> buffer, uns start = 0, uns length = uns.MAX, uns readAtLeast = 0)` | Decrypts and reads into the buffer; returns the number of bytes read, `0` if nothing is available, `null` at the end of the stream. When `readAtLeast` is `0`, `read` is a non-blocking call. |
| `promise<uns?> readAsync(&arr<byte> buffer, uns start = 0, uns length = uns.MAX, uns readAtLeast = 1)` | From `Root.IO.Stream`: reads decrypted bytes without blocking; the promise fires once at least `readAtLeast` bytes arrived, or with `null` at the end of the stream; fails with a network exception on error. |
| `uns write(arr<byte> buffer, uns start = 0, uns length = uns.MAX, uns writeAtLeast = 0)` | Encrypts and writes from the buffer; returns the number of plaintext bytes written. |
| `promise<uns> writeAsync(&arr<byte> buffer, uns start = 0, uns length = uns.MAX, uns writeAtLeast = uns.MAX)` | Encrypts and writes without blocking; `buffer` is locked until the promise fires with the number of plaintext bytes written (once at least `writeAtLeast` bytes are accepted). Fails with a network exception on error. |
| `byte? readByte()` | Reads one decrypted byte; `null` at the end of the stream. |
| `bool writeByte(byte value)` | Encrypts and writes one byte; `true` if the byte was written. |
| `flush()` | Flushes pending encrypted outgoing data immediately; checks if any wait is pending and can be completed. |
| `close()` | Sends a TLS `close_notify` alert and gracefully closes the underlying `TCPStream`. |

<!-- Add to Network exceptions table: -->
|  | TLSHandshakeException | TLS negotiation failed (unsupported protocol/cipher, malformed handshake, or connection closed during handshake). |
|  | TLSCertificateException | Peer certificate verification failed (untrusted CA, expired, revoked, or does not match `serverName`). |

## Things to decide and fix

First version (user 2026-12-09): TCP and UDP, `TCPListener` with a backlog, the WebSocket client over `ws://`, and an example program (NetworkExample).

Parked for a future release:
- TLS: `TLSStream` and `wss://` (a `WebSocket` given a `wss://` url fails until then).
- WebSocket server mode.
- The DNS forms that name a DNS server (see DNS, on hold).
- Pools of listeners and connections.

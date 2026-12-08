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
In case the DNS returns multiple addresses, the first one is used.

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

	TCPListener TCPListener(EndPoint endPoint)
	TCPListener TCPListener(string endPoint)
	TCPListener TCPListener(string endPoint, u32 port)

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
public const EndPoint localEndpoint // local endpoint

UDPSocket UDPSocket() // Creates an unbound socket (useful just for sending).
UDPSocket UDPSocket(string endPoint) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(string endPoint, u32 port) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(IPAddress address) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(IPAddress address, u32 port) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.
UDPSocket UDPSocket(EndPoint endPoint) // Creates and binds a socket to a local endpoint to listen for incoming datagrams.

```

| Definition | Description |
|---|---|
| `(uns? length, EndPoint sender) read(arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>)` | Reads into the buffer; returns the number of bytes read and the ip of the sender as tuple. When length is 0 read is a non blocking call |
| `write(arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>, EndPoint destination)` | Writes from the buffer to the destination IP address | 
| `flush()` | Sends pending outgoing data immediately, checks if any wait is pending |
| `close()` | Closes the socket and releases its resources |
| `promise<Datagram> receiveAsync(&arr<byte> buffer, uns start = 0, uns length = <rest of the buffer>)` | Receives the next datagram into the buffer without blocking; the promise fires with its length and its sender |
| `promise<uns> writeAsync(&arr<byte> buffer, uns start = 0, uns length = uns.MAX, EndPoint destination)` | Sends the slice as a single datagram to destination without blocking; buffer is locked until the promise fires with the number of bytes sent. Fails with a network exception on error. |

`struct Datagram { uns? length, EndPoint sender }`: what `receiveAsync` gives; a struct of plain values, so a promise carries it.

## WebSocket
WebSockets run on top of TCP (usually initiated via an HTTP handshake on ports 80 or 443, or ws:// / wss://). Since it's message-oriented rather than raw byte-stream-oriented, the API should reflect sending and receiving text or binary frames.

### Properties & Methods

```
public readonly bool isConnected // true if the WebSocket handshake completed successfully
public const string url // the target ws:// or wss:// URL
public const EndPoint address // The ip and port of the connection

WebSocket WebSocket(string url) // Connects to a WebSocket server, handling the underlying TCP connection and HTTP upgrade handshake.
```

Exceptions: Can throw ConnectionRefusedException, ConnectionTimedOutException, or WebSocketHandshakeException.

| Definition | Description |
|---|---|
| `string receiveText()` | Blocks until a text message frame is received from the server. |
| `promise<string> receiveTextAsync()` | The next text message frame, without blocking |
| `arr<byte> receiveBinary()` | Blocks until a binary message frame is received. |
| `promise<Frame> receiveBinaryAsync(&arr<byte> buffer, uns start = 0, uns length = <rest of buffer>)` | Receives the next part of a binary message into the buffer, without blocking. A message bigger than the buffer comes in several parts: each promise gives the length of its part, and `endOfMessage` is true on the last one |

`struct Frame { uns length, bool endOfMessage }`: what `receiveBinaryAsync` gives.
| `bool sendText(string message)` | Sends a text frame. |
| `bool sendBinary(arr<byte> buffer, uns start = 0, uns length = <rest of buffer>)` | Sends a binary data frame. |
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

- TLS: wss:// needs it, and nothing in the spec covers it. Is TLS in scope for this library, or ws:// only for now? Is TCPStream also used for TLS?
- Server side: TCPListener has no backlog. WebSocket has no server mode. Is a server in scope for first version?

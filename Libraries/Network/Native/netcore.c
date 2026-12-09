// netcore.c: the C shim of the Network library. It hides the differences of the OS sockets (Winsock on Windows, BSD sockets on
// Linux, macOS, Android and iOS) behind a few calls bound by sockets.dfbind.
// - Every socket is non-blocking: each wait is a poll with a timeout in milliseconds (a negative timeout waits forever).
// - A socket is an int64_t: the SOCKET of Windows or the file descriptor of POSIX; -1 is the invalid one.
// - Errors are written in err[2]: err[0] is one of the NC_* codes below (the same on every OS), err[1] the code of the system.
// - An address is 16 bytes in network order with its version apart (4 or 6); an IPv4 address uses the last 4 bytes.
// - The async calls (nc_*_async) end a Dflat PromiseSource (spec 22.9, dflat.h of the compiler's include folder) from one poll thread
//   of the process: fired with the result, or failed with an NC_* code that the Failure: function of sockets.dfbind turns into the
//   network exception.

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "dflat.h"

#if defined(_WIN32)
  #ifndef _WIN32_WINNT
    #define _WIN32_WINNT 0x0601                      // WSAPoll and inet_pton
  #endif
  #define WIN32_LEAN_AND_MEAN
  #include <winsock2.h>
  #include <ws2tcpip.h>
  #include <windows.h>
  #pragma comment(lib, "ws2_32.lib")
  typedef SOCKET nc_sock;
  #define NC_BAD INVALID_SOCKET
  #define nc_poll WSAPoll
  #define nc_closesock closesocket
  static int nc_errno(void) { return WSAGetLastError(); }
#else
  #include <sys/types.h>
  #include <sys/socket.h>
  #include <netinet/in.h>
  #include <netinet/tcp.h>
  #include <arpa/inet.h>
  #include <netdb.h>
  #include <poll.h>
  #include <fcntl.h>
  #include <unistd.h>
  #include <errno.h>
  #include <time.h>
  #include <pthread.h>
  typedef int nc_sock;
  #define NC_BAD (-1)
  #define nc_poll poll
  #define nc_closesock close
  static int nc_errno(void) { return errno; }
#endif

#if defined(MSG_NOSIGNAL)
  #define NC_SENDFLAGS MSG_NOSIGNAL                  // Linux, Android: a write to a closed peer gives EPIPE, not SIGPIPE
#else
  #define NC_SENDFLAGS 0                             // Windows has no SIGPIPE; macOS and iOS use SO_NOSIGPIPE on the socket
#endif

enum {
  NC_OK = 0,
  NC_REFUSED = 1,             // ConnectionRefusedException
  NC_CONNECT_TIMEOUT = 2,     // ConnectionTimedOutException
  NC_NET_UNREACHABLE = 3,     // NetworkUnreachableException
  NC_HOST_UNREACHABLE = 4,    // HostUnreachableException
  NC_ADDRESS_IN_USE = 5,      // AddressAlreadyInUseException
  NC_RESET = 6,               // ConnectionResetByPeerException
  NC_CLOSED = 7,              // UsingClosedSocketException
  NC_PEER_CLOSED = 8,         // UsingPeerClosedConnectionException
  NC_INVALID_ADDRESS = 9,     // NetworkInvalidAddressException
  NC_CANNOT_RESOLVE = 10,     // CannotResolveAddressException
  NC_NO_NETWORK = 11,         // NoAvailableNetworkException
  NC_DNS_UNREACHABLE = 12,    // DNSServerCannotBeContactedException
  NC_RW_TIMEOUT = 13,         // ReadWriteTimedOutException
  NC_OTHER = 99               // NetworkException
};

static int nc_code(int e) {
#if defined(_WIN32)
  switch (e) {
    case WSAECONNREFUSED: return NC_REFUSED;
    case WSAETIMEDOUT: return NC_CONNECT_TIMEOUT;
    case WSAENETUNREACH: return NC_NET_UNREACHABLE;
    case WSAENETDOWN: return NC_NO_NETWORK;
    case WSAEHOSTUNREACH: case WSAEHOSTDOWN: return NC_HOST_UNREACHABLE;
    case WSAEADDRINUSE: return NC_ADDRESS_IN_USE;
    case WSAECONNRESET: case WSAECONNABORTED: case WSAENETRESET: return NC_RESET;
    case WSAENOTSOCK: case WSAEBADF: return NC_CLOSED;
    case WSAESHUTDOWN: case WSAENOTCONN: return NC_PEER_CLOSED;
    case WSAEADDRNOTAVAIL: case WSAEAFNOSUPPORT: case WSAEFAULT: return NC_INVALID_ADDRESS;
  }
#else
  switch (e) {
    case ECONNREFUSED: return NC_REFUSED;
    case ETIMEDOUT: return NC_CONNECT_TIMEOUT;
    case ENETUNREACH: return NC_NET_UNREACHABLE;
    case ENETDOWN: return NC_NO_NETWORK;
    case EHOSTUNREACH: return NC_HOST_UNREACHABLE;
  #ifdef EHOSTDOWN
    case EHOSTDOWN: return NC_HOST_UNREACHABLE;
  #endif
    case EADDRINUSE: return NC_ADDRESS_IN_USE;
    case ECONNRESET: case ECONNABORTED: case ENETRESET: return NC_RESET;
    case EBADF: case ENOTSOCK: return NC_CLOSED;
    case EPIPE: case ENOTCONN: return NC_PEER_CLOSED;
  #ifdef ESHUTDOWN
    case ESHUTDOWN: return NC_PEER_CLOSED;
  #endif
    case EADDRNOTAVAIL: case EAFNOSUPPORT: case EFAULT: return NC_INVALID_ADDRESS;
  }
#endif
  return NC_OTHER;
}

static void nc_fail(int32_t* err, int code, int sys) {
  if (err) { err[0] = code; err[1] = sys; }
}

static void nc_failsys(int32_t* err) {
  int e = nc_errno();
  nc_fail(err, nc_code(e), e);
}

static int nc_would_block(int e) {
#if defined(_WIN32)
  return e == WSAEWOULDBLOCK || e == WSAEINPROGRESS;
#else
  return e == EWOULDBLOCK || e == EAGAIN || e == EINPROGRESS;
#endif
}

static int nc_interrupted(int e) {
#if defined(_WIN32)
  return e == WSAEINTR;
#else
  return e == EINTR;
#endif
}

// ---------------------------------------------------------------- startup (Winsock needs WSAStartup once)

#if defined(_WIN32)
static INIT_ONCE nc_once = INIT_ONCE_STATIC_INIT;
static int nc_startup_result = 0;
static BOOL CALLBACK nc_startup(PINIT_ONCE once, PVOID param, PVOID* ctx) {
  (void)once; (void)param; (void)ctx;
  WSADATA data;
  nc_startup_result = WSAStartup(MAKEWORD(2, 2), &data);
  return TRUE;
}
static int nc_ready(int32_t* err) {
  InitOnceExecuteOnce(&nc_once, nc_startup, NULL, NULL);
  if (nc_startup_result != 0) { nc_fail(err, NC_NO_NETWORK, nc_startup_result); return 0; }
  return 1;
}
#else
static int nc_ready(int32_t* err) { (void)err; return 1; }
#endif

// ---------------------------------------------------------------- time and waits

static int64_t nc_now_ms(void) {
#if defined(_WIN32)
  return (int64_t)GetTickCount64();
#else
  struct timespec ts;
  clock_gettime(CLOCK_MONOTONIC, &ts);
  return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
#endif
}

// waits until the socket can be read (POLLIN) or written (POLLOUT): 1 ready, 0 time out, -1 error (err written)
static int nc_wait(nc_sock s, short events, int32_t timeoutMs, int32_t* err) {
  int64_t deadline = timeoutMs < 0 ? 0 : nc_now_ms() + timeoutMs;
  for (;;) {
    int left = -1;
    if (timeoutMs >= 0) {
      int64_t rest = deadline - nc_now_ms();
      left = rest < 0 ? 0 : (int)rest;
    }
    struct pollfd p;
    p.fd = s;
    p.events = events;
    p.revents = 0;
    int r = nc_poll(&p, 1, left);
    if (r > 0) return 1;                             // POLLERR and POLLHUP too: the next call gives the error or the end
    if (r == 0) return 0;
    int e = nc_errno();
    if (nc_interrupted(e)) continue;
    nc_fail(err, nc_code(e), e);
    return -1;
  }
}

static int nc_nonblocking(nc_sock s) {
#if defined(_WIN32)
  u_long on = 1;
  return ioctlsocket(s, FIONBIO, &on) == 0;
#else
  int flags = fcntl(s, F_GETFL, 0);
  return flags >= 0 && fcntl(s, F_SETFL, flags | O_NONBLOCK) == 0;
#endif
}

// the options every socket gets: non-blocking, no SIGPIPE (Apple), no delay of small writes
static int nc_prepare(nc_sock s, int32_t* err) {
  if (!nc_nonblocking(s)) { nc_failsys(err); return 0; }
#if defined(SO_NOSIGPIPE)
  int one = 1;
  setsockopt(s, SOL_SOCKET, SO_NOSIGPIPE, (const char*)&one, sizeof one);
#endif
  int nodelay = 1;
  setsockopt(s, IPPROTO_TCP, TCP_NODELAY, (const char*)&nodelay, sizeof nodelay);
  return 1;
}

// the options of a UDP socket: non-blocking; on Windows a datagram sent to a port nobody listens on does not fail the next receive
// (SIO_UDP_CONNRESET off: without it the ICMP answer makes recvfrom give WSAECONNRESET)
static int nc_prepare_udp(nc_sock s, int32_t* err) {
  if (!nc_nonblocking(s)) { nc_failsys(err); return 0; }
#if defined(_WIN32)
  #ifndef SIO_UDP_CONNRESET
    #define SIO_UDP_CONNRESET _WSAIOW(IOC_VENDOR, 12)
  #endif
  BOOL off = FALSE;
  DWORD unused = 0;
  WSAIoctl(s, SIO_UDP_CONNRESET, &off, sizeof off, NULL, 0, &unused, NULL, NULL);
#endif
  return 1;
}

// a datagram received by an async call: the C layout of RawDatagram (struct<fixed> of sockets.dfbind)
typedef struct {
  uint64_t length;
  int32_t version;
  uint32_t port;
  uint8_t addr[16];
} nc_dgram;

// ---------------------------------------------------------------- addresses

static socklen_t nc_sockaddr(const uint8_t* addr, int32_t version, uint32_t port, struct sockaddr_storage* out) {
  memset(out, 0, sizeof *out);
  if (version == 6) {
    struct sockaddr_in6* a = (struct sockaddr_in6*)out;
    a->sin6_family = AF_INET6;
    a->sin6_port = htons((uint16_t)port);
    memcpy(&a->sin6_addr, addr, 16);
    return (socklen_t)sizeof *a;
  }
  struct sockaddr_in* a = (struct sockaddr_in*)out;
  a->sin_family = AF_INET;
  a->sin_port = htons((uint16_t)port);
  memcpy(&a->sin_addr, addr + 12, 4);
  return (socklen_t)sizeof *a;
}

// writes the address of a sockaddr into addr[16], its version and its port; 0 when it is not IPv4 or IPv6
static int nc_fromsockaddr(const struct sockaddr* sa, uint8_t* addr, int32_t* version, uint32_t* port) {
  memset(addr, 0, 16);
  if (sa->sa_family == AF_INET6) {
    const struct sockaddr_in6* a = (const struct sockaddr_in6*)sa;
    memcpy(addr, &a->sin6_addr, 16);
    if (version) *version = 6;
    if (port) *port = ntohs(a->sin6_port);
    return 1;
  }
  if (sa->sa_family == AF_INET) {
    const struct sockaddr_in* a = (const struct sockaddr_in*)sa;
    memcpy(addr + 12, &a->sin_addr, 4);
    if (version) *version = 4;
    if (port) *port = ntohs(a->sin_port);
    return 1;
  }
  return 0;
}

// ---------------------------------------------------------------- the calls bound by sockets.dfbind

// connects to addr:port; waits at most timeoutMs. The socket, or -1 with err written
int64_t nc_connect(const uint8_t* addr, int32_t version, uint32_t port, int32_t timeoutMs, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (!nc_ready(err)) return -1;
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail(err, NC_INVALID_ADDRESS, 0); return -1; }
  struct sockaddr_storage sa;
  socklen_t len = nc_sockaddr(addr, version, port, &sa);
  nc_sock s = socket(sa.ss_family, SOCK_STREAM, IPPROTO_TCP);
  if (s == NC_BAD) { nc_failsys(err); return -1; }
  if (!nc_prepare(s, err)) { nc_closesock(s); return -1; }
  if (connect(s, (struct sockaddr*)&sa, len) != 0) {
    int e = nc_errno();
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); nc_closesock(s); return -1; }
    int r = nc_wait(s, POLLOUT, timeoutMs, err);
    if (r == 0) { nc_fail(err, NC_CONNECT_TIMEOUT, 0); nc_closesock(s); return -1; }
    if (r < 0) { nc_closesock(s); return -1; }
    int soerr = 0;
    socklen_t solen = sizeof soerr;
    getsockopt(s, SOL_SOCKET, SO_ERROR, (char*)&soerr, &solen);
    if (soerr != 0) { nc_fail(err, nc_code(soerr), soerr); nc_closesock(s); return -1; }
  }
  return (int64_t)s;
}

// a socket bound to addr:port that listens. The socket, or -1 with err written
int64_t nc_listen(const uint8_t* addr, int32_t version, uint32_t port, int32_t backlog, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (!nc_ready(err)) return -1;
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail(err, NC_INVALID_ADDRESS, 0); return -1; }
  struct sockaddr_storage sa;
  socklen_t len = nc_sockaddr(addr, version, port, &sa);
  nc_sock s = socket(sa.ss_family, SOCK_STREAM, IPPROTO_TCP);
  if (s == NC_BAD) { nc_failsys(err); return -1; }
#if !defined(_WIN32)
  int one = 1;                                       // a restarted server can bind again at once (on Windows this would let two bind)
  setsockopt(s, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
#endif
  if (!nc_prepare(s, err)) { nc_closesock(s); return -1; }
  if (bind(s, (struct sockaddr*)&sa, len) != 0 || listen(s, backlog > 0 ? backlog : SOMAXCONN) != 0) {
    nc_failsys(err);
    nc_closesock(s);
    return -1;
  }
  return (int64_t)s;
}

// the next connection of a listening socket; waits at most timeoutMs. The socket, or -1 with err written (NC_RW_TIMEOUT on time out)
int64_t nc_accept(int64_t listener, int32_t timeoutMs, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (listener < 0) { nc_fail(err, NC_CLOSED, 0); return -1; }
  for (;;) {
    nc_sock s = accept((nc_sock)listener, NULL, NULL);
    if (s != NC_BAD) {
      if (!nc_prepare(s, err)) { nc_closesock(s); return -1; }
      return (int64_t)s;
    }
    int e = nc_errno();
    if (nc_interrupted(e)) continue;
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); return -1; }
    int r = nc_wait((nc_sock)listener, POLLIN, timeoutMs, err);
    if (r == 0) { nc_fail(err, NC_RW_TIMEOUT, 0); return -1; }
    if (r < 0) return -1;
  }
}

// reads at most len bytes into buf + start; waits at most timeoutMs for the first byte (0: does not wait).
// The bytes read (> 0), 0 at the end of the stream, -1 with err written, -2 when nothing arrived in time
int64_t nc_recv(int64_t s, uint8_t* buf, uint64_t start, uint64_t len, int32_t timeoutMs, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (s < 0) { nc_fail(err, NC_CLOSED, 0); return -1; }
  if (len > 0x40000000u) len = 0x40000000u;          // one call moves at most 1 GiB (int on Windows)
  for (;;) {
#if defined(_WIN32)
    int got = recv((nc_sock)s, (char*)buf + start, (int)len, 0);
#else
    ssize_t got = recv((nc_sock)s, buf + start, (size_t)len, 0);
#endif
    if (got >= 0) return (int64_t)got;
    int e = nc_errno();
    if (nc_interrupted(e)) continue;
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); return -1; }
    if (timeoutMs == 0) return -2;
    int r = nc_wait((nc_sock)s, POLLIN, timeoutMs, err);
    if (r == 0) return -2;
    if (r < 0) return -1;
  }
}

// writes at most len bytes from buf + start; waits at most timeoutMs for room (0: does not wait).
// The bytes written (> 0), -1 with err written, -2 when no byte could be written in time
int64_t nc_send(int64_t s, const uint8_t* buf, uint64_t start, uint64_t len, int32_t timeoutMs, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (s < 0) { nc_fail(err, NC_CLOSED, 0); return -1; }
  if (len == 0) return 0;
  if (len > 0x40000000u) len = 0x40000000u;
  for (;;) {
#if defined(_WIN32)
    int sent = send((nc_sock)s, (const char*)buf + start, (int)len, NC_SENDFLAGS);
#else
    ssize_t sent = send((nc_sock)s, buf + start, (size_t)len, NC_SENDFLAGS);
#endif
    if (sent >= 0) return (int64_t)sent;
    int e = nc_errno();
    if (nc_interrupted(e)) continue;
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); return -1; }
    if (timeoutMs == 0) return -2;
    int r = nc_wait((nc_sock)s, POLLOUT, timeoutMs, err);
    if (r == 0) return -2;
    if (r < 0) return -1;
  }
}

// a UDP socket for addresses of version (4 or 6), bound to addr:port when bindIt is not 0. The socket, or -1 with err written
int64_t nc_udp(const uint8_t* addr, int32_t version, uint32_t port, int32_t bindIt, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (!nc_ready(err)) return -1;
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail(err, NC_INVALID_ADDRESS, 0); return -1; }
  struct sockaddr_storage sa;
  socklen_t len = nc_sockaddr(addr, version, port, &sa);
  nc_sock s = socket(sa.ss_family, SOCK_DGRAM, IPPROTO_UDP);
  if (s == NC_BAD) { nc_failsys(err); return -1; }
  if (!nc_prepare_udp(s, err)) { nc_closesock(s); return -1; }
  if (bindIt && bind(s, (struct sockaddr*)&sa, len) != 0) { nc_failsys(err); nc_closesock(s); return -1; }
  return (int64_t)s;
}

// a datagram too large for the buffer: Windows fails with WSAEMSGSIZE after filling the buffer, POSIX cuts it silently
static int nc_truncated(int e) {
#if defined(_WIN32)
  return e == WSAEMSGSIZE;
#else
  (void)e;
  return 0;
#endif
}

// receives the next datagram into buf + start, at most len bytes (the rest of a larger one is lost), and its sender into addr[16],
// version and port; waits at most timeoutMs (0: does not wait). len 0 only checks whether a datagram can be taken: it stays queued.
// The bytes received (>= 0, 0 when len is 0), -1 with err written, -2 when nothing arrived in time
int64_t nc_recvfrom(int64_t s, uint8_t* buf, uint64_t start, uint64_t len, int32_t timeoutMs, uint8_t* addr, int32_t* version,
    uint32_t* port, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  memset(addr, 0, 16);
  *version = 4;
  *port = 0;
  if (s < 0) { nc_fail(err, NC_CLOSED, 0); return -1; }
  if (len > 0x40000000u) len = 0x40000000u;
  char peek[1];
  for (;;) {
    struct sockaddr_storage from;
    socklen_t fromlen = sizeof from;
    memset(&from, 0, sizeof from);
#if defined(_WIN32)
    int got = len == 0 ? recvfrom((nc_sock)s, peek, 1, MSG_PEEK, (struct sockaddr*)&from, &fromlen)
                       : recvfrom((nc_sock)s, (char*)buf + start, (int)len, 0, (struct sockaddr*)&from, &fromlen);
#else
    ssize_t got = len == 0 ? recvfrom((nc_sock)s, peek, 1, MSG_PEEK, (struct sockaddr*)&from, &fromlen)
                           : recvfrom((nc_sock)s, buf + start, (size_t)len, 0, (struct sockaddr*)&from, &fromlen);
#endif
    int e = got < 0 ? nc_errno() : 0;
    if (got >= 0 || nc_truncated(e)) {
      nc_fromsockaddr((struct sockaddr*)&from, addr, version, port);
      if (len == 0) return 0;
      return got >= 0 ? (int64_t)got : (int64_t)len;
    }
    if (nc_interrupted(e)) continue;
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); return -1; }
    if (timeoutMs == 0) return -2;
    int r = nc_wait((nc_sock)s, POLLIN, timeoutMs, err);
    if (r == 0) return -2;
    if (r < 0) return -1;
  }
}

// sends buf + start, len bytes, as one datagram to addr:port; waits at most timeoutMs for room.
// The bytes sent, -1 with err written, -2 when it could not be sent in time
int64_t nc_sendto(int64_t s, const uint8_t* buf, uint64_t start, uint64_t len, const uint8_t* addr, int32_t version, uint32_t port,
    int32_t timeoutMs, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (s < 0) { nc_fail(err, NC_CLOSED, 0); return -1; }
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail(err, NC_INVALID_ADDRESS, 0); return -1; }
  if (len > 0x40000000u) len = 0x40000000u;
  struct sockaddr_storage sa;
  socklen_t salen = nc_sockaddr(addr, version, port, &sa);
  for (;;) {
#if defined(_WIN32)
    int sent = sendto((nc_sock)s, (const char*)buf + start, (int)len, 0, (struct sockaddr*)&sa, salen);
#else
    ssize_t sent = sendto((nc_sock)s, buf + start, (size_t)len, NC_SENDFLAGS, (struct sockaddr*)&sa, salen);
#endif
    if (sent >= 0) return (int64_t)sent;
    int e = nc_errno();
    if (nc_interrupted(e)) continue;
    if (!nc_would_block(e)) { nc_fail(err, nc_code(e), e); return -1; }
    if (timeoutMs == 0) return -2;
    int r = nc_wait((nc_sock)s, POLLOUT, timeoutMs, err);
    if (r == 0) return -2;
    if (r < 0) return -1;
  }
}

static void nc_async_cancel(int64_t s);

// closes a socket, failing its pending async operations with NC_CLOSED; 0, or the code of the system
int32_t nc_close(int64_t s) {
  if (s < 0) return 0;
  nc_async_cancel(s);
  return nc_closesock((nc_sock)s) == 0 ? 0 : nc_errno();
}

// the local (peer 0) or remote (peer 1) address of a socket into addr[16], its version and port; 1, or 0 when unknown
int32_t nc_endpoint(int64_t s, int32_t peer, uint8_t* addr, int32_t* version, uint32_t* port) {
  struct sockaddr_storage sa;
  socklen_t len = sizeof sa;
  memset(addr, 0, 16);
  *version = 4;
  *port = 0;
  if (s < 0) return 0;
  int r = peer ? getpeername((nc_sock)s, (struct sockaddr*)&sa, &len) : getsockname((nc_sock)s, (struct sockaddr*)&sa, &len);
  if (r != 0) return 0;
  return nc_fromsockaddr((struct sockaddr*)&sa, addr, version, port);
}

// the addresses of a host name or of an address written as text, by the resolver of the OS. Each address takes 17 bytes of out:
// its version (4 or 6), then its 16 bytes. The number of addresses written (at most max), or -1 with err written
int32_t nc_resolve(const char* host, uint8_t* out, int32_t max, int32_t* err) {
  nc_fail(err, NC_OK, 0);
  if (!nc_ready(err)) return -1;
  if (host == NULL || host[0] == 0) { nc_fail(err, NC_INVALID_ADDRESS, 0); return -1; }
  struct addrinfo hints;
  memset(&hints, 0, sizeof hints);
  hints.ai_family = AF_UNSPEC;
  hints.ai_socktype = SOCK_STREAM;                   // one entry per address, not one per socket type
  struct addrinfo* list = NULL;
  int r = getaddrinfo(host, NULL, &hints, &list);
  if (r != 0) {
    int code = NC_CANNOT_RESOLVE;
    if (r == EAI_AGAIN || r == EAI_FAIL) code = NC_DNS_UNREACHABLE;
#if defined(EAI_SYSTEM)
    if (r == EAI_SYSTEM) { int e = nc_errno(); nc_fail(err, nc_code(e), e); return -1; }
#endif
    nc_fail(err, code, r);
    return -1;
  }
  int32_t count = 0;
  for (struct addrinfo* a = list; a != NULL && count < max; a = a->ai_next) {
    uint8_t one[16];
    int32_t version = 0;
    if (!nc_fromsockaddr(a->ai_addr, one, &version, NULL)) continue;
    int seen = 0;
    for (int32_t i = 0; i < count && !seen; i++)
      seen = out[i * 17] == (uint8_t)version && memcmp(out + i * 17 + 1, one, 16) == 0;
    if (seen) continue;
    out[count * 17] = (uint8_t)version;
    memcpy(out + count * 17 + 1, one, 16);
    count++;
  }
  freeaddrinfo(list);
  if (count == 0) { nc_fail(err, NC_CANNOT_RESOLVE, 0); return -1; }
  return count;
}

// an address written as text ("127.0.0.1", "::1") into addr[16] and its version, without asking a DNS; 1, or 0 when it is not one
int32_t nc_parse(const char* text, uint8_t* addr, int32_t* version) {
  memset(addr, 0, 16);
  if (text == NULL) return 0;
  if (inet_pton(AF_INET, text, addr + 12) == 1) { *version = 4; return 1; }
  if (inet_pton(AF_INET6, text, addr) == 1) { *version = 6; return 1; }
  memset(addr, 0, 16);
  return 0;
}

// ---------------------------------------------------------------- async operations: one poll thread for the process

enum { NC_OP_CONNECT, NC_OP_ACCEPT, NC_OP_RECV, NC_OP_SEND, NC_OP_RECVFROM, NC_OP_SENDTO };

static const char* nc_what(int kind) {
  switch (kind) {
    case NC_OP_CONNECT: return "Connecting";
    case NC_OP_ACCEPT: return "Accepting";
    case NC_OP_RECV: case NC_OP_RECVFROM: return "Reading";
  }
  return "Writing";
}

typedef struct nc_op {
  struct nc_op* next;
  uint64_t serial;              // found again by it after the poll: a socket closed and reused meanwhile is never mistaken
  nc_sock s;
  int kind;
  uint8_t* buf;                 // RECV, SEND: the array held by the source (spec 22.9), from start
  uint64_t len, atLeast, done;
  dflat_promisesource* src;
  struct sockaddr_storage to;   // SENDTO: the destination
  socklen_t tolen;
} nc_op;

typedef struct {                // an operation that ends, ended outside the lock
  dflat_promisesource* src;
  int fail;                     // 0 fired, else the NC_* code
  int sys;
  int isNull;                   // a u64? fired null (the end of the stream)
  int64_t value;
  int isDgram;                  // fired with dgram (a RawDatagram), not value
  nc_dgram dgram;
  const char* what;             // the operation, the start of the message of a failure
} nc_end;

#if defined(_WIN32)
static SRWLOCK nc_lock = SRWLOCK_INIT;
static void nc_lock_take(void) { AcquireSRWLockExclusive(&nc_lock); }
static void nc_lock_give(void) { ReleaseSRWLockExclusive(&nc_lock); }
static INIT_ONCE nc_thread_once = INIT_ONCE_STATIC_INIT;
static nc_sock nc_wake_in = NC_BAD, nc_wake_out = NC_BAD;   // a UDP socket connected to itself
#else
static pthread_mutex_t nc_lock = PTHREAD_MUTEX_INITIALIZER;
static void nc_lock_take(void) { pthread_mutex_lock(&nc_lock); }
static void nc_lock_give(void) { pthread_mutex_unlock(&nc_lock); }
static pthread_once_t nc_thread_once = PTHREAD_ONCE_INIT;
static int nc_wake_in = -1, nc_wake_out = -1;               // a pipe
#endif

static nc_op* nc_ops = NULL;
static uint64_t nc_serial = 0;
static int nc_thread_ok = 0;

static void nc_end_one(const nc_end* e) {
  if (e->fail) {
    dflat_promisefail(e->src, e->fail, e->what ? e->what : "Network operation");
  } else if (e->isDgram) {
    dflat_promisefire(e->src, &e->dgram);
  } else if (e->isNull) {
    dflat_promisefire(e->src, NULL);
  } else {
    dflat_promisefire(e->src, &e->value);
  }
}

static void nc_wake(void) {
  char one = 1;
#if defined(_WIN32)
  if (nc_wake_out != NC_BAD) send(nc_wake_out, &one, 1, 0);
#else
  if (nc_wake_out >= 0) { ssize_t r = write(nc_wake_out, &one, 1); (void)r; }
#endif
}

static void nc_wake_drain(void) {
  char sink[64];
#if defined(_WIN32)
  while (recv(nc_wake_in, sink, sizeof sink, 0) > 0) { }
#else
  while (read(nc_wake_in, sink, sizeof sink) > 0) { }
#endif
}

// one step of an operation whose socket is ready: 1 when it ended (e written), 0 when it waits again
static int nc_progress(nc_op* op, nc_end* e) {
  e->src = op->src;
  e->fail = 0;
  e->sys = 0;
  e->isNull = 0;
  e->value = 0;
  e->isDgram = 0;
  e->what = nc_what(op->kind);
  switch (op->kind) {
    case NC_OP_CONNECT: {
      int soerr = 0;
      socklen_t solen = sizeof soerr;
      getsockopt(op->s, SOL_SOCKET, SO_ERROR, (char*)&soerr, &solen);
      if (soerr != 0) { nc_closesock(op->s); e->fail = nc_code(soerr); e->sys = soerr; return 1; }
      e->value = (int64_t)op->s;
      return 1;
    }
    case NC_OP_ACCEPT: {
      nc_sock a = accept(op->s, NULL, NULL);
      if (a == NC_BAD) {
        int er = nc_errno();
        if (nc_would_block(er) || nc_interrupted(er)) return 0;
        e->fail = nc_code(er); e->sys = er; return 1;
      }
      int32_t err[2];
      if (!nc_prepare(a, err)) { nc_closesock(a); e->fail = err[0]; e->sys = err[1]; return 1; }
      e->value = (int64_t)a;
      return 1;
    }
    case NC_OP_RECV: {
      while (op->done < op->len) {
        uint64_t want = op->len - op->done;
        if (want > 0x40000000u) want = 0x40000000u;
#if defined(_WIN32)
        int got = recv(op->s, (char*)op->buf + op->done, (int)want, 0);
#else
        ssize_t got = recv(op->s, op->buf + op->done, (size_t)want, 0);
#endif
        if (got > 0) { op->done += (uint64_t)got; if (op->done >= op->atLeast) break; continue; }
        if (got == 0) {                                    // the end of the stream: what arrived, or null
          if (op->done == 0) e->isNull = 1; else e->value = (int64_t)op->done;
          return 1;
        }
        int er = nc_errno();
        if (nc_interrupted(er)) continue;
        if (nc_would_block(er)) break;
        e->fail = nc_code(er); e->sys = er; return 1;
      }
      if (op->done >= op->atLeast) { e->value = (int64_t)op->done; return 1; }
      return 0;
    }
    case NC_OP_SEND: {
      while (op->done < op->len) {
        uint64_t want = op->len - op->done;
        if (want > 0x40000000u) want = 0x40000000u;
#if defined(_WIN32)
        int sent = send(op->s, (const char*)op->buf + op->done, (int)want, NC_SENDFLAGS);
#else
        ssize_t sent = send(op->s, op->buf + op->done, (size_t)want, NC_SENDFLAGS);
#endif
        if (sent >= 0) { op->done += (uint64_t)sent; continue; }
        int er = nc_errno();
        if (nc_interrupted(er)) continue;
        if (nc_would_block(er)) break;
        e->fail = nc_code(er); e->sys = er; return 1;
      }
      if (op->done >= op->atLeast) { e->value = (int64_t)op->done; return 1; }
      return 0;
    }
    case NC_OP_RECVFROM: {
      for (;;) {
        struct sockaddr_storage from;
        socklen_t fromlen = sizeof from;
        memset(&from, 0, sizeof from);
        uint64_t want = op->len > 0x40000000u ? 0x40000000u : op->len;
#if defined(_WIN32)
        int got = recvfrom(op->s, (char*)op->buf, (int)want, 0, (struct sockaddr*)&from, &fromlen);
#else
        ssize_t got = recvfrom(op->s, op->buf, (size_t)want, 0, (struct sockaddr*)&from, &fromlen);
#endif
        int er = got < 0 ? nc_errno() : 0;
        if (got >= 0 || nc_truncated(er)) {
          memset(&e->dgram, 0, sizeof e->dgram);
          e->dgram.length = got >= 0 ? (uint64_t)got : want;
          nc_fromsockaddr((struct sockaddr*)&from, e->dgram.addr, &e->dgram.version, &e->dgram.port);
          e->isDgram = 1;
          return 1;
        }
        if (nc_interrupted(er)) continue;
        if (nc_would_block(er)) return 0;
        e->fail = nc_code(er); e->sys = er; return 1;
      }
    }
    case NC_OP_SENDTO: {
      for (;;) {
        uint64_t want = op->len > 0x40000000u ? 0x40000000u : op->len;
#if defined(_WIN32)
        int sent = sendto(op->s, (const char*)op->buf, (int)want, 0, (struct sockaddr*)&op->to, op->tolen);
#else
        ssize_t sent = sendto(op->s, op->buf, (size_t)want, NC_SENDFLAGS, (struct sockaddr*)&op->to, op->tolen);
#endif
        if (sent >= 0) { e->value = (int64_t)sent; return 1; }
        int er = nc_errno();
        if (nc_interrupted(er)) continue;
        if (nc_would_block(er)) return 0;
        e->fail = nc_code(er); e->sys = er; return 1;
      }
    }
  }
  return 0;
}

#if defined(_WIN32)
static DWORD WINAPI nc_poll_thread(LPVOID unused) {
  (void)unused;
#else
static void* nc_poll_thread(void* unused) {
  (void)unused;
#endif
  struct pollfd* fds = NULL;
  uint64_t* serials = NULL;
  size_t cap = 0;
  for (;;) {
    nc_lock_take();
    size_t n = 0;
    for (nc_op* op = nc_ops; op != NULL; op = op->next) n++;
    if (n + 1 > cap) {
      cap = (n + 1) * 2;
      fds = (struct pollfd*)realloc(fds, cap * sizeof *fds);
      serials = (uint64_t*)realloc(serials, cap * sizeof *serials);
    }
    fds[0].fd = nc_wake_in;
    fds[0].events = POLLIN;
    fds[0].revents = 0;
    size_t i = 1;
    for (nc_op* op = nc_ops; op != NULL; op = op->next, i++) {
      fds[i].fd = op->s;
      fds[i].events = (op->kind == NC_OP_CONNECT || op->kind == NC_OP_SEND || op->kind == NC_OP_SENDTO) ? POLLOUT : POLLIN;
      fds[i].revents = 0;
      serials[i] = op->serial;
    }
    nc_lock_give();
    int r = nc_poll(fds, (unsigned long)(n + 1), 1000);
    if (r <= 0) continue;
    if (fds[0].revents) nc_wake_drain();
    for (size_t k = 1; k <= n; k++) {
      if (fds[k].revents == 0) continue;
      nc_end e;
      int ended = 0;
      nc_lock_take();
      for (nc_op** at = &nc_ops; *at != NULL; at = &(*at)->next) {
        if ((*at)->serial != serials[k]) continue;
        nc_op* op = *at;
        if (nc_progress(op, &e)) {
          *at = op->next;
          free(op);
          ended = 1;
        }
        break;
      }
      nc_lock_give();
      if (ended) nc_end_one(&e);
    }
  }
#if defined(_WIN32)
  return 0;
#else
  return NULL;
#endif
}

#if defined(_WIN32)
static BOOL CALLBACK nc_thread_start(PINIT_ONCE once, PVOID param, PVOID* ctx) {
  (void)once; (void)param; (void)ctx;
  if (!nc_ready(NULL)) return TRUE;
  nc_sock w = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
  struct sockaddr_in a;
  memset(&a, 0, sizeof a);
  a.sin_family = AF_INET;
  a.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
  int alen = sizeof a;
  if (w == NC_BAD || bind(w, (struct sockaddr*)&a, sizeof a) != 0 || getsockname(w, (struct sockaddr*)&a, &alen) != 0
      || connect(w, (struct sockaddr*)&a, sizeof a) != 0 || !nc_nonblocking(w)) {
    return TRUE;
  }
  nc_wake_in = w;
  nc_wake_out = w;
  HANDLE t = CreateThread(NULL, 0, nc_poll_thread, NULL, 0, NULL);
  if (t != NULL) { CloseHandle(t); nc_thread_ok = 1; }
  return TRUE;
}
static int nc_thread_ready(void) { InitOnceExecuteOnce(&nc_thread_once, nc_thread_start, NULL, NULL); return nc_thread_ok; }
#else
static void nc_thread_start(void) {
  int p[2];
  if (pipe(p) != 0) return;
  fcntl(p[0], F_SETFL, fcntl(p[0], F_GETFL, 0) | O_NONBLOCK);
  fcntl(p[1], F_SETFL, fcntl(p[1], F_GETFL, 0) | O_NONBLOCK);
  nc_wake_in = p[0];
  nc_wake_out = p[1];
  pthread_t t;
  if (pthread_create(&t, NULL, nc_poll_thread, NULL) == 0) { pthread_detach(t); nc_thread_ok = 1; }
}
static int nc_thread_ready(void) { pthread_once(&nc_thread_once, nc_thread_start); return nc_thread_ok; }
#endif

// queues an operation for the poll thread, or ends its source at once when the thread cannot run
static void nc_queue_to(nc_sock s, int kind, uint8_t* buf, uint64_t len, uint64_t atLeast, uint64_t done, dflat_promisesource* src,
    const struct sockaddr_storage* to, socklen_t tolen) {
  if (!nc_thread_ready()) { dflat_promisefail(src, NC_OTHER, "Starting the network thread"); return; }
  nc_op* op = (nc_op*)calloc(1, sizeof *op);
  if (op == NULL) { dflat_promisefail(src, NC_OTHER, "Queuing a network operation"); return; }
  op->s = s;
  op->kind = kind;
  op->buf = buf;
  op->len = len;
  op->atLeast = atLeast;
  op->done = done;
  op->src = src;
  if (to != NULL) { op->to = *to; op->tolen = tolen; }
  nc_lock_take();
  op->serial = ++nc_serial;
  op->next = nc_ops;
  nc_ops = op;
  nc_lock_give();
  nc_wake();
}

static void nc_queue(nc_sock s, int kind, uint8_t* buf, uint64_t len, uint64_t atLeast, uint64_t done, dflat_promisesource* src) {
  nc_queue_to(s, kind, buf, len, atLeast, done, src, NULL, 0);
}

// the pending operations of a socket that closes fail with NC_CLOSED
static void nc_async_cancel(int64_t s) {
  nc_op* cancelled = NULL;
  nc_lock_take();
  for (nc_op** at = &nc_ops; *at != NULL; ) {
    if ((int64_t)(*at)->s == s && (*at)->kind != NC_OP_CONNECT) {
      nc_op* op = *at;
      *at = op->next;
      op->next = cancelled;
      cancelled = op;
    } else {
      at = &(*at)->next;
    }
  }
  nc_lock_give();
  while (cancelled != NULL) {
    nc_op* next = cancelled->next;
    dflat_promisefail(cancelled->src, NC_CLOSED, nc_what(cancelled->kind));
    free(cancelled);
    cancelled = next;
  }
}

static void nc_fail_now(dflat_promisesource* src, int code, int sys, const char* what) {
  nc_end e;
  memset(&e, 0, sizeof e);
  e.src = src;
  e.fail = code;
  e.sys = sys;
  e.what = what;
  nc_end_one(&e);
}

// connects to addr:port; the source fires with the socket, or fails (the OS gives up a connection that gets no answer)
void nc_connect_async(const uint8_t* addr, int32_t version, uint32_t port, dflat_promisesource* src) {
  int32_t err[2] = { 0, 0 };
  if (!nc_ready(err)) { nc_fail_now(src, err[0], err[1], "Connecting"); return; }
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail_now(src, NC_INVALID_ADDRESS, 0, "Connecting"); return; }
  struct sockaddr_storage sa;
  socklen_t len = nc_sockaddr(addr, version, port, &sa);
  nc_sock s = socket(sa.ss_family, SOCK_STREAM, IPPROTO_TCP);
  if (s == NC_BAD) { int e = nc_errno(); nc_fail_now(src, nc_code(e), e, "Connecting"); return; }
  if (!nc_prepare(s, err)) { nc_closesock(s); nc_fail_now(src, err[0], err[1], "Connecting"); return; }
  if (connect(s, (struct sockaddr*)&sa, len) == 0) {
    int64_t value = (int64_t)s;
    dflat_promisefire(src, &value);
    return;
  }
  int e = nc_errno();
  if (!nc_would_block(e)) { nc_closesock(s); nc_fail_now(src, nc_code(e), e, "Connecting"); return; }
  nc_queue(s, NC_OP_CONNECT, NULL, 0, 0, 0, src);
}

// the next connection of a listening socket; the source fires with its socket
void nc_accept_async(int64_t listener, dflat_promisesource* src) {
  if (listener < 0) { nc_fail_now(src, NC_CLOSED, 0, "Accepting"); return; }
  nc_queue((nc_sock)listener, NC_OP_ACCEPT, NULL, 0, 0, 0, src);
}

// reads into buf + start, at most len bytes; fires with the bytes read once at least atLeast arrived (0: at once, with what is there),
// or null at the end of the stream before any byte
void nc_recv_async(int64_t s, uint8_t* buf, uint64_t start, uint64_t len, uint64_t atLeast, dflat_promisesource* src) {
  if (s < 0) { nc_fail_now(src, NC_CLOSED, 0, "Reading"); return; }
  nc_op op;
  memset(&op, 0, sizeof op);
  op.s = (nc_sock)s;
  op.kind = NC_OP_RECV;
  op.buf = buf + start;
  op.len = len;
  op.atLeast = atLeast;
  nc_end e;
  if (len == 0 || nc_progress(&op, &e)) {
    if (len == 0) { int64_t zero = 0; dflat_promisefire(src, &zero); return; }
    e.src = src;
    nc_end_one(&e);
    return;
  }
  if (atLeast == 0) { int64_t got = (int64_t)op.done; dflat_promisefire(src, &got); return; }
  nc_queue((nc_sock)s, NC_OP_RECV, buf + start, len, atLeast, op.done, src);
}

// writes buf + start, len bytes; fires with the bytes written once at least atLeast were taken by the OS
void nc_send_async(int64_t s, const uint8_t* buf, uint64_t start, uint64_t len, uint64_t atLeast, dflat_promisesource* src) {
  if (s < 0) { nc_fail_now(src, NC_CLOSED, 0, "Writing"); return; }
  nc_op op;
  memset(&op, 0, sizeof op);
  op.s = (nc_sock)s;
  op.kind = NC_OP_SEND;
  op.buf = (uint8_t*)buf + start;
  op.len = len;
  op.atLeast = atLeast;
  nc_end e;
  if (nc_progress(&op, &e)) {
    e.src = src;
    nc_end_one(&e);
    return;
  }
  nc_queue((nc_sock)s, NC_OP_SEND, (uint8_t*)buf + start, len, atLeast, op.done, src);
}

// receives the next datagram into buf + start, at most len bytes; fires with a RawDatagram: its length and its sender
void nc_recvfrom_async(int64_t s, uint8_t* buf, uint64_t start, uint64_t len, dflat_promisesource* src) {
  if (s < 0) { nc_fail_now(src, NC_CLOSED, 0, "Reading"); return; }
  nc_op op;
  memset(&op, 0, sizeof op);
  op.s = (nc_sock)s;
  op.kind = NC_OP_RECVFROM;
  op.buf = buf + start;
  op.len = len;
  nc_end e;
  if (nc_progress(&op, &e)) {
    e.src = src;
    nc_end_one(&e);
    return;
  }
  nc_queue((nc_sock)s, NC_OP_RECVFROM, buf + start, len, 0, 0, src);
}

// sends buf + start, len bytes, as one datagram to addr:port; fires with the bytes sent
void nc_sendto_async(int64_t s, const uint8_t* buf, uint64_t start, uint64_t len, const uint8_t* addr, int32_t version, uint32_t port,
    dflat_promisesource* src) {
  if (s < 0) { nc_fail_now(src, NC_CLOSED, 0, "Writing"); return; }
  if (port > 65535 || (version != 4 && version != 6)) { nc_fail_now(src, NC_INVALID_ADDRESS, 0, "Writing"); return; }
  nc_op op;
  memset(&op, 0, sizeof op);
  op.s = (nc_sock)s;
  op.kind = NC_OP_SENDTO;
  op.buf = (uint8_t*)buf + start;
  op.len = len;
  op.tolen = nc_sockaddr(addr, version, port, &op.to);
  nc_end e;
  if (nc_progress(&op, &e)) {
    e.src = src;
    nc_end_one(&e);
    return;
  }
  nc_queue_to((nc_sock)s, NC_OP_SENDTO, (uint8_t*)buf + start, len, 0, 0, src, &op.to, op.tolen);
}

// a socket fired by a promise, owned from now on by the Socket handle of the caller (sockets.dfbind)
int64_t nc_adopt(int64_t s) { return s; }

// the reader of a WebSocket (sockets.dfbind): the same socket seen as a RawSocket, which never closes it
int64_t nc_view(int64_t s) { return s; }

void nc_recv_async_raw(int64_t s, uint8_t* buf, uint64_t start, uint64_t len, uint64_t atLeast, dflat_promisesource* src) {
  nc_recv_async(s, buf, start, len, atLeast, src);
}

void nc_send_async_raw(int64_t s, const uint8_t* buf, uint64_t start, uint64_t len, uint64_t atLeast, dflat_promisesource* src) {
  nc_send_async(s, buf, start, len, atLeast, src);
}

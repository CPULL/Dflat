namespace dfcompiler;

// Stream and FileStream (spec 6.8): Dflat code over the stream natives of RuntimeIO, added by AddPrelude when the program uses
// streams (it also adds File, which the streams use for its exception check). The properties are get_ functions (MemberValue).
// A length of 18446744073709551615 stands for "the rest of the buffer". Exclusive and Shared are not enforced (open item of the spec).
public sealed partial class CodeGen {
  // File.open (6.3.2, 6.3.3): shortcuts for the FileStream constructor
  const string IoOpenStatic = """
  public static fun ->FileStream open(string path, Root.IO.StreamReadWriteAccessMode readMode, Root.IO.StreamReadWriteAccessMode writeMode, Root.IO.StreamOpenMode openMode) {
    return FileStream(path, readMode, writeMode, openMode)
  }
""";

  const string IoOpenObject = """
  public fun ->FileStream open(Root.IO.StreamReadWriteAccessMode readMode, Root.IO.StreamReadWriteAccessMode writeMode, Root.IO.StreamOpenMode openMode) {
    return FileStream(full, readMode, writeMode, openMode)
  }
""";

  // readAsync (stdlib 6.8.5, spec 20.18): only with import Root.Tasks (the wait). The promise is a class of the library over the handle of a
  // df_promise (RuntimeTasks); the wait on it is compiled as the one on a token (CodeGen.WaitMulti.cs, PromiseValue)
  const string PromisePrelude = """
public class promise<T>(u64 handle) {
} atEnd {
  Root.Tasks.Native.PromiseRelease(handle)
}
""";

  // PromiseSource<T> (spec 20.18.1): the right to fire a promise, over a df_psource of the runtime; a clone is one more usage of the same
  // source. fire(value) and fail(ex) are compiled by PromiseSourceCall (CodeGen.Promises.cs): they take a value of any T
  const string PromiseSourcePrelude = """
public class PromiseSource<T> {
  u64 handle = Root.Tasks.Native.PromiseSourceMake()
  unrestricted fun ->promise<T> get_promise() { promise<T>(Root.Tasks.Native.PromiseSourcePromise(handle)) }
  unrestricted fun u64 get_sourceHandle() { handle }
  public fun ->PromiseSource<T> clone() {
    PromiseSource<T> copy = PromiseSource<T>()
    copy.adopt(Root.Tasks.Native.PromiseSourceShare(handle))
    return copy
  }
  // the clone takes one more usage of this source; the source it made for itself ends unused
  fun adopt(u64 shared) {
    Root.Tasks.Native.PromiseSourceDrop(handle)
    handle = shared
  }
} atEnd {
  Root.Tasks.Native.PromiseSourceRelease(handle)
}
""";

  const string IoReadAsyncBase = """
  public fun ->promise<u64?> readAsync(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 1) {
    if get_canRead() then return promise<u64?>(0)   // never: a stream that can read replaces readAsync (the return says that it moves)
    throw StreamModeNotAllowedException("This stream cannot be read")
  }
""";

  const string IoReadAsync = """
  replace fun ->promise<u64?> readAsync(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 1) {
    requireOpen()
    if readMode == Root.IO.StreamReadWriteAccessMode.None then throw StreamModeNotAllowedException("The read mode is None")
    u64 count = span(buffer.len, start, length, 0)
    if readAtLeast > count && count > 0 then throw InvalidBufferRangeException("the minimum is larger than the length")
    u64 least = readAtLeast
    if least > count then least = count
    return promise<u64?>(Root.IO.Native.StreamReadAsync(handle, buffer, start, count, least))
  }
""";

  // ConsoleStream.readAsync: the read of the console input (stdlib 6.8.6)
  const string IoConsoleReadAsync = """
  replace fun ->promise<u64?> readAsync(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 1) {
    requireOpen()
    u64 count = span(buffer.len, start, length, 0)
    if readAtLeast > count && count > 0 then throw InvalidBufferRangeException("the minimum is larger than the length")
    u64 least = readAtLeast
    if least > count then least = count
    return promise<u64?>(Root.IO.Native.StreamReadAsync(input, buffer, start, count, least))
  }
""";

  const string IoStreamPrelude = """
public class Stream {
  // the modes the stream was opened with (read-only properties: s.readMode, s.writeMode, s.openMode)
  public fun Root.IO.StreamReadWriteAccessMode get_readMode() { Root.IO.StreamReadWriteAccessMode.None }
  public fun Root.IO.StreamReadWriteAccessMode get_writeMode() { Root.IO.StreamReadWriteAccessMode.None }
  public fun Root.IO.StreamOpenMode get_openMode() { Root.IO.StreamOpenMode.OpenExisting }
  public fun bool get_canRead() { false }
  public fun bool get_canWrite() { false }
  public fun bool get_canSeek() { false }
  public fun bool get_hasLength() { false }
  public fun u64 get_position() { 0 }
  public fun u64 get_length() { 0 }
  public fun u64? read(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 0) {
    throw StreamModeNotAllowedException("This stream cannot be read")
  }
  public fun u64 write(arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 writeAtLeast = 0) {
    throw StreamModeNotAllowedException("This stream cannot be written")
  }
//READ-ASYNC-BASE
  public fun u8? readByte() {
    throw StreamModeNotAllowedException("This stream cannot be read")
  }
  public fun bool writeByte(u8 value) {
    throw StreamModeNotAllowedException("This stream cannot be written")
  }
  public fun u64 seek(i64 position, Root.IO.StreamSeekOrigin origin) {
    throw SeekNotSupportedByStreamException("This stream cannot seek")
  }
  public fun flush(bool forcePhysical = false) { }
  public fun close() { }
}

public class FileStream(string path, Root.IO.StreamReadWriteAccessMode readMode, Root.IO.StreamReadWriteAccessMode writeMode, Root.IO.StreamOpenMode openMode) : Stream {
  u64 handle = FileStream.openNative(path, readMode, writeMode, openMode)

  static fun u64 openNative(string path, Root.IO.StreamReadWriteAccessMode readMode, Root.IO.StreamReadWriteAccessMode writeMode, Root.IO.StreamOpenMode openMode) {
    string p = File.fixPath(path)
    u64 opened = Root.IO.Native.StreamOpen(p, (i32)readMode, (i32)writeMode, (i32)openMode)
    File.check(p)
    return opened
  }

  fun requireOpen() {
    if handle == 0 then throw AccessToAClosedStreamException("The stream is closed")
  }

  // the number of bytes of a read or write: the checks of 6.8.4
  fun u64 span(u64 total, u64 start, u64 length, u64 atLeast) {
    if start > total then throw InvalidBufferRangeException("start is past the end of the buffer")
    u64 count = length
    if length == 18446744073709551615ul then count = total - start
    if count > total - start then throw InvalidBufferRangeException("start and length are outside the buffer")
    if atLeast > count then throw InvalidBufferRangeException("the minimum is larger than the length")
    return count
  }

  replace fun Root.IO.StreamReadWriteAccessMode get_readMode() { readMode }
  replace fun Root.IO.StreamReadWriteAccessMode get_writeMode() { writeMode }
  replace fun Root.IO.StreamOpenMode get_openMode() { openMode }
  replace fun bool get_canRead() { handle != 0 && readMode != Root.IO.StreamReadWriteAccessMode.None }
  replace fun bool get_canWrite() { handle != 0 && writeMode != Root.IO.StreamReadWriteAccessMode.None }
  replace fun bool get_canSeek() { handle != 0 }
  replace fun bool get_hasLength() { handle != 0 }
  replace fun u64 get_position() {
    requireOpen()
    return Root.IO.Native.StreamPosition(handle)
  }
  replace fun u64 get_length() {
    requireOpen()
    return Root.IO.Native.StreamLength(handle)
  }

  replace fun u64? read(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 0) {
    requireOpen()
    if readMode == Root.IO.StreamReadWriteAccessMode.None then throw StreamModeNotAllowedException("The read mode is None")
    u64 count = span(buffer.len, start, length, readAtLeast)
    i64 got = Root.IO.Native.StreamRead(handle, buffer, start, count, readAtLeast)
    File.check(path)
    if got < 0 then return null
    return (u64)got
  }
//READ-ASYNC
  replace fun u64 write(arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 writeAtLeast = 0) {
    requireOpen()
    if writeMode == Root.IO.StreamReadWriteAccessMode.None then throw StreamModeNotAllowedException("The write mode is None")
    u64 count = span(buffer.len, start, length, writeAtLeast)
    i64 put = Root.IO.Native.StreamWrite(handle, buffer, start, count)
    File.check(path)
    return (u64)put
  }
  replace fun u8? readByte() {
    requireOpen()
    if readMode == Root.IO.StreamReadWriteAccessMode.None then throw StreamModeNotAllowedException("The read mode is None")
    i32 value = Root.IO.Native.StreamReadByte(handle)
    File.check(path)
    if value < 0 then return null
    return (u8)value
  }
  replace fun bool writeByte(u8 value) {
    requireOpen()
    if writeMode == Root.IO.StreamReadWriteAccessMode.None then throw StreamModeNotAllowedException("The write mode is None")
    bool written = Root.IO.Native.StreamWriteByte(handle, value)
    File.check(path)
    return written
  }
  replace fun u64 seek(i64 position, Root.IO.StreamSeekOrigin origin) {
    requireOpen()
    u64 moved = Root.IO.Native.StreamSeek(handle, position, (i32)origin)
    u64 silent = File.check(path)
    if silent == 32 then throw SeekBeforeBeginException("Seek before the start of the stream")
    return moved
  }
  replace fun flush(bool forcePhysical = false) {
    requireOpen()
    Root.IO.Native.StreamFlush(handle, forcePhysical)
    File.check(path)
  }
  replace fun close() {
    if handle == 0 then return
    u64 closing = handle
    handle = 0
    Root.IO.Native.StreamClose(closing)
    File.check(path)
  }
} atEnd {
  close()
}

// stdlib 6.8.6: the standard input and output as one stream, in binary mode; closing it leaves them open
public class ConsoleStream : Stream {
  u64 input = Root.IO.Native.ConsoleOpen(0)
  u64 output = Root.IO.Native.ConsoleOpen(1)

  fun requireOpen() {
    if input == 0 then throw AccessToAClosedStreamException("The stream is closed")
  }

  fun u64 span(u64 total, u64 start, u64 length, u64 atLeast) {
    if start > total then throw InvalidBufferRangeException("start is past the end of the buffer")
    u64 count = length
    if length == 18446744073709551615ul then count = total - start
    if count > total - start then throw InvalidBufferRangeException("start and length are outside the buffer")
    if atLeast > count then throw InvalidBufferRangeException("the minimum is larger than the length")
    return count
  }

  replace fun Root.IO.StreamReadWriteAccessMode get_readMode() { Root.IO.StreamReadWriteAccessMode.Shared }
  replace fun Root.IO.StreamReadWriteAccessMode get_writeMode() { Root.IO.StreamReadWriteAccessMode.Shared }
  replace fun bool get_canRead() { input != 0 }
  replace fun bool get_canWrite() { input != 0 }
  replace fun u64 get_position() {
    requireOpen()
    return Root.IO.Native.StreamPosition(input)
  }

  replace fun u64? read(&arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 readAtLeast = 0) {
    requireOpen()
    u64 count = span(buffer.len, start, length, readAtLeast)
    i64 got = Root.IO.Native.StreamRead(input, buffer, start, count, readAtLeast)
    File.check("standard input")
    if got < 0 then return null
    return (u64)got
  }
//ASYNC-CONSOLE
  replace fun u64 write(arr<u8> buffer, u64 start = 0, u64 length = 18446744073709551615ul, u64 writeAtLeast = 0) {
    requireOpen()
    u64 count = span(buffer.len, start, length, writeAtLeast)
    i64 put = Root.IO.Native.StreamWrite(output, buffer, start, count)
    File.check("standard output")
    return (u64)put
  }
  replace fun u8? readByte() {
    requireOpen()
    i32 value = Root.IO.Native.StreamReadByte(input)
    File.check("standard input")
    if value < 0 then return null
    return (u8)value
  }
  replace fun bool writeByte(u8 value) {
    requireOpen()
    bool written = Root.IO.Native.StreamWriteByte(output, value)
    File.check("standard output")
    return written
  }
  replace fun flush(bool forcePhysical = false) {
    requireOpen()
    Root.IO.Native.StreamFlush(output, false)
    File.check("standard output")
  }
  replace fun close() {
    if input == 0 then return
    u64 closingIn = input
    u64 closingOut = output
    input = 0
    output = 0
    Root.IO.Native.ConsoleClose(closingIn)
    Root.IO.Native.ConsoleClose(closingOut)
    File.check("standard output")
  }
} atEnd {
  close()
}
""";
}

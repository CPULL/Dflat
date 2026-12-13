namespace dfcompiler;

// C runtime embedded in every generated program (standard C library version).
public static class Runtime {
  public const string Source = """
/* ---- Dflat runtime (libc version) ---- */
#ifndef _WIN32
#define _POSIX_C_SOURCE 200809L
#endif
#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>
#include <time.h>
#include <errno.h>
#ifdef _WIN32
#include <windows.h>
#endif

/* ---- multitasking (spec 20): DF_TASKS is defined by the compiler only when the program imports Root.Tasks (or links a library built
   with it). Without it these macros are the plain single-thread code, with no cost:
   - DF_TLS: the state of one execution (the call frames, the pending exception, the temporaries ...) is per thread;
   - DF_ATOMIC_*: the counters several threads change (the users of a counted object, the leak counters);
   - df_mutex: a short lock around the state the whole program shares (the iterator table, the random generator) ---- */
#ifdef DF_TASKS
#ifndef _WIN32
#include <pthread.h>
#include <sched.h>
#endif
#define DF_TLS _Thread_local
#define DF_ATOMIC_ADD(x, n) __atomic_add_fetch(&(x), (n), __ATOMIC_SEQ_CST)
#define DF_ATOMIC_SUB(x, n) __atomic_sub_fetch(&(x), (n), __ATOMIC_SEQ_CST)
#define DF_ATOMIC_LOAD(x) __atomic_load_n(&(x), __ATOMIC_SEQ_CST)
#define DF_ATOMIC_STORE(x, v) __atomic_store_n(&(x), (v), __ATOMIC_SEQ_CST)
/* true when x was expected and is now desired */
#define DF_ATOMIC_CAS(x, expected, desired) \
  ({ __typeof__(x) df_cas_e = (expected); __atomic_compare_exchange_n(&(x), &df_cas_e, (desired), false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST); })
#ifdef _WIN32
typedef SRWLOCK df_mutex;
#define DF_MUTEX_INIT SRWLOCK_INIT
static inline void df_mutex_lock(df_mutex* m) { AcquireSRWLockExclusive(m); }
static inline void df_mutex_unlock(df_mutex* m) { ReleaseSRWLockExclusive(m); }
static inline void df_thread_yield(void) { SwitchToThread(); }
static inline int64_t df_mono_ms(void) { return (int64_t)GetTickCount64(); }
#else
typedef pthread_mutex_t df_mutex;
#define DF_MUTEX_INIT PTHREAD_MUTEX_INITIALIZER
static inline void df_mutex_lock(df_mutex* m) { pthread_mutex_lock(m); }
static inline void df_mutex_unlock(df_mutex* m) { pthread_mutex_unlock(m); }
static inline void df_thread_yield(void) { sched_yield(); }
static inline int64_t df_mono_ms(void) {
  struct timespec now;
  clock_gettime(CLOCK_MONOTONIC, &now);
  return (int64_t)now.tv_sec * 1000 + now.tv_nsec / 1000000;
}
#endif
#define DF_LOCK(m) df_mutex_lock(&(m))
#define DF_UNLOCK(m) df_mutex_unlock(&(m))
#else
#define DF_TLS
#define DF_ATOMIC_ADD(x, n) ((x) += (n))
#define DF_ATOMIC_SUB(x, n) ((x) -= (n))
#define DF_ATOMIC_LOAD(x) (x)
#define DF_ATOMIC_STORE(x, v) ((x) = (v))
#define DF_ATOMIC_CAS(x, expected, desired) ((x) == (expected) ? ((x) = (desired), true) : false)
#define DF_LOCK(m) ((void)0)
#define DF_UNLOCK(m) ((void)0)
#endif

/* uns: the native unsigned size of the target (spec 3.1, 6.1); lengths and indexes of the collections. DF_UNS_BITS is defined by the compiler */
#if DF_UNS_BITS == 32
typedef uint32_t df_uns;
#define DF_UNS_MAX UINT32_MAX
#else
typedef uint64_t df_uns;
#define DF_UNS_MAX UINT64_MAX
#endif

/* a string is a pointer to its first allocation (spec 4.4); NULL is the empty string */
typedef struct df_strh df_strh;
typedef df_strh* df_string;

/* string? (spec 7.1): null is has == false; "" is has == true with the empty string. A string? variable always owns its string */
typedef struct {
  bool has;
  df_string val;
} df_opt_string;

/* the text of a string, for the code that reads it */
typedef struct {
  const char* p;   /* UTF-8 bytes, followed by a 0 */
  uint64_t len;    /* byte length */
  uint64_t chars;  /* char length when known (df_view), else 0; equal to len: the text is ASCII, a char position is its byte offset */
} df_sv;

/* the text is ASCII: chars and bytes are the same (an empty text too) */
#define DF_SV_ASCII(v) ((v).chars == (v).len)

/* ---- the call stack of a debug build (spec 15.2) ----
   Every function of the program pushes a frame when it starts and pops it on every way out (the cleanup attribute); each statement
   writes its line in the frame on top. A release build has no frames. */
typedef struct df_frame {
  const char* file;
  const char* function;
  uint64_t line;
  struct df_frame* prev;
} df_frame;

static DF_TLS df_frame* df_frame_top = NULL;

static void df_frame_pop(df_frame* frame) {
  df_frame_top = frame->prev;
}

#define DF_LINE(n) (df_frame_top ? (void)(df_frame_top->line = (n)) : (void)0)

/* one call of a stack trace: file, line and function, innermost first */
typedef struct {
  const char* file;
  const char* function;
  uint64_t line;
} df_trace_item;

static void df_trace_print(const df_trace_item* items, uint64_t count) {
  for (uint64_t i = 0; i < count; i++) {
    printf("%s (%llu) %s\n", items[i].file, (unsigned long long)items[i].line, items[i].function);
  }
}

/* ---- panic ---- */

/* set by the console when it changes the terminal mode (Console.read): gives the terminal back before a panic */
static void (*df_panic_hook)(void) = NULL;

/* critical exit: prints the calls of a debug build, then "Panic <code>" on stdout, no cleanup */
static void df_panic_exit(int64_t code, bool frames) {
  if (df_panic_hook) {
    df_panic_hook();
  }
  fflush(stdout);
  if (frames) {
    for (df_frame* frame = df_frame_top; frame; frame = frame->prev) {
      printf("%s (%llu) %s\n", frame->file, (unsigned long long)frame->line, frame->function);
    }
  }
  printf("Panic %lld\n", (long long)code);
  fflush(stdout);
  _Exit((int)code);
}

static void df_panic(int64_t code) {
  df_panic_exit(code, true);
}

#define DF_PANIC_UNHANDLED (-1000)

/* out of memory is not catchable yet: message and panic */
static void df_out_of_memory(void) {
  fflush(stdout);
  printf("Out Of Memory Exception\n");
  df_panic(DF_PANIC_UNHANDLED);
}

static void* df_alloc(uint64_t n) {
  void* p = malloc(n ? n : 1);
  if (!p) {
    df_out_of_memory();
  }
  return p;
}

/* ---- the OS threads (spec 20, only with DF_TASKS): a thread runs fn(arg); the heap is the C heap, shared and thread safe ---- */
#ifdef DF_TASKS
typedef struct {
  void (*fn)(void*);
  void* arg;
} df_thread_call;

#ifdef _WIN32
typedef HANDLE df_thread;

static DWORD WINAPI df_thread_entry(LPVOID p) {
  df_thread_call call = *(df_thread_call*)p;
  free(p);
  call.fn(call.arg);
  return 0;
}
#else
typedef pthread_t df_thread;

static void* df_thread_entry(void* p) {
  df_thread_call call = *(df_thread_call*)p;
  free(p);
  call.fn(call.arg);
  return NULL;
}
#endif

/* false: the OS could not start the thread */
static bool df_thread_start(df_thread* thread, void (*fn)(void*), void* arg) {
  df_thread_call* call = (df_thread_call*)df_alloc(sizeof(df_thread_call));
  call->fn = fn;
  call->arg = arg;
#ifdef _WIN32
  *thread = CreateThread(NULL, 0, df_thread_entry, call, 0, NULL);
  if (*thread == NULL) {
    free(call);
    return false;
  }
#else
  if (pthread_create(thread, NULL, df_thread_entry, call) != 0) {
    free(call);
    return false;
  }
#endif
  return true;
}

/* waits for the end of the thread and gives its OS resources back */
static void df_thread_join(df_thread thread) {
#ifdef _WIN32
  WaitForSingleObject(thread, INFINITE);
  CloseHandle(thread);
#else
  pthread_join(thread, NULL);
#endif
}

/* a lock made at run time (the locks of the tasks), and a condition to wait on under it */
#ifdef _WIN32
typedef CONDITION_VARIABLE df_cond;
static void df_mutex_init(df_mutex* m) { InitializeSRWLock(m); }
static void df_mutex_destroy(df_mutex* m) { (void)m; }
static void df_cond_init(df_cond* c) { InitializeConditionVariable(c); }
static void df_cond_destroy(df_cond* c) { (void)c; }
static void df_cond_broadcast(df_cond* c) { WakeAllConditionVariable(c); }
/* waits at most ms (-1: no limit) for a broadcast; the lock is held again when it returns */
static void df_cond_wait_ms(df_cond* c, df_mutex* m, int64_t ms) {
  SleepConditionVariableSRW(c, m, ms < 0 ? INFINITE : (DWORD)(ms > 0x7FFFFFFF ? 0x7FFFFFFF : ms), 0);
}
#else
typedef pthread_cond_t df_cond;
static void df_mutex_init(df_mutex* m) { pthread_mutex_init(m, NULL); }
static void df_mutex_destroy(df_mutex* m) { pthread_mutex_destroy(m); }
static void df_cond_init(df_cond* c) { pthread_cond_init(c, NULL); }
static void df_cond_destroy(df_cond* c) { pthread_cond_destroy(c); }
static void df_cond_broadcast(df_cond* c) { pthread_cond_broadcast(c); }
static void df_cond_wait_ms(df_cond* c, df_mutex* m, int64_t ms) {
  if (ms < 0) {
    pthread_cond_wait(c, m);
    return;
  }
  struct timespec until;
  clock_gettime(CLOCK_REALTIME, &until);
  until.tv_sec += ms / 1000;
  until.tv_nsec += (ms % 1000) * 1000000;
  if (until.tv_nsec >= 1000000000) {
    until.tv_sec++;
    until.tv_nsec -= 1000000000;
  }
  pthread_cond_timedwait(c, m, &until);
}
#endif

/* nobody waits for the end of the thread: its OS resources go back when it ends */
static void df_thread_detach(df_thread thread) {
#ifdef _WIN32
  CloseHandle(thread);
#else
  pthread_detach(thread);
#endif
}
#endif

/* ---- exceptions (error register, spec 10.7) ---- */

typedef struct df_descriptor {
  uint64_t id;
  const char* name;
  const struct df_descriptor* parent;
  bool silent;
} df_descriptor;

struct df_class;

typedef struct {
  const struct df_class* cls;   /* NULL for the exceptions raised by the runtime; the class of an exception object */
  uint64_t id;
  const df_descriptor* descriptor;
  char* message;     /* C-style, max 2 KB */
  char* function;    /* C-style, max 1 KB: minified header of the failing function */
  uint64_t line;     /* 0 in release */
  df_trace_item* trace;   /* the calls when it was raised, innermost first (spec 15.2); NULL in release */
  uint64_t traceLen;
} df_exception;

/* a debug build copies the frames into the exception when it is raised: its line and its stack trace */
static void df_exc_trace(df_exception* exception) {
  exception->trace = NULL;
  exception->traceLen = 0;
#ifndef DF_RELEASE
  uint64_t count = 0;
  for (df_frame* frame = df_frame_top; frame; frame = frame->prev) {
    count++;
  }
  if (count > 0) {
    exception->trace = (df_trace_item*)malloc(count * sizeof(df_trace_item));
    if (exception->trace) {
      uint64_t i = 0;
      for (df_frame* frame = df_frame_top; frame; frame = frame->prev, i++) {
        exception->trace[i].file = frame->file;
        exception->trace[i].function = frame->function;
        exception->trace[i].line = frame->line;
      }
      exception->traceLen = count;
    }
    exception->line = df_frame_top->line;
  }
#endif
}

static const df_descriptor df_desc_Exception = { 10, "Exception", NULL, false };
static const df_descriptor df_desc_NullPointerException = { 11, "NullPointerException", &df_desc_Exception, false };
static const df_descriptor df_desc_OverflowException = { 12, "OverflowException", &df_desc_Exception, true };
static const df_descriptor df_desc_InvalidCastException = { 13, "InvalidCastException", &df_desc_Exception, false };
static const df_descriptor df_desc_DivisionByZeroException = { 14, "DivisionByZeroException", &df_desc_Exception, false };
static const df_descriptor df_desc_OutOfMemoryException = { 15, "OutOfMemoryException", &df_desc_Exception, false };
static const df_descriptor df_desc_OutOfRangeCastException = { 17, "OutOfRangeCastException", &df_desc_Exception, true };
static const df_descriptor df_desc_InvalidCharacterCodePointException = { 18, "InvalidCharacterCodePointException", &df_desc_Exception, true };
static const df_descriptor df_desc_IndexOutOfRangeException = { 19, "IndexOutOfRangeException", &df_desc_Exception, false };
static const df_descriptor df_desc_ModifyingProtectedSourceException = { 20, "ModifyingProtectedSourceException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidDateTimeFormatException = { 24, "InvalidDateTimeFormatException", &df_desc_Exception, true };
static const df_descriptor df_desc_FileNotFoundException = { 25, "FileNotFoundException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidFileAccessException = { 26, "InvalidFileAccessException", &df_desc_Exception, false };
static const df_descriptor df_desc_FileAccessException = { 27, "FileAccessException", &df_desc_Exception, true };
static const df_descriptor df_desc_DirectoryNotEmptyException = { 28, "DirectoryNotEmptyException", &df_desc_Exception, true };
static const df_descriptor df_desc_FileNameAlreadyExistsException = { 29, "FileNameAlreadyExistsException", &df_desc_Exception, true };
static const df_descriptor df_desc_InvalidPathException = { 30, "InvalidPathException", &df_desc_Exception, false };
static const df_descriptor df_desc_FullPathNotFoundException = { 31, "FullPathNotFoundException", &df_desc_Exception, false };
static const df_descriptor df_desc_SeekBeforeBeginException = { 32, "SeekBeforeBeginException", &df_desc_Exception, true };
static const df_descriptor df_desc_FileAlreadyExistsException = { 33, "FileAlreadyExistsException", &df_desc_Exception, false };
static const df_descriptor df_desc_FileAccessToADirectoryException = { 34, "FileAccessToADirectoryException", &df_desc_Exception, false };
static const df_descriptor df_desc_ReadOnlyItemCannotBeWrittenException = { 35, "ReadOnlyItemCannotBeWrittenException", &df_desc_Exception, false };
static const df_descriptor df_desc_ConflictingSharingException = { 36, "ConflictingSharingException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidStreamModesException = { 37, "InvalidStreamModesException", &df_desc_Exception, false };
static const df_descriptor df_desc_NoMoreResourcesException = { 38, "NoMoreResourcesException", &df_desc_Exception, false };
static const df_descriptor df_desc_AccessToAClosedStreamException = { 39, "AccessToAClosedStreamException", &df_desc_Exception, false };
static const df_descriptor df_desc_StreamModeNotAllowedException = { 40, "StreamModeNotAllowedException", &df_desc_Exception, false };
static const df_descriptor df_desc_SeekNotSupportedByStreamException = { 41, "SeekNotSupportedByStreamException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidBufferRangeException = { 42, "InvalidBufferRangeException", &df_desc_Exception, false };
static const df_descriptor df_desc_GenericIOErrorException = { 43, "GenericIOErrorException", &df_desc_Exception, false };
static const df_descriptor df_desc_FileRemovedWhileOpenException = { 44, "FileRemovedWhileOpenException", &df_desc_Exception, false };
static const df_descriptor df_desc_StreamCloseFailureException = { 45, "StreamCloseFailureException", &df_desc_Exception, false };
static const df_descriptor df_desc_ModifyingIteratedCollectionException = { 46, "ModifyingIteratedCollectionException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidIteratorReleaseException = { 47, "InvalidIteratorReleaseException", &df_desc_Exception, false };
static const df_descriptor df_desc_UsageOfDestroyedObjectException = { 48, "UsageOfDestroyedObjectException", &df_desc_Exception, false };
static const df_descriptor df_desc_ObjectNotClonableException = { 49, "ObjectNotClonableException", &df_desc_Exception, false };
static const df_descriptor df_desc_WritingOnRefCountWithoutLockingException = { 50, "WritingOnRefCountWithoutLockingException", &df_desc_Exception, false };
static const df_descriptor df_desc_UnassignedFunctionCallException = { 51, "UnassignedFunctionCallException", &df_desc_NullPointerException, false };
static const df_descriptor df_desc_ModifiedObjectUsedAsKeyException = { 52, "ModifiedObjectUsedAsKeyException", &df_desc_Exception, false };
static const df_descriptor df_desc_UnassignedTypeException = { 53, "UnassignedTypeException", &df_desc_Exception, false };
static const df_descriptor df_desc_CallingGlobalDefinedAfterException = { 54, "CallingGlobalDefinedAfterException", &df_desc_Exception, false };
static const df_descriptor df_desc_ReadLockBecameWriteLockException = { 55, "ReadLockBecameWriteLockException", &df_desc_Exception, false };
static const df_descriptor df_desc_StringTruncatedException = { 56, "StringTruncatedException", &df_desc_Exception, true };
static const df_descriptor df_desc_PrecisionLostException = { 57, "PrecisionLostException", &df_desc_Exception, true };
/* Root.Tasks (spec 20.1, 20.2) */
static const df_descriptor df_desc_TaskAlreadyTerminatedException = { 59, "TaskAlreadyTerminatedException", &df_desc_Exception, true };
static const df_descriptor df_desc_TaskWasNotStartedException = { 60, "TaskWasNotStartedException", &df_desc_Exception, true };
static const df_descriptor df_desc_CalledANotRunningTaskException = { 61, "CalledANotRunningTaskException", &df_desc_Exception, false };
static const df_descriptor df_desc_TaskAlreadyStartedException = { 62, "TaskAlreadyStartedException", &df_desc_Exception, false };
static const df_descriptor df_desc_ReturnProvidedOutsideATaskException = { 63, "ReturnProvidedOutsideATaskException", &df_desc_Exception, false };
static const df_descriptor df_desc_ThreadStartedByAThreadException = { 65, "ThreadStartedByAThreadException", &df_desc_Exception, false };
static const df_descriptor df_desc_SignalModeMismatchException = { 66, "SignalModeMismatchException", &df_desc_Exception, false };
static const df_descriptor df_desc_ExclusiveSignalBusyException = { 67, "ExclusiveSignalBusyException", &df_desc_Exception, false };
static const df_descriptor df_desc_ReservedSignalException = { 68, "ReservedSignalException", &df_desc_Exception, false };
static const df_descriptor df_desc_WaitingOnANotOwnedTaskException = { 70, "WaitingOnANotOwnedTaskException", &df_desc_Exception, false };
static const df_descriptor df_desc_TokenAlreadyRegisteredException = { 71, "TokenAlreadyRegisteredException", &df_desc_Exception, false };
static const df_descriptor df_desc_IncompatibleTypeInGenericException = { 72, "IncompatibleTypeInGenericException", &df_desc_Exception, true };
static const df_descriptor df_desc_MissingWritableIteratorForCustomCollectionException = { 73, "MissingWritableIteratorForCustomCollectionException", &df_desc_Exception, false };
static const df_descriptor df_desc_WritingOnALockedBufferException = { 74, "WritingOnALockedBufferException", &df_desc_Exception, false };
static const df_descriptor df_desc_YouCanPromiseOnlyOnceException = { 75, "YouCanPromiseOnlyOnceException", &df_desc_Exception, false };
static const df_descriptor df_desc_YouDidNotKeepYourPromiseException = { 76, "YouDidNotKeepYourPromiseException", &df_desc_Exception, false };
static const df_descriptor df_desc_InvalidZeroTimeoutException = { 77, "InvalidZeroTimeoutException", &df_desc_Exception, false };
static const df_descriptor df_desc_DuplicateEventNameWithDataMismatchException = { 69, "DuplicateEventNameWithDataMismatchException", &df_desc_Exception, false };
/* the soft kill (spec 20.10): the runnable ends at a checkpoint; no catch takes it (not an Exception), atEnd blocks and enforce scopes
   unwind as for any exception */
static const df_descriptor df_desc_Cancelled = { 0, "Cancelled", NULL, false };

/* The exception of a function is a local of that function (df_err in the generated code) and travels back to the caller as the second
   value it returns. The runtime functions written in C cannot return it that way: they leave it here, and the code generated around
   the call moves it into the local df_err at once. This slot is empty between statements. */
static DF_TLS df_exception* df_pending = NULL;

/* the cancel signal of the runnable this thread runs (spec 20.10; set by RuntimeTasks): a wait for a busy lock gives up when it arrives,
   the lock counts as busy, and the runnable ends at its next checkpoint. NULL in the main program and without Root.Tasks */
static DF_TLS int32_t* df_cancel_flag = NULL;
#define DF_CANCEL_ASKED() (df_cancel_flag != NULL && DF_ATOMIC_LOAD(*df_cancel_flag) == 1)

/* a wait written in taskRun() (spec 20.8): the task whose calls through the handle it serves while it waits; set by the generated code
   around such a wait (DF_SERVING), NULL elsewhere and while a call is served (calls never nest). The lock waits call df_serve_hook */
static DF_TLS void* df_serving = NULL;
static void (*df_serve_hook)(void* task) = NULL;
#define DF_SERVING(self, call) ({ void* df_sv_prev = df_serving; df_serving = (void*)df_task_of((void*)(self)); __auto_type df_sv_r = (call); df_serving = df_sv_prev; df_sv_r; })
#define DF_SERVE_WHILE_WAITING() do { if (df_serving != NULL && df_serve_hook != NULL) { df_serve_hook(df_serving); } } while (0)

/* copies at most maxBytes - 1 bytes plus the terminator, never cutting a UTF-8 character */
static char* df_cstr_truncated(const char* text, uint64_t length, uint64_t maxBytes) {
  uint64_t keep = length;
  if (keep > maxBytes - 1) {
    keep = maxBytes - 1;
    while (keep > 0 && ((unsigned char)text[keep] & 0xC0) == 0x80) {
      keep--;
    }
  }
  char* copy = (char*)df_alloc(keep + 1);
  memcpy(copy, text, keep);
  copy[keep] = 0;
  return copy;
}

/* the exception records alive: the count is printed at exit when the environment variable DF_EXC_COUNT is set (to look for leaks) */
static int64_t df_exc_live = 0;

static void df_exc_report(void) {
  if (getenv("DF_EXC_COUNT")) {
    printf("exceptions alive at exit: %lld\n", (long long)DF_ATOMIC_LOAD(df_exc_live));
  }
}

/* a silent exception in a release build keeps only its id and its type (spec 15.2): the message is the name of the type, the function is
   empty (a null string); the extra values are zeroed where a class of the program throws it */
#ifdef DF_RELEASE
static void df_exc_silent_strip(df_exception* exception) {
  if (!exception->descriptor->silent) {
    return;
  }
  free(exception->message);
  exception->message = df_cstr_truncated(exception->descriptor->name, strlen(exception->descriptor->name), 2048);
  free(exception->function);
  exception->function = df_cstr_truncated("", 0, 1024);
}
#else
#define df_exc_silent_strip(exception) ((void)0)
#endif

static df_exception* df_new_exception(const df_descriptor* descriptor, const char* message, uint64_t messageLength, const char* function) {
  df_exception* exception = (df_exception*)df_alloc(sizeof(df_exception));
  exception->cls = NULL;
  exception->id = descriptor->id;
  exception->descriptor = descriptor;
  exception->message = df_cstr_truncated(message, messageLength, 2048);
  exception->function = df_cstr_truncated(function, strlen(function), 1024);
  exception->line = 0;
  df_exc_trace(exception);
  df_exc_silent_strip(exception);
  DF_ATOMIC_ADD(df_exc_live, 1);
  return exception;
}

/* the part every exception has, copied for source.fail(ex!) (spec 20.18.1): its own message, function and trace */
static void df_exc_copy_into(df_exception* to, const df_exception* from) {
  to->cls = from->cls;
  to->id = from->id;
  to->descriptor = from->descriptor;
  to->message = from->message ? df_cstr_truncated(from->message, strlen(from->message), 2048) : NULL;
  to->function = from->function ? df_cstr_truncated(from->function, strlen(from->function), 1024) : NULL;
  to->line = from->line;
  to->trace = NULL;
  to->traceLen = 0;
  if (from->trace != NULL && from->traceLen > 0) {
    to->trace = (df_trace_item*)malloc(from->traceLen * sizeof(df_trace_item));
    if (to->trace) {
      memcpy(to->trace, from->trace, from->traceLen * sizeof(df_trace_item));
      to->traceLen = from->traceLen;
    }
  }
  DF_ATOMIC_ADD(df_exc_live, 1);
}

/* runtime error: the message is the exception name written with spaces */
static void df_raise(const df_descriptor* descriptor, const char* function) {
  char spaced[256];
  uint64_t length = 0;
  for (const char* letter = descriptor->name; *letter && length < sizeof spaced - 2; letter++) {
    if (letter != descriptor->name && *letter >= 'A' && *letter <= 'Z') {
      spaced[length++] = ' ';
    }
    spaced[length++] = *letter;
  }
  spaced[length] = 0;
#ifdef DF_RELEASE
  /* in a release build an index outside a collection, or a collection changed while it is iterated, is a panic, not an exception (spec 6.1, 6.4) */
  if (descriptor->id == 19 || descriptor->id == 46) {
    fflush(stdout);
    printf("%s\n", spaced);
    df_panic(DF_PANIC_UNHANDLED);
  }
#endif
  df_pending = df_new_exception(descriptor, spaced, length, function);
}

/* true when the exception is of that type or a subtype; a silent exception is not an 'Exception' catch (spec 15.1, 15.4) */
static bool df_exc_is(const df_exception* exception, uint64_t id) {
  for (const df_descriptor* descriptor = exception->descriptor; descriptor; descriptor = descriptor->parent) {
    if (descriptor->id == id) {
      return !(id == 10 && exception->descriptor->silent);
    }
  }
  return false;
}

/* a library function that would raise a silent exception leaves a note; the caller raises it only when a catch exists */
static DF_TLS const df_descriptor* df_silent_desc = NULL;

static void df_silent_note(const df_descriptor* descriptor) {
  df_silent_desc = descriptor;
}

/* unhandled exception: its message, the calls where it was raised (debug), then Panic -1000 */
static void df_panic_unhandled(const df_exception* error) {
  fflush(stdout);
  printf("%s\n", error ? error->message : "");
  if (error) {
    df_trace_print(error->trace, error->traceLen);
  }
  df_panic_exit(DF_PANIC_UNHANDLED, false);
}

/* ---- strings (spec 4.4) ----
   The class is in the low 4 bits of the first byte.
   0-7  single block of 32 << class bytes: byte length in the high 4 bits of byte 0 and in byte 1, char length in bytes 2-3, text at byte 4
   11   literal: char length and byte length, each as two 32-bit words (low first), at bytes 4 and 12; text at byte 20
   12   C string (string(addr), string(->addr)): char length and byte length as for 11, the pointer to the C text at byte 20; the high bit
        of its first byte (DF_STR_COWNED) says that the string owns the C text and frees it; with DF_STR_CFREER also set, it frees it with
        the function stored after the pointer (string(->h) on a handle, spec 4.4.6), else with free(). Read-only: the first change makes
        it a regular string (the first allocation becomes class 13), and an owned C text is freed then
   13   moved: pointer to the new location at byte 4
   15   block string: a root (df_sroot) and a chain of 4 KB blocks (df_sblock), for the strings above 4091 bytes
   The text of classes 0-12 ends with a 0. A class 11 with the high bit of its first byte (DF_STR_HEAP) is on the heap; a literal of the
   program has it clear and is never freed. */

#define DF_STR_LITERAL 11
#define DF_STR_CSTR 12
#define DF_STR_COWNED 0x80
#define DF_STR_CFREER 0x40
typedef void (*df_cfree_fn)(void*);
#define DF_STR_MOVED 13
#define DF_STR_BLOCK 15
#define DF_STR_SINGLE_MAX 4091
#define DF_STR_HEAP 0x80
#define DF_BLOCK_SIZE 4096

/* the layout of spec 4.4.4: every field aligned to 32 bits (60 / 24 bytes on 64-bit targets, 48 / 12 on 32-bit targets) */
#pragma pack(push, 4)
typedef struct df_sblock {
  struct df_sblock* next;
  struct df_sblock* prev;
  uint16_t used;       /* bytes of text in this block */
  uint16_t chars;      /* chars in this block */
#if UINTPTR_MAX > 0xFFFFFFFFu
  uint32_t spare;
#endif
} df_sblock;

typedef struct {
  uint8_t cls;         /* 15 */
  uint8_t flags;
  uint16_t iters;      /* open iterators (not used yet) */
  df_sblock* first;
  df_sblock* last;
  uint64_t chars;
  uint64_t bytes;
  df_sblock* cur;      /* cursor: the block of the last change, and where it starts */
  uint64_t curChar;
  uint64_t curByte;
} df_sroot;
#pragma pack(pop)

_Static_assert(sizeof(df_sroot) == (UINTPTR_MAX > 0xFFFFFFFFu ? 60 : 48), "block string root layout (spec 4.4.4)");
_Static_assert(sizeof(df_sblock) == (UINTPTR_MAX > 0xFFFFFFFFu ? 24 : 12), "block header layout (spec 4.4.4)");

#define DF_BLOCK_PAYLOAD ((uint64_t)(DF_BLOCK_SIZE - sizeof(df_sblock)))
#define DF_BLOCK_TEXT(b) ((char*)(b) + sizeof(df_sblock))

static bool df_is_block(const uint8_t* t) {
  return t && (t[0] & 0x0F) == DF_STR_BLOCK;
}

static void df_bs_copy_to(const df_sroot* r, char* out) {
  for (const df_sblock* b = r->first; b; b = b->next) {
    memcpy(out, DF_BLOCK_TEXT(b), b->used);
    out += b->used;
  }
}

/* the text of a block string as one piece, for the code that needs it so: a copy that lives until 16 more are made */
#define DF_FLAT_RING 16
static DF_TLS char* df_flat_ring[DF_FLAT_RING];
static DF_TLS unsigned df_flat_next = 0;

static const char* df_bs_flat(const df_sroot* r) {
  char* text = (char*)malloc(r->bytes + 1);
  if (!text) {
    df_out_of_memory();
  }
  df_bs_copy_to(r, text);
  text[r->bytes] = 0;
  free(df_flat_ring[df_flat_next]);
  df_flat_ring[df_flat_next] = text;
  df_flat_next = (df_flat_next + 1) % DF_FLAT_RING;
  return text;
}

/* the allocation that holds the text (follows a moved string); NULL for the empty string */
static const uint8_t* df_str_res(df_string s) {
  const uint8_t* h = (const uint8_t*)s;
  if (h && (h[0] & 0x0F) == DF_STR_MOVED) {
    memcpy(&h, h + 4, sizeof h);
  }
  return h;
}

/* a 64-bit length stored as two 32-bit words, low first */
static uint64_t df_str_w64(const uint8_t* at) {
  uint32_t w[2];
  memcpy(w, at, sizeof w);
  return (uint64_t)w[0] | ((uint64_t)w[1] << 32);
}

/* the C text of a class 12 string */
static char* df_cstr_text(const uint8_t* h) {
  char* text;
  memcpy(&text, h + 20, sizeof text);
  return text;
}

static df_sv df_view(df_string s) {
  df_sv v = { "", 0 };
  const uint8_t* h = df_str_res(s);
  if (!h) {
    return v;
  }
  if ((h[0] & 0x0F) == DF_STR_LITERAL) {
    v.p = (const char*)h + 20;
    v.len = df_str_w64(h + 12);
    v.chars = df_str_w64(h + 4);
  } else if ((h[0] & 0x0F) == DF_STR_CSTR) {
    v.p = df_cstr_text(h);
    v.len = df_str_w64(h + 12);
    v.chars = df_str_w64(h + 4);
  } else if (df_is_block(h)) {
    v.len = ((const df_sroot*)h)->bytes;
    v.p = v.len ? df_bs_flat((const df_sroot*)h) : "";
    v.chars = ((const df_sroot*)h)->chars;
  } else {
    v.p = (const char*)h + 4;
    v.len = (uint64_t)(h[0] >> 4) | ((uint64_t)h[1] << 4);
    uint16_t chars;
    memcpy(&chars, h + 2, sizeof chars);
    v.chars = chars;
  }
  return v;
}

/* a view the caller keeps as long as it likes (a for loop over a string): *keep is freed by the caller when it is not NULL */
static df_sv df_view_keep(df_string s, char** keep) {
  const uint8_t* h = df_str_res(s);
  *keep = NULL;
  if (!df_is_block(h)) {
    return df_view(s);
  }
  const df_sroot* r = (const df_sroot*)h;
  *keep = (char*)malloc(r->bytes + 1);
  if (!*keep) {
    df_out_of_memory();
  }
  df_bs_copy_to(r, *keep);
  (*keep)[r->bytes] = 0;
  df_sv v = { *keep, r->bytes, r->chars };
  return v;
}

static uint64_t df_str_len(df_string s) {
  const uint8_t* h = df_str_res(s);
  if (df_is_block(h)) {
    return ((const df_sroot*)h)->bytes;
  }
  return df_view(s).len;
}

/* character count (UTF-8 code points), kept in the header */
static uint64_t df_str_chars(df_string s) {
  const uint8_t* h = df_str_res(s);
  if (!h) {
    return 0;
  }
  if ((h[0] & 0x0F) == DF_STR_LITERAL || (h[0] & 0x0F) == DF_STR_CSTR) {
    return df_str_w64(h + 4);
  }
  if (df_is_block(h)) {
    return ((const df_sroot*)h)->chars;
  }
  uint16_t chars;
  memcpy(&chars, h + 2, sizeof chars);
  return chars;
}

static uint64_t df_utf8_count(const char* p, uint64_t len) {
  uint64_t n = 0;
  for (uint64_t i = 0; i < len; i++) {
    if (((unsigned char)p[i] & 0xC0) != 0x80) {
      n++;
    }
  }
  return n;
}

/* a new string of `bytes` bytes and `chars` chars, in the smallest class that holds it; the caller writes the text into *text
   (the final 0 is already there). The empty string is NULL */
static char df_str_none[1];

/* DF_STR_TRACE (a define given to the C compiler by hand): the strings still alive are printed when the program ends */
#ifdef DF_STR_TRACE
static int64_t df_str_live = 0;
static void df_str_trace_report(void) {
  fprintf(stderr, "strings alive at exit: %lld\n", (long long)DF_ATOMIC_LOAD(df_str_live));
}
static bool df_str_hooked = false;
#define DF_STR_TRACE_ALLOC() do { if (DF_ATOMIC_CAS(df_str_hooked, false, true)) { atexit(df_str_trace_report); } DF_ATOMIC_ADD(df_str_live, 1); } while (0)
#define DF_STR_TRACE_FREE() (DF_ATOMIC_SUB(df_str_live, 1))
#else
#define DF_STR_TRACE_ALLOC() ((void)0)
#define DF_STR_TRACE_FREE() ((void)0)
#endif

static df_string df_str_alloc(uint64_t bytes, uint64_t chars, char** text) {
  if (bytes == 0) {
    *text = df_str_none;
    return NULL;
  }
  DF_STR_TRACE_ALLOC();
  uint8_t* h;
  if (bytes <= DF_STR_SINGLE_MAX) {
    unsigned cls = 0;
    while (((uint64_t)32 << cls) - 5 < bytes) {
      cls++;
    }
    h = (uint8_t*)df_alloc((uint64_t)32 << cls);
    h[0] = (uint8_t)(cls | ((bytes & 0x0F) << 4));
    h[1] = (uint8_t)(bytes >> 4);
    uint16_t c = (uint16_t)chars;
    memcpy(h + 2, &c, sizeof c);
    *text = (char*)h + 4;
  } else {
    h = (uint8_t*)df_alloc(20 + bytes + 1);
    uint32_t w[4] = { (uint32_t)chars, (uint32_t)(chars >> 32), (uint32_t)bytes, (uint32_t)(bytes >> 32) };
    h[0] = DF_STR_LITERAL | DF_STR_HEAP;
    h[1] = h[2] = h[3] = 0;
    memcpy(h + 4, w, sizeof w);
    *text = (char*)h + 20;
  }
  (*text)[bytes] = 0;
  return (df_string)h;
}

/* frees a C text the string took: with the freeing function of its handle (string(->h), spec 4.4.6), or with free() */
static void df_cfree(void* p, df_cfree_fn freer) {
  if (freer) {
    freer(p);
  } else {
    free(p);
  }
}

/* string(addr) and string(->addr) (spec 4.4.6): a class 12 string on the C text p, a UTF-8 text ended by a 0. owned: the string frees p
   when it ends or changes, with freer (string(->h): the freeing function of the handle, kept after the pointer) or with free() when it
   is NULL. A null p, or an empty text, is "" (an owned empty text is freed at once) */
static df_string df_str_from_c(void* p, bool owned, df_cfree_fn freer) {
  const char* text = (const char*)p;
  if (!text || !text[0]) {
    if (text && owned) {
      df_cfree(p, freer);
    }
    return NULL;
  }
  bool keepFreer = owned && freer != NULL;
  uint64_t bytes = strlen(text);
  uint64_t chars = df_utf8_count(text, bytes);
  DF_STR_TRACE_ALLOC();
  uint8_t* h = (uint8_t*)df_alloc(keepFreer && 20 + 2 * sizeof(void*) > 32 ? 20 + 2 * sizeof(void*) : 32);
  uint32_t w[4] = { (uint32_t)chars, (uint32_t)(chars >> 32), (uint32_t)bytes, (uint32_t)(bytes >> 32) };
  h[0] = (uint8_t)(DF_STR_CSTR | (owned ? DF_STR_COWNED : 0) | (keepFreer ? DF_STR_CFREER : 0));
  h[1] = h[2] = h[3] = 0;
  memcpy(h + 4, w, sizeof w);
  memcpy(h + 20, &p, sizeof p);
  if (keepFreer) {
    memcpy(h + 20 + sizeof p, &freer, sizeof freer);
  }
  return (df_string)h;
}

/* a class 12 string gives up its C text (freed when it owns it); the first allocation is then reused as a moved string (class 13) */
static void df_cstr_release(uint8_t* h) {
  if (h[0] & DF_STR_COWNED) {
    df_cfree_fn freer = NULL;
    if (h[0] & DF_STR_CFREER) {
      memcpy(&freer, h + 20 + sizeof(void*), sizeof freer);
    }
    df_cfree(df_cstr_text(h), freer);
  }
  h[0] = DF_STR_CSTR;
}

static bool df_is_cstr(const uint8_t* t) {
  return t && (t[0] & 0x0F) == DF_STR_CSTR;
}

/* ---- block strings (spec 4.4.4): the counts are per block, a code point never straddles two blocks ---- */

/* text[pos] remembers, per thread, where its last read was, so the next read near it starts there and a loop by index is linear:
   on a block string the block (with the char and byte where it starts), the char and its byte offset in the block; on a non-ASCII
   text of another form of at least DF_STR_HINT_MIN bytes, the char and its byte offset. It is not the cursor of spec 4.4.4: the
   string is not touched. df_str_gen goes up on every change of a string (df_str_set_lens, the block functions, a char written in
   place), on the free of a block string, of a moved first allocation (class 13), and of a text a hint can be about (non-ASCII, at
   least DF_STR_HINT_MIN bytes); so a remembered read of a string changed since, by this thread or another, or of a freed one whose
   address came back, is never used. */
static uint64_t df_str_gen = 1;

#define DF_STR_HINT_MIN 256

typedef struct {
  const void* text;  /* the allocation that holds the text (df_str_res) */
  uint64_t gen;
  uint64_t pos;      /* the char read last */
  uint64_t off;      /* its byte offset */
} df_sv_hint_t;

static DF_TLS df_sv_hint_t df_sv_hint;

typedef struct {
  const void* root;
  uint64_t gen;
  const struct df_sblock* block;
  uint64_t startChar;
  uint64_t startByte;
  uint64_t pos;      /* the char read last, inside block */
  uint64_t off;      /* its byte offset in the block */
} df_bs_hint_t;

static DF_TLS df_bs_hint_t df_bs_hint;

#define DF_STR_CHANGED() DF_ATOMIC_ADD(df_str_gen, 1)

static df_sroot* df_bs_new(void) {
  df_sroot* r = (df_sroot*)df_alloc(64);   /* 64 bytes: a small text can take its place as a class 1 (shrink) */
  memset(r, 0, 64);
  r->cls = DF_STR_BLOCK;
  DF_STR_TRACE_ALLOC();
  return r;
}

/* a new block after 'after' (NULL: at the start) */
static df_sblock* df_block_add(df_sroot* r, df_sblock* after) {
  DF_STR_CHANGED();
  df_sblock* b = (df_sblock*)df_alloc(DF_BLOCK_SIZE);
  memset(b, 0, sizeof *b);
  b->prev = after;
  b->next = after ? after->next : r->first;
  if (b->next) {
    b->next->prev = b;
  } else {
    r->last = b;
  }
  if (after) {
    after->next = b;
  } else {
    r->first = b;
  }
  return b;
}

static void df_block_unlink(df_sroot* r, df_sblock* b) {
  DF_STR_CHANGED();
  if (b->prev) {
    b->prev->next = b->next;
  } else {
    r->first = b->next;
  }
  if (b->next) {
    b->next->prev = b->prev;
  } else {
    r->last = b->prev;
  }
  if (r->cur == b) {
    r->cur = NULL;
  }
  free(b);
}

static void df_bs_free_blocks(df_sroot* r) {
  DF_STR_CHANGED();
  df_sblock* b = r->first;
  while (b) {
    df_sblock* next = b->next;
    free(b);
    b = next;
  }
  r->first = r->last = r->cur = NULL;
  r->chars = r->bytes = r->curChar = r->curByte = 0;
}

/* writes the bytes after the text of block b, adding blocks after it when it is full; returns the last block written */
static df_sblock* df_bs_fill_after(df_sroot* r, df_sblock* b, const char* p, uint64_t n) {
  DF_STR_CHANGED();
  while (n > 0) {
    uint64_t room = b ? DF_BLOCK_PAYLOAD - b->used : 0;
    uint64_t take = n <= room ? n : room;
    if (take < n) {
      while (take > 0 && ((unsigned char)p[take] & 0xC0) == 0x80) {
        take--;
      }
    }
    if (take == 0) {
      b = df_block_add(r, b);
      continue;
    }
    uint64_t chars = df_utf8_count(p, take);
    memcpy(DF_BLOCK_TEXT(b) + b->used, p, take);
    b->used = (uint16_t)(b->used + take);
    b->chars = (uint16_t)(b->chars + chars);
    r->bytes += take;
    r->chars += chars;
    p += take;
    n -= take;
  }
  return b;
}

static void df_bs_push(df_sroot* r, const char* p, uint64_t n) {
  df_bs_fill_after(r, r->last, p, n);
}

/* appends the text of any string (block by block for a block string) */
static void df_bs_push_str(df_sroot* r, df_string s) {
  const uint8_t* h = df_str_res(s);
  if (df_is_block(h)) {
    for (const df_sblock* b = ((const df_sroot*)h)->first; b; b = b->next) {
      df_bs_push(r, DF_BLOCK_TEXT(b), b->used);
    }
    return;
  }
  df_sv v = df_view(s);
  df_bs_push(r, v.p, v.len);
}

/* the byte offset of the k-th char of a block (the end of its text when k is past it) */
static uint64_t df_block_offset(const df_sblock* b, uint64_t k) {
  if (b->used == b->chars) {
    return k < b->used ? k : b->used;   /* an ASCII block: the char position is the byte offset */
  }
  const char* t = DF_BLOCK_TEXT(b);
  uint64_t n = 0;
  for (uint64_t i = 0; i < b->used; i++) {
    if (((unsigned char)t[i] & 0xC0) != 0x80) {
      if (n == k) {
        return i;
      }
      n++;
    }
  }
  return b->used;
}

/* the block that holds char 'pos' (pos == the total: the end) and where it starts; it starts from the cursor, the first or the last
   block, whichever is closest, and walks whole blocks by their char count. It only reads. */
static df_sblock* df_bs_seek(const df_sroot* r, uint64_t pos, uint64_t* startChar, uint64_t* startByte) {
  df_sblock* b = r->first;
  uint64_t c = 0;
  uint64_t y = 0;
  uint64_t best = pos;
  if (r->cur) {
    uint64_t d = pos >= r->curChar ? pos - r->curChar : r->curChar - pos;
    if (d < best) {
      best = d;
      b = r->cur;
      c = r->curChar;
      y = r->curByte;
    }
  }
  if (r->last && r->chars - pos < best) {
    b = r->last;
    c = r->chars - r->last->chars;
    y = r->bytes - r->last->used;
  }
  while (b && pos < c && b->prev) {
    b = b->prev;
    c -= b->chars;
    y -= b->used;
  }
  while (b && pos >= c + b->chars && b->next) {
    c += b->chars;
    y += b->used;
    b = b->next;
  }
  *startChar = c;
  *startByte = y;
  return b;
}

/* the char at a position (pos below the total) */
static uint32_t df_bs_char_at(const df_sroot* r, uint64_t pos) {
  df_bs_hint_t* h = &df_bs_hint;
  uint64_t gen = DF_ATOMIC_LOAD(df_str_gen);
  const df_sblock* b;
  uint64_t c, y, off;
  uint64_t d = pos >= h->pos ? pos - h->pos : h->pos - pos;
  if (h->root == r && h->gen == gen && d <= pos && d <= r->chars - pos) {
    /* from the last read: whole blocks forward or back, then inside the block (forward from the last char when it is before) */
    b = h->block;
    c = h->startChar;
    y = h->startByte;
    while (pos < c && b->prev) {
      b = b->prev;
      c -= b->chars;
      y -= b->used;
    }
    while (pos >= c + b->chars && b->next) {
      c += b->chars;
      y += b->used;
      b = b->next;
    }
    if (b == h->block && pos >= h->pos && b->used != b->chars) {
      const char* text = DF_BLOCK_TEXT(b);
      off = h->off;
      for (uint64_t k = h->pos; k < pos; k++) {
        off++;
        while (off < b->used && ((unsigned char)text[off] & 0xC0) == 0x80) {
          off++;
        }
      }
    } else {
      off = df_block_offset(b, pos - c);
    }
  } else {
    b = df_bs_seek(r, pos, &c, &y);
    off = df_block_offset(b, pos - c);
  }
  h->root = r;
  h->gen = gen;
  h->block = b;
  h->startChar = c;
  h->startByte = y;
  h->pos = pos;
  h->off = off;
  const unsigned char* t = (const unsigned char*)DF_BLOCK_TEXT(b) + off;
  uint32_t cp = t[0];
  int extra = cp < 0x80 ? 0 : (cp & 0xE0) == 0xC0 ? 1 : (cp & 0xF0) == 0xE0 ? 2 : (cp & 0xF8) == 0xF0 ? 3 : 0;
  cp &= extra == 0 ? 0xFF : (0x3F >> extra);
  for (int k = 1; k <= extra; k++) {
    cp = (cp << 6) | (t[k] & 0x3F);
  }
  return cp;
}

/* in place: 'len' chars at 'pos' are replaced by the bytes 'ins'. Only the blocks touched change: a full block is split, a block left
   empty goes away, two neighbours that fit in one are merged. The cursor ends on the block of the change. */
static void df_bs_splice(df_sroot* r, uint64_t pos, uint64_t len, const char* ins, uint64_t insBytes) {
  DF_STR_CHANGED();
  if (pos > r->chars) {
    pos = r->chars;
  }
  if (len > r->chars - pos) {
    len = r->chars - pos;
  }
  uint64_t c = 0;
  uint64_t y = 0;
  df_sblock* b = r->first ? df_bs_seek(r, pos, &c, &y) : NULL;
  uint64_t off = b ? df_block_offset(b, pos - c) : 0;
  /* removal, from b on */
  uint64_t left = len;
  df_sblock* at = b;
  uint64_t from = off;
  while (left > 0 && at) {
    char* t = DF_BLOCK_TEXT(at);
    uint64_t end = from;
    uint64_t n = 0;
    while (end < at->used && n < left) {
      end++;
      while (end < at->used && ((unsigned char)t[end] & 0xC0) == 0x80) {
        end++;
      }
      n++;
    }
    memmove(t + from, t + end, at->used - end);
    at->used = (uint16_t)(at->used - (end - from));
    at->chars = (uint16_t)(at->chars - n);
    r->bytes -= end - from;
    r->chars -= n;
    left -= n;
    df_sblock* next = at->next;
    if (at->used == 0 && at != b) {
      df_block_unlink(r, at);
    }
    at = next;
    from = 0;
  }
  /* insertion at (b, off) */
  if (insBytes > 0) {
    if (!b) {
      b = df_bs_fill_after(r, NULL, ins, insBytes);
      b = r->first;
      c = 0;
      y = 0;
    } else if (b->used + insBytes <= DF_BLOCK_PAYLOAD) {
      char* t = DF_BLOCK_TEXT(b);
      uint64_t chars = df_utf8_count(ins, insBytes);
      memmove(t + off + insBytes, t + off, b->used - off);
      memcpy(t + off, ins, insBytes);
      b->used = (uint16_t)(b->used + insBytes);
      b->chars = (uint16_t)(b->chars + chars);
      r->bytes += insBytes;
      r->chars += chars;
    } else {
      /* b keeps its text up to off; the inserted bytes and the rest of b follow, in b and in new blocks after it */
      uint64_t tailBytes = b->used - off;
      char* tail = (char*)malloc(tailBytes ? tailBytes : 1);
      if (!tail) {
        df_out_of_memory();
      }
      memcpy(tail, DF_BLOCK_TEXT(b) + off, tailBytes);
      uint64_t tailChars = df_utf8_count(tail, tailBytes);
      b->used = (uint16_t)off;
      b->chars = (uint16_t)(b->chars - tailChars);
      r->bytes -= tailBytes;
      r->chars -= tailChars;
      df_sblock* last = df_bs_fill_after(r, b, ins, insBytes);
      df_bs_fill_after(r, last, tail, tailBytes);
      free(tail);
    }
  }
  if (!b) {
    return;
  }
  /* a block left empty goes; neighbours that fit in one block are merged */
  if (b->used == 0 && (b->prev || b->next)) {
    df_block_unlink(r, b);
    r->cur = NULL;
    return;
  }
  if (b->next && b->used + b->next->used <= DF_BLOCK_PAYLOAD && (b->used < DF_BLOCK_PAYLOAD / 2 || b->next->used < DF_BLOCK_PAYLOAD / 2)) {
    df_sblock* n = b->next;
    memcpy(DF_BLOCK_TEXT(b) + b->used, DF_BLOCK_TEXT(n), n->used);
    b->used = (uint16_t)(b->used + n->used);
    b->chars = (uint16_t)(b->chars + n->chars);
    df_block_unlink(r, n);
  }
  if (b->prev && b->prev->used + b->used <= DF_BLOCK_PAYLOAD && (b->used < DF_BLOCK_PAYLOAD / 2 || b->prev->used < DF_BLOCK_PAYLOAD / 2)) {
    df_sblock* p = b->prev;
    c -= p->chars;
    y -= p->used;
    memcpy(DF_BLOCK_TEXT(p) + p->used, DF_BLOCK_TEXT(b), b->used);
    p->used = (uint16_t)(p->used + b->used);
    p->chars = (uint16_t)(p->chars + b->chars);
    df_block_unlink(r, b);
    b = p;
  }
  if (r->bytes == 0) {
    df_bs_free_blocks(r);
    return;
  }
  r->cur = b;
  r->curChar = c;
  r->curByte = y;
}

static df_string df_bs_from(const char* p, uint64_t len) {
  df_sroot* r = df_bs_new();
  df_bs_push(r, p, len);
  return (df_string)r;
}

/* a new string with a copy of the bytes */
static df_string df_str_make(const char* p, uint64_t len) {
  if (len > DF_STR_SINGLE_MAX) {
    return df_bs_from(p, len);
  }
  char* text;
  df_string s = df_str_alloc(len, df_utf8_count(p, len), &text);
  memcpy(text, p, len);
  return s;
}

static df_string df_str_lit(const char* p, uint64_t len) {
  return df_str_make(p, len);
}

static df_string df_str_concat(df_string a, df_string b) {
  uint64_t total = df_str_len(a) + df_str_len(b);
  if (total > DF_STR_SINGLE_MAX) {
    df_sroot* r = df_bs_new();
    df_bs_push_str(r, a);
    df_bs_push_str(r, b);
    return (df_string)r;
  }
  df_sv x = df_view(a), y = df_view(b);
  char* text;
  df_string s = df_str_alloc(x.len + y.len, df_str_chars(a) + df_str_chars(b), &text);
  memcpy(text, x.p, x.len);
  memcpy(text + x.len, y.p, y.len);
  return s;
}

static df_string df_str_from_buf(const char* buf) {
  return df_str_make(buf, strlen(buf));
}

static df_string df_str_from_cstr(const char* text) {
  return df_str_make(text, strlen(text));
}

/* a copy of the text: the message of an exception stays valid after the exception is released */
static df_string df_str_dup_cstr(const char* text) {
  return df_str_make(text, strlen(text));
}

/* ---- ownership of strings (spec 4, 12) ----
   The owner frees a string at the end of its scope; a borrower never does. A literal of the program is never freed. */

/* ---- strings held by a StringIterator (spec 4.6). The key is the first allocation of the string, which never moves. While a string is
   held a change in place raises ModifyingIteratedCollectionException; a string that ends while it is held is dead: it is freed by the last
   iterator. Few strings are held at once, so it is a short list; while it is empty every question costs one comparison ---- */
typedef struct { const void* key; uint64_t count; bool dead; } df_sheld;
static df_sheld* df_sheld_list = NULL;
static uint64_t df_sheld_n = 0;
static uint64_t df_sheld_cap = 0;
#ifdef DF_TASKS
static df_mutex df_sheld_lock = DF_MUTEX_INIT;
#endif

static df_sheld* df_sheld_find(const void* key) {
  for (uint64_t i = 0; i < df_sheld_n; i++) {
    if (df_sheld_list[i].key == key) {
      return &df_sheld_list[i];
    }
  }
  return NULL;
}

/* an iterator starts holding the string */
static void df_str_hold(df_string s) {
  if (!s) {
    return;
  }
  DF_LOCK(df_sheld_lock);
  df_sheld* h = df_sheld_find(s);
  if (h) {
    h->count++;
  } else {
    if (df_sheld_n == df_sheld_cap) {
      df_sheld_cap = df_sheld_cap ? df_sheld_cap * 2 : 8;
      df_sheld_list = (df_sheld*)realloc(df_sheld_list, df_sheld_cap * sizeof(df_sheld));
      if (!df_sheld_list) {
        df_out_of_memory();
      }
    }
    df_sheld_list[df_sheld_n++] = (df_sheld){ s, 1, false };
  }
  DF_UNLOCK(df_sheld_lock);
}

/* true when an iterator holds the string: a change in place raises */
static bool df_str_held(df_string s) {
  if (DF_ATOMIC_LOAD(df_sheld_n) == 0 || !s) {
    return false;
  }
  DF_LOCK(df_sheld_lock);
  bool held = df_sheld_find(s) != NULL;
  DF_UNLOCK(df_sheld_lock);
  return held;
}

/* the string at *slot is held: raises (the caller returns without changing it) */
static bool df_str_locked(df_string* slot) {
  if (df_str_held(*slot)) {
    df_raise(&df_desc_ModifyingIteratedCollectionException, "string");
    return true;
  }
  return false;
}

/* the string ends: false when an iterator holds it, which frees it later (df_str_release) */
static bool df_str_end_held(df_string s) {
  if (DF_ATOMIC_LOAD(df_sheld_n) == 0) {
    return false;
  }
  DF_LOCK(df_sheld_lock);
  df_sheld* h = df_sheld_find(s);
  if (h) {
    h->dead = true;
  }
  DF_UNLOCK(df_sheld_lock);
  return h != NULL;
}

static void df_str_free(df_string s);

/* an iterator stops holding the string; the last one frees a string that ended meanwhile */
static void df_str_release(df_string s) {
  if (!s) {
    return;
  }
  DF_LOCK(df_sheld_lock);
  df_sheld* h = df_sheld_find(s);
  bool freeIt = false;
  if (h && --h->count == 0) {
    freeIt = h->dead;
    *h = df_sheld_list[--df_sheld_n];
  }
  DF_UNLOCK(df_sheld_lock);
  if (freeIt) {
    df_str_free(s);
  }
}

static void df_str_free(df_string s) {
  uint8_t* h = (uint8_t*)s;
  if (!h) {
    return;
  }
  if (df_str_end_held(s)) {
    return;   /* an iterator still reads it (spec 4.6) */
  }
  if ((h[0] & 0x0F) == DF_STR_MOVED) {
    uint8_t* to;
    memcpy(&to, h + 4, sizeof to);
    df_str_free((df_string)to);
    DF_STR_CHANGED();   /* a hint can be about its text before the move */
    DF_STR_TRACE_FREE();
    free(h);
    return;
  }
  if ((h[0] & 0x0F) == DF_STR_LITERAL && !(h[0] & DF_STR_HEAP)) {
    return;
  }
  if (!df_is_block(h)) {
    df_sv v = df_view(s);
    if (v.len >= DF_STR_HINT_MIN && v.chars != v.len) {
      DF_STR_CHANGED();   /* a text text[pos] can remember (the address may come back) */
    }
  }
  if (df_is_cstr(h)) {
    df_cstr_release(h);
  }
  if (df_is_block(h)) {
    df_bs_free_blocks((df_sroot*)h);
  }
  DF_STR_TRACE_FREE();
  free(h);
}

/* a copy that its receiver owns (a literal is shared: it is never freed) */
static df_string df_str_dup(df_string s) {
  const uint8_t* h = df_str_res(s);
  if (!h || ((h[0] & 0x0F) == DF_STR_LITERAL && !(h[0] & DF_STR_HEAP))) {
    return (df_string)h;
  }
  if (df_is_block(h) && ((const df_sroot*)h)->bytes > DF_STR_SINGLE_MAX) {
    df_sroot* r = df_bs_new();   /* a copy is in the smallest form: blocks packed full, or a single block */
    df_bs_push_str(r, s);
    return (df_string)r;
  }
  df_sv v = df_view(s);
  char* text;
  df_string r = df_str_alloc(v.len, df_str_chars(s), &text);
  memcpy(text, v.p, v.len);
  return r;
}

/* a variable: the old string ends when the variable owned it; 'fresh' says whether the variable owns the new one */
static void df_str_set(df_string* slot, bool* owned, df_string value, bool fresh) {
  df_string old = *slot;
  if (old == value) {
    *owned = *owned || fresh;
    return;
  }
  if (*owned) {
    df_str_free(old);
  }
  *slot = value;
  *owned = fresh;
}

/* a variable that only borrows its text takes a copy of its own (strings behave as values, spec 4) */
static df_string* df_str_mine(df_string* slot, bool* owned) {
  if (!*owned) {
    *slot = df_str_dup(*slot);
    *owned = true;
  }
  return slot;
}

/* the copy that a parameter took of its text ends with the function */
static void df_str_keep_end(df_string* kept) {
  df_str_free(*kept);
}

/* a place that always owns its string (a field, an item): a borrowed value is copied */
static void df_str_put(df_string* slot, df_string value, bool fresh) {
  df_string old = *slot;
  if (old == value) {
    return;
  }
  *slot = fresh ? value : df_str_dup(value);
  df_str_free(old);
}

/* the value of an owning place: a new string is kept, a borrowed one is copied */
static df_string df_str_own(df_string value, bool fresh) {
  return fresh ? value : df_str_dup(value);
}

/* a + b when the result takes the place of a, which is freed (code that builds a text); catx frees b too */
static df_string df_str_cat(df_string a, df_string b) {
  df_string r = df_str_concat(a, b);
  df_str_free(a);
  return r;
}

static df_string df_str_catx(df_string a, df_string b) {
  df_string r = df_str_concat(a, b);
  df_str_free(a);
  df_str_free(b);
  return r;
}

/* the end of a variable that may own its string */
static void df_str_drop(df_string* slot, bool* owned) {
  if (*owned) {
    df_str_free(*slot);
  }
  *slot = NULL;
  *owned = false;
}

/* ---- changes in place (spec 4.1): the string keeps its identity (its first allocation), so a borrow sees the change ----
   A string that outgrows its allocation moves: its first allocation becomes class 13 (the high 4 bits keep its old class) and points to
   the new one; a second move frees the previous target. A literal of the program, or the empty string, is never written: the variable
   gets a new string of its own instead. */

/* the text bytes an allocation can hold (0 for a literal of the program, which is never written) */
static uint64_t df_str_cap(const uint8_t* t) {
  unsigned cls = t[0] & 0x0F;
  if (cls <= 7) {
    return ((uint64_t)32 << cls) - 5;
  }
  if (cls == DF_STR_LITERAL && (t[0] & DF_STR_HEAP)) {
    return df_str_w64(t + 12);
  }
  return 0;
}

static char* df_str_text(uint8_t* t) {
  if (df_is_cstr(t)) {
    return df_cstr_text(t);
  }
  return (char*)t + ((t[0] & 0x0F) <= 7 ? 4 : 20);
}

static void df_str_set_lens(uint8_t* t, uint64_t bytes, uint64_t chars) {
  /* the text changed in place: a remembered text[pos] is forgotten when the text was or becomes one a hint can be about */
  uint64_t oldBytes, oldChars;
  if ((t[0] & 0x0F) <= 7) {
    uint16_t c;
    memcpy(&c, t + 2, sizeof c);
    oldBytes = (uint64_t)(t[0] >> 4) | ((uint64_t)t[1] << 4);
    oldChars = c;
  } else {
    oldChars = df_str_w64(t + 4);
    oldBytes = df_str_w64(t + 12);
  }
  if ((oldBytes >= DF_STR_HINT_MIN && oldChars != oldBytes) || (bytes >= DF_STR_HINT_MIN && chars != bytes)) {
    DF_STR_CHANGED();
  }
  if ((t[0] & 0x0F) <= 7) {
    t[0] = (uint8_t)((t[0] & 0x0F) | ((bytes & 0x0F) << 4));
    t[1] = (uint8_t)(bytes >> 4);
    uint16_t c = (uint16_t)chars;
    memcpy(t + 2, &c, sizeof c);
  } else {
    uint32_t w[4] = { (uint32_t)chars, (uint32_t)(chars >> 32), (uint32_t)bytes, (uint32_t)(bytes >> 32) };
    memcpy(t + 4, w, sizeof w);
  }
  df_str_text(t)[bytes] = 0;
}

/* the byte offset of a char position in a text (the end when the position is past it) */
static uint64_t df_utf8_offset(const char* p, uint64_t len, uint64_t chars) {
  uint64_t n = 0;
  for (uint64_t i = 0; i < len; i++) {
    if (((unsigned char)p[i] & 0xC0) != 0x80) {
      if (n == chars) {
        return i;
      }
      n++;
    }
  }
  return len;
}

/* the place takes the new string 'value' as its text and keeps its identity: a block string keeps its root and takes the blocks of
   value; a smaller form points to value from its first allocation (class 13); the empty string or a literal is simply replaced */
static void df_str_become(df_string* slot, bool* owned, df_string value) {
  uint8_t* f = (uint8_t*)*slot;
  uint8_t* t = (uint8_t*)df_str_res(*slot);
  if (!t || (!df_is_block(t) && (t[0] & 0x0F) == DF_STR_LITERAL && !(t[0] & DF_STR_HEAP))) {
    *slot = value;
    *owned = value != NULL;
    return;
  }
  if (df_is_block(t)) {
    df_sroot* r = (df_sroot*)t;
    df_bs_free_blocks(r);
    df_sroot* v = (df_sroot*)df_str_res(value);
    if (df_is_block((const uint8_t*)v) && (uint8_t*)v == (uint8_t*)value) {
      r->first = v->first;
      r->last = v->last;
      r->chars = v->chars;
      r->bytes = v->bytes;
      v->first = v->last = NULL;
      df_str_free(value);
    } else {
      df_bs_push_str(r, value);
      df_str_free(value);
    }
    return;
  }
  if (f != t) {
    df_str_free((df_string)t);
  } else {
    if (df_is_cstr(f)) {
      df_cstr_release(f);   /* a C string becomes a regular one */
    }
    unsigned old = (f[0] & 0x0F) <= 7 ? (f[0] & 0x0F) : 0x0F;
    f[0] = (uint8_t)(DF_STR_MOVED | (old << 4));
  }
  memcpy(f + 4, &value, sizeof value);
}

/* room for 'bytes' bytes (4091 at most) in a string that is not a block string, keeping its first 'keep' bytes; returns the allocation
   to write into (bytes > 0) */
static uint8_t* df_str_room(df_string* slot, bool* owned, uint64_t bytes, uint64_t keep) {
  uint8_t* f = (uint8_t*)*slot;
  uint8_t* t = (uint8_t*)df_str_res(*slot);
  if (t && bytes <= df_str_cap(t)) {
    return t;
  }
  char* text;
  uint8_t* n = (uint8_t*)df_str_alloc(bytes, 0, &text);
  if (t && keep) {
    memcpy(text, df_str_text(t), keep);
  }
  if (!t || (df_str_cap(t) == 0 && !df_is_cstr(t))) {
    *slot = (df_string)n;   /* the empty string or a literal: the variable gets a string of its own */
    *owned = true;
    return n;
  }
  if (f != t) {
    df_str_free((df_string)t);   /* moved already: the previous target was reached only through the first allocation */
  } else {
    if (df_is_cstr(f)) {
      df_cstr_release(f);   /* a C string becomes a regular one: its text was copied above */
    }
    unsigned old = (f[0] & 0x0F) <= 7 ? (f[0] & 0x0F) : 0x0F;
    f[0] = (uint8_t)(DF_STR_MOVED | (old << 4));
  }
  memcpy(f + 4, &n, sizeof n);
  return n;
}

static void df_str_clear(df_string* slot, bool* owned) {
  if (df_str_locked(slot)) {
    return;
  }
  uint8_t* t = (uint8_t*)df_str_res(*slot);
  if (!t) {
    return;
  }
  if (df_is_block(t)) {
    df_bs_free_blocks((df_sroot*)t);   /* it stays a block string, empty */
    return;
  }
  if (df_is_cstr(t)) {
    df_cstr_release(t);   /* a C string becomes a regular one, empty: its 32-byte first allocation is a class 0 */
    t[0] = 0;
    df_str_set_lens(t, 0, 0);
    return;
  }
  if (df_str_cap(t) == 0) {
    *slot = NULL;   /* a literal is not written */
    *owned = false;
    return;
  }
  df_str_set_lens(t, 0, 0);
}

/* s += text */
static void df_str_append(df_string* slot, bool* owned, df_string add) {
  if (df_str_locked(slot)) {
    return;
  }
  df_sv a = df_view(add);
  if (a.len == 0) {
    return;
  }
  bool same = df_str_res(add) == df_str_res(*slot);
  df_string source = same ? df_str_dup(add) : add;   /* s += s: the text may move while it is copied */
  uint8_t* target = (uint8_t*)df_str_res(*slot);
  uint64_t len = df_str_len(*slot);
  if (df_is_block(target)) {
    df_bs_push_str((df_sroot*)target, source);   /* the end of the last block, then new blocks */
    if (same) {
      df_str_free(source);
    }
    return;
  }
  if (len + df_str_len(source) > DF_STR_SINGLE_MAX) {
    df_sroot* r = df_bs_new();   /* beyond 4091 bytes it becomes a block string */
    df_bs_push_str(r, *slot);
    df_bs_push_str(r, source);
    df_str_become(slot, owned, (df_string)r);
    if (same) {
      df_str_free(source);
    }
    return;
  }
  a = df_view(source);
  uint64_t chars = df_str_chars(*slot) + df_str_chars(source);
  uint8_t* t = df_str_room(slot, owned, len + a.len, len);
  memcpy(df_str_text(t) + len, a.p, a.len);
  df_str_set_lens(t, len + a.len, chars);
  if (same) {
    df_str_free(source);
  }
}

/* the string at *slot takes the text of 'value', a new string that ends here (s.trim() and s = s.trim() in place) */
static void df_str_take(df_string* slot, bool* owned, df_string value) {
  if (df_str_locked(slot)) {
    if (df_str_res(value) != df_str_res(*slot)) {
      df_str_free(value);   /* the new text ends here: it is not taken */
    }
    return;
  }
  const uint8_t* t = df_str_res(*slot);
  if (t == df_str_res(value)) {
    return;
  }
  if (df_is_block(t) || df_str_len(value) > DF_STR_SINGLE_MAX) {
    df_str_become(slot, owned, value);   /* a block string stays one; a text beyond 4091 bytes is a block string */
    return;
  }
  df_sv v = df_view(value);
  if (!t || (df_str_cap(t) == 0 && !df_is_cstr(t))) {
    *slot = value;   /* the empty string or a literal: the new string becomes the variable's own */
    *owned = value != NULL;
    return;
  }
  if (v.len == 0) {
    df_str_clear(slot, owned);
  } else {
    uint8_t* room = df_str_room(slot, owned, v.len, 0);
    memcpy(df_str_text(room), v.p, v.len);
    df_str_set_lens(room, v.len, df_str_chars(value));
  }
  df_str_free(value);
}

/* the smallest form: a moved string goes back into its first allocation when it fits, otherwise into the smallest class */
static void df_str_shrink(df_string* slot) {
  if (df_str_locked(slot)) {
    return;
  }
  uint8_t* f = (uint8_t*)*slot;
  uint8_t* t = (uint8_t*)df_str_res(*slot);
  if (df_is_block(t)) {
    df_sroot* r = (df_sroot*)t;
    if (r->bytes <= DF_STR_SINGLE_MAX) {
      df_sv v = df_view(*slot);
      uint64_t chars = r->chars;
      unsigned old = f[0] >> 4;
      if (f != t && old <= 7 && v.len <= ((uint64_t)32 << old) - 5) {
        memmove(f + 4, v.p, v.len);   /* back into the first allocation */
        f[0] = (uint8_t)old;
        df_str_set_lens(f, v.len, chars);
        df_str_free((df_string)t);
        return;
      }
      if (f == t && v.len <= 59) {
        df_bs_free_blocks(r);   /* the root takes the text as a class 1 (it has 64 bytes) */
        memmove(f + 4, v.p, v.len);
        f[0] = 1;
        df_str_set_lens(f, v.len, chars);
        return;
      }
      df_string n = df_str_make(v.p, v.len);
      if (f == t) {
        df_bs_free_blocks(r);
        f[0] = (uint8_t)(DF_STR_MOVED | (0x0F << 4));
        memcpy(f + 4, &n, sizeof n);
      } else {
        memcpy(f + 4, &n, sizeof n);
        df_str_free((df_string)t);
      }
      return;
    }
    uint64_t blocks = 0;
    for (df_sblock* b = r->first; b; b = b->next) {
      blocks++;
    }
    if (blocks > (r->bytes + DF_BLOCK_PAYLOAD - 1) / DF_BLOCK_PAYLOAD) {
      df_sroot* packed = df_bs_new();   /* the blocks packed full */
      df_bs_push_str(packed, (df_string)r);
      df_bs_free_blocks(r);
      r->first = packed->first;
      r->last = packed->last;
      r->chars = packed->chars;
      r->bytes = packed->bytes;
      packed->first = packed->last = NULL;
      df_str_free((df_string)packed);
    }
    return;
  }
  if (!t || t == f) {
    return;   /* not moved: the first allocation is its identity and stays */
  }
  df_sv v = df_view(*slot);
  uint64_t chars = df_str_chars(*slot);
  unsigned old = f[0] >> 4;
  if (old <= 7 && v.len <= ((uint64_t)32 << old) - 5) {
    memmove(f + 4, v.p, v.len);
    f[0] = (uint8_t)old;
    df_str_set_lens(f, v.len, chars);
    df_str_free((df_string)t);
    return;
  }
  char* text;
  uint8_t* n = (uint8_t*)df_str_alloc(v.len, chars, &text);
  if (n && df_str_cap(n) >= df_str_cap(t)) {
    df_str_free((df_string)n);
    return;
  }
  memcpy(text, v.p, v.len);
  memcpy(f + 4, &n, sizeof n);
  df_str_free((df_string)t);
}

/* insert, remove, replaceAt and prepend in place: 'len' chars at 'pos' are replaced by the text of ins (NULL: nothing). A block string
   changes only the blocks touched; a smaller string is rebuilt and taken */
static void df_str_splice_in(df_string* slot, bool* owned, uint64_t pos, uint64_t len, df_string ins) {
  if (df_str_locked(slot)) {
    return;
  }
  uint8_t* t = (uint8_t*)df_str_res(*slot);
  if (df_is_block(t)) {
    df_string copy = df_str_res(ins) == t ? df_str_dup(ins) : NULL;
    df_sv v = df_view(copy ? copy : ins);
    df_bs_splice((df_sroot*)t, pos, len, v.p, v.len);
    df_str_free(copy);
    return;
  }
  df_sv s = df_view(*slot);
  df_sv v = df_view(ins);
  bool ascii = DF_SV_ASCII(s);   /* the char positions are the byte offsets */
  uint64_t from = ascii ? (pos < s.len ? pos : s.len) : df_utf8_offset(s.p, s.len, pos);
  uint64_t to = from + (ascii ? (len < s.len - from ? len : s.len - from) : df_utf8_offset(s.p + from, s.len - from, len));
  uint64_t total = s.len - (to - from) + v.len;
  char* text = (char*)malloc(total ? total : 1);
  if (!text) {
    df_out_of_memory();
  }
  memcpy(text, s.p, from);
  memcpy(text + from, v.p, v.len);
  memcpy(text + from + v.len, s.p + to, s.len - to);
  df_string changed = df_str_make(text, total);
  free(text);
  df_str_take(slot, owned, changed);
}

/* the string an item of a collection keeps (spec 4): always its own copy, in its smallest form. A new string already in its
   smallest form is kept; a borrowed one, a moved one or one in a bigger class than it needs is copied */
static df_string df_str_item(df_string value, bool fresh) {
  if (!fresh) {
    return df_str_dup(value);
  }
  const uint8_t* h = (const uint8_t*)value;
  if (!h) {
    return value;
  }
  unsigned cls = h[0] & 0x0F;
  if (cls == DF_STR_LITERAL || (cls <= 7 && (cls == 0 || df_str_len(value) > ((uint64_t)32 << (cls - 1)) - 5))) {
    return value;
  }
  if (cls == DF_STR_BLOCK && ((const df_sroot*)h)->bytes > DF_STR_SINGLE_MAX) {
    df_str_shrink(&value);   /* the blocks packed full */
    return value;
  }
  df_string copy = df_str_dup(value);
  df_str_free(value);
  return copy;
}

/* a place that has no flag of its own (a field, an item, a tuple item): it always owns */
static bool df_str_owner = true;

/* new strings that are only read in a statement (an operand, an argument): freed when the statement ends. A function frees the
   ones above the mark it took when it started, so the temporaries of its callers stay */
static DF_TLS df_string* df_tmps = NULL;
static DF_TLS bool* df_tmp_objs = NULL;   /* the entry is an object (dropped), not a string (freed) */
static DF_TLS void (**df_tmp_fns)(void*) = NULL;   /* the entry is a block ended by its own function (the arrays of a tuple) */
static DF_TLS size_t df_tmp_top = 0;
static DF_TLS size_t df_tmp_cap = 0;
static void df_drop(void* obj);

static void df_tmp_push(void* p, bool object) {
  if (df_tmp_top == df_tmp_cap) {
    df_tmp_cap = df_tmp_cap ? df_tmp_cap * 2 : 64;
    df_tmps = (df_string*)realloc(df_tmps, df_tmp_cap * sizeof(df_string));
    df_tmp_objs = (bool*)realloc(df_tmp_objs, df_tmp_cap * sizeof(bool));
    df_tmp_fns = (void (**)(void*))realloc(df_tmp_fns, df_tmp_cap * sizeof(void (*)(void*)));
    if (!df_tmps || !df_tmp_objs || !df_tmp_fns) {
      df_out_of_memory();
    }
  }
  df_tmp_objs[df_tmp_top] = object;
  df_tmp_fns[df_tmp_top] = NULL;
  df_tmps[df_tmp_top++] = (df_string)p;
}

static df_string df_tmp(df_string s) {
  if (s) {
    df_tmp_push((void*)s, false);
  }
  return s;
}

/* ---- string? (spec 7.1): the variable owns its string ---- */

/* a new string? that is only read: its string ends with the statement */
static df_opt_string df_opt_str_tmp(df_opt_string o) {
  o.val = df_tmp(o.val);
  return o;
}

/* a copy that its receiver owns */
static df_opt_string df_opt_str_dup(df_opt_string o) {
  o.val = o.has ? df_str_dup(o.val) : NULL;
  return o;
}

/* the variable takes value, which it owns; its old string ends */
static void df_opt_str_set(df_opt_string* slot, df_opt_string value) {
  df_string old = slot->val;
  *slot = value;
  if (old != value.val) {
    df_str_free(old);
  }
}

/* the end of a string? variable */
static void df_opt_str_drop(df_opt_string* slot) {
  df_str_free(slot->val);
  slot->has = false;
  slot->val = NULL;
}

/* string(addr) (spec 4.4.6): a null addr is null; freer: see df_str_from_c */
static df_opt_string df_str_from_c_opt(void* p, bool owned, df_cfree_fn freer) {
  df_opt_string o = { p != NULL, df_str_from_c(p, owned, freer) };
  return o;
}

/* a new object only used in a statement (an argument to a borrowing parameter, a receiver): it ends when the statement ends */
static void* df_tmpo(void* o) {
  if (o) {
    df_tmp_push(o, true);
  }
  return o;
}

/* a value only used in a statement that has its own way to end (a tuple that holds arrays): a copy of it in a block, ended by fn */
/* ---- function values (spec 13.3.5): { code, context }. A lambda without captures has no context; a context is counted: every holder
   has a usage, and the last one runs the end code of the lambda (it ends what the lambda owns) and frees the context ---- */
typedef struct df_lhead {
  int64_t rc;
  void (*end)(void*);
  void* (*clone)(const void*);   /* f! (spec 13.3.3): a new context, with what the lambda owns cloned and one usage */
} df_lhead;

typedef struct {
  void* code;
  df_lhead* ctx;
} df_fn;

static df_fn df_fn_retain(df_fn f) {
  if (f.ctx) {
    DF_ATOMIC_ADD(f.ctx->rc, 1);
  }
  return f;
}

static void df_fn_release(df_fn f) {
  if (f.ctx && DF_ATOMIC_SUB(f.ctx->rc, 1) == 0) {
    f.ctx->end(f.ctx);
    free(f.ctx);
  }
}

/* f! (spec 13.3.3): the same code with a context of its own; a lambda without captures is the same value */
static df_fn df_fn_clone(df_fn f) {
  if (f.ctx) {
    f.ctx = (df_lhead*)f.ctx->clone(f.ctx);
  }
  return f;
}

/* a variable takes a function value it owns a usage of; the old one is released */
static void df_fn_set(df_fn* slot, df_fn value) {
  df_fn old = *slot;
  *slot = value;
  df_fn_release(old);
}

/* sort(lambda) (spec 6.6): the lambda the comparer of the sort calls; saved and restored around each sort, so a sort inside a comparer works */
static DF_TLS df_fn df_sort_fn;
/* the exception the lambda of a sort let out: the comparer keeps the first one and the sort finishes; it is raised after the sort */
static DF_TLS df_exception* df_sort_err;

static void df_fn_drop(df_fn* slot) {
  df_fn_release(*slot);
  slot->code = NULL;
  slot->ctx = NULL;
}

static void* df_tmpf(void* p, void (*fn)(void*));

/* an item lent with & to a call keeps its collection frozen as an open iterator (spec 6.4, 13.1): the counter goes down with the
   temporaries of the statement */
static void df_iter_unfreeze(void* counter) {
  (*(df_uns*)counter)--;
}

static void df_fn_ctx_release(void* ctx) {
  df_fn f = { NULL, (df_lhead*)ctx };
  df_fn_release(f);
}

/* a new function value only used in this statement (called, or passed to a call): its usage ends with the statement */
static df_fn df_fn_tmp(df_fn f) {
  if (f.ctx) {
    df_tmpf(f.ctx, df_fn_ctx_release);
  }
  return f;
}

static void* df_tmpf(void* p, void (*fn)(void*)) {
  df_tmp_push(p, false);
  df_tmp_fns[df_tmp_top - 1] = fn;
  return p;
}

static void df_tmp_drop(size_t mark) {
  while (df_tmp_top > mark) {
    --df_tmp_top;
    if (df_tmp_fns[df_tmp_top]) {
      df_tmp_fns[df_tmp_top]((void*)df_tmps[df_tmp_top]);
    } else if (df_tmp_objs[df_tmp_top]) {
      df_drop((void*)df_tmps[df_tmp_top]);
    } else {
      df_str_free(df_tmps[df_tmp_top]);
    }
  }
}

/* the same string is equal; then the byte lengths, then the bytes (spec 4) */
static bool df_str_eq(df_string a, df_string b) {
  if (df_str_res(a) == df_str_res(b)) {
    return true;
  }
  df_sv x = df_view(a), y = df_view(b);
  return x.len == y.len && memcmp(x.p, y.p, x.len) == 0;
}

/* < <= > >= on strings (spec 6.2.2): by bytes, the same as code point order in UTF-8; a shorter prefix first */
static int df_str_order(df_string a, df_string b) {
  df_sv x = df_view(a), y = df_view(b);
  uint64_t n = x.len < y.len ? x.len : y.len;
  int c = n ? memcmp(x.p, y.p, n) : 0;
  if (c != 0) {
    return c < 0 ? -1 : 1;
  }
  return (x.len > y.len) - (x.len < y.len);
}

/* ---- objects (classes): every object starts with its class descriptor ---- */

typedef struct df_trait {
  uint64_t id;
  const char* name;
} df_trait;

/* how one class implements one trait: the function for each method and the offset of each property */
typedef struct {
  const df_trait* trait;
  const void* const* methods;
  const uint32_t* offsets;
} df_impl;

typedef struct df_class {
  uint64_t id;
  const char* name;
  const struct df_class* parent;
  const void* const* vtable;
  df_string (*str)(const void*);
  const df_impl* impls;
  uint32_t nimpls;
  void (*drop)(void*);   /* ends the object: its atEnd, then the objects it owns */
  df_uns (*hash)(const void*);   /* .hash (spec 6.2.1): the override of get_hash() or the default; NULL when the program uses no hash */
  void* (*clone)(const void*);   /* .clone() (spec 12.6): a new object; NULL when the class cannot be cloned (or nothing clones) */
  const char* bare;   /* the bare name of the class, for the default order (spec 6.2.2) */
  /* the compareTo of the class (trait Comparable, spec 11.2.1) that applies to other: its depth (the most specific has the highest, -1 when none
     applies); with run it calls it and gives the sign of the result. NULL when the class is not Comparable */
  int (*cmp)(const void* self, const void* other, int* depth, bool run);
} df_class;

typedef struct { const df_class* cls; } df_object;

/* x is Class: the class of the object, or one of its parents */
static bool df_is(const void* obj, const df_class* cls) {
  if (obj == NULL) {
    return false;
  }
  for (const df_class* c = ((const df_object*)obj)->cls; c; c = c->parent) {
    if (c == cls) {
      return true;
    }
  }
  return false;
}

static const df_impl* df_impl_of(const void* obj, const df_trait* trait) {
  const df_class* c = ((const df_object*)obj)->cls;
  for (uint32_t i = 0; i < c->nimpls; i++) {
    if (c->impls[i].trait == trait) {
      return &c->impls[i];
    }
  }
  return NULL;
}

/* x is TraitName */
static bool df_has_trait(const void* obj, const df_trait* trait) {
  return obj != NULL && df_impl_of(obj, trait) != NULL;
}

/* a destroyed object keeps its memory but points to this class */
static df_string df_dead_str(const void* obj) {
  (void)obj;
  return df_str_lit("(destroyed)", 11);
}

static const df_class df_dead_class = { 0, "(destroyed)", NULL, NULL, df_dead_str, NULL, 0, NULL, NULL, NULL, "(destroyed)", NULL };

#define DF_IS_DEAD(p) (((const df_object*)(p))->cls == &df_dead_class)

/* the exception of a compareTo called by a comparison that cannot raise it there (sort, the keys of a map): the caller raises it after */
static DF_TLS df_exception* df_cmp_err = NULL;

/* the order of two objects (spec 6.2.2): the most specific compareTo that applies (trait Comparable, of either object; the left one on a tie),
   otherwise null first, then the bare names of the classes, then the addresses */
static int df_obj_cmp(const void* a, const void* b) {
  if (a == b) {
    return 0;
  }
  const df_class* ca = a != NULL ? ((const df_object*)a)->cls : NULL;
  const df_class* cb = b != NULL ? ((const df_object*)b)->cls : NULL;
  int da = -1, db = -1;
  if (ca != NULL && ca->cmp != NULL) {
    (void)ca->cmp(a, b, &da, false);
  }
  if (cb != NULL && cb->cmp != NULL) {
    (void)cb->cmp(b, a, &db, false);
  }
  if (da >= 0 && da >= db) {
    return ca->cmp(a, b, &da, true);
  }
  if (db >= 0) {
    return -cb->cmp(b, a, &db, true);
  }
  if (a == NULL || b == NULL) {
    return a == NULL ? -1 : 1;
  }
  int c = strcmp(ca->bare, cb->bare);
  if (c != 0) {
    return c < 0 ? -1 : 1;
  }
  return (uintptr_t)a < (uintptr_t)b ? -1 : 1;
}

/* a comparer of the items of a sort that are objects (pointers to them) */
static int df_cmp_objp(const void* a, const void* b) {
  return df_obj_cmp(*(const void* const*)a, *(const void* const*)b);
}

/* a clone of an object by its class at run time (spec 12.6): null for null, a destroyed object or a class that cannot be cloned */
static void* df_clone_obj(const void* obj) {
  if (obj == NULL || DF_IS_DEAD(obj)) {
    return NULL;
  }
  const df_class* c = ((const df_object*)obj)->cls;
  return c->clone != NULL ? c->clone(obj) : NULL;
}

/* the end of an object (spec 11.4): its atEnd blocks run, what it owns ends, it is marked dead; its memory stays (df_drop frees it);
   ending a destroyed object is a double free */
static bool df_end_obj(void* obj) {
  if (obj == NULL) {
    return false;
  }
  const df_class* c = ((const df_object*)obj)->cls;
  if (c == &df_dead_class) {
    fflush(stdout);
    printf("Double free\n");
    df_panic(DF_PANIC_UNHANDLED);
  }
  if (c != NULL && c->drop != NULL) {
    c->drop(obj);
  }
  return c != NULL;
}

/* releases the ownership held by a variable: the object ends and its memory is freed (spec 12). Built with --debug (DF_KEEP_DEAD) the
   memory stays, marked dead: a later use raises NullPointerException, a second end is a double free (Compiler_Options --debug) */
static void df_drop(void* obj) {
  if (df_end_obj(obj)) {
#ifndef DF_KEEP_DEAD
    free(obj);
#endif
  }
}

/* ---- mutex (spec 20.13): a recursive lock, taken with enforce. The owner is the thread that holds it (the address of a thread-local
   mark); the same thread takes it again at once. Without threads (no DF_TASKS) it is always free ---- */
typedef struct {
  int64_t timeout;    /* milliseconds, from the declaration (spec 20.13: required, above 0) */
  uintptr_t owner;    /* 0: free */
  int64_t depth;
} df_mtx;

static DF_TLS char df_thread_mark;

/* ---- the fair queues of the locks (G1: mutex, semaphore, &@T): who waits for a busy lock gets it in the order of arrival. One list
   for every lock, keyed by its address; a waiter tries to take the lock only when it is the first one for that key, an unlock wakes
   the waiters. A free lock with nobody waiting is taken with one atomic operation ---- */
#ifdef DF_TASKS
typedef struct df_fq_node {
  struct df_fq_node* next;
  const void* key;
} df_fq_node;

#ifdef _WIN32
static df_mutex df_fq_lock = SRWLOCK_INIT;
static CONDITION_VARIABLE df_fq_changed = CONDITION_VARIABLE_INIT;
#else
static df_mutex df_fq_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t df_fq_changed = PTHREAD_COND_INITIALIZER;
#endif
static df_fq_node* df_fq_head = NULL;
static df_fq_node* df_fq_tail = NULL;
static int64_t df_fq_waiters = 0;   /* 0: an unlock wakes nobody, a lock takes the fast path */

static void df_fq_broadcast(void) {
#ifdef _WIN32
  WakeAllConditionVariable(&df_fq_changed);
#else
  pthread_cond_broadcast(&df_fq_changed);
#endif
}

static void df_fq_leave(df_fq_node* n) {
  df_fq_node* before = NULL;
  for (df_fq_node* at = df_fq_head; at; before = at, at = at->next) {
    if (at == n) {
      if (before) {
        before->next = at->next;
      } else {
        df_fq_head = at->next;
      }
      if (df_fq_tail == at) {
        df_fq_tail = before;
      }
      break;
    }
  }
  DF_ATOMIC_SUB(df_fq_waiters, 1);
}

static bool df_fq_first(df_fq_node* n) {
  for (df_fq_node* at = df_fq_head; at; at = at->next) {
    if (at->key == n->key) {
      return at == n;
    }
  }
  return false;
}

/* an unlock: the waiters look again */
static void df_fq_wake(void) {
  if (DF_ATOMIC_LOAD(df_fq_waiters) == 0) {
    return;
  }
  df_mutex_lock(&df_fq_lock);
  df_fq_broadcast();
  df_mutex_unlock(&df_fq_lock);
}

/* waits in line for the lock at key: take(obj, want) tries it once; false when until passes or the cancel signal arrives (spec 20.10).
   serve: NULL serves the calls through the handle as every wait does (DF_SERVING); DF_FQ_NOSERVE serves none; a task serves its calls */
#define DF_FQ_NOSERVE ((void*)1)
static bool df_fq_acquire(const void* key, bool (*take)(void* obj, int64_t want), void* obj, int64_t want, int64_t until, void* serve) {
  df_fq_node n = { NULL, key };
  df_mutex_lock(&df_fq_lock);
  if (df_fq_tail) {
    df_fq_tail->next = &n;
  } else {
    df_fq_head = &n;
  }
  df_fq_tail = &n;
  DF_ATOMIC_ADD(df_fq_waiters, 1);
  bool got = false;
  for (;;) {
    if (df_fq_first(&n) && take(obj, want)) {
      got = true;
      break;
    }
    int64_t left = until - df_mono_ms();
    if (left <= 0 || DF_CANCEL_ASKED()) {
      break;
    }
    df_mutex_unlock(&df_fq_lock);
    if (serve == NULL) {
      DF_SERVE_WHILE_WAITING();   /* in taskRun(): the calls through the handle (spec 20.8) */
    } else if (serve != DF_FQ_NOSERVE && df_serve_hook != NULL) {
      df_serve_hook(serve);
    }
    df_mutex_lock(&df_fq_lock);
    if (df_fq_first(&n) && take(obj, want)) {
      got = true;   /* freed while the calls were served: its wake came before this sleep, so it is taken now */
      break;
    }
    int64_t slice = left < 10 ? left : 10;   /* short: the calls to serve and the cancel signal are seen */
#ifdef _WIN32
    SleepConditionVariableSRW(&df_fq_changed, &df_fq_lock, (DWORD)slice, 0);
#else
    struct timespec at;
    clock_gettime(CLOCK_REALTIME, &at);
    int64_t ns = at.tv_nsec + slice * 1000000;
    at.tv_sec += ns / 1000000000;
    at.tv_nsec = ns % 1000000000;
    pthread_cond_timedwait(&df_fq_changed, &df_fq_lock, &at);
#endif
  }
  df_fq_leave(&n);
  df_fq_broadcast();   /* the next one in line may be first now */
  df_mutex_unlock(&df_fq_lock);
  return got;
}
#endif

#ifdef DF_TASKS
static DF_TLS uintptr_t df_mtx_want;   /* the thread that waits in line for a mutex (df_mtx_take) */
static bool df_mtx_take(void* obj, int64_t unused) {
  (void)unused;
  return DF_ATOMIC_CAS(((df_mtx*)obj)->owner, (uintptr_t)0, df_mtx_want);
}
#endif

/* waits at most ms (-1: the timeout of the mutex; 0: one try); false when it stays busy */
static bool df_mtx_lock(df_mtx* m, int64_t ms) {
  uintptr_t me = (uintptr_t)&df_thread_mark;
  if (DF_ATOMIC_LOAD(m->owner) == me) {
    m->depth++;
    return true;
  }
#ifdef DF_TASKS
  if (ms < 0) {
    ms = m->timeout;
  }
  if (DF_ATOMIC_LOAD(df_fq_waiters) != 0 || !DF_ATOMIC_CAS(m->owner, (uintptr_t)0, me)) {
    df_mtx_want = me;
    if (!df_fq_acquire(m, df_mtx_take, m, 0, df_mono_ms() + ms, NULL)) {   /* in line (G1) */
      return false;
    }
  }
#else
  (void)ms;
  m->owner = me;
#endif
  m->depth = 1;
  return true;
}

static void df_mtx_unlock(df_mtx* m) {
  if (--m->depth == 0) {
    DF_ATOMIC_STORE(m->owner, (uintptr_t)0);
#ifdef DF_TASKS
    df_fq_wake();   /* the first one in line takes it (G1) */
#endif
  }
}

/* ---- semaphore (spec 20.14): a counter of permits, taken with enforce (one, or take(n)) and given back at the end of its block. Without
   threads (no DF_TASKS) a busy one fails at once ---- */
typedef struct {
  int64_t timeout;    /* milliseconds, from the declaration; 0: one try */
  int64_t permits;    /* the permits free now */
} df_sem;

#ifdef DF_TASKS
static bool df_sem_try(void* obj, int64_t n) {
  df_sem* s = (df_sem*)obj;
  for (;;) {
    int64_t have = DF_ATOMIC_LOAD(s->permits);
    if (have < n) {
      return false;
    }
    if (DF_ATOMIC_CAS(s->permits, have, have - n)) {
      return true;
    }
  }
}
#endif

/* takes n permits, waiting at most ms (-1: the timeout of the semaphore; 0: one try); false when they stay busy */
static bool df_sem_take(df_sem* s, int64_t n, int64_t ms) {
#ifdef DF_TASKS
  if (ms < 0) {
    ms = s->timeout;
  }
  if (DF_ATOMIC_LOAD(df_fq_waiters) == 0 && df_sem_try(s, n)) {
    return true;
  }
  return df_fq_acquire(s, df_sem_try, s, n, df_mono_ms() + ms, NULL);   /* in line (G1): a large take is not passed by smaller ones */
#else
  (void)ms;
  if (s->permits < n) {
    return false;
  }
  s->permits -= n;
  return true;
#endif
}

static void df_sem_give(df_sem* s, int64_t n) {
  DF_ATOMIC_ADD(s->permits, n);
#ifdef DF_TASKS
  df_fq_wake();
#endif
}

/* reference counting (spec 12.7, the Rust Rc model): a counted variable holds the counting block of its object; the counting system owns the
   object and each holder is a user. The last release ends the object; the block stays while weak references need it. A null variable holds
   no block (NULL) and no usage */
typedef struct df_rc { df_uns users; df_uns weaks; void* obj; bool locked; int64_t timeout; uint8_t kind; uintptr_t owner; bool isNull; } df_rc;   /* isNull: a cell of a nullable value holding null (&@T?, spec 12.7) */   /* owner: the thread that holds the lock (0: free) */   /* kind: 0 an object, 1 a value cell, 2 a string cell */

static df_rc* df_rc_new(void* obj) {
  if (obj == NULL) {
    return NULL;
  }
  df_rc* rc = (df_rc*)df_alloc(sizeof(df_rc));
  rc->users = 1;
  rc->weaks = 0;
  rc->obj = obj;
  rc->locked = false;
  rc->timeout = 0;
  rc->kind = 0;
  rc->owner = 0;
  rc->isNull = false;
  return rc;
}

/* a counted value (spec 12.7, @i32, &@i32): a cell on the heap with a copy of the value, shared by its users */
static df_rc* df_rc_new_val(const void* value, size_t size) {
  void* cell = df_alloc(size);
  memcpy(cell, value, size);
  df_rc* rc = df_rc_new(cell);
  rc->kind = 1;
  return rc;
}

/* &@T? (spec 12.7): null written into the shared cell, every user reads it; a string cell keeps an empty text of its own */
static void df_rc_cell_null(df_rc* rc) {
  if (rc->kind == 2 && !rc->isNull) {
    df_str_free(*(df_string*)rc->obj);
    *(df_string*)rc->obj = df_str_lit("", 0);
  }
  rc->isNull = true;
}

/* a counted string (@string, &@string): the cell owns its string ('fresh' says whether it is already owned, otherwise a compact copy) */
static df_rc* df_rc_new_str(df_string value, bool fresh) {
  df_string* cell = (df_string*)df_alloc(sizeof(df_string));
  *cell = fresh ? value : df_str_dup(value);
  df_rc* rc = df_rc_new(cell);
  rc->kind = 2;
  return rc;
}

/* with threads (DF_TASKS): the counts change atomically; the end of the last user and the end of the last weak reference decide under this
   lock which of them frees the counting block. A release that reaches 0 empties obj under the lock: a weak end that sees users == 0 and
   obj != NULL leaves the block to that release */
#ifdef DF_TASKS
static df_mutex df_rc_end_lock = DF_MUTEX_INIT;
#endif

/* one more user of the same object */
static df_rc* df_rc_use(df_rc* rc) {
  if (rc != NULL) {
    DF_ATOMIC_ADD(rc->users, 1);
  }
  return rc;
}

/* a user releases its usage: at 0 the object ends (final, the count never rises again) */
static void df_rc_release(df_rc* rc) {
  if (rc == NULL || DF_ATOMIC_SUB(rc->users, 1) != 0) {
    return;
  }
  DF_LOCK(df_rc_end_lock);
  void* obj = rc->obj;
  uint8_t kind = rc->kind;
  rc->obj = NULL;
  bool unused = DF_ATOMIC_LOAD(rc->weaks) == 0;
  DF_UNLOCK(df_rc_end_lock);
  if (unused) {
    free(rc);
  }
  if (kind == 0) {
    df_drop(obj);
    return;
  }
  if (kind == 2) {
    df_str_free(*(df_string*)obj);
  }
  free(obj);
}

/* the automatic lock of a copy out of a &@T value (spec 12.7): true when the cell can be read now (alive and not locked); with no
   threads a busy lock fails at once, as in enforce */
#define DF_RC_CAN_COPY(rc) ((rc) != NULL && (rc)->users > 0 && !(rc)->locked)

#define DF_RC_OBJ(T, rc) ((T)((rc) != NULL ? (rc)->obj : NULL))

/* a usage kept for one statement (a counted property read in an expression, spec 11.1.4): released with the temporaries of the statement */
static void df_rc_release_tmp(void* rc) {
  df_rc_release((df_rc*)rc);
}

/* the lock of a read/write counted object (spec 7.2.2, 12.7). @T() timeout ms sets the default wait of the object (0: tried once) */
static df_rc* df_rc_timeout(df_rc* rc, int64_t ms) {
  if (rc != NULL) {
    rc->timeout = ms < 0 ? 0 : ms;
  }
  return rc;
}

#ifdef DF_TASKS
static bool df_rc_try_lock(void* obj, int64_t unused) {
  (void)unused;
  return DF_ATOMIC_CAS(((df_rc*)obj)->locked, false, true);
}
#endif

/* enforce takes the lock, waiting at most ms (-1: the default of the object), and holds a usage with it so the object stays while it is
   locked. Without threads a busy lock is held by this same thread, which cannot release it while it waits, so the wait would always run
   out; it fails at once. With threads (DF_TASKS) the lock is taken atomically and a busy one is tried again until ms runs out */
static bool df_rc_lock(df_rc* rc, int64_t ms) {
  if (rc == NULL || DF_ATOMIC_LOAD(rc->users) == 0) {
    return false;
  }
#ifdef DF_TASKS
  if (ms < 0) {
    ms = rc->timeout;
  }
  if (DF_ATOMIC_LOAD(df_fq_waiters) != 0 || !DF_ATOMIC_CAS(rc->locked, false, true)) {
    if (!df_fq_acquire(rc, df_rc_try_lock, rc, 0, df_mono_ms() + ms, NULL)) {   /* in line (G1) */
      return false;
    }
  }
#else
  (void)ms;
  if (rc->locked) {
    return false;
  }
  rc->locked = true;
#endif
  DF_ATOMIC_STORE(rc->owner, (uintptr_t)&df_thread_mark);
  DF_ATOMIC_ADD(rc->users, 1);
  return true;
}

static void df_rc_release(df_rc* rc);

static void df_rc_unlock(df_rc* rc) {
  DF_ATOMIC_STORE(rc->owner, (uintptr_t)0);
  DF_ATOMIC_STORE(rc->locked, false);
#ifdef DF_TASKS
  df_fq_wake();
#endif
  df_rc_release(rc);
}

/* a read of a field held on the heap (a string, an object, an array, a collection) of a counted object, outside enforce (spec 12.7): it is
   copied under the lock of the object, so a write of another thread cannot free it during the copy. The wait has no limit (a write holds
   the lock only for its block); the thread that holds the lock already reads at once. Without threads nothing can write meanwhile */
static bool df_rc_read_lock(df_rc* rc) {
#ifdef DF_TASKS
  if (rc == NULL || DF_ATOMIC_LOAD(rc->owner) == (uintptr_t)&df_thread_mark) {
    return false;
  }
  while (!df_rc_lock(rc, 1000)) {
    if (DF_ATOMIC_LOAD(rc->users) == 0 || DF_CANCEL_ASKED()) {
      return false;   /* the object is gone (the read raises), or the runnable is asked to stop */
    }
  }
  return true;
#else
  (void)rc;
  return false;
#endif
}

/* a write through a &@T needs its lock (spec 12.7) */
#define DF_RC_WRITABLE(rc) ((rc) == NULL || (rc)->locked)

/* weak references (spec 12.7): they hold the counting block, not a usage; the object is gone when its user count is 0 */
static df_rc* df_rc_weak(df_rc* rc) {
  if (rc != NULL) {
    DF_ATOMIC_ADD(rc->weaks, 1);
  }
  return rc;
}

static void df_rc_unweak(df_rc* rc) {
  if (rc == NULL) {
    return;
  }
  DF_LOCK(df_rc_end_lock);
  bool unused = DF_ATOMIC_SUB(rc->weaks, 1) == 0 && DF_ATOMIC_LOAD(rc->users) == 0 && rc->obj == NULL;
  DF_UNLOCK(df_rc_end_lock);
  if (unused) {
    free(rc);
  }
}

#define DF_RC_ALIVE(rc) ((rc) != NULL && (rc)->users > 0)

/* a weak reference made strong (spec 12.7, Rust Weak::upgrade): one more user, only while the object is alive. The check and the count are
   one atomic step: a last user that lets go meanwhile either ends the object first (the upgrade fails, enforce skips its block) or sees
   this new user and keeps it alive */
static bool df_rc_upgrade(df_rc* rc) {
  if (rc == NULL) {
    return false;
  }
  df_uns users = DF_ATOMIC_LOAD(rc->users);
  while (users > 0) {
    if (DF_ATOMIC_CAS(rc->users, users, users + 1)) {
      return true;
    }
    users = DF_ATOMIC_LOAD(rc->users);
  }
  return false;
}

/* removeRefCounting() (spec 12.7, Rust Rc::try_unwrap): the last user takes the object out of the counting as a plain owned object and
   its variable becomes null; the weak references see the object as gone, and the block is freed when none of them needs it. With other
   users (or a null variable) it gives NULL and nothing changes */
static void* df_rc_take(df_rc** slot) {
  df_rc* rc = *slot;
  if (rc == NULL || !DF_ATOMIC_CAS(rc->users, (df_uns)1, (df_uns)0)) {
    return NULL;
  }
  DF_LOCK(df_rc_end_lock);
  void* obj = rc->obj;
  rc->obj = NULL;
  bool unused = DF_ATOMIC_LOAD(rc->weaks) == 0;
  DF_UNLOCK(df_rc_end_lock);
  *slot = NULL;
  if (unused) {
    free(rc);
  }
  return obj;
}

/* the adopted children of a parent object (spec 12.5): a child moved with -> is registered with its parent, which nulls the child's reference to it
   when it ends. Each entry holds the address of the parent reference of the child and of its slot (the position + 1, 0 = not registered); a child
   that ends first takes itself out (the last entry moves into its place) */
typedef struct df_kid { void** parentRef; df_uns* slotRef; } df_kid;
typedef struct df_kids { df_kid* items; df_uns len; df_uns cap; } df_kids;

static void df_kids_add(df_kids** owner, void** parentRef, df_uns* slotRef) {
  df_kids* kids = *owner;
  if (kids == NULL) {
    kids = (df_kids*)df_alloc(sizeof(df_kids));
    kids->items = NULL;
    kids->len = 0;
    kids->cap = 0;
    *owner = kids;
  }
  if (kids->len == kids->cap) {
    df_uns cap = kids->cap < 4 ? 4 : kids->cap * 2;
    df_kid* bigger = (df_kid*)df_alloc(cap * sizeof(df_kid));
    if (kids->len > 0) {
      memcpy(bigger, kids->items, kids->len * sizeof(df_kid));
    }
    free(kids->items);
    kids->items = bigger;
    kids->cap = cap;
  }
  kids->items[kids->len].parentRef = parentRef;
  kids->items[kids->len].slotRef = slotRef;
  kids->len++;
  *slotRef = kids->len;
}

static void df_kids_remove(df_kids* kids, df_uns slot) {
  if (kids == NULL || slot == 0 || slot > kids->len) {
    return;
  }
  df_uns index = slot - 1;
  kids->len--;
  if (index != kids->len) {
    kids->items[index] = kids->items[kids->len];
    *kids->items[index].slotRef = index + 1;
  }
}

/* the parent ends: its adopted children lose their reference to it */
static void df_kids_release(df_kids** owner) {
  df_kids* kids = *owner;
  if (kids == NULL) {
    return;
  }
  for (df_uns i = 0; i < kids->len; i++) {
    *kids->items[i].parentRef = NULL;
  }
  free(kids->items);
  free(kids);
  *owner = NULL;
}

/* the owner of an exception record is done with it (a catch ended, a silent exception was ignored): its buffers and the record are freed */
static void df_exc_release(df_exception* exception) {
  if (exception == NULL) {
    return;
  }
  if (exception->cls != NULL) {
    df_end_obj(exception);   /* an exception object of the program: its destructor runs (the record is freed below) */
  }
  free(exception->message);
  free(exception->function);
  free(exception->trace);
  free(exception);
  DF_ATOMIC_SUB(df_exc_live, 1);
}

/* a destructor (class atEnd, constructor fragment, trait atEnd) that lets an exception out: the cleanup goes on, releasing as much as possible,
   and the program panics with the first such exception when the scope that ended the objects is done (spec 11.4) */
static DF_TLS df_exception* df_dtor_err = NULL;

static void df_dtor_fail(df_exception* error) {
  if (df_dtor_err == NULL) {
    df_dtor_err = error;
  } else {
    df_exc_release(error);
  }
}

static void df_dtor_check(void) {
  if (df_dtor_err != NULL) {
    df_exception* error = df_dtor_err;
    df_dtor_err = NULL;
    df_panic_unhandled(error);
  }
}

static df_string df_str_obj(const void* obj) {
  return obj ? ((const df_object*)obj)->cls->str(obj) : df_str_lit("null", 4);
}

/* ---- string1k (spec 4.5): 1024 bytes, the UTF-8 text ended by a 0, no stored length; at most 1023 bytes (a C char[1024]) ---- */

typedef struct { uint8_t b[1024]; } df_s1k;

#define DF_S1K_MAX 1023

static uint64_t df_s1k_bytes(const df_s1k* v) {
  uint64_t n = 0;
  while (n < DF_S1K_MAX && v->b[n] != 0) {
    n++;
  }
  return n;
}

/* the text after the bytes there: cut at the last whole character that fits, with the note of the silent StringTruncatedException */
static void df_s1k_put(df_s1k* v, uint64_t at, const char* text, uint64_t length) {
  uint64_t keep = length;
  if (at + keep > DF_S1K_MAX) {
    keep = DF_S1K_MAX - at;
    while (keep > 0 && ((unsigned char)text[keep] & 0xC0) == 0x80) {
      keep--;
    }
    df_silent_note(&df_desc_StringTruncatedException);
  }
  memcpy(v->b + at, text, keep);
  v->b[at + keep] = 0;
  v->b[DF_S1K_MAX] = 0;
}

static df_s1k df_s1k_from_str(df_string s) {
  df_s1k v;
  df_sv text = df_view(s);
  df_s1k_put(&v, 0, text.p, text.len);
  return v;
}

static df_s1k df_s1k_from_cstr(const char* text) {
  df_s1k v;
  df_s1k_put(&v, 0, text, strlen(text));
  return v;
}

static df_string df_s1k_to_str(df_s1k v) {
  v.b[DF_S1K_MAX] = 0;
  return df_str_dup_cstr((const char*)v.b);
}

/* += in place */
static bool df_s1k_append(df_s1k* v, df_string s) {
  df_sv text = df_view(s);
  df_s1k_put(v, df_s1k_bytes(v), text.p, text.len);
  return true;
}

/* .len: the characters, as for string */
static uint64_t df_s1k_len(df_s1k v) {
  uint64_t bytes = df_s1k_bytes(&v), count = 0;
  for (uint64_t i = 0; i < bytes; i++) {
    if ((v.b[i] & 0xC0) != 0x80) {
      count++;
    }
  }
  return count;
}

static bool df_s1k_eq(df_s1k a, df_s1k b) {
  uint64_t bytes = df_s1k_bytes(&a);
  return bytes == df_s1k_bytes(&b) && memcmp(a.b, b.b, bytes) == 0;
}

/* ---- arrays (arr<T>): pointer and length; a null array has no pointer ---- */

typedef struct { df_string* p; df_uns len; } df_arr_string;
typedef struct { uint8_t* p; df_uns len; } df_arr_u8;

static void* df_calloc(df_uns count, df_uns size) {
  if (size != 0 && count > (df_uns)SIZE_MAX / size) {
    df_out_of_memory();   /* count * size does not fit: reported as a failed allocation (spec 15.3) */
  }
  void* p = calloc(count ? count : 1, size ? size : 1);
  if (!p) {
    df_out_of_memory();
  }
  return p;
}

/* true when the index is inside; otherwise raises IndexOutOfRangeException and the caller checks df_err */
static bool df_idx_ok(df_uns len, df_uns index, const char* function) {
  if (index < len) {
    return true;
  }
  df_raise(&df_desc_IndexOutOfRangeException, function);
  return false;
}

/* the address of item index of a pointer (spec 12.1): NULL after raising NullPointerException or IndexOutOfRangeException;
   count < 0 is an unbounded pointer */
static void* df_ptr_at(void* cur, void* base, int64_t count, int64_t index, size_t size, const char* function) {
  if (!cur) {
    df_raise(&df_desc_NullPointerException, function);
    return NULL;
  }
  int64_t at = ((char*)cur - (char*)base) + index * (int64_t)size;
  if (count >= 0 && (at < 0 || at + (int64_t)size > count * (int64_t)size)) {
    df_raise(&df_desc_IndexOutOfRangeException, function);
    return NULL;
  }
  return (char*)cur + index * (int64_t)size;
}

/* p.add(steps) (spec 12.1): the new cursor, or NULL after raising NullPointerException or IndexOutOfRangeException when it would leave the
   bounds (the item at the new cursor must be inside) */
static void* df_ptr_move(void* cur, void* base, int64_t count, int64_t delta, size_t size, const char* function) {
  if (!cur) {
    df_raise(&df_desc_NullPointerException, function);
    return NULL;
  }
  int64_t to = ((char*)cur - (char*)base) + delta;
  if (count >= 0 && (to < 0 || to + (int64_t)size > count * (int64_t)size)) {
    df_raise(&df_desc_IndexOutOfRangeException, function);
    return NULL;
  }
  return (char*)cur + delta;
}

/* *i32{count} p = q (spec 12.1): a negative bound raises IndexOutOfRangeException; in safe code the count items from the cursor must be
   inside the bounds of q (an unbounded q cannot be bounded there) */
static bool df_ptr_bound_ok(void* cur, void* base, int64_t count, int64_t bound, size_t size, bool safe, const char* function) {
  if (bound < 0) {
    df_raise(&df_desc_IndexOutOfRangeException, function);
    return false;
  }
  if (!cur || !safe) {
    return true;
  }
  int64_t at = (char*)cur - (char*)base;
  if (count < 0 || bound * (int64_t)size > count * (int64_t)size - at) {
    df_raise(&df_desc_IndexOutOfRangeException, function);
    return false;
  }
  return true;
}

/* p.inRange(steps): the cursor moved by the amount stays inside the bounds; false for the null pointer */
static bool df_ptr_in_range(void* cur, void* base, int64_t count, int64_t delta, size_t size) {
  if (!cur) {
    return false;
  }
  int64_t to = ((char*)cur - (char*)base) + delta;
  return count < 0 || (to >= 0 && to + (int64_t)size <= count * (int64_t)size);
}

/* p.isAligned(bytes): an alignment of 0 or 1 is always met */
static bool df_ptr_aligned(void* cur, uint64_t bytes) {
  return bytes <= 1 || (uint64_t)(uintptr_t)cur % bytes == 0;
}

/* the text of a pointer (spec 12.1): "*i32 null", "*i32 0x1a2b", "*i32 0x1a2b, 256", "*i32 0x1a2b, 37/256" */
static df_string df_ptr_str(const char* name, void* cur, void* base, int64_t count, size_t size) {
  char buf[600];
  if (!cur) {
    snprintf(buf, sizeof buf, "%s null", name);
  } else if (count <= 1) {
    snprintf(buf, sizeof buf, "%s 0x%llx", name, (unsigned long long)(uintptr_t)cur);
  } else {
    long long at = (long long)(((char*)cur - (char*)base) / (int64_t)size);
    if (at == 0) {
      snprintf(buf, sizeof buf, "%s 0x%llx, %lld", name, (unsigned long long)(uintptr_t)cur, (long long)count);
    } else {
      snprintf(buf, sizeof buf, "%s 0x%llx, %lld/%lld", name, (unsigned long long)(uintptr_t)cur, at, (long long)count);
    }
  }
  return df_str_from_buf(buf);
}

/* an index given as a signed number: a negative one (or one past the range of uns) becomes a value no array has */
static df_uns df_idx_arg(int64_t v) {
  return v < 0 || (uint64_t)v > DF_UNS_MAX ? DF_UNS_MAX : (df_uns)v;
}

/* an index given as an unsigned number wider than uns: one past the range becomes a value no array has */
static df_uns df_idx_wide(uint64_t v) {
  return v > DF_UNS_MAX ? DF_UNS_MAX : (df_uns)v;
}

static df_string df_str_from_i64(int64_t v) {
  char buf[32];
  snprintf(buf, sizeof buf, "%lld", (long long)v);
  return df_str_from_buf(buf);
}

static df_string df_str_from_u64(uint64_t v) {
  char buf[32];
  snprintf(buf, sizeof buf, "%llu", (unsigned long long)v);
  return df_str_from_buf(buf);
}

/* an addr prints as hex in groups of 4 digits separated by spaces (spec 2.3): 16 digits on 64 bits, 8 on 32 */
static df_string df_str_from_addr(void* v) {
  uint64_t a = (uint64_t)(uintptr_t)v;
  int digits = (int)sizeof(void*) * 2;
  char buf[48];
  int n = 0;
  for (int i = digits - 1; i >= 0; i--) {
    buf[n++] = "0123456789ABCDEF"[(a >> (i * 4)) & 0xF];
    if (i > 0 && i % 4 == 0) {
      buf[n++] = ' ';
    }
  }
  buf[n] = 0;
  return df_str_from_buf(buf);
}

/* a printed collection shows its first DF_PRINT_ITEMS items (spec 6.1): the end is "]", or ", ...] (37 items)" when there are more */
#define DF_PRINT_ITEMS 3

static df_string df_str_coll_end(df_string r, uint64_t total) {
  if (total <= DF_PRINT_ITEMS) {
    return df_str_catx(r, df_str_lit("]", 1));
  }
  char buf[48];
  snprintf(buf, sizeof buf, ", ...] (%llu items)", (unsigned long long)total);
  return df_str_catx(r, df_str_from_buf(buf));
}

static df_string df_str_from_bool(bool v) {
  return v ? df_str_lit("true", 4) : df_str_lit("false", 5);
}

static df_string df_str_from_char(uint32_t c) {
  char buf[4];
  uint64_t n;
  if (c > 0x10FFFF || (c >= 0xD800 && c <= 0xDFFF)) {
    c = 0;
  }
  if (c < 0x80) {
    buf[0] = (char)c;
    n = 1;
  } else if (c < 0x800) {
    buf[0] = (char)(0xC0 | (c >> 6));
    buf[1] = (char)(0x80 | (c & 0x3F));
    n = 2;
  } else if (c < 0x10000) {
    buf[0] = (char)(0xE0 | (c >> 12));
    buf[1] = (char)(0x80 | ((c >> 6) & 0x3F));
    buf[2] = (char)(0x80 | (c & 0x3F));
    n = 3;
  } else {
    buf[0] = (char)(0xF0 | (c >> 18));
    buf[1] = (char)(0x80 | ((c >> 12) & 0x3F));
    buf[2] = (char)(0x80 | ((c >> 6) & 0x3F));
    buf[3] = (char)(0x80 | (c & 0x3F));
    n = 4;
  }
  return df_str_make(buf, n);
}

/* shortest text that reads back as the same value (like C#) */
static df_string df_str_from_real(double v, int maxDigits, bool isFloat) {
  char buf[64];
  if (isnan(v)) {
    return df_str_lit("NaN", 3);
  }
  if (isinf(v)) {
    return v > 0 ? df_str_lit("\xE2\x88\x9E", 3) : df_str_lit("-\xE2\x88\x9E", 4);
  }
  if (v == 0) {
    return signbit(v) ? df_str_lit("-0", 2) : df_str_lit("0", 1);
  }
  int digits;
  for (digits = 1; digits <= maxDigits; digits++) {
    snprintf(buf, sizeof buf, "%.*e", digits - 1, v);
    double back = strtod(buf, NULL);
    if (isFloat ? (float)back == (float)v : back == v) {
      break;
    }
  }
  if (digits > maxDigits) {
    digits = maxDigits;
  }
  snprintf(buf, sizeof buf, "%.*e", digits - 1, v);
  int exponent = atoi(strchr(buf, 'e') + 1);
  if (exponent >= -5 && exponent < 15) {
    /* plain notation, as C# prints it */
    int decimals = digits - 1 - exponent;
    snprintf(buf, sizeof buf, "%.*f", decimals < 0 ? 0 : decimals, v);
  } else {
    for (char* c = buf; *c; c++) {
      if (*c == 'e') {
        *c = 'E';
      }
    }
  }
  return df_str_from_buf(buf);
}

static df_string df_str_from_r64(double v) {
  return df_str_from_real(v, 17, false);
}

static df_string df_str_from_r32(float v) {
  return df_str_from_real((double)v, 9, true);
}

/* ---- conversions to bool ---- */

static bool df_rbool(double v) {
  return v != 0 && !isnan(v);
}

/* ---- console ---- */

/* a block string is written block by block */
static void df_str_fwrite(df_string text, FILE* out) {
  const uint8_t* h = df_str_res(text);
  if (df_is_block(h)) {
    for (const df_sblock* b = ((const df_sroot*)h)->first; b; b = b->next) {
      fwrite(DF_BLOCK_TEXT(b), 1, b->used, out);
    }
    return;
  }
  df_sv s = df_view(text);
  fwrite(s.p, 1, (size_t)s.len, out);
}

/* the console is one for the whole program: with threads (DF_TASKS) one of them at a time writes, moves the cursor, changes the
   colors or the terminal mode, so lines and escape sequences do not mix (spec 20). The reads that wait for input take no lock */
#ifdef DF_TASKS
static df_mutex df_console_lock = DF_MUTEX_INIT;
#endif

static void df_console_log_unlocked(df_string text) {
  df_str_fwrite(text, stdout);
  fputc('\n', stdout);
}
static void df_console_log(df_string text) { DF_LOCK(df_console_lock); df_console_log_unlocked(text); DF_UNLOCK(df_console_lock); }

static void df_console_log_error_unlocked(df_string text) {
  fflush(stdout);
  df_str_fwrite(text, stderr);
  fputc('\n', stderr);
}
static void df_console_log_error(df_string text) { DF_LOCK(df_console_lock); df_console_log_error_unlocked(text); DF_UNLOCK(df_console_lock); }

/* no newline */
static void df_console_print_unlocked(df_string text) {
  df_str_fwrite(text, stdout);
}
static void df_console_print(df_string text) { DF_LOCK(df_console_lock); df_console_print_unlocked(text); DF_UNLOCK(df_console_lock); }

#ifdef _WIN32
#include <conio.h>
#include <io.h>
#else
#include <termios.h>
#include <unistd.h>
#include <signal.h>

/* Console.read puts the terminal in raw mode (no line buffer, no echo) and leaves it so between calls, so the keys pressed meanwhile
   are neither echoed nor held until Enter; readLine, the end of the program, a panic and the signals that stop it give it back */
static struct termios df_tty_saved;
static bool df_tty_raw = false;
static bool df_tty_hooked = false;

static void df_tty_restore(void) {
  if (df_tty_raw) {
    tcsetattr(STDIN_FILENO, TCSANOW, &df_tty_saved);
    df_tty_raw = false;
  }
}

static void df_tty_signal(int sig) {
  df_tty_restore();
  signal(sig, SIG_DFL);
  raise(sig);
}

static void df_tty_enter_raw_unlocked(void) {
  if (df_tty_raw || tcgetattr(STDIN_FILENO, &df_tty_saved) != 0) {
    return;
  }
  struct termios raw = df_tty_saved;
  raw.c_lflag &= (tcflag_t)~(ICANON | ECHO);
  raw.c_cc[VMIN] = 0;
  raw.c_cc[VTIME] = 0;
  if (tcsetattr(STDIN_FILENO, TCSANOW, &raw) != 0) {
    return;
  }
  df_tty_raw = true;
  if (!df_tty_hooked) {
    df_tty_hooked = true;
    atexit(df_tty_restore);
    df_panic_hook = df_tty_restore;
    signal(SIGINT, df_tty_signal);
    signal(SIGTERM, df_tty_signal);
    signal(SIGHUP, df_tty_signal);
    signal(SIGQUIT, df_tty_signal);
  }
}
static void df_tty_enter_raw(void) { DF_LOCK(df_console_lock); df_tty_enter_raw_unlocked(); DF_UNLOCK(df_console_lock); }
#endif

/* waits for Enter; the line keeps its newline when the input has one; "" at end of input */
static df_string df_console_get_input(void) {
  fflush(stdout);
#ifndef _WIN32
  df_tty_restore();
#endif
  uint64_t capacity = 128;
  uint64_t length = 0;
  char* buffer = (char*)df_alloc(capacity);
  int next;
  while ((next = getc(stdin)) != EOF) {
    if (length == capacity) {
      char* bigger = (char*)df_alloc(capacity * 2);
      memcpy(bigger, buffer, length);
      buffer = bigger;
      capacity *= 2;
    }
    buffer[length++] = (char)next;
    if (next == '\n') {
      break;
    }
  }
  return df_str_make(buffer, length);
}

/* one UTF-8 character from a byte reader; 0 at end of input */
static uint32_t df_decode_utf8(int first, int (*read_byte)(void)) {
  if (first < 0x80) {
    return (uint32_t)first;
  }
  int extra = (first & 0xE0) == 0xC0 ? 1 : (first & 0xF0) == 0xE0 ? 2 : (first & 0xF8) == 0xF0 ? 3 : 0;
  uint32_t code = (uint32_t)(first & (0x3F >> extra));
  for (int index = 0; index < extra; index++) {
    int next = read_byte();
    if (next == EOF) {
      return 0;
    }
    code = (code << 6) | (uint32_t)(next & 0x3F);
  }
  return code;
}

static int df_read_stdin_byte(void) {
  return getc(stdin);
}

/* Console.read (stdlib 2): the character of a key already pressed, without waiting, echo or Enter; -1 (null) when no key is
   waiting or the key has no character (arrows, function keys). Enter is '\n' on every OS. Not a terminal: the next character
   of the input, -1 at its end */
static int64_t df_console_read(void) {
  fflush(stdout);
#ifdef _WIN32
  if (_isatty(_fileno(stdin))) {
    if (!_kbhit()) {
      return -1;
    }
    wint_t key = _getwch();
    if (key == 0 || key == 0xE0) {
      _getwch();                /* arrows and function keys: two codes */
      return -1;
    }
    if (key >= 0xD800 && key <= 0xDBFF) {
      wint_t low = _getwch();
      return 0x10000 + (((int64_t)key - 0xD800) << 10) + ((int64_t)low - 0xDC00);
    }
    return key == '\r' ? '\n' : (int64_t)key;
  }
#else
  if (isatty(STDIN_FILENO)) {
    df_tty_enter_raw();
    unsigned char first;
    if (read(STDIN_FILENO, &first, 1) != 1) {
      return -1;
    }
    if (first == 0x1B) {
      /* an escape sequence (arrows, function keys) arrives in one piece: skip it; Esc alone is its character */
      unsigned char next;
      if (read(STDIN_FILENO, &next, 1) != 1) {
        return 0x1B;
      }
      if (next == '[' || next == 'O') {
        unsigned char part;
        while (read(STDIN_FILENO, &part, 1) == 1 && !(part >= 0x40 && part <= 0x7E)) {
        }
      }
      return -1;
    }
    if (first < 0x80) {
      return first;
    }
    int extra = (first & 0xE0) == 0xC0 ? 1 : (first & 0xF0) == 0xE0 ? 2 : (first & 0xF8) == 0xF0 ? 3 : 0;
    int64_t code = first & (0x3F >> extra);
    for (int index = 0; index < extra; index++) {
      unsigned char part;
      if (read(STDIN_FILENO, &part, 1) != 1) {
        return -1;
      }
      code = (code << 6) | (part & 0x3F);
    }
    return code;
  }
#endif
  int first = getc(stdin);
  if (first == EOF) {
    return -1;
  }
  return (int64_t)df_decode_utf8(first, df_read_stdin_byte);
}

/* Console.clear (stdlib 2): empties the console and puts the cursor at the top-left corner; nothing when the output is not a console */
#if defined(_WIN32) && !defined(ENABLE_VIRTUAL_TERMINAL_PROCESSING)
#define ENABLE_VIRTUAL_TERMINAL_PROCESSING 0x0004
#endif
static void df_console_clear_unlocked(void) {
  fflush(stdout);
#ifdef _WIN32
  HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
  DWORD mode;
  if (!GetConsoleMode(out, &mode)) {
    return;   // not a console (redirected output)
  }
  if ((mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) || SetConsoleMode(out, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING)) {
    // home, clear the visible screen and the scrollback: the next frame starts at the top of the window
    fputs("\x1b[H\x1b[2J\x1b[3J", stdout);
    fflush(stdout);
    return;
  }
  // an old console without escape sequences: clear the visible window and home the cursor to its top-left
  CONSOLE_SCREEN_BUFFER_INFO info;
  if (!GetConsoleScreenBufferInfo(out, &info)) {
    return;
  }
  SHORT width = (SHORT)(info.srWindow.Right - info.srWindow.Left + 1);
  DWORD written;
  for (SHORT row = info.srWindow.Top; row <= info.srWindow.Bottom; row++) {
    COORD start = { info.srWindow.Left, row };
    FillConsoleOutputCharacterW(out, L' ', (DWORD)width, start, &written);
    FillConsoleOutputAttribute(out, info.wAttributes, (DWORD)width, start, &written);
  }
  COORD home = { info.srWindow.Left, info.srWindow.Top };
  SetConsoleCursorPosition(out, home);
#else
  if (!isatty(STDOUT_FILENO)) {
    return;
  }
  fputs("\x1b[H\x1b[2J", stdout);
  fflush(stdout);
#endif
}
static void df_console_clear(void) { DF_LOCK(df_console_lock); df_console_clear_unlocked(); DF_UNLOCK(df_console_lock); }

/* Console.readKey (stdlib 2): as Console.read, and the keys without a character it can name: the arrows give the arrow characters
   (KEY_LEFT U+2190, KEY_UP U+2191, KEY_RIGHT U+2192, KEY_DOWN U+2193), Backspace '\b' (also the DEL that terminals send), Esc 0x1B,
   Tab '\t', Enter '\n'; function keys and the others -1 (null). Not a terminal: the next character of the input, as read */
static int64_t df_arrow_key(int code) {
  switch (code) {
    case 'A': return 0x2191;
    case 'B': return 0x2193;
    case 'C': return 0x2192;
    case 'D': return 0x2190;
    default: return -1;
  }
}

static int64_t df_console_read_key(void) {
  fflush(stdout);
#ifdef _WIN32
  if (_isatty(_fileno(stdin))) {
    if (!_kbhit()) {
      return -1;
    }
    wint_t key = _getwch();
    if (key == 0 || key == 0xE0) {
      switch (_getwch()) {     /* the second code of a key without a character */
        case 72: return 0x2191;
        case 80: return 0x2193;
        case 75: return 0x2190;
        case 77: return 0x2192;
        default: return -1;
      }
    }
    if (key >= 0xD800 && key <= 0xDBFF) {
      wint_t low = _getwch();
      return 0x10000 + (((int64_t)key - 0xD800) << 10) + ((int64_t)low - 0xDC00);
    }
    return key == '\r' ? '\n' : (int64_t)key;
  }
#else
  if (isatty(STDIN_FILENO)) {
    df_tty_enter_raw();
    unsigned char first;
    if (read(STDIN_FILENO, &first, 1) != 1) {
      return -1;
    }
    if (first == 0x1B) {
      /* an escape sequence arrives in one piece: ESC [ A ... or ESC O A ...; Esc alone is its character */
      unsigned char next;
      if (read(STDIN_FILENO, &next, 1) != 1) {
        return 0x1B;
      }
      if (next == '[' || next == 'O') {
        unsigned char part = 0;
        int count = 0;
        while (read(STDIN_FILENO, &part, 1) == 1) {
          count++;
          if (part >= 0x40 && part <= 0x7E) {
            break;
          }
        }
        return count == 1 ? df_arrow_key(part) : -1;   /* ESC [ 1 ; 5 A (with a modifier) and the others: null */
      }
      return -1;
    }
    if (first == 0x7F) {
      return '\b';   /* Backspace sends DEL on most terminals */
    }
    if (first == '\r') {
      return '\n';
    }
    if (first < 0x80) {
      return first;
    }
    int extra = (first & 0xE0) == 0xC0 ? 1 : (first & 0xF0) == 0xE0 ? 2 : (first & 0xF8) == 0xF0 ? 3 : 0;
    int64_t code = first & (0x3F >> extra);
    for (int index = 0; index < extra; index++) {
      unsigned char part;
      if (read(STDIN_FILENO, &part, 1) != 1) {
        return -1;
      }
      code = (code << 6) | (part & 0x3F);
    }
    return code;
  }
#endif
  int first = getc(stdin);
  if (first == EOF) {
    return -1;
  }
  return (int64_t)df_decode_utf8(first, df_read_stdin_byte);
}

/* Console.moveCursor (stdlib 2): x is the column, y the row, (0, 0) the top-left corner of the window (as after clear); negative
   values count as 0; nothing when the output is not a console */
static void df_console_move_cursor_unlocked(int32_t x, int32_t y) {
  fflush(stdout);
  if (x < 0) {
    x = 0;
  }
  if (y < 0) {
    y = 0;
  }
#ifdef _WIN32
  HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
  CONSOLE_SCREEN_BUFFER_INFO info;
  if (!GetConsoleScreenBufferInfo(out, &info)) {
    return;   // not a console (redirected output)
  }
  COORD at = { (SHORT)(info.srWindow.Left + (x > 32000 ? 32000 : x)), (SHORT)(info.srWindow.Top + (y > 32000 ? 32000 : y)) };
  SetConsoleCursorPosition(out, at);
#else
  if (!isatty(STDOUT_FILENO)) {
    return;
  }
  printf("\x1b[%d;%dH", (int)y + 1, (int)x + 1);
  fflush(stdout);
#endif
}
static void df_console_move_cursor(int32_t x, int32_t y) { DF_LOCK(df_console_lock); df_console_move_cursor_unlocked(x, y); DF_UNLOCK(df_console_lock); }

/* Console.setColors (stdlib 2): the colours of the text and of the background from now on; 0-15 are Console.Color (the 8 ANSI colours,
   then their bright versions), -1 the default colour of the terminal. Escape sequences (Windows: after switching the console to them, as
   clear; an old console: SetConsoleTextAttribute); nothing when the output is not a console. The default colours come back when the
   program ends */
static bool df_colors_changed = false;
#ifdef _WIN32
static WORD df_colors_original = 0;
static bool df_colors_legacy = false;
static WORD df_colors_legacy_now = 0;
#endif

static void df_console_reset_colors_unlocked(void) {
  fflush(stdout);
#ifdef _WIN32
  if (df_colors_legacy) {
    SetConsoleTextAttribute(GetStdHandle(STD_OUTPUT_HANDLE), df_colors_original);
    return;
  }
#endif
  fputs("\x1b[0m", stdout);
  fflush(stdout);
}
static void df_console_reset_colors(void) { DF_LOCK(df_console_lock); df_console_reset_colors_unlocked(); DF_UNLOCK(df_console_lock); }

static void df_console_set_colors_unlocked(int fg, int bg) {
  fflush(stdout);
#ifdef _WIN32
  HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
  DWORD mode;
  if (!GetConsoleMode(out, &mode)) {
    return;   // not a console (redirected output)
  }
  if (!df_colors_changed) {
    CONSOLE_SCREEN_BUFFER_INFO info;
    if (GetConsoleScreenBufferInfo(out, &info)) {
      df_colors_original = info.wAttributes;
      df_colors_legacy_now = info.wAttributes;
    }
    df_colors_legacy = !(mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) && !SetConsoleMode(out, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    df_colors_changed = true;
    atexit(df_console_reset_colors_unlocked);
  }
  if (df_colors_legacy) {
    /* the console attributes have blue in bit 0 and red in bit 2: the ANSI order has them the other way round */
    #define DF_WIN_COLOR(c) ((WORD)(((c) & 2) | (((c) & 1) << 2) | (((c) & 4) >> 2) | ((c) & 8)))
    WORD now = df_colors_legacy_now;
    WORD front = fg < 0 ? (WORD)(df_colors_original & 0x0F) : DF_WIN_COLOR(fg);
    WORD back = bg < 0 ? (WORD)(df_colors_original & 0xF0) : (WORD)(DF_WIN_COLOR(bg) << 4);
    now = (WORD)((now & ~0xFF) | front | back);
    df_colors_legacy_now = now;
    SetConsoleTextAttribute(out, now);
    return;
  }
#else
  if (!isatty(STDOUT_FILENO)) {
    return;
  }
  if (!df_colors_changed) {
    df_colors_changed = true;
    atexit(df_console_reset_colors_unlocked);
  }
#endif
  int front = fg < 0 ? 39 : fg < 8 ? 30 + fg : 90 + (fg - 8);
  int back = bg < 0 ? 49 : bg < 8 ? 40 + bg : 100 + (bg - 8);
  printf("\x1b[%d;%dm", front, back);
  fflush(stdout);
}
static void df_console_set_colors(int fg, int bg) { DF_LOCK(df_console_lock); df_console_set_colors_unlocked(fg, bg); DF_UNLOCK(df_console_lock); }

/* Root.exit (stdlib 1): ends the program at once; the output is flushed, atEnd blocks and destructors do not run */
static void df_exit(int64_t code) {
  fflush(stdout);
  fflush(stderr);
  exit((int)code);
}

static void df_init(void) {
#ifdef DF_PROGRAM_QUIET
  /* ProgramMode=Window or Service (spec 19.2): no console; the output and the panics print nothing, the input is at its end */
#ifdef _WIN32
  freopen("NUL", "r", stdin);
  freopen("NUL", "w", stdout);
  freopen("NUL", "w", stderr);
#else
  freopen("/dev/null", "r", stdin);
  freopen("/dev/null", "w", stdout);
  freopen("/dev/null", "w", stderr);
#endif
#elif defined(_WIN32)
  SetConsoleOutputCP(CP_UTF8);
  SetConsoleCP(CP_UTF8);
#endif
  atexit(df_exc_report);
}

/* ---- program arguments (spec 17.1): index 0 is the program name ---- */

#ifdef _WIN32
#include <shellapi.h>
#pragma comment(lib, "shell32.lib")
#endif

static df_arr_string df_args;

static void df_set_args(int argc, char** argv) {
#ifdef _WIN32
  /* the C arguments use the ANSI code page: read the wide command line and convert it to UTF-8 */
  int count = 0;
  wchar_t** wide = CommandLineToArgvW(GetCommandLineW(), &count);
  if (wide) {
    df_args.p = (df_string*)df_calloc((df_uns)count, sizeof(df_string));
    df_args.len = (df_uns)count;
    for (int index = 0; index < count; index++) {
      int bytes = WideCharToMultiByte(CP_UTF8, 0, wide[index], -1, NULL, 0, NULL, NULL);
      char* text = (char*)df_alloc((uint64_t)bytes);
      WideCharToMultiByte(CP_UTF8, 0, wide[index], -1, text, bytes, NULL, NULL);
      df_args.p[index] = df_str_make(text, (uint64_t)(bytes > 0 ? bytes - 1 : 0));
    }
    LocalFree(wide);
    return;
  }
#endif
  df_args.p = (df_string*)df_calloc((df_uns)argc, sizeof(df_string));
  df_args.len = (df_uns)argc;
  for (int index = 0; index < argc; index++) {
    df_args.p[index] = df_str_from_cstr(argv[index]);
  }
}

static df_arr_string df_get_args(void) {
  return df_args;
}

/* ---- checked integer division ---- */

/* on division by zero: raise DivisionByZeroException and return 0; the caller checks df_err */
#define DF_DIV_SIGNED(T, NAME, MIN) \
  static T df_div_##NAME(T a, T b, const char* function) { \
    if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; } \
    if (b == -1) return (T)(0 - (uint64_t)a); \
    return (T)(a / b); \
  } \
  static T df_mod_##NAME(T a, T b, const char* function) { \
    if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; } \
    if (b == -1) return 0; \
    return (T)(a % b); \
  }

#define DF_DIV_UNSIGNED(T, NAME) \
  static T df_div_##NAME(T a, T b, const char* function) { \
    if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; } \
    return (T)(a / b); \
  } \
  static T df_mod_##NAME(T a, T b, const char* function) { \
    if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; } \
    return (T)(a % b); \
  }

DF_DIV_SIGNED(int8_t, i8, INT8_MIN)
DF_DIV_SIGNED(int16_t, i16, INT16_MIN)
DF_DIV_SIGNED(int32_t, i32, INT32_MIN)
DF_DIV_SIGNED(int64_t, i64, INT64_MIN)
DF_DIV_UNSIGNED(uint8_t, u8)
DF_DIV_UNSIGNED(uint16_t, u16)
DF_DIV_UNSIGNED(uint32_t, u32)
DF_DIV_UNSIGNED(uint64_t, u64)

/* a calculation between i64 and u64 is done in 128 bits (spec 3.5.1) */
#ifdef __SIZEOF_INT128__
typedef __int128 df_i128;
typedef unsigned __int128 df_u128;
#else
typedef _BitInt(128) df_i128;
typedef unsigned _BitInt(128) df_u128;
#endif
/* 128-bit division written with shifts and subtractions: the C division of 128 bits calls a helper of the compiler (__divti3) that
   is not linked on every target. Two values that fit 64 bits use the 64-bit division */
static df_u128 df_udivmod128(df_u128 n, df_u128 d, df_u128* rem) {
  if ((n >> 64) == 0 && (d >> 64) == 0) {
    *rem = (df_u128)((uint64_t)n % (uint64_t)d);
    return (df_u128)((uint64_t)n / (uint64_t)d);
  }
  df_u128 q = 0, r = 0;
  for (int bit = 127; bit >= 0; bit--) {
    r = (r << 1) | ((n >> bit) & 1);
    if (r >= d) {
      r -= d;
      q |= (df_u128)1 << bit;
    }
  }
  *rem = r;
  return q;
}
static df_i128 df_div_i128(df_i128 a, df_i128 b, const char* function) {
  if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; }
  df_u128 rem;
  df_u128 q = df_udivmod128(a < 0 ? (df_u128)0 - (df_u128)a : (df_u128)a, b < 0 ? (df_u128)0 - (df_u128)b : (df_u128)b, &rem);
  return (a < 0) != (b < 0) ? (df_i128)((df_u128)0 - q) : (df_i128)q;   /* toward zero */
}
static df_i128 df_mod_i128(df_i128 a, df_i128 b, const char* function) {
  if (b == 0) { df_raise(&df_desc_DivisionByZeroException, function); return 0; }
  df_u128 rem;
  df_udivmod128(a < 0 ? (df_u128)0 - (df_u128)a : (df_u128)a, b < 0 ? (df_u128)0 - (df_u128)b : (df_u128)b, &rem);
  return a < 0 ? (df_i128)((df_u128)0 - rem) : (df_i128)rem;   /* the sign of the dividend */
}
/* an index given as a calculation between i64 and u64: a negative one, or one past the range of uns, becomes a value no array has */
static df_uns df_idx_i128(df_i128 v) {
  return v < 0 || v > (df_i128)DF_UNS_MAX ? DF_UNS_MAX : (df_uns)v;
}

/* ---- saturating casts ---- */

#define DF_SAT_INT(T, NAME, LO, HI) \
  static T df_sat_##NAME##_i(int64_t v) { \
    return v < (int64_t)(LO) ? (T)(LO) : (v > (int64_t)(HI) ? (T)(HI) : (T)v); \
  } \
  static T df_sat_##NAME##_u(uint64_t v) { \
    return v > (uint64_t)(HI) ? (T)(HI) : (T)v; \
  } \
  static T df_sat_##NAME##_r(double v) { \
    if (isnan(v)) return 0; \
    if (v <= (double)(LO)) return (T)(LO); \
    if (v >= (double)(HI)) return (T)(HI); \
    return (T)v; \
  }

DF_SAT_INT(int8_t, i8, INT8_MIN, INT8_MAX)
DF_SAT_INT(int16_t, i16, INT16_MIN, INT16_MAX)
DF_SAT_INT(int32_t, i32, INT32_MIN, INT32_MAX)
DF_SAT_INT(uint8_t, u8, 0, UINT8_MAX)
DF_SAT_INT(uint16_t, u16, 0, UINT16_MAX)
DF_SAT_INT(uint32_t, u32, 0, UINT32_MAX)

/* the same casts leaving a note of the silent OutOfRangeCastException when the value does not fit (used where a catch handles it) */
#define DF_SAT_CHK(T, NAME, LO, HI) \
  static T df_satc_##NAME##_i(int64_t v) { \
    T r = df_sat_##NAME##_i(v); \
    if ((int64_t)r != v) df_silent_note(&df_desc_OutOfRangeCastException); \
    return r; \
  } \
  static T df_satc_##NAME##_u(uint64_t v) { \
    T r = df_sat_##NAME##_u(v); \
    if ((uint64_t)r != v) df_silent_note(&df_desc_OutOfRangeCastException); \
    return r; \
  } \
  static T df_satc_##NAME##_r(double v) { \
    T r = df_sat_##NAME##_r(v); \
    if (isnan(v) || v <= (double)(LO) - 1.0 || v >= (double)(HI) + 1.0) df_silent_note(&df_desc_OutOfRangeCastException); \
    return r; \
  }

DF_SAT_CHK(int8_t, i8, INT8_MIN, INT8_MAX)
DF_SAT_CHK(int16_t, i16, INT16_MIN, INT16_MAX)
DF_SAT_CHK(int32_t, i32, INT32_MIN, INT32_MAX)
DF_SAT_CHK(uint8_t, u8, 0, UINT8_MAX)
DF_SAT_CHK(uint16_t, u16, 0, UINT16_MAX)
DF_SAT_CHK(uint32_t, u32, 0, UINT32_MAX)

static int64_t df_sat_i64_i(int64_t v) { return v; }
static int64_t df_sat_i64_u(uint64_t v) { return v > (uint64_t)INT64_MAX ? INT64_MAX : (int64_t)v; }
static int64_t df_sat_i64_r(double v) {
  if (isnan(v)) return 0;
  if (v <= -9223372036854775808.0) return INT64_MIN;
  if (v >= 9223372036854775807.0) return INT64_MAX;
  return (int64_t)v;
}
static uint64_t df_sat_u64_i(int64_t v) { return v < 0 ? 0 : (uint64_t)v; }
static uint64_t df_sat_u64_u(uint64_t v) { return v; }
static uint64_t df_sat_u64_r(double v) {
  if (isnan(v) || v <= 0) return 0;
  if (v >= 18446744073709551615.0) return UINT64_MAX;
  return (uint64_t)v;
}

/* the checked casts of the 64-bit types */
static int64_t df_satc_i64_i(int64_t v) { return v; }
static int64_t df_satc_i64_u(uint64_t v) { if (v > (uint64_t)INT64_MAX) df_silent_note(&df_desc_OutOfRangeCastException); return df_sat_i64_u(v); }
static int64_t df_satc_i64_r(double v) {
  if (isnan(v) || v <= -9223372036854775809.0 || v >= 9223372036854775808.0) df_silent_note(&df_desc_OutOfRangeCastException);
  return df_sat_i64_r(v);
}
static uint64_t df_satc_u64_i(int64_t v) { if (v < 0) df_silent_note(&df_desc_OutOfRangeCastException); return df_sat_u64_i(v); }
static uint64_t df_satc_u64_u(uint64_t v) { return v; }
static uint64_t df_satc_u64_r(double v) {
  if (isnan(v) || v <= -1.0 || v >= 18446744073709551616.0) df_silent_note(&df_desc_OutOfRangeCastException);
  return df_sat_u64_r(v);
}

/* the casts of a calculation between i64 and u64 (128 bits, spec 3.5.1): saturating, the checked ones leave the note */
#define DF_SAT_WIDE(T, NAME, LO, HI) \
  static T df_sat_##NAME##_w(df_i128 v) { \
    return v < (df_i128)(LO) ? (T)(LO) : (v > (df_i128)(HI) ? (T)(HI) : (T)v); \
  } \
  static T df_satc_##NAME##_w(df_i128 v) { \
    if (v < (df_i128)(LO) || v > (df_i128)(HI)) df_silent_note(&df_desc_OutOfRangeCastException); \
    return df_sat_##NAME##_w(v); \
  }

DF_SAT_WIDE(int8_t, i8, INT8_MIN, INT8_MAX)
DF_SAT_WIDE(int16_t, i16, INT16_MIN, INT16_MAX)
DF_SAT_WIDE(int32_t, i32, INT32_MIN, INT32_MAX)
DF_SAT_WIDE(int64_t, i64, INT64_MIN, INT64_MAX)
DF_SAT_WIDE(uint8_t, u8, 0, UINT8_MAX)
DF_SAT_WIDE(uint16_t, u16, 0, UINT16_MAX)
DF_SAT_WIDE(uint32_t, u32, 0, UINT32_MAX)
DF_SAT_WIDE(uint64_t, u64, 0, UINT64_MAX)

/* r64 to r32 (spec 3.5.1): beyond the range of r32 gives +-infinity; the checked one leaves the note of the silent
   OutOfRangeCastException (beyond the range) or PrecisionLostException (a value that changed) */
static float df_r32_of_r64(double v) {
  if (v > 3.4028234663852886e38) return INFINITY;
  if (v < -3.4028234663852886e38) return -INFINITY;
  return (float)v;
}
static float df_r32_of_r64c(double v) {
  float r = df_r32_of_r64(v);
  if (isfinite(v) && isinf(r)) df_silent_note(&df_desc_OutOfRangeCastException);
  else if (!isnan(v) && (double)r != v) df_silent_note(&df_desc_PrecisionLostException);
  return r;
}

/* ---- date, clock, lapse (spec 3.2, 3.3) ---- */

/* null date = minimum i64; null clock = 0; null lapse = 0 */
static int64_t df_time_now(void) {
#ifdef _WIN32
  FILETIME ft;
  GetSystemTimePreciseAsFileTime(&ft);
  uint64_t t = ((uint64_t)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
  return (int64_t)((t - 116444736000000000ULL) / 10000ULL);
#else
  struct timespec ts;
  clock_gettime(CLOCK_REALTIME, &ts);
  return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
#endif
}

/* monotonic counter in 0.1 ns units, never 0 */
static uint64_t df_time_clock(void) {
  uint64_t value;
#ifdef _WIN32
  static LARGE_INTEGER frequency;
  LARGE_INTEGER counter;
  if (frequency.QuadPart == 0) {
    QueryPerformanceFrequency(&frequency);
  }
  QueryPerformanceCounter(&counter);
  uint64_t f = (uint64_t)frequency.QuadPart;
  uint64_t n = (uint64_t)counter.QuadPart;
  value = (n / f) * 10000000000ULL + (n % f) * 10000000000ULL / f;
#else
  struct timespec ts;
  clock_gettime(CLOCK_MONOTONIC, &ts);
  value = (uint64_t)ts.tv_sec * 10000000000ULL + (uint64_t)ts.tv_nsec * 10ULL;
#endif
  return value ? value : 1;
}

/* ISO 8601, UTC: 2026-10-11T14:03:22.123Z */
static df_string df_str_from_date(int64_t ms) {
  if (ms == INT64_MIN) {
    return df_str_lit("null", 4);
  }
  int64_t days = ms / 86400000;
  int64_t rem = ms % 86400000;
  if (rem < 0) {
    rem += 86400000;
    days--;
  }
  int64_t z = days + 719468;
  int64_t era = (z >= 0 ? z : z - 146096) / 146097;
  int64_t doe = z - era * 146097;
  int64_t yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
  int64_t y = yoe + era * 400;
  int64_t doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
  int64_t mp = (5 * doy + 2) / 153;
  int64_t d = doy - (153 * mp + 2) / 5 + 1;
  int64_t m = mp < 10 ? mp + 3 : mp - 9;
  if (m <= 2) {
    y++;
  }
  char buf[64];
  snprintf(buf, sizeof buf, "%04lld-%02lld-%02lldT%02lld:%02lld:%02lld.%03lldZ",
    (long long)y, (long long)m, (long long)d, (long long)(rem / 3600000),
    (long long)(rem / 60000 % 60), (long long)(rem / 1000 % 60), (long long)(rem % 1000));
  return df_str_from_buf(buf);
}

static df_string df_str_from_clock(uint64_t c) {
  return c == 0 ? df_str_lit("null", 4) : df_str_from_u64(c);
}

/* lapse = value * 8 + code: 2 date lapse (ms), 3 clock lapse (0.1 ns), 4 year lapse, 7 clock overflow */
static int64_t df_date_diff(int64_t a, int64_t b) {
  if (a == INT64_MIN || b == INT64_MIN) {
    return 0;
  }
  const int64_t limit = (int64_t)1 << 60;
  int64_t d;
  if (!__builtin_sub_overflow(a, b, &d)) {
    if (d > -limit && d < limit) {
      return d * 8 + 2;
    }
    return (d / 31556952000LL) * 8 + 4;
  }
  return ((a / 31556952000LL) - (b / 31556952000LL)) * 8 + 4;   /* years, beyond +-36 million */
}

static int64_t df_clock_diff(uint64_t a, uint64_t b) {
  if (a == 0 || b == 0) {
    return 0;
  }
  bool negative = a < b;
  uint64_t d = negative ? b - a : a - b;
  if (d >= ((uint64_t)1 << 60)) {
    return 7;
  }
  int64_t v = negative ? -(int64_t)d : (int64_t)d;
  return v * 8 + 3;
}

/* a clock value (0.1 ns) in ms, rounding away from zero (spec 3.4, mixed units) */
static int64_t df_clock_to_ms(int64_t v) {
  return (v + (v > 0 ? 9999999 : v < 0 ? -9999999 : 0)) / 10000000;
}

/* lapse + lapse and lapse - lapse (spec 3.4): null propagates, a clock overflow stays an overflow; the same unit adds as it is, a
   clock lapse with a date lapse gives a date lapse, a year lapse on either side gives a year lapse; past its range a date lapse
   becomes a year lapse and a clock lapse a date lapse */
static int64_t df_lapse_add(int64_t a, int64_t b, int sign) {
  if (a == 0 || b == 0) {
    return 0;
  }
  if (a == 7 || b == 7) {
    return 7;
  }
  const int64_t limit = (int64_t)1 << 60;
  int ca = (int)(a & 7), cb = (int)(b & 7);
  int64_t va = a >> 3, vb = sign < 0 ? -(b >> 3) : b >> 3;   /* both within +-2^60: the sums below do not overflow */
  if (ca == 4 || cb == 4) {
    int64_t ya = ca == 4 ? va : ca == 2 ? va / 31556952000LL : va / 315569520000000000LL;
    int64_t yb = cb == 4 ? vb : cb == 2 ? vb / 31556952000LL : vb / 315569520000000000LL;
    int64_t y = ya + yb;
    return (y >= limit ? limit - 1 : y <= -limit ? -(limit - 1) : y) * 8 + 4;
  }
  if (ca == 3 && cb == 3) {
    int64_t s = va + vb;
    if (s > -limit && s < limit) {
      return s * 8 + 3;
    }
    return df_clock_to_ms(s) * 8 + 2;
  }
  int64_t s = (ca == 3 ? df_clock_to_ms(va) : va) + (cb == 3 ? df_clock_to_ms(vb) : vb);
  if (s > -limit && s < limit) {
    return s * 8 + 2;
  }
  return (s / 31556952000LL) * 8 + 4;
}

/* lapses of any unit compared (spec 3.4): null sorts first, a clock overflow last; -1, 0 or 1 */
static int df_lapse_cmp(int64_t a, int64_t b) {
  if (a == b) {
    return 0;
  }
  if (a == 0 || b == 7) {
    return -1;
  }
  if (b == 0 || a == 7) {
    return 1;
  }
  df_i128 x = (df_i128)(a >> 3), y = (df_i128)(b >> 3);
  switch (a & 7) {
    case 2: x *= 10000000; break;
    case 4: x *= (df_i128)315569520000000000LL; break;
  }
  switch (b & 7) {
    case 2: y *= 10000000; break;
    case 4: y *= (df_i128)315569520000000000LL; break;
  }
  return x < y ? -1 : x > y ? 1 : 0;
}

static bool df_lapse_bool(int64_t l) {
  return (l >> 3) != 0 || l == 7;
}

/* lapse.totalMilliseconds (spec 3.4): a clock lapse truncates toward zero, a year lapse saturates, a clock overflow is the largest
   i64, null is 0 */
static int64_t df_lapse_total_ms(int64_t l) {
  int64_t value = l >> 3;
  int64_t ms;
  switch (l & 7) {
    case 2: return value;
    case 3: return value / 10000000;
    case 4: return __builtin_mul_overflow(value, 31556952000LL, &ms) ? (value < 0 ? INT64_MIN : INT64_MAX) : ms;
    case 7: return INT64_MAX;
    default: return 0;
  }
}

/* lapse.totalNanoseconds (spec 3.4): r64, keeps the 0.1 ns of a clock lapse; a clock overflow is +infinity, null is 0 */
static double df_lapse_total_ns(int64_t l) {
  double value = (double)(l >> 3);
  switch (l & 7) {
    case 2: return value * 1e6;
    case 3: return value / 10.0;
    case 4: return value * 31556952000.0 * 1e6;
    case 7: return INFINITY;
    default: return 0.0;
  }
}

static df_string df_str_from_lapse(int64_t l) {
  if (l == 0) {
    return df_str_lit("null", 4);
  }
  if (l == 7) {
    return df_str_lit("overflow", 8);
  }
  return df_str_from_i64(l >> 3);
}

/* a number as a lapse in milliseconds (spec 3.4): an integer is a date lapse (a year lapse beyond +-36 million years) */
static int64_t df_lapse_from_ms(int64_t ms) {
  const int64_t limit = (int64_t)1 << 60;
  if (ms > -limit && ms < limit) {
    return ms * 8 + 2;
  }
  return (ms / 31556952000LL) * 8 + 4;
}

/* a real is a clock lapse (0.1 ns), a date lapse beyond the clock range (rounding away from zero); NaN is null */
static int64_t df_lapse_from_ms_real(double ms) {
  if (isnan(ms)) {
    return 0;
  }
  const double limit = 1152921504606846976.0;   /* 2^60 */
  double units = ms * 1e7;
  if (units > -limit && units < limit) {
    return (int64_t)llround(units) * 8 + 3;
  }
  double whole = ms > 0 ? ceil(ms) : floor(ms);
  if (whole > -limit && whole < limit) {
    return (int64_t)whole * 8 + 2;
  }
  double years = trunc(ms / 31556952000.0);
  return years >= limit ? (int64_t)(limit - 1) * 8 + 4 : years <= -limit ? -(int64_t)(limit - 1) * 8 + 4 : (int64_t)years * 8 + 4;
}

/* Time.sleep (stdlib 3): at least the lapse; zero, negative and null return at once */
static void df_time_sleep(int64_t l) {
  int64_t value = l >> 3;
  int code = (int)(l & 7);
  if (l == 0 || (code != 7 && value <= 0)) {
    return;
  }
  const uint64_t most = (uint64_t)1 << 62;      /* about 146 years */
  uint64_t ns;
  if (code == 2) {
    ns = (uint64_t)value >= most / 1000000 ? most : (uint64_t)value * 1000000;
  } else if (code == 3) {
    ns = ((uint64_t)value + 9) / 10;
  } else {
    ns = most;                                    /* years and the clock overflow */
  }
  fflush(stdout);
#ifdef _WIN32
  /* a high resolution timer when the OS has one (Windows 10 1803), else Sleep, rounded up to the millisecond */
#ifndef CREATE_WAITABLE_TIMER_HIGH_RESOLUTION
#define CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 0x00000002
#endif
  HANDLE timer = CreateWaitableTimerExW(NULL, NULL, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
  while (ns > 0) {
    uint64_t part = ns > 3600000000000ULL ? 3600000000000ULL : ns;   /* at most one hour per wait */
    bool waited = false;
    if (timer) {
      LARGE_INTEGER due;
      due.QuadPart = -(LONGLONG)((part + 99) / 100);                   /* relative, in 100 ns units */
      waited = SetWaitableTimer(timer, &due, 0, NULL, NULL, FALSE) && WaitForSingleObject(timer, INFINITE) == WAIT_OBJECT_0;
    }
    if (!waited) {
      Sleep((DWORD)((part + 999999) / 1000000));
    }
    ns -= part;
  }
  if (timer) {
    CloseHandle(timer);
  }
#else
  struct timespec wait = { (time_t)(ns / 1000000000ULL), (long)(ns % 1000000000ULL) };
  struct timespec left;
  while (nanosleep(&wait, &left) != 0 && errno == EINTR) {
    wait = left;
  }
#endif
}

/* ---- random: xoshiro256**, seeded through splitmix64 ---- */

static uint64_t df_rng[4];
static bool df_rng_ready = false;
#ifdef DF_TASKS
static df_mutex df_rng_lock = DF_MUTEX_INIT;   /* one generator for the whole program: one thread at a time moves it */
#endif

static uint64_t df_splitmix(uint64_t* state) {
  uint64_t z = (*state += 0x9E3779B97F4A7C15ULL);
  z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ULL;
  z = (z ^ (z >> 27)) * 0x94D049BB133111EBULL;
  return z ^ (z >> 31);
}

/* the generator lock is held by the caller */
static void df_rand_seed_held(uint64_t seed) {
  for (int i = 0; i < 4; i++) {
    df_rng[i] = df_splitmix(&seed);
  }
  df_rng_ready = true;
}

/* Root.Random.seed */
static void df_rand_seed(uint64_t seed) {
  DF_LOCK(df_rng_lock);
  df_rand_seed_held(seed);
  DF_UNLOCK(df_rng_lock);
}

static uint64_t df_rotl(uint64_t x, int k) {
  return (x << k) | (x >> (64 - k));
}

static uint64_t df_rand_next(void) {
  DF_LOCK(df_rng_lock);
  if (!df_rng_ready) {
    df_rand_seed_held((uint64_t)df_time_now() ^ df_time_clock());
  }
  uint64_t result = df_rotl(df_rng[1] * 5, 7) * 9;
  uint64_t t = df_rng[1] << 17;
  df_rng[2] ^= df_rng[0];
  df_rng[3] ^= df_rng[1];
  df_rng[1] ^= df_rng[2];
  df_rng[0] ^= df_rng[3];
  df_rng[2] ^= t;
  df_rng[3] = df_rotl(df_rng[3], 45);
  DF_UNLOCK(df_rng_lock);
  return result;
}

/* both ends included; swapped when min > max; no modulo bias */
static int64_t df_rand_int(int64_t a, int64_t b) {
  if (a > b) {
    int64_t t = a;
    a = b;
    b = t;
  }
  uint64_t range = (uint64_t)b - (uint64_t)a + 1;
  if (range == 0) {
    return (int64_t)df_rand_next();
  }
  uint64_t threshold = (0 - range) % range;
  uint64_t r;
  do {
    r = df_rand_next();
  } while (r < threshold);
  return (int64_t)((uint64_t)a + r % range);
}

/* [0, 1], both included */
static double df_rand_real(void) {
  return (double)(df_rand_next() >> 11) / 9007199254740991.0;
}

/* [min, max) */
static double df_rand_real_range(double a, double b) {
  double u = (double)(df_rand_next() >> 11) * (1.0 / 9007199254740992.0);
  return a + (b - a) * u;
}

/* ---- math helpers: NaN propagates in Min, Max, Clamp ---- */

#define DF_MATH_REAL(T, N, LOG) \
  static T df_min_##N(T a, T b) { if (isnan(a) || isnan(b)) return (T)NAN; return a < b ? a : b; } \
  static T df_max_##N(T a, T b) { if (isnan(a) || isnan(b)) return (T)NAN; return a > b ? a : b; } \
  static T df_sign_##N(T v) { return v > 0 ? (T)1 : (v < 0 ? (T)-1 : (v != v ? v : (T)0)); } \
  static T df_clamp_##N(T v, T lo, T hi) { if (isnan(v)) return v; return v < lo ? lo : (v > hi ? hi : v); } \
  static T df_lerp_##N(T a, T b, T t) { return a + (b - a) * t; } \
  static T df_invlerp_##N(T a, T b, T v) { return (v - a) / (b - a); } \
  static T df_logbase_##N(T x, T b) { return LOG(x) / LOG(b); }

DF_MATH_REAL(double, r64, log)
DF_MATH_REAL(float, r32, logf)

#define DF_MATH_INT(T, N) \
  static T df_min_##N(T a, T b) { return a < b ? a : b; } \
  static T df_max_##N(T a, T b) { return a > b ? a : b; } \
  static T df_clamp_##N(T v, T lo, T hi) { return v < lo ? lo : (v > hi ? hi : v); }

#define DF_MATH_SIGNED(T, N) \
  static T df_abs_##N(T v) { return v < 0 ? (T)(0 - (uint64_t)v) : v; } \
  static T df_sign_##N(T v) { return v > 0 ? (T)1 : (v < 0 ? (T)-1 : (T)0); }

DF_MATH_INT(int8_t, i8)
DF_MATH_INT(int16_t, i16)
DF_MATH_INT(int32_t, i32)
DF_MATH_INT(int64_t, i64)
DF_MATH_INT(uint8_t, u8)
DF_MATH_INT(uint16_t, u16)
DF_MATH_INT(uint32_t, u32)
DF_MATH_INT(uint64_t, u64)
DF_MATH_SIGNED(int8_t, i8)
DF_MATH_SIGNED(int16_t, i16)
DF_MATH_SIGNED(int32_t, i32)
DF_MATH_SIGNED(int64_t, i64)

/* ---- end of runtime ---- */
""";
}

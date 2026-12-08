/* async operations of a C library (spec 22.9): each call starts a thread that waits a little, writes into the buffer it was given and
   ends the source it received: fires it with a count, with null, fails it, or drops it */
#include <stdint.h>
#include <stdlib.h>
#include "dflat.h"
#ifdef _WIN32
#include <windows.h>
#else
#include <pthread.h>
#include <time.h>
#endif

typedef struct {
  dflat_promisesource* source;
  uint8_t* buffer;
  uint32_t length;
  int32_t mode;
} dfa_job;

static void dfa_sleep(int ms) {
#ifdef _WIN32
  Sleep((DWORD)ms);
#else
  struct timespec t = { ms / 1000, (long)(ms % 1000) * 1000000L };
  nanosleep(&t, NULL);
#endif
}

static void dfa_work(dfa_job* job) {
  dfa_sleep(30);
  for (uint32_t i = 0; i < job->length; i++) {
    job->buffer[i] = (uint8_t)(i + 1);
  }
  if (job->mode == 0) {
    uint32_t count = job->length;
    dflat_promisefire(job->source, &count);
  } else if (job->mode == 1) {
    dflat_promisefire(job->source, NULL);   /* null: the end of the data */
  } else if (job->mode == 2) {
    dflat_promisefail(job->source, 7, "the peer went away");
  } else {
    dflat_promisedrop(job->source);
  }
  free(job);
}

#ifdef _WIN32
static DWORD WINAPI dfa_thread(LPVOID p) {
  dfa_work((dfa_job*)p);
  return 0;
}
#else
static void* dfa_thread(void* p) {
  dfa_work((dfa_job*)p);
  return NULL;
}
#endif

void dfa_read(uint8_t* buffer, uint32_t length, int32_t mode, dflat_promisesource* source) {
  dfa_job* job = (dfa_job*)malloc(sizeof(dfa_job));
  job->source = source;
  job->buffer = buffer;
  job->length = length;
  job->mode = mode;
#ifdef _WIN32
  HANDLE t = CreateThread(NULL, 0, dfa_thread, job, 0, NULL);
  CloseHandle(t);
#else
  pthread_t t;
  pthread_create(&t, NULL, dfa_thread, job);
  pthread_detach(t);
#endif
}

/* a plain value fired at once, on the thread of the caller */
void dfa_now(int64_t value, dflat_promisesource* source) {
  dflat_promisefire(source, &value);
}

/* a C library that ends a source twice: the second end is a fatal error (spec 22.9) */
void dfa_twice(int64_t value, dflat_promisesource* source) {
  dflat_promisefire(source, &value);
  dflat_promisefire(source, &value);
}

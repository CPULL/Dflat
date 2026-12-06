namespace dfcompiler;

// C runtime for the async reads of the streams (stdlib 6.8.5, spec 20.18): added after RuntimeIO, RuntimeTasks and RuntimeArrIter when a
// program calls readAsync. One I/O thread of the runtime (the "external library" of 20.18) serves the reads in the order they were given;
// each read fires its promise (a df_promise of RuntimeTasks) once. The buffer stays open in the side table of RuntimeArrIter while the
// read is pending, so an array that ends meanwhile keeps its block until the read is done; a sync operation or the close of the stream
// waits for the reads of that stream first (df_io_s).
public static class RuntimeIoAsync {
  public const string Source = """
/* ---- async reads of the streams (stdlib 6.8.5, spec 20.18) ---- */

typedef struct df_io_job {
  struct df_io_job* next;
  df_io_stream* s;
  uint8_t* p;          /* where the read starts in the buffer */
  const void* key;     /* the buffer in the side table of the arrays */
  uint64_t length;
  uint64_t atLeast;
  df_promise* promise;
} df_io_job;

#ifdef _WIN32
static df_mutex df_io_jobs_lock = SRWLOCK_INIT;
static df_cond df_io_jobs_cond = CONDITION_VARIABLE_INIT;
#else
static df_mutex df_io_jobs_lock = PTHREAD_MUTEX_INITIALIZER;
static df_cond df_io_jobs_cond = PTHREAD_COND_INITIALIZER;
#endif
static df_io_job* df_io_jobs_head = NULL;
static df_io_job* df_io_jobs_tail = NULL;
static bool df_io_worker_on = false;

/* the read of a job: the count, -1 at the end of the stream; *failed on an error of the OS (the promise fails, spec 20.18) */
static int64_t df_io_job_read(df_io_job* job, bool* failed) {
  df_io_stream* s = job->s;
  if (s->fd >= 0) {
    return df_io_console_read(s, job->p, job->length, job->atLeast, failed);   /* the console input (6.8.6) */
  }
  df_io_direction(s, 1);
  uint64_t total = 0;
  bool end = false;
  while (total < job->length) {
    size_t got = fread(job->p + total, 1, (size_t)(job->length - total), s->f);
    if (got == 0) {
      end = true;
      break;
    }
    total += got;
    if (total >= job->atLeast) {
      break;
    }
  }
  *failed = false;
  if (ferror(s->f)) {
    clearerr(s->f);
    *failed = true;
  }
  return total == 0 && end ? -1 : (int64_t)total;
}

static void df_io_worker(void* unused) {
  (void)unused;
  for (;;) {
    df_mutex_lock(&df_io_jobs_lock);
    while (df_io_jobs_head == NULL) {
      df_cond_wait_ms(&df_io_jobs_cond, &df_io_jobs_lock, -1);
    }
    df_io_job* job = df_io_jobs_head;
    df_io_jobs_head = job->next;
    if (df_io_jobs_head == NULL) {
      df_io_jobs_tail = NULL;
    }
    df_mutex_unlock(&df_io_jobs_lock);
    bool failed;
    int64_t value = df_io_job_read(job, &failed);
    df_ait_unhold(job->key);             /* the buffer can change again (and ends now when its array ended meanwhile) */
    DF_ATOMIC_SUB(job->s->pending, 1);   /* after its last use of the stream */
    if (failed) {
      const char* text = "The read of the stream failed";
      df_promise_fail(job->promise, df_new_exception(&df_desc_GenericIOErrorException, text, strlen(text), "readAsync"));
    } else {
      df_promise_fire(job->promise, value);
    }
    free(job);
  }
}

/* s.readAsync(&buffer, start, length, atLeast): the handle of the promise; the checks of the range are made by the Dflat side */
static uint64_t df_io_stream_read_async(uint64_t handle, df_arr_u8 buffer, uint64_t start, uint64_t length, uint64_t atLeast) {
  df_io_stream* s = (df_io_stream*)(uintptr_t)handle;
  df_promise* promise = df_promise_new();
  if (length == 0) {
    df_promise_fire(promise, 0);   /* nothing to read: it fires now */
    return (uint64_t)(uintptr_t)promise;
  }
  df_io_job* job = (df_io_job*)df_alloc(sizeof(df_io_job));
  job->next = NULL;
  job->s = s;
  job->p = buffer.p + start;
  job->key = buffer.p;
  job->length = length;
  job->atLeast = atLeast;
  job->promise = promise;
  df_ait_hold(buffer.p);
  DF_ATOMIC_ADD(s->pending, 1);
  df_mutex_lock(&df_io_jobs_lock);
  if (df_io_jobs_tail) {
    df_io_jobs_tail->next = job;
  } else {
    df_io_jobs_head = job;
  }
  df_io_jobs_tail = job;
  if (!df_io_worker_on) {
    df_thread worker;
    if (!df_thread_start(&worker, df_io_worker, NULL)) {
      df_mutex_unlock(&df_io_jobs_lock);
      df_out_of_memory();
    }
    df_io_worker_on = true;   /* it lives to the end of the process */
  }
  df_cond_broadcast(&df_io_jobs_cond);
  df_mutex_unlock(&df_io_jobs_lock);
  return (uint64_t)(uintptr_t)promise;
}
""";
}

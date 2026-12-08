namespace dfcompiler;

// C runtime for the async operations of a C library (spec 22.9): a native of a .dfbind that takes a PromiseSource<T> receives a
// dflat_promisesource, which holds the usage of the source the Dflat object gave away, the shape of T and the arrays of the call. The C
// library ends it once with dflat_promisefire / dflat_promisefail / dflat_promisedrop (include/dflat.h), from any thread: the arrays are
// unlocked, the promise fires or fails, the usage ends. No Dflat code runs there: the exception of a failure is made when a wait takes the
// promise (df_pfail of RuntimeTasks), by the Failure: function of the .dfbind. Added after the tasks and the arrays (RuntimeArrIter).
// Written static as the rest of the runtime: a program that links libraries exports it (RuntimeLinkage), so the C library finds the
// three functions when the program is linked.
public static class RuntimeCPromise {
  public const string Source = """
/* ---- async operations of a C library (spec 22.9) ---- */

typedef struct dflat_promisesource {
  uint64_t handle;          /* the df_psource: the usage the Dflat object gave to C */
  size_t size;              /* the C type of T in the promise (the struct of a T?) */
  size_t valueSize;         /* the value C gives: T without ? */
  size_t offset;            /* where it goes in the C type of T: 0, or the val of a T? */
  bool nullable;
  df_exception* (*maker)(int32_t code, df_string message);   /* the Failure: function of the .dfbind, or NULL */
  const void** held;        /* the arrays of the call, open and locked for writing */
  size_t heldCount;
} dflat_promisesource;

static void df_cps_fatal(const char* function, const char* what) {
  fflush(stdout);
  printf("Fatal error in a C library: %s %s\n", function, what);
  df_panic(DF_PANIC_UNHANDLED);
}

/* the sources C holds, by address: an end looks its source up here, so a second end (or a pointer that is not a source) is found
   without reading memory that was freed. Open addressing, a removed key leaves a tombstone */
#define DF_CPS_TOMB ((const void*)1)
static const void** df_cps_live = NULL;
static size_t df_cps_cap = 0;    /* a power of 2, or 0 */
static size_t df_cps_used = 0;   /* live keys and tombstones */
static df_mutex df_cps_lock = DF_MUTEX_INIT;

static size_t df_cps_slot(const void* key) {
  uint64_t x = (uint64_t)(uintptr_t)key;
  x ^= x >> 33; x *= 0xff51afd7ed558ccdULL; x ^= x >> 33;
  return (size_t)x & (df_cps_cap - 1);
}

static void df_cps_add(const void* key) {
  df_mutex_lock(&df_cps_lock);
  if ((df_cps_used + 1) * 2 > df_cps_cap) {
    size_t oldCap = df_cps_cap;
    const void** old = df_cps_live;
    df_cps_cap = oldCap == 0 ? 16 : oldCap * 2;
    df_cps_live = (const void**)calloc(df_cps_cap, sizeof(void*));
    if (!df_cps_live) {
      df_out_of_memory();
    }
    df_cps_used = 0;
    for (size_t i = 0; i < oldCap; i++) {
      if (old[i] != NULL && old[i] != DF_CPS_TOMB) {
        size_t at = df_cps_slot(old[i]);
        while (df_cps_live[at] != NULL) {
          at = (at + 1) & (df_cps_cap - 1);
        }
        df_cps_live[at] = old[i];
        df_cps_used++;
      }
    }
    free((void*)old);
  }
  size_t at = df_cps_slot(key);
  while (df_cps_live[at] != NULL && df_cps_live[at] != DF_CPS_TOMB) {
    at = (at + 1) & (df_cps_cap - 1);
  }
  if (df_cps_live[at] == NULL) {
    df_cps_used++;
  }
  df_cps_live[at] = key;
  df_mutex_unlock(&df_cps_lock);
}

/* true when the key was live: it is removed */
static bool df_cps_remove(const void* key) {
  bool found = false;
  df_mutex_lock(&df_cps_lock);
  if (df_cps_cap > 0 && key != NULL) {
    for (size_t at = df_cps_slot(key); df_cps_live[at] != NULL; at = (at + 1) & (df_cps_cap - 1)) {
      if (df_cps_live[at] == key) {
        df_cps_live[at] = DF_CPS_TOMB;
        found = true;
        break;
      }
    }
  }
  df_mutex_unlock(&df_cps_lock);
  return found;
}

/* the native call gives the source to C: the usage of the Dflat object, the shape of T */
static dflat_promisesource* df_cps_make(uint64_t handle, size_t size, size_t valueSize, size_t offset, bool nullable,
    df_exception* (*maker)(int32_t, df_string)) {
  dflat_promisesource* c = (dflat_promisesource*)calloc(1, sizeof(dflat_promisesource));
  if (!c) {
    df_out_of_memory();
  }
  df_cps_add(c);
  c->handle = handle;
  c->size = size;
  c->valueSize = valueSize;
  c->offset = offset;
  c->nullable = nullable;
  c->maker = maker;
  return c;
}

/* an array of the native call: alive and locked for writing until the source ends (an array that ends meanwhile keeps its block) */
static void df_cps_hold(dflat_promisesource* c, const void* p) {
  if (p == NULL) {
    return;
  }
  const void** grown = (const void**)realloc((void*)c->held, (c->heldCount + 1) * sizeof(void*));
  if (!grown) {
    df_out_of_memory();
  }
  c->held = grown;
  c->held[c->heldCount++] = p;
  df_ait_hold(p);
}

/* the first end of the source: its arrays are unlocked before the promise fires */
static void df_cps_end(dflat_promisesource* c, const char* function) {
  if (c == NULL) {
    df_cps_fatal(function, "was given a NULL source");
  }
  if (!df_cps_remove(c)) {
    df_cps_fatal(function, "was called on a source that already ended (each source ends once, spec 22.9)");
  }
  for (size_t i = 0; i < c->heldCount; i++) {
    df_ait_unhold(c->held[i]);
  }
}

/* ... then its usage ends (a promise that was not fired fails with YouDidNotKeepYourPromiseException) */
static void df_cps_finish(dflat_promisesource* c) {
  df_psource_release(c->handle);
  free((void*)c->held);
  free(c);
}

static void dflat_promisefire(dflat_promisesource* c, const void* value) {
  df_cps_end(c, "dflat_promisefire");
  if (value == NULL && !c->nullable) {
    df_cps_fatal("dflat_promisefire", "was given NULL for a promise that is not nullable");
  }
  void* data = calloc(1, c->size);
  if (!data) {
    df_out_of_memory();
  }
  if (value != NULL) {
    if (c->nullable) {
      *(bool*)data = true;   /* the has of the T? */
    }
    memcpy((char*)data + c->offset, value, c->valueSize);
  }
  df_psource_fire(c->handle, data, c->size, NULL);
  free(data);
  df_cps_finish(c);
}

/* the failure of a C library: its code and a copy of its message, until a wait takes the promise */
typedef struct df_cfail {
  df_pfail base;
  int32_t code;
  char* text;
  size_t len;
  df_exception* (*maker)(int32_t, df_string);
} df_cfail;

static void df_cfail_discard(df_pfail* base) {
  df_cfail* f = (df_cfail*)base;
  free(f->text);
  free(f);
}

/* on the thread of the waiter: the Failure: function of the .dfbind makes the exception; without one, a GenericIOErrorException */
static df_exception* df_cfail_make(df_pfail* base) {
  df_cfail* f = (df_cfail*)base;
  df_exception* made = NULL;
  if (f->maker) {
    df_string message = df_str_make(f->text, f->len);
    made = f->maker(f->code, message);
    df_str_free(message);
  }
  if (made == NULL) {
    made = df_new_exception(&df_desc_GenericIOErrorException, f->text, f->len, "C library");
  }
  df_cfail_discard(base);
  return made;
}

static void dflat_promisefail(dflat_promisesource* c, int32_t code, const char* message) {
  df_cps_end(c, "dflat_promisefail");
  df_cfail* f = (df_cfail*)calloc(1, sizeof(df_cfail));
  if (!f) {
    df_out_of_memory();
  }
  f->base.make = df_cfail_make;
  f->base.discard = df_cfail_discard;
  f->code = code;
  f->len = message ? strlen(message) : 0;
  f->text = (char*)malloc(f->len + 1);
  if (!f->text) {
    df_out_of_memory();
  }
  memcpy(f->text, message ? message : "", f->len + 1);
  f->maker = c->maker;
  df_psource* s = (df_psource*)(uintptr_t)c->handle;
  if (df_psource_claim(s)) {
    df_mutex_lock(&df_sig_lock);
    s->p->failLater = &f->base;
    df_mutex_unlock(&df_sig_lock);
    df_promise_fire(s->p, 0);
  } else {
    df_cfail_discard(&f->base);
  }
  df_cps_finish(c);
}

static void dflat_promisedrop(dflat_promisesource* c) {
  df_cps_end(c, "dflat_promisedrop");
  df_cps_finish(c);
}
""";
}

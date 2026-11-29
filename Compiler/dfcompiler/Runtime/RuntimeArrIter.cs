namespace dfcompiler;

// C runtime for the counter of open iterators and views of arr (spec 6.4): added to a program only when it uses one.
// An arr has no header ({p, len} only), so the counters live in a side table keyed by the address of the first item (p):
// a loop, a view or an iterator opens its array once (not once per item) and closes it when it ends; a changing operation asks
// whether its array is open. While nothing is open the table is empty and the question costs one comparison.
// Open addressing with linear probing; a removed key leaves a tombstone. One table for the program: with tasks (DF_TASKS) each call
// takes its lock.
public static class RuntimeArrIter {
  public const string Source = """
/* ---- open iterators and views of arr (spec 6.4) ---- */

/* dead: the array ended while it was still open (a view or an iterator outlived it): its items ended, its block waits for the last close,
   so the address is not reused while a view still holds it; the view raises UsageOfDestroyedObjectException (spec 12.5) */
/* locked: the async reads that write into it (RuntimeIoAsync): a write of an item raises WritingOnALockedBufferException (stdlib 6.8.5) */
typedef struct { const void* key; df_uns count; bool dead; df_uns locked; } df_ait_slot;

#define DF_AIT_TOMB ((const void*)1)

static df_ait_slot* df_ait_slots = NULL;
static df_uns df_ait_cap = 0;    /* a power of 2, or 0 */
static df_uns df_ait_live = 0;   /* keys with a count above 0 */
static df_uns df_ait_used = 0;   /* live keys and tombstones */
static df_uns df_ait_held = 0;   /* the locked keys: 0 lets a write of an item pass with one comparison */
#ifdef DF_TASKS
static df_mutex df_ait_lock = DF_MUTEX_INIT;
#endif

static df_uns df_ait_hash(const void* key) {
  uint64_t x = (uint64_t)(uintptr_t)key;
  x ^= x >> 33; x *= 0xff51afd7ed558ccdULL; x ^= x >> 33;
  return (df_uns)x;
}

/* the slot of the key, or NULL */
static df_ait_slot* df_ait_find(const void* key) {
  if (df_ait_live == 0 || key == NULL) {
    return NULL;
  }
  df_uns mask = df_ait_cap - 1;
  for (df_uns i = df_ait_hash(key) & mask;; i = (i + 1) & mask) {
    df_ait_slot* s = &df_ait_slots[i];
    if (s->key == key) {
      return s;
    }
    if (s->key == NULL) {
      return NULL;
    }
  }
}

static void df_ait_put(df_ait_slot* slots, df_uns cap, const void* key, df_uns count, bool dead, df_uns locked) {
  df_uns mask = cap - 1;
  df_uns i = df_ait_hash(key) & mask;
  while (slots[i].key != NULL) {
    i = (i + 1) & mask;
  }
  slots[i].key = key;
  slots[i].count = count;
  slots[i].dead = dead;
  slots[i].locked = locked;
}

/* the table holds at most half live keys and tombstones; it grows (or is rebuilt without tombstones) before that */
static void df_ait_room(void) {
  if ((df_ait_used + 1) * 2 <= df_ait_cap) {
    return;
  }
  df_uns cap = df_ait_cap == 0 ? 16 : ((df_ait_live + 1) * 4 > df_ait_cap ? df_ait_cap * 2 : df_ait_cap);
  df_ait_slot* slots = (df_ait_slot*)df_calloc(cap, sizeof(df_ait_slot));
  for (df_uns i = 0; i < df_ait_cap; i++) {
    if (df_ait_slots[i].key != NULL && df_ait_slots[i].key != DF_AIT_TOMB) {
      df_ait_put(slots, cap, df_ait_slots[i].key, df_ait_slots[i].count, df_ait_slots[i].dead, df_ait_slots[i].locked);
    }
  }
  free(df_ait_slots);
  df_ait_slots = slots;
  df_ait_cap = cap;
  df_ait_used = df_ait_live;
}

/* the arrays still open at exit: printed when the environment variable DF_AIT_COUNT is set (to look for an open without its close) */
static void df_ait_report(void) {
  if (getenv("DF_AIT_COUNT")) {
    printf("arrays open at exit: %llu\n", (unsigned long long)df_ait_live);
  }
}

/* a loop, a view or an iterator starts using the array whose first item is at p */
static void df_ait_open(const void* p) {
  if (p == NULL) {
    return;   /* an empty array has nothing to change */
  }
  DF_LOCK(df_ait_lock);
  static bool reported = false;
  if (!reported) {
    reported = true;
    atexit(df_ait_report);
  }
  df_ait_slot* s = df_ait_find(p);
  if (s != NULL) {
    s->count++;
  } else {
    df_ait_room();
    df_ait_put(df_ait_slots, df_ait_cap, p, 1, false, 0);
    df_ait_live++;
    df_ait_used++;
  }
  DF_UNLOCK(df_ait_lock);
}

/* ... and stops using it; the last close of a dead array frees its block */
static void df_ait_close(const void* p) {
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  if (s != NULL && --s->count == 0) {
    if (s->dead) {
      free((void*)s->key);
    }
    s->key = DF_AIT_TOMB;
    s->dead = false;
    df_ait_live--;
  }
  DF_UNLOCK(df_ait_lock);
}

/* an async read writes into the array (stdlib 6.8.5): open, and locked for the writes of the program */
static void df_ait_hold(const void* p) {
  if (p == NULL) {
    return;
  }
  df_ait_open(p);
  DF_LOCK(df_ait_lock);
  df_ait_find(p)->locked++;
  df_ait_held++;
  DF_UNLOCK(df_ait_lock);
}

/* ... and is done: unlocked and closed */
static void df_ait_unhold(const void* p) {
  if (p == NULL) {
    return;
  }
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  if (s != NULL && s->locked > 0) {
    s->locked--;
    df_ait_held--;
  }
  DF_UNLOCK(df_ait_lock);
  df_ait_close(p);
}

/* a write of an item of the array is refused: an async read writes into it */
static bool df_buf_locked(const void* p) {
  if (DF_ATOMIC_LOAD(df_ait_held) == 0) {
    return false;
  }
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  bool locked = s != NULL && s->locked > 0;
  DF_UNLOCK(df_ait_lock);
  return locked;
}

/* the open iterators and views of the array (0: it can change) */
static df_uns df_ait_count(const void* p) {
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  df_uns count = s == NULL ? 0 : s->count;
  DF_UNLOCK(df_ait_lock);
  return count;
}

/* the array ended while a view or an iterator still holds it */
static bool df_ait_dead(const void* p) {
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  bool dead = s != NULL && s->dead;
  DF_UNLOCK(df_ait_lock);
  return dead;
}

/* the block of an array that ends (its items already ended): freed now, or by the last close when it is still open */
static void df_ait_free(void* p) {
  DF_LOCK(df_ait_lock);
  df_ait_slot* s = df_ait_find(p);
  if (s != NULL) {
    s->dead = true;
  }
  DF_UNLOCK(df_ait_lock);
  if (s == NULL) {
    free(p);
  }
}
""";
}

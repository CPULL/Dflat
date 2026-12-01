namespace dfcompiler;

// C runtime for arrays of pointers and persistent arrays (spec 12.1), added only when a program uses them.
// Owned items: pointer.to(->a) gives the block of a to the item of an arr<*T>; the block is pending until the array adopts it (its
// literal, or the assignment of the item), then it belongs to the block of that array and ends with it, or when the item is replaced.
// Persistent arrays: arr<T> name as persistent id = value registers the block under the group id; the end of name does not free it;
// name is atEnd. frees that block, persistents.release(id) frees the whole group. With tasks (DF_TASKS) each call takes its lock.
public static class RuntimePtrArr {
  public const string Source = """
/* ---- owned items of arrays of pointers, persistent arrays (spec 12.1) ---- */
typedef struct { void* owner; void* block; } df_own_entry;
static df_own_entry* df_own_es = NULL;
static size_t df_own_n = 0;
static size_t df_own_cap = 0;
#define DF_OWN_PENDING 64
static void* df_own_pend_ring[DF_OWN_PENDING];
static size_t df_own_pend_next = 0;
typedef struct { int32_t group; void* p; df_uns len; void (*drop)(void*, df_uns); } df_persist_entry;
static df_persist_entry* df_persist_es = NULL;
static size_t df_persist_n = 0;
static size_t df_persist_cap = 0;
#ifdef DF_TASKS
static df_mutex df_own_lock = DF_MUTEX_INIT;
#define DF_OWN_LOCK() df_mutex_lock(&df_own_lock)
#define DF_OWN_UNLOCK() df_mutex_unlock(&df_own_lock)
#else
#define DF_OWN_LOCK() ((void)0)
#define DF_OWN_UNLOCK() ((void)0)
#endif

/* pointer.to(->a): the block waits for the array that takes it */
static void* df_own_pend(void* block) {
  if (block != NULL) {
    DF_OWN_LOCK();
    df_own_pend_ring[df_own_pend_next++ % DF_OWN_PENDING] = block;
    DF_OWN_UNLOCK();
  }
  return block;
}

/* the item of the array owner holds item: when item is a pending block, the array owns it */
static void df_own_adopt(void* owner, void* item) {
  if (owner == NULL || item == NULL) {
    return;
  }
  DF_OWN_LOCK();
  for (size_t k = 0; k < DF_OWN_PENDING; k++) {
    if (df_own_pend_ring[k] == item) {
      df_own_pend_ring[k] = NULL;
      if (df_own_n == df_own_cap) {
        df_own_cap = df_own_cap == 0 ? 16 : df_own_cap * 2;
        df_own_es = (df_own_entry*)realloc(df_own_es, df_own_cap * sizeof(df_own_entry));
        if (df_own_es == NULL) {
          df_panic(DF_PANIC_UNHANDLED);
        }
      }
      df_own_es[df_own_n].owner = owner;
      df_own_es[df_own_n].block = item;
      df_own_n++;
      break;
    }
  }
  DF_OWN_UNLOCK();
}

/* an item of owner is replaced: the block it owned ends */
static void df_own_free_item(void* owner, void* item) {
  if (df_own_n == 0 || item == NULL) {
    return;
  }
  void* gone = NULL;
  DF_OWN_LOCK();
  for (size_t i = 0; i < df_own_n; i++) {
    if (df_own_es[i].owner == owner && df_own_es[i].block == item) {
      gone = item;
      df_own_es[i] = df_own_es[--df_own_n];
      break;
    }
  }
  DF_OWN_UNLOCK();
  if (gone != NULL) {
    df_ait_free(gone);
  }
}

/* the array owner ends: the blocks its items own end with it */
static void df_own_end(void* owner) {
  if (df_own_n == 0 || owner == NULL) {
    return;
  }
  for (;;) {
    void* gone = NULL;
    DF_OWN_LOCK();
    for (size_t i = 0; i < df_own_n; i++) {
      if (df_own_es[i].owner == owner) {
        gone = df_own_es[i].block;
        df_own_es[i] = df_own_es[--df_own_n];
        break;
      }
    }
    DF_OWN_UNLOCK();
    if (gone == NULL) {
      return;
    }
    df_ait_free(gone);
  }
}

/* arr<T> name as persistent id = value: the block of name joins the group */
static void df_persist_add(int32_t group, void* p, df_uns len, void (*drop)(void*, df_uns)) {
  if (p == NULL) {
    return;
  }
  DF_OWN_LOCK();
  if (df_persist_n == df_persist_cap) {
    df_persist_cap = df_persist_cap == 0 ? 8 : df_persist_cap * 2;
    df_persist_es = (df_persist_entry*)realloc(df_persist_es, df_persist_cap * sizeof(df_persist_entry));
    if (df_persist_es == NULL) {
      df_panic(DF_PANIC_UNHANDLED);
    }
  }
  df_persist_es[df_persist_n].group = group;
  df_persist_es[df_persist_n].p = p;
  df_persist_es[df_persist_n].len = len;
  df_persist_es[df_persist_n].drop = drop;
  df_persist_n++;
  DF_OWN_UNLOCK();
}

/* name is atEnd.: its block leaves its group (the caller frees it) */
static void df_persist_forget(void* p) {
  DF_OWN_LOCK();
  for (size_t i = 0; i < df_persist_n; i++) {
    if (df_persist_es[i].p == p) {
      df_persist_es[i] = df_persist_es[--df_persist_n];
      break;
    }
  }
  DF_OWN_UNLOCK();
}

/* persistents.release(id): every block of the group ends, with the blocks its items own */
static void df_persist_release(int32_t group) {
  for (;;) {
    df_persist_entry e = { 0, NULL, 0, NULL };
    DF_OWN_LOCK();
    for (size_t i = 0; i < df_persist_n; i++) {
      if (df_persist_es[i].group == group) {
        e = df_persist_es[i];
        df_persist_es[i] = df_persist_es[--df_persist_n];
        break;
      }
    }
    DF_OWN_UNLOCK();
    if (e.p == NULL) {
      return;
    }
    e.drop(e.p, e.len);
  }
}

""";
}

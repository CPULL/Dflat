namespace dfcompiler;

// C runtime for the pointer fields of tracked structs (spec 12.1, 11.1.5.6): added to a program only when it declares a struct<..., tracked>.
// A field keeps only the C address; this side table links each tracked field (its slot) to the memory it points into (its target).
// When a target ends its fields become null; when it moves (a vec that grows) they get its new address, at the same offset. A tracked
// struct that ends nulls the fields that point into it and leaves the table. A pointer written into a field is first pending (the field
// is not known yet when the value is made, as in a construction); the field adopts it once the value is in place.
// While the table is empty every hook costs one comparison (df_pt_n). With tasks (DF_TASKS) each call takes its lock.
public static class RuntimePtrTrack {
  public const string Source = """
/* ---- tracked pointer fields (spec 12.1) ---- */
typedef struct { void** slot; char* base; size_t size; } df_pt_entry;
typedef struct { void* cur; char* base; size_t size; } df_pt_pending;

static df_pt_entry* df_pt_es = NULL;
static size_t df_pt_n = 0;
static size_t df_pt_cap = 0;
#define DF_PT_PENDING 64
static df_pt_pending df_pt_pend_ring[DF_PT_PENDING];
static size_t df_pt_pend_next = 0;
#ifdef DF_TASKS
static df_mutex df_pt_lock = DF_MUTEX_INIT;
#define DF_PT_LOCK() df_mutex_lock(&df_pt_lock)
#define DF_PT_UNLOCK() df_mutex_unlock(&df_pt_lock)
#else
#define DF_PT_LOCK() ((void)0)
#define DF_PT_UNLOCK() ((void)0)
#endif

static void df_pt_add(void** slot, char* base, size_t size) {
  if (df_pt_n == df_pt_cap) {
    df_pt_cap = df_pt_cap == 0 ? 16 : df_pt_cap * 2;
    df_pt_es = (df_pt_entry*)realloc(df_pt_es, df_pt_cap * sizeof(df_pt_entry));
    if (df_pt_es == NULL) {
      df_panic(DF_PANIC_UNHANDLED);
    }
  }
  df_pt_es[df_pt_n].slot = slot;
  df_pt_es[df_pt_n].base = base;
  df_pt_es[df_pt_n].size = size;
  df_pt_n++;
}

/* the value of a pointer written into a field: its target waits for the field to adopt it */
static void* df_pt_pend(void* cur, void* base, int64_t count, size_t elem) {
  if (cur != NULL && base != NULL && count > 0) {
    DF_PT_LOCK();
    df_pt_pending* p = &df_pt_pend_ring[df_pt_pend_next++ % DF_PT_PENDING];
    p->cur = cur;
    p->base = (char*)base;
    p->size = (size_t)count * elem;
    DF_PT_UNLOCK();
  }
  return cur;
}

/* the field at slot leaves the table (it is written again, or its struct is copied over) */
static void df_pt_unreg(void** slot) {
  if (df_pt_n == 0) {
    return;
  }
  DF_PT_LOCK();
  for (size_t i = 0; i < df_pt_n; i++) {
    if (df_pt_es[i].slot == slot) {
      df_pt_es[i] = df_pt_es[--df_pt_n];
      break;
    }
  }
  DF_PT_UNLOCK();
}

/* the fields inside [p, p + size) leave the table: a tracked struct copied over */
static void df_pt_unreg_range(void* p, size_t size) {
  if (df_pt_n == 0) {
    return;
  }
  DF_PT_LOCK();
  char* lo = (char*)p;
  char* hi = lo + size;
  for (size_t i = 0; i < df_pt_n;) {
    if ((char*)df_pt_es[i].slot >= lo && (char*)df_pt_es[i].slot < hi) {
      df_pt_es[i] = df_pt_es[--df_pt_n];
    } else {
      i++;
    }
  }
  DF_PT_UNLOCK();
}

/* the field at slot now holds its value: a pending target with that address is its target; without one, a value copied from a tracked
   field (a parameter, a field of a struct literal, an item put in a list) gets the target of the field it was copied from */
static void df_pt_adopt(void** slot) {
  void* cur = *slot;
  if (cur == NULL) {
    return;
  }
  DF_PT_LOCK();
  bool found = false;
  for (size_t k = 0; k < DF_PT_PENDING; k++) {
    df_pt_pending* p = &df_pt_pend_ring[(df_pt_pend_next + DF_PT_PENDING - 1 - k) % DF_PT_PENDING];
    if (p->cur == cur && p->base != NULL) {
      df_pt_add(slot, p->base, p->size);
      p->cur = NULL;
      p->base = NULL;
      found = true;
      break;
    }
  }
  for (size_t i = 0; !found && i < df_pt_n; i++) {
    if (df_pt_es[i].slot != slot && *df_pt_es[i].slot == cur) {
      df_pt_add(slot, df_pt_es[i].base, df_pt_es[i].size);
      found = true;
    }
  }
  DF_PT_UNLOCK();
}

/* a tracked struct copied from src to dst: the copy registers its own fields, to the same targets */
static void df_pt_copy(void* dst, const void* src, size_t size) {
  if (df_pt_n == 0 || dst == src) {
    return;
  }
  DF_PT_LOCK();
  const char* lo = (const char*)src;
  const char* hi = lo + size;
  size_t n = df_pt_n;
  for (size_t i = 0; i < n; i++) {
    if ((const char*)df_pt_es[i].slot >= lo && (const char*)df_pt_es[i].slot < hi) {
      void** slot = (void**)((char*)dst + ((const char*)df_pt_es[i].slot - lo));
      if (*slot == *df_pt_es[i].slot) {
        df_pt_add(slot, df_pt_es[i].base, df_pt_es[i].size);
      }
    }
  }
  DF_PT_UNLOCK();
}

/* the memory [p, p + size) ends: the fields that point into it become null, then the fields inside it leave the table */
static void df_pt_end(void* p, size_t size) {
  if (df_pt_n == 0 || p == NULL) {
    return;
  }
  DF_PT_LOCK();
  char* lo = (char*)p;
  char* hi = lo + size;
  for (size_t i = 0; i < df_pt_n;) {
    df_pt_entry* e = &df_pt_es[i];
    if (e->base < hi && e->base + e->size > lo) {
      *e->slot = NULL;
      *e = df_pt_es[--df_pt_n];
    } else {
      i++;
    }
  }
  for (size_t i = 0; i < df_pt_n;) {
    if ((char*)df_pt_es[i].slot >= lo && (char*)df_pt_es[i].slot < hi) {
      df_pt_es[i] = df_pt_es[--df_pt_n];
    } else {
      i++;
    }
  }
  DF_PT_UNLOCK();
}

/* the memory [from, from + size) moved to to (a vec that grows): its fields get the new address, at the same offset */
static void df_pt_move(void* from, size_t size, void* to) {
  if (df_pt_n == 0 || from == NULL || from == to) {
    return;
  }
  DF_PT_LOCK();
  char* lo = (char*)from;
  char* hi = lo + size;
  for (size_t i = 0; i < df_pt_n; i++) {
    df_pt_entry* e = &df_pt_es[i];
    if (e->base >= lo && e->base < hi) {
      *e->slot = (char*)to + ((char*)*e->slot - lo);
      e->base = (char*)to + (e->base - lo);
    }
  }
  DF_PT_UNLOCK();
}

""";
}

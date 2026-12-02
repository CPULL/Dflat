/* a tiny C library for the tests of handles (spec 22): it counts what is opened and freed; no #include, so it builds for every target.
   Build: csrc/build.ps1 (static libraries in libs/<target>/) */
#ifdef _WIN32
#define DFH_API __declspec(dllexport)
#else
#define DFH_API
#endif

static int closed = 0;
static int last = 0;
static int bufsFreed = 0;
static int filesClosed = 0;
static int slots[64];

DFH_API void* dfh_open(int id) {
  if (id <= 0 || id >= 64) {
    return 0;
  }
  slots[id] = id;
  return &slots[id];
}

DFH_API int dfh_id(void* r) { return r == 0 ? -1 : *(int*)r; }

DFH_API int dfh_close(void* r) {
  closed++;
  last = *(int*)r;
  return 100 + last;
}

DFH_API int dfh_closed(void) { return closed; }
DFH_API int dfh_last(void) { return last; }

DFH_API unsigned long long dfh_buf(unsigned long long n) { return n; }
DFH_API void dfh_buf_free(unsigned long long b) { bufsFreed++; last = (int)b; }
DFH_API int dfh_bufs_freed(void) { return bufsFreed; }

DFH_API int dfh_file(int ok) { return ok ? 3 : -1; }
DFH_API void dfh_file_close(int f) { filesClosed++; last = f; }
DFH_API int dfh_files_closed(void) { return filesClosed; }

/* handles without a destructor (spec 22): devices the library owns, ids filled by C into an array and freed as a group */
static int devs[3] = { 10, 20, 30 };
static int cmdsFreed = 0;

DFH_API int dfh_devices(int* count, void** out) {
  if (out == 0) {
    *count = 3;
    return 0;
  }
  for (int i = 0; i < *count && i < 3; i++) {
    out[i] = &devs[i];
  }
  return 0;
}

DFH_API int dfh_dev_id(void* d) { return *(int*)d; }

DFH_API void dfh_cmds(void* d, int n, unsigned long long* out) {
  for (int i = 0; i < n; i++) {
    out[i] = (unsigned long long)(*(int*)d * 100 + i);
  }
}

DFH_API int dfh_free_cmds(void* d, int n, const unsigned long long* cmds) {
  int sum = 0;
  for (int i = 0; i < n; i++) {
    sum += (int)cmds[i];
  }
  cmdsFreed += n;
  return sum;
}

DFH_API void dfh_destroy(void* d, unsigned long long c) { cmdsFreed++; last = (int)c; }
DFH_API int dfh_cmds_freed(void) { return cmdsFreed; }

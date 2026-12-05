/* the test library of dflibstructhandles (spec 22): Vulkan-style calls, handles inside structs, two-call arrays of structs */
#include <stdint.h>
#include <stddef.h>

typedef struct { int32_t sType; uint64_t surface; void* device; uint32_t count; } Info;
typedef struct { uint32_t id; float weight; } Item;

/* the handles held by a struct, read back by C */
uint64_t dfsh_info_surface(const Info* info) { return info->surface; }
int64_t dfsh_info_device(const Info* info) { return (int64_t)(intptr_t)info->device; }

/* a two-call enumeration of structs: the count first (items NULL), then the items */
int32_t dfsh_items(uint32_t* count, Item* items) {
  if (items == NULL) { *count = 3; return 0; }
  uint32_t n = *count < 3 ? *count : 3;
  for (uint32_t i = 0; i < n; i++) { items[i].id = 10 + i; items[i].weight = 0.5f * (float)(i + 1); }
  *count = n;
  return n < 3 ? 5 : 0;
}

/* a read-only array of addr handles (void* const*) */
int64_t dfsh_sum_devices(uint32_t count, void* const* devices) {
  int64_t sum = 0;
  for (uint32_t i = 0; i < count; i++) sum += (int64_t)(intptr_t)devices[i];
  return sum;
}

/* an addr handle made by C */
void* dfsh_device(int32_t n) { return (void*)(intptr_t)n; }

/* a char** that C keeps: the instance extensions of GLFW */
static const char* names[] = { "VK_KHR_surface", "VK_KHR_win32_surface" };
const char** dfsh_names(uint32_t* count) { *count = 2; return names; }

/* handles whose null is -1: a file descriptor (i32) and a u64 whose null is all ones */
typedef struct { int32_t fd; uint64_t big; uint32_t flags; } Files;
int32_t dfsh_files_fd(const Files* f) { return f->fd; }
int32_t dfsh_files_big_is_max(const Files* f) { return f->big == UINT64_MAX; }

/* a handle with a destructor */
static int32_t freed = 0;
void* dfsh_own(void) { return (void*)(intptr_t)99; }
void dfsh_free(void* p) { (void)p; freed++; }
int32_t dfsh_freed(void) { return freed; }

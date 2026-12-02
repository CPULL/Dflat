#include <stdint.h>
#include <string.h>

typedef struct { uint32_t count; const uint8_t* const* names; } InstanceInfo;

static const uint8_t* const* kept = NULL;
static int32_t keptCount = 0;

int32_t total_len(const uint8_t* const* names, int32_t n) {
  int32_t total = 0;
  for (int32_t i = 0; i < n; i++) {
    total += (int32_t)strlen((const char*)names[i]);
  }
  return total;
}

int32_t info_total(const InstanceInfo* info) {
  return total_len(info->names, (int32_t)info->count);
}

void keep_names(const uint8_t* const* names, int32_t n) {
  kept = names;
  keptCount = n;
}

int32_t kept_total(void) {
  return total_len(kept, keptCount);
}

/* a char** that C owns, returned to the program (spec 12.1) */
static const char* const builtins[] = { "alpha", "beta" };

const char* const* builtin_names(void) {
  return builtins;
}

/* a char*** given by the program: groups of names (spec 12.1) */
int32_t deep_len(const uint8_t* const* const* groups, int32_t group, int32_t item) {
  return (int32_t)strlen((const char*)groups[group][item]);
}

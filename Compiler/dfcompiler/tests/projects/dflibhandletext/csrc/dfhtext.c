/* C texts freed by a function of the library (spec 4.4.6, 22.5): the texts live in slots of this file, dht_free gives a slot back and
   counts it (a text freed with free() would crash); no #include, so it builds for every target. Build: csrc/build.ps1 */
static int freed = 0;
static char slots[16][64];
static int used[16];

static char* dht_slot(void) {
  for (int i = 0; i < 16; i++) {
    if (!used[i]) {
      used[i] = 1;
      return slots[i];
    }
  }
  return 0;
}

char* dht_text(int n) {
  char* p = dht_slot();
  for (int i = 0; i < n; i++) {
    p[i] = 'a';
  }
  p[n] = 0;
  return p;
}

unsigned short* dht_wide(int n) {
  unsigned short* p = (unsigned short*)(void*)dht_slot();
  for (int i = 0; i < n; i++) {
    p[i] = 0x00E9;
  }
  p[n] = 0;
  return p;
}

void dht_free(void* p) {
  for (int i = 0; i < 16; i++) {
    if (p == (void*)slots[i] && used[i]) {
      used[i] = 0;
      freed++;
    }
  }
}

int dht_freed(void) {
  return freed;
}

unsigned long long dht_number(void) {
  return 7;
}

void dht_number_free(unsigned long long n) {
  (void)n;
}

char* dht_plain(int n) {
  return dht_text(n);
}

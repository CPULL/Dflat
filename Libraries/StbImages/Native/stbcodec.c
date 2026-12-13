// stbcodec.c - the C side of the stbimages library (../spec-stbimages-lib.md): PNG and JPEG read and written in memory buffers.
//
// All the work is done by stb_image 2.34 and stb_image_write 1.19, by Sean Barrett and their contributors
// (https://github.com/nothings/stb), public domain or MIT, at your choice: both headers are kept here unchanged, with their license.
// This file only compiles them (PNG and JPEG only, no stdio) and adds the few calls the library makes through stbcodec.dfbind.
#define STB_IMAGE_IMPLEMENTATION
#define STBI_ONLY_PNG
#define STBI_ONLY_JPEG
#define STBI_NO_STDIO
#define STB_IMAGE_WRITE_IMPLEMENTATION
#define STBI_WRITE_NO_STDIO
#include "stb_image.h"
#include "stb_image_write.h"
#include <limits.h>
#include <stdlib.h>
#include <string.h>

// the reason of the last failure of this thread, and the file the last encode of this thread made (until sc_take copies it)
static _Thread_local const char* sc_failure = "";
typedef struct { unsigned char* p; size_t len; size_t cap; int failed; } sc_buffer;
static _Thread_local sc_buffer sc_held = { 0 };

// the size of the image in data (its header only); 1, or 0 with the reason kept
int sc_info(const unsigned char* data, long long len, int* w, int* h) {
  int comp = 0;
  *w = 0;
  *h = 0;
  if (len <= 0 || len > INT_MAX) {
    sc_failure = len <= 0 ? "no data" : "data too large";
    return 0;
  }
  if (!stbi_info_from_memory(data, (int)len, w, h, &comp)) {
    sc_failure = stbi_failure_reason();
    return 0;
  }
  return 1;
}

// the image in data as RGBA8 into out, which has room for exactly its pixels (outLen = w * h * 4 from sc_info); 1, or 0 with the reason kept
int sc_decode(const unsigned char* data, long long len, unsigned char* out, long long outLen) {
  int w = 0, h = 0, comp = 0;
  if (len <= 0 || len > INT_MAX) {
    sc_failure = len <= 0 ? "no data" : "data too large";
    return 0;
  }
  unsigned char* pixels = stbi_load_from_memory(data, (int)len, &w, &h, &comp, 4);
  if (pixels == NULL) {
    sc_failure = stbi_failure_reason();
    return 0;
  }
  if ((long long)w * h * 4 != outLen) {
    stbi_image_free(pixels);
    sc_failure = "the size of the image changed between its header and its pixels";
    return 0;
  }
  memcpy(out, pixels, (size_t)outLen);
  stbi_image_free(pixels);
  return 1;
}

// the reason of the last failure of this thread (a text kept by stb or by this file: never freed)
const char* sc_reason(void) {
  return sc_failure != NULL ? sc_failure : "";
}

static void sc_write(void* context, void* data, int size) {
  sc_buffer* b = (sc_buffer*)context;
  if (b->failed || size <= 0) {
    return;
  }
  if (b->len + (size_t)size > b->cap) {
    size_t cap = b->cap ? b->cap * 2 : 65536;
    while (cap < b->len + (size_t)size) {
      cap *= 2;
    }
    unsigned char* bigger = (unsigned char*)realloc(b->p, cap);
    if (bigger == NULL) {
      b->failed = 1;
      return;
    }
    b->p = bigger;
    b->cap = cap;
  }
  memcpy(b->p + b->len, data, (size_t)size);
  b->len += (size_t)size;
}

// encodes w x h RGBA8 pixels as a PNG (kind 0) or a JPEG (kind 1, quality 1..100, alpha dropped) and keeps the file for sc_take;
// its length, or -1 with the reason kept
long long sc_encode(const unsigned char* pixels, int w, int h, int kind, int quality) {
  free(sc_held.p);
  memset(&sc_held, 0, sizeof sc_held);
  if (w <= 0 || h <= 0) {
    sc_failure = "the image has no pixels";
    return -1;
  }
  int ok = kind == 0 ? stbi_write_png_to_func(sc_write, &sc_held, w, h, 4, pixels, w * 4)
                     : stbi_write_jpg_to_func(sc_write, &sc_held, w, h, 4, pixels, quality);
  if (!ok || sc_held.failed) {
    free(sc_held.p);
    memset(&sc_held, 0, sizeof sc_held);
    sc_failure = ok ? "out of memory" : "the encoder failed";
    return -1;
  }
  return (long long)sc_held.len;
}

// copies the file of the last sc_encode of this thread into out (sc_encode gave its length) and lets it go
void sc_take(unsigned char* out) {
  if (sc_held.p != NULL) {
    memcpy(out, sc_held.p, sc_held.len);
  }
  free(sc_held.p);
  memset(&sc_held, 0, sizeof sc_held);
}

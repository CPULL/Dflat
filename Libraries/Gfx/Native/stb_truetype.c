/* stb_truetype 1.28 (stb_truetype.h, by Sean Barrett, public domain or MIT, https://github.com/nothings/stb) compiled as it is into the
   static library bound by Libs/stbtruetype.dfbind. Nothing of gfx is here: the font atlas of gfx.core is made in Dflat. */

#ifdef STBTT_NO_LIBC_HEADERS
/* For a cross build with no C library headers of the target (build.ps1, linux-x64 from Windows): stb_truetype reaches the C library
   only through these macros, so with all of them set it includes no header of the C library. The math is clang builtins (calls to libm, or inline),
   malloc and free are the ones of the target, linked with the program. */
#include <stddef.h>   /* size_t and NULL: a header of clang itself, not of the target */
void* malloc(size_t size);
void free(void* p);
void* memcpy(void* to, const void* from, size_t size);   /* stbtt_GetFontNameDefault calls it without the macro */
#define STBTT_ifloor(x)    ((int)__builtin_floor(x))
#define STBTT_iceil(x)     ((int)__builtin_ceil(x))
#define STBTT_sqrt(x)      __builtin_sqrt(x)
#define STBTT_pow(x, y)    __builtin_pow(x, y)
#define STBTT_fmod(x, y)   __builtin_fmod(x, y)
#define STBTT_cos(x)       __builtin_cos(x)
#define STBTT_acos(x)      __builtin_acos(x)
#define STBTT_fabs(x)      __builtin_fabs(x)
#define STBTT_malloc(x, u) ((void)(u), malloc(x))
#define STBTT_free(x, u)   ((void)(u), free(x))
#define STBTT_assert(x)    ((void)0)
#define STBTT_strlen(x)    __builtin_strlen(x)
#define STBTT_memcpy       __builtin_memcpy
#define STBTT_memset       __builtin_memset
#endif

#define STB_TRUETYPE_IMPLEMENTATION
#include "stb_truetype.h"

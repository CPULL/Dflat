/* gfxcore - TEMPORARY C core of gfx (2026-11-29): it only draws. It will be replaced by gfx written in Dflat over vulkan.dflib.
   The window and the input are made on the Dflat side through glfw.dflib; Dflat computes every transform (the nodes, the camera, the
   resize modes) and gives the C core the final position of each quad in Vulkan clip space (x and y from -1 to 1, y down).

   Colors: the textures hold premultiplied pixels in sRGB (8 bits per channel) and the framebuffer is UNORM: the blending happens in
   sRGB space, the default of a 2D viewport (specs-gfx-core.md 2.5). A tint is given straight (not premultiplied).
   Every function returns 0 on success (or a valid id) and a negative value on failure; gfxc_last_error() tells why. */
#ifndef GFXCORE_H
#define GFXCORE_H
#include <stdint.h>

#if defined(_WIN32)
#define GFXC_API __declspec(dllexport)
#else
#define GFXC_API __attribute__((visibility("default")))
#endif

/* the library: glfwInit() must have been called first (the Vulkan instance needs the extensions GLFW asks for) */
GFXC_API int32_t gfxc_init(void);
GFXC_API void gfxc_shutdown(void);
GFXC_API const char* gfxc_last_error(void);

/* a window made by glfw.dflib (with GLFW_CLIENT_API = GLFW_NO_API): its surface and swapchain. Gives a window id (>= 0) */
GFXC_API int32_t gfxc_window_attach(void* glfw_window);
GFXC_API void gfxc_window_detach(int32_t window);

/* a texture from premultiplied RGBA pixels, 8 bits per channel, rows tightly packed, top row first. Gives a texture id (>= 0) */
GFXC_API int32_t gfxc_texture_create(const uint8_t* pixels, uint32_t width, uint32_t height, int32_t nearest);
GFXC_API void gfxc_texture_destroy(int32_t texture);

/* a font (specs-gfx-core.md 2.7): the characters of a TTF held in memory, rendered at pixelHeight (ascent + descent) into one atlas
   texture of white premultiplied pixels. Gives the texture id, freed with gfxc_texture_destroy; the atlas size in width, height.
   metrics: 7 floats per code point (the caller gives count * 7): the box in the atlas (x, y, width, height, in pixels), its top-left
   from the pen on the baseline (xoff, yoff, y down), the advance; -1 as the advance when the font has no such character.
   line: 3 floats, the ascent, the descent (below the baseline, positive) and the line gap, in pixels */
GFXC_API int32_t gfxc_font_create(const uint8_t* ttf, uint32_t ttfSize, float pixelHeight, const uint32_t* codepoints, uint32_t count,
                                  int32_t nearest, float* metrics, float* line, uint32_t* width, uint32_t* height);
/* the family name of a TTF, UTF-8 ("" when it has none); valid until the next call */
GFXC_API const char* gfxc_font_name(const uint8_t* ttf, uint32_t ttfSize);

/* a frame of a window: begin (cleared with a straight color), any number of viewports and quads, end (submit and present).
   gfxc_frame_begin gives 1 when the frame is drawn, 0 when it is skipped (the window is minimized, its swapchain was rebuilt) */
GFXC_API int32_t gfxc_frame_begin(int32_t window, float r, float g, float b, float a);
GFXC_API int32_t gfxc_frame_size(int32_t window, uint32_t* width, uint32_t* height);   /* the framebuffer of the frame, in pixels */
GFXC_API void gfxc_set_viewport(int32_t window, float x, float y, float width, float height);   /* in framebuffer pixels */
/* a quad: the unit square (0,0)-(1,1) mapped by x' = a*x + c*y + tx, y' = b*x + d*y + ty into clip space; uv0-uv1 the part of the
   texture; the tint is straight and multiplies the texture */
GFXC_API int32_t gfxc_draw_quad(int32_t window, int32_t texture, float a, float b, float c, float d, float tx, float ty,
                                float u0, float v0, float u1, float v1, float r, float g, float bl, float al);
GFXC_API int32_t gfxc_frame_end(int32_t window);

#endif

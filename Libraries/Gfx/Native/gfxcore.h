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

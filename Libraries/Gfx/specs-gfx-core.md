# GFX Library: Core
Part of the [GFX library](specs-gfx-library.md): **Core** · [Input](specs-gfx-input.md) · [2D](specs-gfx-g2d.md) · [3D](specs-gfx-g3d.md) · [UI](specs-gfx-ui.md)

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file.

## 1. General
This library allows graphic capabilities for DFlat programs. It is backed by Vulkan and should be available on all target architectures supporting Vulkan.
It is a library giving 5 namespaces:
- **gfx.core** contains the basic items shared by all 3 viewports: context, screens, windows, viewports, textures, fonts, cameras, the node traits and the math and color types (section 4)
- **gfx.input** the keyboard, the mouse and the other input of the windows ([Input](specs-gfx-input.md))
- **gfx.g2d** all items needed to create 2d viewports (mostly sprites, canvas, and labels)
- **gfx.g3d** all items for full 3d worlds
- **gfx.ui** specific viewport for the User Interfaces

- Decided: one library `gfx`, split in namespaces. gfx.core is only a namespace holding the core items (context, screens, windows, viewports, textures, fonts, cameras, node traits, math and color types). gfx.g2d, gfx.g3d and gfx.ui are each a namespace and an actual viewport type; gfx.input is a namespace with no viewport. Not one library per layer
- Portability across OSes is the only constraint
- Namespace names cannot start with a digit (1, identifiers): `g2d` and `g3d`, not `2d` and `3d`
- The context is created without parameters. Init parameters are probably not needed (open item); candidates, if ever needed: application name, validation layers on/off, GPU preference

### 1.1 Targets
- Windows, Linux, Android: Vulkan natively
- macOS, iOS: no native Vulkan, it goes through MoltenVK (Vulkan over Metal)
- Browsers (WebAssembly): no Vulkan at all. A WebGPU backend would be needed (much closer to the Vulkan model than WebGL, which is a state machine)
- Shaders differ per backend (SPIR-V, GLSL ES, WGSL, MSL): see section 5
- Windows, screens and the OS code are per platform whatever the graphics API
- On Android, iOS and the web a screen is basically one fixed display and the window is the app surface

### 1.2 Inputs, events and Vulkan
- Input is part of gfx, in the namespace gfx.input ([Input](specs-gfx-input.md)): the OS gives the keyboard and mouse events to a window, so there is no input without a window (decided 2026-11-29)
- Events are part of the language (the Event registry, Dflat spec 20.4): gfx has no library dependency for them. Events are local to the process, they do not cross processes
- Vulkan has no input, nodes, cameras, transforms or meshes: only buffers, images, pipelines+shaders, command buffers
- Vulkan has no matrix or color types: a matrix is 16 floats read as a `mat4` by the shaders (column-major), clip space has Y down and depth 0..1; colors are four floats (RGBA) or pixels in the format of the image
- Vulkan does not list monitors in normal use: they come from the OS windowing layer (see 2.1)
- A camera is technically just a matrix applied to all the vertices to find where they are

### 1.3 Notes
- The objects of gfx are plain objects with one owner, the program: there are no counted objects (`@T`) and no weak references (`%T`) in the API (1.5)
- Closing a window cascades to its viewports and their nodes (2.2)
- Plan: implement Core + 2D first, then 3D and UI
- Later: 2D clipping, tilemaps
- The node traits (GfxNode, Node2D, Node3D, UINode), Camera, Quaternion, Vec2, Vec3, Matrix4 and Color live in gfx.core
- The math and color structs are `struct<fixed>` (11.1.5.6): the same layout as C and the shaders, so they are given to C by copy
- Memory alignment of the structs is a priority: `<fixed>` structs use the natural C alignment and the fields are never reordered
- Their methods that return a new value are `unrestricted` (1.6.2): they can be called on a value lent read-only (a plain parameter)
- The objects are created only by the functions of what they belong to (`createWindow`, `addSprite`, ...), not by their constructors; the function gives the new object to the caller
- Performance is a primary concern, especially the transform cache (3.5)
- Errors: exceptions and silent exceptions, produced when needed

### 1.4 Coordinate system
- Decided: the library uses Vulkan's convention everywhere. No matter which system is picked people will complain, so the Vulkan one is kept
- X positive is right, Y positive is down, Z positive is forward (into the screen, depth 0 near to 1 far); the system is right-handed
- 2D: the origin is the top-left corner
- With Y down, a positive rotation around Z looks clockwise on screen. Quaternions: Hamilton product, right-handed, angles in radians
- Possibility (can be dropped): conversion matrices `FROM_GODOT_MATRIX`, `FROM_UNITY_MATRIX`, `FROM_BLENDER_MATRIX`, `FROM_UNREAL_MATRIX` and the matching `TO_*` ones (the inverses)
  - Godot and Blender to ours are proper rotations (Godot is Y up with -Z forward, Blender is Z up with Y forward)
  - Unity and Unreal are left-handed, so converting from them includes a mirror (the triangle winding flips); Unreal also needs a unit scale (centimeters to meters)
  - Code copied from other engines is not expected to work unchanged, so the matrices are optional

### 1.5 Objects
What a program sees:
- A window, a viewport, a texture, a font, a sprite, a label, a camera are plain objects. The function that creates one gives it to the caller, who owns it, as with any object made by a constructor:
```
Window win = ctx.createWindow("Game", 800, 600)
Viewport2D vp = win.createViewport2D()
Texture wall = ctx.loadTexture(pixels, PixelFormat.Rgba8Srgb, 8, 8)
Sprite pacman = vp.addSprite(wall)
pacman.pos.x = 100                     // a plain write: no &, no enforce, no lock
arr<Sprite>[64] walls                  // an array owns its sprites, as any array of objects
```
- The owner reads and writes the object freely, as any object it owns (12). It can give it away with `->`, lend it, keep it in a field or a collection
- When the object ends (its owner ends, `is atEnd.`, the collection drops it), it leaves the screen: a sprite is no longer drawn, a viewport and its nodes go, a window closes
- Something that uses another object keeps it alive on its side, without the program seeing it: a texture ended by the program stays on the GPU while sprites still draw it, and goes when the last one leaves. The program never counts anything
- An object whose parent has gone is closed: a viewport of a closed window, a sprite of a closed viewport. It draws nothing, its writes do nothing and its reads give the last values (the Dflat rule: try, and on failure take the default and go on). `closed` tells it

How it works (for the authors of gfx, not needed to use it):
- Each object holds a private link to its native part (the C handle of spec 22, a field that is not public). The program cannot reach it, copy it or free it: it is the same as the OS handle inside a `File` of Root.IO
- The public fields are properties (11.1.4; a field of a group can have its own accessors, 11.1.4.1): `W:` gives the new value to the native part, `R:` reads it back (or a copy kept in the object)
- The native part does the sharing: it counts the users of a texture or a font, keeps the tree of the nodes and the list of the viewports of each window. The Dflat objects never point at each other

## 2. Context, Windows & Viewports
The context needs to be initialized first, all other operations require the context to be available.
```
GfxCtx ctx = gfx.core.GfxCtx()

public class GfxCtx {
  public fun Texture loadTexture(arr<byte> data, PixelFormat format, u32 width, u32 height, FilteringMode filtering = FilteringMode.Linear) // load a texture from raw pixels, premultiplied (2.5)
  public fun Texture createRenderTexture(u32 width, u32 height, PixelFormat format, FilteringMode filtering = FilteringMode.Linear) // creates an empty texture that can be used to draw items inside or have a camera to render over it
  public fun ->Font loadFont(string name, arr<byte> ttf, r32 size, string chars = <printable ASCII>) // a font from a TTF, rendered at size with the characters chars, known by name (2.7)
  public fun Font findFont(string name) // the font loaded with that name (2.7)
  public Font defaultFont { R: } // the embedded font, Roboto at 24 px (2.7)
  public fun Atlas loadAtlas(->Texture texture, u32 frameWidth, u32 frameHeight, u32 spacing = 0, u32 margin = 0) // a texture cut in a grid of entries (2.6)
  public fun Atlas loadAtlas(->Texture texture, arr<AtlasEntry> entries, arr<string> names = []) // a texture with entries of any size, place and pivot (2.6)
  public fun Window createWindow(string title, u32 width, u32 height, ResizeMode resizeMode = ResizeMode.KeepPixelSize) // creates a window with the specified size and title where the OS puts it (the primary screen)
  public fun Window createWindow(string title, u32 width, u32 height, Screen screen, ResizeMode resizeMode = ResizeMode.KeepPixelSize) // the same, centered in the work area of the screen (2.1)
  public fun lapse update() // render + swap all windows; gives the time of the work of the frame (2.9)
  public fun lapse update(Window window) // render + swap single-window; the same lapse
  public fun bool closeRequested(Window window) // the OS asked to close the window (2.3)
  public fun keepOpen(Window window) // drops the close request: the window stays open (2.3)
  public lapse closeTimeout = 5000 // how long an asked close request waits for keepOpen (2.3)
  public FovAxis fovAxis = FovAxis.Horizontal // the axis of the fov of every camera (2.8)
}
```

A shader is a `shader` block in its own `.dfsh` file, compiled to SPIR-V with the program (5.1). A material is created for a shader type, `Material<MyShader>()` (5.6).

### 2.1 Screens
- The concept of screen is defined in gfx.core and does not need a context
- Vulkan does not provide the list of the monitors in normal use, so this part is OS specific code (conditional per OS):
  - Windows: `EnumDisplayMonitors` and the display settings calls
  - Linux: X11 RandR or Wayland `wl_output`
  - macOS: `NSScreen`
  - Android: the native window and `DisplayManager`; iOS: `UIScreen`
- Only the `VK_KHR_display` extension lists displays and modes, and that is for rendering without a window system
- A cross-platform helper library (GLFW or SDL style) would do the same through c-interop, at the cost of a dependency

```
public struct Screen {
  string name,
  i32 x,                         // position on the desktop
  i32 y,
  u32 width,
  u32 height,
  u16 refreshRate,
  r32 scale,                     // DPI scale
  bool primary
}

arr<Screen> screens = gfx.core.getScreens()
```
- `getScreens()` gives the screens connected now, the primary one first; it needs no context
- `x` and `y` are the position on the desktop in screen coordinates; `width`, `height` and `refreshRate` are those of the current mode of the screen, in pixels; `scale` is the DPI scale (1 at 96 dpi on Windows)
- The screen where a window appears is a parameter of `createWindow`: the window is centered in the work area of the screen (the desktop without the task bars). The screen is found again by its name and its position, so a screen that is not connected any more gives the primary one
- FIRST IMPLEMENTATION (desktop): through GLFW; Android and iOS are not done

### 2.2 Window
- For now a window has just a size
- The background color belongs to the window: it is the clear color of its framebuffer, applied at the start of each frame. The default value is `#002A4D` (a dark navy, `Color.fromBytes(0, 42, 77, 255)`)
- The program owns its windows (1.5). Closing a window cascades to its viewports and their nodes: they are closed (1.5)
- The window object holds only its link to the native window and the base size; the title, the resize mode, the integer scale and the background are properties kept by the native side

```
// in the .dfbind of gfx (spec 22): the OS window, freed when the field that owns it ends
handle GlfwWindow addr
native glfwDestroyWindow(GlfwWindow w)
fun destroy([~GlfwWindow w]) -> glfwDestroyWindow(w)

public enum ResizeMode { None, KeepPixelSize, Stretch, Fit, FitWidth, FitHeight }

public class Window {
  public readonly size { u32 width, u32 height }   // the base size, given to createWindow: the units of the world (below)
  public readonly bool closed { R: ... }
  public string title { R: ... W: ... }
  public Color background { R: ... W: ... }        // clear color of the window
  public ResizeMode resizeMode { R: ... W: ... }   // KeepPixelSize when not given to createWindow
  public bool integerScale { R: ... W: ... }       // pixel art: the scale is a whole number (x1, x2, x3...)

  public fun Viewport2D createViewport2D()         // Add one 2D viewport, in front of the others (2.4)
  public fun Viewport3D createViewport3D()         // Add one 3D viewport
  public fun ViewportUI createViewportUI()         // Add one UI viewport
  public fun close()                               // closes the window now; ending the object does the same
}
```
Decided: no other window methods than the ones above for now, as they would have to be replicable on all the targets.

Resizing (as in the old gfx spec, close to the stretch modes of Godot):
- The size given to `createWindow` is the base size of the window: the units of the world are pixels of that size (logical pixels, 2D units in [2D](specs-gfx-g2d.md)). A window created 1000 x 1000 always measures 1000 units wide with a scaling mode, whatever its size on the screen and the density of the screen
- `resizeMode` says whether the window can be resized and how its contents follow a resize. It is given to `createWindow` (default `KeepPixelSize`) and can be changed while the program runs, also to and from `None`:
  - `None`: the window cannot be resized
  - `KeepPixelSize`: one unit stays one pixel; a bigger window shows more of the world
  - `Stretch`: the world fills the window; it is distorted when the aspect ratio differs
  - `Fit`: the world is scaled as much as possible keeping its aspect ratio, so it is always fully visible; the space left becomes bars. It acts as `FitHeight` when the window is wider than the world (bars left and right) and as `FitWidth` when it is taller (bars above and below)
  - `FitWidth`: the width of the world fills the width of the window; on the height more or less of the world is shown
  - `FitHeight`: the same, on the height
- `integerScale` (for pixel art) rounds the scale factor down to a whole number (x1, x2, x3...):
  - With `Fit`, `FitWidth` and `FitHeight`, the space left becomes bars
  - With `Stretch`, each axis is rounded on its own (for example x3 by x2)
  - With `None` and `KeepPixelSize` the scale is always x1, so it has no effect
- The bars take the background color of the window
- A window closes when its object ends or with `close()`. Its viewports, which the program may still own, are closed (1.5): what they have on the GPU is freed, they draw nothing and adding to them does nothing
- The order matters: each swapchain and surface is destroyed before the OS window, so the viewports of a window are closed first, and the OS window ends after them

### 2.3 Window events
- Window events use the Event registry of the language (spec 20.4): events are identified by a name only, the payload is a struct, there is no automatic sender (the payload carries which window), the payload is passed readonly and events are not cross process
- Decided: a single event for all window events, whose payload carries the kind
- The registry is global by name, so the name has a prefix: `gfx.window`
- The window in the payload is its sender (`Sender<Window>`, Dflat spec 20.4.6): the id of the window, not a reference (the data of an event holds no object and no weak reference, 20.4.2). A receiver uses its own `Window`, and `wait on windowEvent from win` takes only the events of that window
- The code below is an example to be discussed, not the final shape of the spec
- Resize carries the new size; close, focus, minimize and restore carry only the window. Keyboard, mouse and similar events belong to gfx.input ([Input](specs-gfx-input.md))

```
public enum WindowEventType { Close, Minimize, Maximize, Restore, Resize, FocusGained, FocusLost }   // preliminary list

public struct WindowEvent {
  Sender<Window> window,       // the id of the window
  WindowEventType eventType,
  u32 width,                   // current size, meaningful for Resize and Maximize
  u32 height
}

// In gfx.core, created with the context
Event windowEvent = Event("gfx.window", WindowEvent)

// gfx side: ctx.update() collects the OS window messages and sends them
windowEvent.send(WindowEvent(win, WindowEventType.Resize, 800, 600))

// user side, inside a task
wait on windowEvent as info {
  if info.eventType == WindowEventType.Close { win.close() }      // win: the Window of the task
}
```
How a task gets the event, both ways are valid:
- The task creates `Event("gfx.window", WindowEvent)` itself, with the same name, and the event mechanism sends and receives it. The task has to know the name and the payload type
- The event is already created in gfx.core and the task borrows it (a field of the context or a core-level accessor). There is one definition, so the tasks never write the name or the payload type

Close (decided 2026-12-12, following WPF):
- When the user closes a window (its close button, Alt+F4), `ctx.update()` notes the close request
- If the program does not ask `ctx.closeRequested(win)` before the next `ctx.update()`, the window closes then, as the OS would do
- If the program asks and gets true, the window stays open for up to `closeTimeout` (a property of the context, 5 seconds by default), waiting for `ctx.keepOpen(win)`. Without it, the window closes and its resources are freed when the time runs out. With it, the request is dropped and the window stays open (for example after asking "save your work?")
- When the last gfx window closes, the program ends. The console does not count while the program has a gfx window

### 2.4 Viewports
- **Core**: context, screens/sizes, windows, viewports, textures, fonts, render textures, text console
- **2D**: sprites, framed sprites, labels, sprite sheets, parent/child, z-order
- **3D**: thin wrapper around Vulkan (meshes, skeletons, shaders)
- **UI**: layout structures + items, simplified HTML+CSS style; no camera

- Core provides viewports; layers draw only into viewports
- Each viewport belongs to a window; created by the window (window.createViewport2D/3D/UI), which gives it to the caller (1.5)
- Draw order is per window: each viewport has a `zindex` (i32, default 0), and a higher value is drawn in front, as for nodes (3.6). Equal values keep the creation order: the viewport created last is drawn in front. A write takes effect at the next frame. The window keeps the order on its native side
- `bringToFront()` and `sendToBack()` of a viewport set its `zindex` above or below every other viewport of its window
- `visible` of a viewport (bool, default true) shows or hides it as a whole: a hidden viewport draws nothing, its nodes keep their own `visible`, and it shows them again as they are when it is made visible
- No mixing of node types: one viewport class per layer, sharing a Viewport trait, so each holds only the node types it can handle

```
public trait Viewport : ShaderHolder {
  public readonly bool closed { R: ... }    // its window is gone (1.5)
  public Color ambientColor             // ambient light of the viewport, used by the materials inside or by the post shader
  public r32 ambientPower

}

public class Viewport2D : Viewport {
  public Camera camera                  // owned by the viewport, attached directly
  public bool linearBlending = false    // false: blends in sRGB space, as the painting tools; true: in linear space (2.5)

  public fun Sprite addSprite(Texture texture, (r32 x, r32 y) pos = (0, 0), (r32 x, r32 y) scale = (1, 1))
  public fun MultiSprite addMultiSprite(Atlas atlas, u32 frame = 0, (r32 x, r32 y) pos = (0, 0), (r32 x, r32 y) scale = (1, 1))
  public fun Label addLabel(Font font, string text)
}

public class Viewport3D : Viewport {
  public fun useCamera(Camera camera)   // the active one among the cameras of the world, kept on the native side
}

public class ViewportUI : Viewport {
  // no camera

	public fun setDOM(UIPage page) { ... } // the nodes of a page (UIPage page = embed "page.ui"), read now, replacing those of the viewport (UI 6.9)
	public fun replaceDOM(string dom) { ... } // You pass a DOM string and the nodes will be generated (reading at runtime: later)
	public fun string getDOM(...) { ... } // Returns a serialized representation of the DOM, in the syntax chosen by its parameter (UI 6.9)
}
```
Possibilities and open points:
- `addSprite` takes the start values of the most used fields, so a sprite is set before it is drawn; the other fields are written after (1.5)
- Screen shader: a viewport may have a shader attached (a screen shader) that applies a post processing to the view. A viewport with a shader renders into an offscreen texture first, then a full-screen pass runs the shader over it; without a shader it draws straight to the window, so the extra pass only costs when used. It is the same mechanism as the camera `targetTexture` and the render texture. The output of a shaded viewport has to be composited with the layers below it. The viewport is a `ShaderHolder` (5.6): the parameters of the shader (a strength value...) are typed fields, like in a material. A null `shader` means no screen shader

### 2.5 Textures
- Core, shared by all viewports
- Created through the context
- Format via PixelFormat enum (includes compressed formats). In Vulkan compression is just another format, so no separate field is needed
- Visible flag: writable (render textures = writable). The usage of a Vulkan image is fixed at creation (sampled, transfer destination, color attachment), so the mark must exist at creation. A compressed format cannot be writable or a render target
- Canvas will use writable textures to allow drawing
- The program owns its textures (1.5). A sprite or a camera that uses a texture keeps it alive on the native side: a texture the program has ended stays on the GPU until the last sprite that draws it leaves
- A render texture needs layout transitions between "being rendered to" and "being sampled": handled internally by the library
- Color space: textures say which space their pixels are in. Decided: the color images (what an artist paints) are in sRGB formats by default (`Rgba8Srgb`, `Bgra8Srgb`): the hardware converts them to linear when it samples them. The data textures (normal maps, masks) use the plain formats
- Decided (2026-12-12): everything is sRGB by default. The windows draw into an sRGB framebuffer, and every viewport, 2D and 3D, works in sRGB space: textures and colors reach the shaders as they are, the output is written as it is, and the blending happens in sRGB space, as in the painting tools, so the result matches what the artist saw
- Linear only when the program asks for it: `linearBlending` on a viewport (2.4) makes it work in linear space: the sRGB textures are read as linear, the colors given to its shaders are converted to linear (5.6), the hardware converts the output back to sRGB when it writes, and the blending happens in linear space, as lighting needs
- How: the images of a window have two views, a plain (UNORM) one for the sRGB viewports and an sRGB one for the linear viewports (Vulkan `VK_KHR_swapchain_mutable_format`). A device without the extension draws the linear viewports in sRGB space (fail to default)
- Decided (2026-12-12): blending uses premultiplied alpha: a color is stored already multiplied by its alpha (r×a, g×a, b×a), and the blend is `result = source + destination × (1 − source.alpha)` (no dark fringes on soft, scaled or filtered edges). Textures are stored premultiplied. `Color` values in a program are straight (a 50% red tint is written as 50% red): gfx premultiplies them
- gfx does not decode image files (PNG, JPEG...) itself: a texture is made from raw pixels, premultiplied (`loadTexture(data, format, width, height)`). gfx defines the interface of the decoders and encoders, the trait `ImageCodec` (2.5.1); a library of its own does the work (`stbimages`, `Libraries/StbImages/spec-stbimages-lib.md`)

```
public enum PixelFormat { Rgba8Srgb, Bgra8Srgb, Rgba8, Bgra8, Gray8, Bc7, Etc2, Default }
public enum FilteringMode { NearestNeighbour, Linear }

public class Texture {
  public readonly u32 width
  public readonly u32 height
  public readonly PixelFormat format
  public FilteringMode filtering
  public readonly bool writable
}
```

### 2.5.1 Images and image codecs
- Decided (2026-12-13): gfx.core owns the interface for reading and writing image files: the class `Image` (the pixels in memory) and the trait `ImageCodec` (decode and encode). gfx itself has no codec and does not depend on one: a library implements the trait (`stbimages`, class `StbImageCodec`), and another library can replace it with the same interface. The program chooses the codec and decodes the images; gfx.ui takes them already decoded (`UIImages.define`, [UI](specs-gfx-ui.md) 6.9)
- Everything works on memory buffers (`arr<byte>`): reading the file and writing it are the program's (`File.readAll`, `File.writeAll`)
- A codec changes no state: the methods of the trait are `unrestricted`, so a codec given as a parameter (a read-only reference) can decode and encode
- The pixels of an `Image` are RGBA8, 4 bytes a pixel, rows from top to bottom, no padding: `pixels.len` is `width * height * 4`. They are straight (not premultiplied) and in sRGB, as the files store them
- `premultiply()` multiplies the color of each pixel by its alpha, in place, for a texture (2.5): `loadTexture(image.pixels, PixelFormat.Rgba8Srgb, image.width, image.height)` after it. It does not remember that it was done: calling it twice multiplies twice
- `decode` reads PNG and JPEG (a codec may read more formats). Data it cannot read (empty, truncated, another format, a feature the codec does not support) raises `ImageDecodeException`, with the reason given by the codec in its message
- `encodePng` and `encodeJpg` give the whole file in memory. JPEG has no alpha: `encodeJpg` drops it. `quality` goes from 1 to 100; a value outside is clamped. An image the codec cannot write (0 width or height, `pixels` of the wrong length) raises `ImageEncodeException`
- `ImageDecodeException` and `ImageEncodeException` are exceptions of gfx (library exceptions, no ID of the standard list), not silent

```
public class Image {
  public readonly u32 width
  public readonly u32 height
  public arr<byte> pixels                                  // RGBA8, width * height * 4 bytes

  public Image(u32 width, u32 height)                      // every pixel transparent black
  public Image(u32 width, u32 height, ->arr<byte> pixels)  // takes the pixels as they are
  public fun premultiply()
}

public trait ImageCodec {
  unrestricted fun ->Image decode(arr<byte> data)          // PNG or JPEG
  unrestricted fun ->arr<byte> encodePng(Image image)
  unrestricted fun ->arr<byte> encodeJpg(Image image, u8 quality = 90)
}

// the program chooses the codec
ImageCodec codec = stb.images.StbImageCodec()
Image picture = codec.decode(File("me.png").readAll())
picture.premultiply()
Texture face = ctx.loadTexture(picture.pixels, PixelFormat.Rgba8Srgb, picture.width, picture.height)
```

### 2.6 Atlases
- An atlas is a texture and the boxes in it, its entries: the frames of a MultiSprite ([2D](specs-gfx-g2d.md) 3.2) and the characters of a font (2.7)
- Created through the context; the atlas owns its texture. Many nodes can share one atlas; the nodes that use it keep it alive on the native side, as textures (2.5)
- Each entry has its box in the texture and its pivot: the origin of the entry, from the top-left of its box
  - A frame: the pivot is the point placed at the `pos` of the node and that the node rotates around. It can change from frame to frame (the feet of a walking character); a trimmed frame (its empty border cut away) has its pivot moved by what was cut
  - A character: the pivot is the pen on the baseline
- An entry is as large as its box; `scale` resizes the node that shows it
- `loadAtlas(texture, frameWidth, frameHeight, spacing, margin)` cuts the texture in a grid: the entries are numbered left to right, then top to bottom, with the pivot at 0, 0; `margin` is the empty border around the texture, `spacing` the gap between entries. `loadAtlas(texture, entries, names)` takes entries of any size, place and pivot; `names` is optional, one per entry (`""`: no name)

```
public struct<fixed> AtlasEntry {
  r32 x,            // the box in the texture, in pixels
  r32 y,
  r32 width,
  r32 height,
  r32 pivotx,       // the origin of the entry, from the top-left of the box
  r32 pivoty
}

public class Atlas {
  public readonly Texture texture       // owned by the atlas
  public readonly u32 count
  public fun AtlasEntry entry(u32 i)
  public fun i32 indexOf(string name)   // -1: no entry with that name
}
```

### 2.7 Fonts
- Live in Core, used by labels, console and UI
- In this library fonts are basic: advanced fonts will be in a sub-library. It is not even sure that a "read ttf file" will be added to gfx
- Rendered as texture atlas (pre-rendered; dynamic mode depends on target power: not all machines can render dynamic fonts)
- Decided (2026-12-12): the atlas of a font is a Signed Distance Field (SDF): each texel keeps how far it is from the edge of the character. One atlas per font, sharp at any size; the weight of a label (`bold`, [2D](specs-gfx-g2d.md) 3.3) and later the outline are levels the shader cuts the distance at
- The atlas of a font (2.6) belongs to the font and is not shared (it would be useless to share it): one entry per character, its pivot the pen on the baseline
- `size` is the pixel height the SDF atlas is rendered at, the units of the advances and of the kerning; the `fontSize` and the `scale` of a label draw it at any other size
- Variable size of characters from day 1. Kerning: the pairs of the characters of the font are read from the TTF when it is loaded; `kerning(a, b)` is added to the advance of `a` when `b` follows it (0 for most pairs), and the label layout uses it
- The program owns its fonts; the labels that use a font keep it alive on the native side, as textures (2.5)
- Created through the context from a TTF held in a buffer: gfx does not read files, the caller reads the bytes from any stream (a file, the network...)
- The atlas is rendered from the TTF when the font is loaded: `size` is the pixel height it is rendered at, `chars` the characters it holds (by default printable ASCII, 32 to 126); each entry has a few pixels of distance around the character
- Image fonts and rendering characters on the fly come later
- Decided (2026-12-12): a font has a name, given as the first parameter of `loadFont`; the name is case insensitive. The UI styles name their fonts this way ([UI](specs-gfx-ui.md) 6.6), and `findFont` gives the font loaded with a name
- Decided (2026-12-12): gfx embeds a default font, Roboto (Apache 2.0), so a program has text before it loads any font. It has two names, `default` and `roboto`: a style or a `findFont` that asks for Roboto by name finds it. It is rendered at 24 px with the Latin-1 characters (32 to 126 and 160 to 255), and `ctx.defaultFont` gives it directly
- Decided (2026-12-12): `findFont` with a name no font has gives null and raises the silent `FontNotFoundException` (a function that throws gives the zero value, Dflat spec 15.7.3)
- Decided (2026-12-12): a `loadFont` with a name a font already has gives null and raises the silent `RedefiningFontException`: the new font is not loaded and the name stays with the font that has it
- `FontNotFoundException` and `RedefiningFontException` are silent exceptions of gfx (library exceptions, no ID of the standard list)

```
public fun ->Font loadFont(string name, arr<byte> ttf, r32 size, string chars = <printable ASCII>)    // GfxCtx
public fun Font findFont(string name)                                                               // GfxCtx
public Font defaultFont { R: }                                                                      // GfxCtx: the embedded Roboto
```

```
public class Font {
  public readonly string name               // the name given to loadFont, used by the UI styles and findFont
  public readonly string fontName           // the family name written in the TTF
  public readonly r32 size
  public readonly Atlas atlas                // one entry per character, owned by the font, never shared
  public fun i32 entryOf(char c)             // the entry of the character in the atlas; -1: the font does not have it
  public fun r32 advance(char c)             // how far the pen moves after the character (0: the font does not have it)
  public fun r32 kerning(char a, char b)     // added to the advance of a when b follows it
}
```
- The characters the font does not have get no entry
- `measure` gives the box of a text laid out as a Label does it ([2D](specs-gfx-g2d.md) 3.3), without a label: `width` 0 wraps only at `\n`

```
public fun (r32 width, r32 height) measure(string text, r32 width = 0)   // Font
```


### 2.8 Cameras
- One Camera class (a Node3D) for both 2D and 3D; the 2D viewport can tilt it (rotating the camera axis)
- 2D viewport: one camera attached directly to the viewport
- 3D viewport: several cameras in the world, one active (refCamera, a reference held by the viewport, so there cannot be two active ones)
- Risk: zindex sorting vs depth when a 2D camera is tilted
- render texture to render directly on a writable texture
- Camera and Node3D (with Quaternion) are in gfx.core, so gfx.g2d does not depend on gfx.g3d

```
public enum Projection { Perspective, Orthographic }
public enum FovAxis { Horizontal, Vertical }

public class Camera : Node3D {
  public Projection projection
  public r32 fov                        // Perspective: field of view in radians, horizontal by default (ctx.fovAxis)
  public r32 orthoHeight                // Orthographic: visible height in world units
  public r32 near
  public r32 far
  public bool pixelPerfect              // ortho: 1 world unit = 1 pixel, orthoHeight ignored, position snapped
  public Texture targetTexture { W: ... }   // null = viewport; must be writable; kept alive on the native side while used (2.5)

  // Matrices (read only, calculated)
  public Matrix4 viewMatrix { R: globalMatrix.inverse() }
  public Matrix4 projectionMatrix { R: ... }      // from the fields above; the aspect comes from the window, or from targetTexture if set
  public Matrix4 viewProjectionMatrix { R: projectionMatrix.multiply(viewMatrix) }
}
```
The aspect ratio comes from the window (or from `targetTexture` when set) and is not stored.

### 2.9 Frame cycle
`ctx.update()` is one frame. In order:
1. It polls the OS events: the input ([8.5](specs-gfx-input.md#85-frames)) and the window events (2.3)
2. It updates the input state (just pressed, just released), then fires the action events ([8.7](specs-gfx-input.md#87-actions-as-events))
3. It rebuilds the global matrices, in one pass (3.5)
4. For each window, for each viewport from the back to the front (zindex, 2.4): it sorts the visible nodes by `zindex` ([3.6](specs-gfx-g2d.md#36-draw-order-zindex)) and draws them
5. It presents each window
- Decided (2026-12-12): `update()` returns a `lapse`, the time of the work of the frame: the steps above (the events, the UI, the vertices, the commands given to the GPU) without the time spent waiting for the GPU or for the screen (vsync). The program can ignore it. It stays meaningful when a frame does not wait for the screen (a later option)

Rendering internals (decided 2026-12-12):
- Culling: a 2D node whose box is outside the world rectangle of its window is not collected (a bounding-box test while the tree is walked); 3D frustum culling comes with 3D
- Batching: one draw for each run of quads with the same texture, in the order of 3.6 (equal values are never reordered). Later: one draw for all the textures through a texture array (Vulkan descriptor indexing), the texture index in the vertex
- The vertices are written again at every frame; keeping them between frames and writing only the changed nodes is decided with the transform cache (3.5)
- A quad is 4 vertices and a shared index buffer (6 indices)

## 3. Graphic nodes
- All the node traits are in gfx.core
- A node is a plain object owned by the program (1.5). The tree (parent, children, the order of the children) is kept by the native side: the Dflat nodes never point at each other
- A node whose viewport or parent has gone is closed (1.5)
- Each node has a local position and rotation (relative to the parent, centered on the parent value) and a global position and rotation. At the end position, rotation and scale combine into a 4x4 matrix (`Matrix4`)
- The global values are properties: they are calculated on read and the write sets the local field from the wanted global value. The `calculate` below is pseudo code
- The matrices are read only properties, cached (3.5)
- Setting a global scale is the awkward case with a rotated parent (a shear appears and cannot be fully read back as position, rotation and scale)

### 3.1 Node traits
```
public trait GfxNode {
  public bool visible = true
  public readonly bool closed { R: ... }   // its viewport or its parent is gone (1.5)
}

public trait Node2D : GfxNode {
  public pos { r32 x, r32 y }
  public r32 rotation
  public scale { r32 x = 1, r32 y = 1 }
  public pivot { r32 offx, r32 offy }
  public i32 zindex
  public Color tint

  // Hierarchy (kept by the native side)
  public fun Sprite addSprite(Texture texture)  // a child, created by its parent and given to the caller
  public fun Label addLabel(Font font, string text)
  public fun setParent(Node2D parent)           // moves the node under another node of the same viewport
  public uns childCount { R: ... }

  // Local changes (relative to the parent)
  public fun move(Vec2 offset)
  public fun rotate(r32 radians)

  // Global values, derived from the parent chain
  public Vec2 globalPosition { R: calculate(field), W: field = calculate(value) }
  public r32 globalRotation { R: calculate(field), W: field = calculate(value) }
  public Vec2 globalScale { R: calculate(field), W: field = calculate(value) }

  // Matrices (cached, read only)
  public Matrix4 localMatrix { R: ... }     // position, rotation, scale, with the pivot as origin
  public Matrix4 globalMatrix { R: ... }    // parent global matrix x local matrix
}

public trait Node3D : GfxNode {
  public pos { r32 x, r32 y, r32 z }
  public Quaternion rotation
  public scale { r32 x = 1, r32 y = 1, r32 z = 1 }
  public pivot { r32 offx, r32 offy, r32 offz }

  // Hierarchy (kept by the native side)
  public fun setParent(Node3D parent)
  public uns childCount { R: ... }

  // Local changes
  public fun move(Vec3 offset)
  public fun rotate(Quaternion rotation)
  public fun lookAt(Vec3 target, Vec3 up)

  // Global values
  public Vec3 globalPosition { R: calculate(field), W: field = calculate(value) }
  public Quaternion globalRotation { R: calculate(field), W: field = calculate(value) }
  public Vec3 globalScale { R: calculate(field), W: field = calculate(value) }

  // Matrices
  public Matrix4 localMatrix { R: ... }     // position, rotation, scale, with the pivot as origin
  public Matrix4 globalMatrix { R: ... }
}

```
- A field group is set as a whole from a tuple or a `Vec2`, or one field at a time:
```
node.pos = (12.5, 0.0)
node.pos = Vec2(5.0, 5.0)
node.pos.x = 99
```
- Tint is for 2D only: there is no tint on Node3D
- A child is created by its parent (`hero.addSprite(swordTex)`), already complete, so there is never a detached node (no node without context and viewport). The caller owns it, as every node (1.5)
- `setParent` moves an existing node: a node of another layer is a compile error (the types say so), another viewport raises an exception
- Ending a node ends its children on the native side: their objects, which the program may still own, are closed (1.5)
- Open: reading the children of a node (the program owns the node objects, so the native side cannot give them back as objects)

### 3.4 Quaternion
- Unit quaternion for 3D rotation, by value, 4 x r32 (x, y, z, w), layout compatible with C and shaders (`struct<fixed>`)
- Conventions: Hamilton product, right-handed, angles in radians, w is the scalar part
- `Quaternion()` is the identity (no rotation), from the start values of the fields: there is no `identity()` method
- The methods that create a value are static

```
public struct<fixed> Quaternion {
  r32 x = 0,
  r32 y = 0,
  r32 z = 0,
  r32 w = 1                                   // default = identity (no rotation)

  // Creation (static)
  public static fun Quaternion fromAxisAngle(Vec3 axis, r32 radians)
  public static fun Quaternion fromEuler(r32 pitch, r32 yaw, r32 roll)   // x, y, z axes, in the order of Godot (YXZ)

  // Operations
  unrestricted fun Quaternion multiply(Quaternion other)   // this then other (composes rotations)
  unrestricted fun Quaternion conjugate()                  // (-x, -y, -z, w)
  unrestricted fun Quaternion inverse()                    // for a unit quaternion = conjugate
  unrestricted fun Quaternion normalize()
  unrestricted fun r32 length()
  unrestricted fun r32 dot(Quaternion other)
  unrestricted fun Vec3 rotate(Vec3 vector)                // apply the rotation to a vector
  unrestricted fun Quaternion slerp(Quaternion target, r32 amount)   // amount 0..1, shortest path

  // Conversion
  unrestricted fun Matrix4 toMatrix()
  unrestricted fun Vec3 toEuler()                          // pitch, yaw, roll (x, y, z), YXZ
}
```
- Euler angles follow Godot (Vulkan has no rotations): the order is YXZ, the rotation is yaw (Y) · pitch (X) · roll (Z), so a vector is turned around Z first, then X, then Y
- `normalize()` of a zero quaternion gives the identity and raises the silent `GfxMathException` (fail to default)

### 3.5 Transform cache (open design, to be planned well: huge impact on performance)
- Each node has a local matrix and a global matrix (position, rotation, scale, pivot). They are cached and must be updated when a local value or an ancestor changes
- Possibility 1, dirty flags: writing a local value marks the node (local) and its descendants (global) dirty; recompute only when read. The local fields have to be properties with a write accessor, so the write can set the flags
- Possibility 2, version counters: each node bumps a counter on change; a cached global matrix is rebuilt when the counters of the chain differ. Nothing is marked on write, but every read walks up the chain
- Possibility 3, one pass per frame: `ctx.update()` walks the tree top-down and rebuilds the global matrices, with no per-node cache logic. Values read between updates can be stale unless a rebuild is forced
- Setting a global value writes the local field, so it goes through the same marking
- What drives the cost: the workload (mostly static nodes favor dirty flags, mostly moving nodes favor the single pass), the memory layout (a tree of references means pointer chasing, a flat array of global matrices in traversal order is cache friendly), deep trees (marking all the descendants on every write), and the GPU upload (every drawn node needs its matrix in a GPU buffer each frame, so a flat array has to exist anyway)
- Hybrid is possible: dirty flags to skip static subtrees plus a flat array of global matrices that can be uploaded to the GPU in one buffer
- The choice is to be made after measuring on a prototype
- **Decided for now, TO REVISIT:** the first version rebuilds the global matrices in one pass per frame, at `ctx.update()` (possibility 3), with no cache logic in the nodes. It is the simplest; the real choice comes after measuring, as performance depends on it

## 4. Core math and color types
All by value, in gfx.core.

### 4.1 Vec2, Vec3 and Vec4
- Vec2, Vec3 and Vec4 are `struct<simd>` (Dflat spec 11.1.5.6): `+ - * /` (vector and scalar), unary `-`, `==`, `!=` and `sum()` come from the language, with SIMD instructions where the target has them, plain operations otherwise. Vec3 takes the space of 4 r32
- `normalize()` of a zero vector gives the zero vector and raises the silent `GfxMathException` (fail to default)

```
public struct<simd> Vec2 {
  r32 x = 0,
  r32 y = 0

  unrestricted fun r32 dot(Vec2 other)
  unrestricted fun r32 length()
  unrestricted fun Vec2 normalize()
  unrestricted fun r32 distance(Vec2 other)
  unrestricted fun Vec2 lerp(Vec2 target, r32 amount)    // amount 0..1
}

public struct<simd> Vec3 {
  r32 x = 0,
  r32 y = 0,
  r32 z = 0

  unrestricted fun r32 dot(Vec3 other)
  unrestricted fun Vec3 cross(Vec3 other)
  unrestricted fun r32 length()
  unrestricted fun Vec3 normalize()
  unrestricted fun r32 distance(Vec3 other)
  unrestricted fun Vec3 lerp(Vec3 target, r32 amount)
}

public struct<simd> Vec4 {
  r32 x = 0,
  r32 y = 0,
  r32 z = 0,
  r32 w = 0

  unrestricted fun r32 dot(Vec4 other)
  unrestricted fun r32 length()
  unrestricted fun Vec4 normalize()
  unrestricted fun r32 distance(Vec4 other)
  unrestricted fun Vec4 lerp(Vec4 target, r32 amount)
}
```
- `Vec4` is the CPU side of the shader `vec4` (5.4); `Color` also maps to `vec4`

### 4.2 Matrix4
- Based on an inline array of 16 r32 (11.1.5.4), column-major: maps directly to a `mat4` in the shaders
- Built for Vulkan clip space (Y down, depth 0..1)
- `Matrix4()` is the identity (same as the quaternion), from the start value of `values`: there is no `identity()` method
- The methods that create a value are static

```
public struct<fixed> Matrix4 {
  arr<r32>[16] values = [1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, 0, 0, 1]   // column-major, default = identity

  // Creation (static)
  public static fun Matrix4 fromTranslation(Vec3 offset)
  public static fun Matrix4 fromScale(Vec3 factor)
  public static fun Matrix4 fromQuaternion(Quaternion rotation)
  public static fun Matrix4 fromTransform(Vec3 position, Quaternion rotation, Vec3 scale)

  // Camera (static, built for Vulkan clip space: Y down, depth 0..1)
  public static fun Matrix4 perspective(r32 fov, r32 aspect, r32 near, r32 far, FovAxis axis = FovAxis.Horizontal)   // fov in radians
  public static fun Matrix4 orthographic(r32 width, r32 height, r32 near, r32 far)   // centered on the camera
  public static fun Matrix4 lookAt(Vec3 eye, Vec3 target, Vec3 up)

  // Operations
  unrestricted fun Matrix4 multiply(Matrix4 other)
  unrestricted fun Matrix4 transpose()
  unrestricted fun Matrix4 inverse()
  unrestricted fun Vec3 transformPoint(Vec3 point)
  unrestricted fun Vec3 transformDirection(Vec3 direction)   // ignores translation
}
```
- `fromTransform` is the one a node uses to build its model matrix
- `inverse()` of a singular matrix gives the identity and raises the silent `GfxMathException` (fail to default)
- `GfxMathException` is a silent exception of gfx (a library exception, no ID of the standard list)
- For a 2D node the matrix is built the same way with z = 0 and the rotation around Z
- The global position, rotation and scale are read back from the global matrix; with non-uniform parent scale plus rotation a shear appears and cannot be fully read back

### 4.3 Color
- Decided (2026-12-12): `Color` holds sRGB values, from 0 to 1. The constructor, `fromBytes` and `fromHtml` store their values as given; `toBytes` and `toHtml` give them back as they are
- Four r32 (shaders and clear colors use 32-bit floats), default opaque white so a default tint changes nothing
- `fromLinear` takes linear values, as reals from 0 to 1 or as bytes from 0 to 255 (two overloads), and converts them to sRGB; `toLinear` (reals) and `toLinearBytes` convert back. Alpha is never converted
- A viewport in sRGB space (the default, 2.5) draws the values as they are; one with `linearBlending` converts a `Color` given to a shader parameter to linear (5.6)
- Named colors (decided 2026-12-12): the named colors of CSS (CSS Color Module Level 4, 148 names, plus `Transparent`, 0 0 0 0) are static constants of the class `gfx.core.Colors`, in PascalCase as enum values: `Colors.Red`, `Colors.CornflowerBlue`, `Colors.RebeccaPurple`. Their values are the sRGB values of CSS, as `fromHtml` gives them. A struct cannot hold static constants (Dflat spec 11.1.5.1), so they are not in `Color`
- A GLSL `vec4` has no color space, it is linear in practice only because of the formats around it: sampling an sRGB texture gives linear values, writing to an sRGB framebuffer converts them back
- The negative values trick (a sign to mark non-linear colors) was discarded: `0` has no negative form, any math would have to preserve the sign, and the value would not mean 0..1 at a glance

```
public struct<fixed> Color {
  r32 r = 1,
  r32 g = 1,
  r32 b = 1,
  r32 a = 1


  public static fun Color fromBytes(u8 red, u8 green, u8 blue, u8 alpha)       // sRGB 0..255, as is
  public static fun Color fromHtml(string text)                                // "RGB", "RRGGBB" or "RRGGBBAA", a leading # is accepted but not required; sRGB, as is
  public static fun Color fromLinear(r32 red, r32 green, r32 blue, r32 alpha)  // linear 0..1, converted to sRGB
  public static fun Color fromLinear(u8 red, u8 green, u8 blue, u8 alpha)      // linear 0..255, converted to sRGB
  unrestricted fun Color lerp(Color target, r32 amount)
  unrestricted fun string toHtml()                                             // sRGB
  unrestricted fun u8 red, u8 green, u8 blue, u8 alpha toBytes()               // sRGB 0..255
  unrestricted fun r32 red, r32 green, r32 blue, r32 alpha toLinear()          // linear 0..1
  unrestricted fun u8 red, u8 green, u8 blue, u8 alpha toLinearBytes()         // linear 0..255
}
```
```
public class Colors {
  public static const Color Red = Color(1, 0, 0, 1)
  public static const Color CornflowerBlue = Color.fromBytes(100, 149, 237, 255)
  // ... the 148 CSS named colors, and Transparent
}
```

## 5. Shaders and materials
Preliminary: this part is mostly proposals.

### 5.1 Language and build
- Shaders are written in Dflat: a `shader` block, a class-like declaration mapped directly to a Dflat class
- A shader lives in its own file, with the `.dfsh` extension (e.g. `MyShader.dfsh`)
- Shader code is a subset of Dflat syntax, close to GLSL (not strictly 1:1). Only what translates to GLSL is allowed; anything else is a compile error
- Only functions inside shader blocks run on the GPU. A normal Dflat function is not usable in a shader
- Build: at compile time dfcompiler emits GLSL (Vulkan GLSL) and calls glslc to get SPIR-V. The SPIR-V is part of the program
- SPIR-V is not GPU specific: when the program runs, the driver compiles it to the code of the local card when a pipeline is created, and a pipeline cache keeps that result per machine. That final result is kept only locally (a cache): it is not shipped
- Other targets are reached with a "transpiler": SPIR-V → SPIRV-Cross (GLSL ES, HLSL, MSL) or naga/tint (WGSL)

### 5.2 Shader block
```
shader MyShader {
  public vec4 tint
  public r32 intensity
  fun VertexOutput vertex(VertexInput input) { ... }
  fun FragmentOutput fragment(VertexOutput input) { ... }
}
```
- Stage functions have fixed names: `vertex`, `fragment`, `compute`. The name identifies the stage. One function per stage per block
- Stages now: vertex, fragment, compute. Other modern stages later
- A block is either compute-only or graphics (vertex and/or fragment), never both
- `vertex` is optional: a fragment-only block uses the built-in default vertex stage from gfx. Its output struct is defined by gfx, and the fragment parameter must match it. A screen shader (2.4) only needs the fragment part
- When both are present, the compiler checks that the `vertex` return type and the `fragment` parameter type are the same struct (decided 2026-12-12: the fragment always takes the vertex output struct, the one of gfx in a fragment-only block; the sketch `fun vout fragment(vin in)` of 5.9 is this rule with other names)
- The vertex input struct defines the vertex buffer layout (derived). The shader declares no vertex buffer; gfx binds it
- The vertex output struct must contain the field `position` (`vec4`), the screen position
- `fragment` returns a `vec4` for one render target, or a struct (one field per target) for several

```
public class Shader {
  public readonly arr<byte> spirv       // made by dfcompiler, part of the program
}
```
- Each `shader` block becomes a class derived from `Shader`; its `public` fields are its parameters (5.6)

### 5.3 Compute
```
shader MyCompute {
  public SomeType inputPar
  public &arr<vec4> outputRes      // writable: the threads write their results here
  layout(x=3, y=4, z=1)            // group size
  fun compute() {
    ... uses inputPar, writes outputRes ...
  }
}
```
- `layout(x=.., y=.., z=..)` declares the group size (threads per group). Omitted axes default to 1. `layout` is used only for this
- Group size and group count are each 3 numbers (x, y, z); an unused axis is 1. Threads per axis = group size × group count
- The group count is given by the CPU at the call: `compute(x, y = 1, z = 1)`, so `wait sh.compute(64)` for one axis and `wait sh.compute(3, 2, 1)` for three (async and `wait` are not yet decided in the language, Specs/20)
- `compute` takes no parameters and returns nothing (decided 2026-12-12). Its inputs are the `public` fields (set from the CPU on the shader object before the call) and the built-in variables
- Each thread writes its own place in the writable (`&`) fields. The results stay on the GPU: the next compute or draw uses them as they are, with no copy
- After the `wait`, the CPU reads the results through the writable fields of the shader object (`sh.outputRes`). The copy from the GPU is made only when the program reads the field, never after each call

Compute on a buffer:
```
shader Shift {
  public &arr<vec4>[1024] buffer
  layout(x=16, y=16, z=1)
  fun compute() {
    u32 pos = 4 * (globalId.x + globalId.y * groupSize.x * groupCount.x)
    for i in 0..4 {
      buffer[pos + i].r = buffer[pos + i].g
      buffer[pos + i].g = buffer[pos + i].b
    }
  }
}

Shift sh = Shift()
wait sh.compute(1)        // after the wait, sh.buffer holds what the threads wrote (read from the GPU when it is read)
```

### 5.4 Types
Type settings (decided 2026-12-12): all settings of a type go in `<...>` right after the type, comma-separated, as the layout tags of Dflat (`struct<fixed>`, `struct<simd>`). The words of the settings are read only there, they are not keywords. `public` and `&` (writable) are prefixes.
```
public sampler2d<nearest, clamp> mask
public &image2d<rgba8> output
i32<flat> materialId
vec2<noperspective> screenUv
```

Interpolation (vertex output to fragment input), settings on fields of the shared struct:
```
struct VertexOutput {
  vec4 position
  i32<flat> materialId
  vec2<noperspective> screenUv
}
```
- `smooth`: perspective-correct interpolation (default)
- `flat`: no interpolation, value from one vertex. Required for integer fields (GLSL rule)
- `noperspective`: linear interpolation in screen space
- `centroid`, `sample`: sampling-location variants (multisampling)

Scalar types:
```
r16 r32 r64          float 16 / 32 / 64
i8 i16 i32 i64       signed ints
u8 u16 u32 u64       unsigned ints
bool                 not allowed in buffers (no memory layout)
```
- 32-bit ints and floats and `bool` are available on every device; 8, 16 and 64-bit types need optional device features
- No silent promotion (decided 2026-12-12): a shader uses its types as written, so the layout of a buffer is the one the program declared on both sides. The compiler emits the capabilities the types need and warns when a shader uses 8, 16 or 64-bit types ("they need optional device features"); gfx checks the features of the device when it builds the pipeline, and a missing one raises a runtime exception (5.6)
- No `i128`+, `dec`, `char`, `string`

Vector and matrix types:
- GLSL names: `vec2 vec3 vec4`, `ivec2/3/4`, `uvec2/3/4`, `bvec2/3/4`, `mat2 mat3 mat4` (also `mat2x3` etc.)
- They are the same types as the Dflat-style ones in `gfx.core` (4); the GLSL names are the shader-side names. CPU side uses the `gfx.core` types (e.g. `material.tint = Vec4(1, 1.1, 2, 3.5)`)
- Operators work per component; `*` between matrices is matrix multiplication, matrix * vector is supported
- Constructors as in GLSL (`vec4(vec3Value, 1.0)`)
- Swizzles with `xyzw` and `rgba` (no mixing in one swizzle): `a.rgb`, `a.xyz`, `a.bgra`
  - Reads may repeat or reorder components (`a.xx`)
  - Assignment may not repeat a component (`a.xy = ...` valid, `a.xx = ...` error)
  - The result type follows the component count (`a.rgb` is `vec3`, `a.x` is scalar)
- Bit reinterpretation uses Dflat transmute `[type]x`

Arrays: `arr<T>[n]` as in the language (`arr<vec4>[8]`, `public &arr<vec4>[1024] buffer`). Without the size, `arr<T>` is an array whose length is known only when the program runs (decided 2026-12-12): allowed only on the buffer fields (`public arr<vec4> data`, `public &arr<vec4> results`); each such buffer gets its own block, so the GLSL rule that a runtime-sized array is the last member of its block always holds.

### 5.5 Inputs and resources
All external inputs are `public` fields (no `uniform` keyword).
```
public vec4 tint                       // value
public arr<vec4>[64] colors            // read-only buffer
public &arr<vec4>[1024] results        // writable buffer
public sampler2d albedo                // sampled texture, read-only
public &image2d<rgba8> output          // image, writable, format in the type
public sampler2d<nearest, clamp> mask  // sampler override
```
- Sampler settings have a default on the CPU side (gfx); the shader can override them as above
- Other texture kinds as in GLSL (`sampler3d`, `samplerCube`, arrays)
- Only images declare a format. Valid image formats (GLSL list):
```
float:  rgba32f rgba16f rg32f rg16f r11f_g11f_b10f r32f r16f
unorm:  rgba16 rgb10_a2 rgba8 rg16 rg8 r16 r8
snorm:  rgba16_snorm rgba8_snorm rg16_snorm rg8_snorm r16_snorm r8_snorm
int:    rgba32i rgba16i rgba8i rg32i rg16i rg8i r32i r16i r8i
uint:   rgba32ui rgba16ui rgb10_a2ui rgba8ui rg32ui rg16ui rg8ui r32ui r16ui r8ui
```
- Structs used in buffers use the existing `<fixed>` tag; no new GPU-layout tag (see open items)
- The compiler generates the uniform block, the set and binding numbers from the `public` fields

### 5.6 Materials and shader holders
- A material is just a container of the shader parameters. It follows the Godot and Unity philosophy: a shared shader plus its own values. No predefined properties (no albedo, emissive...)
- Most of the time the material is a default one (for example sprites), a custom one can be added. Sprites, meshes and viewports hold a material
- The parameters are generated automatically by the compiler: every `public` field of the shader becomes a typed field of the `ShaderHolder` class that owns the shader. Assignments are checked at compile time
- All the parameters get default values: the initial value of the field in the shader, or the zero value of the type
- What cannot be checked at compile time (for example the vertex data of a mesh against the vertex input struct, or the driver failing the final compilation) raises a runtime exception (names to define)

```
public trait ShaderHolder<S : Shader> {
  public S shader { W: ... }            // null = no shader; kept alive on the native side while used (1.5)
  // + one typed field for each public field of S, generated by the compiler
}

public class Material<S : Shader> : ShaderHolder<S> {
  ...
}
```
```
Material<MyShader> m = Material<MyShader>()
m.tint = Vec4(1, 1.1, 2, 3.5)           // checked at compile time against MyShader.tint
```
- `ShaderHolder` is defined once and applied to `Material` and to the viewports (2.4)
- Colors: setting a parameter from a `Color` passes its sRGB values as they are in a viewport in sRGB space (the default, 2.5) and converts them to linear in a viewport with `linearBlending`; setting it from raw floats is never converted. The texture color space comes from the texture format. So no `source_color` hint is needed
- The built-in default shaders define their own parameter names (like `mainTexture` and `color`) as a plain naming convention. Model loaders (glTF, later) would have to map their material data onto the names a shader exposes
- Possible later: a per-object override on top of a shared material (Godot instance uniforms, Unity property blocks)

### 5.7 Reuse and built-in functions
- A shader can define `public static` functions that other shaders call: `Colors.gammaCorrect(color)`. Both `public` and `static` are required

Compiler built-ins, each valid only in the stages that allow it. Names follow the existing Dflat math names, which already mostly match GLSL; the few differences are mapped by the compiler. `g` = `r32` or vector (per component).
```
trig:      radians(g) degrees(g) sin cos tan asin acos atan(g) atan(y, x)
           sinh cosh tanh asinh acosh atanh
exp:       pow(g, g) exp exp2 log log2 sqrt inversesqrt
common:    abs sign floor ceil trunc round roundEven fract
           mod(g, g|r32) modf min(g, g|r32) max(g, g|r32) clamp(g, lo, hi)
           mix(g, g, g|r32|bool) step(edge, g) smoothstep(lo, hi, g)
           fma(g, g, g) isnan isinf
geometry:  length distance(g, g) dot(g, g) cross(vec3, vec3) normalize
           faceforward(n, i, nref) reflect(i, n) refract(i, n, eta)
matrix:    matrixCompMult(m, m) outerProduct(v, v) transpose(m)
           determinant(m) inverse(m)
compare:   lessThan lessThanEqual greaterThan greaterThanEqual equal notEqual
           any(bvec) all(bvec) not(bvec)
integer:   bitCount findLSB findMSB bitfieldExtract bitfieldInsert
           bitfieldReverse uaddCarry usubBorrow umulExtended
texture:   texture textureLod textureGrad textureProj textureOffset
           texelFetch textureSize textureQueryLod textureGather
image:     imageLoad imageStore imageSize
derivs:    dFdx dFdy fwidth (+ Coarse / Fine variants)
atomics:   atomicAdd atomicMin atomicMax atomicAnd atomicOr atomicXor
           atomicExchange atomicCompSwap (also imageAtomicAdd...)
sync:      barrier memoryBarrier groupMemoryBarrier
```
Stage restrictions (GLSL rules): `dFdx dFdy fwidth` and `texture` (implicit detail level) in `fragment` only; `barrier memoryBarrier groupMemoryBarrier` in `compute` only.

### 5.8 Built-in variables and inputs
Fixed camelCase names, no prefix. The compiler recognizes them in the source and gfx binds them automatically; the material parameters stay separate.
```
vertex:    vertexIndex, instanceIndex
fragment:  fragCoord, frontFacing
compute:   globalId, localId, workGroupId, groupSize, groupCount   (each 3 numbers: x, y, z; groupSize from layout, groupCount from the call)
all:       time, modelMatrix, viewMatrix, projectionMatrix, viewportSize
           texture, uv, color (the node tint), vertex, normal (the attributes of a mesh)
```
- The inputs follow the names of Godot (in camelCase), so people can use their existing experience. The coordinate system is Vulkan's (Y down, Z forward) while Godot's 3D is Y up with -Z forward, so some names match but the values do not behave exactly the same in 3D
- Alternative (not chosen): a standard header prepended to every shader with fixed blocks (per frame and camera in set 0, the material in set 1, per node in push constants)

`time`:
- `time` is an `r64` on the CPU side and a 32-bit float in the shader (a 32-bit float has no more precision than that, and 64-bit float uniforms are not available on every GPU)
- It is derived from `Root.Time.clock()`, a `u64` monotonic counter with a resolution of 0.1 ns that never returns 0. Seconds are (ticks - ticks at context creation) / 10^10, so it starts at 0 and stays small
- Decided: it wraps like Godot's, but with simple math: the ticks are masked with 2^45 - 1, which wraps every 58.6 minutes (3518 s), then one multiply by 10^-10 gives seconds. A mask and a multiply, no division or modulo. The precision of a 32-bit float at that size is about 0.24 ms (the step between two values just before the wrap)
- Anything using `time` jumps at the wrap, unless it is periodic with a period that divides the wrap

```
// pseudo code
u64 ticks = (Root.Time.clock() - startTicks) & ((1 << 45) - 1)   // startTicks is taken when the context is created
r64 time = ticks * 0.0000000001
```

### 5.9 Sketches (as written by the user)
Shader with uniforms and one stage (as in the latest upload):
```
shader MyShader {
  public vec4 tint
  public r32 intensity

  fun vec4 fragment() { ... }
}
```
Same sketch, original wording:
```
shader MyShader {
  public vec4 tint
  public r32 intensity
  fragment() {
    ...
  }
}
```
All stages in one block:
```
shader MyShader {
  public type someuniformvar
  fun sharedstruct vertex(input) { ... }
  fun output fragment(sharedstruct) { ... }
}
```
Shared struct between vertex and fragment:
```
struct vin { ... }
struct vout { ... }
fun vout fragment(vin in) { // vertex not used
  ...
  return vout
}
```
Stage signatures; the fragment-only form is legit (vertex not used):
```
fun sharedstruct vertex(inputstruct)
fun outputstruct fragment(sharedstruct)

fun outstruct fragment(inputstruct)
```
CPU side:
```
material.tint = Vec4(1, 1.1, 2, 3.5)
```
Compute with a public field and group count (latest upload):
```
shader test {
  public sometype inputPar
  layout(x=3, y=4, z=1) // group size
  fun compute() {
    ... use inputPar ...
  }
}
test.inputPar = abc
test.compute(3, 2, 1) // groupcount
```
Compute with a public field and group count, original wording:
```
shader test {
  public sometype inputPar
  layout(x=3, y=4, z=1) // group size
  compute() {
    ... use inputPar ...
  }
}
test.inputPar = abc
test.compute(groupCount)
```
Compute on a buffer, original sketch:
```
public buffer<vec4>[1024]
layout(x=16, y=16, z=1)
fun vec4[] compute() {
  i32 pos = globalId * 4
  for i=0..4 {
    buffer[pos + i].r = buffer[pos + i].g
    buffer[pos + i].g = buffer[pos + i].b
  }
  return buffer
}
```
Used as `res = wait sh.compute(1, 1, 1)`.

### 5.10 Conflicts and open items
CONFLICTS: all eight resolved on 2026-12-12 (unknown-length arrays 5.4, group count and compute results 5.3, fragment parameter 5.2, type settings and scalar types 5.4, the buffer example and the built-ins groupSize / groupCount 5.3, 5.8). The sketches of 5.9 are kept as they were written

OPEN ITEMS:
- Built-in names that clash: the input `vertex` with the stage function `vertex`, the input `texture` with the function `texture`
- Where the parameter values live: on the holder for graphics (`Material<MyShader>`), on the shader object for compute (`test.inputPar = abc`)
- The common type for the holders: a `Mesh` holds a `Material`, a viewport is a `ShaderHolder`; with `Material<S>` and `ShaderHolder<S>` they need a non-generic base or a generic node and viewport
- Names of the runtime exceptions for a shader that does not match
- GPU buffers must be clearly defined (storage buffers vs textures used as data buffers)
- Layout of `<fixed>` structs in shader buffers: std140 vs std430 (check or specify)
- Alignment and padding on CPU and GPU (vectors, matrices, arrays, nested structs) must be fully specified
- Compute: synchronization between computes and draws
- Exact shader subset (types, control flow, what is forbidden)
- Integer interface field without `<flat>`: compile error or implicit flat
- Error reporting (compiler errors and glslc errors mapped to source lines)
- Default vertex output struct (gfx)
- Other stages (geometry, tessellation, ray tracing, mesh)

## 7. Text console
- Just an idea, not sure it is needed: when you just need a "shell window", maybe for low hardware that has only text modes
- It would live in Core and use the fonts

# Open items
- Init parameters (probably none)
- Color: named colors
- Transform cache choice (3.5): one pass per frame for now, TO REVISIT
- Shaders: see 5.10
- Threading: which tasks may call gfx, and where the OS messages are pumped
- Lifetime: shutdown; what a closed object gives on read (1.5)
- Threads: an object is used by the runnable that owns it; what happens when two runnables use objects of the same window
- The WebGPU backend: how it is selected and packaged inside the single library
- Text console (7)

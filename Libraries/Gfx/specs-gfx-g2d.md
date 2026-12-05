# GFX Library: 2D (gfx.g2d)
Part of the [GFX library](specs-gfx-library.md): [Core](specs-gfx-core.md) · [Input](specs-gfx-input.md) · **2D** · [3D](specs-gfx-g3d.md) · [UI](specs-gfx-ui.md)

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file.

The 2D viewport is `Viewport2D` ([2.4](specs-gfx-core.md#24-viewports)); its nodes implement `Node2D` ([3.1](specs-gfx-core.md#31-node-traits)).

- Sprites, multi sprites and labels are plain objects owned by the program ([1.5](specs-gfx-core.md#15-objects)): created by the viewport or by a parent node, written freely, gone from the screen when they end

- 2D units are logical pixels: the pixels of the base size of the window, the size given to `createWindow`. The resize mode of the window scales them to the screen ([2.2](specs-gfx-core.md#22-window))
- Colors: a 2D viewport blends in sRGB space by default, as the painting tools do; `linearBlending` on `Viewport2D` makes it blend in linear space ([2.5](specs-gfx-core.md#25-textures))

### 2.6 Canvas
Preliminary: a lot of items need to be specified better or completed.

- A canvas is a writable texture (a render texture of Vulkan) with a drawing API. Shapes are drawn into the canvas, which is then shown by a sprite
- The canvas draws items right away and does not allow to read from it. Every call is a GPU draw: the calls are recorded and run in order on the GPU, so the result is visible by the next frame
- Because of this there is no CPU copy to keep in sync. `point()` plays the role of `setPixel`, as it is a draw and not a CPU write
- Draw calls can be batched (not sure yet)
- The stroke is defined by a color and a width at least

```
public struct Stroke {
  Color color,
  r32 width = 1.0
  // possible later: cap (butt, round, square), join (miter, round, bevel), dash pattern
}

public class Canvas {
  public Stroke stroke                  // current stroke, used by the calls that stroke
  // Every call that strokes (strokeRect, strokeCircle, strokeEllipse, line, lineTo, bezierCurveTo,
  // quadraticCurveTo, arc, arcTo, strokePath) has an optional last parameter `Stroke stroke` that
  // overrides the canvas stroke for that call
  public Color clearColor               // used by clear()
  public r32 alpha                      // global alpha for all calls
  public u32 width { R: ... }
  public u32 height { R: ... }

  public fun clear()
  public fun clear(Color color)

  // Primitives
  public fun point(r32 x, r32 y, Color color)                       // setPixel
  public fun line(r32 x1, r32 y1, r32 x2, r32 y2)
  public fun fillRect(r32 x, r32 y, r32 width, r32 height, Color color)
  public fun strokeRect(r32 x, r32 y, r32 width, r32 height)
  public fun fillCircle(r32 x, r32 y, r32 radius, Color color)
  public fun strokeCircle(r32 x, r32 y, r32 radius)
  public fun fillEllipse(r32 x, r32 y, r32 radiusX, r32 radiusY, Color color)
  public fun strokeEllipse(r32 x, r32 y, r32 radiusX, r32 radiusY)

  // Paths
  public fun startPath()
  public fun closePath()                                            // used just when we need to fill a closed path
  public fun moveTo(r32 x, r32 y)
  public fun lineTo(r32 x, r32 y)
  public fun rect(r32 x, r32 y, r32 width, r32 height)              // adds a rectangle to the path
  public fun bezierCurveTo(r32 cp1x, r32 cp1y, r32 cp2x, r32 cp2y, r32 x, r32 y)
  public fun quadraticCurveTo(r32 cpx, r32 cpy, r32 x, r32 y)
  public fun arc(r32 x, r32 y, r32 radius, r32 startAngle, r32 endAngle, bool counterclockwise)
  public fun arcTo(r32 x1, r32 y1, r32 x2, r32 y2, r32 radius)
  public fun strokePath()                                           // strokes the current path
  public fun fill(Color color)

  // State and transform
  public fun pushState()                                            // saves stroke and transform
  public fun popState()
  public fun translate(r32 x, r32 y)
  public fun rotate(r32 angle)
  public fun scale(r32 x, r32 y)

  // Clipping
  public fun setClip(r32 x, r32 y, r32 width, r32 height)
  public fun clearClip()

  // Images and text
  public fun drawImage(Texture texture, r32 x, r32 y, r32 scale, r32 angle, r32 cx, r32 cy)
  public fun drawImage(Texture texture, r32 sourceX, r32 sourceY, r32 sourceWidth, r32 sourceHeight,
                       r32 x, r32 y, r32 scale, r32 angle, r32 cx, r32 cy)   // with the source box
  public fun text(string text, r32 x, r32 y, r32 width, r32 height, Font font)

  // The only way to read: a GPU to CPU readback (slow, waits for the GPU, the image needs the transfer-source usage)
  public fun arr<byte> data, u32 width, u32 height, PixelFormat format getTexture()
}
```
Details still to define:
- `text` with a box: wrapping, alignment, what happens on overflow (clip or spill); it needs a color as the font only provides the glyph shapes
- Alpha blending rules over what is already drawn
- Curves and arcs are flattened into line segments on the GPU. Filling a closed path needs triangulation: easy for convex shapes, concave ones need ear clipping or a stencil pass
- Y is down, so the direction of an arc is judged as seen on screen
- `getTexture()` returns the pixels with the size and the pixel format (named results); the rows are returned tightly packed (Vulkan readbacks can have padded rows)
- The `Canvas` class itself (the texture it wraps, ownership) is not defined yet

Earlier proposal (not needed with the write-only canvas, kept for reference): a CPU copy and a GPU copy of the texture with three states, `Cpu`, `Gpu` and `Both`; an action from the side that owns the latest data does nothing, from the other side it copies first:
- CPU read: `Both` or `Cpu` do nothing, `Gpu` copies down and becomes `Both`
- CPU write: ends in `Cpu` (copying down first if the state was `Gpu`)
- GPU read or draw: `Both` or `Gpu` do nothing, `Cpu` copies up and becomes `Both`
- GPU write (shape, blit): ends in `Gpu` (copying up first if the state was `Cpu`)

SVG:
- SVG is vector, so it needs a rasterizer. Vulkan has no vector path drawing
- SVG goes in a separate sub-library, loaded only when needed. It brings its own rasterizer and writes into a writable texture, or builds on the path API of the canvas, so gfx itself stays small
- A subset (shapes, paths, fills, strokes, gradients) is realistic; full SVG (CSS, filters, text, animation) is huge. Loading rasterizes once at a chosen size into a texture

### 3.2 Sprites
```
public class Sprite : Node2D {
  public Texture texture { W: ... }            // the texture it draws: kept alive on the native side while used (1.5)
}

public class SpriteSheet {                     // the images of a sprite: a texture and its frames, made by GfxCtx.loadSheet
  public readonly Texture texture              // owned by the sheet
  public readonly u32 frameCount
  public fun Rect frame(u32 i)                 // in pixels of the texture
}

public class MultiSprite : Node2D {            // shows one frame of its sheet
  public SpriteSheet sheet { W: ... }          // kept alive on the native side while used (1.5)
  public u32 frame
}
```
```
Sprite pacman = vp.addSprite(pacmanTex, pos: (400, 300))
pacman.pivot = (32, 32)
pacman.pos.x += 4                              // each write goes to the native sprite (1.5)

arr<Sprite>[maze.len] walls
for i = 0..maze.len {
  walls[i] = vp.addSprite(wallTex, pos: ((i % w) * 64, (i / w) * 64), scale: (8, 8))
}
```
- The fields come from `Node2D` (`pos`, `rotation`, `scale`, `pivot`, `zindex`, `tint`, `visible`) and are properties: a write is given to the native sprite at once, a read gives the value back
- Open: reading `texture` back (the program owns the texture objects, so the native side cannot give one back)
- Sprite is only the plain sprite: one texture. A sprite with several images is a `MultiSprite`, which shows one frame of a `SpriteSheet`; many MultiSprites can share one sheet
- `loadSheet(texture, frameWidth, frameHeight, spacing, margin)` cuts the texture in a grid: the frames are numbered left to right, then top to bottom; `margin` is the empty border around the texture, `spacing` the gap between frames. `loadSheet(texture, frames)` takes rectangles of any size and place
- A MultiSprite is as large as its frame, in pixels; a `frame` past the last draws nothing
- No animation here: the program sets `frame`
- A background is just a sprite, shapes are drawn in a canvas and shown by a sprite

### 3.3 2D Labels
```
public enum TextAlign { Left, Center, Right }

public class Label : Node2D {
  public string text
  public Font font { W: ... }                  // kept alive on the native side while used (1.5)
  public TextAlign align                       // Left
  public r32 width                             // 0: no wrapping
  public readonly (r32 width, r32 height) size   // the box of the text as it is laid out
}
```
- A label is its own Node2D; the color is the `tint`
- `pos` is the top-left of the box of the label; `\n` starts a new line; a character the font does not have is drawn as `?` (left out when the font has no `?`)
- With `width` above 0 the lines wrap: a line breaks at the last space that fits, and that space is not drawn; a word wider than `width` breaks between characters. With `width` 0 only `\n` breaks
- Each line is aligned inside `width`, or inside the widest line when `width` is 0
- `size` is in the units of the label, before `scale`: its width is `width` when set, otherwise the widest line; its height is the lines times ascent + descent, with the line gap between them. There is no height limit: the text grows downward
- Font size is defined by the font; `scale` can tweak it (scaling an atlas blurs or pixelates at large factors)
- Open: vertical alignment and a height limit (clip, or an ellipsis), kerning

### 3.6 Draw order (zindex)
- `zindex` is absolute: it is not relative to the parent, so a child can be drawn below its parent
- Equal values are resolved by tree order: a parent before its children, siblings in the order of the `children` list. The order is then fully defined: sort by `zindex` with a stable sort over a depth-first walk of the tree. The renderer cannot reorder equal values for batching

# Open items
- Canvas class and its parameters, the readback, batching
- Sprite sheets: a pivot per frame (trimmed atlases), frame names

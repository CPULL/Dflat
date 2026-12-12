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

public class MultiSprite : Node2D {            // shows one entry (a frame) of its atlas (core 2.6)
  public Atlas atlas { W: ... }                // kept alive on the native side while used (1.5)
  public u32 frame
  public fun bool frameNamed(string name)      // shows the entry with that name; false (frame unchanged): no entry has it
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
- Sprite is only the plain sprite: one texture. A sprite with several images is a `MultiSprite`, which shows one frame of an `Atlas` (core 2.6); many MultiSprites can share one atlas
- A MultiSprite is as large as the box of its frame, in pixels; `scale` resizes it. A `frame` past the last draws nothing
- The pivot of a MultiSprite is the pivot of its frame plus the `pivot` of the node (0, 0 by default): the frame gives the anchor of each image, the node can move it for all of them
- No animation here: the program sets `frame`
- A background is just a sprite, shapes are drawn in a canvas and shown by a sprite

### 3.3 2D Labels
```
public enum TextAlign { Left, Center, Right, Justify }
public enum TextAlignV { Top, Center, Bottom }

public class Label : Node2D {
  public string text
  public Font font { W: ... }                  // kept alive on the native side while used (1.5)
  public r32 fontSize                          // 0: the size of the font
  public r32 bold                              // 1: the weight of the font; 0.1 to 3
  public r32 width                             // 0: the widest line decides
  public r32 height                            // 0: the height the text needs
  public TextAlign align                       // Left
  public TextAlignV alignV                     // Top
  public readonly (r32 width, r32 height) size   // the box of the label
}
```
- A label is its own Node2D; the color is the `tint`. gfx.2d works without gfx.ui: when a label is part of the UI, the UI decides its size and how it is drawn
- `pos` is the top-left of the box of the label; `\n` starts a new line; a character the font does not have is drawn as `?` (left out when the font has no `?`)
- `fontSize` scales the glyphs by `fontSize` / the size of the font (0 keeps the size of the font); `scale` applies on top of it. The atlas of a font is an SDF (core 2.7): the characters stay sharp at any size
- `bold` (decided 2026-12-12) is the weight: `1` is the font as it is, below 1 thinner, above 1 heavier, from `0.1` to `3` (a value outside is taken to the nearest end). It is the level the shader cuts the distance of the SDF at; the advances of the characters do not change
- With `width` above 0 the lines wrap: a line breaks at the last space that fits, and that space is not drawn; a word wider than `width` breaks between characters. Each line is aligned inside `width`
- With `width` 0 only `\n` breaks a line: the widest line gives the width, and every line is aligned inside it
- `Justify` stretches the spaces of each line to fill the width; the last line, and a line that ends with `\n`, stay `Left`
- With `height` above 0 the block of lines is placed inside it by `alignV`. With `height` 0 the height is what the lines need (the lines times ascent + descent, with the line gap between them), and `alignV` changes nothing
- A text taller than `height` goes over it: nothing is clipped. With `alignV` `Center` or `Bottom` it goes over at both ends or at the top
- `size` is in the units of the label, before `scale`: (`width`, or the widest line; `height`, or the height of the lines)
- Kerning (core 2.7): the advance of a character is changed by `kerning` with the next character of the line

### 3.6 Draw order (zindex)
- `zindex` is absolute: it is not relative to the parent, so a child can be drawn below its parent
- Equal values are resolved by tree order: a parent before its children, siblings in the order of the `children` list. The order is then fully defined: sort by `zindex` with a stable sort over a depth-first walk of the tree. The renderer cannot reorder equal values for batching

# Open items
- Canvas class and its parameters, the readback, batching

# GFX Library: UI (gfx.ui) — Working Draft
V 0.0.3 2026-12-07
Part of the [GFX library](specs-gfx-library.md): [Core](specs-gfx-core.md) · [Input](specs-gfx-input.md) · [2D](specs-gfx-g2d.md) · [3D](specs-gfx-g3d.md) · **UI**

> **Document Status:** Preliminary working draft merging the prior `specs-gfx-ui.md` draft and the `2026-12-07` discussion notes. **All items are under discussion and nothing is finalized.**
>
> Status tags used below:
> - **`[Settled]`**
> - **`[Leaning]`** — Preliminary preference; not settled.
> - **`[Open]`** — Undecided / multiple options on the table.

Section numbers are those of the whole library: a reference such as `(3.5)` is the same section in every file.

The UI viewport is `ViewportUI` ([2.4](specs-gfx-core.md#24-viewports)); its nodes implement `NodeUI` / `UINode` ([3.1](specs-gfx-core.md#31-node-traits) — *naming alignment pending, see 6.3*).

---

## 6. UI

The UI system is based on a DOM-like tree of nodes. A UI consists of nodes, styles, events, and optional reusable components/widgets.

The DOM can be represented as text markup, compiled into runtime nodes, and serialized back to text.

---

### 6.1 General Concepts, Layers & Dependencies

#### General concepts
- The coordinate origin is the top-left corner of the screen `(0, 0)`.
- The UI is represented as a tree of nodes.
- Nodes can contain children, receive styles, receive events, and be rendered.
- Appearance is controlled through styles; interaction is controlled through events.  Callbacks are an option `[open]`
- Rendered as a regular framebuffer / 2D pass overlapped with other viewports.
- Future support for style animations or tweens may be added.

#### Layer stack & dependencies
```text
gfx.core    windows, screens, viewports, textures, fonts
gfx.input   keys, mouse
gfx.2d      sprites, labels, canvas
gfx.ui      node tree (layout, text, image, input, slider, widgets), style, markup, events
```

- **Built on `gfx.2d`:** `gfx.2d` is a prerequisite of `gfx.ui`. Labels, textures, and quads are not reimplemented directly on `gfx.core`.
- **Separate node trait:** `NodeUI` is a trait of its own, **not** `Node2D`; its coordinates and size come solely from the UI tree and style system.
- **Native base layers:** `gfx.core` and `gfx.2d` are implemented natively.
- **Multitasking dependency:** `gfx.input` provides keys and mouse and is based on multitasking, so `gfx.ui` depends on multitasking through it. Except for the close signal, all window events and the Event registry use multitasking.
- **Required additions in other layers:**
  - `gfx.core`: We need a "find font by name" method.
  - `gfx.2d`: Possibly add a Signed Distance Field (SDF) font mode.

---

### 6.2 Nodes & Categories

#### Node categories
Nodes are divided into three categories:
- **Layout**: Containers that arrange items inside them.
- **Control**: Leaf/interactive elements (text/label, image, input, slider, etc.).
- **Comment**: Exist in the DOM/markup description only; ignored during rendering and interaction.

```text
enum UINodeType {
    Layout,
    Control,
    Comment
}
```

#### Layout nodes
- Only **one** layout node type exists; its layout behavior is controlled entirely by its style.  `[Leaning]`
- With no style, a layout node only groups children and passes inheritable styles; its size is the bounding box of its children, all placed at the origin.
- Previous draft name: `d`. Recent notes refer to `Layout` (and short aliases such as `Grid columns:3` are `[Leaning]`).
- **Centering example:** A layout node sized 100% of the screen with `ContentAlignH: Center` and `ContentAlignV: Center` places a child at `(container size - child size) / 2`. Both container alignment and child self-placement exist; container alignment is the focus.
- `[Open]` With multiple children in `ContentMode.None`, should alignment center each child individually or the group as a whole?

#### Base controls & widgets `[Leaning]`
- **Base control types discussed so far:** `layout`, `text` (`Text` vs `Label` naming `[Open]`), `image`, `input`, `slider`.
  - Earlier candidate list also included: `checkbox`, `radio`, `dropdown`, `list`, `progress` `[Leaning]`.
- **Native controls vs. widgets `[Leaning]`:**
  - `input` requires substantial custom logic; `slider` is too complex for a pure widget; `radio` requires group coordination—so widgets are classes rather than pure node compositions.
  - Leaning toward native types only for what composition cannot express.
- **Widgets & registry `[Settled]`:**
  - A widget is a class inheriting from `NodeUI` trait that constructs its own sub-nodes and exposes properties and logic, paired with a `UIWidget` trait to register in a registry and expose handled events (needed because there is no reflection).
  - `gfx.ui` maintains a widget registry; widgets register when the library loads so built-in controls and user packages follow the same path.

Sketch of a widget class (`[Leaning]`):
```text
class ListView : NodeUI {
  unrestricted const string namespace = "my.namspace.ListView"
  // constructor for definition of the subnodes
  // all render and style methods come from NodeUI
  fun <something> getEvents() // to get the names and types of the handled events, like focus, over, click, drag, etc.
  fun <something> getProperties() // to get the names and types of the custom properties
  fun <something> setProperty(string name, T value) // to set a value for a custom property in markup
  unrestricted &string title
  unrestricted readonly u32 numLines
  unrestricted my.namespace.ListView.Mode viewMode
}
```
- `[Open]` How a property change marks the node dirty, probably using a method from the UIWidget trait that has one executeBefore part that will make the node dirty

---

### 6.3 Runtime Structure & Update Loop

#### Runtime node sketch `[Previous Draft — needs update for computed styles, boxes, and NodeUI]`
```text
trait UINode {
   %UINode parent
   vec<UINode> children
   UINodeType type
   %UIStyle style
   public fun replaceDOM(string dom) { ... }
   public string getDOM() { ... }
}
class UILayout : UINode {
}
class UIText : UINode {
  string text
}
```
- `[Open]` Should `replaceDOM` / `createDOM` replace or append, and should `getDOM` serialize styles? `[Previous Draft]`
- `[Leaning]` Every node exposes the four box metrics (`canvasbox`, `marginbox`, `borderbox`, `contentbox`) as readable properties in screen coordinates (see 6.5).
- `[Leaning]` A node holds an `hmap` of local style overrides, links to style(s), and a collapsed computed `hmap` (see 6.4).

- **Node state bitfield `[Leaning]`:** Interactive state lives on `NodeUI` as a bitfield (not in `StyleProperty`). When `Disabled` is set, interactive events are ignored by `gfx.ui`.

```text
flags UIState { // bitfield on NodeUI (0 = normal/enabled idle)
    Disabled,
    Hovered,
    Pressed,
    Focused,
    Active
}
```

#### Update cycle `[Leaning]`
Only what changed is recomputed, and only when the context update is called. A second update with no changes performs no work.

Update order:
1. **Collapse styles** of dirty nodes (parents before children).
2. **Pass 1 — Measure (constraints down, sizes up):**
   - **Down:** Each container resolves its own known bounds (`Pixels`, `ScreenPercent`, `CharSize`, or its resolved `AvailableSpacePercent`) and passes its available `contentbox` space down as constraints (or `unbounded` on an auto-sized axis).
   - **Sub-pass 2a (non-`AvailableSpace` children):** Measure fixed, `ScreenPercent`, `CharSize`, and auto-sized children first (wrapping text against the incoming width constraint if needed) to obtain `usedSpace` (their `marginbox` sizes + gaps).
   - **Sub-pass 2b (`AvailableSpacePercent` children):** Compute `unusedSpace = max(0, parentAvailable - usedSpace)` and pass it as a shared pool to all `AvailableSpacePercent` children. *(If the parent is auto-sized/unbounded on that axis, `AvailableSpacePercent` falls back to `0` / intrinsic size, reported in dev mode and silent in run mode.)*
   - **Up:** Each node resolves `OwnSizePercent` (once its own referenced width/height is known), applies `Min/Max` constraints and `KeepAspect`, and returns its resolved `marginbox` size to its parent.
3. **Pass 2 — Placement (top-down):** Compute final positions (`ContentAlignH/V`, `Gap`, `Placement`) and screen-space coordinates for `contentbox`, `borderbox`, `marginbox`, and `canvasbox`.
4. **Draw into the 2D stack:** `gfx.2d` does not touch the framebuffer until update ("all is stacked and rendered when the update is called").



**Dirtiness & invalidation `[Leaning]`:**
- A **style change** marks only the nodes referencing it, via weak references stored by the `UIStyle` (avoiding a full DOM scan).
- A **tree change** marks the affected subtree.
- A **window resize** marks layout dirty.
- **Granularity:** Visual-only changes (e.g., `Color`) trigger a **repaint only**; font, size, box, and layout properties trigger **full layout passes + repaint**.

**Minimal example (values ignored) `[Leaning]`:**
- A single `Text` node with no style in a window:
  1. Marked dirty; defaults fill its computed style.
  2. Text is measured via font metrics (effective size = requested size / font's native size, applied as 2D scale).
  3. Node is placed at `(0, 0)` with its content size.
  4. A 2D label is drawn.
  - If no font is available, nothing is measured or drawn (reported in dev mode, silent in run mode).

---

### 6.4 Styles & Style Resolution

#### Style objects & compiled representation `[Previous Draft + Leaning]`
- Styles are cascading and compiled. Human-readable definitions are compact; compiled code representations have all properties split into `hmap<StyleProperty, UIStyleValue>`.
- A `UIStyle` keeps weak references to nodes using it so style edits invalidate only affected nodes.

Previous sketch (`[Previous Draft]`):
```text
class UIStyle {
    %UIStyle parent
    vec<UIStyle> children
    public hmap<StyleProperty, UIStyleValue> definition
    hmap<StyleProperty, UIStyleValue> compiled
}

Generic UIStyleValue {
    string, i32, r32, bool, Color,
    Unit,
    Placement, BorderStyle, BackgroundImageMode, ContentAlignH, ContentAlignV,
    TextAlign, TextWrap, ContentMode, ContentFillDirection, Overflow,
    Visibility, Cursor
}
```

Compact-to-compiled concept example (`[Open]`):
```text
center: {
  position: hcenter, vcenter
  font: roboto, 1/25 height
  color: blue
}
=>
UIStyle center = UIStyle([
  StyleProperty.PositionH: UIPosition.center,
  StyleProperty.PositionV: UIPosition.center,
  StyleProperty.FontFace: "roboto",
  StyleProperty.FontSize: 0.04,
  StyleProperty.FontSizeUnit: UIUnit.HeightPercent,
  StyleProperty.Color: Colors.blue
])
```

#### Computed style & resolution order `[Leaning]`
Every node gets a fully computed style (with defaults for any unspecified property); rendering reads **only** from the computed style.

- **Multiple styles per node `[Leaning]`:** A node can reference multiple styles; **last wins**. (`vector` vs `list` is `[Open]`, `vector` preferred.)
- **`None` values `[Leaning]`:** Some properties can accept a `None` value; the exact set is TBD.
- **Collapse order (weakest to strongest) `[Leaning]`:**
  1. System **defaults**
  2. **Inherited** values from parent node (inheritable properties only)
  3. **Linked styles** (each collapsing its own style parent chain; in order, last style wins)
  4. Node **local overrides**

- **Two inheritances `[Leaning]`:**
  - Along the **style parent chain**: all properties merge.
  - Along the **node tree**: only **inheritable properties** pass down (`FontFace`, `FontSize`, `Bold`, `Italic`, `Color`, `TextAlign`, `LineHeight`, font outline properties, `TextWrap`, `Cursor`). Box-paint properties (`Background*`, `Border*`, `Shadow*`, `Opacity`) do **not** inherit down the node tree.
- **Independent canvases & provenance `[Leaning]`:** Each painted node renders to its own quad/sprite stacked in `gfx.2d`, so changing a parent's background/border only redraws the parent's canvas, and changing a child only redraws that child. Each computed value also records its source (`local`, `style`, `inherited`, `default`) so that when an inheritable property changes on a parent, children whose value came from `local` or `style` skip re-measuring and repainting.

- **Proposed inheritable property set `[Leaning]`:**
  `FontFace`, `FontSize`, `Bold`, `Italic`, `Color`, `TextAlign`, `LineHeight`, font outline properties, `TextWrap`, `Cursor`.
- **State-dependent style properties `[Leaning]`:** `UIStyle` defines base properties for the normal state plus optional per-state property overrides (e.g., keyed by `UIState`, or `(StyleProperty, UIState)`). During **Step 1 (Collapse styles)**, matching state overrides from the node's `UIState` bitfield are applied on top of each linked style's base properties using a fixed precedence order (e.g., `Disabled > Pressed > Hovered > Focused > Active`). State changes mark only the affected node dirty.

---

### 6.5 Box Model & Drawing

#### Box model `[Settled]`
`gfx.ui` uses **CSS border-box** + **box-shadow** semantics:
- **`Width` and `Height`** include **content + padding + border**, and **exclude margin**.
- **Shadows** are painted inside the margin area, add nothing to layout size, and are ignored by placement.
- **Example:** `Margin: 10`, `Border: 2`, `Padding: 5`, `Width: 299` -> content width = `299 - 2×2 - 2×5 = 285`; canvas width = `299 + 2×10 = 319`.

#### Box metrics `[Settled]`
Four boxes are exposed on every node as readable properties computed during layout, in **screen coordinates** (relative coordinates are obtained by subtracting the parent's):
1. **`canvasbox`** — Includes margins and shadows (drawing surface bounds).
2. **`marginbox`** — Outer layout bounds (what the parent layout uses for placement).
3. **`borderbox`** — `Width` and `Height` (includes border, padding, content).
4. **`contentbox`** — Inner area inside border and padding.

#### Conditional canvas & drawing `[Leaning]`
- Style and node type determine what is drawn (borders only if defined, text only if text exists; layout vs. control split may apply).
- **Zero-cost plain containers:** A node with nothing to paint (no background, border, or shadow) allocates **no canvas** (no texture memory).
- When a canvas exists, it expands if needed to accommodate shadows and is redrawn only when its size or visual style is dirty.
- `[Open]` Should text render inside the node's canvas or as a separate `gfx.2d` label?

---

### 6.6 Text & Fonts

- **Core text properties:** `FontFace`, `FontSize`, `Bold`, `Italic`, `Color` (plus outline, alignment, line height, wrapping, ellipsis in 6.7).
- **Calculated Bold & Italic `[Leaning]`:** Bold and Italic are computed transformations, not separate font variants:
  - `Bold`: `1.0` = normal, `0.1` = thinner, `2.0` = heavy bold.
  - `Italic`: `0` = default font slant, `1` = 45° forward skew, `-1` = -45° backward skew.
- **Font loading & fallback `[Leaning]`:**
  - Fonts load from disk or network; OS defaults depend on the OS; custom fonts are specified by path.
  - The default fallback font is embedded directly in the library (a free font with full credits).
- **Width-relative font size `[Leaning]`:** A text node with an explicit width can express `FontSize` as a percentage of its own width (`OwnSizePercent`).
- **Font atlas strategy `[Open]`:**
  - Options: (a) rasterize TTF per used size, (b) rasterize once at a large size and scale, or (c) **Signed Distance Field (SDF)** atlas (single atlas sharp at any scale, with bold and outline as shader thresholds—could live directly in `gfx.2d`).
	-  `[Leaning]` use a **Signed Distance Field**

---

### 6.7 Style Properties & Enums

> **Status `[Previous Draft / Open]`:** The property table and enums below come from the previous draft and predate some 2026-12-07 updates (such as `None` defaults/values, `ContentMode.None`, and `Enabled` state separation). All property names, units, and types remain under review.

#### Units
All unit properties share the `Unit` enum:
- **`ScreenPercent`**: Percentage of the window's width or height.
- **`AvailableSpacePercent`**: Percentage of the immediate parent container's unused `contentbox` space (`parentAvailable - usedSpace - gaps`), shared from the same remaining pool among siblings on that axis.
- **`Pixels`**: Exact size in pixels.
- **`OwnSizePercent`**: Percentage of the node's own defined width or height (e.g., `FontSize` relative to an explicit `Width`). If the referenced dimension is auto-sized, reported in dev mode and ignored in run mode.
- **`CharSize`**: Size of a default character (similar to `em` in CSS).



| Group | Property | Type | Applies to |
|---|---|---|---|
| **Size / Position** | `Width` / `WidthUnit` | number / unit | both |
| | `Height` / `HeightUnit` | number / unit | both |
| | `MinWidth`, `MaxWidth`, `MinHeight`, `MaxHeight` | number | both |
| | `Placement` | `Normal` / `AbsoluteScreen` / `AbsolutePage` `[Open]` / `Sticky` `[Open]` | both |
| | `Left` / `LeftUnit` | number / unit | both |
| | `Right` / `RightUnit` | number / unit | both |
| | `Top` / `TopUnit` | number / unit | both |
| | `Bottom` / `BottomUnit` | number / unit | both |
| | `KeepAspect` | bool | both |
| | `Scale` | number | both |
| | `Rotation` | number (degrees) | control |
| | `RotationOffsetX` / `RotationOffsetXUnit` | number / unit | control |
| | `RotationOffsetY` / `RotationOffsetYUnit` | number / unit | control |
| **Padding** | `Padding` / `PaddingUnit` | number / unit | both |
| | `PaddingLeft` / `PaddingLeftUnit` | number / unit | both |
| | `PaddingRight` / `PaddingRightUnit` | number / unit | both |
| | `PaddingTop` / `PaddingTopUnit` | number / unit | both |
| | `PaddingBottom` / `PaddingBottomUnit` | number / unit | both |
| **Margin** | `Margin` / `MarginUnit` | number / unit | both |
| | `MarginLeft` / `MarginLeftUnit` | number / unit | both |
| | `MarginRight` / `MarginRightUnit` | number / unit | both |
| | `MarginTop` / `MarginTopUnit` | number / unit | both |
| | `MarginBottom` / `MarginBottomUnit` | number / unit | both |
| **Border** | `BorderColor`, `BorderSize`, `BorderSizeUnit`, `BorderStyle` | color / number / unit / enum | both |
| | `BorderTop{Color,Size,SizeUnit,Style}` | same as above | both |
| | `BorderRight{Color,Size,SizeUnit,Style}` | same as above | both |
| | `BorderBottom{Color,Size,SizeUnit,Style}` | same as above | both |
| | `BorderLeft{Color,Size,SizeUnit,Style}` | same as above | both |
| | `CornerRadius` / `CornerRadiusUnit` | number / unit | both |
| | `CornerRadiusTopLeft`, `TopRight`, `BottomRight`, `BottomLeft` | number | both |
| **Background** | `BackgroundColor` | color | both |
| | `BackgroundImage` | int | both |
| | `BackgroundImageMode` | `None` / `Tiled` / `Stretch` / `ScaleFitHeight` / `ScaleFitWidth` / `ScaleToFit` / `ScaleToFill` | both |
| | `ShadowColor` | color | both |
| | `ShadowOpacity` | number (0–1) | both |
| | `ShadowXOffset` / `ShadowXOffsetUnit` | number / unit | both |
| | `ShadowYOffset` / `ShadowYOffsetUnit` | number / unit | both |
| | `ShadowHSize` / `ShadowHSizeUnit` | number / unit | both |
| | `ShadowVSize` / `ShadowVSizeUnit` | number / unit | both |
| **Content** | `ContentAlignH` | `Left` / `Center` / `Right` / `Distributed` | both |
| | `ContentAlignV` | `Top` / `Center` / `Bottom` / `Distributed` | both |
| | `Opacity` | number (0–1) | both |
| **Text** | `FontFace` | int | control |
| | `FontSize` / `FontSizeUnit` | float / unit | control |
| | `Color` | color | control |
| | `TextAlign` | `Left` / `Center` / `Right` / `Justify` | control |
| | `LineHeight` | number | control |
| | `Bold` | float | control |
| | `Italic` | float | control |
| | `FontOutlineSize`, `FontOutlineColor` | float / color | control |
| | `FontOutlineOffsetX` / `FontOutlineOffsetXUnit` | float / unit | control |
| | `FontOutlineOffsetY` / `FontOutlineOffsetYUnit` | float / unit | control |
| | `TextWrap` | `SingleLine` / `WrapWords` / `BreakWords` | control |
| | `TextEllipsis` | string (e.g. `"…"`) | control |
| **Children Layout** | `ContentMode` | `Linear` / `Grid` / `Flex` *(+ `None` proposed)* | layout |
| | `ContentFillDirection` | `TL` / `LT` / `BL` / `LB` / `TR` / `RT` / `BR` / `RB` / `R2L` / `L2R` / `T2B` / `B2T` | layout |
| | `MaxContentsPerLine` | int (`Linear` / `Grid` / `Flex`) | layout |
| | `Gap` / `GapUnit` | number / unit | layout |
| | `GapH` / `GapHUnit`, `GapV` / `GapVUnit` | number / unit | layout |
| **Overflow** | `Overflow` | `Visible` / `Hidden` / `WhenNeeded` `[Open]` | layout |
| **Misc** | `Visibility` | `Visible` / `None` / `Ghosted` *(Ghosted reserves space, not rendered)* | both |
| | `ZOrder` | int | both |
| | `Cursor` | `Normal` / `Pointer` / `Text` | control |

#### Enums `[Leaning]`
```text
enum StyleProperty {
    Width, WidthUnit,
    Height, HeightUnit,
    MinWidth, MaxWidth, MinHeight, MaxHeight,
    Placement,
    Left, LeftUnit, Right, RightUnit, Top, TopUnit, Bottom, BottomUnit,
    KeepAspect, Scale,
    Rotation, RotationOffsetX, RotationOffsetXUnit, RotationOffsetY, RotationOffsetYUnit,
    Padding, PaddingUnit,
    PaddingLeft, PaddingLeftUnit, PaddingRight, PaddingRightUnit,
    PaddingTop, PaddingTopUnit, PaddingBottom, PaddingBottomUnit,
    Margin, MarginUnit,
    MarginLeft, MarginLeftUnit, MarginRight, MarginRightUnit,
    MarginTop, MarginTopUnit, MarginBottom, MarginBottomUnit,
    BorderColor, BorderSize, BorderSizeUnit, BorderStyle,
    BorderTopColor, BorderTopSize, BorderTopSizeUnit, BorderTopStyle,
    BorderRightColor, BorderRightSize, BorderRightSizeUnit, BorderRightStyle,
    BorderBottomColor, BorderBottomSize, BorderBottomSizeUnit, BorderBottomStyle,
    BorderLeftColor, BorderLeftSize, BorderLeftSizeUnit, BorderLeftStyle,
    CornerRadius, CornerRadiusUnit,
    CornerRadiusTopLeft, CornerRadiusTopRight, CornerRadiusBottomRight, CornerRadiusBottomLeft,
    BackgroundColor, BackgroundImage, BackgroundImageMode,
    ShadowColor, ShadowOpacity,
    ShadowXOffset, ShadowXOffsetUnit, ShadowYOffset, ShadowYOffsetUnit,
    ShadowHSize, ShadowHSizeUnit, ShadowVSize, ShadowVSizeUnit,
    ContentAlignH, ContentAlignV,
    Opacity,
    FontFace, FontSize, FontSizeUnit, Color, TextAlign, LineHeight,
    Bold, Italic,
    FontOutlineSize, FontOutlineColor,
    FontOutlineOffsetX, FontOutlineOffsetY, FontOutlineOffsetXUnit, FontOutlineOffsetYUnit,
    TextWrap, TextEllipsis,
    ContentMode, ContentFillDirection, MaxContentsPerLine,
    Gap, GapUnit, GapH, GapHUnit, GapV, GapVUnit,
    Overflow, Visibility, ZOrder, Cursor
}

enum Unit { ScreenPercent, AvailableSpacePercent, Pixels, OwnSizePercent, CharSize }
enum Placement { Normal, AbsoluteScreen, AbsolutePage, Sticky }
enum BorderStyle { None, Solid, Dashed, Dotted }
enum BackgroundImageMode { None, Tiled, Stretch, ScaleFitHeight, ScaleFitWidth, ScaleToFit, ScaleToFill }
enum ContentAlignH { Left, Center, Right, Distributed }
enum ContentAlignV { Top, Center, Bottom, Distributed }
enum TextAlign { Left, Center, Right, Justify }
enum TextWrap { SingleLine, WrapWords, BreakWords }
enum ContentMode { Linear, Grid, Flex } // + None under discussion
enum ContentFillDirection { TL, LT, BL, LB, TR, RT, BR, RB, R2L, L2R, T2B, B2T }
enum Overflow { Visible, Hidden, WhenNeeded }
enum Visibility { Visible, None, Ghosted }
enum Cursor { Normal, Pointer, Text }
```

---

### 6.8 Events & Threading

- **Multitasking model & bubbling `[Leaning]`:**
  - Events follow the multitasking event model, with **programmatic bubbling**.
  - **Proposed flow:** `gfx.ui` registers once for raw `gfx.input` events. During update, it hit-tests the topmost node under the pointer (`ZOrder`, then tree order) and invokes handlers from that node up to the root; each handler can stop propagation so dispatch order reflects the tree rather than registration order.
- **UI thread & cross-thread updates `[Leaning]`:**
  - Event handlers run on the UI thread, queued and applied during update.
  - Writes from other threads are posted to the same queue rather than raising an ownership error.
- **Open:** Return path from tasks / async handlers ("I have to think about it").

---

### 6.9 Markup Syntax `[All Preliminary / Open]`

**General requirements & constraints:**
- Markup represents a tree of nodes with a type, properties, and child nodes; the compiler requires a runtime registry of node/widget types.
- Explicit open and close delimiters for subnodes are required (not Flutter-style), and delimiters must be easy to type on international keyboards.
- Multiple styles on a node use a comma-separated list, **last wins**.
- **Open design choices:**
  - Separate style/code-behind (WPF-style) vs. embedded (HTML-style).
  - Declaring event bindings in markup vs. attaching exclusively in code ("adding later means changing philosophy").
  - Inline style overrides: separate style list vs. flat properties in the node header.
  - Escaping rules for text content (e.g. `label.style { "text with }" }`, `text with \}`, `<label>text with \< and \></label>`).

#### Recent syntax proposals (2026-12-07, in chronological order)
1. **Dash list with indentation:**
```text
Layout style:aaa
- Grid columns: 3
  - label style:bbb text:"Name: "
  - input placeholder:"type your name"
  - button
    -img src:submittexture style:I
    -label text:"Submit"
```
2. **`<` node start with `{}` children** (optional closing; `<>` / `<` alone felt awkward).
3. **`*` node start + `[]` children `[Leaning]`** (also works on a single line):
```text
*Layout style:aaa [
  *Grid columns:3 [
    *label style:bbb text:"Name: "
    *input placeholder:"type your name"
    *button [
      *img src:submittexture style:I
      *label text:"Submit"
    ]
  ]
]

*<nodeOrWidgetType, optional namespace> [<prop>:<value> ...] [style:<list of styles>] [<styleProperty>:<value> ...] [{ <children> }]
 // comment -> will map to UIComment node
 /* comment */ -> will map to UIComment node
 Quotes are used in case value have reserved characters.
 values with units can be written as vale followed with the short form of the unit
```

#### Earlier syntax candidates
- **Braces style** (preferred in earlier notes, pending lexer check):
```text
d.main {
  d.sidebar { .. }
  d.center {
    d.topbar,fixed { label { "TopBar" } button.rightmost { "Exit" } }
    label.centerPos { "Hello" }
    button.bottomright { "Click me!" }
  }
}
```
- **XAML style**:
```xml
<d main>
  <d sidebar/>
  <d center>
    <label centerPos>Hello</label>
    <button bottomright>Click me!</button>
  </d>
</d>
```

---

### 6.10 Open Questions & Assumptions to Confirm

#### Assumptions from 2026-12-07 to confirm
1. Centered positions rounded down to whole pixels. False, we use virtual pixels. Rounding down is pointless.
2. `Bold` does not change letter advances.
3. `Italic` is implemented purely as a skew factor. False, if a fontface is already in italic then the italic:0 will still show italic
4. `OwnSizePercent` applied to an auto-sized dimension is reported in dev mode and ignored in run mode.
5. Missing font behavior: fall back to embedded font  `[Settled]`

#### Remaining open points
- **Naming:** `Text` vs. `Label`; `Layout` vs. `d` / shorthand aliases like `Grid`.
- **Markup:** Final syntax (`* ... []` vs. braces vs. XAML), lexer compatibility, inline style overrides, event binding in markup vs. code, escaping rules.
- **Styles:** `vector` vs. `list` for multiple styles on a node; full list of properties accepting `None`; reconcile `Min/Max` units (currently unitless in table).
- **Layout & rendering:** In `ContentMode.None` with multiple children, center each child or the group? Render text inside the node's canvas or as a separate `gfx.2d` label? Font atlas strategy (per-size vs. scaled vs. SDF in `gfx.2d`).
- **Widgets & DOM:** How markup sets widget properties and marks nodes dirty; `createDOM`/`replaceDOM` replace vs. add; whether `getDOM` outputs styles.
- **Events:** Return path from multitasking event tasks; exact hit-testing and interaction detection details.
- **Earlier note (`ViewportUI`):** Check `ViewportUI` specification in `specs-gfx-core.md`.
- **Scrolling & Overflow:** Not yet designed. Scroll behavior (`Overflow: WhenNeeded`, `Placement: AbsolutePage / Sticky`, scroll offsets, scrollbar rendering, and `gfx.2d` clipping) needs to be specified; until then, `Pass 2` only assumes `Normal` and `AbsoluteScreen` placement.

---

### 6. Appendix A: 60-node page, braces
```js
d.main {
  d.topbar,fixed {
    label.logo { "MyApp" }
    d.searchbox {
      input.wide { placeholder: "Search..." }
      button { "Search", onclick: doSearch }
    }
    d.spacer { }
    button.iconOnly { icon: "bell", onclick: showNotifications }
    image.avatar { source: "me.png" }
    button { "Exit", onclick: doExit }
  }
  d.body,row {
    d.sidebar,column {
      label.sectionTitle { "Menu" }
      button.navItem,active { "Dashboard" }
      button.navItem { "Orders" }
      button.navItem { "Customers" }
      button.navItem { "Reports" }
      d.divider { }
      label.sectionTitle { "Settings" }
      button.navItem { "Profile" }
      button.navItem { "Security" }
    }
    d.content,column,scroll {
      d.header,row {
        label.pageTitle { "Dashboard" }
        d.spacer { }
        dropdown { items: periods, onchange: changePeriod }
        button.primary { "Export", onclick: doExport }
      }
      d.cards,row {
        d.card {
          label.cardTitle { "Revenue" }
          label.bigNumber { "12,400" }
          progress { value: 0.8 }
        }
        d.card {
          label.cardTitle { "Orders" }
          label.bigNumber { "312" }
          progress { value: 0.5 }
        }
        d.card {
          label.cardTitle { "Customers" }
          label.bigNumber { "89" }
          progress { value: 0.3 }
        }
      }
      d.panel {
        label.panelTitle { "Recent orders" }
        list.zebra {
          d.listRow,row {
            label { "Order #1001" }
            label.muted { "Paid" }
            button.small { "Open", onclick: openOrder }
          }
          d.listRow,row {
            label { "Order #1002" }
            label.muted { "Pending" }
            button.small { "Open", onclick: openOrder }
          }
        }
      }
      d.form,column {
        label.sectionTitle { "Quick settings" }
        input.wide { placeholder: "Display name", bind: displayName }
        checkbox { "Email notifications", bind: notifyByEmail }
        radio { "Dark theme", group: theme }
        slider { min: 0, max: 100, bind: volume }
        d.actions,row,rightAligned {
          button { "Cancel", onclick: doCancel }
          button.primary { "Save", onclick: doSave }
        }
      }
    }
  }
}
```

### 6. Appendix B: 60-node page, XAML style
```xml
<d main>
  <d topbar fixed>
    <label logo>MyApp</label>
    <d searchbox>
      <input wide placeholder="Search..."/>
      <button onclick="doSearch">Search</button>
    </d>
    <d spacer/>
    <button iconOnly icon="bell" onclick="showNotifications"/>
    <image avatar source="me.png"/>
    <button onclick="doExit">Exit</button>
  </d>
  <d body row>
    <d sidebar column>
      <label sectionTitle>Menu</label>
      <button navItem active>Dashboard</button>
      <button navItem>Orders</button>
      <button navItem>Customers</button>
      <button navItem>Reports</button>
      <d divider/>
      <label sectionTitle>Settings</label>
      <button navItem>Profile</button>
      <button navItem>Security</button>
    </d>
    <d content column scroll>
      <d header row>
        <label pageTitle>Dashboard</label>
        <d spacer/>
        <dropdown items="periods" onchange="changePeriod"/>
        <button primary onclick="doExport">Export</button>
      </d>
      <d cards row>
        <d card>
          <label cardTitle>Revenue</label>
          <label bigNumber>12,400</label>
          <progress value="0.8"/>
        </d>
        <d card>
          <label cardTitle>Orders</label>
          <label bigNumber>312</label>
          <progress value="0.5"/>
        </d>
        <d card>
          <label cardTitle>Customers</label>
          <label bigNumber>89</label>
          <progress value="0.3"/>
        </d>
      </d>
      <d panel>
        <label panelTitle>Recent orders</label>
        <list zebra>
          <d listRow row>
            <label>Order #1001</label>
            <label muted>Paid</label>
            <button small onclick="openOrder">Open</button>
          </d>
          <d listRow row>
            <label>Order #1002</label>
            <label muted>Pending</label>
            <button small onclick="openOrder">Open</button>
          </d>
        </list>
      </d>
      <d form column>
        <label sectionTitle>Quick settings</label>
        <input wide placeholder="Display name" bind="displayName"/>
        <checkbox bind="notifyByEmail">Email notifications</checkbox>
        <radio group="theme">Dark theme</radio>
        <slider min="0" max="100" bind="volume"/>
        <d actions row rightAligned>
          <button onclick="doCancel">Cancel</button>
          <button primary onclick="doSave">Save</button>
        </d>
      </d>
    </d>
  </d>
</d>
```

### 6. Appendix C: 60-node page, Star and Braces style
```css
*d style:main {
  *d style:topbar,fixed {
    *label style:logo text:"MyApp"
    *d style:searchbox {
      *input style:wide placeholder:"Search..."
      *button text:"Search" onclick:doSearch
    }
    *d style:spacer
    *button style:iconOnly icon:"bell" onclick:showNotifications
    *image style:avatar source:"me.png"
    *button text:"Exit" onclick:doExit
  }
  *d style:body,row {
    *d style:sidebar,column {
      *label style:sectionTitle text:"Menu"
      *button style:navItem,active text:"Dashboard"
      *button style:navItem text:"Orders"
      *button style:navItem text:"Customers"
      *button style:navItem text:"Reports"
      *d style:divider
      *label style:sectionTitle text:"Settings"
      *button style:navItem text:"Profile"
      *button style:navItem text:"Security"
    }
    *d style:content,column,scroll {
      *d style:header,row {
        *label style:pageTitle text:"Dashboard"
        *d style:spacer
        *dropdown items:periods onchange:changePeriod
        *button style:primary text:"Export" onclick:doExport
      }
      *d style:cards,row {
        *d style:card {
          *label style:cardTitle text:"Revenue"
          *label style:bigNumber text:"12,400"
          *progress value:0.8
        }
        *d style:card {
          *label style:cardTitle text:"Orders"
          *label style:bigNumber text:"312"
          *progress value:0.5
        }
        *d style:card {
          *label style:cardTitle text:"Customers"
          *label style:bigNumber text:"89"
          *progress value:0.3
        }
      }
      *d style:panel {
        *label style:panelTitle text:"Recent orders"
        *list style:zebra {
          *d style:listRow,row {
            *label text:"Order #1001"
            *label style:muted text:"Paid"
            *button style:small text:"Open" onclick:openOrder
          }
          *d style:listRow,row {
            *label text:"Order #1002"
            *label style:muted text:"Pending"
            *button style:small text:"Open" onclick:openOrder
          }
        }
      }
      *d style:form,column {
        *label style:sectionTitle text:"Quick settings"
        *input style:wide placeholder:"Display name" bind:displayName
        *checkbox text:"Email notifications" bind:notifyByEmail
        *radio text:"Dark theme" group:theme
        *slider min:0 max:100 bind:volume
        *d style:actions,row,rightAligned {
          *button text:"Cancel" onclick:doCancel
          *button style:primary text:"Save" onclick:doSave
        }
      }
    }
  }
}
```

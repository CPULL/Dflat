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
- Appearance is controlled through styles; interaction is controlled through events, given to the program as callbacks (and as `Event<T>` in the multitasking version, 6.8).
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
- **Written in Dflat `[Settled 2026-12-12]`:** `gfx.ui` follows the direction of `gfx.core` and `gfx.2d`: written in Dflat over the Vulkan and GLFW bindings, the C part kept minimal.
- **Multitasking `[Settled 2026-12-12]`:** `gfx.ui` does not need multitasking. `gfx.input` is checked at each frame without `Root.Tasks`; gfx is built in two versions (Dflat spec 15.8), and only the multitasking one has the action events (input 8.7) and the UI events as `Event<T>` (6.8).
- **Required additions in other layers:**
  - `gfx.core`: fonts by name `[Settled 2026-12-12]`: `loadFont(name, ...)`, `findFont(name)`, the embedded default font Roboto, `ctx.defaultFont` ([2.7](specs-gfx-core.md#27-fonts)).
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
- `[Settled 2026-12-12]` For the children placed one below the other (the only arrangement built so far, 6.9): across the stack (`ContentAlignH`) each child is aligned on its own in the width of the `contentbox`; along the stack (`ContentAlignV`) the children move as a group in its height, and `Distributed` shares the free height equally between the children (the first at the top, the last at the bottom; one child alone is centered). A group taller than the `contentbox` goes over it (at the bottom with `Top`, at both ends with `Center`, at the top with `Bottom`; `Distributed` then acts as `Top`). `ContentAlignH: Distributed` acts as `Left` across the stack. The placement of a child by itself is another property, not defined yet.

#### Base controls & widgets `[Leaning]`
- **Base control types discussed so far:** `layout`, `text` (`Text` vs `Label` naming `[Open]`), `img` (6.9, Images), `input`, `slider`.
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

#### Update cycle `[Settled 2026-12-12 for when; the passes below are Leaning]`
Only what changed is recomputed, and only when the context update is called (`ctx.update()`): a change of a node or a style (from code or from `setDOM`) is only noted, and nothing is laid out or redrawn before the next update. A second update with no changes performs no work.

Update order:
1. **Collapse styles** of dirty nodes (parents before children).
2. **Pass 1 — Measure (constraints down, sizes up):**
   - **Down:** Each container resolves its own known bounds (`Pixels`, `ViewportWidthPercent`, `ViewportHeightPercent`, `ParentSizePercent`, `CharSize`, or its resolved `AvailableSpacePercent`) and passes its available `contentbox` space down as constraints (or `unbounded` on an auto-sized axis).
   - **Sub-pass 2a (non-`AvailableSpace` children):** Measure fixed, `ViewportWidthPercent`, `ViewportHeightPercent`, `ParentSizePercent`, `CharSize`, and `OwnSize` children first (wrapping text against the incoming width constraint if needed) to obtain `usedSpace` (their `marginbox` sizes + gaps).
   - **Sub-pass 2b (`AvailableSpacePercent` children):** Compute `unusedSpace = max(0, parentAvailable - usedSpace)` and pass it as a shared pool to all `AvailableSpacePercent` children. *(If the parent is auto-sized/unbounded on that axis, `AvailableSpacePercent` falls back to `0` / intrinsic size, reported in dev mode and silent in run mode.)*
   - **Up:** Each node resolves `OwnSize` (once its content is measured), applies `Min/Max` constraints and `KeepAspect`, and returns its resolved `marginbox` size to its parent.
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
  StyleProperty.FontSizeUnit: UIUnit.ViewportHeightPercent,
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
- **Inheritance `[Settled 2026-12-12]`** (the two inheritances and the collapse order above):
  - A style names its parent style in the `<styles>` block as a class names its parent: `title : base { fontSize: 32px }`. One parent only; it can be defined anywhere in the block. The style gets all the properties of its parent chain, and its own values win over them. An unknown parent or a loop of parents is a warning, and the style keeps its own values.
  - Along the node tree a node inherits from its parent node only the inheritable properties: `FontFace`, `FontSize`, `Bold`, `Italic`, `Color`, `TextAlign`, `TextAlignV`, `LineHeight`, the font outline properties, `TextWrap`, `Cursor`. `Width`, `Height`, `ContentAlignH` and `ContentAlignV` (the box) are not inherited.
  - The value a node passes to its children is the one it gets from its parent and its styles: its immediate values (6.9) only override for the node itself, and are not passed down.
  - The nodes of the top level inherit from nothing: they start from the defaults (the font `default`, 24 px, bold 1, `Left`, `Top`). What else a viewport may give them is defined during the development.
- **Styles from code `[Settled 2026-12-13]`:**
  - `UIStyle` is a public class of gfx.ui. A program makes one with `UIStyle()`, or `UIStyle("title")`: the name is optional, not needed to use it from code.
  - Each style property is a typed property of the object (`fontSize` and `bold` `r32`, `color` and `backgroundColor` `Color`, the alignments their enums, ...). A length is the public struct `UILength(number, unit)` with a `UIUnit`: `s.width = UILength(number: 50, unit: UIUnit.ParentSizePercent)`. A property never set is not set, as in a `<styles>` block.
  - `s.set(string text)` reads a style body as written inside the braces of a `<styles>` block: `s.set("width: 50%; fontSize: 24px; backgroundColor: #1E3A5F")`. Each property read overwrites its value; a mistake is the usual warning (`UIWarningException`, the style keeps the rest).
  - Ownership, as the 2D nodes and the textures of gfx (not counted): gfx.ui keeps the data of every style in a table, by key. A `UIStyle` object holds only its key, and its properties read and write the table; a node keeps the keys of its styles, never the object. When the `UIStyle` object of the program ends, the style stays while a node uses it, and goes when no node uses it and no object names it.
  - The styles of a `<styles>` block are in the same table, owned by the viewport until the next `setDOM` or its end. `ui.findStyle(string name)` gives a `UIStyle` object for one of them (null when the page has no style with that name).
  - `node.addStyle(UIStyle style)` links the style last (it wins); a style already linked moves to the end. `node.removeStyle(UIStyle style)` gives `bool`, false when the node does not have it. The immediate values of the node (6.9) still win over every style.
  - A change is only noted (6.3): `addStyle`, `removeStyle` and a change of a property of a linked style mark the nodes that use it dirty (the table keeps the users of each style), and they are laid out and drawn again at the next `ctx.update()`. First step: a viewport with a dirty node is laid out again whole, with the computed styles kept on each node; the labels and the sprites of the nodes are updated, not made again. Laying out only what changed comes later.
  - Open: unsetting one property from code (`s.clear("width")`); reading the styles linked to a node; setting the parent style of a style from code.
- **State-dependent style properties `[Leaning]`:** `UIStyle` defines base properties for the normal state plus optional per-state property overrides (e.g., keyed by `UIState`, or `(StyleProperty, UIState)`). During **Step 1 (Collapse styles)**, matching state overrides from the node's `UIState` bitfield are applied on top of each linked style's base properties using a fixed precedence order (e.g., `Disabled > Pressed > Hovered > Focused > Active`). State changes mark only the affected node dirty.

---

### 6.5 Box Model & Drawing

#### Box model `[Settled]`
`gfx.ui` uses **CSS border-box** + **box-shadow** semantics:
- **`Width` and `Height`** include **content + padding + border**, and **exclude margin**.
- **Shadows** are painted inside the margin area, add nothing to layout size, and are ignored by placement.
- **Example:** `Margin: 10`, `Border: 2`, `Padding: 5`, `Width: 299` -> content width = `299 - 2×2 - 2×5 = 285`; canvas width = `299 + 2×10 = 319`.
- `[Settled 2026-12-12]` On every node `Width` is the distance from the outer edge of the left border to the outer edge of the right border, `Height` the same from the top border to the bottom one. The children of a `div` are placed in its `contentbox`; the text of a `label` wraps and is aligned (`align`) inside the width of its `contentbox`, and its lines are placed inside the height of its `contentbox` (`alignV`, [2D](specs-gfx-g2d.md) 3.3): a text taller than that goes over it, nothing is clipped. Without `Width` or `Height` (or with `os`) the node takes the size its content needs.
- `[Settled 2026-12-12]` `Padding` is inside the `borderbox` (the `contentbox` is the width and the height less the padding, and the border when there is one); `Margin` is outside it. The margins of two nodes next to each other add up: they never collapse into one (as CSS does). The space between the children of a `div` is its `Gap`, along the stack.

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
  - `[Settled 2026-12-12]` A style names its font: `FontFace` is the name given to `loadFont` (case insensitive), found with `findFont` ([2.7](specs-gfx-core.md#27-fonts)); gfx does not read files, the program gives the bytes of the TTF.
  - `[Settled 2026-12-12]` A node without font properties gets the face `default` (Roboto), 24 px, normal weight, no slant, white (the default background of a window is #002A4D, 2.2).
  - `[Settled 2026-12-12]` The embedded TTF is not pre-rendered: its atlas is rendered the first time it is needed and kept (an SDF atlas, below). The compiler embeds the TTF file in gfx: `arr<byte> roboto = embed "Roboto-Regular.ttf"` (Dflat spec 16.3).
  - `[Settled 2026-12-12]` The default font is embedded in gfx: Roboto (Apache 2.0), names `default` and `roboto`, 24 px, Latin-1. A style with a font name no font has uses the default font.
- **Font atlas strategy `[Settled 2026-12-12]`:** a **Signed Distance Field (SDF)** atlas: one atlas per font, sharp at any size; `Bold` (and later the outline) is the level the shader cuts the distance at, so every weight comes from the same atlas. It lives in `gfx.2d` (the `Label`), the UI styles use it.

---

### 6.7 Style Properties & Enums

> **Status `[Previous Draft / Open]`:** The property table and enums below come from the previous draft and predate some 2026-12-07 updates (such as `None` defaults/values, `ContentMode.None`, and `Enabled` state separation). All property names, units, and types remain under review.

#### Units
All unit properties share the `Unit` enum:
`[Settled 2026-12-12]` The units of a length are the enum `UIUnit` of gfx.ui; in a `.ui` file a value is the number and the short name of its unit (`24px`, `50 vw`), `os` alone:
- **`Pixels`** (`px`): virtual pixels, the pixels of the size the window is defined with (a window defined 1920 wide is 1920 px wide); the scaling of the window (its resize mode, [core](specs-gfx-core.md) 2.2) applies on top of them.
- **`ViewportWidthPercent`** (`vw`), **`ViewportHeightPercent`** (`vh`): percent of the width or of the height of the viewport of the node.
- **`AvailableSpacePercent`** (`av`): percent of the space of the parent that its other children leave unused (`parentAvailable - usedSpace - gaps`); the children in `av` share that pool, so it depends on how many children the parent has. On the cross axis of the parent (the width of a child of a vertical stack) no sibling shares the space: `av` is a percent of the size of the parent on that axis, the same as `%`.
- **`ParentSizePercent`** (`%`, `w%`, `h%`): percent of the size of the parent (its `contentbox`): `w%` of its width, `h%` of its height, `%` on the axis of the property; a property without an axis (a corner radius, a border size, a font size) takes `%` of the width.
- `vw` and `vh` always name their axis, on any property.
- `[Settled 2026-12-12]` A `%` (or `w%`, `h%`) of a size of the parent that is not known yet, because the parent takes the size of its content on that axis (`os`, or no size), is a percent of the space the parent has available on that axis (the space its own parent gives it).
- **`CharSize`** (`O`, capital): the width of the character `O` in the font the node uses, at its font size.
- **`OwnSize`** (`os`, no number): the size the content of the node needs.
- `None`: no unit (a number that takes none, or a property not set).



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
| | `BackgroundImage` | the id of an image given to `UIImages.define` (6.9, Images) | both |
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
| **Text** | `FontFace` | string: the name of a font (2.7) | control |
| | `FontSize` / `FontSizeUnit` | float / unit | control |
| | `Color` | color | control |
| | `TextAlign` | `Left` / `Center` / `Right` / `Justify` | control |
| | `TextAlignV` | `Top` / `Center` / `Bottom` | control |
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
    FontFace, FontSize, FontSizeUnit, Color, TextAlign, TextAlignV, LineHeight,
    Bold, Italic,
    FontOutlineSize, FontOutlineColor,
    FontOutlineOffsetX, FontOutlineOffsetY, FontOutlineOffsetXUnit, FontOutlineOffsetYUnit,
    TextWrap, TextEllipsis,
    ContentMode, ContentFillDirection, MaxContentsPerLine,
    Gap, GapUnit, GapH, GapHUnit, GapV, GapVUnit,
    Overflow, Visibility, ZOrder, Cursor
}

enum UIUnit { None, Pixels, ViewportWidthPercent, ViewportHeightPercent, AvailableSpacePercent, ParentSizePercent, CharSize, OwnSize }
enum Placement { Normal, AbsoluteScreen, AbsolutePage, Sticky }
enum BorderStyle { None, Solid, Dashed, Dotted }
enum BackgroundImageMode { None, Tiled, Stretch, ScaleFitHeight, ScaleFitWidth, ScaleToFit, ScaleToFill }
enum ContentAlignH { Left, Center, Right, Distributed }
enum ContentAlignV { Top, Center, Bottom, Distributed }
enum TextAlign { Left, Center, Right, Justify }
enum TextAlignV { Top, Center, Bottom }
enum TextWrap { SingleLine, WrapWords, BreakWords }
enum ContentMode { Linear, Grid, Flex } // + None under discussion
enum ContentFillDirection { TL, LT, BL, LB, TR, RT, BR, RB, R2L, L2R, T2B, B2T }
enum Overflow { Visible, Hidden, WhenNeeded }
enum Visibility { Visible, None, Ghosted }
enum Cursor { Normal, Pointer, Text }
```

---

### 6.8 Events & Threading

- **Callbacks and events `[Settled 2026-12-12]`:**
  - The UI events (click, mouse over, focus, a resize of the window...) reach the program as callbacks: `ctx.update()` calls the handler when the event happens, on the main thread, as WPF calls its handlers on the UI thread. Checking them by code at each frame is not offered. This works in both versions of gfx.
  - The multitasking version of gfx (Dflat spec 15.8) also gives the same events as `Event<T>` (Dflat spec 20.4), for a task that waits on them.
  - The handlers named in markup are `uicall` methods (6.9).
- **Bubbling `[Leaning]`:**
  - Events use **programmatic bubbling**.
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
- **Calling methods `[Settled 2026-12-12]`:** `.ui` files hold the DOM and the styles. Most are compiled with the program; a `.ui` text can also be read while the program runs. Either way the markup calls only the methods marked `uicall` (`uicall fun handleClick()`, Dflat spec 11.1.2): the compiler builds the table of their names, because there is no reflection. Open: how a `.ui` file is attached to a viewport and names its class.

#### Two syntaxes, one model `[Settled 2026-12-12]`
- A `.ui` file is written in one of two syntaxes: `*` with `[]` for the children, or XAML. Both describe the same model (a node: its type, its attributes, its styles, its children) with the same rules, so they are interchangeable.
- One syntax per file, never mixed; the parser knows it from the first character of the first node (`*` or `<`).
- `getDOM` takes a parameter that chooses the syntax it writes.
- The text of a node is an attribute in both syntaxes; XAML has no text content between the tags:
```text
*label text:"hello"
<label text="hello"></label>
```
- In XAML a node without children can close itself: `<label text="hello"/>` is the same as `<label text="hello"></label>`.
- A value needs quotes only when it has spaces or reserved characters: `style=container` (XAML) and `style:container` (`*`) are valid. A list of styles is written with commas, `style=container,enhanced`: the node links both styles (last wins, 6.4).
- Quoted strings follow the Dflat string rules (escapes as in Dflat, Dflat spec 4).
- A file can have any number of top-level nodes.
- Comments: `//` to the end of the line and `/* */`, in both syntaxes and in the style blocks.
- The styles are defined in the same file, in a `<styles>` block, each as `name { ... }`:
```text
<div style=container><label text="Hello World!" style=label/></div>
<styles>
container { /* empty */ }
label { /* empty */ }
</styles>
```
- The first node types are `div` (a layout node; first written `d`) and `label` (a text). `div` exists and holds its children; what it does with them (the layout) is defined later, together with how a node gets its children.
- First step `[Settled 2026-12-12]`: a `.ui` file goes into the program with it; reading a `.ui` text from elsewhere while the program runs comes later.
- `[Settled 2026-12-12]` A `.ui` file goes into the program as a `UIPage`: `UIPage page = embed "page.ui"` (Dflat spec 16.3: `embed` calls the constructor `UIPage(arr<byte>)` with the bytes of the file, found relative to the source file, then in the project folder and its subfolders), then `viewport.setDOM(page)`. A `UIPage` is only a container of the text: it is read when it is set to a viewport, at each `setDOM` (one page can be set on several viewports). A malformed text raises `GfxException` with its line and leaves the viewport as it was; a zero byte ends the text. The nodes of the page replace those of the viewport. Reading a `.ui` text from elsewhere while the program runs, and compiling a `.ui` file into code with the compiler checking the `uicall` names, come later.
- A style name on a node that no `<styles>` block defines is ignored (no exception).
- A style is `name { property: value }`, with no colon after the name. A value with a unit is the number and the short name of the unit, with or without spaces between them: `24px`, `32 px`, `48   px` are the same (`px`: `Pixels`, 6.7).
- Several properties of a style are separated by `;`: `title { fontSize: 32px; color: white }`.
- A value without its unit (`fontSize: 24`) is ignored with a warning. A warning does not stop `setDOM`: the page is loaded, and `setDOM` raises the silent `UIWarningException` with the message (and the line) of the first warning. All the warnings together: later.
- For now `div` places its children one below the other, from its top-left corner (vertical is the default until the layout is defined).
- First property `[Settled 2026-12-12]`: `fontSize`. The atlas of a font is an SDF (6.6): every size comes from it.
- `[Settled 2026-12-12]` `fontFace: <name>`: the name of a font given to `loadFont` (case insensitive, 2.7); a name no font has keeps the default font, with a warning.
- `[Settled 2026-12-12]` `bold: <number>`, without a unit, from `0.1` to `3`: `1` is normal, below it thinner, above it heavier; the advances of the characters do not change. Out of the range, or not a number, it is ignored with a warning. It is the `bold` of the gfx.2d `Label` ([2D](specs-gfx-g2d.md) 3.3).
- `[Settled 2026-12-12]` `width: <length>` and `height: <length>`: the `borderbox` of the node (6.5), a number with one of the units of 6.7 (`px`, `vw`, `vh`, `av`, `%`, `w%`, `h%`, `O`), or `os` alone. A value without a unit, with an unknown unit, or below 0 is ignored with a warning.
- `[Settled 2026-12-12]` `textAlign: Left | Center | Right | Justify` and `textAlignV: Top | Center | Bottom` on a `label`: its lines aligned in the width of its `contentbox` and the block of lines placed in its height (the `align` and `alignV` of the gfx.2d `Label`, [2D](specs-gfx-g2d.md) 3.3); `Justify` as there. `contentAlignH: Left | Center | Right | Distributed` and `contentAlignV: Top | Center | Bottom | Distributed` on a `div` (6.2). The names of the values ignore case; an unknown value is ignored with a warning. Defaults: `Left`, `Top`.
- `[Settled 2026-12-12]` `color: <color>`: the color of the text, inherited (6.4); the default is white. A color is a name of `gfx.core.Colors` (the CSS names, case ignored: `white`, `AliceBlue`, `transparent`) or a hex value `#RGB`, `#RRGGBB`, `#RRGGBBAA` (`Color.fromHtml`, [core](specs-gfx-core.md) 2.5): sRGB values, as in CSS, drawn as they are in an sRGB viewport. An unknown name or a malformed value is a warning.
- `[Settled 2026-12-12]` `padding` and `margin` (not inherited, 6.5): one value for the four sides (`padding: 10px`), two for top and bottom, then left and right (`padding: 10px 20px`), four for top, right, bottom, left (`padding: 5px 10px 15px 20px`); one side with `paddingTop`, `paddingRight`, `paddingBottom`, `paddingLeft` (`marginTop`...), the last one written winning over the short form as usual. Any length of 6.7; `%` follows the axis of the side (left and right: the width of the parent; top and bottom: its height).
- `[Settled 2026-12-13]` `backgroundColor: <color>` (not inherited): the box of the node is filled under its content (its text, its children), over the whole `borderbox`. Colors as for `color`, transparent ones too.
- `[Settled 2026-12-13]` `borderSize` and `borderColor` (not inherited): one value for the four sides, two for top and bottom then left and right, four for top, right, bottom, left, as `padding`; one side with `borderTopSize`, `borderRightSize`, `borderBottomSize`, `borderLeftSize` and `borderTopColor`... A size is a length of 6.7 (`%` is of the width of the parent, as every property without an axis), not `os`. The border is inside the `borderbox` with the padding (6.5): the content goes inside both. A side without a color takes the `color` of the node (the color of its text, white by default). The border is drawn over the background; each side in its color, split along the diagonals at the corners. `borderStyle` (`Dashed`, `Dotted`) is not built: every border is solid.
- `[Settled 2026-12-13]` `cornerRadius` (not inherited): one value for the four corners, or four for top-left, top-right, bottom-right, bottom-left; one corner with `cornerRadiusTopLeft`, `cornerRadiusTopRight`, `cornerRadiusBottomRight`, `cornerRadiusBottomLeft`. A length of 6.7 (`%` of the width of the parent), not `os`; a radius larger than half the box is reduced to it (`cornerRadius: 50%` on a square makes a circle). The background and the border follow the rounded corners, the inner edge of the border with the radius less the border.
- How it is drawn (first implementation): a node that paints (a background, or a border above 0) gets a gfx.2d sprite, made before its content so it is drawn under it; its texture is the `borderbox` drawn on the CPU, in virtual pixels, the edges anti-aliased. A box without border and corners is one pixel stretched to the box. A node that paints nothing has no sprite (6.5, zero-cost containers). The texture is made again when the node is laid out (`setDOM` for now).
- Images `[Settled 2026-12-13]`:
  - `UIImages.define(string id, Image image)`, a static method of the gfx.ui class `UIImages`, gives an image to gfx.ui under a name. The image is a `gfx.core.Image`, already decoded (by an `ImageCodec`, [core](specs-gfx-core.md) 2.5.1): gfx.ui never reads image files and needs no codec. It premultiplies a copy, makes its texture and keeps it in a table of gfx.ui by its id; the `Image` of the program is not changed and can end. An image that is not valid (a width or a height of 0, or pixels that are not `width * height * 4` bytes) raises `UIImageNotValidException` with the id, and the id keeps what it had.
  - The ids are shared by every UI viewport (an image is defined by the program, not by a page) and ignore case, as the names of the styles. An image stays until it is defined again; removing one comes later.
  - Defining an id again replaces its image, as a change of a style (6.4): the nodes that use the id (`<img src=...>`, `backgroundImage`) are marked dirty and are laid out and drawn again at the next `ctx.update()`.
  - `<img src=logo/>` makes a `gfx.ui.Img` (the tag `img`); `src` is a property of the class (`registerProperties`, a text): the id of the image. An id that no `UIImages.define` gave is a warning (`UIWarningException`): the node draws nothing and keeps its size.
  - Size: without `width` and `height` the `contentbox` of the node is the size of the image in pixels (`px`, 6.7), padding and border around it (6.5). With one of them, the other follows the proportions of the image. With both, the image is stretched to the box. Modes that keep the proportions in a given box (fit, fill) come later.
  - The image is drawn over the `contentbox` as a gfx.2d sprite with its texture, over the background and the border of the node.
  - `backgroundImage: <id>` in a style names an image of `UIImages` in the same way (6.7, `BackgroundImage`). How it is drawn in the box is `BackgroundImageMode`:
    - `None`: the image as it is, not scaled.
    - `Tiled`: the image repeated to cover the whole surface.
    - `Stretch`: scaled to fit the space horizontally and vertically, the aspect ratio ignored.
    - `ScaleFitHeight`: the height scaled to fit the space, the aspect ratio kept.
    - `ScaleFitWidth`: the width scaled to fit the space, the aspect ratio kept.
    - `ScaleToFit`: scaled until the height or the width fits, the aspect ratio kept.
    - `ScaleToFill`: scaled until the height and the width both cover the space, the aspect ratio kept.
    - Where it is placed in the box: `ContentAlignH` and `ContentAlignV` of the node; with none given, top-left (the default alignment of everything that has none); `Distributed` acts as `Left` and `Top`. `Tiled` starts from that point.
    - The box of a background image is the `borderbox`, the same area as `backgroundColor`: the image is clipped to it, rounded corners included, and what goes past it is not drawn. The image of an `<img>` is not clipped.
- `[Settled 2026-12-12]` `gap: <length>` on a `div` (not inherited): the space between two of its children along the stack, added before `contentAlignV` places them (`Distributed` shares what is left).
- `[Settled 2026-12-12]` Immediate style values: a style property written as an attribute of the node, `<label text="blah" style=aStyle,anotherStyle bold=1.25 width=50%/>`. The value is written as the other attribute values: quoted only when it needs quotes (a space, a reserved character). It applies to that node only and wins over the styles named by `style=`, wherever it is written in the tag; written twice, the last one wins. It is not inherited by the children (the inheritance of the style values is defined with 6.4). An unknown property or a wrong value is the usual warning.
- `[Settled 2026-12-12]` An attribute is a property of the class of the node (its `registerProperties`) or a style property; names ignore case (attributes, style properties, style names, tags and the names of the values), except the unit `O`, always capital (6.7). A node class cannot register a property with the name of a style property: when the registry starts (the first `setDOM`), such a property raises `GfxException` with the class and the property.
- The properties of the styles of a node apply in the order of its styles: the last style that sets a property decides it.
```text
<div style=page>
  <label text="Hello World!" style=font1/>
  <label text="Hello World!" style=font2/>
  <label text="Hello World!" style=font3/>
</div>

<styles>
page { /* empty: style properties come later */ }
font1 { fontSize:  24px; bold: 0.5 }
font2 { fontSize:  32 px; bold: 1 }
font3 { fontSize:  48   px; bold: 2 }
</styles>
```
- Nodes `[Settled 2026-12-12]`: every node of the page is a `NodeUI` (a trait), `div` included, so the DOM can be navigated: the `ViewportUI` holds the top-level nodes, each node has its children and its parent (null for a top-level node). A `div` is a `Div`, a `label` a `Label` (its `text`); every node has its `id`, its `type` (`Div`, `Label`), `childCount` and `getParent()` (a writable lend, null at the top level). Not a counted tree: the nodes of every UI viewport are kept in one table of gfx.ui by an internal key, and a node keeps the keys of its parent and of its children (as the 2D nodes of gfx.core); `getChild` and `getParent` lend from the table. A page replaced by `setDOM` and the end of the viewport remove its nodes.
- `NodeUI` takes a `string id`, optional (empty when the node has none), written as the `id` attribute (`<label id=title text="Hello"/>`). The ids of a viewport are unique: the `ViewportUI` keeps the set of the ids defined, to check for duplicates. A repeated id is a warning (`UIWarningException`): the first node keeps the id, the later one gets none.
- `ViewportUI` and every `NodeUI` have `getChild(uns index)` and `getChild(string id)`, both returning a writable lend of the node (`fun &NodeUI`). They look only at the direct children: the index counts them in order, the id is compared with theirs. An index out of range or an id that no direct child has gives null.
- Node classes and tags `[Settled 2026-12-12]`: `NodeUI` extends `Registrable` (Dflat spec 11.2.1), so every class that implements it, in gfx.ui, in the program or in a library, is in `NodeUIRegistry` and is a node type of the `.ui` files with its own name: `<rating>` makes a `Rating`, the name found ignoring case. Nothing is called to register a class; gfx.ui reads the `.ui` file through the registry, which normal code does not use.
  - A node class is a class like the others; the reader makes the node, then sets its `id` (a property of `NodeUI`) and its attributes.
  - The node types of gfx.ui never need a namespace in a `.ui` file. A class of the program or of a library with the same name as one of them, or as another registered class, is written with its namespace (`<myapp.Label>`).
  - The name of the control: `type` gives the registered name (the class name, with its namespace when it was needed).
  - The node types of gfx.ui are named after their tags: `div` is `gfx.ui.Div` (it was `d`), `label` is `gfx.ui.Label` (it does not clash with `gfx.g2d.Label`: a program that imports both writes the one it means qualified, Dflat spec 16.2). The classes `LayoutUI` and `LabelUI` built on 2026-12-12 are renamed.
- Properties and events of a node class `[Settled 2026-12-12]`: `NodeUI` declares two static methods every node class defines; `NodeUIRegistry` calls them once for each class when it starts (at its first use, the first `setDOM`) and keeps what they give:
  - `registerProperties()` gives `map<string, UIProperty>`: for each property usable in a `.ui` file, its name and a `UIProperty` with its type (`UIValue`, an enum of gfx.ui: `String`, `Number`, `Length`, `Color`, `Bool`, `Font`, ...), its unit (`UIUnit`: the unit or the units the value takes, as most values are a number with a unit, `24px`), its setter and its getter.
  - The setter and the getter are methods of the class, given as values (Dflat spec 13.3.2.1): `*setThickness`, `*getThickness`. In the map they are `fun(&NodeUI, UIData)` and `UIData(NodeUI)`; the registry calls them only with nodes of their class. `UIData` holds a value of any kind: its kind, its unit, and a field for each kind (`number`, `text`, `color`, `flag`).
  - The reader checks an attribute against the map: an unknown name, a value of the wrong kind or a unit that is not accepted is ignored with a warning (`UIWarningException`); a good one is converted and given to the setter.
  - `registerEvents()` gives the events the node can process (`click`, `hover`, ...). For now it does nothing.
- Open (later): the `<styles>` block in the `*` syntax.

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
4. (removed 2026-12-12: `OwnSizePercent` is gone, 6.7 Units)
5. Missing font behavior: fall back to embedded font  `[Settled]`

#### Remaining open points
- **Naming:** `Text` vs. `Label`; `Layout` vs. `d` / shorthand aliases like `Grid`. `[Settled 2026-12-12]`: `div` (class `Div`) and `label` (class `Label`).
- **Markup:** Final syntax (`* ... []` vs. braces vs. XAML), lexer compatibility, inline style overrides (`[Settled 2026-12-12]`: immediate style values, 6.9), event binding in markup vs. code, escaping rules.
- **Styles:** `vector` vs. `list` for multiple styles on a node; full list of properties accepting `None`; reconcile `Min/Max` units (currently unitless in table).
- **Layout & rendering:** In `ContentMode.None` with multiple children, center each child or the group? Render text inside the node's canvas or as a separate `gfx.2d` label? Font atlas strategy (per-size vs. scaled vs. SDF in `gfx.2d`).
- **Widgets & DOM:** How markup sets widget properties and marks nodes dirty; `createDOM`/`replaceDOM` replace vs. add; whether `getDOM` outputs styles.
- **Events:** Return path from multitasking event tasks; exact hit-testing and interaction detection details.
- **Earlier note (`ViewportUI`):** Check `ViewportUI` specification in `specs-gfx-core.md`; `.ui` files (6.9) are the way a page is described: how one is attached to a viewport is open.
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
    img.avatar { src: me }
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
    <img avatar src=me/>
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
    *img style:avatar src:me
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

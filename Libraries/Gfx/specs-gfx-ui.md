# GFX Library: UI (gfx.ui)
Part of the [GFX library](specs-gfx-library.md): [Core](specs-gfx-core.md) · [Input](specs-gfx-input.md) · [2D](specs-gfx-g2d.md) · [3D](specs-gfx-g3d.md) · **UI**

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file.

The UI viewport is `ViewportUI` ([2.4](specs-gfx-core.md#24-viewports)); its nodes implement `UINode` ([3.1](specs-gfx-core.md#31-node-traits)).

## 6. UI
The UI system is based on a DOM-like tree of nodes.

A UI consists of nodes, styles, events and optional reusable components.

The DOM can be represented as text, compiled into runtime nodes, and serialized back to text.

This section is preliminary.

### 6.1 General concepts
- The coordinate origin is the top-left corner of the screen (0,0).
- The UI is represented as a tree of nodes.
- Nodes can contain children, receive styles, receive events and be rendered.
- Appearance is controlled through styles.
- Interaction is controlled through events and callbacks.
- Future support for style animations or tweens may be added.

### 6.2 Nodes
Nodes are divided into three categories:
- **Layout**: Used as containers that can arrange the items inside
- **Control**: text, labels, input, sliders, etc.
- **Comment**: used only to comment the code, they will not participate in defining the UI

```
enum UINodeType {
    Layout,
    Control,
    Comment
}
```

### 6.3 Layout Nodes
Layout nodes are containers.

Current direction:
- only one layout node type exists
- layout behavior is controlled entirely by styles

Current name: `d`

### 6.4 Control nodes

Examples currently discussed:
- label
- image
- input
- checkbox
- radio
- slider
- dropdown
- list
- progress

Comment nodes exist in the DOM description only and are ignored during rendering and interaction.


### 6.5 Runtime structure

Sketch of the UINodes (as written):

```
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

### 6.3 Markup syntax
- 2 options are being discussed, XAML style and Braces style
- "In both cases familiarity will be more a problem than ad advantage. It is not c++ or xaml or HTML so people familiar will do errors because previous knowledge. Escaping rules will probably be the same. I can do `label.style { "text with }" }` or `label.style { text with \} }` or `<label style>text with \< and \></label>`


**First XAML-style test sketch**:
```
<d main>
  <d sidebar>
  <d center>
    <label centerPos>Hello</label>
    <button bottomright>Click me!</button>
  </d>
</d>
```

**Braces-style test sketch**:
```
d.main {
  d.sidebar { .. }
  d.center {
    d.topbar,fixed { label { "TopBar"} button.rightmost { "Exit" } }
     label.centerPos { "Hello" }
     button.bottomright { "Click me!" }
   }
}
```

No decision has been made.

### 6.4 DOM
check ViewportUI


### 6.5 Styles
Styles are cascading and compiled. They are defined with a hmap containing the type of property and its values.

The human readable form will be compact, while the code form will have all parts split.

```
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
  Visibility, Cursor, Enabled
}

```
d.full {
  label.center { Hello world! }
  comment { This is the very first example }
}
full: {
 width:100%vp, nooverflow, scale
 height:100%vp, nooverflow, keepaspect 16:9
}
center: {
  position: hcenter, vcenter
  font: roboto, 1/25 height
  color: blue
}
```
- Compiled form example:

```
center: {
  position: hcenter, vcenter
  font: roboto, 1/25 height
  color: blue
}
=>
UIStyle center = UIStyle([StyleProperty.PositionH:UIPosition.center, StyleProperty.PositionV:UIPosition.center, StyleProperty.FontFace:"roboto", StyleProperty.FontSize: 0.04, StyleProperty.FontSizeUnit:UIUnit.HeightPercent, StyleProperty.Color:Colors.blue])
```

Updated:
# UI System Properties

UINode will have a link to a UIStyle but they also need an `hmap<StyleProperty, Value>` for local styles and probably another one for the compiled style that applies.

Box sizing: Width/Height cover everything up to and including the border; margins are excluded.

All unit props use the same values: Screen%, AvailableSpace%, Pixels, OwnSize%, CharSize.

| Group | Property | Type | Applies to |
|---|---|---|---|
| Size/position | Width | number | both |
| | WidthUnit | unit | both |
| | Height | number | both |
| | HeightUnit | unit | both |
| | MinWidth | number | both |
| | MaxWidth | number | both |
| | MinHeight | number | both |
| | MaxHeight | number | both |
| | Placement | Normal/AbsoluteScreen/AbsolutePage/Sticky | both |
| | Left / LeftUnit | number / unit | both |
| | Right / RightUnit | number / unit | both |
| | Top / TopUnit | number / unit | both |
| | Bottom / BottomUnit | number / unit | both |
| | KeepAspect | bool | both |
| | Scale | number | both |
| | Rotation | number (degrees) | control |
| | RotationOffsetX / RotationOffsetXUnit | number / unit | control |
| | RotationOffsetY / RotationOffsetYUnit | number / unit | control |
| Padding | Padding | number | both |
| | PaddingUnit | unit | both |
| | PaddingLeft / PaddingLeftUnit | number / unit | both |
| | PaddingRight / PaddingRightUnit | number / unit | both |
| | PaddingTop / PaddingTopUnit | number / unit | both |
| | PaddingBottom / PaddingBottomUnit | number / unit | both |
| Margin | Margin | number | both |
| | MarginUnit | unit | both |
| | MarginLeft / MarginLeftUnit | number / unit | both |
| | MarginRight / MarginRightUnit | number / unit | both |
| | MarginTop / MarginTopUnit | number / unit | both |
| | MarginBottom / MarginBottomUnit | number / unit | both |
| Border | BorderColor | color | both |
| | BorderSize | number | both |
| | BorderSizeUnit | unit | both |
| | BorderStyle | None/Solid/Dashed/Dotted | both |
| | BorderTop{Color,Size,Unit,Style} | same as above | both |
| | BorderRight{Color,Size,Unit,Style} | same as above | both |
| | BorderBottom{Color,Size,Unit,Style} | same as above | both |
| | BorderLeft{Color,Size,Unit,Style} | same as above | both |
| | CornerRadius | number | both |
| | CornerRadiusUnit | unit | both |
| | CornerRadiusTopLeft / TopRight / BottomRight / BottomLeft | number | both |
| Background | BackgroundColor | color | both |
| | BackgroundImage | int | both |
| | BackgroundImageMode | None/Tiled/Stretch/ScaleFitHeight/ScaleFitWidth/ScaleToFit/ScaleToFill | both |
| | ShadowColor | color | both |
| | ShadowOpacity | number 0-1 | both |
| | ShadowXOffset / ShadowXOffsetUnit | number / unit | both |
| | ShadowYOffset / ShadowYOffsetUnit | number / unit | both |
| | ShadowHSize / ShadowHSizeUnit | number / unit | both |
| | ShadowVSize / ShadowVSizeUnit | number / unit | both |
| Content | ContentAlignH | Left/Center/Right/Distributed | both |
| | ContentAlignV | Top/Center/Bottom/Distributed | both |
| | Opacity | number 0-1 | both |
| Text | FontFace | int | control |
| | FontSize | float | control |
| | FontSizeUnit | unit | control |
| | Color | color | control |
| | TextAlign | Left/Center/Right/Justify | control |
| | LineHeight | number | control |
| | Bold | float | control |
| | Italic | float | control |
| | FontOutlineSize | float | control |
| | FontOutlineColor | color | control |
| | FontOutlineOffsetX | float | control |
| | FontOutlineOffsetY | float | control |
| | FontOutlineOffsetXUnit | unit | control |
| | FontOutlineOffsetYUnit | unit | control |
| | TextWrap | SingleLine/WrapWords/BreakWords | control |
| | TextEllipsis | string (text shown when text is cut, e.g. "…") | control |
| Children layout | ContentMode | Linear/Grid/Flex | layout |
| | ContentFillDirection | TL/LT/BL/LB/TR/RT/BR/RB/R2L/L2R/T2B/B2T | layout |
| | MaxContentsPerLine | int (Linear/Grid/Flex) | layout |
| | Gap | number | layout |
| | GapUnit | unit | layout |
| | GapH / GapHUnit | number / unit | layout |
| | GapV / GapVUnit | number / unit | layout |
| Overflow | Overflow | Visible/Hidden/WhenNeeded | layout |
| Misc | Visibility | Visible/None/Ghosted (Ghosted keeps its space but is not rendered) | both |
| | ZOrder | int | both |
| | Cursor | Normal/Pointer/Text | control |
| | Enabled | Enabled/Disabled/Active | control |

## Enums

```
enum StyleProperty {
	Width,
	WidthUnit,
	Height,
	HeightUnit,
	MinWidth,
	MaxWidth,
	MinHeight,
	MaxHeight,
	Placement,
	Left, LeftUnit,
	Right, RightUnit,
	Top, TopUnit,
	Bottom, BottomUnit,
	KeepAspect,
	Scale,
	Rotation,
	RotationOffsetX, RotationOffsetXUnit,
	RotationOffsetY, RotationOffsetYUnit,
	Padding,
	PaddingUnit,
	PaddingLeft, PaddingLeftUnit,
	PaddingRight, PaddingRightUnit,
	PaddingTop, PaddingTopUnit,
	PaddingBottom, PaddingBottomUnit,
	Margin,
	MarginUnit,
	MarginLeft, MarginLeftUnit,
	MarginRight, MarginRightUnit,
	MarginTop, MarginTopUnit,
	MarginBottom, MarginBottomUnit,
	BorderColor, BorderSize, BorderSizeUnit, BorderStyle,
	BorderTopColor, BorderTopSize, BorderTopSizeUnit, BorderTopStyle,
	BorderRightColor, BorderRightSize, BorderRightSizeUnit, BorderRightStyle,
	BorderBottomColor, BorderBottomSize, BorderBottomSizeUnit, 	BorderBottomStyle,
	BorderLeftColor, BorderLeftSize, BorderLeftSizeUnit, BorderLeftStyle,
	CornerRadius,
	CornerRadiusUnit,
	CornerRadiusTopLeft, CornerRadiusTopRight, CornerRadiusBottomRight, 	CornerRadiusBottomLeft,
	BackgroundColor,
	BackgroundImage,
	BackgroundImageMode,
	ShadowColor,
	ShadowOpacity,
	ShadowXOffset, ShadowXOffsetUnit,
	ShadowYOffset, ShadowYOffsetUnit,
	ShadowHSize, ShadowHSizeUnit,
	ShadowVSize, ShadowVSizeUnit,
	ContentAlignH,
	ContentAlignV,
	Opacity,
	FontFace, FontSize, FontSizeUnit,
	Color,
	TextAlign, LineHeight,
	Bold, Italic,
	FontOutlineSize, FontOutlineColor, FontOutlineOffsetX, FontOutlineOffsetY, FontOutlineOffsetXUnit, FontOutlineOffsetYUnit,
	TextWrap, TextEllipsis, ContentMode,
	ContentFillDirection,
	MaxContentsPerLine,
	Gap,GapUnit,
	GapH, GapHUnit,
	GapV, GapVUnit,
	Overflow,
	Visibility,
	ZOrder,
	Cursor,
	Enabled
}

enum Unit { ScreenPercent, AvailableSpacePercent, Pixels, OwnSizePercent, CharSize }
enum Placement { Normal, AbsoluteScreen, AbsolutePage, Sticky }
enum BorderStyle { None, Solid, Dashed, Dotted }
enum BackgroundImageMode { None, Tiled, Stretch, ScaleFitHeight, ScaleFitWidth, ScaleToFit, ScaleToFill }
enum ContentAlignH { Left, Center, Right, Distributed }
enum ContentAlignV { Top, Center, Bottom, Distributed }
enum TextAlign { Left, Center, Right, Justify }
enum TextWrap { SingleLine, WrapWords, BreakWords }
enum ContentMode { Linear, Grid, Flex }
enum ContentFillDirection { TL, LT, BL, LB, TR, RT, BR, RB, R2L, L2R, T2B, B2T }
enum Overflow { Visible, Hidden, WhenNeeded }
enum Visibility { Visible, None, Ghosted }
enum Cursor { Normal, Pointer, Text }
enum Enabled { Enabled, Disabled, Active }
```


- the map used will be a hmap
- "The only need is to update all child nodes when something changes. And that can have an heavy cost when changing a style"
- "recompiling styles is fast. Finding nodes using the style takes a full scan of all the dom. Unless I will use a vector of weak refs to using nodes. Then updating children is not required because it will be done when the sub nodes need to be re-painted"
- Property candidates (listed by the assistant, not defined; user: "All, but i am not going to define it here"):
  1. Size and position: width, height, min/max width and height, positionh, positionv, x, y, keepaspect, scale
  2. Box: padding, margin, borderwidth, bordercolor, borderradius, background, opacity
  3. Text: fontface, fontsize, fontsizeu, color, textalign, lineheight, bold, italic, wrap
  4. Children layout: direction, gap, alignh, alignv, wrap, grow, shrink
  5. Overflow: overflow, scrollh, scrollv
  6. Misc: visible, zorder, cursor, enabled

### 6.6 Conflicts

- Layout node: "layout node (probably just one with types)" versus the later "All layout nodes should be the same node with different styles."
- Cascade: "one hierarchy or another. Not both" versus the later "each style will have a compiled set ... Getting everything from the hierarchy" together with "A node will get the styles from the parents ... closest first" (both style hierarchy and node hierarchy).
- UIStyle contents: `map<tagname, values>`, no `UIStyleValues`, and the rejected nested-map form. Unresolved.

### 6.7 Open points raised during the discussion (assistant)

- Markup syntax: braces or angular tags.
- Whether UI depends on 2D, or sits on Core only.
- Tag order when a node has several tags.
- Merge rule for the same tag in several styles up the chain.
- Which height `1/25 height` means; where the 16:9 box sits; what `scale` does.
- `createDOM`: replace or add; whether `getDOM` outputs styles.
- Layout properties need layout invalidation, not only repaint.
- Predefined controls: special types or ready-made trees.
- Order of priority between node ancestry and style ancestry.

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

# Open items
- UINode contents and the UI layout and styling. Notes, to be specified:
  - A tree of nodes like the other viewports, similar to the DOM of a browser
  - Containers (hbox, grid) and executors (button, label, slider), with some style defined for them
  - Events linkable directly to callbacks (a click on a button calls a function)
  - Rendered as a regular framebuffer and overlapped to the other viewports
  - The main problem is detecting the interaction with the user

# GFX Library
v 0.0.4 2026/11/18

This library gives graphic capabilities to DFlat programs. It is backed by Vulkan and should be available on all the target architectures that support Vulkan. It is one library, `gfx`, split in namespaces; its specification is split in five parts, one per namespace.

| Part | Namespace | Contents |
|---|---|---|
| [Core](specs-gfx-core.md) | gfx.core | general rules (1), context, screens, windows, window events, viewports, textures, fonts, cameras (2), node traits, quaternion, transform cache (3), math and color types (4), shaders and materials (5), text console (7) |
| [Input](specs-gfx-input.md) | gfx.input | the keyboard, the mouse and the other input of the windows (8) |
| [2D](specs-gfx-g2d.md) | gfx.g2d | canvas (2.6), sprites, labels, draw order (3.2, 3.3, 3.6) |
| [3D](specs-gfx-g3d.md) | gfx.g3d | meshes, lights (3.7, 3.8) |
| [UI](specs-gfx-ui.md) | gfx.ui | the UI system: nodes, markup, DOM, styles, properties (6) |

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file. Each part keeps its own open items.

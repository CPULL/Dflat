# GFX Library: 3D (gfx.g3d)
Part of the [GFX library](specs-gfx-library.md): [Core](specs-gfx-core.md) · [Input](specs-gfx-input.md) · [2D](specs-gfx-g2d.md) · **3D** · [UI](specs-gfx-ui.md)

Section numbers are those of the whole library: a reference such as (3.5) is the same section in every file.

The 3D viewport is `Viewport3D` ([2.4](specs-gfx-core.md#24-viewports)); its nodes implement `Node3D` ([3.1](specs-gfx-core.md#31-node-traits)), and its cameras are the `Camera` of core ([2.8](specs-gfx-core.md#28-cameras)).

### 3.7 Meshes
- In gfx.g3d. Vulkan has no mesh object: a mesh is two `VkBuffer`s, one for the vertices and one for the indices. The references to the buffers live inside `MeshData`
- `MeshData` is just the definition of a 3D shape. `Mesh` (what Godot calls `MeshInstance3D`) uses it: it adds the material and places it in the viewport
- `MeshData` is shared, so several `Mesh` nodes can use it, each with its own transform and material. It is counted (`@MeshData`): the buffers are freed when the last usage goes, after the GPU is done with the frames still in flight
- The optional arrays (normals, colors, uvs) are empty when not used; when used they have the same length as `points`. A vertex that needs two UVs or two normals (a hard edge, a texture seam) has to be duplicated
- Decided: lazy loading. A `MeshData` is created without the context. Any change sets `dirty`; the first `Mesh` that renders a dirty `MeshData` uploads it (through a staging buffer into a GPU-local buffer) and marks it clean. The upload goes into a new buffer or waits for the GPU, as the old buffers can still be read by frames in flight. The arrays need write accessors that set the flag, like the transform cache fields ([3.5](specs-gfx-core.md#35-transform-cache-open-design-to-be-planned-well-huge-impact-on-performance))
- Decided: the bounding sphere (center and radius) is calculated when the data is dirty, and used for culling. A sphere is cheaper to test than a box
- The vertex inputs of a shader follow Godot's names in camelCase (`vertex`, `normal`, `uv`, `color`), see [5.8](specs-gfx-core.md#58-built-in-variables-and-inputs)

```
public class MeshData {
  public arr<Vec3> points
  public arr<u32, u32, u32> triangles    // indices into points
  public arr<Vec3> normals               // optional
  public arr<Color> colors               // optional
  public arr<Vec2> uvs                   // optional
  public readonly bool dirty             // set by any change, cleared after the upload
  public readonly Vec3 boundsCenter      // bounding sphere, calculated when dirty
  public readonly r32 boundsRadius
  handle vertexBuffer                    // VkBuffer, created at the first upload
  handle indexBuffer                     // VkBuffer
}

public class Mesh : Node3D {
  public @MeshData data
  public @Material material             // shared
}
```
The bounding sphere:
```
// pass 1: min and max of the points on each axis -> boundsCenter = (min + max) / 2
// pass 2: the farthest vertex, compared by squared distance
r32 farthestSquared = 0
for point in points {
  r32 distanceSquared = point.subtract(boundsCenter).dot(point.subtract(boundsCenter))
  if distanceSquared > farthestSquared { farthestSquared = distanceSquared }
}
boundsRadius = sqrt(farthestSquared)   // the only square root
```
Undecided:
- The depth test and the transparent meshes. The depth test already hides what is behind opaque pixels, per pixel, with the transparent meshes drawn after the opaque ones with depth write off. The usual "over" blend needs the transparent meshes sorted farthest first (by the distance of the sphere center to the camera). Filtering by the closest opaque mesh was proposed and not adopted for now: it would drop transparent meshes behind it that are still visible beside it
- The default material of a `Mesh` (too early)
- Applying the global matrix to the bounding sphere (with a non uniform scale the largest axis would be used)

Out of the first version: skeletons and bone weights, glTF loading (a JSON file plus binary buffers, Y up, with meshes, materials, textures, nodes, skeletons, animations).

### 3.8 Lights
- In gfx.g3d. Vulkan has no lights: a light is only data (position, direction, color, range) that the shaders read from a buffer. The shading, the falloff and the shape are the shader code
- Two kinds for now: a point light (comes from a point and fades with the distance, a lightbulb) and a directional light (strong, uniform, comes from a direction, the sun). The directional light has no falloff and only its rotation matters
- The falloff of a point light is not defined by the fields: it is a fixed formula in the shader, usually inverse square cut off at `range`
- Shadows are not part of the basic library: if they are calculated, it is defined in the shader
- Possibility: the light values reach the shaders the way Godot does, with reserved names in camelCase (a `light()` run per light with `lightColor`, `attenuation`...), bound automatically by the library
- Possible later: cone (spot) and other kinds

```
public enum LightType { Point, Directional }

public class Light : Node3D {
  public LightType type
  public Color color
  public r32 intensity
  public r32 range        // Point: the distance where it fades to zero, ignored by Directional
}
```
- The ambient light is on the viewport trait ([2.4](specs-gfx-core.md#24-viewports)): `ambientColor` and `ambientPower`

# Open items
- 3D content: undecided depth test and transparent meshes, default material of a `Mesh`, the light values in the shaders, applying the global matrix to the bounding sphere (3.7, 3.8); out of the first version: skeletons, glTF loading, shadows

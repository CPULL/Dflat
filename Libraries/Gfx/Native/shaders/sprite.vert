#version 450
// gfx.core sprites (temporary, until .dfsh): the quads come already in clip space, with a premultiplied tint
layout(location = 0) in vec2 inPos;
layout(location = 1) in vec2 inUv;
layout(location = 2) in vec4 inColor;
layout(location = 0) out vec2 uv;
layout(location = 1) out vec4 color;

void main() {
  gl_Position = vec4(inPos, 0.0, 1.0);
  uv = inUv;
  color = inColor;
}

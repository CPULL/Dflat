#version 450
// gfx.core sprites and labels (temporary, until .dfsh). A sprite: premultiplied texture times premultiplied tint. A label (cut above 0):
// the alpha of its atlas is a signed distance field (core 2.7); the coverage is 1 above cut and 0 below, smoothed over about a pixel
// of the screen, times the premultiplied tint
layout(set = 0, binding = 0) uniform sampler2D tex;
layout(location = 0) in vec2 uv;
layout(location = 1) in vec4 color;
layout(location = 2) in float cut;
layout(location = 0) out vec4 outColor;

void main() {
  if (cut <= 0.0) {
    outColor = texture(tex, uv) * color;
  } else {
    float d = texture(tex, uv).a;
    float w = max(fwidth(d) * 0.7, 0.0001);
    outColor = color * smoothstep(cut - w, cut + w, d);
  }
}

#version 450

// Pass 3：线性亮度缩放。采样 Pass 2 纹理，将线性 RGB 分量乘以 0.5。
// alpha 保持原值，避免后续混合语义被亮度缩放污染。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 1) uniform sampler2D uTexture;

const float kLinearScale = 0.5;

void main()
{
    vec4 sampled = texture(uTexture, vUv);
    oColor = vec4(sampled.rgb * kLinearScale, sampled.a);
}

#version 450

// Pass 2：水平翻转。采样 Pass 1 纹理，将 u 坐标关于 0.5 镜像，v 保持不变。
// u = 1.0 - u 即 x -> width-1-x 的像素镜像；中间纹理使用线性过滤时仍保持象限边界不作为采样点。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 1) uniform sampler2D uTexture;

void main()
{
    vec2 flippedUv = vec2(1.0 - vUv.x, vUv.y);
    oColor = texture(uTexture, flippedUv);
}

#version 450

// Pass 1：四象限图案。左上红、右上绿、左下蓝、右下白。
//
// 坐标系约定：fullscreen.vert 生成的 vUv 以帧缓冲左上角为 (0,0)，y 轴向下增长，
// 与 Vulkan 帧缓冲行号方向一致（渲染目标的第 0 行即采样时的 v = 0）。
// 因此 vUv.y < 0.5 是屏幕上半，vUv.x < 0.5 是屏幕左半。
// 输出为线性光 RGB；量化与编码留给最终 present.frag。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

const vec3 kRed   = vec3(1.0, 0.0, 0.0);
const vec3 kGreen = vec3(0.0, 1.0, 0.0);
const vec3 kBlue  = vec3(0.0, 0.0, 1.0);
const vec3 kWhite = vec3(1.0, 1.0, 1.0);

void main()
{
    bool isLeft = vUv.x < 0.5;
    bool isTop  = vUv.y < 0.5;

    vec3 color;
    if (isTop) color = isLeft ? kRed : kGreen;
    else       color = isLeft ? kBlue : kWhite;

    oColor = vec4(color, 1.0);
}

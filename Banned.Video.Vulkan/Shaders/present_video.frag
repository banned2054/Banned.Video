#version 450

// 最终视频呈现片元着色器：将缩放后的非线性视频 R'G'B' 夹取到 [0, 1] 并输出到 UNORM 呈现目标。
// 上游 YUV-to-RGB 转换已产出非线性编码视频信号，因此此处严禁再次施加 sRGB OETF，避免画面二次提亮偏灰。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uTexture;

void main()
{
    vec4 sampled = texture(uTexture, vUv);
    oColor = vec4(clamp(sampled.rgb, vec3(0.0), vec3(1.0)), 1.0);
}

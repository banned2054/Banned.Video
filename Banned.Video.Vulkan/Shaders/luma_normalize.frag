#version 450

// 亮度平面归一化片元着色器：把原始 Y 平面（R8_UNORM、R16_UNORM 或 R8G8_UNORM 打包回退）
// 解包并缩放到 [0, 1] 码值，输出 R16_SFLOAT，作为 LUMA hook 的初始 HOOKED 输入。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uPlane0;

layout(push_constant) uniform LumaNormalizePushConstants
{
    ivec2 planeSize;   // 原始亮度平面宽高（像素）
    float sampleScale; // 码值归一化系数（与 StagingFrameUploader 的 lumaSampleScale 一致）
    int packedMode;    // 0 = 原生单通道（R8/R16 UNORM），1 = R8G8_UNORM 打包高低字节
} pc;

void main()
{
    ivec2 coord = clamp(ivec2(gl_FragCoord.xy), ivec2(0), pc.planeSize - ivec2(1));

    float luma;
    if (pc.packedMode == 0)
    {
        luma = texelFetch(uPlane0, coord, 0).r * pc.sampleScale;
    }
    else
    {
        // 打包回退把高字节写在 r、低字节写在 g；先还原为整数码值，再统一按 sampleScale 归一化。
        vec2 bytes = texelFetch(uPlane0, coord, 0).rg;
        luma = (bytes.r * 255.0 + bytes.g * 65280.0) * pc.sampleScale;
    }

    oColor = vec4(luma, 0.0, 0.0, 1.0);
}
#version 450

// 最终视频呈现片元着色器：把缩放后的非线性视频 R'G'B' 夹取到 [0, 1]，叠加 64x64 蓝噪声有序抖动后输出到 UNORM 呈现目标。
// 上游 YUV-to-RGB 转换已产出非线性编码视频信号，因此此处严禁再次施加 sRGB OETF，避免画面二次提亮偏灰。
// 输入纹理与 Swapchain 同尺寸，按片元坐标 1:1 取纹素而不做插值；抖动偏移取自居中的蓝噪声查找表 [-0.5, 0.5)，
// 按屏幕整数像素坐标以 64 为周期平铺，与帧序号无关。
// 逐通道显式保住精确的 0.0 与 1.0：纯黑与纯白不随抖动偏移变化，不依赖实现相关的非整数 UNORM 舍入规则。
layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uTexture;      // Target（缩放后、与 Swapchain 同尺寸）
layout(set = 1, binding = 0) uniform sampler2D uBlueNoise;    // 64×64 R32_SFLOAT 居中偏移，[-0.5, 0.5)

layout(push_constant) uniform PresentPushConstants
{
    float ditherScale;   // 量化步长：8-bit UNORM 为 1.0 / 255.0，10-bit 为 1.0 / 1023.0
    int   ditherEnabled; // 0 = 关闭，1 = 开启
    int   reserved0;
    int   reserved1;
} pc;

void main()
{
    ivec2 pixelCoord = ivec2(gl_FragCoord.xy);
    vec3 rgb = clamp(texelFetch(uTexture, pixelCoord, 0).rgb, vec3(0.0), vec3(1.0));
    if (pc.ditherEnabled != 0)
    {
        float offset = texelFetch(uBlueNoise, pixelCoord & 63, 0).r * pc.ditherScale;
        vec3 dithered = clamp(rgb + vec3(offset), vec3(0.0), vec3(1.0));
        // 显式保住精确 0.0 与 1.0 端点，不依赖实现相关的非整数 UNORM 舍入规则。
        bvec3 keepExact = bvec3(rgb.r <= 0.0 || rgb.r >= 1.0,
                                rgb.g <= 0.0 || rgb.g >= 1.0,
                                rgb.b <= 0.0 || rgb.b >= 1.0);
        rgb = mix(dithered, rgb, keepExact);
    }
    oColor = vec4(rgb, 1.0);
}

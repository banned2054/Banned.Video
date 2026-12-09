#version 450

// 视频缩放片元着色器，支持 Bilinear 与 Catmull-Rom（Keys 1981，a = -0.5）4x4 双三次采样。
// 按归一化内容矩形执行 Letterbox/Pillarbox 映射，矩形外部输出纯黑不透明像素。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uSource;

layout(push_constant) uniform ScalePushConstants
{
    vec4  contentRect; // (minU, minV, maxU, maxV) 归一化内容矩形，外部填充纯黑
    vec2  srcSize;     // 源纹理尺寸（像素）
    vec2  dstSize;     // 目标纹理尺寸（像素）
    ivec4 options;     // x: 0 = Bilinear, 1 = CatmullRom；yzw 保留为 0
    vec2  srcOffsetUv; // MAIN 阶段 //!OFFSET 的归一化反向修正，未挂载时为 0
    vec2  reserved;    // 保留为 0
} pc;

// Keys 1981 Catmull-Rom 一维立方卷积核（a = -0.5）。
float CatmullRomWeight(float distance)
{
    float t = abs(distance);
    if (t < 1.0)
    {
        return (1.5 * t - 2.5) * t * t + 1.0;
    }

    if (t < 2.0)
    {
        return ((-0.5 * t + 2.5) * t - 4.0) * t + 2.0;
    }

    return 0.0;
}

// 计算相邻 4 个采样点（base - 1, base, base + 1, base + 2）的 Catmull-Rom 权重。
vec4 CatmullRomWeights(float f)
{
    return vec4(
        CatmullRomWeight(1.0 + f),
        CatmullRomWeight(f),
        CatmullRomWeight(1.0 - f),
        CatmullRomWeight(2.0 - f)
    );
}

void main()
{
    if (vUv.x < pc.contentRect.x || vUv.x > pc.contentRect.z ||
        vUv.y < pc.contentRect.y || vUv.y > pc.contentRect.w)
    {
        oColor = vec4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    vec2 contentUv = (vUv - pc.contentRect.xy) / max(pc.contentRect.zw - pc.contentRect.xy, vec2(1e-6));

    // MAIN 阶段的 //!OFFSET 在此完成亚像素校正：把采样坐标反向平移，使输出与源像素对齐。
    contentUv += pc.srcOffsetUv;

    if (pc.options.x == 0)
    {
        oColor = vec4(texture(uSource, contentUv).rgb, 1.0);
        return;
    }

    vec2 p = contentUv * pc.srcSize - vec2(0.5);
    ivec2 base = ivec2(floor(p));
    vec2 f = p - vec2(base);

    vec4 wx = CatmullRomWeights(f.x);
    vec4 wy = CatmullRomWeights(f.y);
    ivec2 maxCoord = max(ivec2(pc.srcSize) - ivec2(1), ivec2(0));

    vec3 accum = vec3(0.0);
    for (int iy = 0; iy < 4; ++iy)
    {
        float weightY = wy[iy];
        for (int ix = 0; ix < 4; ++ix)
        {
            ivec2 coord = clamp(base + ivec2(ix - 1, iy - 1), ivec2(0), maxCoord);
            accum += texelFetch(uSource, coord, 0).rgb * (wx[ix] * weightY);
        }
    }

    oColor = vec4(accum, 1.0);
}

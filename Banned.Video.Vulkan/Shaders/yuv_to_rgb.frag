#version 450

// YUV-to-RGB 色彩矩阵转换片元着色器。
// 支持 4:2:0 三平面与双平面布局、原生 8/16-bit 采样，以及缺失 R16_UNORM 时的 R8G8/RGBA8 字节解包回退路径。
// 输出写入 RGBA16F 中间纹理且不做 [0, 1] 夹取，保留超域与负值精度供后续管线使用。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uPlane0;
layout(set = 0, binding = 1) uniform sampler2D uPlane1;
layout(set = 0, binding = 2) uniform sampler2D uPlane2;

layout(push_constant) uniform YuvToRgbPushConstants
{
    vec4  row0AndScale; // xyz = 矩阵第 0 行，w = 样本缩放系数
    vec4  row1;         // xyz = 矩阵第 1 行，w = 色度 U 坐标修正
    vec4  row2;         // xyz = 矩阵第 2 行，w = 色度 V 坐标修正
    vec4  yuvOffset;    // xyz = (yOffset, cOffset, cOffset)，w 保留为 0
    ivec4 planeSizes;   // xy = 亮度平面宽高，zw = 色度平面宽高
    // x: 0=三平面 planar / 1=双平面 semi-planar；y: 0=原生 / 1=R8G8 回退；
    // z: 0=硬件线性色度 / 1=手动双线性色度；w: 亮度采样模式，0=直读原生平面、1=直读打包字节、2=采样 LUMA hook 输出
    ivec4 formatFlags;
    vec2  lumaOffsetUv; // LUMA hook 累积偏移的归一化修正，仅在亮度采样模式 2 下生效
} pc;

// 按整数坐标读取单点色度样本并完成解包与归一化，避免对打包高低字节执行硬件线性插值。
vec2 FetchChromaSample(ivec2 coord)
{
    ivec2 clamped = clamp(coord, ivec2(0), pc.planeSizes.zw - ivec2(1));

    if (pc.formatFlags.y == 0)
    {
        if (pc.formatFlags.x == 0)
        {
            return vec2(texelFetch(uPlane1, clamped, 0).r,
                        texelFetch(uPlane2, clamped, 0).r) * pc.row0AndScale.w;
        }

        return texelFetch(uPlane1, clamped, 0).rg * pc.row0AndScale.w;
    }

    if (pc.formatFlags.x == 0)
    {
        vec2 uBytes = texelFetch(uPlane1, clamped, 0).rg;
        vec2 vBytes = texelFetch(uPlane2, clamped, 0).rg;
        return vec2(uBytes.r * 255.0 + uBytes.g * 65280.0,
                    vBytes.r * 255.0 + vBytes.g * 65280.0) * pc.row0AndScale.w;
    }

    vec4 uvBytes = texelFetch(uPlane1, clamped, 0);
    return vec2(uvBytes.r * 255.0 + uvBytes.g * 65280.0,
                uvBytes.b * 255.0 + uvBytes.a * 65280.0) * pc.row0AndScale.w;
}

void main()
{
    // 亮度平面与色度平面的采样契约相互独立：LumaMode 2 时 uPlane0 由渲染器换成 LUMA hook 输出的归一化浮点纹理，
    // 分辨率可能不同于原始亮度平面，必须按 vUv 采样；其余模式仍按像素坐标 1:1 直读原始平面。
    float ySample;
    if (pc.formatFlags.w == 2)
    {
        ySample = texture(uPlane0, vUv + pc.lumaOffsetUv).r;
    }
    else
    {
        ivec2 lumaCoord = clamp(ivec2(gl_FragCoord.xy), ivec2(0), pc.planeSizes.xy - ivec2(1));
        if (pc.formatFlags.y == 0)
        {
            ySample = texelFetch(uPlane0, lumaCoord, 0).r * pc.row0AndScale.w;
        }
        else
        {
            vec2 yBytes = texelFetch(uPlane0, lumaCoord, 0).rg;
            ySample = (yBytes.r * 255.0 + yBytes.g * 65280.0) * pc.row0AndScale.w;
        }
    }

    vec2 chromaUv = vUv + vec2(pc.row1.w, pc.row2.w);
    vec2 cbCr;
    if (pc.formatFlags.y == 0 && pc.formatFlags.z == 0)
    {
        if (pc.formatFlags.x == 0)
        {
            cbCr = vec2(texture(uPlane1, chromaUv).r, texture(uPlane2, chromaUv).r) * pc.row0AndScale.w;
        }
        else
        {
            cbCr = texture(uPlane1, chromaUv).rg * pc.row0AndScale.w;
        }
    }
    else
    {
        // 回退路径或设备缺失 16-bit 硬件线性过滤时，先逐点解包再在浮点域手动双线性插值。
        vec2 chromaPos = chromaUv * vec2(pc.planeSizes.zw) - vec2(0.5);
        ivec2 base = ivec2(floor(chromaPos));
        vec2 frac = chromaPos - vec2(base);

        vec2 s00 = FetchChromaSample(base);
        vec2 s10 = FetchChromaSample(base + ivec2(1, 0));
        vec2 s01 = FetchChromaSample(base + ivec2(0, 1));
        vec2 s11 = FetchChromaSample(base + ivec2(1, 1));

        cbCr = mix(mix(s00, s10, frac.x), mix(s01, s11, frac.x), frac.y);
    }

    vec3 yuv = vec3(ySample, cbCr.x, cbCr.y) - pc.yuvOffset.xyz;
    vec3 rgb = vec3(
        dot(pc.row0AndScale.xyz, yuv),
        dot(pc.row1.xyz, yuv),
        dot(pc.row2.xyz, yuv)
    );
    oColor = vec4(rgb, 1.0);
}

#version 450

// HDR 转 SDR 片元着色器，与 ColorPipelineMath.TransformHdrToSdr 的 CPU 参考实现逐项一致：
//   解码到绝对线性亮度 (nits) -> maxRGB 保色相色调映射 (BT.2390 PQ 域三次 Hermite 滚降)
//   -> 跨色域时乘色域矩阵并做保亮度去饱和 -> 目标 OETF。
// 公式依据 SMPTE ST.2084、ITU-R BT.2100、ITU-R BT.2390、IEC 61966-2-1 与 ITU-R BT.1886 公开标准独立实现。
// 输入与输出同为源分辨率，按片元坐标 1:1 读取，不做插值。
layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uSource;

layout(push_constant) uniform HdrToneMapPushConstants
{
    vec4  gamutRow0AndSrcPeak;        // xyz = 色域矩阵第 0 行，w = BT.2390 滚降的内容峰值亮度 (nits)
    vec4  gamutRow1AndDstPeak;        // xyz = 色域矩阵第 1 行，w = 目标峰值亮度 (nits)
    vec4  gamutRow2AndHlgGamma;       // xyz = 色域矩阵第 2 行，w = HLG 系统伽马（CPU 按 ITU-R BT.2100 表 5 注 5f 的分段定义以双精度算好）
    vec4  minLuminanceAndHlgRefPeak;  // x = 源黑电平，y = 目标黑电平 (nits)，z = HLG OOTF 的参考显示峰值亮度 (nits)，w 保留为 0
    ivec4 flags;                      // x: 源传输函数 0=sRGB 1=BT.1886 2=PQ 3=HLG；y: 目标传输函数 0=sRGB 1=BT.1886；
                                      // z: 0=关闭 / 1=启用 BT.2390 滚降；w: 0=跳过 / 1=应用色域矩阵
} pc;

// 传输函数编码，与 Core 的 TransferFunction 枚举值一一对应。
const int kTransferSrgb   = 0;
const int kTransferBt1886 = 1;
const int kTransferPq     = 2;
const int kTransferHlg    = 3;

// SMPTE ST.2084 PQ 标准常数，以分数形式书写以保持二进制精确可表示。
const float kPqM1 = 2610.0 / 16384.0;
const float kPqM2 = 2523.0 / 4096.0 * 128.0;
const float kPqC1 = 3424.0 / 4096.0;
const float kPqC2 = 2413.0 / 4096.0 * 32.0;
const float kPqC3 = 2392.0 / 4096.0 * 32.0;

// ITU-R BT.2100 HLG OETF 常数：a、c 取标准给定值，b = 1 − 4a。
const float kHlgA = 0.17883277;
const float kHlgB = 1.0 - 4.0 * kHlgA;
const float kHlgC = 0.55991073;

// IEC 61966-2-1 sRGB EOTF：不高于 0.04045 时走线性段，负值沿线性段外推为负，不设上界。
float SrgbEotf(float code)
{
    return code <= 0.04045 ? code / 12.92 : pow((code + 0.055) / 1.055, 2.4);
}

// IEC 61966-2-1 sRGB OETF：线性光不高于 0.0031308 时走线性段。
float SrgbOetf(float linear)
{
    return linear <= 0.0031308 ? 12.92 * linear : 1.055 * pow(linear, 1.0 / 2.4) - 0.055;
}

// SMPTE ST.2084 PQ EOTF：非线性码值 -> 绝对线性亮度 (nits)，0 对应 0 nits，1 对应 10000 nits。
float PqEotf(float pqCode)
{
    float p = pow(clamp(pqCode, 0.0, 1.0), 1.0 / kPqM2);
    float numerator = max(p - kPqC1, 0.0);
    float denominator = max(kPqC2 - kPqC3 * p, 1e-12);
    return 10000.0 * pow(numerator / denominator, 1.0 / kPqM1);
}

// SMPTE ST.2084 PQ 逆 EOTF（OETF）：绝对线性亮度 (nits) -> 非线性码值。
float PqOetf(float nits)
{
    float y = pow(clamp(nits / 10000.0, 0.0, 1.0), kPqM1);
    return pow((kPqC1 + kPqC2 * y) / (1.0 + kPqC3 * y), kPqM2);
}

// ITU-R BT.2100 HLG 逆 OETF：信号值 -> 场景线性光。
float HlgInverseOetf(float hlgSignal)
{
    float signal = max(hlgSignal, 0.0);
    return signal <= 0.5 ? signal * signal / 3.0 : (exp((signal - kHlgC) / kHlgA) + kHlgB) / 12.0;
}

// ITU-R BT.2100 HLG OOTF：场景线性 RGB -> 绝对显示亮度 (nits)。
// 缩放系数取参考显示峰值 L_W，它与 BT.2390 滚降用的内容峰值相互独立；系统伽马由 CPU 以同一 L_W 预计算后经 Push Constant 传入。
vec3 HlgOotf(vec3 sceneLinearRgb, float peakNits)
{
    float y = 0.2627 * sceneLinearRgb.r + 0.6780 * sceneLinearRgb.g + 0.0593 * sceneLinearRgb.b;
    if (y <= 0.0) return vec3(0.0);

    float gain = peakNits * pow(y, pc.gamutRow2AndHlgGamma.w - 1.0);
    return gain * sceneLinearRgb;
}

// 按源传输函数把非线性 R'G'B' 解码为源色域的绝对线性亮度 (nits)。
// SDR 源的参考白（线性 1.0）与目标峰值一一对应，只做色域与传输函数转换而不改变灰阶。
vec3 DecodeToLinearNits(vec3 sourceNonLinearRgb)
{
    if (pc.flags.x == kTransferSrgb)
    {
        return vec3(SrgbEotf(sourceNonLinearRgb.r), SrgbEotf(sourceNonLinearRgb.g), SrgbEotf(sourceNonLinearRgb.b))
               * pc.gamutRow1AndDstPeak.w;
    }

    if (pc.flags.x == kTransferBt1886)
    {
        return pow(max(sourceNonLinearRgb, vec3(0.0)), vec3(2.4)) * pc.gamutRow1AndDstPeak.w;
    }

    if (pc.flags.x == kTransferPq)
    {
        return vec3(PqEotf(sourceNonLinearRgb.r), PqEotf(sourceNonLinearRgb.g), PqEotf(sourceNonLinearRgb.b));
    }

    vec3 sceneLinear = vec3(HlgInverseOetf(sourceNonLinearRgb.r),
                            HlgInverseOetf(sourceNonLinearRgb.g),
                            HlgInverseOetf(sourceNonLinearRgb.b));
    return HlgOotf(sceneLinear, pc.minLuminanceAndHlgRefPeak.z);
}

// ITU-R BT.2390 PQ 域 EETF：源峰值不高于目标峰值时原样透传，否则经膝点与三次 Hermite 样条滚降压入目标范围。
float ApplyBt2390ToneMap(float sourceNits, float sourcePeakNits, float targetPeakNits, float sourceMinNits, float targetMinNits)
{
    if (sourcePeakNits <= targetPeakNits) return max(sourceNits, 0.0);

    float sourcePqMin = PqOetf(sourceMinNits);
    float span = max(PqOetf(sourcePeakNits) - sourcePqMin, 1e-6);
    float normalizedTargetMax = (PqOetf(targetPeakNits) - sourcePqMin) / span;
    float normalizedSource = (PqOetf(max(sourceNits, 0.0)) - sourcePqMin) / span;

    // 膝点 KS = 1.5·maxLum − 0.5 取标准原式，不钳制：KS 为负时整个源区间都在滚降段内，样条仍单调并恰好止于 maxLum。
    float kneeStart = 1.5 * normalizedTargetMax - 0.5;
    float rolledOff = normalizedSource;
    if (normalizedSource > kneeStart && normalizedSource < 1.0)
    {
        float t = (normalizedSource - kneeStart) / (1.0 - kneeStart);
        float t2 = t * t;
        float t3 = t2 * t;

        rolledOff = (2.0 * t3 - 3.0 * t2 + 1.0) * kneeStart
                  + (t3 - 2.0 * t2 + t) * (1.0 - kneeStart)
                  + (-2.0 * t3 + 3.0 * t2) * normalizedTargetMax;
    }
    else if (normalizedSource >= 1.0)
    {
        rolledOff = normalizedTargetMax;
    }

    // 目标黑电平高于源黑电平时抬升黑位：先把滚降结果钳到 [0, 1]，否则偶次幂会把低于源黑位的输入反向抬高；
    // 再以 minLum 为下限保证单调（minLum ≤ 1/4 时下限不起作用，与标准式逐值一致）。
    float normalizedTargetMin = (PqOetf(targetMinNits) - sourcePqMin) / span;
    float lifted = rolledOff;
    if (normalizedTargetMin > 0.0)
    {
        float capped = clamp(rolledOff, 0.0, 1.0);
        lifted = max(capped + normalizedTargetMin * pow(1.0 - capped, 4.0), normalizedTargetMin);
    }

    return PqEotf(lifted * span + sourcePqMin);
}

// 保亮度去饱和：向灰轴插值消除负分量并压回超 1 分量，全程保持 BT.709 亮度不变。
vec3 ApplyLuminancePreservingDesaturation(vec3 linearRgb)
{
    float luma = 0.2126 * linearRgb.r + 0.7152 * linearRgb.g + 0.0722 * linearRgb.b;
    if (luma <= 0.0) return vec3(0.0);

    vec3 rgb = linearRgb;

    float minComponent = min(rgb.r, min(rgb.g, rgb.b));
    if (minComponent < 0.0)
    {
        // 向灰轴 (Y, Y, Y) 插值到最小分量恰好为 0；亮度是分量的线性组合，插值前后保持不变。
        float t = luma / (luma - minComponent);
        rgb = vec3(luma) + t * (rgb - vec3(luma));
    }

    float maxComponent = max(rgb.r, max(rgb.g, rgb.b));
    if (maxComponent > 1.0)
    {
        // 亮度本身已达到或超过 1、无法在保持亮度的前提下压回时，退化为钳制。
        if (luma >= 1.0 || maxComponent <= luma) return clamp(rgb, vec3(0.0), vec3(1.0));

        // 消除负分量后最大分量可能被抬过 1，以同样方式把最大分量恰好压到 1。
        float scale = (1.0 - luma) / (maxComponent - luma);
        rgb = vec3(luma) + scale * (rgb - vec3(luma));
    }

    return clamp(rgb, vec3(0.0), vec3(1.0));
}

// 源色域绝对线性 RGB (nits) -> BT.709 归一化线性 RGB：取三通道最大值经 BT.2390 EETF 后按同一比例缩放三个通道，
// 因此暗部与中灰无色偏、高光滚降不偏色。源与目标原色相同（跳过色域矩阵）时不做任何色域类去饱和：
// 关闭滚降即按目标峰值归一化后逐通道硬裁切，开启滚降时 maxRGB 等比缩放的结果本身已落在 [0, 1]。
vec3 ApplyHdrToneMap(vec3 linearRgbNits)
{
    vec3 clamped = max(linearRgbNits, vec3(0.0));
    float peak = max(clamped.r, max(clamped.g, clamped.b));
    if (peak <= 1e-6) return vec3(0.0);

    float targetPeak = pc.gamutRow1AndDstPeak.w;
    float mappedPeak = pc.flags.z != 0
        ? ApplyBt2390ToneMap(peak, pc.gamutRow0AndSrcPeak.w, targetPeak, pc.minLuminanceAndHlgRefPeak.x, pc.minLuminanceAndHlgRefPeak.y)
        : peak;

    // 三通道按同一比例缩放后再除以目标峰值归一化，缩放系数对暗部与高光一致。
    vec3 normalized = clamped * (mappedPeak / (peak * targetPeak));

    if (pc.flags.w == 0) return clamp(normalized, vec3(0.0), vec3(1.0));

    vec3 inTargetGamut = vec3(dot(pc.gamutRow0AndSrcPeak.xyz, normalized),
                              dot(pc.gamutRow1AndDstPeak.xyz, normalized),
                              dot(pc.gamutRow2AndHlgGamma.xyz, normalized));

    return ApplyLuminancePreservingDesaturation(inTargetGamut);
}

// 按目标传输函数（sRGB 或 BT.1886）把 BT.709 线性 RGB 编码为非线性码值。
vec3 EncodeTargetTransfer(vec3 linearRgb)
{
    if (pc.flags.y == kTransferBt1886)
    {
        return pow(max(linearRgb, vec3(0.0)), vec3(1.0 / 2.4));
    }

    return vec3(SrgbOetf(linearRgb.r), SrgbOetf(linearRgb.g), SrgbOetf(linearRgb.b));
}

void main()
{
    vec3 sourceRgb = texelFetch(uSource, ivec2(gl_FragCoord.xy), 0).rgb;
    vec3 linear709 = ApplyHdrToneMap(DecodeToLinearNits(sourceRgb));
    oColor = vec4(EncodeTargetTransfer(linear709), 1.0);
}

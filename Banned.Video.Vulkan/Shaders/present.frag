#version 450

// 最终 Pass：把 Pass 3 的线性 RGB 编码为 SDR sRGB 分量后写入 UNORM 呈现目标。
//
// 编码采用 IEC 61966-2-1 / ITU-R BT.709 定义的 sRGB 分段 OETF（公开标准公式）：
//   V = 12.92 * L                          , L <= 0.0031308
//   V = 1.055 * pow(L, 1/2.4) - 0.055      , L >  0.0031308
// 其中 L 为线性光分量。呈现目标为 UNORM，故先夹取到 [0,1]；负值按 0 处理。
layout(location = 0) in vec2 vUv;

layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 1) uniform sampler2D uTexture;

const float kSrgbLinearSegmentEnd   = 0.0031308;
const float kSrgbLinearSegmentScale = 12.92;
const float kSrgbPowerScale         = 1.055;
const float kSrgbPowerExponent      = 1.0 / 2.4;
const float kSrgbPowerOffset        = 0.055;

vec3 EncodeSrgb(vec3 linearColor)
{
    vec3 clamped = clamp(linearColor, vec3(0.0), vec3(1.0));
    vec3 lower   = clamped * kSrgbLinearSegmentScale;
    vec3 higher  = kSrgbPowerScale * pow(clamped, vec3(kSrgbPowerExponent)) - kSrgbPowerOffset;

    // 逐分量选择：GLSL 没有逐分量条件表达式，用 mix 以 0/1 掩码实现。
    bvec3 useLinear = lessThanEqual(clamped, vec3(kSrgbLinearSegmentEnd));
    return mix(higher, lower, vec3(useLinear));
}

void main()
{
    vec4 sampled = texture(uTexture, vUv);
    oColor = vec4(EncodeSrgb(sampled.rgb), sampled.a);
}

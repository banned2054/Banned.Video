#version 450

// 去色带片元着色器：在源分辨率的非线性 RGB 域上，以单次全屏绘制做多轮随机旋转正交对称 4 点采样，
// 依据三重保边度量平滑低位深色带，同时保留细线文字与阶跃边缘。
// 单 Pass 约束：全部轮次都从未修改的输入 uSource 采样，保边基准固定为原始中心像素 srcCenter，
// 各轮按权重融合为一次输出，源域 Ping-Pong 只翻转一次。
// 采样位置由像素坐标与轮次索引的确定性整数哈希决定，与帧序号无关，静态帧不产生随时间蠕动的噪点。
// 算法与 ColorPipelineMath.ApplyDeband 的 CPU 参考逐项一致。
layout(location = 0) out vec4 oColor;

layout(set = 0, binding = 0) uniform sampler2D uSource;

layout(push_constant) uniform DebandPushConstants
{
    vec2  srcSize;     // 源纹理宽度、高度（像素）
    vec2  invSrcSize;  // 1.0 / srcSize
    float threshold;   // 归一化保边阈值 [0.001, 0.25]
    float range;       // 基础采样半径（源像素单位）[1, 64]
    int   iterations;  // 单 Pass 内的多半径采样轮数 [1, 4]
    uint  seed;        // 空间哈希种子（默认 0u）
} pc;

// PCG-RXS-M-XS-32 确定性整数哈希（M. E. O'Neill 公开算法）：不依赖三角函数精度，
// 全部乘加按模 2^32 回绕，与 CPU 参考逐位一致。
uint PcgHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word  = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

// 旋转角上限取 MathF.PI / 2f 的 float 值（并非精确的 π/2），与 CPU 参考使用的常数逐位一致。
const float kHalfPi = 1.5707963705062866;

// 逐通道差异取 RGB 最大值，统一为标量度量，避免彩色细节出现通道分离。
float MaxComponent(vec3 value)
{
    return max(value.r, max(value.g, value.b));
}

void main()
{
    ivec2 coord = ivec2(gl_FragCoord.xy);
    vec3 srcCenter = texelFetch(uSource, coord, 0).rgb;
    vec2 center = (vec2(coord) + 0.5) * pc.invSrcSize;

    vec3 accumColor = vec3(0.0);
    float accumWeight = 0.0;
    float maxWeight = 0.0;

    // 阈值下限只用于防止除零。
    float edgeThreshold = max(pc.threshold, 1e-6);

    for (int i = 0; i < pc.iterations; i++)
    {
        // 两次哈希分别给出面积均匀圆盘半径与旋转角的均匀随机数；低 24 位除以 2^24 可被 float 精确表示。
        uint h0 = PcgHash(uint(coord.x) + PcgHash(uint(coord.y) + PcgHash(uint(i) * 1664525u + pc.seed)));
        float uR = float(h0 & 0x00FFFFFFu) / 16777216.0;
        uint h1 = PcgHash(h0 ^ 0x9E3779B9u);
        float uTheta = float(h1 & 0x00FFFFFFu) / 16777216.0;

        // 第 i 轮的最大半径按轮次线性放大，让大半径轮次负责较宽的色带；旋转角限于一个象限即可覆盖全部方向。
        float maxRadius = pc.range * float(i + 1);
        float radius = max(1.0, sqrt(uR) * maxRadius);
        float theta = uTheta * kHalfPi;

        // 偏移在源像素坐标空间内严格正交等长，再按 invSrcSize 换算为归一化 UV 偏移。
        vec2 delta1Px = vec2(radius * cos(theta), radius * sin(theta));
        vec2 delta2Px = vec2(-radius * sin(theta), radius * cos(theta));
        vec2 delta1 = delta1Px * pc.invSrcSize;
        vec2 delta2 = delta2Px * pc.invSrcSize;

        // 以当前像素中心为原点取旋转正交的对称 4 点；越界一侧由采样器的 CLAMP_TO_EDGE 夹取到边缘纹素。
        vec3 s0 = texture(uSource, center + delta1).rgb;
        vec3 s1 = texture(uSource, center - delta1).rgb;
        vec3 s2 = texture(uSource, center + delta2).rgb;
        vec3 s3 = texture(uSource, center - delta2).rgb;

        vec3 mean = (s0 + s1 + s2 + s3) * 0.25;

        // 三重保边度量：均值偏差捕获孤立杂点，对称对中点偏差捕获沿单一轴延伸的细线，最大单点偏差捕获阶跃边缘。
        vec3 deltaAvg = abs(srcCenter - mean);
        vec3 deltaMid = max(abs((s0 + s1) * 0.5 - srcCenter), abs((s2 + s3) * 0.5 - srcCenter));
        vec3 deltaMax = max(max(abs(srcCenter - s0), abs(srcCenter - s1)),
                            max(abs(srcCenter - s2), abs(srcCenter - s3)));

        float m = max(max(MaxComponent(deltaAvg) / edgeThreshold, MaxComponent(deltaMid) / edgeThreshold),
                      MaxComponent(deltaMax) / (2.0 * edgeThreshold));

        // SmoothStep 在端点处精确：m <= 0.5 时权重为 1，m >= 1 时权重为 0。
        float t = clamp((m - 0.5) / 0.5, 0.0, 1.0);
        float w = 1.0 - t * t * (3.0 - 2.0 * t);

        accumColor += w * mean;
        accumWeight += w;
        maxWeight = max(maxWeight, w);
    }

    // 全部轮次被拒收时保留原始中心像素；否则按最大通过权重，把中心像素与通过轮次的加权均值混合。
    vec3 result = accumWeight > 1e-6 ? mix(srcCenter, accumColor / accumWeight, maxWeight) : srcCenter;
    oColor = vec4(result, 1.0);
}

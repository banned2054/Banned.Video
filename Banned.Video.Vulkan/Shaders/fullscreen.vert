#version 450

// 无顶点缓冲：以 3 顶点超大三角形覆盖全屏，顶点完全由 gl_VertexIndex 推导。
//   索引 0 → uv(0,0) / clip(-1,-1)
//   索引 1 → uv(2,0) / clip( 3,-1)
//   索引 2 → uv(0,2) / clip(-1, 3)
// 调用约定：以 vertexCount = 3、instanceCount = 1、无顶点缓冲绘制；三角形覆盖可视区域，
// 因此 vUv 在屏幕内单调覆盖 0..1。
//
// 坐标约定：Vulkan 的 NDC y 轴向下（gl_Position.y = -1 为帧缓冲顶边），故 vUv.y = 0 对应帧缓冲顶行，
// vUv 以屏幕左上角为原点、行主序向下增长，与渲染目标的行号方向一致。
// pattern.frag 依据这一约定把 vUv.y < 0.5 解释为屏幕上半。
layout(location = 0) out vec2 vUv;

void main()
{
    vec2 uv = vec2(float((gl_VertexIndex << 1) & 2), float(gl_VertexIndex & 2));
    vUv = uv;
    gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0);
}

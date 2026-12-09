# M5 mpv `.hook` 编译器与动态多 Pass 渲染图设计

M5 在 M1–M4 的 Vulkan 1.1 底座、帧上传、色彩矩阵、去色带、HDR 转 SDR 色调映射、Bicubic 缩放与蓝噪声抖动管线之上，补齐 **mpv `.hook` 用户着色器解析、RPN 表达式求值、GLSL 450 改写、`shaderc` 运行时编译与动态多 Pass 渲染图**。用户可在运行时加载外部标准 `.hook` / `.glsl` 着色器（如 FSRCNNX、Anime4K），引擎自动识别 `LUMA` 与 `MAIN` 挂接点并在固定管线的正确阶段执行。[项目总计划](../../PLAN.md#4-6-个大里程碑)

---

## 1. 目标与项目职责边界

M5 严格按 [PLAN.md](../../PLAN.md#3-固定渲染管线数据流) 的固定管线顺序，落地 **Stage 0.5（`LUMA` `.hook`，YUV→RGB 之前）** 与 **Stage 3（`MAIN` `.hook`，Deband 之后、HDR 色调映射与缩放之前）**：

```text
[Stage 0]   YUV/P010 Staging Upload        CPU -> staging buffer -> Y/UV 平面纹理
    |
[Stage 0.5] mpv .hook (LUMA)               若存在激活 LUMA Pass：先归一化 Y 平面至 [0,1] R16F，
    |                                      再执行 LUMA 多 Pass（支持 //!WIDTH/HEIGHT 升采样）；
    |                                      未挂载或全部 //!WHEN 为假时直通原 Y 平面
[Stage 1]   YUV-to-RGB Matrix              Y 与 UV 独立采样参数与尺寸 -> 源域 RGBA16F
    |
[Stage 2]   Deband                         随机对称 4 点采样 -> 源域 RGBA16F
    |
[Stage 3]   mpv .hook (MAIN)               作用于 RGB 域，支持多 Pass //!SAVE / //!BIND / //!WHEN
    |                                      -> RGBA16F（未挂载或全部 //!WHEN 为假时直通）
[Stage 4]   HDR EOTF + BT.2390 + Gamut + OETF -> RGBA16F
    |
[Stage 5]   Bicubic Scaling (Catmull-Rom)  -> 目标分辨率 RGBA16F
    |
[Stage 6]   Blue-Noise Dithering + Present -> Swapchain UNORM
```

| 项目 | M5 职责与目录归属 |
| --- | --- |
| `Banned.Video.Core` | `Models/`：新增 `MpvHookModels.cs`（`MpvHookStage`、`MpvHookPass`、`MpvHookShader`、`RpnToken`、`HookEvaluationContext`、`HookDiagnostic` 等）与 `HookShaderSet.cs`（不可变着色器快照与只在内容变化时递增的世代号，供 `SetHookShaders` 与渲染图失效判定共用）；`Utils/`：新增 `MpvHookParser`（`[GeneratedRegex]` + `ReadOnlySpan<char>` 零分配切片解析）与 `RpnEvaluator`（`stackalloc` 零堆分配逆波兰求值器）；`Services/`：`IVideoRenderEngine` 新增 `SetHookShaders` 契约。 |
| `Banned.Video.Vulkan` | `Utils/`：新增 `VulkanGlsl450Rewriter`（将 mpv `.hook` Pass 改写为显式 `set = 0` UBO + 纹理绑定的 Vulkan GLSL 450，同时提供 `vec2` 与 `float` 标量 `<NAME>_texOff` 重载）；`Services/`：新增 `ShadercCompiler`（`[LibraryImport]` 调用 `shaderc_shared` + SHA-256 SPIR-V 缓存）与 `VulkanRenderGraph`（管理 `LUMA` / `MAIN` 动态多 Pass 执行、当帧顺序 `//!SAVE` 纹理环境、`//!WHEN` 依赖裁剪、安全换图与延迟释放），并集成至 `VulkanRenderer`、`StagingFrameUploader`（分离 Y/UV 采样模式与尺寸）与 `VulkanRenderEngine`；`Shaders/`：新增 `luma_normalize.frag`（仅在激活 `LUMA` hook 且 Y 平面需解包/缩放归一化时将 Y 归一化至 `R16_SFLOAT` `[0, 1]`）并升级 `yuv_to_rgb.frag`。 |
| `Banned.Video.Avalonia` | `Presentation/Controls/VideoView.cs` 仅增加薄转发方法/属性以传递已解析的 `MpvHookShader` 列表，不引入解析或编译逻辑。 |
| `Banned.Video.Sandbox` | `Presentation/Views/MainWindow.axaml(.cs)` 与 `Services/SelfTestRunner.cs`：外部 `.hook`/`.glsl` 加载/清除 UI 与 `--hook=<path>` CLI 参数，展示已加载 Pass、SHA-256 摘要、引擎世代与解析/建图诊断；`--selftest` 每条结果附 hook 现场（激活状态、输出尺寸、重建次数），报告末尾附 `[HOOK]` 汇总行。`--selftest` 包含 20 项 hook 专项断言，详见 §5.2。 |
| `Banned.Video.Tests` | 新增 `MpvHookParserTests`、`RpnEvaluatorTests`、`VulkanGlsl450RewriterTests`、`ShadercCompilerTests`、`HookShaderSetTests`、`HookTextureEnvironmentTests`、`HookGraphPlannerTests` 与 `HookShaderCompilationTests`，对指令解析、RPN 求值、标量/向量 `texOff` GLSL 编译、`spirv-val --target-env vulkan1.1` 校验、改写→编译接缝、当帧 `//!SAVE` / `//!WHEN` 依赖拓扑做严格断言。 |

**硬性约束**：

- **协议洁净室与零打包**：严禁在仓库中打包或嵌入任何第三方 `.hook` / `.glsl` 脚本（如 Anime4K、FSRCNNX）；NUnit 与沙盒自检所需测试着色器只能在测试代码中由运行时临时生成或置入未跟踪目录。严禁逐行翻译 `libplacebo` / `mpv` LGPL 源码。
- **Vulkan 1.1 核心集**：严禁使用 `VK_KHR_dynamic_rendering` 或 `VK_KHR_synchronization2`，所有布局转换使用显式 `vkCmdPipelineBarrier`，复用 `RenderPassCache` 与 `VkFramebuffer` 缓存，Debug 下 Validation Layer 零 Error / 零 Warning。
- **NativeAOT 与热路径零分配**：`MpvHookParser` 使用 `[GeneratedRegex]`；`ShadercCompiler` 使用 `[LibraryImport]`（禁用运行时反射与动态 `DllImport` 编组）；`RpnEvaluator` 与 `VulkanRenderGraph` 每帧录制热路径严格 `0 B/frame`。
- **双语文档注释**：公开 API 必须带中英双语 `<para>` XML 文档注释，遵循 `AGENTS.md` §4 与 `Docs/code-style.md`。
- **命名对照**：本文以 `VulkanRenderGraph` 指代"外部 `.hook` 的动态多 Pass 执行图"这一职责；实现中的类型名为 `VulkanHookStageGraph`（单阶段执行图）与 `VulkanRenderer.Hooks.cs`（阶段装配、失效判定与资源生命周期），不存在名为 `VulkanRenderGraph` 的类型。阅读正文时请按此对照。

---

## 2. 首版支持子集与 `Banned.Video.Core` 公开契约

### 2.1 首版支持的 mpv `.hook` 子集与诊断规则

为保证行为确定、无隐式失效，M5 明确规定支持的 mpv `.hook` 子集及未支持指令的处理方式：

| 指令 / 特性 | M5 支持状态 | 语义与诊断行为 |
| --- | --- | --- |
| `//!HOOK` | **支持 `LUMA`、`MAIN`** | 识别标准阶段名（`LUMA`、`MAIN`、`MAINPRESUB`、`CHROMA`、`NATIVE`、`OUTPUT` 等），阶段名匹配不区分大小写（mpv 上游按字节精确比较，此为本项目的兼容性扩展）。其中 `MAINPRESUB` 按 `MAIN` 处理。一个 Pass 的代码体之前可以出现多条 `//!HOOK`，其阶段按出现顺序累加到同一 Pass 的 `Stages`，原始写法同步记录到 `StageNames`。`RGB` 是 YUV→RGB 之前的原始源平面，**不映射到 `MAIN`**，而是归为 `Unknown`。非 `LUMA`/`MAIN` 的阶段一律保留并产出诊断，诊断文本包含源码中的原始阶段名：已知但不支持的 `Chroma`/`Native`/`Output` 记 `Info`，未知阶段名记 `Warning`；这些阶段在构建执行序列时跳过。 |
| `//!BIND` | **支持（除 `NATIVE`）** | 支持单行多名称及多行累加（`HOOKED`、`LUMA`、`MAIN` 及同阶段先前 `//!SAVE` 的命名纹理）。若引用当前阶段尚未产生的缺失纹理，跳过该 Pass 并记录诊断。**`//!BIND NATIVE` 不支持**：M5 不额外生成 RGB 转换前合并的源色彩空间纹理，解析到 `//!BIND NATIVE`（名称按不区分大小写匹配）时在**解析期**抛出 `NotSupportedException`（含行号）（`NATIVE.w` / `NATIVE.h` 仍可作为原始视频帧尺寸变量在 RPN 中查询）。 |
| `//!SAVE` | **支持** | 指定输出纹理名；未指定时默认 `"HOOKED"`。按 Pass 执行顺序更新当帧映射；`"HOOKED"` 与当前阶段主名（`LUMA` 或 `MAIN`）共享同一当前阶段纹理槽。 |
| `//!WIDTH` / `//!HEIGHT` | **支持（建图期）** | RPN 求值确定输出尺寸；依赖建图期可确定的尺寸变量（`OUTPUT`、`NATIVE`、`HOOKED`、`LUMA`、`MAIN` 及已 `//!SAVE` 纹理）。表达式若包含运行期变量（`frame` / `random` / `pos` / `time`），因无法在建图期解析，**在解析期抛出 `NotSupportedException`**。 |
| `//!WHEN` | **支持（建图期）** | RPN 求值，按 mpv 手册规定**非零且非 `NaN` 为真**（`val != 0.0 && !double.IsNaN(val)`）；依赖建图期可确定的尺寸变量。表达式若包含运行期变量（`frame` / `random` / `pos` / `time`），因无法在建图期裁剪，**在解析期抛出 `NotSupportedException`**（这些变量仍保留为 GLSL uniform 供代码体使用）。 |
| `//!COMPONENTS` | **解析并支持 `0..4`，但执行图不按通道裁剪** | `0` 表示跟随 `HOOKED`（源或阶段默认）的通道数。执行图的所有中间纹理统一为 `R16G16B16A16_SFLOAT`，声明 `1` / `2` / `3` 不会真正减小纹理格式；建图期为每个这类 Pass 产出 `Warning` 诊断，明确"未按通道裁剪、未使用通道保持为 0"，而不是让脚本以为通道已裁剪。`4` 与 `0` 不产生诊断。 |
| `//!OFFSET` | **支持** | 支持 `//!OFFSET <x> <y>`（数值像素偏移）与 `//!OFFSET ALIGN`（先用继承的累积偏移修正当前 Pass 对 `HOOKED` 槽的采样坐标，再将输出累积偏移归零）。两者互斥：同一 Pass 内后出现的 `//!OFFSET` 覆盖先出现的语义（`ALIGN` 覆盖数值偏移，数值偏移也覆盖 `ALIGN`），不会同时置位。偏移描述本 Pass 引入到输出的位移：仅在覆盖 `CurrentStageSlot` 时按缩放比例累积，写入 `//!SAVE TMP` 等旁路纹理时忽略。`LUMA` 阶段的累积偏移在 **Stage 1（`yuv_to_rgb`）前**对齐 `Y` 与 `UV`；`MAIN` 阶段的累积偏移在 **Stage 5（`scale`）** 校正。 |
| `//!DESC` | **支持** | 记录 Pass 描述文本用于诊断与 UI 展示。 |
| `//!COMPUTE` | **不支持（显式报错）** | 解析到 `//!COMPUTE` 时立即抛出 `NotSupportedException`（附 Pass 描述与行号），不做静默忽略，也不在模型中留下任何"计算着色器"状态，因此 `MpvHookPass` 不含 `IsCompute` 字段。 |
| `//!TEXTURE` / `//!PARAM` | **不支持（显式报错）** | 解析器识别指令名；遇到 `//!TEXTURE`（静态 LUT）或 `//!PARAM`（动态参数）时抛出 `NotSupportedException`（附指令名与行号），避免静默编译失败。 |

解析器还需接受真实脚本中常见的文件级排版细节，规则如下：

- 文件开头的 UTF-8 BOM 会先被剥离，再进入逐行解析，不参与指令匹配。
- 首个 `//!HOOK` 之前的 `//` 注释行（典型如 GPL / MIT 授权头）直接跳过；首个 `//!HOOK` 之前出现其他非注释内容仍然失败。
- 指令行行尾的 `//` 注释会被剥离后再解析参数。
- **块注释内的 `//!` 仍按指令解析**：解析器与 mpv 上游一致，逐行只看行首 `//!` 前缀，不维护 GLSL 块注释状态。因此 `/* ... //!BIND FOO ... */` 这种"注释掉的指令"会被当真执行，可能改变绑定集合或在 `NATIVE` 时报错。这是与 mpv 相同的已知行为，不视为缺陷；编写脚本时不要把指令写在块注释里。
- 进入代码体之后只允许 `//!HOOK` 与 `//!DESC`，其余头部指令出现在代码体之后抛出 `FormatException`。
- 只有注释、没有实际 GLSL 语句的代码体视为缺失代码体。

### 2.2 `MpvHookModels`（`Banned.Video.Core/Models/MpvHookModels.cs`）

```csharp
namespace Banned.Video.Core.Models;

/// <summary>
///     <para>mpv <c>.hook</c> 着色器 Pass 的挂接阶段。</para>
///     <para>Hook stage at which an mpv <c>.hook</c> shader pass attaches.</para>
/// </summary>
public enum MpvHookStage
{
    Unknown = 0,
    Luma = 1,
    Main = 2,
    Chroma = 3,
    Native = 4,
    Output = 5,
}
```

核心不可变模型：

| 类型 | 关键字段与职责 |
| --- | --- |
| `MpvHookPass` | `Description`（`//!DESC`）、`LineNumber`（该 Pass 首个 `//!HOOK` 的行号，从 1 开始，供诊断定位）、`Stages`（`IReadOnlyList<MpvHookStage>`）、`StageNames`（与 `Stages` 一一对应的原始阶段名，保留源码大小写，供诊断显示；解析器保证等长，但公开 `init` 不强制，消费方必须容忍其长度小于 `Stages`）、`Bindings`（`IReadOnlyList<string>`，模型默认空数组，解析器在未声明 `//!BIND` 时补入 `HOOKED`）、`SaveTarget`（`//!SAVE`，默认 `"HOOKED"`）、`WidthExpression` / `WidthTokens`、`HeightExpression` / `HeightTokens`、`WhenExpression` / `WhenTokens`、`Components`（`0` 表示跟随 `HOOKED` 的通道数）、`OffsetX` / `OffsetY` / `OffsetAlign`（`//!OFFSET`）、`SourceBody`。 |
| `MpvHookShader` | `Name`（文件名或逻辑名）、`SourceHash`（SHA-256 十六进制摘要）、`Passes`（`IReadOnlyList<MpvHookPass>`）、`Diagnostics`（解析期产出的 `IReadOnlyList<HookDiagnostic>`，含不支持阶段的 `Info` / `Warning` 提示）。 |
| `HookEvaluationContext` | `readonly record struct`，向 `RpnEvaluator` 提供建图期纹理尺寸上下文：`OutputWidth`/`Height`、`NativeWidth`/`Height`、`HookedWidth`/`Height`、`LumaWidth`/`Height`、`MainWidth`/`Height` 及已 `//!SAVE` 命名纹理尺寸查询。 |

### 2.3 `MpvHookParser`（`Banned.Video.Core/Utils/MpvHookParser.cs`）

使用 `[GeneratedRegex]` + `ReadOnlySpan<char>` 逐行切片解析（禁止在解析热路径使用 `string.Split` / `Substring`）：

1. **Pass 切分规则**：按 mpv `.hook` 规范，代码体之前的连续 `//!` 指令组属于同一 `MpvHookPass`，其中每行 `//!HOOK` 只贡献一个阶段名并累加到该 Pass 的 `Stages`；一旦当前 Pass 已有 GLSL 代码体，下一个 `//!HOOK` 才开启新的 `MpvHookPass`。
2. **明确拒绝未支持特性**：识别到 `//!COMPUTE`、`//!TEXTURE`、`//!PARAM` 时在解析或校验阶段明确抛出 `NotSupportedException`（含行号与指令名），防止静默错误编译。
3. **错误处理**：缺失 `//!HOOK` 或无有效 GLSL 代码体的非法输入抛出 `FormatException`（含行号与原因）。具体规则：
   - 解析前剥离文件开头的 UTF-8 BOM；
   - 跳过首个 `//!HOOK` 之前的 `//` 注释行（授权头等），但出现其他非注释内容仍按非法输入失败；
   - 剥离指令行行尾的 `//` 注释后再解析参数；
   - 代码体之后只允许 `//!HOOK` 与 `//!DESC`，其他头部指令出现在代码体之后抛出 `FormatException`；
   - 只有注释、没有实际 GLSL 语句的代码体按缺失代码体处理。

### 2.4 `RpnEvaluator`（`Banned.Video.Core/Utils/RpnEvaluator.cs`）

分两阶段：**加载期预编译**（`Compile(ReadOnlySpan<char>) -> RpnToken[]`）与 **建图期零分配求值**（`Evaluate(ReadOnlySpan<RpnToken>, in HookEvaluationContext) -> double`）：

- **栈容量**：求值期使用 `stackalloc double[64]`，严格零托管堆分配。
- **支持字面量与变量**：
  - 数值字面量（整数、浮点、`pi`）。
  - 纹理尺寸属性：`<NAME>.w`、`<NAME>.width`、`<NAME>.h`、`<NAME>.height`（支持 `HOOKED`、`LUMA`、`MAIN`、`NATIVE`、`OUTPUT` 及任意同阶段先前 `//!SAVE` 的命名纹理；引用未定义的纹理尺寸时求值为 `0.0`）。
- **支持运算符与函数**：
  - 算术：`+`、`-`、`*`、`/`、`%`、`pow`、`sqrt`、`exp`、`log`、`abs`、`floor`、`ceil`、`round`、`min`、`max`、`clamp`、`mix`、`step`、`smoothstep`、`sin`、`cos`、`tan`。
  - 比较：`>`、`<`、`>=`、`<=`、`=`、`==`、`!=`。
  - 逻辑：`!`、`not`、`and`、`or`、`xor`、`&`、`|`。
  - 栈操作：`dup`、`exch`、`pop`。
- **布尔判定约定**：用于 `//!WHEN` 时，**非零且非 `NaN` 视为 `true`**（`result != 0.0 && !double.IsNaN(result)`），`0.0` 或 `NaN` 视为 `false`。因此非有限值里 `+Inf` 与 `-Inf` 为真，只有 `NaN` 为假。这是**本项目的建图期约定**，与 mpv / libplacebo 在 RPN 求值中把非有限中间结果直接判为非法运算的做法不同；采用该约定是为了让建图期求值保持确定性且不因单个 Pass 的表达式异常而整份脚本失败。同一约定也作用于 `not`：`NaN not` 求值为 `1`，而 mpv 的 C 语义 `!NaN` 为 `0`。
- **舍入语义**：`round` 使用银行家舍入（`MidpointRounding.ToEven`），恰好居中时取最近的偶数；需要向上/向下取整时使用 `ceil` / `floor`。
- **运行期变量不参与建图期求值**：`frame`、`random`、`pos`、`time` 属于 GLSL 运行期输入（其中 `frame` / `random` 以 uniform 形式提供）；若它们出现在 `//!WIDTH`、`//!HEIGHT` 或 `//!WHEN` 表达式中，解析器在建图期无法解析而**显式抛出 `NotSupportedException`**，不做静默跳过。

### 2.5 `IVideoRenderEngine` 契约扩展（`Banned.Video.Core/Services/IVideoRenderEngine.cs`）

为保持 `VideoRenderOptions` 纯值类型（`readonly record struct`，无托管引用字段）与 `IVideoRenderEngine` 单一后端抽象：

```csharp
/// <summary>
///     <para>设置当前激活的 mpv <c>.hook</c> 着色器列表；传空集合表示清除所有外部着色器。</para>
///     <para>Sets the active mpv <c>.hook</c> shaders; passing an empty list clears all external hook shaders.</para>
/// </summary>
void SetHookShaders(IReadOnlyList<MpvHookShader> shaders);
```

- 未调用或传入空列表时，管线与 M4 完全一致，零额外 Pass 开销。

---

## 3. GLSL 450 改写与 `shaderc` 编译（`Banned.Video.Vulkan`）

### 3.1 `VulkanGlsl450Rewriter`（`Banned.Video.Vulkan/Utils/VulkanGlsl450Rewriter.cs`）

将单个 `MpvHookPass` 的 GLSL 代码体改写为兼容 [fullscreen.vert](../../Banned.Video.Vulkan/Shaders/fullscreen.vert)（`layout(location = 0) in vec2 vUv;`）的 Vulkan GLSL 450 片元着色器：

1. **固定头部与输出**：
   ```glsl
   #version 450
   layout(location = 0) in vec2 vUv;
   layout(location = 0) out vec4 oFragColor;
   ```
2. **Uniform Buffer Object（`set = 0, binding = 0`）**：
   - 采用 `std140` UBO 避免多 `//!BIND` 时超出 Vulkan 1.1 最低保证的 128 字节 Push Constant 上限：
     ```glsl
     layout(std140, set = 0, binding = 0) uniform HookUniforms {
         vec4 uOutputInfo;       // xy = OUTPUT_size, zw = OUTPUT_pt
         vec4 uFrameInfo;        // x = float(frame), y = random, zw = uAlignOffset (仅 //!OFFSET ALIGN 时为 -accumOffset，否则 0)
         vec4 uTexInfo[16];      // xy = <NAME>_size, zw = <NAME>_pt
     } uHook;
     ```
3. **纹理绑定与宏/重载注入（`set = 0, binding = 1..N`）**：
   - 按 `pass.Bindings` 去重分配 `binding = 1, 2, ...`，声明 `layout(set = 0, binding = i) uniform sampler2D uTex_<i>;`。
   - **同时提供 `vec2` 与 `float` 标量 `<NAME>_texOff` 重载**，解决诸如 FSRCNNX 中 `HOOKED_texOff(0)` 传入标量 `0` 在 Vulkan GLSL 450 下编译失败的问题（`int` 可隐式转 `float`，`ivec2` 可隐式转 `vec2`）；常规 Pass 中 `<NAME>_pos` 为 `vUv`，仅当 Pass 声明 `//!OFFSET ALIGN` 时对 `CurrentStageSlot` 别名加上 `uHook.uFrameInfo.zw * <NAME>_pt` 以消费继承的累积偏移：
     ```glsl
     #define <NAME>_size (uHook.uTexInfo[idx].xy)
     #define <NAME>_pt   (uHook.uTexInfo[idx].zw)
     #define <NAME>_pos  (vUv + uHook.uFrameInfo.zw * <NAME>_pt) // 非 ALIGN 且非当前槽时 uFrameInfo.zw == 0
     #define <NAME>_mul  (1.0)
     #define <NAME>_rot  mat2(1.0, 0.0, 0.0, 1.0)
     vec4 <NAME>_tex(vec2 pos) { return texture(uTex_<i>, pos); }
     vec4 <NAME>_texOff(vec2 off) { return texture(uTex_<i>, <NAME>_pos + off * <NAME>_pt); }
     vec4 <NAME>_texOff(float off) { return texture(uTex_<i>, <NAME>_pos + vec2(off) * <NAME>_pt); }
     ```
   - 全局宏：`#define OUTPUT_size (uHook.uOutputInfo.xy)`、`#define OUTPUT_pt (uHook.uOutputInfo.zw)`、`#define frame int(uHook.uFrameInfo.x)`、`#define random (uHook.uFrameInfo.y)`。
4. **入口包装**：
   - 剥离源码中可能存在的旧 `#version` 声明，尾部追加：
     ```glsl
     void main()
     {
         oFragColor = hook();
     }
     ```

### 3.2 `ShadercCompiler`（`Banned.Video.Vulkan/Services/ShadercCompiler.cs`）

- **NativeAOT 互操作**：全部采用 `[LibraryImport("shaderc_shared", ...)]` 声明 C API，禁用运行时反射与动态编组。
- **目标环境**：强制设置 `shaderc_target_env_vulkan` + `shaderc_env_version_vulkan_1_1` 及性能优化等级 `shaderc_optimization_level_performance`。
- **跨平台原生库解析**：通过 `NativeLibrary.SetDllImportResolver` 按顺序探测：
  1. 应用目录旁路随附库（`shaderc_shared.dll` / `libshaderc_shared.so` / `libshaderc_shared.dylib`）；
  2. `VULKAN_SDK` / `VK_SDK_PATH` 环境变量下的 `Bin/`（Windows）或 `lib/`（Unix）；
  3. Windows 下 `C:\VulkanSDK\<最高版本>\Bin\shaderc_shared.dll`；
  4. 系统默认动态库搜索路径。
  同时记录实际加载的原生库路径供诊断与验收核查。
- **SPIR-V 哈希缓存**：以 `SHA256(rewrittenGlsl)` 为键缓存编译后的 `uint[]` SPIR-V 字节码（内存缓存 + 可选本地磁盘缓存目录）。

---

## 4. `LUMA` 归一化、Stage 1 解耦与动态渲染图

### 4.1 10-bit `LUMA` 输入归一化与 Stage 1 Y/UV 解耦

现有 [yuv_to_rgb.frag](../../Banned.Video.Vulkan/Shaders/yuv_to_rgb.frag) 与 [StagingFrameUploader](../../Banned.Video.Vulkan/Services/StagingFrameUploader.cs#L241) 对原生 `YUV420P10LE`（码值 `0..1023` 存于 `R16_UNORM`，采样值为 `raw / 65535`）与 `R8G8_UNORM` 打包回退依赖统一的 `pc.row0AndScale.w` 缩放与字节解包。若让外部 `LUMA` hook 直接采样 `uPlane0`，会导致 10-bit 亮度读错（原生仅 `1023/65535`，打包仅读到低字节）。

为此 M5 规定如下洁净解耦方案：

1. **前置 Y 归一化 Pass（`luma_normalize.frag`）**：
   - 仅当存在至少一个激活的 `LUMA` Pass 时执行；未挂载 `LUMA` hook 时完全跳过，保持 M4 零开销。
   - 读取 `uPlane0`（支持 `R8_UNORM`、`R16_UNORM`、`R8G8_UNORM` 打包回退），按 `StagingFrameUploader` 的 `lumaSampleScale` 解包并输出**范围扩展前的归一化码值 `[0, 1]`** 到 `VK_FORMAT_R16_SFLOAT`（与 `VulkanTexturePool` / `VulkanRenderGraph` 同帧槽管理）。
   - 该 `R16_SFLOAT` 纹理作为 `LUMA` stage 的初始 `HOOKED` / `LUMA` 输入（支持硬件 `Linear` 采样）。
2. **Stage 1（`yuv_to_rgb.frag`）分离 Y 与 UV 采样契约**：
   - `yuv_to_rgb.frag` 拆分为独立的 Y 与 UV 参数（Push Constant 由 96 字节扩展到 **104 字节**，仍在 128 字节上限内）：
     - `lumaMode`（对应着色器 `formatFlags.w`）：`0` = 直读 `uPlane0` 原生、`1` = 直读 `uPlane0` `R8G8` 打包回退、`2` = 采样来自 `LUMA` hook 的归一化浮点纹理（`vUv` 采样，无需解包或额外码值缩放，支持 `LUMA` 升采样后的不同分辨率）。
     - `lumaOffsetUv`（`vec2`，新增 8 字节）：`LUMA` 累积偏移归一化后的反向修正，仅在 `lumaMode == 2` 时生效。
     - `chromaMode` 与 `chromaSampleScale`：独立控制 `uPlane1`/`uPlane2` 的原生/打包/手动双线性采样与 `10-bit` 缩放系数，不再与 Y 共用。
     - `planeSizes.xy` 仍表示亮度目标/输入参考尺寸，`planeSizes.zw` 表示色度平面尺寸。
   - **描述符集选择**：`lumaMode == 2` 时，Stage 1 改绑渲染器自建的三平面描述符集（`binding 0` 写入 `LUMA` 输出视图，`binding 1/2` 首次使用该帧槽时用 `vkCopyDescriptorSet` 从上传器描述符集复制），不新增 `set = 1`、也不改变无 hook 时的管线布局。无 hook 时仍直接绑定上传器描述符集，管线与 M4 完全一致。

### 4.2 跨阶段尺寸传递、当帧 `//!SAVE` 统一槽位与 `//!OFFSET` 累积

1. **跨阶段尺寸传递契约**：
   - **Stage 0.5（`LUMA`）→ Stage 1**：`LUMA` 最终输出尺寸 `(lumaOutW, lumaOutH)` 决定 Stage 1 的亮度采样分辨率（Stage 1 按 `vUv` 采样该尺寸的 Y，并按原始 `chromaSize` 采样 UV）。Stage 1 与 Stage 2 仍在源分辨率域（`desc.Width × desc.Height`）的 `RGBA16F` 上执行，`LUMA` 升采样只改变亮度采样源纹理的分辨率，不改变源域纹理尺寸——这样做是为了保持 Stage 2 Deband 的采样半径与 M4 语义一致。
   - **Stage 3（`MAIN`）→ Stage 4 & Stage 5**：`MAIN` 最终输出尺寸 `(mainOutW, mainOutH)` 成为 Stage 4（`hdr_tonemap`）与 Stage 5（`scale.frag`）的实际采样纹理尺寸。若 Stage 4 开启且该尺寸与源尺寸不同，Stage 4 写入独立的 `RGBA16F` 后置纹理；尺寸相同时写回源域 Ping-Pong，不额外分配。**Stage 5（`scale.frag`）的 `pc.srcSize` 必须传入 `(mainOutW, mainOutH)`**（确保 `Catmull-Rom` 的 `texelFetch` 覆盖完整放大纹理），而 **`ComputeLetterboxRect` 继续使用源视频显示宽高比（`desc.Width, desc.Height`）**，避免中间非等比缩放（如 `640×360 -> 1280×360`）在 16:9 窗口中误增黑边。
2. **统一当前阶段纹理槽（`CurrentStageSlot`）**：
   - `TextureEnv` 为当前阶段维护唯一主槽 `CurrentStageSlot`，**`"HOOKED"` 与阶段主名（`LUMA` 阶段为 `"LUMA"`，其余为 `"MAIN"`）始终指向同一 `CurrentStageSlot`**。
   - 无论脚本写 `//!SAVE HOOKED` 还是显式 `//!SAVE MAIN` / `//!SAVE LUMA`，只要目标匹配当前阶段主名或 `"HOOKED"`，Pass 完成后即同步更新 `CurrentStageSlot`；后续 Pass 的 `//!BIND HOOKED`、`//!BIND MAIN` 与默认 `//!WIDTH`/`//!HEIGHT`（`HOOKED.w` / `HOOKED.h`）一律解析到该最新纹理及尺寸。
   - 初始状态：`LUMA` 阶段 `CurrentStageSlot` 为归一化 Y 纹理；`MAIN` 阶段 `CurrentStageSlot` 为 Stage 2（或 Stage 1）输出 `RGBA16F`（`LUMA` 保留为 `LUMA` 阶段最终输出）；`NATIVE.w/h` 为原始未缩放视频帧尺寸 `desc.Width × desc.Height`（`//!BIND NATIVE` 按 §2.1 显式报错）。
   - 覆盖判定按目标**槽**而不是 `SaveTarget` 字符串：未声明 `//!SAVE`（模型默认 `HOOKED`）、显式 `//!SAVE HOOKED`、`//!SAVE MAIN` / `//!SAVE LUMA` 在对应阶段都覆盖 `CurrentStageSlot`；只有其他名称（如 `//!SAVE TMP`）属于旁路写入，不改变 `CurrentStageSlot`、也不累积 `//!OFFSET`。
   - **`LUMA` 作为 `MAIN` 阶段的外部槽**：`LUMA` 阶段的最终输出在 `MAIN` 阶段开始前已存在，因此以"外部槽"形式注入 `MAIN` 的纹理环境与绑定表，使 `//!HOOK MAIN` + `//!BIND HOOKED LUMA` 成立（§2.1 把 `LUMA` 列为可绑定名）。注入是条件的：仅当 `LUMA` 阶段确有可执行 Pass 时注入；否则 `//!BIND LUMA` 按缺失纹理级联跳过并记录 `Warning`。
     - **尺寸同源要求**：`LUMA.w` / `LUMA.h` 的求值结果与 `//!BIND LUMA` 实际采样的纹理必须取自 `LUMA` 链的**同一个**末尾节点（同样的输出宽高）。规划器在 `MAIN` 阶段检测到 `LUMA` 外部槽时，以槽尺寸作为 `LUMA.w/h` 的求值来源，覆盖调用方传入的 `lumaOutputWidth/Height`；调用方同时应把该尺寸作为入参传入，使两条通道一致。
     - 注入顺序：外部槽先写入绑定表，随后 `"HOOKED"` 与阶段主名覆盖同名项，保证主槽语义优先。
3. **逐 Pass 依赖、读写分离与 `//!OFFSET` 分阶段对齐**：
   - 先用当前 `TextureEnv` 求值 `//!WHEN`（非零且非 `NaN` 为真）。若为假，跳过该 Pass 且不更新 `TextureEnv` 与偏移。
   - 解析 `//!BIND` 时全部从**Pass 执行前的 `TextureEnv` 快照**获取输入，确保 `//!BIND MAIN` + `//!SAVE MAIN` 读旧纹理、写新分配的独立 `VkImage`，不存在同图读写冲突。若依赖的命名纹理不存在（例如被前序 `//!WHEN` 跳过），当前 Pass 级联跳过并记录诊断。
   - **`//!OFFSET` 分阶段累积与校正**（`LUMA` 与 `MAIN` 各自独立维护 `accumOffset`，单位为当前阶段纹理像素）：
     - 写入 `//!SAVE TMP` 等旁路纹理时忽略 `//!OFFSET`（不改变 `accumOffset`）。
     - 覆盖 `CurrentStageSlot` 时**先按输出/输入缩放比把继承偏移换算到新的像素单位，再叠加本 Pass 声明的位移**：`accumOffset = new Vector2(accumOffset.X * sx + ox, accumOffset.Y * sy + oy)`（`sx, sy` 为输出/输入缩放比）。未声明数值 `//!OFFSET` 的覆盖式 Pass 等价于 `ox = oy = 0`，仍需执行缩放——否则继承偏移会停留在旧像素单位，同一亚像素位移在不同尺寸的纹理上代表不同的物理位移（跨脚本串联时尤其明显）。
     - 覆盖 `CurrentStageSlot` 且为 `//!OFFSET ALIGN` 时：先在当前 Pass 通过 `uHook.uFrameInfo.zw = -accumOffset` 修正对 `CurrentStageSlot` 的采样坐标，然后将 `accumOffset` 归零（`Vector2.Zero`）。`ALIGN` 优先于数值偏移。
     - **`LUMA` 偏移在 Stage 1 前对齐**：Stage 1（`yuv_to_rgb.frag`）采样 `LUMA` 输出纹理时加上 `-lumaAccumOffset / lumaOutSize`（使 `Y` 与 `UV` 在 `vUv` 对齐后再做矩阵转换，不把亮度-色度错位带入 RGB）。
     - **`MAIN` 偏移在 Stage 5 校正**：Stage 5（`scale.frag`）按 `-mainAccumOffset / mainOutSize` 修正 `contentUv` 完成亚像素对齐。
   - **跨脚本串联**：同一阶段的多个脚本按加载顺序串联，后一个脚本的规划以上一个脚本的 `AccumulatedOffset` 作为初始值（`Plan` 的 `initialAccumulatedOffset`），因此前序脚本引入的位移不会因后续脚本重新从零起算而丢失。

### 4.3 图失效追踪、可恢复诊断回退与延迟释放

`VulkanRenderGraph` 的预编译描述符集直接引用外部 `VkImageView`，因此**图失效判定必须跟随所有实际输入资源与配置**：

1. **完整失效指纹（Invalidation Key）**：
   - `HookShaderGeneration`（`SetHookShaders` 版本号）；
   - `UploaderGpuGeneration`（`StagingFrameUploader.RebuildGpuResources` 每次重建递增，覆盖同分辨率 `NV12 -> P010` 切换与 `ForcePacked10BitFallback` 开关）；
   - `SourcePoolGeneration` 与 `SourceExtent` / `TargetExtent`；
   - `DebandParameters.NeedsPass`（决定 Stage 3 `MAIN` 读取源域 Ping-Pong 0 还是 1）。
2. **先建后换、可恢复失败走诊断通道（不中断 `VideoView` 调度）**：
   - 在 [VulkanRenderEngine.RenderFrame](../../Banned.Video.Vulkan/Services/VulkanRenderEngine.cs#L441) 等待当前帧槽 Fence 之后、`vkAcquireNextImageKHR` **之前**检查并重建渲染图。
   - **调用顺序**：由引擎在调用 `RebuildHookGraph` **之前**执行 `vkDeviceWaitIdle()`；`RebuildHookGraph` 内部只负责"把新图建成、替换当前图、销毁旧图"。因此"确认所有旧提交完成"先于"销毁旧图资源"，两者语义等价于先建后换。
   - **情况 A（热换脚本失败，且输入资源未重建、旧图 `VkImageView` 引用仍存活）**：在临时状态构建新图失败时，**不向 `RenderFrame` 抛出异常**（避免 `VideoView` 停止渲染计时器），改为写入诊断信息、**记住失败的请求指纹**（避免逐帧重复编译），并继续使用仍有效的旧图呈现；构建成功时先替换当前图，再销毁旧图资源。
   - **情况 B（输入资源已重建、旧图指向的 `VkImageView` 已销毁，且新图创建失败）**：若新输入与基础管线资源已就绪，**不抛异常、走诊断通道记录错误与失败指纹，并回退至 M4 基础管线成功呈现当前帧**（严禁沿用已悬垂的旧图）。
   - **情况 C（上传器或基础源资源本身重建失败）**：无法安全呈现任何管线时，在 `vkAcquireNextImageKHR` **之前**中止该帧并向上报错。
   - **旧图可用性判据**：源域资源是否被显式失效（`InvalidateHookGraph`）以及 Deband 开关、源尺寸、输出尺寸是否与旧图记录一致。着色器世代**不参与**该判定——热换脚本失败时旧图的 `VkImageView` 本就仍然存活，正是情况 A 要复用的对象。
   - **失败指纹**：`(世代, Deband 开关, 源宽高, 输出宽高)` 六元组。同指纹重入时不再尝试建图；`InvalidateHookGraph()` 会清空失败指纹，使"输入已变"必定重新尝试。
3. **热路径零分配（`0 B/frame`）**：
   - 建图完成后生成扁平 `CompiledPassNode[]`，`RenderFrame` 录制期仅写入已持久映射的 UBO 指针、执行显式 `vkCmdPipelineBarrier`、`vkCmdBeginRenderPass`、`vkCmdDraw(3, 1, 0, 0)`，全程零托管堆分配。
4. **建图期尺寸与绑定校验（护栏，必须先于任何 `VkImage` 创建）**：
   - `RpnEvaluator` 对未定义命名纹理（如 `NATIVE_CROPPED.w`、拼写错误的 `TMP.w`）按契约求值 `0.0`，解析器不做拦截；因此 `VulkanRenderGraph` 在求值 `//!WIDTH` / `//!HEIGHT` 后**必须校验结果**：非有限值、`< 1` 或超出设备 `maxImageDimension2D` 时，跳过该 Pass 并产出 `HookDiagnosticSeverity.Error` 诊断（带 Pass 索引与原始表达式），不得创建 0 宽/0 高 `VkImage` 或把非法尺寸传给 `vkCmdDraw`。
   - `//!BIND` 引用当前 `TextureEnv` 中不存在的名称时，Pass 级联跳过并记录 `Warning` 诊断；若被跳过的是覆盖 `CurrentStageSlot` 的最后一个 Pass，则当前阶段输出回退为执行前纹理，不改变后续 Stage 的尺寸契约。

---

## 5. 测试与沙盒验收标准

### 5.1 NUnit 单元测试（`Banned.Video.Tests`）

- `MpvHookParserTests`：覆盖单/多 Pass 切分、全部支持指令解析、`//!COMPUTE`/`//!TEXTURE`/`//!PARAM` 显式报错、非法格式报错；并覆盖真实脚本排版细节：首个 `//!HOOK` 前的授权注释头与 UTF-8 BOM、同一 Pass 内多行 `//!HOOK` 累加阶段、`//!BIND NATIVE` 解析期拒绝、代码体之后出现头部指令报错、`//!COMPONENTS 0` 跟随 `HOOKED`、`//!WIDTH`/`//!HEIGHT`/`//!WHEN` 含运行期变量时解析期拒绝、指令行行尾 `//` 注释剥离、仅含注释的代码体按缺失处理，以及不支持阶段产出的 `HookDiagnostic` 级别。
- `RpnEvaluatorTests`：覆盖算术/比较/逻辑/数学函数、栈操作、纹理尺寸变量、`//!WHEN` 非零为真（含负数 `-1` 为真、`0`/`NaN` 为假）及异常表达式。
- `VulkanGlsl450RewriterTests` & `ShadercCompilerTests`：
  - 验证生成 GLSL 含 `#version 450`、`set = 0` UBO、`<NAME>_texOff(vec2)` 与 `<NAME>_texOff(float)` 双重载；
  - 验证 `//!OFFSET ALIGN` 的 `uFrameInfo.zw` 只进入 `HOOKED` 与当前阶段主名（`LUMA` / `MAIN`）的 `_pos`，旁路命名纹理保持 `vUv`；
  - 验证与注入宏同名的绑定（`OUTPUT` / `frame` / `random`）被显式拒绝；绑定上限 15 的两侧边界（15 个成功、16 个报错）各有断言；
  - 验证 SHA-256 哈希缓存命中与错误源码诊断信息。
- `HookShaderCompilationTests`：**改写器与编译器的接缝端到端覆盖**。用 `MpvHookParser` 解析两 Pass `MAIN` 脚本（`//!SAVE TMP` + 下游 `//!BIND TMP`）与 `LUMA` 脚本，逐 Pass 改写后交给 `ShadercCompiler` 编译，断言 SPIR-V magic number，并用 **`spirv-val --target-env vulkan1.1`** 校验产出（不再只是字符串包含关系）；另断言同一 Pass 重复改写得到相同文本并命中同一份编译缓存。
- `HookGraphPlannerTests`：验证当帧 `//!SAVE` 统一槽位更新（含 `//!BIND MAIN` + `//!SAVE MAIN` 读写分离及后续 Pass 读到新图与新尺寸）、`//!WHEN` 跳过导致下游缺失 `//!BIND` 时级联跳过、`//!WHEN OUTPUT.w MAIN.w / 1.2 >` 这类真实脚本条件确实随呈现目标尺寸与阶段尺寸的比值变化（若 `OUTPUT` 退化为源尺寸该用例会失败）、`//!OFFSET` 在 `SAVE MAIN` 累积与 `SAVE TMP` 忽略的规则，以及 `//!COMPONENTS` 1..3 的"未按通道裁剪"警告。

### 5.2 真窗口与外部真实脚本验收（`Banned.Video.Sandbox`）

常驻 `--selftest` 先运行主窗口的常规验收，再在同一选定显示器上的专用小窗口运行 20 项 `M5_` 检查。主窗口先释放表面并隐藏，专项窗口复用同一 Vulkan 引擎；截图前以原生窗口命中测试确认视频区属于专项窗口。尺寸按显示器实际 DPI 换算，取证同时核对 VideoView 与 Swapchain 的物理像素范围。专项脚本在内存生成，外部 `--hook` 的诊断在移交表面前记录。报告的 `[SHADERC]` 行给出编译次数、缓存未命中计数、实际库路径和动态代码支持状态。Debug 检查验证层，默认 Release 将该项记为 `[SKIP]`。

真窗口的真实脚本联调、冷编译结果和持续保留的范围见 §6。

1. **沙盒自动化 `--selftest`（运行时临时生成洁净室脚本，不入库）**：
   - **恒等 `LUMA` hook 精度验收**：分别在 `YUV420P`、`NV12`、`YUV420P10LE`（原生 + 强制 `R8G8_UNORM` 回退）与 `P010`（原生 + 强制 `R8G8_UNORM` 回退）上运行恒等 `LUMA` hook，对比原管线像素误差在容差内（证明 10-bit 归一化与 Stage 1 Y/UV 解耦正确）。
   - **跨阶段尺寸传递、执行计数与 `//!WHEN` 跳过验收**：使用临时生成的 `2×` `LUMA`/`MAIN` 多 Pass（含 `//!BIND MAIN` + `//!SAVE MAIN`）脚本，在 `2×` 目标下断言实际执行 Pass 数、Stage 1/4/5 实际输出与采样尺寸（确认 `Catmull-Rom` 采到完整放大纹理而非左上四分之一），在 `1×` 目标下断言 `//!WHEN` 条件跳过。
   - **亚像素 `//!OFFSET` 与 `ALIGN` 验收**：使用带色度边缘的测试帧与带数值 `//!OFFSET`（及后接 `//!OFFSET ALIGN`、对比 `//!SAVE TMP` 忽略）的 `LUMA` / `MAIN` 测试脚本，验证 `LUMA` 偏移在 Stage 1 与色度准确对齐（无亮度-色度错位）、`MAIN` 偏移由 Stage 5 准确校正，且非等比 `MAIN` 缩放（如 `640×360 -> 1280×360`）不破坏源视频显示宽高比 Letterbox。
   - **输入换代失败回退拆分断言与同分辨率切换稳定性**：挂载 hook 状态下切换 `NV12 -> P010`、切换 `ForcePacked10BitFallback`、开关 `DebandEnabled`，并分别断言两个注入失败场景：① 仅新图创建失败且基础资源就绪时，走诊断通道记录错误并按 M4 基础管线成功呈现（不抛异常中断 `VideoView`）；② 基础源资源也失败时，必须在 `vkAcquireNextImageKHR` 前结束该帧；全程 Validation Layer 0 Error / 0 Warning。
   - **零分配验收**：挂载多 Pass `.hook` 后连续 80 帧稳态渲染保持 `0 B/frame`。
2. **外部真实脚本联调与 NativeAOT 无 SDK 环境验收**：
   - 固定外部参考脚本版本与 SHA-256（仅本地联调，不入库）：
     - `FSRCNNX_x2_8-0-4-1.glsl`（`LUMA`：`2×` 目标验证执行与出图、`1×` 验证跳过、`texOff(0)` 编译通过）；
     - `Anime4K_Upscale_CNN_x2_S.glsl`（`MAIN`：`//!BIND MAIN` + `//!SAVE MAIN`、`2×` 验证执行与出图、`1×` 验证跳过）。
   - **`win-x64` NativeAOT 无 SDK 空缓存验收**：发布 `win-x64` NativeAOT 产物，将 `shaderc_shared.dll` 置于应用旁路目录、清空 `VULKAN_SDK`/`VK_SDK_PATH` 与 SPIR-V 缓存，运行 `--selftest` 报告并同时断言：**首次编译实际发生**（缓存未命中计数 > 0）、**实际加载 DLL 路径为旁路目录**（而非 `C:\VulkanSDK\...`）、以及**进程退出码为 `0`**。

---

## 6. Windows 验收记录

### 6.1 常驻自检与像素证据

- 2026-12-09 在 2560×1600、150% 缩放副屏运行。Debug 常驻自检 123 通过、0 失败、0 跳过，新增 `M5_` 专项 20/20；进程退出码 0，Vulkan Validation Layer 零错误、零警告。NUnit 763/763。报告 `Debug-副屏常驻自检-正式.txt`。
- 六条恒等 LUMA 路径的最大 RGB 误差为 1 LSB，2× 最近邻回采对 57,600 个像素全幅保值，双线性按两个轴上的 `[1,6,1]/8` 参考核对照，最大误差 1 LSB。LUMA OFFSET、ALIGN、MAIN 的 Bilinear/Catmull-Rom 偏移与旁路 SAVE 均完成像素比对。
- 1× 与 2× 目标的 WHEN 实际剪枝、跨阶段写回、色调映射后的非对称覆盖及非等比 MAIN 的画幅保持均通过。NV12→P010、强制打包与 Deband 开关分别触发一次换图；双阶段稳态至少 80 帧零托管分配。A/B 回退包含与旧效果和基础管线的逐像素对照。C 以超过设备上限的输入触发上传校验，失败帧在获取 Swapchain 图像前中止，随后恢复合法帧的呈现。

### 6.2 真实脚本及 NativeAOT

- 未修改的 `FSRCNNX_x2_8-0-4-1.glsl`（SHA-256 前缀 `e800dbc5`，LUMA 14 Pass）和 `Anime4K_Upscale_CNN_x2_S.glsl`（前缀 `4c53ec2e`，MAIN 5 Pass）均用 320×180 固定输入作真窗口对照。实际视频区与 Swapchain 同为 640×360 时，两个脚本均生成 2× 输出并呈现，分别有 174,919 和 192,315 个截图像素区别于无 hook 参考；回到 320×180 后各自全部按 `WHEN` 剪除，呈现画面与无 hook 参考逐像素一致。两份报告的验证层均零错误、零警告。
- 同一副屏启动 `win-x64` NativeAOT 沙盒，环境变量与 PATH 中的 SDK 条目已清除。用自制两 Pass 脚本验证冷编译，`[SHADERC]` 记录 `dynamicCodeSupported=False`、两次未命中和两次编译，实际加载发布目录旁路的 `shaderc_shared.dll`。120 通过、0 失败、4 跳过，退出码 0。宿主保留已安装的 SDK，本次路径与编译计数验证了运行时使用的旁路库。报告 `NativeAOT-副屏冷编译自检-正式.txt`。

### 6.3 保留项

- Stage 1 与 Stage 2 固定在源分辨率域，符合本阶段契约。把 LUMA hook 的 2× 空间细节保留到最终呈现需另行评估跨阶段尺寸契约。
- Deband 细线名义码值回归固定在无外部 hook 的基线。自制 LUMA 2× 双线性回采在原笔画位置降低峰值，已由专项对称卷积参考覆盖。

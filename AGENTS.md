# AGENTS.md

> 本文件是 `Banned.Video` 仓库的最高优先级行为规范。
> **每个新会话的第一件事：完整读取本文件。** 若本文件与任何其他文档、注释、口头约定冲突，以本文件为准。

---

## 0. 项目一句话定位

`Banned.Video` 是一个以 **Apache-2.0 协议** 发布的、基于 **.NET 10 NativeAOT** 与 **Vulkan 1.1 核心集** 的原生高画质视频渲染引擎，兼容 mpv `.hook` 着色器，内置 BT.2390 色调映射、去色带与蓝噪声抖动管线。

---

## 1. 文档与计划管理规范（强制）

文档分层固定如下，不得新增平行的"总计划"文件：

| 位置 | 角色 | 维护规则 |
| --- | --- | --- |
| `AGENTS.md`（根目录） | 最高优先级行为规范 | 仅在工程铁律变化时由人工确认后修改。每次新会话必须先读。 |
| `PLAN.md`（根目录） | 全局架构与大局里程碑总表 | **只**记录顶层目标、模块边界、核心契约、各 Milestone 状态（`[ ]` / `[x]`）。保持精炼，禁止把实现细节、调试记录、临时 TODO 堆进去。 |
| `Docs/` | 阶段详细设计与多语言 README | 进入某一里程碑开发时，为该里程碑或子系统单独编写文档，例如 `Docs/M1-VulkanBase.md`、`Docs/M5-MpvHookSpec.md`。实现细节、接口草案、验收步骤写在这里。**同时用于存放非英文 README**（见下）。 |
| `Docs/Archive/` | **只读归档目录** | 已完成的阶段小计划、阶段总结、被废弃的旧方案统一移入此处。**禁止修改或删除该目录下的任何历史文件**，仅供回溯参考。 |

README 语言约定：

- 根目录 `README.md` 为**英文版**主 README，是本项目对外展示与入门文档的唯一入口。
- 其他语言版本放在 `Docs/` 下，文件名带语言代码，例如 `Docs/README.zh-CN.md`、`Docs/README.ja.md`。
- 非英文 README 是英文版的翻译；内容变更时以英文版为准并同步更新各语言版本。
- `Docs/` 根目录下**不设** `Docs/README.md` 索引文件，避免与上述语言版 README 命名冲突。

工作流硬性要求：

1. 开始一个 Milestone 前，先在该 Milestone 对应的 `Docs/*.md` 写清设计、接口、验收标准，再写代码。
2. 该 Milestone 完成后，将其 `Docs/*.md` 移入 `Docs/Archive/`，并在 `PLAN.md` 中把对应任务标记为 `[x]`。
3. 任何"以后再做"的想法只能写进 `PLAN.md` 的延后项清单，不得散落在代码注释里形成隐形待办。

---

## 2. 协议合规与洁净室（Clean-Room）开发铁律

1. 本项目以 **Apache-2.0 协议** 发布，所有提交进仓库的代码必须可被 Apache-2.0 兼容地再分发。
2. **严禁逐行翻译 LGPL 源码（包括但不限于 `libplacebo`）**。即使换成 C#、调整结构、加入 SIMD 或 NativeAOT，只要保留了上游受著作权保护的实现表达，分发时仍受原许可约束。所有色彩变换、色调映射、去色带、抖动与缩放算法，必须依据公开技术标准独立实现（洁净室）：
   - ITU-R BT.2390（HDR 色调映射与 EETF 滚降）
   - SMPTE ST.2084（PQ EOTF/OETF）
   - ITU-R BT.601 / BT.709 / BT.2020 标准矩阵与传输函数
   - 公开文献中的 Catmull-Rom 样条（Bicubic 缩放）
   - 蓝噪声/有序抖动的公开构造方法
3. 允许阅读标准文本、论文、mpv 手册与 API 文档，并用自制测试样例做行为对照；**禁止复制、改写、逐行翻译任何 LGPL/GPL 实现**。提交前自查：本段代码的数学推导来源是否为公开标准或独立推导。后续集成 FFmpeg 解复用/解码时，FFmpeg 本身严格按所用 LGPL 构建的许可要求分发。
4. **严禁在仓库中打包第三方 `.hook` / `.glsl` 脚本**（如 Anime4K、FSRCNNX 等）。引擎只提供解析与编译能力，由用户在运行时自行加载本地外部着色器文件。测试所需的外部着色器只能放在未跟踪目录或由测试运行时临时生成。

---

## 3. 现代 .NET 10 工程与架构硬约束

### 3.1 发挥原生 .NET 10 技术优势（禁止" C 语言翻译腔"）

- **100% 兼容 NativeAOT 与 Trimming**：禁止运行时反射（`Type.GetType`、`Activator.CreateInstance`、基于反射的序列化）与 `System.Linq.Expressions` 动态编译。
- 文本与 `.hook` 解析强制使用 `[GeneratedRegex]` 源生成器 + `ReadOnlySpan<char>` 零分配切片；禁止在解析热路径使用 `string.Split` / `Substring`。
- 色彩矩阵、BT.2390 曲线预计算、合成测试帧生成充分利用 `Span<T>`、`stackalloc`、`System.Numerics` / SIMD 向量化。
- 每帧渲染热路径（录制 CommandBuffer、更新 PushConstant/UBO、Swapchain 呈现）严格 **零堆分配（Zero-GC）**：不 new 托管对象、不闭包捕获、不 LINQ、不字符串拼接。
- 集合与缓冲区优先使用 `ArrayPool<T>` / 预分配池 / `CollectionsMarshal`，避免逐帧 GC 压力。

### 3.2 严格锁定 Vulkan 1.1 核心集

- 底层绑定使用 **`Vortice.Vulkan`**（与原生规范 1:1 映射）。
- **严禁使用 Vulkan 1.2/1.3 才进入核心的特性**：
  - 禁止 `VK_KHR_dynamic_rendering` / `vkCmdBeginRendering`
  - 禁止 `VK_KHR_synchronization2` / `vkCmdPipelineBarrier2`
- 必须使用经典的 `VkRenderPass` + `VkFramebuffer` 缓存，以及标准 `vkCmdPipelineBarrier` 管理图像布局转换。
- Debug 构建必须开启 Vulkan Validation Layer，要求 **零 Error / 零 Warning**。

### 3.3 架构解耦（多 UI 框架与未来原生 Metal 后端）

- 零图形 API 与零 UI 依赖的代码必须放在 `Banned.Video.Core`：色彩数学、配置结构、`NativeSurfaceHandle`、`MpvHookParser`、`RpnEvaluator`、`SyntheticTestBench`、帧与色彩元数据模型。
- GPU 后端通过粗粒度接口 `IVideoRenderEngine` 暴露。**不做过度设计、碎片化的微粒 RHI 抽象层**：只在"整帧渲染"这一层抽象，不为每个 Buffer/Descriptor 造抽象。
- **`Banned.Video.Vulkan` 严禁引用任何 UI 框架包**（Avalonia / WPF / WinForms / Uno），只通过 `Core` 定义的原生句柄/共享纹理呈现目标与 UI 层解耦。
- UI 框架适配必须收拢在独立的薄适配包中（首版为 `Banned.Video.Avalonia`，锁定 Avalonia `12.*`；未来可扩展 `Wpf` / `WinForms` / `Uno`）。为满足在视频上方叠加半透明 UI（控制栏、OSD、字幕、弹幕）的需求，引擎架构支持**双呈现模式**：直出 Swapchain 模式（零拷贝最低延迟）与**共享显存合成模式（无 Airspace 遮挡）**。
- 平台基线：Windows / Linux 原生 Vulkan 1.1；Android 参考 API 29+（首版可用 Mono AOT，共享库保持 NativeAOT/Trimming 兼容）；macOS 与 iOS 过渡期共用 **MoltenVK**（经 `CAMetalLayer`），不引入 WebGPU；后期补齐原生 `Banned.Video.Metal` 时，`Core` 不得出现任何 Vulkan 类型。

### 3.4 精度与固定渲染管线顺序

- 多 Pass 中间纹理默认 `VK_FORMAT_R16G16B16A16_SFLOAT`；单通道 `R16_SFLOAT`、双通道 `R16G16_SFLOAT`。
- 10-bit 帧（`P010` / `YUV420P10LE`）上传前必须探测 `VK_FORMAT_R16_UNORM` 支持，不支持时自动回退至 `R8G8_UNORM` 打包采样。
- **固定管线顺序不可颠倒**（注意 `LUMA` 与 `MAIN` 按 mpv 语义分处 YUV→RGB 转换前后）：

  ```
  YUV/P010 Staging Upload
    -> mpv .hook (LUMA，作用于原始亮度平面)
    -> YUV-to-RGB Matrix
    -> Deband
    -> mpv .hook (MAIN，作用于 RGB 域)
    -> HDR EOTF + BT.2390 Tone Mapping + Gamut Mapping + OETF
    -> Bicubic Scaling
    -> Blue-Noise Dithering（写入 Swapchain / 共享呈现纹理前的最后一步）
  ```

### 3.5 双轨 SPIR-V 策略

- **内置着色器（M1–M4）**：标准 Vulkan GLSL 450，构建期由 `glslc` 离线编译为 `.spv` 并嵌入程序集，运行时零编译依赖。
- **外部 mpv `.hook` 着色器（M5）**：由 `VulkanGlsl450Rewriter` 改写为显式 `layout(set = 0, binding = N)` + UBO/PushConstant 的 GLSL 450，通过极薄 `[LibraryImport]` 调用 `shaderc` 编译为 SPIR-V，并按源码哈希缓存。
- 禁止在运行时依赖任意系统安装的 `glslc` 可执行文件；外部 hook 编译只能走 `shaderc` 动态库。

### 3.6 禁止敷衍实现与独立验收原则

- **BT.2390 必须实现真实 PQ 域 Hermite 样条滚降**，不得用简单 clamp / 线性压缩冒充。
- **Deband 必须实现随机对称 4 点采样**，不得用单点模糊冒充。
- **`.hook` 必须实现完整逆波兰表达式（RPN）求值器**，覆盖条件、比较、纹理采样与数学函数。
- 核心渲染引擎 **不绑定 FFmpeg 解码器**；所有里程碑必须通过 `SyntheticTestBench` 合成测试帧，在 Avalonia 沙盒窗口中独立运行验收。
- 任何"先占位、以后再补"的算法实现，必须在 `PLAN.md` 中显式登记为未完成，不得在文档或汇报中宣称已完成。

---

## 4. 编码与提交规范

- 所有项目平铺在仓库根目录（`Banned.Video.Core` / `Banned.Video.Vulkan` / `Banned.Video.Avalonia` / `Banned.Video.Sandbox` / `Banned.Video.Tests`），不设 `src/` 或 `tests/` 中间层。
- **项目内部目录规范**（在每个 `.csproj` 所在目录下按职责划分，命名空间与目录结构保持一致）：
  - `Models/`：存储的数据结构（`enum`、`struct`、`record struct`、帧/色彩元数据、诊断快照等）。
  - `Services/`：需要实例化、持有持久化状态的服务与管理类（含服务契约接口，如 `IVideoRenderEngine`、`VulkanContext`、`VulkanRenderer`、`StagingFrameUploader` 等）。
  - `Utils/`：`static` 无状态工具类（如 `SyntheticTestBench`、`ColorPipelineMath`、`BuiltInShaders` 等）。
  - `ViewModels/`：使用 MVVM 时存放 ViewModel。
  - `Presentation/`：GUI 项目（`Banned.Video.Avalonia`、`Banned.Video.Sandbox`）的界面层目录，下分 `Presentation/Controls/`（自定义控件）、`Presentation/Views/`（窗口与视图）、`Presentation/Styles/`（样式与主题）；应用启动入口（`App.axaml(.cs)`、`Program.cs`、`app.manifest`）保留在应用项目根目录。
  - 非 C# 资源目录（如 `Banned.Video.Vulkan/Shaders/`）保留在所属项目根下。
- 测试框架统一使用 **NUnit**，不得引入 xUnit / MSTest 作为替代或补充。
- 所有 `unsafe` 代码集中在 `Banned.Video.Vulkan` 的互操作与上传层，业务逻辑层不出现指针。
- 公开 API 必须带中英双语 XML 文档注释（规则见下）；`Core` 的公开 API 视为对外契约，改动需同步 `PLAN.md` 的"核心契约"章节。

### 4.1 格式化与代码排版标准

格式化与代码风格的仓库级来源（按优先级）：

1. `Directory.Build.props` 与 `.editorconfig`；
2. `Banned.Video.sln.DotSettings` 中的 JetBrains solution team-shared 设置；
3. 现有邻近代码风格（保持 `file-scoped namespace`、`sealed` 优先、`readonly struct` 优先）。

- `.editorconfig` 与 JetBrains 设置冲突时，以 `.editorconfig` 为准。
- ReSharper/Rider 用户使用 solution team-shared layer，不把个人设置保存进共享层；**严禁提交 `*.DotSettings.user` 或机器级 `GlobalSettingsStorage.DotSettings`**。
- 不手工改写生成的 DotSettings 来猜测 JetBrains key；需要调整时通过 ReSharper/Rider 的 team-shared 设置保存。
- 只格式化本轮修改的文件或代码范围，不批量重排无关代码；没有 JetBrains formatter 时，不声称已经完全复现 ReSharper Code Cleanup。
- Agent 编写或整理 C# 时，**须先完整读取并遵循 [.NET / C# 代码排版约定](Docs/code-style.md)**：结合整个函数判断换行，优先保留表达式整体性；长条件按条件拆行、连接符放行尾，链式调用避免无意义拆分和阶梯式缩进。该文档补充人工判断，不替代上述工具设置，也不扩大本轮格式化范围。

### 4.2 注释规范（强制）

- 类型、函数（含方法、构造函数）与属性/枚举成员的 XML 文档注释统一使用**中英双语，中文在上、英文在下**；两者表达同一份精炼契约，不各自扩写，也不在同一行混排。
- XML 文档注释使用独立的 `<para>` 分隔中英文段落，保证源码与 IDE 提示均清晰换段：
  ```csharp
  /// <summary>
  ///     <para>附着原生呈现表面并按指定物理像素尺寸建立 Swapchain。</para>
  ///     <para>Attaches a native presentation surface and creates a swapchain at the specified physical pixel size.</para>
  /// </summary>
  ```
- `<summary>` 简述职责与关键边界；必要的调用前提、失败行为与资源所有权放入 `<remarks>`、`<param>`、`<returns>` 或 `<exception>`，同样按中英双语 `<para>` 分段。
- 函数内部的 `//` 或块注释使用精简中文（标识符与必要术语保留英文），只解释原因、约束或非显然决策，不逐行翻译代码。
- 代码注释只描述当前有效的职责与契约，不堆积里程碑编号（如 M1/M6）、实施经过或未来阶段计划。

### 4.3 构建验证与 Git 安全 / 提交规范

- 每个可编译增量提交前运行 `dotnet build`；`Core` 相关逻辑变更同时运行 `dotnet test`。构建必须零 Error、零 Warning。
- **Git 安全**：
  - 未经用户明确要求，不执行 `git add`、`git commit`、`git push`、tag、PR 或 Release 操作。
  - 提交前检查 `git status` 和 diff，只纳入本轮任务相关文件。
  - 暂存时使用明确路径；禁止 `git add .` 和 `git add -A`。
  - 禁止 `git reset --hard`、`git checkout .`、`git clean -fd`、未经授权的 `git stash` 和 `git commit --no-verify`。
  - 不强制推送；rebase/merge 冲突只处理本轮确实修改的文件，其他文件发生冲突时停止并询问。
- **用户明确要求提交时**：
  - commit 必须原子化，同一功能的代码、重构和测试保持在同一个逻辑提交中。
  - 格式为 `type: <准确描述>`（常用类型：`feat` / `fix` / `refactor` / `style` / `docs` / `test` / `chore`），例如 `chore: 升级版本需求`、`feat: 实现 RenderPass 缓存`。
  - 默认使用简体中文；禁止 `update`、`fixed` 等模糊描述。

---

## 5. 会话开场检查清单（AI 每次必须执行）

1. 已完整读取本文件。
2. 已读取 `PLAN.md`，确认当前 Milestone 与未完成的 `[ ]` 项。
3. 已确认本次改动落在哪个项目边界内，且 `Core` 不引入图形 API 依赖。
4. 涉及具体阶段时，先查 `Docs/` 是否已有设计文档；没有则先补文档再写代码。

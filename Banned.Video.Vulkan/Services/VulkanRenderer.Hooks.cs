using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Utils;
using System.Numerics;
using Vortice.Vulkan;
using VulkanApi = Vortice.Vulkan.Vulkan;

namespace Banned.Video.Vulkan.Services;

/// <summary>
///     <para>渲染器的 mpv <c>.hook</c> 集成部分：维护着色器快照、建图与失效判定，管理 LUMA 归一化输入、<c>LUMA</c> / <c>MAIN</c> 阶段资源，
///         并把阶段输出接入 Stage 1 / Stage 4 / Stage 5 的采样。</para>
///     <para>The renderer's mpv <c>.hook</c> integration: it owns the shader snapshot, graph building and invalidation, the LUMA normalization
///         input, the <c>LUMA</c> / <c>MAIN</c> stage resources, and the wiring of stage outputs into Stage 1 / Stage 4 / Stage 5 sampling.</para>
/// </summary>
/// <remarks>
///     <para>
///         建图只在快照世代、源尺寸或 Deband 开关变化时由引擎在 GPU 空闲期触发，允许分配；<see cref="RecordLumaStage" /> 与
///         <see cref="RecordMainStage" /> 在录制热路径上只查缓存句柄、写已映射 UBO 并录制显式屏障，不产生托管堆分配。
///         建图始终先写入临时容器，成功后才替换当前图：失败时仍有效的旧图继续呈现，旧图已悬垂时回退基础管线，
///         两种情况都只写入 <see cref="LastHookDiagnostics" />，不向渲染循环抛异常。
///     </para>
///     <para>
///         Graph building is triggered by the engine while the GPU is idle and only when the snapshot generation, source size, or
///         Deband switch changes, so allocation is allowed there. <see cref="RecordLumaStage" /> and <see cref="RecordMainStage" /> stay
///         on the recording hot path: they only look up cached handles, write mapped UBOs and record explicit barriers, with no managed
///         heap allocation. A build always fills a temporary container first and replaces the current graph only on success: a still-valid
///         old graph keeps presenting on failure, and a dangling one falls back to the base pipeline. Neither path throws into the render loop.
///     </para>
///     <para>
///         未被任何着色器覆盖时，两个阶段都不建立资源、不录制命令，<see cref="Render" /> 的录制序列与未集成 hook 时一致。
///     </para>
///     <para>
///         When no shader covers a stage, neither stage allocates resources nor records commands, so the recording sequence in
///         <see cref="Render" /> stays identical to the pipeline without hook integration.
///     </para>
/// </remarks>
internal sealed unsafe partial class VulkanRenderer
{
    private const int HookFrameSlotCount = VulkanTexturePool.FrameSlotCount;

    // MAIN 阶段 //!BIND 读取的 LUMA 槽名，与 VulkanHookStageGraph 的阶段主名一致。
    private const string LumaSlotName = "LUMA";

    // hook 描述符池预算：每帧槽 2 个采样集（LUMA 输出、MAIN 输出）与至多 1 个后续 Pass 的输出集，另留余量。
    private const uint HookDescriptorSetBudget = 4 * HookFrameSlotCount;
    private const uint HookSamplerBudget = 6 * HookFrameSlotCount;

    // 无图时委托属性返回这些共享空数组：热路径只取引用，既不分配，也不会被写入。
    private static readonly VulkanHookStageGraph[][] s_emptyChains = Array.Empty<VulkanHookStageGraph[]>();
    private static readonly VkDescriptorSet[] s_emptyDescriptorSets = Array.Empty<VkDescriptorSet>();
    private static readonly VkImageView[] s_emptyViews = Array.Empty<VkImageView>();
    private static readonly VkImage[] s_emptyImages = Array.Empty<VkImage>();
    private static readonly VkFramebuffer[] s_emptyFramebuffers = Array.Empty<VkFramebuffer>();
    private static readonly VkImageLayout[] s_emptyLayouts = Array.Empty<VkImageLayout>();
    private static readonly bool[] s_emptyFlags = Array.Empty<bool>();

    private HookDiagnostic[] _hookDiagnostics = Array.Empty<HookDiagnostic>();
    private readonly VkDescriptorSetLayout[] _hookSetLayouts = new VkDescriptorSetLayout[HookSetLayoutCapacity];

    // 当前生效的图，以及最近一次成功/失败请求的指纹：失败时旧图保持不动，只靠指纹抑制逐帧重试。
    private HookGraphState? _hookGraph;
    private HookGraphRequest? _hookAppliedRequest;
    private HookGraphRequest? _failedHookRequest;

    // 源域图像或上传器描述符集已被重建：当前图即使仍存在，其视图也已悬垂，不得再作为回退目标。
    private bool _hookGraphSourceInvalidated;
    private bool _hookGraphBuildFailed;

    private HookShaderSet _hookSnapshot = HookShaderSet.Empty;
    private ShadercCompiler? _shaderCompiler;
    private float _hookRandomSeed;
    private bool _hookSeedConsumed;
    private long _hookFrameNumber;
    private int _hookRebuildCount;
    private int _maxImageDimension;
    private bool _hookRebuildPending;

    // 图资源统一由 HookGraphState 持有：委托属性让录制读取点沿用原字段名，且新图就位前旧容器及其句柄始终有效。
    // 热路径只取引用；布局跟踪数组返回的是容器内的同一引用，写入仍然生效。
    private bool _lumaActive => _hookGraph?.LumaActive ?? false;
    private bool _mainActive => _hookGraph?.MainActive ?? false;
    private VkExtent2D _lumaOutExtent => _hookGraph?.LumaOutExtent ?? default;
    private VkExtent2D _mainOutExtent => _hookGraph?.MainOutExtent ?? default;
    private Vector2 _lumaOffsetUv => _hookGraph?.LumaOffsetUv ?? Vector2.Zero;
    private Vector2 _mainOffsetUv => _hookGraph?.MainOffsetUv ?? Vector2.Zero;
    private VulkanHookStageGraph[][] _lumaChains => _hookGraph?.LumaChains ?? s_emptyChains;
    private VulkanHookStageGraph[][] _mainChains => _hookGraph?.MainChains ?? s_emptyChains;
    private VkDescriptorSet[] _stage1Sets => _hookGraph?.Stage1Sets ?? s_emptyDescriptorSets;
    private VkDescriptorSet[] _mainOutputSets => _hookGraph?.MainOutputSets ?? s_emptyDescriptorSets;
    private VkDescriptorSet[] _postMainSets => _hookGraph?.PostMainSets ?? s_emptyDescriptorSets;
    private VkImageView[] _postMainViews => _hookGraph?.PostMainViews ?? s_emptyViews;
    private VkFramebuffer[] _postMainFramebuffers => _hookGraph?.PostMainFramebuffers ?? s_emptyFramebuffers;
    private VkImage[] _lumaInputImages => _hookGraph?.LumaInputImages ?? s_emptyImages;
    private VkFramebuffer[] _lumaInputFramebuffers => _hookGraph?.LumaInputFramebuffers ?? s_emptyFramebuffers;
    private VkImageLayout[] _lumaInputLayouts => _hookGraph?.LumaInputLayouts ?? s_emptyLayouts;
    private VkImage[] _postMainImages => _hookGraph?.PostMainImages ?? s_emptyImages;
    private VkImageLayout[] _postMainLayouts => _hookGraph?.PostMainLayouts ?? s_emptyLayouts;
    private bool[] _stage1ChromaCopied => _hookGraph?.Stage1ChromaCopied ?? s_emptyFlags;
    private VkPipelineLayout _lumaNormalizePipelineLayout => _hookGraph?.LumaNormalizePipelineLayout ?? VkPipelineLayout.Null;
    private VkPipeline _lumaNormalizePipeline => _hookGraph?.LumaNormalizePipeline ?? VkPipeline.Null;
    private VkRenderPass _lumaRenderPass => _hookGraph?.LumaRenderPass ?? VkRenderPass.Null;

    // 曾经完整处理过请求（成功或失败）才需要在快照清空时补做一次释放。
    private bool _hookGraphBuilt => _hookAppliedRequest.HasValue || _failedHookRequest.HasValue || _hookGraph is not null;

    /// <summary>
    ///     <para>获取最近一次建图产生的诊断记录；没有诊断时为空集合。</para>
    ///     <para>Gets the diagnostics produced by the most recent graph build, or an empty collection when there are none.</para>
    /// </summary>
    internal IReadOnlyList<HookDiagnostic> LastHookDiagnostics => _hookDiagnostics;

    internal (int CacheMisses, int CompileCount, string? LoadedPath) HookCompilerDiagnostics =>
        (_shaderCompiler?.CacheMissCount ?? 0, _shaderCompiler?.CompileCount ?? 0, _shaderCompiler?.LoadedLibraryPath);

    /// <summary>
    ///     <para>获取 LUMA 阶段是否有可执行 Pass；为真时 Stage 1 采样 LUMA 输出而非原始亮度平面。</para>
    ///     <para>Gets whether the LUMA stage has executable passes; when true Stage 1 samples the LUMA output instead of the raw luma plane.</para>
    /// </summary>
    internal bool IsLumaHookActive => _lumaActive;

    /// <summary>
    ///     <para>获取 MAIN 阶段是否有可执行 Pass；为真时 Stage 4 与 Stage 5 采样 MAIN 输出。</para>
    ///     <para>Gets whether the MAIN stage has executable passes; when true Stage 4 and Stage 5 sample the MAIN output.</para>
    /// </summary>
    internal bool IsMainHookActive => _mainActive;

    /// <summary>
    ///     <para>获取渲染图已重建的次数，用于在沙盒诊断中区分"脚本一直有效"与"反复重建后失效"。</para>
    ///     <para>Gets how many times the graph has been rebuilt, letting the sandbox diagnostics distinguish "the shader stayed valid" from "repeated rebuilds broke it".</para>
    /// </summary>
    internal int HookRebuildCount => _hookRebuildCount;

    /// <summary>
    ///     <para>获取 LUMA 阶段最终输出尺寸（像素）；阶段未激活时为 0×0。</para>
    ///     <para>Gets the LUMA stage's final output size in pixels, or 0×0 when the stage is inactive.</para>
    /// </summary>
    internal VkExtent2D LumaOutputExtent => _lumaOutExtent;

    /// <summary>
    ///     <para>获取 MAIN 阶段最终输出尺寸（像素）；阶段未激活时为 0×0。</para>
    ///     <para>Gets the MAIN stage's final output size in pixels, or 0×0 when the stage is inactive.</para>
    /// </summary>
    internal VkExtent2D MainOutputExtent => _mainOutExtent;

    /// <summary>
    ///     <para>获取最近一次建图是否因 GPU 图构建失败（着色器编译失败、规划异常等）而整体回退；为假表示成功，或只跳过了个别不可执行的 Pass。</para>
    ///     <para>Gets whether the most recent graph build failed as a whole because of a GPU graph-build failure (shader compilation, planning exception, and so on); false means it succeeded or merely skipped individual non-executable passes.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         规划器对单个 Pass 的尺寸非法只产出 <c>Error</c> 诊断并跳过该 Pass，其余 Pass 继续建图（Spec §4.3）；那种情况
    ///         与编译失败同为 <c>Error</c> 级诊断，因此调用方不能靠诊断级别判断是否整体回退，必须读取本属性。
    ///     </para>
    ///     <para>
    ///         The planner emits an <c>Error</c> diagnostic and skips only that pass when a single pass declares an illegal size,
    ///         while the remaining passes keep building (Spec §4.3). That case shares the <c>Error</c> severity with a compilation
    ///         failure, so callers must read this property rather than infer a full rollback from diagnostic severity.
    ///     </para>
    /// </remarks>
    internal bool HookGraphBuildFailed => _hookGraphBuildFailed;

    /// <summary>
    ///     <para>获取当前渲染图中 LUMA 阶段声明的 Pass 总数；无图时为 0。</para>
    ///     <para>Gets the total number of passes the current graph declares for the LUMA stage, or 0 when no graph exists.</para>
    /// </summary>
    internal int LumaDeclaredPassCount => _hookGraph?.LumaDeclaredPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 LUMA 阶段仅因 <c>//!WHEN</c> 求值为假被剪除的 Pass 数；无图时为 0。</para>
    ///     <para>Gets how many passes of the LUMA stage the current graph pruned solely because <c>//!WHEN</c> evaluated to false, or 0 when no graph exists.</para>
    /// </summary>
    internal int LumaWhenPrunedPassCount => _hookGraph?.LumaWhenPrunedPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 MAIN 阶段声明的 Pass 总数；无图时为 0。</para>
    ///     <para>Gets the total number of passes the current graph declares for the MAIN stage, or 0 when no graph exists.</para>
    /// </summary>
    internal int MainDeclaredPassCount => _hookGraph?.MainDeclaredPassCount ?? 0;

    /// <summary>
    ///     <para>获取当前渲染图中 MAIN 阶段仅因 <c>//!WHEN</c> 求值为假被剪除的 Pass 数；无图时为 0。</para>
    ///     <para>Gets how many passes of the MAIN stage the current graph pruned solely because <c>//!WHEN</c> evaluated to false, or 0 when no graph exists.</para>
    /// </summary>
    internal int MainWhenPrunedPassCount => _hookGraph?.MainWhenPrunedPassCount ?? 0;

    /// <summary>
    ///     <para>接收新的外部着色器快照；内容变化时仅标记待重建，实际重建由引擎在 GPU 空闲期调用 <see cref="RebuildHookGraph" /> 完成。</para>
    ///     <para>Accepts a new external shader snapshot; a content change only marks a pending rebuild, which the engine performs through <see cref="RebuildHookGraph" /> while the GPU is idle.</para>
    /// </summary>
    /// <param name="snapshot">
    ///     <para>不可变快照；<see langword="null" /> 按空快照处理。</para>
    ///     <para>The immutable snapshot; <see langword="null" /> is treated as an empty snapshot.</para>
    /// </param>
    internal void SetHookShaders(HookShaderSet? snapshot)
    {
        HookShaderSet updated = snapshot ?? HookShaderSet.Empty;
        if (ReferenceEquals(updated, _hookSnapshot)) return;

        _hookSnapshot = updated;
        _hookRebuildPending = true;
    }

    /// <summary>
    ///     <para>标记渲染图需要重建，用于源域 Ping-Pong 图像或上传器描述符集已经重建的情形；同时清除失败指纹，使同一请求可以重新尝试。</para>
    ///     <para>Marks the render graph as needing a rebuild, for cases where the source-domain Ping-Pong images or the uploader descriptor sets were rebuilt; the failure fingerprint is cleared so the same request may be retried.</para>
    /// </summary>
    internal void InvalidateHookGraph()
    {
        _hookRebuildPending = true;
        _failedHookRequest = null;
        _hookGraphSourceInvalidated = true;
    }

    /// <summary>
    ///     <para>判断当前快照与渲染配置是否需要重建渲染图；为真时调用方必须先等待 GPU 空闲，再调用 <see cref="RebuildHookGraph" />。</para>
    ///     <para>Determines whether the current snapshot and rendering configuration require a graph rebuild; when true the caller must wait for an idle GPU first, then call <see cref="RebuildHookGraph" />.</para>
    /// </summary>
    /// <param name="debandNeedsPass">
    ///     <para>本帧 Deband Pass 是否启用，决定 <c>MAIN</c> 读取哪个源域 Ping-Pong 索引。</para>
    ///     <para>Whether the Deband pass runs this frame, deciding which source-domain Ping-Pong index <c>MAIN</c> reads.</para>
    /// </param>
    /// <returns>
    ///     <para>需要重建时为 <see langword="true" />。</para>
    ///     <para><see langword="true" /> when a rebuild is required.</para>
    /// </returns>
    internal bool NeedsHookGraphRebuild(bool debandNeedsPass)
    {
        // 无 hook 时只有"曾经处理过请求"才需要一次释放；否则完全不动资源。
        if (_hookSnapshot.Shaders.Count == 0) return _hookGraphBuilt;

        // 显式失效表示环境已变，优先于失败指纹抑制。
        if (_hookRebuildPending) return true;

        HookGraphRequest request = CaptureHookGraphRequest(debandNeedsPass);

        // 同一份输入已经失败过：不重复编译，也不重复等待 GPU 空闲。
        if (_failedHookRequest is { } failed && failed.Equals(request)) return false;

        return !(_hookAppliedRequest is { } applied && applied.Equals(request));
    }

    /// <summary>
    ///     <para>按当前快照与源尺寸重建渲染图：先写入临时容器，成功后才替换当前图，失败时保留仍有效的旧图。</para>
    ///     <para>Rebuilds the render graph for the current snapshot and source size by filling a temporary container first and replacing the current graph only on success, keeping a still-valid old graph on failure.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须保证 GPU 空闲；本方法不向渲染循环抛异常。</para>
    ///     <para>The caller must guarantee an idle GPU; this method never throws into the render loop.</para>
    /// </remarks>
    /// <param name="debandNeedsPass">
    ///     <para>本帧 Deband Pass 是否启用，决定 <c>MAIN</c> 阶段初始主槽读取的源域索引。</para>
    ///     <para>Whether the Deband pass runs this frame, deciding the source-domain index read by the <c>MAIN</c> stage's initial main slot.</para>
    /// </param>
    internal void RebuildHookGraph(bool debandNeedsPass)
    {
        // 显式失效（_hookRebuildPending）是"环境已变"的信号，必须绕过失败指纹抑制再试一次。
        bool forced = _hookRebuildPending;

        _hookRebuildPending = false;

        // 快照清空先于指纹抑制处理：否则残留的失败指纹会让本方法提前返回，而 NeedsHookGraphRebuild 仍每帧为真。
        if (_hookSnapshot.Shaders.Count == 0)
        {
            ReleaseHookGraphNow();
            _hookDiagnostics = Array.Empty<HookDiagnostic>();
            return;
        }

        HookGraphRequest request = CaptureHookGraphRequest(debandNeedsPass);

        // 同一失败指纹已在上一轮处理过：保留诊断，不重复建图。
        if (!forced && _failedHookRequest is { } failedEarlier && failedEarlier.Equals(request)) return;

        if (!_sourceResourcesCreated)
        {
            // 源域图像已销毁，旧图视图必然悬垂，只能回退基础管线。
            ReleaseHookGraphNow();
            _failedHookRequest = request;
            _hookDiagnostics =
            [
                new HookDiagnostic(
                    HookDiagnosticSeverity.Error, "源分辨率渲染资源尚未建立，外部着色器暂不生效。",
                    string.Empty, -1, 0),
            ];
            return;
        }

        // 采样器与描述符池只在存在任一阶段候选 Pass 时创建；否则没有任何 hook 资源落地。
        bool lumaCandidates = HasStagePass(MpvHookStage.Luma);
        bool mainCandidates = HasStagePass(MpvHookStage.Main);
        if (!lumaCandidates && !mainCandidates)
        {
            ReleaseHookGraphNow();
            _hookAppliedRequest = request;
            _failedHookRequest = null;
            _hookDiagnostics = Array.Empty<HookDiagnostic>();
            return;
        }

        int width = (int)_sourceExtent.width;
        int height = (int)_sourceExtent.height;

        // OUTPUT.w/h 是最终呈现尺寸（Swapchain 目标纹理），不是源视频尺寸；mpv 的 //!WHEN 依赖它与 MAIN/LUMA 的比值决定是否执行。
        // 无呈现资源时（例如首次建图早于 Swapchain 就绪）退化为源尺寸，保证尺寸变量始终为正。
        int outputWidth = _extent.width > 0 ? (int)_extent.width : width;
        int outputHeight = _extent.height > 0 ? (int)_extent.height : height;

        _hookRebuildCount++;

        List<HookDiagnostic> diagnostics = new();

        if (!TryGetHookCompiler(out ShadercCompiler? compiler, out HookDiagnostic compilerDiagnostic))
        {
            diagnostics.Add(compilerDiagnostic);
            InstallFailedHookGraph(request, diagnostics);
            return;
        }

        HookGraphState pending = new(_context, _deviceApi) { Request = request };

        // 规划器对单个 Pass 的尺寸非法只跳过该 Pass 并保留 Error 诊断（Spec §4.3 要求保留此前纹理结果），
        // 这类 Pass 级拒绝必须继续建图；只有 GPU 图构建失败才整体回退。两者都是 Error 级诊断，不能靠级别区分。
        bool graphBuildFailed = false;

        try
        {
            // 采样器与描述符池同属本次建图，创建失败也走诊断通道而不向渲染循环抛出。
            pending.Sampler = CreateHookSampler();
            CreateHookDescriptorPool(pending);

            _maxImageDimension = ResolveMaxImageDimension();

            if (lumaCandidates)
            {
                CreateLumaInputResources(pending, width, height);

                StageBuildContext lumaContext = new(compiler!, width, height, outputWidth, outputHeight, null, default);

                pending.LumaChains = BuildStageChains(
                    pending, MpvHookStage.Luma, in lumaContext, debandNeedsPass,
                    diagnostics, out VkExtent2D lumaExtent, out Vector2 lumaOffset, out bool lumaBuildFailed);

                if (lumaBuildFailed) graphBuildFailed = true;

                pending.LumaActive = pending.LumaChains.Length > 0;
                pending.LumaOutExtent = lumaExtent;

                if (pending.LumaActive)
                {
                    // 累积偏移描述 stage 输出相对输入的位移，采样时需反向修正，因此取负并归一到 [0, 1]。
                    pending.LumaOffsetUv = lumaExtent.width > 0 && lumaExtent.height > 0
                        ? new Vector2(-lumaOffset.X / lumaExtent.width, -lumaOffset.Y / lumaExtent.height)
                        : Vector2.Zero;

                    AllocateStage1Sets(pending);
                }
                else
                {
                    // 全部 Pass 都被 //!WHEN 或绑定校验剔除：撤掉 LUMA 输入资源，保持零额外 Pass。
                    pending.ReleaseLumaInput();
                    pending.LumaOutExtent = default;
                    pending.LumaOffsetUv = Vector2.Zero;
                }
            }

            if (mainCandidates)
            {
                // LUMA 阶段的输出链是 MAIN 唯一可见的亮度纹理来源：阶段未激活时不注入该槽，//!BIND LUMA 按缺失处理。
                VulkanHookStageGraph[][]? lumaChains =
                    pending.LumaActive && pending.LumaChains.Length > 0 ? pending.LumaChains : null;
                StageBuildContext mainContext = new(
                    compiler!, width, height, outputWidth, outputHeight, lumaChains, pending.LumaOutExtent);

                pending.MainChains = BuildStageChains(
                    pending, MpvHookStage.Main, in mainContext, debandNeedsPass,
                    diagnostics, out VkExtent2D mainExtent, out Vector2 mainOffset, out bool mainBuildFailed);

                if (mainBuildFailed) graphBuildFailed = true;

                pending.MainActive = pending.MainChains.Length > 0;
                pending.MainOutExtent = mainExtent;

                if (pending.MainActive)
                {
                    // 累积偏移描述 MAIN 输出相对输入的位移，Stage 5 采样时需反向修正，因此取负并归一到 [0, 1]。
                    pending.MainOffsetUv = mainExtent.width > 0 && mainExtent.height > 0
                        ? new Vector2(-mainOffset.X / mainExtent.width, -mainOffset.Y / mainExtent.height)
                        : Vector2.Zero;

                    AllocateMainOutputSets(pending);

                    // MAIN 输出尺寸与源尺寸不同时，Stage 4 需要独立的中间纹理，否则仍复用源域 Ping-Pong。
                    if (mainExtent.width != _sourceExtent.width || mainExtent.height != _sourceExtent.height)
                        CreatePostMainResources(pending, mainExtent.width, mainExtent.height);
                }
                else
                {
                    pending.MainOutExtent = default;
                    pending.MainOffsetUv = Vector2.Zero;
                }
            }
        }
        catch (Exception exception)
        {
            diagnostics.Add(new HookDiagnostic(
                HookDiagnosticSeverity.Error, $"构建外部着色器渲染图失败，已回退基础管线：{exception.Message}",
                string.Empty, -1, 0));

            graphBuildFailed = true;
        }

        if (graphBuildFailed)
        {
            // 记录本次建图是图构建失败而非 Pass 级拒绝：自检据此区分"真回退"与"合法跳过个别 Pass"。
            _hookGraphBuildFailed = true;
            InstallFailedHookGraph(request, diagnostics);
            pending.Dispose();
            return;
        }

        // 成功：新图整体替换旧图。调用方已保证 GPU 空闲，旧图此后不再被任何已提交命令引用。
        _hookGraphBuildFailed = false;
        _hookDiagnostics = diagnostics.Count == 0 ? Array.Empty<HookDiagnostic>() : diagnostics.ToArray();
        HookGraphState? previous = _hookGraph;
        _hookGraph = pending;
        _hookAppliedRequest = request;
        _failedHookRequest = null;
        _hookGraphSourceInvalidated = false;
        previous?.Dispose();
    }

    /// <summary>
    ///     <para>立即释放当前渲染图与失败指纹，用于源域图像销毁前的硬释放与最终对象释放。</para>
    ///     <para>Immediately releases the current render graph and the failure fingerprint; used before source-domain images are destroyed and during final teardown.</para>
    /// </summary>
    /// <remarks>
    ///     <para>调用方必须保证 GPU 空闲；重复调用是幂等的。</para>
    ///     <para>The caller must guarantee an idle GPU; repeated calls are idempotent.</para>
    /// </remarks>
    internal void ReleaseHookGraphNow()
    {
        HookGraphState? graph = _hookGraph;
        _hookGraph = null;
        _hookAppliedRequest = null;
        _failedHookRequest = null;
        _hookGraphSourceInvalidated = false;
        graph?.Dispose();
    }

    /// <summary>
    ///     <para>释放 hook 集成持有的全部对象，包括描述符集布局缓存与着色器编译器；由 <see cref="Dispose" /> 在销毁共享布局之前调用。</para>
    ///     <para>Releases everything the hook integration owns, including the cached descriptor set layouts and the shader compiler; called by <see cref="Dispose" /> before the shared layouts are destroyed.</para>
    /// </summary>
    internal void DisposeHookResources()
    {
        ReleaseHookGraphNow();

        if (_context.HasDevice)
        {
            for (int i = 0; i < _hookSetLayouts.Length; i++)
            {
                if (_hookSetLayouts[i].IsNotNull) _deviceApi.vkDestroyDescriptorSetLayout(_hookSetLayouts[i]);
            }
        }

        Array.Clear(_hookSetLayouts);

        _shaderCompiler?.Dispose();
        _shaderCompiler = null;
        _hookDiagnostics = Array.Empty<HookDiagnostic>();
        _hookRebuildPending = false;
    }

    /// <summary>
    ///     <para>录制 LUMA 阶段：先把原始 Y 平面归一化到 <c>R16_SFLOAT</c>，再依次执行该帧槽的多 Pass hook。</para>
    ///     <para>Records the LUMA stage: first normalizes the raw luma plane into <c>R16_SFLOAT</c>, then executes the frame slot's multi-pass hook chain.</para>
    /// </summary>
    /// <param name="cmd"><para>处于录制状态的命令缓冲。</para><para>Command buffer currently in recording state.</para></param>
    /// <param name="frameSlot"><para>当前帧槽索引。</para><para>Current frame slot index.</para></param>
    /// <param name="frame"><para>上传器提供的当前帧描述符集与采样参数。</para><para>The current frame descriptor set and sampling parameters from the uploader.</para></param>
    private void RecordLumaStage(VkCommandBuffer cmd, int frameSlot, in UploadFrameBinding frame)
    {
        VulkanHookStageGraph[] chain = _lumaChains[frameSlot];
        VkExtent2D extent = _sourceExtent;

        TransitionLumaInputForColorAttachment(cmd, frameSlot);
        BeginPass(cmd, _lumaInputFramebuffers[frameSlot], _lumaRenderPass, extent);
        BindPipelineAndDescriptor(cmd, _lumaNormalizePipeline, _lumaNormalizePipelineLayout, frame.DescriptorSet);

        LumaNormalizePushConstants normalizeConstants = new()
        {
            PlaneWidth = frame.Descriptor.Width,
            PlaneHeight = frame.Descriptor.Height,
            SampleScale = frame.SampleScale,
            PackedMode = frame.UsePackedFallback ? 1 : 0,
        };
        _deviceApi.vkCmdPushConstants(
            cmd, _lumaNormalizePipelineLayout, VkShaderStageFlags.Fragment, 0, LumaNormalizePushConstantSize, &normalizeConstants);
        _deviceApi.vkCmdDraw(cmd, FullscreenVertexCount, 1, 0, 0);
        _deviceApi.vkCmdEndRenderPass(cmd);
        TransitionLumaInputToShaderRead(cmd, frameSlot);

        float randomSeed = NextRandomSeed();
        for (int i = 0; i < chain.Length; i++) chain[i].Record(cmd, frameSlot, _hookFrameNumber, randomSeed);
    }

    /// <summary>
    ///     <para>录制 MAIN 阶段：以当前源域图像为初始主槽执行该帧槽的多 Pass hook。</para>
    ///     <para>Records the MAIN stage: executes the frame slot's multi-pass hook chain starting from the current source-domain image.</para>
    /// </summary>
    /// <param name="cmd"><para>处于录制状态的命令缓冲。</para><para>Command buffer currently in recording state.</para></param>
    /// <param name="frameSlot"><para>当前帧槽索引。</para><para>Current frame slot index.</para></param>
    private void RecordMainStage(VkCommandBuffer cmd, int frameSlot)
    {
        // 只加载 MAIN 脚本时 LUMA 阶段不录制，帧号与种子必须在这里推进；两个阶段共用同一帧的推进结果。
        float randomSeed = NextRandomSeed();
        VulkanHookStageGraph[] chain = _mainChains[frameSlot];
        for (int i = 0; i < chain.Length; i++) chain[i].Record(cmd, frameSlot, _hookFrameNumber, randomSeed);
    }

    // 每帧只在第一次进入 hook 录制时推进帧序号并生成随机种子，LUMA 与 MAIN 共用同一帧的帧号与种子。
    private float NextRandomSeed()
    {
        if (_hookSeedConsumed) return _hookRandomSeed;

        _hookSeedConsumed = true;
        _hookFrameNumber = _hookFrameNumber == long.MaxValue ? 0 : _hookFrameNumber + 1;
        _hookRandomSeed = (float)(_hookFrameNumber * 0.6180339887498949 % 1.0);
        return _hookRandomSeed;
    }

    // 每次 Render 开始新的一帧：允许下一次 hook 录制推进帧号。
    private void BeginHookFrame() => _hookSeedConsumed = false;

    private void TransitionLumaInputForColorAttachment(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _lumaInputLayouts[slot];
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        TransitionToColorAttachment(cmd, _lumaInputImages[slot], current);
        _lumaInputLayouts[slot] = VkImageLayout.ColorAttachmentOptimal;
    }

    private void TransitionLumaInputToShaderRead(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _lumaInputLayouts[slot];
        if (current == VkImageLayout.ShaderReadOnlyOptimal) return;

        TransitionToShaderRead(cmd, _lumaInputImages[slot], current);
        _lumaInputLayouts[slot] = VkImageLayout.ShaderReadOnlyOptimal;
    }

    private void TransitionPostMainForColorAttachment(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _postMainLayouts[slot];
        if (current == VkImageLayout.ColorAttachmentOptimal) return;

        TransitionToColorAttachment(cmd, _postMainImages[slot], current);
        _postMainLayouts[slot] = VkImageLayout.ColorAttachmentOptimal;
    }

    private void TransitionPostMainToShaderRead(VkCommandBuffer cmd, int slot)
    {
        VkImageLayout current = _postMainLayouts[slot];
        if (current == VkImageLayout.ShaderReadOnlyOptimal) return;

        TransitionToShaderRead(cmd, _postMainImages[slot], current);
        _postMainLayouts[slot] = VkImageLayout.ShaderReadOnlyOptimal;
    }

    // 本次请求的完整指纹：世代、Deband 开关与两个域的尺寸共同决定是否需要重建。
    private HookGraphRequest CaptureHookGraphRequest(bool debandNeedsPass) =>
        new(_hookSnapshot.Generation, debandNeedsPass,
            _sourceExtent.width, _sourceExtent.height, _extent.width, _extent.height);

    // 记录失败指纹并决定回退方式：旧图仍有效时保留（情况 A），否则丢弃并回到基础管线（情况 B）。
    private void InstallFailedHookGraph(HookGraphRequest request, List<HookDiagnostic> diagnostics)
    {
        _hookDiagnostics = diagnostics.Count == 0 ? Array.Empty<HookDiagnostic>() : diagnostics.ToArray();
        _failedHookRequest = request;

        // 旧图只在源域资源未重建、且 Deband 开关与两个域尺寸都与本次请求一致时才仍然有效。
        // 世代不参与判定：热换脚本失败时旧图仍指向存活视图，Spec §4.3 情况 A 要求继续用它呈现。
        bool oldGraphUsable = _hookGraph?.Request is { } applied &&
                              !_hookGraphSourceInvalidated &&
                              applied.DebandNeedsPass == request.DebandNeedsPass &&
                              applied.SourceWidth == request.SourceWidth &&
                              applied.SourceHeight == request.SourceHeight &&
                              applied.OutputWidth == request.OutputWidth &&
                              applied.OutputHeight == request.OutputHeight;

        if (oldGraphUsable) return;

        ReleaseHookGraphNow();
        _failedHookRequest = request;
    }

    // 搜索 | Skip：是否存在至少一个 Pass 声明了该阶段；最终以 HookGraphPlanner.Plan 的 HasWork 为准。
    private bool HasStagePass(MpvHookStage stage)
    {
        IReadOnlyList<MpvHookShader> shaders = _hookSnapshot.Shaders;
        for (int i = 0; i < shaders.Count; i++)
        {
            if (CountStagePasses(shaders[i], stage) > 0) return true;
        }

        return false;
    }

    // 统计单个脚本声明给某阶段的 Pass 数；与 HasStagePass 同一判定口径，供建图期对外报告声明总数。
    private static int CountStagePasses(MpvHookShader shader, MpvHookStage stage)
    {
        int count = 0;
        IReadOnlyList<MpvHookPass> passes = shader.Passes;
        for (int p = 0; p < passes.Count; p++)
        {
            IReadOnlyList<MpvHookStage> stages = passes[p].Stages;
            for (int s = 0; s < stages.Count; s++)
            {
                if (stages[s] != stage) continue;

                count++;
                break;
            }
        }

        return count;
    }

    private bool TryGetHookCompiler(out ShadercCompiler? compiler, out HookDiagnostic diagnostic)
    {
        diagnostic = default;
        compiler = _shaderCompiler;

        if (compiler is not null) return true;

        try
        {
            compiler = _shaderCompiler = new ShadercCompiler();
            return true;
        }
        catch (Exception exception)
        {
            // 原生库缺失或初始化失败时按"无可用 hook"处理，管线保持直通。
            compiler = null;
            diagnostic = new HookDiagnostic(
                HookDiagnosticSeverity.Error,
                $"外部着色器编译器不可用，已回退基础管线：{exception.Message}", string.Empty, -1, 0);
            return false;
        }
    }

    // 建图期上下文：把阶段尺寸、编译器与 LUMA 阶段的链和输出尺寸收在一起，避免调用点堆叠同源参数。
    private readonly record struct StageBuildContext(
        ShadercCompiler Compiler, int Width, int Height, int OutputWidth, int OutputHeight,
        VulkanHookStageGraph[][]? LumaChains, VkExtent2D LumaOutExtent);

    // 每帧槽建立一条独立链，链内按加载顺序串联多个着色器：后一个着色器采样前一个阶段的输出。
    // graphBuildFailed 汇总任一帧槽的图构建失败（编译失败、规划异常等），与单纯的 Pass 级跳过严格区分。
    private VulkanHookStageGraph[][] BuildStageChains(
        HookGraphState graph, MpvHookStage stage, in StageBuildContext context, bool debandNeedsPass,
        List<HookDiagnostic> diagnostics, out VkExtent2D outputExtent, out Vector2 accumulatedOffset,
        out bool graphBuildFailed)
    {
        VulkanHookStageGraph[][] chains = new VulkanHookStageGraph[HookFrameSlotCount][];
        outputExtent = new VkExtent2D((uint)context.Width, (uint)context.Height);
        accumulatedOffset = Vector2.Zero;
        graphBuildFailed = false;

        // 声明数是脚本的静态属性，与帧槽无关，只统计一次；剪除数取首个帧槽的规划结果，
        // 因为各帧槽重复构建同一份 plan，累加会按帧槽数翻倍。
        int declaredPasses = CountDeclaredStagePasses(stage);
        int whenPrunedPasses = 0;

        for (int slot = 0; slot < HookFrameSlotCount; slot++)
        {
            VulkanHookStageGraph[] chain = BuildSlotChain(
                graph, stage, slot, in context, debandNeedsPass, diagnostics,
                out outputExtent, out accumulatedOffset, out int slotWhenPrunedPasses, out bool slotBuildFailed);

            if (slotBuildFailed) graphBuildFailed = true;

            if (slot == 0) whenPrunedPasses = slotWhenPrunedPasses;

            if (chain.Length == 0)
            {
                for (int previous = 0; previous < slot; previous++)
                {
                    VulkanHookStageGraph[] built = chains[previous];
                    for (int i = 0; i < built.Length; i++) built[i].Dispose();
                }

                RecordStagePruneStats(graph, stage, declaredPasses, whenPrunedPasses);
                return Array.Empty<VulkanHookStageGraph[]>();
            }

            chains[slot] = chain;
        }

        RecordStagePruneStats(graph, stage, declaredPasses, whenPrunedPasses);
        return chains;
    }

    // 统计快照中声明给该阶段的 Pass 总数：一个 Pass 可声明多个阶段，此处按 Pass 去重计数。
    private int CountDeclaredStagePasses(MpvHookStage stage)
    {
        int declared = 0;
        IReadOnlyList<MpvHookShader> shaders = _hookSnapshot.Shaders;
        for (int i = 0; i < shaders.Count; i++) declared += CountStagePasses(shaders[i], stage);

        return declared;
    }

    // 把阶段统计写进本次建图的容器：随图一起生存，未激活或建图失败时也保留脚本的真实声明数。
    private static void RecordStagePruneStats(
        HookGraphState graph, MpvHookStage stage, int declaredPasses, int whenPrunedPasses)
    {
        if (stage == MpvHookStage.Luma)
        {
            graph.LumaDeclaredPassCount   = declaredPasses;
            graph.LumaWhenPrunedPassCount = whenPrunedPasses;
        }
        else
        {
            graph.MainDeclaredPassCount   = declaredPasses;
            graph.MainWhenPrunedPassCount = whenPrunedPasses;
        }
    }

    private VulkanHookStageGraph[] BuildSlotChain(
        HookGraphState graph, MpvHookStage stage, int slot, in StageBuildContext context, bool debandNeedsPass,
        List<HookDiagnostic> diagnostics, out VkExtent2D outputExtent, out Vector2 accumulatedOffset,
        out int whenPrunedPassCount, out bool graphBuildFailed)
    {
        List<VulkanHookStageGraph> chain = new();
        VulkanHookStageGraph.Slot inputSlot =
            CreateStageInputSlot(graph, stage, slot, context.Width, context.Height, debandNeedsPass);

        outputExtent = new VkExtent2D((uint)context.Width, (uint)context.Height);
        accumulatedOffset = Vector2.Zero;
        whenPrunedPassCount = 0;
        graphBuildFailed = false;

        VkExtent2D stageOutputExtent = new((uint)context.OutputWidth, (uint)context.OutputHeight);

        // MAIN 的 //!BIND LUMA 指向 LUMA 阶段最后一个 Pass 的输出：该纹理在本阶段开始前已存在，按外部槽注入。
        // 图像句柄留在 LUMA 链自己的节点内，MAIN 只读取视图，不参与它的布局转换。
        IReadOnlyList<HookExternalSlot>? externalPlanSlots = null;
        IReadOnlyList<VulkanHookStageGraph.NamedSlot>? externalGraphSlots = null;
        if (stage == MpvHookStage.Main && context.LumaChains is { } lumaChains)
        {
            VulkanHookStageGraph[] lumaChain = lumaChains[slot];
            VulkanHookStageGraph last = lumaChain[lumaChain.Length - 1];

            externalPlanSlots = [new HookExternalSlot(LumaSlotName, last.OutputWidth, last.OutputHeight)];
            externalGraphSlots =
            [
                new VulkanHookStageGraph.NamedSlot(LumaSlotName,
                    new VulkanHookStageGraph.Slot(VkImage.Null, last.OutputView, graph.Sampler,
                                                  last.OutputDescriptor, last.OutputWidth, last.OutputHeight)),
            ];
        }

        try
        {
            IReadOnlyList<MpvHookShader> shaders = _hookSnapshot.Shaders;
            for (int i = 0; i < shaders.Count; i++)
            {
                MpvHookShader shader = shaders[i];

                // LUMA 尺寸变量必须与 //!BIND LUMA 指向同一个纹理：MAIN 阶段取 LUMA 阶段的最终输出尺寸，
                // 规划 LUMA 阶段或没有 LUMA 纹理时沿用本阶段当前输入尺寸，与纹理环境的演进保持一致。
                int lumaWidth  = context.LumaOutExtent.width > 0 ? (int)context.LumaOutExtent.width : inputSlot.Width;
                int lumaHeight = context.LumaOutExtent.height > 0 ? (int)context.LumaOutExtent.height : inputSlot.Height;

                HookGraphPlan plan;
                try
                {
                    plan = HookGraphPlanner.Plan(
                        shader, stage, context.OutputWidth, context.OutputHeight, context.Width, context.Height,
                        inputSlot.Width, inputSlot.Height, lumaWidth, lumaHeight, _maxImageDimension,
                        externalPlanSlots, accumulatedOffset);
                }
                catch (Exception exception)
                {
                    diagnostics.Add(new HookDiagnostic(
                        HookDiagnosticSeverity.Error, exception.Message, shader.Name, -1, 0));

                    // 规划异常属于图构建失败，不能按"跳过该脚本"处理，否则会误把半成品图当成成功结果。
                    graphBuildFailed = true;
                    continue;
                }

                for (int d = 0; d < plan.Diagnostics.Count; d++) diagnostics.Add(plan.Diagnostics[d]);

                // 只累计规划器判定为"//!WHEN 为假"的剪除；尺寸与绑定导致的剔除由诊断单独说明，不计入此数。
                whenPrunedPassCount += plan.WhenPrunedPassIndices.Count;

                if (!plan.HasWork) continue;

                VulkanHookStageGraph stageGraph = new(_context, _renderPassCache, _fullscreenVertexModule);
                if (!stageGraph.TryBuild(
                        plan, shader, inputSlot, GetOrCreateHookSetLayout, context.Compiler, out string? message,
                        externalGraphSlots, stageOutputExtent))
                {
                    stageGraph.Dispose();
                    diagnostics.Add(new HookDiagnostic(
                        HookDiagnosticSeverity.Error,
                        message ?? "外部着色器 Pass 编译失败，已回退基础管线。", shader.Name, -1, 0));

                    graphBuildFailed = true;
                    DisposeChain(chain);
                    return Array.Empty<VulkanHookStageGraph>();
                }

                chain.Add(stageGraph);

                outputExtent = new VkExtent2D((uint)plan.OutputWidth, (uint)plan.OutputHeight);

                // Plan 已把继承的累积偏移作为起点算进结果，这里直接沿用，不再叠加或反算。
                accumulatedOffset = plan.AccumulatedOffset;

                // VulkanHookStageGraph 只公开输出视图与描述符集：下一个着色器以视图为主槽输入，
                // 输出图像句柄留在该链自己的节点内，由它负责布局转换与释放。
                inputSlot = new VulkanHookStageGraph.Slot(
                    VkImage.Null, stageGraph.OutputView, graph.Sampler, stageGraph.OutputDescriptor,
                    plan.OutputWidth, plan.OutputHeight);
            }
        }
        catch (Exception exception)
        {
            diagnostics.Add(new HookDiagnostic(
                HookDiagnosticSeverity.Error,
                $"构建 {StageName(stage)} 阶段渲染图失败：{exception.Message}", string.Empty, -1, 0));

            graphBuildFailed = true;
            DisposeChain(chain);
            return Array.Empty<VulkanHookStageGraph>();
        }

        return chain.Count == 0 ? Array.Empty<VulkanHookStageGraph>() : chain.ToArray();
    }

    private static void DisposeChain(List<VulkanHookStageGraph> chain)
    {
        for (int i = 0; i < chain.Count; i++) chain[i].Dispose();
        chain.Clear();
    }

    private static string StageName(MpvHookStage stage) => stage == MpvHookStage.Luma ? "LUMA" : "MAIN";

    private VulkanHookStageGraph.Slot CreateStageInputSlot(
        HookGraphState graph, MpvHookStage stage, int slot, int width, int height, bool debandNeedsPass)
    {
        if (stage == MpvHookStage.Luma)
        {
            return new VulkanHookStageGraph.Slot(
                graph.LumaInputImages[slot], graph.LumaInputViews[slot], graph.Sampler, VkDescriptorSet.Null, width, height);
        }

        // MAIN 的初始主槽是 Deband（启用时）或 YUV→RGB（关闭时）写入的源域图像。
        int sourceIndex = debandNeedsPass ? 1 : 0;
        return new VulkanHookStageGraph.Slot(
            _texturePool.GetSourceImage(slot, sourceIndex), _texturePool.GetSourceView(slot, sourceIndex),
            graph.Sampler, VkDescriptorSet.Null, width, height);
    }

    private void CreateLumaInputResources(HookGraphState graph, int width, int height)
    {
        VkDeviceApi deviceApi = _deviceApi;
        VkRenderPass renderPass = _renderPassCache.GetIntermediate(LumaInputFormat);
        graph.LumaRenderPass = renderPass;
        VkExtent2D extent = new((uint)width, (uint)height);

        graph.LumaNormalizeFragmentModule = CreateShaderModule(BuiltInShaders.LumaNormalizeFragment, "luma_normalize.frag");

        // 归一化直接采样上传器的三平面描述符集（binding 0 为亮度平面）：上传器在本程序集内固定用
        // _yuvDescriptorSetLayout 分配该集合，因此管线布局必须采用同一布局，否则验证层报描述符集不兼容。
        graph.LumaNormalizePipelineLayout = CreatePipelineLayout(_yuvDescriptorSetLayout, LumaNormalizePushConstantSize);
        graph.LumaNormalizePipeline = CreatePipeline(
            renderPass, graph.LumaNormalizePipelineLayout, _fullscreenVertexModule,
            graph.LumaNormalizeFragmentModule, "luma_normalize");

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        for (int slot = 0; slot < HookFrameSlotCount; slot++)
        {
            VkImage image = CreateColorImage(deviceApi, LumaInputFormat, width, height);
            graph.LumaInputImages[slot] = image;
            graph.LumaInputMemories[slot] = AllocateAndBindImageMemory(deviceApi, image, memoryProperties);
            graph.LumaInputViews[slot] = CreateColorImageView(deviceApi, image, LumaInputFormat);
            graph.LumaInputLayouts[slot] = VkImageLayout.Undefined;
            graph.LumaInputFramebuffers[slot] = CreateFramebuffer(renderPass, graph.LumaInputViews[slot], extent);
        }
    }

    private void CreatePostMainResources(HookGraphState graph, uint width, uint height)
    {
        VkDeviceApi deviceApi = _deviceApi;
        VkRenderPass renderPass = _renderPassCache.GetIntermediate(IntermediateFormat);
        VkExtent2D extent = new(width, height);

        _context.InstanceApi.vkGetPhysicalDeviceMemoryProperties(
            _context.PhysicalDevice, out VkPhysicalDeviceMemoryProperties memoryProperties);

        for (int slot = 0; slot < HookFrameSlotCount; slot++)
        {
            VkImage image = CreateColorImage(deviceApi, IntermediateFormat, (int)width, (int)height);
            graph.PostMainImages[slot] = image;
            graph.PostMainMemories[slot] = AllocateAndBindImageMemory(deviceApi, image, memoryProperties);
            graph.PostMainViews[slot] = CreateColorImageView(deviceApi, image, IntermediateFormat);
            graph.PostMainLayouts[slot] = VkImageLayout.Undefined;
            graph.PostMainFramebuffers[slot] = CreateFramebuffer(renderPass, graph.PostMainViews[slot], extent);

            graph.PostMainSets[slot] = AllocateDescriptorSet(deviceApi, graph.Pool, _singleTextureDescriptorSetLayout);
            WriteSingleTextureDescriptor(graph.PostMainSets[slot], graph.PostMainViews[slot], graph.Sampler);
        }
    }

    // Stage 1 专用三平面描述符集：binding 0 为 LUMA 输出，binding 1/2 每帧从上传器描述符集复制，
    // 因此不需要改动上传器，也不改变无 hook 时 Stage 1 使用的单描述符集管线布局。
    private void AllocateStage1Sets(HookGraphState graph)
    {
        for (int slot = 0; slot < HookFrameSlotCount; slot++)
        {
            VulkanHookStageGraph[] chain = graph.LumaChains[slot];
            VkDescriptorSet descriptorSet = AllocateDescriptorSet(_deviceApi, graph.Pool, _yuvDescriptorSetLayout);
            WriteSingleTextureDescriptor(descriptorSet, chain[chain.Length - 1].OutputView, graph.Sampler);
            graph.Stage1Sets[slot] = descriptorSet;
        }
    }

    private void AllocateMainOutputSets(HookGraphState graph)
    {
        for (int slot = 0; slot < HookFrameSlotCount; slot++)
        {
            VulkanHookStageGraph[] chain = graph.MainChains[slot];
            VkDescriptorSet descriptorSet = AllocateDescriptorSet(_deviceApi, graph.Pool, _singleTextureDescriptorSetLayout);
            WriteSingleTextureDescriptor(descriptorSet, chain[chain.Length - 1].OutputView, graph.Sampler);
            graph.MainOutputSets[slot] = descriptorSet;
        }
    }

    // 每帧槽只在建图后同步一次色度视图：把上传器描述符集的 binding 1/2 复制到 Stage 1 专用集，
    // binding 0 在分配时已写入 LUMA 输出，因此不被覆盖。上传器重建会使渲染图整体失效并重新同步。
    private void CopyChromaDescriptors(int frameSlot, VkDescriptorSet source, VkDescriptorSet destination)
    {
        if (_stage1ChromaCopied[frameSlot]) return;

        const int firstBinding = 1;
        const int bindingCount = 2;
        VkCopyDescriptorSet* copies = stackalloc VkCopyDescriptorSet[bindingCount];

        for (int i = 0; i < bindingCount; i++)
        {
            uint binding = (uint)(firstBinding + i);
            copies[i] = new VkCopyDescriptorSet
            {
                srcSet = source,
                srcBinding = binding,
                srcArrayElement = 0,
                dstSet = destination,
                dstBinding = binding,
                dstArrayElement = 0,
                descriptorCount = 1,
            };
        }

        _deviceApi.vkUpdateDescriptorSets(0, null, bindingCount, copies);

        // 上传器按帧槽固定持有同一个三平面描述符集，帧槽内的视图只在 RebuildGpuResources 时变化，
        // 而那条路径会让渲染图整体重建并清空本标记，因此每个帧槽只需复制一次。
        _stage1ChromaCopied[frameSlot] = true;
    }

    private void WriteSingleTextureDescriptor(VkDescriptorSet descriptorSet, VkImageView view, VkSampler sampler)
    {
        VkDescriptorImageInfo* imageInfo = stackalloc VkDescriptorImageInfo[1];
        imageInfo[0] = new VkDescriptorImageInfo
        {
            sampler = sampler,
            imageView = view,
            imageLayout = VkImageLayout.ShaderReadOnlyOptimal,
        };

        VkWriteDescriptorSet write = new()
        {
            dstSet = descriptorSet,
            dstBinding = SingleTextureBinding,
            dstArrayElement = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = imageInfo,
        };

        _deviceApi.vkUpdateDescriptorSets(write);
    }

    // 每帧槽预留 4 个采样集与 6 个采样器绑定，覆盖 LUMA 输出、MAIN 输出与后置输出。
    private void CreateHookDescriptorPool(HookGraphState graph)
    {
        if (graph.Pool.IsNotNull) return;

        VkDescriptorPoolSize* poolSizes = stackalloc VkDescriptorPoolSize[1];
        poolSizes[0] = new VkDescriptorPoolSize(VkDescriptorType.CombinedImageSampler, HookSamplerBudget);

        VkDescriptorPoolCreateInfo createInfo = new()
        {
            maxSets = HookDescriptorSetBudget,
            poolSizeCount = 1,
            pPoolSizes = poolSizes,
        };

        VkResult result = _deviceApi.vkCreateDescriptorPool(in createInfo, out VkDescriptorPool pool);

        // 先登记句柄再校验结果：校验抛出时半成品仍由所在容器的 Dispose 统一回收。
        graph.Pool = pool;
        VulkanApi.CheckResult(result, "创建外部着色器描述符池失败。");
    }

    // 描述符集布局按采样绑定数量懒创建：binding 0 为 UBO，binding 1..N 为合并图像采样器。
    private VkDescriptorSetLayout GetOrCreateHookSetLayout(int sampledBindingCount)
    {
        if ((uint)sampledBindingCount > (uint)VulkanHookStageGraph.MaxSampledTextures)
            throw new NotSupportedException($"单个 Pass 最多允许 {VulkanHookStageGraph.MaxSampledTextures} 个纹理绑定。");

        if (_hookSetLayouts[sampledBindingCount].IsNotNull) return _hookSetLayouts[sampledBindingCount];

        uint bindingCount = (uint)sampledBindingCount + 1;
        VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[(int)bindingCount];

        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = VkDescriptorType.UniformBuffer,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
            pImmutableSamplers = null,
        };

        for (int i = 0; i < sampledBindingCount; i++)
        {
            bindings[i + 1] = new VkDescriptorSetLayoutBinding
            {
                binding = (uint)(i + 1),
                descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
                pImmutableSamplers = null,
            };
        }

        VkDescriptorSetLayoutCreateInfo createInfo = new()
        {
            bindingCount = bindingCount,
            pBindings = bindings,
        };

        VkResult result = _deviceApi.vkCreateDescriptorSetLayout(in createInfo, out VkDescriptorSetLayout layout);
        VulkanApi.CheckResult(result, "创建外部着色器 Pass 描述符集布局失败。");
        _hookSetLayouts[sampledBindingCount] = layout;
        return layout;
    }

    private VkSampler CreateHookSampler()
    {
        VkSamplerCreateInfo createInfo = new()
        {
            magFilter = VkFilter.Linear,
            minFilter = VkFilter.Linear,
            mipmapMode = VkSamplerMipmapMode.Linear,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipLodBias = 0f,
            anisotropyEnable = false,
            maxAnisotropy = 1f,
            compareEnable = false,
            compareOp = VkCompareOp.Always,
            minLod = 0f,
            maxLod = 0f,
            borderColor = VkBorderColor.FloatOpaqueBlack,
            unnormalizedCoordinates = false,
        };

        VkResult result = _deviceApi.vkCreateSampler(in createInfo, out VkSampler sampler);
        VulkanApi.CheckResult(result, "创建外部着色器采样器失败。");
        return sampler;
    }

    private int ResolveMaxImageDimension()
    {
        if (_maxImageDimension > 0) return _maxImageDimension;

        VkPhysicalDeviceProperties properties = _context.InstanceApi.vkGetPhysicalDeviceProperties(_context.PhysicalDevice);
        _maxImageDimension = (int)properties.limits.maxImageDimension2D;
        return _maxImageDimension;
    }

    private static VkDescriptorSet AllocateDescriptorSet(
        VkDeviceApi deviceApi, VkDescriptorPool pool, VkDescriptorSetLayout layout)
    {
        VkDescriptorSetLayout* layouts = stackalloc VkDescriptorSetLayout[1];
        layouts[0] = layout;

        VkDescriptorSetAllocateInfo allocateInfo = new()
        {
            descriptorPool = pool,
            descriptorSetCount = 1,
            pSetLayouts = layouts,
        };

        VkResult result = deviceApi.vkAllocateDescriptorSets(in allocateInfo, out VkDescriptorSet descriptorSet);
        VulkanApi.CheckResult(result, "分配外部着色器描述符集失败。");
        return descriptorSet;
    }

    private static VkImage CreateColorImage(VkDeviceApi deviceApi, VkFormat format, int width, int height)
    {
        VkImageCreateInfo createInfo = new()
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };

        VkResult result = deviceApi.vkCreateImage(in createInfo, out VkImage image);
        VulkanApi.CheckResult(result, $"创建外部着色器中间图像（{format}）失败。");
        return image;
    }

    private static VkDeviceMemory AllocateAndBindImageMemory(
        VkDeviceApi deviceApi, VkImage image, VkPhysicalDeviceMemoryProperties memoryProperties)
    {
        deviceApi.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);

        uint memoryTypeIndex = 0;
        bool found = false;
        for (int i = 0; i < memoryProperties.memoryTypeCount; i++)
        {
            if ((requirements.memoryTypeBits & (1u << i)) == 0) continue;
            if ((memoryProperties.memoryTypes[i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) == 0) continue;

            memoryTypeIndex = (uint)i;
            found = true;
            break;
        }

        if (!found) throw new NotSupportedException("未找到满足外部着色器中间图像要求的 DeviceLocal 内存类型。");

        VkMemoryAllocateInfo allocateInfo = new()
        {
            allocationSize = requirements.size,
            memoryTypeIndex = memoryTypeIndex,
        };

        VkResult result = deviceApi.vkAllocateMemory(&allocateInfo, out VkDeviceMemory memory);
        VulkanApi.CheckResult(result, "为外部着色器中间图像分配内存失败。");

        VkResult bindResult = deviceApi.vkBindImageMemory(image, memory, 0);
        if (bindResult != VkResult.Success)
        {
            deviceApi.vkFreeMemory(memory);
            VulkanApi.CheckResult(bindResult, "绑定外部着色器中间图像内存失败。");
        }

        return memory;
    }

    private static VkImageView CreateColorImageView(VkDeviceApi deviceApi, VkImage image, VkFormat format)
    {
        VkImageViewCreateInfo createInfo = new()
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            components = VkComponentMapping.Identity,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };

        VkResult result = deviceApi.vkCreateImageView(in createInfo, out VkImageView view);
        VulkanApi.CheckResult(result, $"创建外部着色器图像视图（{format}）失败。");
        return view;
    }

    // 建图请求的完整指纹：任一输入变化都产生不同的指纹，从而允许重新尝试；相同时抑制重复编译。
    // 尺寸拆成 uint 原始字段，使每帧调用的相等比较落在基元类型上，不产生装箱。
    private readonly record struct HookGraphRequest(
        int Generation, bool DebandNeedsPass,
        uint SourceWidth, uint SourceHeight, uint OutputWidth, uint OutputHeight);

    // 一次建图所拥有的全部 GPU 资源。构建期先写入临时实例，成功后才整体替换当前实例，
    // 使"新图建成前旧图仍然有效"成为结构上的保证，而不是靠调用顺序维持。
    private sealed class HookGraphState : IDisposable
    {
        private readonly VulkanContext _context;
        private readonly VkDeviceApi _deviceApi;

        internal HookGraphState(VulkanContext context, VkDeviceApi deviceApi)
        {
            _context = context;
            _deviceApi = deviceApi;
        }

        // 每个帧槽一条链
        internal VulkanHookStageGraph[][] LumaChains = Array.Empty<VulkanHookStageGraph[]>();
        internal VulkanHookStageGraph[][] MainChains = Array.Empty<VulkanHookStageGraph[]>();

        internal readonly VkDescriptorSet[] MainOutputSets = new VkDescriptorSet[HookFrameSlotCount];
        internal readonly VkDescriptorSet[] Stage1Sets = new VkDescriptorSet[HookFrameSlotCount];
        internal readonly VkDescriptorSet[] PostMainSets = new VkDescriptorSet[HookFrameSlotCount];
        internal readonly VkImageView[] LumaInputViews = new VkImageView[HookFrameSlotCount];
        internal readonly VkImage[] LumaInputImages = new VkImage[HookFrameSlotCount];
        internal readonly VkDeviceMemory[] LumaInputMemories = new VkDeviceMemory[HookFrameSlotCount];
        internal readonly VkFramebuffer[] LumaInputFramebuffers = new VkFramebuffer[HookFrameSlotCount];
        internal readonly VkImageLayout[] LumaInputLayouts = new VkImageLayout[HookFrameSlotCount];
        internal readonly VkImageView[] PostMainViews = new VkImageView[HookFrameSlotCount];
        internal readonly VkImage[] PostMainImages = new VkImage[HookFrameSlotCount];
        internal readonly VkDeviceMemory[] PostMainMemories = new VkDeviceMemory[HookFrameSlotCount];
        internal readonly VkFramebuffer[] PostMainFramebuffers = new VkFramebuffer[HookFrameSlotCount];
        internal readonly VkImageLayout[] PostMainLayouts = new VkImageLayout[HookFrameSlotCount];
        internal readonly bool[] Stage1ChromaCopied = new bool[HookFrameSlotCount];

        internal VkDescriptorPool Pool = VkDescriptorPool.Null;
        internal VkSampler Sampler = VkSampler.Null;

        internal VkShaderModule LumaNormalizeFragmentModule = VkShaderModule.Null;
        internal VkPipelineLayout LumaNormalizePipelineLayout = VkPipelineLayout.Null;
        internal VkPipeline LumaNormalizePipeline = VkPipeline.Null;
        internal VkRenderPass LumaRenderPass = VkRenderPass.Null;

        internal bool LumaActive;
        internal bool MainActive;
        internal VkExtent2D LumaOutExtent;
        internal VkExtent2D MainOutExtent;
        internal Vector2 LumaOffsetUv;
        internal Vector2 MainOffsetUv;

        // 建图期按阶段累计的剪除统计：声明总数与其中仅因 //!WHEN 为假被剪除的数量。
        // 沙盒据此区分"条件合法跳过"与"绑定缺失/尺寸非法导致的失效"，两者都表现为阶段未激活。
        internal int LumaDeclaredPassCount;
        internal int LumaWhenPrunedPassCount;
        internal int MainDeclaredPassCount;
        internal int MainWhenPrunedPassCount;

        // 构建该图时的输入条件：切换后作为"当前图指纹"，也用于判断旧图能否在失败后继续使用。
        internal HookGraphRequest Request;

        public void Dispose()
        {
            for (int slot = 0; slot < LumaChains.Length; slot++)
            {
                VulkanHookStageGraph[] chain = LumaChains[slot];
                for (int i = 0; i < chain.Length; i++) chain[i].Dispose();
            }

            for (int slot = 0; slot < MainChains.Length; slot++)
            {
                VulkanHookStageGraph[] chain = MainChains[slot];
                for (int i = 0; i < chain.Length; i++) chain[i].Dispose();
            }

            LumaChains = Array.Empty<VulkanHookStageGraph[]>();
            MainChains = Array.Empty<VulkanHookStageGraph[]>();

            ReleaseLumaInput();
            ReleasePostMain();

            // 描述符池持有全部采样集，先于采样器销毁；采样集内的视图由各图像对象自己持有。
            if (_context.HasDevice && Pool.IsNotNull) _deviceApi.vkDestroyDescriptorPool(Pool);

            Pool = VkDescriptorPool.Null;
            Array.Clear(MainOutputSets);
            Array.Clear(Stage1Sets);
            Array.Clear(PostMainSets);
            Array.Clear(Stage1ChromaCopied);

            if (_context.HasDevice && Sampler.IsNotNull) _deviceApi.vkDestroySampler(Sampler);
            Sampler = VkSampler.Null;
        }

        internal void ReleaseLumaInput()
        {
            if (_context.HasDevice)
            {
                for (int slot = 0; slot < HookFrameSlotCount; slot++)
                {
                    if (LumaInputFramebuffers[slot].IsNotNull) _deviceApi.vkDestroyFramebuffer(LumaInputFramebuffers[slot]);
                    if (LumaInputViews[slot].IsNotNull) _deviceApi.vkDestroyImageView(LumaInputViews[slot]);
                    if (LumaInputImages[slot].IsNotNull) _deviceApi.vkDestroyImage(LumaInputImages[slot]);
                    if (LumaInputMemories[slot].IsNotNull) _deviceApi.vkFreeMemory(LumaInputMemories[slot]);
                }

                if (LumaNormalizePipeline.IsNotNull) _deviceApi.vkDestroyPipeline(LumaNormalizePipeline);
                if (LumaNormalizePipelineLayout.IsNotNull) _deviceApi.vkDestroyPipelineLayout(LumaNormalizePipelineLayout);
                if (LumaNormalizeFragmentModule.IsNotNull) _deviceApi.vkDestroyShaderModule(LumaNormalizeFragmentModule);
            }

            Array.Clear(LumaInputFramebuffers);
            Array.Clear(LumaInputViews);
            Array.Clear(LumaInputImages);
            Array.Clear(LumaInputMemories);
            Array.Clear(LumaInputLayouts);

            LumaNormalizePipeline = VkPipeline.Null;
            LumaNormalizePipelineLayout = VkPipelineLayout.Null;
            LumaNormalizeFragmentModule = VkShaderModule.Null;
            LumaRenderPass = VkRenderPass.Null;
        }

        internal void ReleasePostMain()
        {
            if (_context.HasDevice)
            {
                for (int slot = 0; slot < HookFrameSlotCount; slot++)
                {
                    if (PostMainFramebuffers[slot].IsNotNull) _deviceApi.vkDestroyFramebuffer(PostMainFramebuffers[slot]);
                    if (PostMainViews[slot].IsNotNull) _deviceApi.vkDestroyImageView(PostMainViews[slot]);
                    if (PostMainImages[slot].IsNotNull) _deviceApi.vkDestroyImage(PostMainImages[slot]);
                    if (PostMainMemories[slot].IsNotNull) _deviceApi.vkFreeMemory(PostMainMemories[slot]);
                }
            }

            Array.Clear(PostMainFramebuffers);
            Array.Clear(PostMainViews);
            Array.Clear(PostMainImages);
            Array.Clear(PostMainMemories);
            Array.Clear(PostMainLayouts);
        }
    }
}

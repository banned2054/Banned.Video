using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Models;
using System.Globalization;
using System.Text;

namespace Banned.Video.Sandbox.Presentation.Views;

public sealed partial class MainWindow
{
    private readonly StringBuilder _diagnosticsBuilder = new(1024);
    private readonly StringBuilder _hookStatusBuilder = new(256);

    // 诊断路径允许分配，不在渲染热路径内。
    private void UpdateDiagnostics()
    {
        StringBuilder builder = _diagnosticsBuilder;
        builder.Clear();

        try
        {
            builder.Append("backend: ").Append(_engine.BackendName)
                   .Append(" | initialized: ").Append(_engine.IsInitialized)
                   .AppendLine();

            VulkanDiagnostics diagnostics = _engine.Diagnostics;
            VideoRenderOptions options    = BuildRenderOptions();
            builder.Append("device: ").Append(diagnostics.DeviceName).AppendLine();
            builder.Append("instance API: ").Append(FormatApiVersion(diagnostics.InstanceApiVersion))
                   .Append(" | device API: ").Append(FormatApiVersion(diagnostics.DeviceApiVersion)).AppendLine();
            builder.Append("driver: ").Append(FormatDriverVersion(diagnostics.DriverVersion)).AppendLine();
            builder.Append("swapchain: ").Append(diagnostics.SwapchainFormat).AppendLine();
            builder.Append("10-bit native: ").Append(diagnostics.Native16BitTextureSupported)
                   .Append(" | upload path: ").Append(diagnostics.ActiveUploadPath).AppendLine();
            builder.Append("frame: ").Append(LastSubmittedDescriptor.Width).Append('x').Append(LastSubmittedDescriptor.Height)
                   .Append(' ').Append(LastSubmittedDescriptor.PixelFormat)
                   .Append(' ').Append(LastSubmittedDescriptor.ColorMatrix)
                   .Append(' ').Append(LastSubmittedDescriptor.ColorRange)
                   .Append(" | filter: ").Append(_currentFilter)
                   .Append(" | pattern: ").Append(_currentPattern);
            AppendQualityDiagnostics(builder, options);
            AppendHdrDiagnostics(builder, options);
            builder.Append("validation: ").Append(diagnostics.ValidationEnabled ? "enabled" : "disabled")
                   .Append(", errors=").Append(diagnostics.ValidationErrorCount)
                   .Append(", warnings=").Append(diagnostics.ValidationWarningCount).AppendLine();

            if (!string.IsNullOrEmpty(diagnostics.LastError))
            {
                builder.Append("last error: ").Append(diagnostics.LastError).AppendLine();
            }
        }
        catch (Exception exception)
        {
            builder.Append("diagnostics unavailable: ").Append(exception.GetType().Name)
                   .Append(": ").Append(exception.Message).AppendLine();
        }

        if (!string.IsNullOrEmpty(_startupError))
        {
            builder.Append("startup error: ").Append(_startupError).AppendLine();
        }

        var presentation = VideoView.PresentationDiagnostics;
        builder.Insert(0, $"presentation: {presentation.RequestedMode} → {presentation.Path}, {presentation.BackendName}, " +
                          $"{presentation.PixelWidth}x{presentation.PixelHeight}, generation={presentation.Generation}, " +
                          $"readback={presentation.ReadbackBytes} B, reason={presentation.FallbackReason ?? presentation.Error ?? "none"}\n");
        builder.Append("hot-path max alloc: ").Append(VideoView.MaxAllocatedBytesSteadyState)
               .Append(" B/frame (frames=").Append(VideoView.SteadyStateFrames).Append(')')
               .AppendLine()
               .Append("hot-path last alloc: ").Append(VideoView.AllocatedBytesLastFrame).Append(" B")
               .Append(" | composition: attached=").Append(VideoView.IsCompositionAttached)
               .Append(", delivered=").Append(presentation.FramesDelivered)
               .Append(", slots=").Append(VideoView.SharedSlotCount)
               .Append(", updateAlloc=").Append(presentation.UpdateAllocations);

        if (VideoView.LastPresentationError is { } compositionError)
            builder.AppendLine().Append("composition error: ").Append(compositionError);

        DiagnosticsText.Text = builder.ToString();
        UpdateHookStatus();
    }

    // hook 状态只在加载/清除与诊断定时器触发时刷新，不进入每帧渲染路径。
    private void UpdateHookStatus()
    {
        StringBuilder builder = _hookStatusBuilder;
        builder.Clear();

        MpvHookShader? shader = _loadedHookShader;
        if (shader is null)
        {
            builder.Append("hook: 未加载外部着色器 / none loaded");
            if (_engine.IsInitialized)
                builder.Append(" | engine shaders=").Append(_engine.HookShaderCount);
        }
        else
        {
            builder.Append("hook: ").Append(shader.Name)
                   .Append(" | hash: ").Append(FormatSourceHash(shader.SourceHash))
                   .Append(" | passes: ").Append(shader.Passes.Count)
                   .Append(" | engine shaders=").Append(_engine.HookShaderCount)
                   .Append(" | generation=").Append(_engine.HookShaderGeneration);

            AppendHookDiagnostics(builder, "parse", shader.Diagnostics);

            // 建图期诊断来自 Vulkan 后端的内部契约（InternalsVisibleTo 授予沙盒）：解析通过但尺寸非法、
            // 绑定缺失或着色器编译失败都会在这里暴露，而不是只表现为画面没有变化。
            AppendHookDiagnostics(builder, "graph", _engine.HookDiagnostics);
        }

        if (!string.IsNullOrEmpty(_hookLoadError))
        {
            builder.AppendLine().Append("hook error: ").Append(_hookLoadError);
        }

        HookStatusText.Text = builder.ToString();
    }

    // 诊断逐条列出严重级别、Pass 索引与行号；parse 来自解析器，graph 来自 Vulkan 后端建图。
    private static void AppendHookDiagnostics(StringBuilder builder, string origin, IReadOnlyList<HookDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0) return;

        builder.AppendLine().Append(origin).Append(" diagnostics: ").Append(diagnostics.Count);
        for (int i = 0; i < diagnostics.Count; i++)
        {
            HookDiagnostic diagnostic = diagnostics[i];
            builder.AppendLine().Append("  [").Append(diagnostic.Severity)
                   .Append("] pass=").Append(diagnostic.PassIndex)
                   .Append(", line=").Append(diagnostic.LineNumber)
                   .Append(", ").Append(diagnostic.Message);
        }
    }

    // 摘要前 8 位足以在界面上区分不同脚本，完整摘要仍保留在模型里供缓存与失效判定。
    private static string FormatSourceHash(string sourceHash) =>
        sourceHash.Length <= 8 ? sourceHash : sourceHash[..8];

    // Deband / 抖动摘要取自当前下发的渲染选项，与后端实际使用的值一致。
    private static void AppendQualityDiagnostics(StringBuilder builder, VideoRenderOptions options)
    {
        if (options.DebandEnabled)
        {
            builder.Append(" | deband: on (iter=").Append(options.DebandIterations)
                   .Append(", thr=").Append(FormatDebandThreshold(options.DebandThreshold))
                   .Append(", range=").Append(FormatDebandRange(options.DebandRange)).Append("px)");
        }
        else
        {
            builder.Append(" | deband: off");
        }

        builder.Append(options.DitherEnabled ? " | dither: blue-noise 64x64" : " | dither: off").AppendLine();
    }

    // HDR 阶段参数由 Core 的纯函数给出，其中的有效源峰值已按 Override 开关与帧内元数据解析，与渲染后端实际使用的一致。
    private void AppendHdrDiagnostics(StringBuilder builder, VideoRenderOptions options)
    {
        builder.Append("hdr: ");
        if (LastSubmittedDescriptor.Width <= 0)
        {
            builder.Append("n/a").AppendLine();
            return;
        }

        HdrToneMapParameters parameters = ColorPipelineMath.ComputeHdrToneMapParameters(LastSubmittedDescriptor, options);
        builder.Append("transfer: ").Append(FormatTransferName(parameters.SourceTransfer))
               .Append(" -> ").Append(FormatTransferName(parameters.TargetTransfer))
               .Append(" | ");

        if (!parameters.NeedsPass)
        {
            builder.Append("pass-through").AppendLine();
            return;
        }

        builder.Append("tone-map: ").Append(parameters.ToneMappingEnabled ? "BT.2390" : "off")
               .Append(" (peak=").Append(parameters.SourcePeakNits)
               .Append(" -> target=").Append(parameters.TargetPeakNits)
               .Append(" nits)");
        // HLG 的 OOTF 不用内容峰值，而用相互独立的参考显示峰值与系统伽马；HLG 源时一并列出，便于直接看到这两项的解析结果。
        if (parameters.SourceTransfer == TransferFunction.Hlg)
        {
            builder.Append(" | hlg reference peak=").Append(parameters.HlgReferencePeakNits)
                   .Append(" nits, system gamma=").Append(parameters.HlgSystemGamma.ToString("0.###", CultureInfo.InvariantCulture));
        }

        builder.AppendLine();
    }

    // 诊断面板使用的传输函数简称。
    private static string FormatTransferName(TransferFunction transfer) => transfer switch
    {
        TransferFunction.Bt1886 => "BT.1886",
        TransferFunction.Pq     => "PQ",
        TransferFunction.Hlg    => "HLG",
        _                       => "sRGB",
    };

    // Vulkan 版本号编码为 major(10) / minor(10) / patch(12)，此处展开为可读形式。
    private static string FormatApiVersion(uint version)
    {
        uint major = version >> 22;
        uint minor = (version >> 12) & 0x3FF;
        uint patch = version & 0xFFF;
        return $"{major}.{minor}.{patch} (0x{version:X8})";
    }

    // 驱动版本号编码由厂商定义，同时给出十六进制原文与十进制值便于对照。
    private static string FormatDriverVersion(uint version) =>
        $"0x{version:X8} ({version})";
}

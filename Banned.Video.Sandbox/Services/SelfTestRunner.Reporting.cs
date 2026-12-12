using Banned.Video.Sandbox.Utils;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using Banned.Video.Vulkan.Utils;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Banned.Video.Sandbox.Services;

internal sealed partial class SelfTestRunner
{
    private void RecordResult(string name, bool passed, string detail) =>
        RecordResult(name, passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, detail);

    private void RecordResult(string name, SelfTestOutcome outcome, string detail, bool includeExternalHookContext = true)
    {
        // 跳过项既不计入 PASS 也不使整体失败，但会进入报告并计入跳过数；只有失败改写整体判定。
        switch (outcome)
        {
            case SelfTestOutcome.Pass:
                _passedCount++;
                break;
            case SelfTestOutcome.Skip:
                _skippedCount++;
                break;
            default:
                _failedCount++;
                break;
        }

        // 专项页面借用或更换了引擎，其结果不能追加主窗口外部脚本的现场。
        string hookContext = includeExternalHookContext && !IsHookHostActive ? FormatHookContext() : string.Empty;
        _reportLines.Add($"[{FormatOutcome(outcome)}] {name}: {detail}{hookContext}");
    }

    // 明确记录一条未考核项：理由必须写清缺少哪项取证前提，使报告不会把它误读为已通过。
    private void RecordSkip(string name, string reason) =>
        RecordResult(name, SelfTestOutcome.Skip, reason);

    private static string FormatOutcome(SelfTestOutcome outcome) => outcome switch
    {
        SelfTestOutcome.Pass => "PASS",
        SelfTestOutcome.Skip => "SKIP",
        _                    => "FAIL",
    };

    // 未挂载 hook 时返回空串，保持既有报告格式不变。
    private string FormatHookContext()
    {
        if (_window.LoadedHookShader is null) return string.Empty;

        VulkanRenderEngine engine = _window.Engine;
        return string.Create(CultureInfo.InvariantCulture,
            $", hook[luma={engine.IsLumaHookActive} {engine.LumaOutputExtent.width}x{engine.LumaOutputExtent.height}, " +
            $"main={engine.IsMainHookActive} {engine.MainOutputExtent.width}x{engine.MainOutputExtent.height}, rebuilds={engine.HookGraphRebuildCount}]");
    }

    private void CaptureHookState()
    {
        if (_hookState is not null) return;

        EvaluateHookRequirement();
        _hookState = BuildHookStateLine();
        _shadercState = BuildShadercStateLine();
    }

    /// <summary>
    ///     <para>将实际关闭结果写入报告，再回调自检进程的退出码。</para>
    ///     <para>Writes the actual close result to the report before passing back the self-test process exit code.</para>
    /// </summary>
    /// <param name="failure">
    ///     <para>关闭失败原因。收到已确认的 Closed 事件时为空。</para>
    ///     <para>The reason for a failed close, or null after the confirmed Closed event.</para>
    /// </param>
    /// <param name="windowClosed">
    ///     <para>是否收到实际关窗事件。</para>
    ///     <para>Whether the actual window closed event arrived.</para>
    /// </param>
    /// <param name="drainInitiallyPending">
    ///     <para>启动排空时任务是否仍在等待，未启动则为空。</para>
    ///     <para>Whether the task was pending when drain started, or null if it never started.</para>
    /// </param>
    /// <param name="drainDelayed">
    ///     <para>是否超过常规关闭的等待提示阈值。</para>
    ///     <para>Whether the drain exceeded the normal close status threshold.</para>
    /// </param>
    /// <param name="drainStatus">
    ///     <para>生成证据时的排空任务状态，未启动则为空。</para>
    ///     <para>The drain task state when recording evidence, or null if it never started.</para>
    /// </param>
    internal void FinishAfterClose(string? failure, bool windowClosed, bool? drainInitiallyPending, bool drainDelayed, TaskStatus? drainStatus)
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();

        bool passed = false;
        string closeEvidence = $"closingCanceled={_closeObserved}, windowClosed={windowClosed}, " +
                               $"drainInitiallyPending={drainInitiallyPending?.ToString() ?? "unknown"}, drainDelayed={drainDelayed}";
        if (failure is null && windowClosed)
        {
            VulkanDiagnostics diagnostics = _window.Engine.Diagnostics;
            passed = _closeObserved && diagnostics is { ValidationErrorCount: 0, ValidationWarningCount: 0 };
            closeEvidence += $", drain=confirmed, engineDisposed=True, validationErrors={diagnostics.ValidationErrorCount}, " +
                             $"validationWarnings={diagnostics.ValidationWarningCount}";
        }
        else
        {
            closeEvidence += $", drainStatus={drainStatus?.ToString() ?? "not started"}, engineDisposal=unconfirmed, closeFailure={failure}";
        }

        var handles = D3D11TextureSharing.HandleCounts;
        passed &= handles.Created == handles.Closed && handles.Failed == 0;
        closeEvidence += $", sharedNT(created/closed/failed)={handles.Created}/{handles.Closed}/{handles.Failed}";
        RecordResult("WindowClose", passed ? SelfTestOutcome.Pass : SelfTestOutcome.Fail, closeEvidence, false);
        if (_verifySharedClose)
        {
            long? deliveriesAfterDrainStarted = _window.SharedFramesDelivered - _sharedFramesWhenDrainStarted;
            RecordResult(M6SharedWindowCloseCheck, passed && _sharedAtClose ? SelfTestOutcome.Pass : SelfTestOutcome.Fail,
                         $"{_sharedCloseEvidence ?? "Shared presentation at close was not captured"}, " +
                         $"deliveredAfterDrainStarted={deliveriesAfterDrainStarted?.ToString() ?? "unknown"}, {closeEvidence}", false);
        }

        if (_hookState is not null) _reportLines.Add(_hookState);
        if (_shadercState is not null) _reportLines.Add(_shadercState);

        bool written = WriteReport(_reportPath, _reportLines, _passedCount, _failedCount, _skippedCount);
        _onCompleted(written && _failedCount == 0 ? 0 : 1);
    }

    // 按既有报告格式落盘；返回 false 表示写入失败，由调用方按失败处理。
    // SUMMARY 显式列出跳过数，避免"全部通过"掩盖未考核项。
    private static bool WriteReport(string reportPath, IReadOnlyList<string> resultLines, int passedCount, int failedCount, int skippedCount)
    {
        bool allPassed = failedCount == 0;
        StringBuilder report = new(2048);
        report.AppendLine("Banned.Video Sandbox Self-Test Report");
        report.AppendLine($"Timestamp (UTC): {DateTime.UtcNow:O}");
        report.AppendLine();

        foreach (string line in resultLines)
            report.AppendLine(line);

        report.AppendLine();
        report.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY: {passedCount} passed, {failedCount} failed, {skippedCount} skipped"));
        report.AppendLine($"OVERALL: {(allPassed ? "PASS" : "FAIL")}");

        // 失败现场留档：整份报告额外复制到 %TEMP% 下的固定目录，并在原报告末尾给出复制路径。
        if (!allPassed && TryCopyFailureLog(report.ToString(), out string? failureCopyPath))
            report.AppendLine($"FAILURE_LOG_COPY: {failureCopyPath}");

        try
        {
            string? directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 写入自检报告失败: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    // 失败现场留档：把整份报告复制到 %TEMP%\bv_m6_logs\，文件名带 UTC 时间戳；任何失败都只记录日志，不影响主报告落盘。
    private static bool TryCopyFailureLog(string reportText, out string? copyPath)
    {
        copyPath = null;

        try
        {
            string directory = Path.Combine(Path.GetTempPath(), "bv_m6_logs");
            Directory.CreateDirectory(directory);

            string fileName = $"selftest-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.txt";
            string path     = Path.GetFullPath(Path.Combine(directory, fileName));
            File.WriteAllText(path, reportText, new UTF8Encoding(false));

            copyPath = path;
            return true;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 写入失败日志副本失败: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    ///     <para>按标准报告格式向报告路径写入单行 <c>[FAIL] ScreenSelection</c> 结果，供启动阶段选屏失败、不展示窗口直接退出时使用。</para>
    ///     <para>Writes a single <c>[FAIL] ScreenSelection</c> result to the report path in the standard report format, used when screen selection fails at startup and the app exits without showing a window.</para>
    /// </summary>
    /// <param name="reportPath">
    ///     <para>验收报告文本文件的目标路径。</para>
    ///     <para>Destination path for the verification report text file.</para>
    /// </param>
    /// <param name="failure">
    ///     <para>由 <see cref="SelfTestScreens.TrySelectScreen" /> 给出的选屏失败原因。</para>
    ///     <para>The screen-selection failure reason reported by <see cref="SelfTestScreens.TrySelectScreen" />.</para>
    /// </param>
    internal static void WriteScreenSelectionFailure(string reportPath, string failure) =>
        WriteReport(reportPath, [$"[FAIL] ScreenSelection: {failure}"], 0, 1, 0);

    // 单条自检结果的三态：跳过表示前提不成立、该项并未考核，既不进入通过数也不使整体失败。
    private enum SelfTestOutcome
    {
        Pass,
        Skip,
        Fail,
    }
}

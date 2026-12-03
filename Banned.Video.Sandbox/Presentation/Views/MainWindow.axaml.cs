using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Banned.Video.Vulkan.Models;
using Banned.Video.Vulkan.Services;
using System;
using System.Diagnostics;
using System.Text;

namespace Banned.Video.Sandbox.Presentation.Views;

/// <summary>
///     <para>沙盒主窗口：组装 Vulkan 渲染后端与原生视频宿主控件，并实时展示后端诊断与热路径分配统计。</para>
///     <para>Sandbox main window that assembles the Vulkan render backend with the native video host control and continuously reports backend diagnostics and hot-path allocation statistics.</para>
/// </summary>
public sealed partial class MainWindow : Window
{
    private static readonly TimeSpan DiagnosticsInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ReattachDelay = TimeSpan.FromMilliseconds(500);

    private readonly VulkanRenderEngine _engine = new();
    private readonly DispatcherTimer _diagnosticsTimer;
    private readonly DispatcherTimer _reattachTimer;
    private readonly EventHandler _diagnosticsTickHandler;
    private readonly EventHandler _reattachTickHandler;

    private readonly Panel? _videoHost;
    private readonly StringBuilder _diagnosticsBuilder = new(512);

    private string? _startupError;
    private bool _reattachPending;
    private bool _closed;

    /// <summary>
    ///     <para>初始化窗口组件、渲染后端与诊断定时器；后端初始化失败只记录错误，窗口仍照常显示。</para>
    ///     <para>Initializes window components, the render backend and the diagnostics timer; a backend initialization failure is recorded without preventing the window from showing.</para>
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();

        _videoHost              = VideoView.Parent as Panel;
        _diagnosticsTickHandler = OnDiagnosticsTick;
        _reattachTickHandler    = OnReattachTick;

        _diagnosticsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = DiagnosticsInterval };
        _diagnosticsTimer.Tick += _diagnosticsTickHandler;

        _reattachTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = ReattachDelay };
        _reattachTimer.Tick += _reattachTickHandler;

        try
        {
            _engine.Initialize();
        }
        catch (Exception exception)
        {
            _startupError = exception.GetType().Name + ": " + exception.Message;
            Debug.WriteLine($"[Sandbox] Vulkan 后端初始化失败: {_startupError}");
        }

        VideoView.Engine = _engine;

        _diagnosticsTimer.Start();
        Closed += OnClosed;
    }

    private void OnDiagnosticsTick(object? sender, EventArgs e) => UpdateDiagnostics();

    private void OnToggleSurfaceClick(object? sender, RoutedEventArgs e)
    {
        if (_videoHost is null || _closed || _reattachPending) return;

        if (ReferenceEquals(VideoView.Parent, _videoHost))
        {
            // 移出视觉树后 NativeControlHost 会销毁原生子窗口，帧回调同步分离呈现表面。
            _videoHost.Children.Remove(VideoView);
            SurfaceToggleButton.Content = "重新附着 / Reattach Surface";
            return;
        }

        // 延迟重加，确保 NativeControlHost 的排队销毁在重建原生窗口之前真实执行。
        _reattachPending = true;
        SurfaceToggleButton.IsEnabled = false;
        _reattachTimer.Start();
    }

    private void OnReattachTick(object? sender, EventArgs e)
    {
        _reattachTimer.Stop();
        _reattachPending = false;
        SurfaceToggleButton.IsEnabled = true;

        if (_videoHost is null || _closed || ReferenceEquals(VideoView.Parent, _videoHost)) return;

        _videoHost.Children.Add(VideoView);
        SurfaceToggleButton.Content = "分离表面 / Detach Surface";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _diagnosticsTimer.Stop();
        _reattachTimer.Stop();
        Closed -= OnClosed;

        // 关闭时视觉树分离顺序不确定，此处显式分离表面，保证 Dispose 前不再持有原生句柄。
        VideoView.Engine = null;
        try
        {
            _engine.DetachSurface();
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"[Sandbox] 关闭时分离表面失败: {exception.GetType().Name}: {exception.Message}");
        }

        _engine.Dispose();
    }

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
            builder.Append("device: ").Append(diagnostics.DeviceName).AppendLine();
            builder.Append("instance API: ").Append(FormatApiVersion(diagnostics.InstanceApiVersion))
                   .Append(" | device API: ").Append(FormatApiVersion(diagnostics.DeviceApiVersion)).AppendLine();
            builder.Append("driver: ").Append(FormatDriverVersion(diagnostics.DriverVersion)).AppendLine();
            builder.Append("swapchain: ").Append(diagnostics.SwapchainFormat).AppendLine();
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

        builder.Append("hot-path max alloc: ").Append(VideoView.MaxAllocatedBytesSteadyState)
               .Append(" B/frame (frames=").Append(VideoView.SteadyStateFrames).Append(')')
               .AppendLine()
               .Append("hot-path last alloc: ").Append(VideoView.AllocatedBytesLastFrame).Append(" B");

        DiagnosticsText.Text = builder.ToString();
    }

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

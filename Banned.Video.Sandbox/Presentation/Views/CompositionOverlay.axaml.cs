using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using System.Globalization;

namespace Banned.Video.Sandbox.Presentation.Views;

/// <summary>
///     <para>视频上方的半透明验收叠层：悬浮控制栏与进度条、圆角裁剪容器，以及由代码驱动横向滚动的 OSD 文本块；整层不拦截鼠标也不绘制全屏底色。</para>
///     <para>Semi-transparent verification overlay above the video: a floating control bar with a progress slider, a rounded clip container, and code-driven horizontally scrolling OSD blocks; the whole layer neither intercepts the mouse nor paints a full-screen backdrop.</para>
/// </summary>
/// <remarks>
///     <para>
///         控件只负责呈现，不持有渲染引擎或计时统计；<see cref="AdvanceOverlay" /> 提供确定性推进入口，供自动化自检在不依赖真实时间的情况下驱动滚动。
///         内部定时器按固定步长调用同一入口，使交互运行与自检运行共享同一套动画状态。
///     </para>
///     <para>
///         The control only presents; it owns neither the render engine nor timing statistics. <see cref="AdvanceOverlay" /> is the deterministic
///         advance entry the automated self-test uses to drive scrolling without wall-clock time, and the internal timer calls the same entry with
///         a fixed step so interactive and self-test runs share one animation state.
///     </para>
/// </remarks>
public sealed partial class CompositionOverlay : UserControl
{
    private const int OsdItemCount = 6;

    // OSD 单条循环跨度（逻辑单位）：超过最宽沙盒窗口再留出左右余量，使每条文本都能完整进出画面。
    private const double OsdCycleExtra = 360.0;
    private const double OsdMinCycleWidth = 640.0;

    // 固定步长：定时器与自检都按 1/60 s 推进，推进结果只取决于调用次数，不依赖真实时间。
    private const double OsdStepSeconds = 1.0 / 60.0;

    private static readonly TimeSpan OsdTickInterval = TimeSpan.FromMilliseconds(16.6667);

    private static readonly IBrush OsdBackground = new SolidColorBrush(Color.FromArgb(0x66, 0x10, 0x18, 0x20));
    private static readonly IBrush OsdForeground = new SolidColorBrush(Color.FromArgb(0xE6, 0xF2, 0xF6, 0xFA));

    private readonly Border[] _osdBars = new Border[OsdItemCount];
    private readonly double[] _osdSpeeds = new double[OsdItemCount];
    private readonly double[] _osdPhases = new double[OsdItemCount];
    private readonly DispatcherTimer _osdTimer;
    private readonly EventHandler _osdTickHandler;

    private double _osdDistance;

    // 默认收起：现有画质自检以视频控件截屏取证，叠层默认开启会污染这些证据；宿主界面与自检都显式打开。
    private bool _overlayVisible;

    /// <summary>
    ///     <para>初始化叠层组件、创建 OSD 文本块并启动固定步长滚动定时器。</para>
    ///     <para>Initializes the overlay components, creates the OSD blocks, and starts the fixed-step scrolling timer.</para>
    /// </summary>
    public CompositionOverlay()
    {
        InitializeComponent();

        _osdTickHandler = OnOsdTick;
        CreateOsdBars();

        _osdTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = OsdTickInterval };
        _osdTimer.Tick += _osdTickHandler;

        ApplyOverlayVisibility();
    }

    /// <summary>
    ///     <para>获取控制栏与 OSD 是否整体可见。</para>
    ///     <para>Gets whether the control bar and OSD are visible as a whole.</para>
    /// </summary>
    internal bool IsOverlayVisible => _overlayVisible;

    /// <summary>
    ///     <para>获取圆角裁剪容器是否处于启用状态。</para>
    ///     <para>Gets whether the rounded clip container is enabled.</para>
    /// </summary>
    internal bool IsClipScenarioEnabled => ClipContainer.IsVisible;

    /// <summary>
    ///     <para>获取圆角裁剪容器使用的逻辑圆角半径。</para>
    ///     <para>Gets the logical corner radius used by the rounded clip container.</para>
    /// </summary>
    internal double ClipCornerRadius => ClipContainer.CornerRadius.TopLeft;

    /// <summary>
    ///     <para>设置控制栏与 OSD 的整体显隐；隐藏只收起这两项，不影响圆角裁剪容器。</para>
    ///     <para>Sets whether the control bar and OSD are shown; hiding collapses only these two and leaves the rounded clip container untouched.</para>
    /// </summary>
    /// <param name="visible">
    ///     <para>为 <see langword="true" /> 时显示控制栏与 OSD。</para>
    ///     <para><see langword="true" /> shows the control bar and OSD.</para>
    /// </param>
    internal void SetOverlayVisible(bool visible)
    {
        _overlayVisible = visible;
        ApplyOverlayVisibility();
    }

    /// <summary>
    ///     <para>启用或收起圆角裁剪容器；启用后容器内部纯色矩形应被四角裁剪，透出下方视频。</para>
    ///     <para>Enables or collapses the rounded clip container; while enabled, the solid fill inside is clipped at the four corners so the video shows through.</para>
    /// </summary>
    /// <param name="enabled">
    ///     <para>为 <see langword="true" /> 时显示圆角裁剪容器。</para>
    ///     <para><see langword="true" /> shows the rounded clip container.</para>
    /// </param>
    internal void SetClipScenarioEnabled(bool enabled)
    {
        ClipContainer.IsVisible = enabled;
    }

    /// <summary>
    ///     <para>设置进度条百分比并同步时间文本；取值被夹取到 <c>[0, 100]</c>。</para>
    ///     <para>Sets the progress percentage and synchronizes the time text; the value is clamped into <c>[0, 100]</c>.</para>
    /// </summary>
    /// <param name="percent">
    ///     <para>进度条百分比。</para>
    ///     <para>Progress percentage.</para>
    /// </param>
    internal void SetProgressValue(double percent)
    {
        if (!double.IsFinite(percent)) return;

        double clamped = Math.Clamp(percent, 0.0, 100.0);
        ProgressSlider.Value = clamped;
        UpdateTimeText(clamped);
    }

    /// <summary>
    ///     <para>按给定秒数确定性推进 OSD 横向滚动；不读取真实时间，自检可用固定步长获得可复现位置。</para>
    ///     <para>Advances the OSD horizontal scrolling deterministically by the given number of seconds without reading wall-clock time, so self-tests can reproduce positions with a fixed step.</para>
    /// </summary>
    /// <param name="seconds">
    ///     <para>推进的秒数；非有限值或非正值被忽略。</para>
    ///     <para>Seconds to advance; non-finite or non-positive values are ignored.</para>
    /// </param>
    internal void AdvanceOverlay(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0.0) return;

        _osdDistance += seconds;
        LayoutOsdBars();
    }

    /// <summary>
    ///     <para>获取控制栏在叠层局部坐标系中的矩形；尚未完成布局时返回空矩形。</para>
    ///     <para>Gets the control bar rectangle in the overlay's local coordinate space, or an empty rectangle before layout completes.</para>
    /// </summary>
    /// <returns>
    ///     <para>控制栏矩形，单位为逻辑单位。</para>
    ///     <para>The control bar rectangle in logical units.</para>
    /// </returns>
    internal Rect GetControlBarRectInLocal()
    {
        if (ControlBar.Bounds.Width <= 0.0 || ControlBar.Bounds.Height <= 0.0) return default;

        Point? origin = ControlBar.TranslatePoint(new Point(0.0, 0.0), this);
        return origin is { } point ? new Rect(point, ControlBar.Bounds.Size) : default;
    }

    /// <summary>
    ///     <para>获取圆角裁剪容器在叠层局部坐标系中的矩形；尚未完成布局或容器处于收起状态时返回空矩形。</para>
    ///     <para>Gets the rounded clip container rectangle in the overlay's local coordinate space, or an empty rectangle before layout completes or while the container is collapsed.</para>
    /// </summary>
    /// <returns>
    ///     <para>裁剪容器矩形，单位为逻辑单位。</para>
    ///     <para>The clip container rectangle in logical units.</para>
    /// </returns>
    internal Rect GetClipRectInLocal()
    {
        if (!ClipContainer.IsVisible) return default;
        if (ClipContainer.Bounds.Width <= 0.0 || ClipContainer.Bounds.Height <= 0.0) return default;

        Point? origin = ClipContainer.TranslatePoint(new Point(0.0, 0.0), this);
        return origin is { } point ? new Rect(point, ClipContainer.Bounds.Size) : default;
    }

    /// <summary>
    ///     <para>进入可视树后启动 OSD 滚动定时器。</para>
    ///     <para>Starts the OSD scrolling timer after entering the visual tree.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树附加事件参数。</para>
    ///     <para>Visual tree attachment event arguments.</para>
    /// </param>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        LayoutOsdBars();
        _osdTimer.Start();
    }

    /// <summary>
    ///     <para>离开可视树时停止 OSD 滚动定时器，避免控件离树后继续占用调度节拍。</para>
    ///     <para>Stops the OSD scrolling timer when leaving the visual tree so a detached control no longer consumes dispatcher ticks.</para>
    /// </summary>
    /// <param name="e">
    ///     <para>可视树分离事件参数。</para>
    ///     <para>Visual tree detachment event arguments.</para>
    /// </param>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _osdTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnOsdTick(object? sender, EventArgs e) => AdvanceOverlay(OsdStepSeconds);

    private void ApplyOverlayVisibility()
    {
        ControlBar.IsVisible = _overlayVisible;
        OsdCanvas.IsVisible = _overlayVisible;
    }

    private void CreateOsdBars()
    {
        for (int i = 0; i < OsdItemCount; i++)
        {
            var text = new TextBlock
            {
                Foreground = OsdForeground,
                FontSize   = 13,
                Text       = "OSD 弹幕 " + (i + 1).ToString("00", CultureInfo.InvariantCulture) + " · shared composition",
            };

            var host = new Border
            {
                Background   = OsdBackground,
                CornerRadius = new CornerRadius(9),
                Padding      = new Thickness(10, 4),
                IsHitTestVisible = false,
                Child        = text,
            };

            _osdSpeeds[i] = 36.0 + i * 9.0;
            _osdPhases[i] = i * 232.0;
            _osdBars[i]   = host;

            Canvas.SetTop(host, 26.0 + i * 46.0);
            OsdCanvas.Children.Add(host);
        }

        LayoutOsdBars();
    }

    // 位置完全由累计推进距离与每条的速度、相位决定：同一组 AdvanceOverlay 调用序列得到同一组坐标。
    private void LayoutOsdBars()
    {
        double cycleWidth = Math.Max(OsdMinCycleWidth, Bounds.Width) + OsdCycleExtra;

        for (int i = 0; i < _osdBars.Length; i++)
        {
            double travelled = (_osdDistance * _osdSpeeds[i] + _osdPhases[i]) % cycleWidth;
            Canvas.SetLeft(_osdBars[i], cycleWidth - travelled);
        }
    }

    private void UpdateTimeText(double percent)
    {
        const double totalSeconds = 120.0;
        int elapsed = (int)Math.Round(percent / 100.0 * totalSeconds);
        int minutes = elapsed / 60;
        int seconds = elapsed % 60;

        TimeText.Text = string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{seconds:00} / 02:00");
    }
}
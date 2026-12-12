using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Core.Models;
using Banned.Video.Core.Utils;
using Banned.Video.Vulkan.Services;
using System;

namespace Banned.Video.Sandbox.Presentation.Controls;

/// <summary>
///     <para>供桌面与移动宿主共同使用的四色测试页，帧时序和引擎生命期由宿主控制。</para>
///     <para>Four-color test page for desktop and mobile hosts. The host owns frame timing and engine lifetime.</para>
/// </summary>
internal sealed class CompositionScene : Grid
{
    private const int FrameWidth = 320;
    private const int FrameHeight = 180;
    private static readonly VideoFrameDescriptor Descriptor =
        new(FrameWidth, FrameHeight, PixelFormat.Yuv420P, ColorMatrix.Bt709, ColorPrimaries.Bt709,
            TransferFunction.Srgb, ColorRange.Limited);

    private readonly byte[] _y = new byte[FrameWidth * FrameHeight];
    private readonly byte[] _u = new byte[FrameWidth * FrameHeight / 4];
    private readonly byte[] _v = new byte[FrameWidth * FrameHeight / 4];
    private readonly TranslateTransform _motion = new();
    private readonly TextBlock _caption = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        IsHitTestVisible = false,
        Foreground = Brushes.White,
        Background = Brushes.Black,
        FontSize = 14
    };

    /// <summary>
    ///     <para>在默认视频控件上方放置弹幕、圆角标记和半透明控制栏。</para>
    ///     <para>Layers a moving caption, rounded badge and translucent toolbar over the default video control.</para>
    /// </summary>
    internal CompositionScene()
    {
        ClipToBounds = true;
        Children.Add(Player);
        _caption.RenderTransform = _motion;
        Children.Add(_caption);
        Children.Add(Badge);
        SwitchButton.Click += (_, _) => ClickCount++;
        Toolbar.Child = SwitchButton;
        Children.Add(Toolbar);
    }

    /// <summary>
    ///     <para>获取默认呈现模式的视频控件。</para>
    ///     <para>Gets the video view in its default presentation mode.</para>
    /// </summary>
    internal VideoView Player { get; } = new();

    /// <summary>
    ///     <para>获取用于验证圆角裁剪的标记。</para>
    ///     <para>Gets the badge used to test rounded clipping.</para>
    /// </summary>
    internal Border Badge { get; } = new()
    {
        Width = 96, Height = 64,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        CornerRadius = new CornerRadius(24),
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, 96, 64), RadiusX = 24, RadiusY = 24 },
        ClipToBounds = true,
        Child = new Border { Background = Brushes.DimGray },
        IsHitTestVisible = false
    };

    /// <summary>
    ///     <para>获取可单独隐藏的混合取样区域。</para>
    ///     <para>Gets the blend sampling area that can be hidden independently.</para>
    /// </summary>
    internal Border Toolbar { get; } = new()
    {
        Height = 60,
        VerticalAlignment = VerticalAlignment.Bottom,
        Background = new SolidColorBrush(Color.FromArgb(0xB3, 0x12, 0x1A, 0x22))
    };

    /// <summary>
    ///     <para>获取交换左右色块的按钮。</para>
    ///     <para>Gets the button that swaps the left and right color patches.</para>
    /// </summary>
    internal Button SwitchButton { get; } = new SceneButton
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Content = "切换测试图 / Swap",
        Height = 32
    };

    /// <summary>
    ///     <para>获取实际收到的点击次数。</para>
    ///     <para>Gets the number of clicks received.</para>
    /// </summary>
    internal int ClickCount { get; private set; }

    /// <summary>
    ///     <para>获取已提交的帧号。</para>
    ///     <para>Gets the submitted frame number.</para>
    /// </summary>
    internal int FrameNumber { get; private set; }

    /// <summary>
    ///     <para>按按钮状态生成四色图，在视频像素内编码低八位帧号，并移动弹幕。</para>
    ///     <para>Builds the selected pattern, encodes the low eight frame bits in video pixels and moves the caption.</para>
    /// </summary>
    internal void Advance(VulkanRenderEngine engine)
    {
        int next = FrameNumber + 1;
        for (int row = 0; row < 2; row++)
        {
            for (int column = 0; column < 2; column++)
            {
                var rgb = SyntheticTestBench.GetPatternColor(column ^ (ClickCount & 1), row, 2, 2);
                var (y, u, v) = ColorPipelineMath.RgbToYuvCode(rgb.R, rgb.G, rgb.B, ColorMatrix.Bt709, ColorRange.Limited, 8);
                FillPatch(_y, FrameWidth, FrameHeight, column, row, (byte)y);
                FillPatch(_u, FrameWidth / 2, FrameHeight / 2, column, row, (byte)u);
                FillPatch(_v, FrameWidth / 2, FrameHeight / 2, column, row, (byte)v);
            }
        }

        // 每格 16 × 12 像素，中心位于 (104 + 16i, 30)。
        for (int bit = 0; bit < 8; bit++)
        {
            byte luma = (next & (1 << bit)) != 0 ? (byte)235 : (byte)16;
            for (int y = 24; y < 36; y++)
                _y.AsSpan(y * FrameWidth + 96 + bit * 16, 16).Fill(luma);
        }
        for (int y = 12; y < 18; y++)
        {
            _u.AsSpan(y * FrameWidth / 2 + 48, 64).Fill(128);
            _v.AsSpan(y * FrameWidth / 2 + 48, 64).Fill(128);
        }

        engine.SubmitFrame(new VideoFrameData(Descriptor, new VideoFramePlane(_y, FrameWidth),
                                              new VideoFramePlane(_u, FrameWidth / 2), new VideoFramePlane(_v, FrameWidth / 2)));
        FrameNumber = next;
        _caption.Text = $"Frame {next}";
        _motion.X = Math.Max(0, Bounds.Width - _caption.Bounds.Width) * (1 - next % 180 / 180d);
    }

    /// <summary>
    ///     <para>在顶层验证实际命中后触发按钮，不移动系统指针或更改焦点。</para>
    ///     <para>Invokes the button after a top-level hit test without moving the system pointer or changing focus.</para>
    /// </summary>
    internal bool TryClick()
    {
        if (TopLevel.GetTopLevel(this) is not { } root ||
            !SwitchButton.IsEffectivelyEnabled ||
            SwitchButton.TranslatePoint(new Point(SwitchButton.Bounds.Width / 2, SwitchButton.Bounds.Height / 2), root) is not { } point ||
            root.InputHitTest(point) is not Visual hit ||
            (hit != SwitchButton && !SwitchButton.IsVisualAncestorOf(hit))) return false;

        int before = ClickCount;
        ((SceneButton)SwitchButton).InvokeClick();
        return ClickCount == before + 1;
    }

    /// <summary>
    ///     <para>按平面尺寸填充一个象限。</para>
    ///     <para>Fills a quadrant at the plane resolution.</para>
    /// </summary>
    private static void FillPatch(Span<byte> plane, int width, int height, int column, int row, byte value)
    {
        for (int y = row * height / 2; y < (row + 1) * height / 2; y++)
            plane.Slice(y * width + column * width / 2, width / 2).Fill(value);
    }

    /// <summary>
    ///     <para>公开与实际交互共用的点击逻辑。</para>
    ///     <para>Exposes the same click logic used by interactive input.</para>
    /// </summary>
    private sealed class SceneButton : Button
    {
        /// <summary>
        ///     <para>使用标准按钮主题。</para>
        ///     <para>Uses the standard button theme.</para>
        /// </summary>
        protected override Type StyleKeyOverride => typeof(Button);

        /// <summary>
        ///     <para>触发按钮点击。</para>
        ///     <para>Invokes the button click.</para>
        /// </summary>
        internal void InvokeClick() => OnClick();
    }
}

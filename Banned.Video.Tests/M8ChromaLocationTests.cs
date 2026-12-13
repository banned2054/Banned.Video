using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Banned.Video.Vulkan.Services;
using System.Runtime.InteropServices;

namespace Banned.Video.Tests;

/// <summary>
///     <para>用真实离屏像素核对逐帧色度位置和拒帧回滚。</para>
///     <para>Checks per-frame chroma siting and rejection rollback using actual offscreen pixels.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
internal sealed class M8ChromaLocationTests
{
    private const int Width = 64;
    private const int Height = 32;

    /// <summary>
    ///     <para>在原生线性过滤和强制打包回退下检查两轴色度边缘。</para>
    ///     <para>Checks both chroma edges with native filtering and forced packed fallback.</para>
    /// </summary>
    [TestCase(PixelFormat.Nv12)]
    [TestCase(PixelFormat.P010)]
    public void Readback_UsesSubmittedChromaLocation(PixelFormat format)
    {
        using VulkanRenderEngine engine = new()
        {
            ForcePacked10BitFallback = format == PixelFormat.P010,
            RenderOptions = new VideoRenderOptions(ScalingFilter.Bilinear) { DebandEnabled = false, DitherEnabled = false }
        };
        IReadbackRenderEngine target = engine;
        engine.Initialize();
        target.AttachReadbackTarget(Width, Height);
        try
        {
            // 边缘前一像素的居中权重为 1/4，左、上移至 1/2，下移至 0。
            foreach (var (location, cb, cr) in new[]
                     {
                         ("left", 128, 112), ("center", 112, 112), ("top", 112, 128),
                         ("bottom", 112, 96), ("topleft", 128, 128), ("bottomleft", 128, 96)
                     })
            {
                engine.SetSampleAspectRatio(1, 1, location);
                SubmitEdges(engine, format);
                AssertEdges(target, cb, cr, location);
            }

            engine.SetSampleAspectRatio(1, 1, "top");
            SubmitEdges(engine, format);
            Assert.That(engine.RecordFrameRebuildFailure(new NotSupportedException(), true), Is.True);
            target.DetachReadbackTargetAsync().GetAwaiter().GetResult();
            target.AttachReadbackTarget(Width, Height);
            AssertEdges(target, 128, 96, "rollback");

            engine.SetSampleAspectRatio(1, 1, "left");
            Assert.Throws<ArgumentOutOfRangeException>(() => engine.SubmitFrame(default));
            SubmitEdges(engine, format);
            AssertEdges(target, 112, 112, "unspecified");
        }
        finally
        {
            target.DetachReadbackTargetAsync().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    ///     <para>提交亮度恒定、蓝色色差沿列变化、红色色差沿行变化的画面。</para>
    ///     <para>Submits constant luma with a horizontal Cb step and a vertical Cr step.</para>
    /// </summary>
    private static void SubmitEdges(VulkanRenderEngine engine, PixelFormat format)
    {
        var descriptor = new VideoFrameDescriptor(Width, Height, format, ColorMatrix.Bt709, ColorPrimaries.Bt709,
                                                  TransferFunction.Srgb, ColorRange.Limited);
        int stride = descriptor.GetPlaneRowBytes(0);
        var y = new byte[stride * Height];
        var uv = new byte[stride * Height / 2];
        // P010 的 8 位等效码值左移 8 位，低字节保持为零。
        int step = stride / Width;
        for (int i = step - 1; i < y.Length; i += step) y[i] = 126;
        for (int row = 0; row < Height / 2; row++)
        for (int col = 0; col < Width / 2; col++)
        {
            int offset = row * stride + 2 * col * step + step - 1;
            uv[offset] = (byte)(col < Width / 4 ? 96 : 160);
            uv[offset + step] = (byte)(row < Height / 4 ? 96 : 160);
        }

        engine.SubmitFrame(new VideoFrameData(descriptor, new VideoFramePlane(y, stride), new VideoFramePlane(uv, stride)));
    }

    /// <summary>
    ///     <para>按 BT.709 有限范围独立计算交点的蓝、红通道参考值。</para>
    ///     <para>Computes independent limited-range BT.709 blue and red references at the edge intersection.</para>
    /// </summary>
    private static void AssertEdges(IReadbackRenderEngine target, int cb, int cr, string location)
    {
        const int stride = Width * 4;
        const int offset = (Height / 2 - 1) * stride + (Width / 2 - 1) * 4;
        nint pixels = Marshal.AllocHGlobal(stride * Height);
        try
        {
            Assert.That(target.RenderReadbackFrame(), Is.True, location);
            Assert.That(SpinWait.SpinUntil(() => target.TryCopyReadbackFrame(pixels, stride), TimeSpan.FromSeconds(10)), Is.True, location);
            double blue = 255 * (110.0 / 219 + 1.8556 * (cb - 128) / 224);
            double red = 255 * (110.0 / 219 + 1.5748 * (cr - 128) / 224);
            Assert.That(Marshal.ReadByte(pixels, offset), Is.EqualTo(blue).Within(2), location);
            Assert.That(Marshal.ReadByte(pixels, offset + 2), Is.EqualTo(red).Within(2), location);
        }
        finally
        {
            Marshal.FreeHGlobal(pixels);
        }
    }
}

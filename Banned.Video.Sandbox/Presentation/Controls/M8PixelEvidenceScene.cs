using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Banned.Video.Avalonia.Presentation.Controls;
using Banned.Video.Sandbox.Utils;
using System.Numerics;
using System.Text.Json;

namespace Banned.Video.Sandbox.Presentation.Controls;

/// <summary>
///     <para>用已解码的黑白标记检测视频、半透明叠层以及视频圆角裁剪。</para>
///     <para>Checks video, a translucent overlay, and rounded video clipping using a decoded black-and-white marker.</para>
/// </summary>
internal sealed class M8PixelEvidenceScene : Grid
{
    private const int SceneWidth = 480;
    private const int SceneHeight = 270;
    private const float Tolerance = 6;
    private static readonly (string Name, Point Location, Vector3 Expected)[] Probes =
    [
        ("marker", new Point(64, 64), new Vector3(255)),
        ("overlay", new Point(86, 36), new Vector3(127)),
        ("clippedCorner", new Point(8, 8), new Vector3(0, 255, 0)),
        ("videoBlack", new Point(200, 100), Vector3.Zero)
    ];

    private readonly PixelPoint[] _positions = new PixelPoint[Probes.Length];
    private readonly Vector3[] _samples = new Vector3[Probes.Length];
    private PixelRect? _region;

    /// <summary>
    ///     <para>在同一视频控件上添加已知背景、圆角裁剪和独立半透明叠层。</para>
    ///     <para>Adds a known backdrop, rounded clip, and independent translucent overlay to the same video view.</para>
    /// </summary>
    internal M8PixelEvidenceScene(VideoView player)
    {
        Width = SceneWidth;
        Height = SceneHeight;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        Background = Brushes.Lime;

        Children.Add(new Border
        {
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, SceneWidth, SceneHeight), RadiusX = 48, RadiusY = 48 },
            Child = player
        });
        Children.Add(new Border
        {
            Width = 32,
            Height = 32,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(70, 20, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)),
            IsHitTestVisible = false
        });
    }

    /// <summary>
    ///     <para>一次采集目标屏内的场景，按物理像素检查四处 5×5 区域。</para>
    ///     <para>Captures the scene on the target display once and checks four physical 5×5 pixel regions.</para>
    /// </summary>
    internal bool Capture(PixelRect screen)
    {
        PixelRect region = new(this.PointToScreen(default), this.PointToScreen(new Point(SceneWidth, SceneHeight)));
        if (region.Width <= 0 || region.Height <= 0 || !screen.Contains(region))
            throw new InvalidOperationException($"Pixel evidence scene is outside its display: {region}.");

        var image = ScreenCapture.CaptureRegion(region.X, region.Y, region.Width, region.Height);
        bool passed = true;
        for (int i = 0; i < Probes.Length; i++)
        {
            PixelPoint point = this.PointToScreen(Probes[i].Location);
            Vector3 sample = CaptureMetrics.Sample5x5AverageRgb(image, point.X - region.X, point.Y - region.Y);
            _positions[i] = point;
            _samples[i] = sample;
            Vector3 delta = Vector3.Abs(sample - Probes[i].Expected);
            passed &= delta.X <= Tolerance && delta.Y <= Tolerance && delta.Z <= Tolerance;
        }

        _region = region;
        return passed;
    }

    /// <summary>
    ///     <para>记录采集范围、物理采样坐标和实际及期望 RGB。</para>
    ///     <para>Writes the capture bounds, physical sample positions, and measured and expected RGB values.</para>
    /// </summary>
    internal void WriteEvidence(Utf8JsonWriter json)
    {
        if (_region is not { } region) return;
        json.WriteString("pixelEvidenceBounds", region.ToString());
        json.WriteNumber("pixelEvidenceTolerance", Tolerance);
        json.WriteStartArray("pixelEvidenceSamples");
        for (int i = 0; i < Probes.Length; i++)
        {
            json.WriteStartObject();
            json.WriteString("name", Probes[i].Name);
            json.WriteNumber("x", _positions[i].X);
            json.WriteNumber("y", _positions[i].Y);
            WriteRgb(json, "expectedRgb", Probes[i].Expected);
            WriteRgb(json, "actualRgb", _samples[i]);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    /// <summary>
    ///     <para>按红、绿、蓝顺序写出三个通道。</para>
    ///     <para>Writes the channels in red, green, blue order.</para>
    /// </summary>
    private static void WriteRgb(Utf8JsonWriter json, string name, Vector3 rgb)
    {
        json.WriteStartArray(name);
        json.WriteNumberValue(rgb.X);
        json.WriteNumberValue(rgb.Y);
        json.WriteNumberValue(rgb.Z);
        json.WriteEndArray();
    }
}

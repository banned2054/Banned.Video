#if M85_ACCEPTANCE
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;
using System;
using System.IO;
using Environment = System.Environment;

namespace Banned.Video.Sandbox.Android.Services;

/// <summary>
///     <para>仅在验收构建显式启用时采样本应用视频表面的绿色通道。</para>
///     <para>Samples the green channel of this app's video surface only in explicit acceptance runs.</para>
/// </summary>
internal sealed class WindowSamples : Java.Lang.Object, PixelCopy.IOnPixelCopyFinishedListener
{
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly int[] _pixels = new int[320 * 180];
    private readonly byte[] _green = new byte[320 * 180];
    private readonly Bitmap _bitmap = Bitmap.CreateBitmap(320, 180, Bitmap.Config.Argb8888!);
    private SurfaceView? _view;
    private FileStream? _file;
    private long _end;
    private int _count;

    /// <summary>
    ///     <para>只查找当前活动的绘制表面。</para>
    ///     <para>Finds the drawing surface within the current activity.</para>
    /// </summary>
    private static SurfaceView? Find(View? view)
    {
        if (view is SurfaceView surface) return surface;
        if (view is ViewGroup group)
            for (int i = 0; i < group.ChildCount; i++)
                if (Find(group.GetChildAt(i)) is { } found) return found;
        return null;
    }

    /// <summary>
    ///     <para>在独立文件内保存最多二十二秒的采样。</para>
    ///     <para>Stores up to twenty-two seconds in a separate file.</para>
    /// </summary>
    internal void Start(View root)
    {
        try
        {
            _view = Find(root) ?? throw new InvalidOperationException("SurfaceView unavailable");
            var dir = _view.Context!.GetExternalFilesDir(null)!.AbsolutePath;
            _file = File.Create(System.IO.Path.Combine(dir, $"pixels-{Environment.ProcessId}.raw"));
            Log.Info("BannedM8", $"Pixels {_view.Width}x{_view.Height} file={_file.Name}");
            _end = Environment.TickCount64 + 22000;
            Request();
        }
        catch (Exception ex) { Log.Error("BannedM8", ex.ToString()); Stop(); }
    }

    /// <summary>
    ///     <para>只采集居中的 16:9 视频内容。</para>
    ///     <para>Samples only the centered 16:9 video area.</para>
    /// </summary>
    private void Request()
    {
        if (_file == null) return;
        if (Environment.TickCount64 >= _end) { Stop(); return; }
        try
        {
            int w = _view!.Width, h = w * 9 / 16, y = (_view.Height - h) / 2;
            using var region = new Rect(0, y, w, y + h);
            PixelCopy.Request(_view, region, _bitmap, this, _handler);
        }
        catch (Exception ex) { Log.Error("BannedM8", ex.ToString()); Stop(); }
    }

    /// <inheritdoc />
    public void OnPixelCopyFinished(int result)
    {
        if (_file == null) return;
        try
        {
            if (result == 0)
            {
                _bitmap.GetPixels(_pixels, 0, 320, 0, 0, 320, 180);
                for (int i = 0; i < _pixels.Length; i++) _green[i] = (byte)(_pixels[i] >> 8);
                _file.Write(_green);
                _count++;
            }
            _handler.PostDelayed(Request, 9);
        }
        catch (Exception ex) { Log.Error("BannedM8", ex.ToString()); Stop(); }
    }

    /// <summary>
    ///     <para>停止请求并关闭采样文件。</para>
    ///     <para>Stops requests and closes the capture file.</para>
    /// </summary>
    internal void Stop()
    {
        if (_file == null) return;
        _file.Dispose();
        _file = null;
        Log.Info("BannedM8", $"PixelsDone count={_count}");
    }
}
#endif

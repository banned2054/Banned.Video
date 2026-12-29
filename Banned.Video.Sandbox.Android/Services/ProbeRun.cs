using System;

namespace Banned.Video.Sandbox.Android.Services;

/// <summary>
///     <para>每轮只在所需证据齐备后允许前进一次。</para>
///     <para>Advances each probe once after collecting its required evidence.</para>
/// </summary>
internal sealed class ProbeRun(bool shared)
{
    private bool _ready;
    private bool _touched;
    private bool _done;
    private bool _ended;

    /// <summary>
    ///     <para>纯 GL 需要触摸与绘制完成，共享轮需要绘制完成后排空。</para>
    ///     <para>Requires touch and GL completion, or shared completion followed by drain.</para>
    /// </summary>
    internal bool Observe(string message, out bool detach)
    {
        detach = false;
        if (_ended) return false;
        if (message.StartsWith("ERROR", StringComparison.Ordinal))
        {
            _ended = true;
            return false;
        }

        if (message.StartsWith("GL_READY", StringComparison.Ordinal)) _ready = true;
        if (message == "TOUCH") _touched = true;
        if (_ready && !_done && message.StartsWith(shared ? "AHB_DONE" : "GL_DONE", StringComparison.Ordinal))
        {
            _done = true;
            detach = shared;
        }

        if (message.StartsWith("DRAINED", StringComparison.Ordinal))
        {
            _ended = true;
            return shared && _done;
        }

        _ended = !shared && _done && _touched;
        return _ended;
    }
}

using Banned.Video.Core.Models;
using Banned.Video.Core.Services;
using Vortice.Vulkan;

namespace Banned.Video.Vulkan.Services;

public sealed unsafe partial class VulkanRenderEngine : IAndroidSharedTextureEngine
{
    /// <inheritdoc />
    bool IAndroidSharedTextureEngine.ProbeAndroidSharedTexture(out string? error)
    {
        error = null;
        if (_disposed || !OperatingSystem.IsAndroid()) return false;
        try
        {
            Initialize();
            return _context.CanUseAndroidSharing;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <inheritdoc />
    void IAndroidSharedTextureEngine.AttachAndroidSharedTarget(int pixelWidth, int pixelHeight, int bufferCount)
    {
        if (!OperatingSystem.IsAndroid()) throw new PlatformNotSupportedException();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        if (bufferCount is not (1 or 3)) throw new ArgumentOutOfRangeException(nameof(bufferCount));

        SharedTextureTargetRequest request = new(pixelWidth, pixelHeight, SharedTexturePixelFormat.R8G8B8A8UNorm,
                                                  SharedTextureHandleKind.AHardwareBuffer, BufferCount: bufferCount);
        AttachSharedTargetCore(request, android: true);
    }

    /// <inheritdoc />
    bool IAndroidSharedTextureEngine.TryTakeAndroidFence(SharedTextureFrameToken token, out long serial, out int readyFd)
    {
        serial = 0;
        readyFd = -1;
        if (_sharedTarget is not { UsesAndroid: true } target || _frameFailed) return false;
        VkResult result = target.TakeAndroidFence(token, out serial, out readyFd);
        if (result == VkResult.Success) return true;
        FailFrame(result, "领取 Android 生产栅栏");
        return false;
    }

    /// <inheritdoc />
    void IAndroidSharedTextureEngine.ReturnAndroidFrame(SharedTextureFrameToken token, long serial, bool sampled, int doneFd)
    {
        if (_sharedTarget is not { UsesAndroid: true } target)
        {
            if (doneFd >= 0 && OperatingSystem.IsAndroid()) VulkanSharedTextureTarget.CloseAndroidFd(doneFd);
            return;
        }

        if (!target.ReturnAndroid(token, serial, sampled, doneFd))
        {
            _frameFailed = true;
            _lastError = "Android 已采样帧缺少消费栅栏，目标已隔离。";
        }
    }
}

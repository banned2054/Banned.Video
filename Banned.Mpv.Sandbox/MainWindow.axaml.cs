using Avalonia.Controls;

namespace Banned.Mpv.Sandbox;

/// <summary>沙盒主窗口空壳；Milestone 1 在此挂载原生 Vulkan 输出表面。</summary>
public sealed partial class MainWindow : Window
{
    /// <summary>初始化 <see cref="MainWindow"/>。</summary>
    public MainWindow() => InitializeComponent();
}

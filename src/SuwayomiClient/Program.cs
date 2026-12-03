using Avalonia;
using Suwayomi.Client.Services;
using TKCode.Arc;

namespace Suwayomi.Client;

internal static class Program
{
    // 单实例守卫必须挂在文件的第一个静态字段上：.NET 的模块初始化器（<Module>..cctor）
    // 会在 Main 之前跑完，那时锁已经拿到，后面任何类型初始化都不会抢在前头。
    private static readonly bool GuardAcquired = SingleInstance.TryAcquire();

    /// <summary>本次进程实际用的渲染后端，供设置页判断「低内存渲染」是否要重启才生效。</summary>
    public static bool LowMemoryRenderingActive { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        // 同一份数据目录只允许一个实例：两个进程会同时写 settings.json、共享同一份
        // 图片缓存和 OCR 模型，互相覆盖配置、重复解码同一批图。后启动的直接退出，
        // 也不弹「已经在运行」的对话框——双击图标的人要的是那个已经开着的窗口。
        if (!GuardAcquired)
        {
            SingleInstance.NotifyAlreadyRunning();
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            SingleInstance.Release();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        // 渲染后端等平台选项只能在 Avalonia 初始化之前设定，所以「低内存渲染」必须在这里读设置：
        // 设置页改完要重启应用才生效。读一次、主题和渲染共用，避免两套设置对象。
        var settings = SettingsStore.Load();

        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            // 注册 TKCode.Arc：设计令牌、主题与全部控件；外观按设置里保存的选择绘制第一帧。
            .UseArc(arc => arc
                .UseArcControls()
                // Special 包提供 MorphLoader / SkeletonMorph 等加载与动效组件（主包没有加载图标）。
                .UseArcSpecial()
                .WithTheme(t => t
                    .Appearance(AppTheme.ToArcAppearance(settings.Appearance.Theme))
                    .Accent(ArcAccentPreset.Violet)));

        if (settings.Appearance.LowMemoryRendering)
        {
            LowMemoryRenderingActive = true;

            // 渲染后端选项必须交给当前平台自己的平台类：Windows 走 Avalonia.Win32，
            // 用 Win32PlatformOptions；AvaloniaNativePlatformOptions 属于 macOS 的
            // Avalonia.Native，在 Windows 上会被完全忽略（这正是之前开关没效果的原因）。
            if (OperatingSystem.IsWindows())
            {
                builder = builder.With(new Win32PlatformOptions
                {
                    RenderingMode = [Win32RenderingMode.Software],
                });
            }
            else if (OperatingSystem.IsMacOS())
            {
                builder = builder.With(new AvaloniaNativePlatformOptions
                {
                    RenderingMode = [AvaloniaNativeRenderingMode.Software],
                });
            }
        }

        return builder.LogToTrace();
    }

}

using Avalonia;
using Suwayomi.Client.Services;
using TKCode.Arc;

namespace Suwayomi.Client;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp()
        .StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            // 注册 TKCode.Arc：设计令牌、主题与全部控件；外观按设置里保存的选择绘制第一帧。
            .UseArc(arc => arc
                .UseArcControls()
                // Special 包提供 MorphLoader / SkeletonMorph 等加载与动效组件（主包没有加载图标）。
                .UseArcSpecial()
                .WithTheme(t => t
                    .Appearance(AppTheme.ToArcAppearance(SettingsStore.Load().Appearance.Theme))
                    .Accent(ArcAccentPreset.Violet)))
            .LogToTrace();

}

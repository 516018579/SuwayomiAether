using System;
using Avalonia;
using Avalonia.Styling;
using Suwayomi.Client.Models;
using TKCode.Arc;

namespace Suwayomi.Client.Services;

/// <summary>
/// 应用外观（浅色 / 深色）的唯一入口：把同一个选择同时落到 Avalonia 的主题变体
/// （决定 Fluent 控件与 Styles\Theme.axaml 里 ThemeDictionaries 的取值）和 Arc 的配色外观上。
/// 只改变运行期状态，不负责写设置文件。
/// </summary>
public static class AppTheme
{
    /// <summary>设置文件里表示深色的取值。</summary>
    public const string Dark = "Dark";

    /// <summary>设置文件里表示浅色的取值。</summary>
    public const string Light = "Light";

    /// <summary>把设置里的字符串归一成 Dark 或 Light，未知值按深色处理。</summary>
    public static string Normalize(string? theme) =>
        string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase) ? Light : Dark;

    /// <summary>该选择对应的 Avalonia 主题变体。</summary>
    public static ThemeVariant ToVariant(string? theme) =>
        Normalize(theme) == Light ? ThemeVariant.Light : ThemeVariant.Dark;

    /// <summary>该选择对应的 Arc 外观枚举。</summary>
    public static ArcAppearance ToArcAppearance(string? theme) =>
        Normalize(theme) == Light ? ArcAppearance.Light : ArcAppearance.Dark;

    /// <summary>该选择对应的 Arc 主题开关（标题栏那个按钮）当前外观。</summary>
    public static ThemeSwitcherAppearance ToSwitcherAppearance(string? theme) =>
        Normalize(theme) == Light ? ThemeSwitcherAppearance.Light : ThemeSwitcherAppearance.Dark;

    /// <summary>
    /// 立即切换外观。强调色保持品牌紫，只翻转明暗，避免切换后主色也跟着变。
    /// </summary>
    public static void Apply(string? theme)
    {
        var appearance = ToArcAppearance(theme);

        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = appearance == ArcAppearance.Light
                ? ThemeVariant.Light
                : ThemeVariant.Dark;
        }

        ArcTheme.Apply(t => t
            .Appearance(appearance)
            .Accent(ArcAccentPreset.Violet));
    }
}

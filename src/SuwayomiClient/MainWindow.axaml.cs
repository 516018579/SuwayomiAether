using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.ViewModels;
using TKCode.Arc;

namespace Suwayomi.Client;

public partial class MainWindow : Window
{
    /// <summary>
    /// 新页面进场的位移量。整页上浮一点点再落定，比纯粹的透明度交叉更有「到位」的感觉，
    /// 而且位移由合成器处理，不会像两页叠加那样双份重绘。
    /// </summary>
    private readonly TranslateTransform _pageShift = new();

    private static readonly Animation PageFadeIn = new()
    {
        Duration = TimeSpan.FromMilliseconds(170),
        Easing = new CubicEaseOut(),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame
            {
                Cue = new Cue(0d),
                Setters = { new Setter(Visual.OpacityProperty, 0.45d) }
            },
            new KeyFrame
            {
                Cue = new Cue(1d),
                Setters = { new Setter(Visual.OpacityProperty, 1d) }
            }
        }
    };

    private static readonly Animation PageSlideIn = new()
    {
        Duration = TimeSpan.FromMilliseconds(200),
        Easing = new CubicEaseOut(),
        FillMode = FillMode.Forward,
        Children =
        {
            new KeyFrame
            {
                Cue = new Cue(0d),
                Setters = { new Setter(TranslateTransform.YProperty, 10d) }
            },
            new KeyFrame
            {
                Cue = new Cue(1d),
                Setters = { new Setter(TranslateTransform.YProperty, 0d) }
            }
        }
    };

    /// <summary>正在把设置里的外观同步给标题栏开关，此时的变更请求要忽略。</summary>
    private bool _syncingSwitcher;

    public MainWindow()
    {
        InitializeComponent();
        PageHost.RenderTransform = _pageShift;
        Closing += OnClosing;
        Opened += OnOpened;
    }

    /// <summary>
    /// 页面一换就播一次进场动画。放在外壳而不是 TransitioningContentControl 的 PageTransition 里，
    /// 是因为内置过渡（CrossFade / PageSlide）都要求新旧两页同时存在并各自绘制——
    /// 两屏封面与玻璃卡片叠在一起时既掉帧、画面也糊成一片。
    /// </summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainWindowViewModel shell)
        {
            shell.PropertyChanged -= OnShellPropertyChanged;
            shell.PropertyChanged += OnShellPropertyChanged;
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.Current))
        {
            _ = PlayPageEnterAsync();
        }
    }

    private async Task PlayPageEnterAsync()
    {
        try
        {
            await Task.WhenAll(PageFadeIn.RunAsync(PageHost), PageSlideIn.RunAsync(_pageShift));
        }
        catch
        {
            // 连续切页时旧动画会被取消；界面状态已经是目标值，这里吞掉即可。
        }
    }

    /// <summary>
    /// 有上次的窗口位置就恢复它，否则把窗口贴合到显示器工作区。没有这步贴合，
    /// 在 125%–150% 缩放的笔记本上，1440x900 的默认尺寸会超出屏幕、下半截被裁掉。
    /// </summary>
    private void OnOpened(object? sender, EventArgs e)
    {
        // 标题栏三连按钮的悬停提示要清掉；按钮是 Arc 在代码里写的本地值，只能等挂到树上再清。
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => CaptionHints.Suppress(this), Avalonia.Threading.DispatcherPriority.Loaded);

        // 让标题栏的开关从启动起就显示真实外观：Arc 默认按浅色算，
        // 不同步的话图标与第一次点击的方向都会反。
        if (DataContext is MainWindowViewModel shell)
        {
            // 给开关赋外观时它会顺带发一次 ThemeChangeRequested（它以为自己是从浅色切过去），
            // 不挡住的话每次启动都会把主题翻一次。
            _syncingSwitcher = true;
            try
            {
                ThemeSwitch.Appearance = AppTheme.ToSwitcherAppearance(shell.Settings.Appearance.Theme);
            }
            finally
            {
                _syncingSwitcher = false;
            }
        }

        if (TryRestorePlacement())
        {
            return;
        }

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
        {
            return;
        }

        var factor = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
        var area = screen.WorkingArea;
        var maxWidth = area.Width / factor;
        var maxHeight = area.Height / factor;

        var w = Math.Min(Width, maxWidth - 24);
        var h = Math.Min(Height, maxHeight - 24);

        if (w < Width || h < Height)
        {
            Width = Math.Max(MinWidth, w);
            Height = Math.Max(MinHeight, h);
            Position = new PixelPoint(
                area.X + (int)((area.Width - Width * factor) / 2),
                area.Y + (int)((area.Height - Height * factor) / 2));
        }
    }

    /// <summary>
    /// 找出保存的矩形最该落在哪块屏幕上：按工作区重叠面积取最大者。
    /// 用面积而不是左上角/中心点，是因为窗口常常横跨两块屏幕，
    /// 单点判定会把恢复位置交给一块只沾了个边的屏幕。面积全为 0 说明这块区域
    /// 已经没有屏幕了，返回 null 交给调用方居中处理。
    /// </summary>
    private Screen? FindScreenForPlacement(WindowPlacementSettings saved, double width, double height)
    {
        // 尺寸以 DIP 保存，换算成物理像素得用各屏自己的缩放；先用主屏缩放估一版，
        // 再对每块屏幕按它的缩放重算，免得在高 DPI 屏上面积被低估一个数量级。
        var fallback = Screens.Primary?.Scaling is > 0 and var primaryScale ? primaryScale : 1.0;

        Screen? best = null;
        var bestArea = 0d;

        foreach (var screen in Screens.All)
        {
            var factor = screen.Scaling <= 0 ? fallback : screen.Scaling;
            var l = saved.X;
            var t = saved.Y;
            var r = saved.X + (int)(width * factor);
            var b = saved.Y + (int)(height * factor);

            var area = screen.WorkingArea;
            var overlapX = Math.Min(r, area.Right) - Math.Max(l, area.X);
            var overlapY = Math.Min(b, area.Bottom) - Math.Max(t, area.Y);
            if (overlapX <= 0 || overlapY <= 0)
            {
                continue;
            }

            var overlap = (double)overlapX * overlapY;
            if (overlap > bestArea)
            {
                bestArea = overlap;
                best = screen;
            }
        }

        return best;
    }

    /// <summary>
    /// 把窗口放回上次关闭时的位置。保存的矩形会被夹取进当前真实存在的屏幕：
    /// 显示器会被拔掉、分辨率会改变，否则恢复到屏幕外会让应用开在够不着的地方。
    /// </summary>
    private bool TryRestorePlacement()
    {
        if (DataContext is not MainWindowViewModel vm || vm.Settings.Window is not { } saved)
        {
            return false;
        }

        // 尺寸缺失或荒谬说明文件早于本功能，或是被手工改过；
        // 此时退回声明的默认值，而不是跳到 0x0 的窗口。
        var wantedWidth = saved.Width >= MinWidth && !double.IsNaN(saved.Width) ? saved.Width : Width;
        var wantedHeight = saved.Height >= MinHeight && !double.IsNaN(saved.Height) ? saved.Height : Height;

        // 保存的矩形可能与所有屏幕都不相交：显示器被拔掉了、分辨率变低了，或者上次就是在
        // 一块已经不存在的屏幕上关的。这时不能退化成「夹进最近的屏幕」——夹出来的结果贴在
        // 某个边角，用户照样找不到窗口。直接在心里数一下重叠面积，全都没重叠就居中重新出现。
        if (FindScreenForPlacement(saved, wantedWidth, wantedHeight) is not { } screen)
        {
            var home = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (home is null)
            {
                return false;
            }

            var homeFactor = home.Scaling <= 0 ? 1.0 : home.Scaling;
            var homeArea = home.WorkingArea;
            Width = Math.Clamp(wantedWidth, MinWidth, Math.Max(MinWidth, homeArea.Width / homeFactor - 24));
            Height = Math.Clamp(wantedHeight, MinHeight, Math.Max(MinHeight, homeArea.Height / homeFactor - 24));
            Position = new PixelPoint(
                homeArea.X + (int)((homeArea.Width - Width * homeFactor) / 2),
                homeArea.Y + (int)((homeArea.Height - Height * homeFactor) / 2));

            if (saved.Maximized)
            {
                WindowState = WindowState.Maximized;
            }

            return true;
        }

        var factor = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
        var area = screen.WorkingArea;

        // 尺寸以 DIP 存储，这样在不同缩放的屏幕之间移动后仍然成立。
        Width = Math.Clamp(wantedWidth, MinWidth, Math.Max(MinWidth, area.Width / factor - 24));
        Height = Math.Clamp(wantedHeight, MinHeight, Math.Max(MinHeight, area.Height / factor - 24));

        var physicalWidth = (int)(Width * factor);
        var physicalHeight = (int)(Height * factor);

        // 优先保证整个窗口都在屏幕内；若比工作区还大，就保留一条可以抓取的边条，
        // 而不是让它整个开在够不着的地方。
        int x, y;
        if (physicalWidth <= area.Width)
        {
            x = Math.Clamp(saved.X, area.X, area.Right - physicalWidth);
        }
        else
        {
            var visible = (int)(160 * factor);
            x = Math.Clamp(saved.X, area.X - physicalWidth + visible, area.Right - visible);
        }

        if (physicalHeight <= area.Height)
        {
            y = Math.Clamp(saved.Y, area.Y, area.Bottom - physicalHeight);
        }
        else
        {
            var visible = (int)(60 * factor);
            y = Math.Clamp(saved.Y, area.Y, area.Bottom - visible);
        }

        Position = new PixelPoint(x, y);

        if (saved.Maximized)
        {
            WindowState = WindowState.Maximized;
        }

        return true;
    }

    /// <summary>
    /// 记录当前的位置。最大化时窗口报告的是最大化边界，所以保留先前保存的正常几何，
    /// 只翻转标志位——这样还原时用户能拿回原来的尺寸。
    /// </summary>
    private void SavePlacement(MainWindowViewModel vm)
    {
        if (WindowState == WindowState.Minimized)
        {
            return;
        }

        var placement = vm.Settings.Window ??= new WindowPlacementSettings();
        placement.Maximized = WindowState == WindowState.Maximized;

        if (WindowState == WindowState.Normal)
        {
            placement.X = Position.X;
            placement.Y = Position.Y;
            placement.Width = Width;
            placement.Height = Height;
        }
    }

    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ToggleMaximize();
            e.Handled = true;
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            try
            {
                BeginMoveDrag(e);
            }
            catch
            {
                // 窗口句柄还没创建时，拖动可能失败。
            }
        }
    }

    /// <summary>
    /// 在系统最大化与正常之间切换。最大化刻意交给窗口管理器处理，
    /// 这样 Win+Up 和贴边吸附与我们的标题栏按钮保持一致。
    /// 公开出来，让阅读器工具栏切换走同一条路径。
    /// </summary>
    public void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    /// <summary>
    /// Arc 的主题按钮只负责发出请求，真正的应用与保存由外壳完成：
    /// 这样浅色/深色能同时落到 Fluent 与 Arc 两套配色上，并在下次启动时原样恢复。
    /// 把 Handled 置真之后按钮不会再自己改主题，所以这里顺手把它的图标同步到新外观。
    /// </summary>
    private void OnThemeChangeRequested(object? sender, ThemeSwitcherChangeRequestedEventArgs e)
    {
        e.Handled = true;

        if (_syncingSwitcher)
        {
            return;
        }

        var theme = e.Next == ThemeSwitcherAppearance.Light ? AppTheme.Light : AppTheme.Dark;
        AppTheme.Apply(theme);

        if (sender is ThemeSwitcher switcher)
        {
            switcher.Appearance = e.Next;
        }

        if (DataContext is MainWindowViewModel vm)
        {
            vm.Settings.Appearance.Theme = theme;
            try
            {
                SettingsStore.Save(vm.Settings);
            }
            catch
            {
                // 存不下来最多是下次启动回到默认外观，不该影响本次切换。
            }
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            try
            {
                SavePlacement(vm);
                SettingsStore.Save(vm.Settings);
            }
            catch
            {
                // 设置持久化绝不能让关机被阻塞。
            }
        }
    }

}

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;

namespace Suwayomi.Client.Services;

/// <summary>
/// 去掉窗口三连（最小化 / 最大化 / 关闭）按钮的悬停提示。
/// Arc 是在模板落地时给按钮写本地值挂上提示文案的，样式（含应用级 Style）压不过本地值；
/// 而三连按钮的模板又要等视图挂上视觉树之后才生成，所以清空必须等到它真的出现，
/// 之后还要在窗口状态变化把文案写回来时再清一次。
/// </summary>
public static class CaptionHints
{
    // 这些按钮组挂在页面自己的子树里（阅读器的沉浸式标题栏也有三连按钮）。
    // 用弱键表登记，避免静态集合把已经离开视觉树的页面连同整棵视觉子树一起钉在内存里。
    private static readonly ConditionalWeakTable<WindowCaptionButtons, object> Hooked = new();

    private static readonly object HookMarker = new();

    /// <summary>清空 <paramref name="root"/> 子树里三连按钮的提示，返回看到的按钮组数量。</summary>
    private static int Clear(Visual root)
    {
        var groups = 0;
        foreach (var group in root.GetVisualDescendants().OfType<WindowCaptionButtons>())
        {
            groups++;
            foreach (var control in group.GetVisualDescendants().OfType<Control>())
            {
                Tooltip.SetTip(control, null);
                ToolTip.SetTip(control, null);

                // 只在鼠标进到按钮上时清一次文案，Arc 在显示前读的就是这个值，
                // 所以把出现延迟也拉长，双保险。
                Tooltip.SetShowDelay(control, TimeSpan.FromDays(1));
            }

            if (!Hooked.TryGetValue(group, out _))
            {
                Hooked.Add(group, HookMarker);
                // 鼠标每次进入按钮都会走隧道事件：进按钮之前先把文案清掉，
                // 这样即使 Arc 因为窗口状态变化重新写了文案，也不会弹出提示。
                group.AddHandler(
                    InputElement.PointerEnteredEvent,
                    (_, _) => Clear(group),
                    RoutingStrategies.Tunnel,
                    handledEventsToo: true);
            }
        }

        return groups;
    }

    /// <summary>等三连按钮的模板生成之后再清提示；找不到就轮询到找到为止。</summary>
    public static void Suppress(Visual root)
    {
        if (Clear(root) > 0)
        {
            return;
        }

        var weakRoot = new WeakReference<Visual>(root);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        var tries = 0;
        timer.Tick += (_, _) =>
        {
            if (!weakRoot.TryGetTarget(out var target) || Clear(target) > 0 || ++tries > 120)
            {
                timer.Stop();
            }
        };
        timer.Start();
    }
}

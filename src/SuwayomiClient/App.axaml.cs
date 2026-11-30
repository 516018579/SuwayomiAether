using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.ViewModels;

namespace Suwayomi.Client;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 第一帧就要用用户上次选择的外观，否则窗口会先闪一下深色再变成浅色。
        // 走 AppTheme.Apply 而不是只设 RequestedThemeVariant：Arc 自己记着当前外观，
        // 不一起同步的话标题栏那个开关会以为当前是浅色，图标与点击结果都会反掉。
        AppTheme.Apply(SettingsStore.Load().Appearance.Theme);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var shell = new MainWindowViewModel();
            desktop.MainWindow = new MainWindow { DataContext = shell };

            // 在后台预热 OCR 模型：加载需要几秒钟，否则每个要翻译页面的会话都得自己付这笔时间。
            _ = Task.Run(() => Suwayomi.Client.Services.Ocr.LocalOcr.WarmupAsync());

            Dispatcher.UIThread.Post(async () =>
            {
                await shell.Library.LoadAsync();
                await shell.ProbeServerAsync();
                await RunStartupShortcutAsync(shell);
            });
        }

        base.OnFrameworkInitializationCompleted();

    }

    /// <summary>
    /// 可选的 <c>--page=detail|reader|browse|extensions|settings|resume</c> 启动参数。
    /// 它的存在是为了无需在应用里逐层点击，就能截图并评审界面。
    /// </summary>
    private static async System.Threading.Tasks.Task RunStartupShortcutAsync(MainWindowViewModel shell)
    {
        var arg = Environment.GetCommandLineArgs()
            .FirstOrDefault(a => a.StartsWith("--page=", StringComparison.OrdinalIgnoreCase));

        var page = arg?["--page=".Length..].Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(page))
        {
            return;
        }

        switch (page)
        {
            case "detail":
                shell.OpenManga(DemoLibrary.Mangas[4]);
                await System.Threading.Tasks.Task.Delay(700);
                break;

            case "reader":
                var manga = DemoLibrary.Mangas[2];
                var chapters = DemoLibrary.BuildChapters(manga.Id, 2);
                shell.OpenReader(manga, chapters, 0);
                await System.Threading.Tasks.Task.Delay(900);
                if (shell.Current is ReaderViewModel reader)
                {
                    await reader.TranslatePageCommand.ExecuteAsync(null);
                }

                await System.Threading.Tasks.Task.Delay(400);
                break;

            case "browse":
                shell.NavigateCommand.Execute(shell.NavItems[1]);
                await shell.Browse.LoadAsync();
                await System.Threading.Tasks.Task.Delay(400);
                break;

            case "extensions":
                shell.NavigateCommand.Execute(shell.NavItems[2]);
                await shell.Extensions.LoadAsync();
                await System.Threading.Tasks.Task.Delay(300);
                break;

            case "resume":
                // 重新打开服务器端最近的一条阅读记录，这样无需在书库里逐层点击
                // 就能验证「续读」行为。
                var recent = await shell.Api.GetHistoryAsync(1).ConfigureAwait(true);
                if (recent.Count > 0)
                {
                    var item = recent[0];
                    await shell.OpenHistoryAsync(new HistoryEntry
                    {
                        MangaId = item.MangaId,
                        Title = item.MangaTitle,
                        Cover = item.ThumbnailUrl,
                        ChapterNumber = item.ChapterNumber,
                        ChapterName = item.ChapterName,
                        Page = item.LastPageRead,
                        PageCount = item.PageCount,
                        Source = item.SourceName,
                        ReadAt = item.ReadAt
                    }).ConfigureAwait(true);
                    await System.Threading.Tasks.Task.Delay(6000);
                }

                break;

            case "settings":
                shell.NavigateCommand.Execute(shell.NavItems[3]);
                await System.Threading.Tasks.Task.Delay(300);
                break;
        }
    }
}

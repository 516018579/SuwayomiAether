using System;
using System.IO;

namespace Suwayomi.Client.Services;

/// <summary>
/// 所有本地数据都放在应用目录下（可随文件夹整体拷贝），不再写入 %APPDATA%。
/// </summary>
public static class AppPaths
{
    /// <summary>应用目录，例如 …\bin\Debug\net10.0\data\</summary>
    public static string DataRoot
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data");
            Ensure(dir);
            return dir;
        }
    }

    public static string SettingsFile => Path.Combine(DataRoot, "settings.json");

    public static string TranslationsRoot
    {
        get
        {
            var dir = Path.Combine(DataRoot, "translations");
            Ensure(dir);
            return dir;
        }
    }

    /// <summary>截图翻译的遮罩（每话一个文件），与整页翻译分开存。</summary>
    public static string ShotOverlaysRoot
    {
        get
        {
            var dir = Path.Combine(DataRoot, "shots");
            Ensure(dir);
            return dir;
        }
    }

    public static string ImageCacheRoot
    {
        get
        {
            var dir = Path.Combine(DataRoot, "img");
            Ensure(dir);
            return dir;
        }
    }

    /// <summary>旧版本位置（%APPDATA%\SuwayomiAether），仅用于一次性迁移。</summary>
    public static string LegacyRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SuwayomiAether");

    public static void Ensure(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
        }
        catch
        {
            // 只读目录（例如程序放在 Program Files）时保持静默，调用方各自兜底。
        }
    }

    /// <summary>把旧版本留下的文件搬到新位置（仅当新位置还没有同名文件）。</summary>
    public static void MigrateLegacy(string legacyRelative, string targetFile)
    {
        try
        {
            var source = Path.Combine(LegacyRoot, legacyRelative);
            if (File.Exists(source) && !File.Exists(targetFile))
            {
                Ensure(Path.GetDirectoryName(targetFile)!);
                File.Copy(source, targetFile, overwrite: false);
            }
        }
        catch
        {
            // 迁移失败不影响启动
        }
    }
}

using System;
using System.IO;
using System.Text.Json;
using Suwayomi.Client.Models;

namespace Suwayomi.Client.Services;

public static class SettingsStore
{
    // 序列化参数（缩进、大小写不敏感）搬到了 SettingsJsonContext 的
    // [JsonSourceGenerationOptions] 里：NativeAOT 下必须用源生成的类型信息，
    // 运行期传 JsonSerializerOptions 的那条反射路径会被裁掉。
    public static string Directory => AppPaths.DataRoot;

    public static string FilePath => AppPaths.SettingsFile;

    public static AppSettings Load()
    {
        try
        {
            AppPaths.MigrateLegacy("settings.json", FilePath);

            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var loaded = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);
                if (loaded is not null)
                {
                    loaded.Ai ??= new AiSettings();
                    loaded.Reader ??= new ReaderSettings();
                    loaded.Appearance ??= new AppearanceSettings();
                    // OCR 并发上限有硬边界（见 ConcurrencyGate.MaxLimit），手改过 json 也夹回合法范围。
                    loaded.Ai.OcrMaxConcurrency = Math.Clamp(loaded.Ai.OcrMaxConcurrency, 1, 4);
                    MigrateAiModels(loaded);
                    return loaded;
                }
            }
        }
        catch
        {
            // 配置文件损坏绝不能导致应用无法启动。
        }

        // 首次启动（还没有配置文件）：默认连接真实服务端；只有服务端不可达时
        // 各页面才会各自回退到内置演示数据，设置页不再提供演示模式开关。
        return new AppSettings { UseDemoLibrary = false };
    }

    /// <summary>
    /// 老配置只有单个 <see cref="AppSettings.Ai"/>：第一次打开「模型」页时列表是空的，
    /// 这里用现有配置生成一个条目并设为当前，用户不会因为升级而丢掉已经配好的模型。
    /// </summary>
    private static void MigrateAiModels(AppSettings settings)
    {
        if (settings.AiModels.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(settings.ActiveAiModelId) ||
                !settings.AiModels.Exists(m => string.Equals(m.Id, settings.ActiveAiModelId, StringComparison.Ordinal)))
            {
                settings.ActiveAiModelId = settings.AiModels[0].Id;
                settings.AiModels[0].ApplyTo(settings.Ai);
            }

            return;
        }

        var profile = AiModelProfile.FromAi(settings.Ai, "默认模型");
        settings.AiModels = [profile];
        settings.ActiveAiModelId = profile.Id;
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings));
        }
        catch
        {
            // 忽略
        }
    }
}

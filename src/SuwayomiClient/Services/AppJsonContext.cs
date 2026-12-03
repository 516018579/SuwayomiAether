using System.Collections.Generic;
using System.Text.Json.Serialization;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.Services;

/// <summary>
/// 设置文件的序列化上下文。
///
/// NativeAOT 下 <c>JsonSerializer.Serialize(obj)</c> 的反射路径会被整条裁掉，必须用编译期生成的
/// 类型信息，所以凡是整份落盘/回读的配置都登记成源生成上下文。参数与原
/// <c>SettingsStore.Options</c> 一致（缩进、大小写不敏感）；枚举仍然按数字写出，跟历史文件兼容。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppSettings))]
internal partial class SettingsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 译文、截图遮罩、截图文字缓存的序列化上下文。写缩进、读大小写不敏感，
/// 并忽略 null 字段（与原来手工 new 的 JsonSerializerOptions 保持一致）。
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TranslationBatch))]
[JsonSerializable(typeof(PageTranslation))]
[JsonSerializable(typeof(ShotOverlayBatch))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class TranslationJsonContext : JsonSerializerContext
{
}
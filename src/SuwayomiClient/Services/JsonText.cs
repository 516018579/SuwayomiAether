using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Suwayomi.Client.Services;

/// <summary>
/// AOT 安全的小 JSON 写出器。
///
/// NativeAOT 会把 <c>System.Text.Json</c> 的反射序列化整条路径裁掉：那时候
/// <c>JsonSerializer.Serialize(匿名类型)</c> 不是慢，而是直接抛 NotSupportedException。
/// 而本项目要写出去的临 JSON（GraphQL 变量、网页里塞的 data、模型请求体）大多是匿名类型、
/// <c>Dictionary&lt;string, object?&gt;</c> 这类树，源生成上下文表达不了它们。
///
/// 所以这些地方统一走这里：编码/转义交给 <see cref="Utf8JsonWriter"/>（与 STJ 同一套规则，
/// 中文按 <see cref="JavaScriptEncoder.UnsafeRelaxedJsonEscaping"/> 原样输出），值只按下面列出的
/// 几个已知分支递归，没有任何运行时反射或 <c>MakeGenericType</c>。
/// 强类型配置（设置、译文缓存）仍然走源生成上下文，见 <c>AppJsonContext</c>。
/// </summary>
internal static class JsonText
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // 网页里的提示都是中文：默认编码器会写成 \u4E2D 这种，既费字节，调试时也没法读。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>把值写成 JSON 文本。</summary>
    public static string Serialize(object? value)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            Write(writer, value);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>字符串字面量（含两侧引号），等价于原来 <c>JsonSerializer.Serialize(string)</c> 的产物。</summary>
    public static string Str(string? value) => Serialize(value);

    /// <summary>
    /// 组一个对象：<c>Obj(("id", 3), ("name", "x"))</c> → <c>{"id":3,"name":"x"}</c>。
    /// 替代原来的匿名类型，嵌套直接再套一层。
    /// </summary>
    public static Dictionary<string, object?> Obj(params (string Key, object? Value)[] pairs)
    {
        var map = new Dictionary<string, object?>(pairs.Length, StringComparer.Ordinal);
        foreach (var (key, value) in pairs)
        {
            map[key] = value;
        }

        return map;
    }

    private static void Write(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case JsonElement element:
                element.WriteTo(writer);
                return;
            case JsonDocument document:
                document.RootElement.WriteTo(writer);
                return;
            case string text:
                writer.WriteStringValue(text);
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case int number:
                writer.WriteNumberValue(number);
                return;
            case long number:
                writer.WriteNumberValue(number);
                return;
            case double number:
                writer.WriteNumberValue(number);
                return;
            case float number:
                writer.WriteNumberValue(number);
                return;
            case decimal number:
                writer.WriteNumberValue(number);
                return;
            case Enum:
                // 与反射序列化的默认行为一致：枚举按底层数值写出。
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return;
            case IDictionary<string, object?> map:
                WriteMap(writer, map);
                return;
            case IEnumerable list:
                WriteArray(writer, list);
                return;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
        }
    }

    private static void WriteMap(Utf8JsonWriter writer, IDictionary<string, object?> map)
    {
        writer.WriteStartObject();
        foreach (var (key, value) in map)
        {
            writer.WritePropertyName(key);
            Write(writer, value);
        }

        writer.WriteEndObject();
    }

    private static void WriteArray(Utf8JsonWriter writer, IEnumerable list)
    {
        writer.WriteStartArray();
        foreach (var item in list)
        {
            Write(writer, item);
        }

        writer.WriteEndArray();
    }
}
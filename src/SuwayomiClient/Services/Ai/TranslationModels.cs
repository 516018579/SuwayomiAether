using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Suwayomi.Client.Services.Ai;

public sealed class TranslationBlock
{
    /// <summary>归一化到 0..1 的矩形，原点位于页面左上角。</summary>
    public double X { get; set; }

    public double Y { get; set; }

    public double W { get; set; }

    public double H { get; set; }

    public string Original { get; set; } = string.Empty;

    public string Translated { get; set; } = string.Empty;

    /// <summary>speech | narration | sfx | note（对白 | 旁白 | 音效 | 注记）</summary>
    public string Kind { get; set; } = "speech";

    public bool Vertical { get; set; }

    public double Confidence { get; set; } = 0.9;

    public bool IsSpeech => Kind is "speech" or "";

    [JsonIgnore]
    public string KindLabel => Kind switch
    {
        "narration" => "旁白",
        "sfx" => "拟声",
        "note" => "标注",
        _ => "对话"
    };
}

public sealed class PageTranslation
{
    public int PageIndex { get; set; }
    public List<TranslationBlock> Blocks { get; set; } = [];
    public string Model { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "简体中文";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public bool IsDemo { get; set; }
    public long ElapsedMs { get; set; }

    [JsonIgnore]
    public bool IsEmpty => Blocks.Count == 0;
}

public sealed class TranslationBatch
{
    public int MangaId { get; set; }
    public int ChapterId { get; set; }
    public List<PageTranslation> Pages { get; set; } = [];
}

internal static class TranslationJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Suwayomi.Client.Models;
using Suwayomi.Client.Services;
using Suwayomi.Client.Services.Ai;

namespace Suwayomi.Client.ViewModels;

/// <summary>「模型」页列表里的一行：包一份配置，另带选中态与「使用中」标记。</summary>
public partial class AiModelEntry : ObservableObject
{
    public AiModelEntry(AiModelProfile profile) => Profile = profile;

    public AiModelProfile Profile { get; }

    public string DisplayName => Profile.DisplayName;

    public string Summary => Profile.Summary;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>是否为当前正在使用的模型。</summary>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>编辑表单改过配置后，让列表上的名称与摘要跟着刷新。</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Summary));
    }
}

/// <summary>
/// 翻译模型的独立管理页：左侧是已保存的多份模型配置，右侧编辑选中那唯一一份。
/// 运行时真正的配置始终是 <see cref="AppSettings.Ai"/>——选中项「设为当前」时把它的字段抄过去，
/// 阅读器照旧只读 <c>Settings.Ai</c>，不必知道这里有多份配置。
/// </summary>
public partial class ModelsViewModel : ViewModelBase
{
    private const string StatusToastId = "models-status";

    private readonly MainWindowViewModel _shell;

    /// <summary>正在把配置值灌进编辑框，此期间不回写、不落盘。</summary>
    private bool _loading;

    public ModelsViewModel(MainWindowViewModel shell)
    {
        _shell = shell;
        Load();
    }

    public ObservableCollection<AiModelEntry> Items { get; } = [];

    public IReadOnlyList<ProviderPreset> Providers => ProviderPreset.All;

    [ObservableProperty]
    private AiModelEntry? _selected;

    [ObservableProperty]
    private string _modelName = string.Empty;

    [ObservableProperty]
    private ProviderPreset? _provider;

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    /// <summary>百度翻译开放平台的 AppID（只有百度提供方用得到）。</summary>
    [ObservableProperty]
    private string _appId = string.Empty;

    [ObservableProperty]
    private string _model = string.Empty;

    [ObservableProperty]
    private bool _isTesting;

    [ObservableProperty]
    private bool _isTestingTranslation;

    /// <summary>翻译测试用的样例原文与拿到的译文（空表示还没测过）。</summary>
    [ObservableProperty]
    private string _translationTestSample = string.Empty;

    [ObservableProperty]
    private string _translationTestResult = string.Empty;

    /// <summary>多个文本怎么翻：整页一次请求，还是每行单独并发请求。</summary>
    [ObservableProperty]
    private string _translationRequestMode = "单请求";

    public IReadOnlyList<string> TranslationRequestModes { get; } = ["单请求", "并发逐条"];

    public bool IsNotTesting => !IsTesting;

    public bool IsNotTestingTranslation => !IsTestingTranslation;

    public bool HasTranslationTest => !string.IsNullOrWhiteSpace(TranslationTestResult);

    public bool HasSelection => Selected is not null;

    public bool NoSelection => Selected is null;

    /// <summary>选中项是否已经是当前使用的模型（决定「设为当前」按钮的可用/文案）。</summary>
    public bool IsActiveModel => Selected?.IsActive == true;

    public bool IsNotActiveModel => !IsActiveModel;

    /// <summary>百度提供方要显示 AppID、隐藏模型名称；其余提供方反过来。</summary>
    public bool IsBaiduProvider => Provider?.Kind == AiProviderKind.Baidu;

    public bool IsNotBaiduProvider => !IsBaiduProvider;

    public string CountLabel => $"共 {Items.Count} 个配置";

    /// <summary>当前使用中的模型摘要，页头显示。</summary>
    public string ActiveSummary
    {
        get
        {
            var entry = Items.FirstOrDefault(e => e.IsActive);
            return entry is null ? "尚未指定当前模型" : $"当前使用：{entry.DisplayName} · {entry.Profile.Summary}";
        }
    }

    // ------------------------------------------------------------------ 加载与同步

    private void Load()
    {
        _loading = true;
        Items.Clear();
        foreach (var profile in _shell.Settings.AiModels)
        {
            Items.Add(new AiModelEntry(profile));
        }

        _loading = false;

        var id = _shell.Settings.ActiveAiModelId;
        var active = Items.FirstOrDefault(e => string.Equals(e.Profile.Id, id, StringComparison.Ordinal))
                     ?? Items.FirstOrDefault();
        foreach (var entry in Items)
        {
            entry.IsActive = ReferenceEquals(entry, active);
        }

        Selected = active;
        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(ActiveSummary));
        RefreshSelectionFlags();
    }

    partial void OnSelectedChanged(AiModelEntry? value)
    {
        foreach (var entry in Items)
        {
            entry.IsSelected = ReferenceEquals(entry, value);
        }

        RefreshSelectionFlags();
        LoadEditor(value);
    }

    private void RefreshSelectionFlags()
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(NoSelection));
        OnPropertyChanged(nameof(IsActiveModel));
        OnPropertyChanged(nameof(IsNotActiveModel));
    }

    private void LoadEditor(AiModelEntry? entry)
    {
        _loading = true;
        if (entry is null)
        {
            ModelName = string.Empty;
            Provider = null;
            BaseUrl = string.Empty;
            ApiKey = string.Empty;
            AppId = string.Empty;
            Model = string.Empty;
            TranslationTestSample = string.Empty;
            TranslationTestResult = string.Empty;
            TranslationRequestMode = "单请求";
        }
        else
        {
            var profile = entry.Profile;
            ModelName = profile.Name;
            Provider = ProviderPreset.For(profile.Provider);
            BaseUrl = profile.BaseUrl;
            ApiKey = profile.ApiKey;
            AppId = profile.AppId;
            Model = profile.Model;
            TranslationRequestMode = profile.ConcurrentTextTranslation ? "并发逐条" : "单请求";
        }

        _loading = false;
        OnPropertyChanged(nameof(IsBaiduProvider));
        OnPropertyChanged(nameof(IsNotBaiduProvider));
    }

    /// <summary>把编辑框里的改动写回选中的那份配置；若它正是当前模型，同步给运行时配置。</summary>
    private void Sync(Action<AiModelProfile> apply)
    {
        if (_loading)
        {
            return;
        }

        var entry = Selected;
        if (entry is null)
        {
            return;
        }

        apply(entry.Profile);
        entry.Refresh();
        if (entry.IsActive)
        {
            entry.Profile.ApplyTo(_shell.Settings.Ai);
        }

        Persist();
        OnPropertyChanged(nameof(ActiveSummary));
    }

    private void Persist()
    {
        var settings = _shell.Settings;
        settings.AiModels = Items.Select(e => e.Profile).ToList();
        var active = Items.FirstOrDefault(e => e.IsActive);
        settings.ActiveAiModelId = active?.Profile.Id ?? string.Empty;
        if (active is not null)
        {
            active.Profile.ApplyTo(settings.Ai);
        }

        // 复用外壳的统一入口：同步 AiTranslator、写 settings.json、刷新侧栏状态。
        // rebindModels:false —— 配置实例就在本页手里，不能让外壳回灌覆盖编辑状态。
        _shell.ApplySettings(settings, rebindModels: false);
    }

    /// <summary>外壳换了一份设置实例后（例如设置页保存），把列表重新挂到新实例的配置上。</summary>
    public void Rebind()
    {
        var activeId = _shell.Settings.ActiveAiModelId;
        var selectedId = Selected?.Profile.Id;

        Items.Clear();
        foreach (var profile in _shell.Settings.AiModels)
        {
            Items.Add(new AiModelEntry(profile));
        }

        foreach (var entry in Items)
        {
            entry.IsActive = string.Equals(entry.Profile.Id, activeId, StringComparison.Ordinal);
        }

        Selected = Items.FirstOrDefault(e => string.Equals(e.Profile.Id, selectedId, StringComparison.Ordinal))
                   ?? Items.FirstOrDefault(e => e.IsActive)
                   ?? Items.FirstOrDefault();

        OnPropertyChanged(nameof(CountLabel));
        OnPropertyChanged(nameof(ActiveSummary));
        RefreshSelectionFlags();
    }

    partial void OnModelNameChanged(string value) => Sync(p => p.Name = value ?? string.Empty);

    partial void OnBaseUrlChanged(string value) => Sync(p => p.BaseUrl = value ?? string.Empty);

    partial void OnApiKeyChanged(string value) => Sync(p => p.ApiKey = value ?? string.Empty);

    partial void OnAppIdChanged(string value) => Sync(p => p.AppId = value ?? string.Empty);

    partial void OnModelChanged(string value) => Sync(p => p.Model = value ?? string.Empty);

    partial void OnIsTestingChanged(bool value) => OnPropertyChanged(nameof(IsNotTesting));

    partial void OnIsTestingTranslationChanged(bool value) => OnPropertyChanged(nameof(IsNotTestingTranslation));

    partial void OnTranslationTestResultChanged(string value) => OnPropertyChanged(nameof(HasTranslationTest));

    partial void OnTranslationRequestModeChanged(string value) =>
        Sync(p => p.ConcurrentTextTranslation = string.Equals(value, "并发逐条", StringComparison.Ordinal));

    partial void OnProviderChanged(ProviderPreset? value)
    {
        if (value is null)
        {
            return;
        }

        OnPropertyChanged(nameof(IsBaiduProvider));
        OnPropertyChanged(nameof(IsNotBaiduProvider));

        if (_loading)
        {
            return;
        }

        // 换提供方时把地址与默认模型换成该家的预设，用户仍可再改。
        _loading = true;
        BaseUrl = value.BaseUrl;
        Model = value.DefaultModel;
        _loading = false;

        Sync(p =>
        {
            p.Provider = value.Kind;
            p.BaseUrl = BaseUrl;
            p.Model = Model;
        });

        Notify(value.Hint);
    }

    // ------------------------------------------------------------------ 操作

    [RelayCommand]
    private void SelectModel(AiModelEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        Selected = entry;
    }

    [RelayCommand]
    private void AddModel()
    {
        var profile = AiModelProfile.FromAi(_shell.Settings.Ai);
        profile.Name = $"新模型 {Items.Count + 1}";
        var entry = new AiModelEntry(profile);
        Items.Add(entry);
        OnPropertyChanged(nameof(CountLabel));
        Selected = entry;
        Persist();
        Notify("已新增一份配置，编辑后点「设为当前使用」");
    }

    [RelayCommand]
    private void DeleteModel()
    {
        var entry = Selected;
        if (entry is null)
        {
            return;
        }

        if (Items.Count <= 1)
        {
            Notify("至少要保留一个模型配置");
            return;
        }

        var wasActive = entry.IsActive;
        Items.Remove(entry);
        OnPropertyChanged(nameof(CountLabel));

        var next = Items[0];
        if (wasActive)
        {
            foreach (var e in Items)
            {
                e.IsActive = ReferenceEquals(e, next);
            }

            next.Profile.ApplyTo(_shell.Settings.Ai);
        }

        Selected = next;
        Persist();
        OnPropertyChanged(nameof(ActiveSummary));
        Notify($"已删除「{entry.DisplayName}」");
    }

    [RelayCommand]
    private void SetActiveModel()
    {
        var entry = Selected;
        if (entry is null)
        {
            return;
        }

        foreach (var e in Items)
        {
            e.IsActive = ReferenceEquals(e, entry);
        }

        entry.Profile.ApplyTo(_shell.Settings.Ai);
        Persist();
        RefreshSelectionFlags();
        OnPropertyChanged(nameof(ActiveSummary));
        Notify($"已切换到「{entry.DisplayName}」");
    }

    [RelayCommand]
    private async Task TestModelAsync()
    {
        var entry = Selected;
        if (entry is null)
        {
            return;
        }

        if (!entry.Profile.IsConfigured)
        {
            Notify(entry.Profile.Provider == AiProviderKind.Baidu
                ? "请先填写 AppID 与密钥（百度翻译需要这两个）。"
                : "请先填写 Base URL、模型名称与 API Key。");
            return;
        }

        IsTesting = true;
        Notify("正在测试模型连通性…");

        try
        {
            // 语言、OCR 等非模型字段沿用全局设置，只替换模型相关的那几项。
            var probe = _shell.Settings.Ai.Clone();
            entry.Profile.ApplyTo(probe);
            var translator = new AiTranslator(probe);
            var reply = await translator.TestAsync().ConfigureAwait(true);
            Notify(string.IsNullOrWhiteSpace(reply) ? "连接成功，模型已响应。" : $"连接成功：{reply}");
        }
        catch (Exception ex)
        {
            Notify($"连接失败：{ex.Message}");
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private async Task TestTranslationAsync()
    {
        var entry = Selected;
        if (entry is null)
        {
            return;
        }

        if (!entry.Profile.IsConfigured)
        {
            Notify(entry.Profile.Provider == AiProviderKind.Baidu
                ? "请先填写 AppID 与密钥（百度翻译需要这两个）。"
                : "请先填写 Base URL、模型名称与 API Key。");
            return;
        }

        // 一行算一条：多行输入时按顺序逐条翻，顺便验证「单请求 / 并发逐条」两种方式。
        var lines = (TranslationTestSample ?? string.Empty)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToList();
        if (lines.Count == 0)
        {
            Notify("请先在「测试原文」里输入要翻译的文字（一行一条）。");
            return;
        }

        IsTestingTranslation = true;
        Notify(lines.Count == 1 ? "正在测试翻译…" : $"正在测试翻译（{lines.Count} 条）…");

        try
        {
            // 拿真实翻译链路试这几句，而不是只 ping 一下模型：能翻出来才算这一步通了。
            var probe = _shell.Settings.Ai.Clone();
            entry.Profile.ApplyTo(probe);
            var translator = new AiTranslator(probe);
            var target = string.IsNullOrWhiteSpace(probe.TargetLanguage) ? "简体中文" : probe.TargetLanguage;
            var translated = await translator
                .TranslateTextsAsync(lines, "auto", target, CancellationToken.None)
                .ConfigureAwait(true);

            TranslationTestResult = ComposeTestResult(lines, translated);
            if (string.IsNullOrWhiteSpace(TranslationTestResult))
            {
                TranslationTestResult = "（模型没有返回内容）";
            }

            Notify($"翻译测试完成：{TranslationTestResult}");
        }
        catch (Exception ex)
        {
            TranslationTestResult = string.Empty;
            Notify($"翻译测试失败：{ex.Message}");
        }
        finally
        {
            IsTestingTranslation = false;
        }
    }

    /// <summary>单行时只显示译文；多行时逐条排「原文 → 译文」，方便一眼比对有没有漏行。</summary>
    private static string ComposeTestResult(IReadOnlyList<string> originals, IReadOnlyList<string> translated)
    {
        if (originals.Count == 1)
        {
            return translated.Count > 0 && !string.IsNullOrWhiteSpace(translated[0]) ? translated[0] : string.Empty;
        }

        var lines = new List<string>(originals.Count);
        for (var i = 0; i < originals.Count; i++)
        {
            var text = i < translated.Count ? translated[i] : string.Empty;
            lines.Add($"{originals[i]}\n→ {(string.IsNullOrWhiteSpace(text) ? "（未返回）" : text)}");
        }

        return string.Join("\n\n", lines);
    }

    [RelayCommand]
    private void Reload()
    {
        Load();
        Notify("已还原为已保存的配置");
    }

    private static void Notify(string message) => ToastNotifier.ShowStatus(message, StatusToastId);
}

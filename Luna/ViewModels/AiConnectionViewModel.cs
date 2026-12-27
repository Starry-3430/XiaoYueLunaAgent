using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Luna.Localization;
using Luna.Models;
using Luna.Services;

namespace Luna.ViewModels;

/// <summary>
///  AI 连接设置页：提供商/模型/密钥/采样参数/代理/语言等读写与校验
/// </summary>
public partial class AiConnectionViewModel : ObservableObject
{
    private const string CustomModelValue = "__custom__";

    private readonly AiSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly HttpClient _httpClient;
    private readonly ILogger<AiConnectionViewModel> _logger;
    private readonly DispatcherTimer _saveStatusTimer;
    private readonly DispatcherTimer _autoSaveTimer;
    private bool _syncingTemperature;

    public SelectSetting ProviderSetting { get; } = new();
    public SelectSetting ModelSetting { get; } = new();
    public SelectSetting ResponseLanguageSetting { get; } = new();

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private int _maxTokens = 4096;

    [ObservableProperty]
    private int _contextWindowTokens = AiSettings.DefaultContextWindowTokens;

    [ObservableProperty]
    private int _contextRecentTurns = AiSettings.DefaultContextRecentTurns;

    [ObservableProperty]
    private double _temperature = 1.0;

    [ObservableProperty]
    private string _temperatureText = "1.0";

    [ObservableProperty]
    private double _topP = AiSettings.DefaultTopP;

    [ObservableProperty]
    private string _topPText = "0.9";

    [ObservableProperty]
    private double _frequencyPenalty = AiSettings.DefaultFrequencyPenalty;

    [ObservableProperty]
    private string _frequencyPenaltyText = "0.1";

    [ObservableProperty]
    private double _presencePenalty = AiSettings.DefaultPresencePenalty;

    [ObservableProperty]
    private string _presencePenaltyText = "0.2";

    [ObservableProperty]
    private bool _deepThinking;

    [ObservableProperty]
    private string _systemPrompt = string.Empty;

    [ObservableProperty]
    private string _nickname = string.Empty;

    [ObservableProperty]
    private string _userName = string.Empty;

    [ObservableProperty]
    private string _model = string.Empty;

    [ObservableProperty]
    private string _backgroundModel = string.Empty;

    [ObservableProperty]
    private string _customModel = string.Empty;

    [ObservableProperty]
    private bool _isCustomModel;

    [ObservableProperty]
    private string _testStatus = string.Empty;

    [ObservableProperty]
    private bool _isTesting;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    private bool _loading;

    public AiConnectionViewModel(AiSettings settings, SettingsService settingsService,
        HttpClient httpClient, ILogger<AiConnectionViewModel> logger)
    {
        _settings = settings;
        _settingsService = settingsService;
        _httpClient = httpClient;
        _logger = logger;

        foreach (var preset in AiProviderCatalog.Presets)
            ProviderSetting.Options.Add(new SelectOption { Value = preset.Id, Label = ProviderLabel(preset.Id) });

        var loc = LocalizationService.Instance;
        ResponseLanguageSetting.Options.Add(new SelectOption { Value = "auto", Label = loc["AiConnection_ResponseLanguage_Auto"] });
        ResponseLanguageSetting.Options.Add(new SelectOption { Value = "zh", Label = loc["AiConnection_ResponseLanguage_SimplifiedChinese"] });
        ResponseLanguageSetting.Options.Add(new SelectOption { Value = "en", Label = loc["AiConnection_ResponseLanguage_English"] });

        ProviderSetting.PropertyChanged += OnProviderSettingChanged;
        ModelSetting.PropertyChanged += OnModelSettingChanged;
        ResponseLanguageSetting.PropertyChanged += OnResponseLanguageSettingChanged;

        _saveStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _saveStatusTimer.Tick += (_, _) =>
        {
            _saveStatusTimer.Stop();
            SaveStatus = string.Empty;
        };

        // 自动保存：合并连续修改，停止输入 400ms 后落盘一次。
        _autoSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            Persist();
        };

        LoadFromSettings();

        LocalizationService.Instance.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is "Item[]" or nameof(LocalizationService.Culture))
                ApplyLocalizedOptionLabels();
        };
    }

    /// <summary>提供商显示名（本地化）。</summary>
    private static string ProviderLabel(string id)
    {
        var loc = LocalizationService.Instance;
        return id switch
        {
            "zhipu" => loc["AiConnection_Provider_Zhipu"],
            "qwen" => loc["AiConnection_Provider_Qwen"],
            "custom" => loc["AiConnection_Provider_Custom"],
            _ => AiProviderCatalog.Find(id)?.Name ?? id,
        };
    }

    /// <summary>语言切换后刷新下拉选项的本地化标签。</summary>
    private void ApplyLocalizedOptionLabels()
    {
        var loc = LocalizationService.Instance;
        foreach (var option in ProviderSetting.Options)
            option.Label = ProviderLabel(option.Value);

        ResponseLanguageSetting.SetOptionLabel("auto", loc["AiConnection_ResponseLanguage_Auto"]);
        ResponseLanguageSetting.SetOptionLabel("zh", loc["AiConnection_ResponseLanguage_SimplifiedChinese"]);
        ResponseLanguageSetting.SetOptionLabel("en", loc["AiConnection_ResponseLanguage_English"]);
        ModelSetting.SetOptionLabel(CustomModelValue, loc["AiConnection_Model_Custom"]);
    }

    private void LoadFromSettings()
    {
        _loading = true;
        try
        {
            BaseUrl = _settings.BaseUrl;
            ApiKey = _settings.ApiKey;
            MaxTokens = _settings.MaxTokens;
            ContextWindowTokens = _settings.ContextWindowTokens;
            ContextRecentTurns = _settings.ContextRecentTurns;
            Temperature = _settings.Temperature;
            TopP = _settings.TopP;
            FrequencyPenalty = _settings.FrequencyPenalty;
            PresencePenalty = _settings.PresencePenalty;
            DeepThinking = _settings.DeepThinking;
            SystemPrompt = _settings.SystemPrompt;
            Nickname = _settings.Nickname;
            UserName = _settings.UserName;
            Model = _settings.Model;
            BackgroundModel = _settings.BackgroundModel;

            ResponseLanguageSetting.SelectedOption =
                ResponseLanguageSetting.Options.FirstOrDefault(o => o.Value == _settings.ResponseLanguage)
                ?? ResponseLanguageSetting.Options.FirstOrDefault(o => o.Value == AiSettings.DefaultResponseLanguage);

            var provider = ProviderSetting.Options.FirstOrDefault(o => o.Value == _settings.Provider)
                           ?? ProviderSetting.Options.FirstOrDefault(o => o.Value == "custom");
            ProviderSetting.SelectedOption = provider;

            RebuildModelOptions();

            var modelOption = ModelSetting.Options.FirstOrDefault(o => o.Value == _settings.Model);
            if (modelOption is not null)
            {
                ModelSetting.SelectedOption = modelOption;
            }
            else
            {
                ModelSetting.SelectedOption = ModelSetting.Options.FirstOrDefault(o => o.Value == CustomModelValue);
                CustomModel = _settings.Model;
                IsCustomModel = true;
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnProviderSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SelectSetting.SelectedOption)) return;
        if (_loading || ProviderSetting.SelectedOption is null) return;

        var preset = AiProviderCatalog.Find(ProviderSetting.SelectedOption.Value);
        if (preset is null) return;

        if (!string.IsNullOrWhiteSpace(preset.BaseUrl))
            BaseUrl = preset.BaseUrl;

        CustomModel = string.Empty;
        RebuildModelOptions();

        ModelSetting.SelectedOption =
            ModelSetting.Options.FirstOrDefault(o => o.Value != CustomModelValue)
            ?? ModelSetting.Options.FirstOrDefault(o => o.Value == CustomModelValue);
    }

    private void OnModelSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SelectSetting.SelectedOption)) return;
        if (_loading || ModelSetting.SelectedOption is null) return;

        if (ModelSetting.SelectedOption.Value == CustomModelValue)
        {
            IsCustomModel = true;
            Model = CustomModel;
        }
        else
        {
            IsCustomModel = false;
            Model = ModelSetting.SelectedOption.Value;
        }
    }

    private void OnResponseLanguageSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SelectSetting.SelectedOption)) return;
        ScheduleSave();
    }

    private void RebuildModelOptions()
    {
        ModelSetting.Options.Clear();

        var preset = ProviderSetting.SelectedOption is null
            ? null
            : AiProviderCatalog.Find(ProviderSetting.SelectedOption.Value);
        if (preset is not null)
        {
            foreach (var m in preset.Models)
                ModelSetting.Options.Add(new SelectOption { Value = m, Label = m });
        }

        ModelSetting.Options.Add(new SelectOption { Value = CustomModelValue, Label = LocalizationService.Instance["AiConnection_Model_Custom"] });
    }

    partial void OnCustomModelChanged(string value)
    {
        if (_loading) return;
        if (IsCustomModel)
            Model = value;
    }

    // ===== 自动保存：任一可持久化字段变化后延迟落盘 =====

    partial void OnBaseUrlChanged(string value) => ScheduleSave();
    partial void OnApiKeyChanged(string value) => ScheduleSave();
    partial void OnMaxTokensChanged(int value) => ScheduleSave();
    partial void OnContextWindowTokensChanged(int value) => ScheduleSave();
    partial void OnContextRecentTurnsChanged(int value) => ScheduleSave();
    partial void OnDeepThinkingChanged(bool value) => ScheduleSave();
    partial void OnSystemPromptChanged(string value) => ScheduleSave();
    partial void OnNicknameChanged(string value) => ScheduleSave();
    partial void OnUserNameChanged(string value) => ScheduleSave();
    partial void OnModelChanged(string value) => ScheduleSave();

    partial void OnBackgroundModelChanged(string value) => ScheduleSave();

    private void ScheduleSave()
    {
        if (_loading) return;
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    partial void OnTemperatureChanged(double value)
    {
        if (_syncingTemperature) return;
        _syncingTemperature = true;
        TemperatureText = value.ToString("0.0", CultureInfo.InvariantCulture);
        _syncingTemperature = false;
        ScheduleSave();
    }

    partial void OnTopPChanged(double value)
    {
        TopPText = FormatValue(value);
        ScheduleSave();
    }

    partial void OnFrequencyPenaltyChanged(double value)
    {
        FrequencyPenaltyText = FormatValue(value);
        ScheduleSave();
    }

    partial void OnPresencePenaltyChanged(double value)
    {
        PresencePenaltyText = FormatValue(value);
        ScheduleSave();
    }

    private static string FormatValue(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);

    private static double ParseClamped(string text, double fallback, double min, double max)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            parsed = fallback;
        return Math.Round(Math.Clamp(parsed, min, max), 1);
    }

    /// <summary>
    /// 提交温度输入框：解析并在回车/失焦时把数值夹紧到 [0, 2]，同时回写规范化后的文本。
    /// </summary>
    public void CommitTemperature()
    {
        Temperature = ParseClamped(TemperatureText, Temperature, 0.0, 2.0);
        TemperatureText = FormatValue(Temperature);
    }

    /// <summary>提交 top_p，夹紧到 [0, 1]。</summary>
    public void CommitTopP()
    {
        TopP = ParseClamped(TopPText, TopP, 0.0, 1.0);
        TopPText = FormatValue(TopP);
    }

    /// <summary>提交 frequency_penalty，夹紧到 [-2, 2]。</summary>
    public void CommitFrequencyPenalty()
    {
        FrequencyPenalty = ParseClamped(FrequencyPenaltyText, FrequencyPenalty, -2.0, 2.0);
        FrequencyPenaltyText = FormatValue(FrequencyPenalty);
    }

    /// <summary>提交 presence_penalty，夹紧到 [-2, 2]。</summary>
    public void CommitPresencePenalty()
    {
        PresencePenalty = ParseClamped(PresencePenaltyText, PresencePenalty, -2.0, 2.0);
        PresencePenaltyText = FormatValue(PresencePenalty);
    }

    /// <summary>把当前编辑内容写入设置并保存（每次修改后自动调用）。</summary>
    private void Persist()
    {
        if (_loading) return;

        try
        {
            _settings.Provider = ProviderSetting.SelectedOption?.Value ?? "custom";
            _settings.Model = Model;
            _settings.BackgroundModel = BackgroundModel;
            _settings.BaseUrl = BaseUrl;
            _settings.ApiKey = ApiKey;
            _settings.MaxTokens = MaxTokens;
            _settings.ContextWindowTokens = Math.Clamp(ContextWindowTokens, 0, 10_000_000);
            _settings.ContextRecentTurns = Math.Clamp(ContextRecentTurns, 1, 32);
            _settings.Temperature = Temperature;
            _settings.TopP = TopP;
            _settings.FrequencyPenalty = FrequencyPenalty;
            _settings.PresencePenalty = PresencePenalty;
            _settings.DeepThinking = DeepThinking;
            _settings.ResponseLanguage = ResponseLanguageSetting.SelectedOption?.Value ?? AiSettings.DefaultResponseLanguage;
            _settings.SystemPrompt = SystemPrompt;
            _settings.Nickname = Nickname;
            _settings.UserName = UserName;

            _settingsService.Save(_settings);
            SaveStatus = LocalizationService.Instance["AiConnection_Save_Saved"];
            _saveStatusTimer.Stop();
            _saveStatusTimer.Start();
            _logger.LogInformation("AI 连接设置已自动保存，Provider={Provider}", _settings.Provider);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存 AI 连接设置失败");
            SaveStatus = LocalizationService.Instance.Format("AiConnection_Save_Failed", ex.Message);
        }
    }

    /// <summary>用户确认 API Key 后，若尚未展示过数据使用提示，则标记并保存。</summary>
    public bool TryBeginPrivacyNotice()
    {
        if (_settings.PrivacyNoticeShown || string.IsNullOrWhiteSpace(ApiKey))
            return false;

        _settings.PrivacyNoticeShown = true;
        _settings.ApiKey = ApiKey;
        Persist();
        return true;
    }

    [RelayCommand]
    private async Task TestConnectionAsync()
    {
        if (IsTesting) return;

        var loc = LocalizationService.Instance;
        var url = BuildBaseUrl();
        if (string.IsNullOrWhiteSpace(url))
        {
            TestStatus = loc["AiConnection_Test_NoBaseUrl"];
            return;
        }

        IsTesting = true;
        TestStatus = loc["AiConnection_Test_Testing"];

        try
        {
            var endpoint = $"{url.TrimEnd('/')}/chat/completions";

            var body = new JsonObject
            {
                ["model"] = Model,
                ["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "user", ["content"] = "ping" },
                },
                ["max_tokens"] = 1,
                ["stream"] = false,
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            if (!string.IsNullOrWhiteSpace(ApiKey))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiKey);
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var response = await _httpClient.SendAsync(request, cts.Token);

            if (response.IsSuccessStatusCode)
            {
                TestStatus = loc["AiConnection_Test_Success"];
                _logger.LogInformation("连接测试成功：{Url} model={Model}", endpoint, Model);
            }
            else
            {
                var errorBody = await response.Content.ReadAsStringAsync(cts.Token);
                var snippet = errorBody.Replace('\n', ' ').Replace('\r', ' ').Trim();
                if (snippet.Length > 160) snippet = snippet[..160] + "…";
                TestStatus = loc.Format("AiConnection_Test_FailedHttp", (int)response.StatusCode, snippet);
                _logger.LogWarning("连接测试失败：{Status} {Body}", (int)response.StatusCode, errorBody);
            }
        }
        catch (OperationCanceledException)
        {
            TestStatus = loc["AiConnection_Test_Timeout"];
        }
        catch (HttpRequestException ex)
        {
            TestStatus = loc.Format("AiConnection_Test_Failed", ex.InnerException?.Message ?? ex.Message);
            _logger.LogError(ex, "连接测试异常：{Url}", BuildBaseUrl());
        }
        catch (Exception ex)
        {
            TestStatus = loc.Format("AiConnection_Test_Failed", ex.Message);
            _logger.LogError(ex, "连接测试异常");
        }
        finally
        {
            IsTesting = false;
        }
    }

    [RelayCommand]
    private void IncreaseTemperature()
    {
        Temperature = Math.Round(Math.Min(Temperature + 0.1, 2.0), 1);
    }

    [RelayCommand]
    private void DecreaseTemperature()
    {
        Temperature = Math.Round(Math.Max(Temperature - 0.1, 0.0), 1);
    }

    [RelayCommand]
    private void IncreaseTopP() => TopP = Math.Round(Math.Min(TopP + 0.1, 1.0), 1);

    [RelayCommand]
    private void DecreaseTopP() => TopP = Math.Round(Math.Max(TopP - 0.1, 0.0), 1);

    [RelayCommand]
    private void IncreaseFrequencyPenalty() => FrequencyPenalty = Math.Round(Math.Min(FrequencyPenalty + 0.1, 2.0), 1);

    [RelayCommand]
    private void DecreaseFrequencyPenalty() => FrequencyPenalty = Math.Round(Math.Max(FrequencyPenalty - 0.1, -2.0), 1);

    [RelayCommand]
    private void IncreasePresencePenalty() => PresencePenalty = Math.Round(Math.Min(PresencePenalty + 0.1, 2.0), 1);

    [RelayCommand]
    private void DecreasePresencePenalty() => PresencePenalty = Math.Round(Math.Max(PresencePenalty - 0.1, -2.0), 1);

    // ===== 恢复默认值 =====

    [RelayCommand]
    private void ResetNickname()
    {
        Nickname = AiSettings.DefaultNickname;
    }

    [RelayCommand]
    private void ResetUserName()
    {
        UserName = AiSettings.DefaultUserName;
    }

    [RelayCommand]
    private void ResetSystemPrompt()
    {
        SystemPrompt = DefaultPrompts.PersonalityPrompt;
    }

    [RelayCommand]
    private void ResetMaxTokens()
    {
        MaxTokens = AiSettings.DefaultMaxTokens;
    }

    [RelayCommand]
    private void ResetContextWindowTokens()
    {
        ContextWindowTokens = AiSettings.DefaultContextWindowTokens;
    }

    [RelayCommand]
    private void ResetContextRecentTurns()
    {
        ContextRecentTurns = AiSettings.DefaultContextRecentTurns;
    }

    [RelayCommand]
    private void ResetTemperature()
    {
        Temperature = AiSettings.DefaultTemperature;
        TemperatureText = AiSettings.DefaultTemperature.ToString("0.0", CultureInfo.InvariantCulture);
    }

    [RelayCommand]
    private void ResetTopP()
    {
        TopP = AiSettings.DefaultTopP;
        TopPText = FormatValue(TopP);
    }

    [RelayCommand]
    private void ResetFrequencyPenalty()
    {
        FrequencyPenalty = AiSettings.DefaultFrequencyPenalty;
        FrequencyPenaltyText = FormatValue(FrequencyPenalty);
    }

    [RelayCommand]
    private void ResetPresencePenalty()
    {
        PresencePenalty = AiSettings.DefaultPresencePenalty;
        PresencePenaltyText = FormatValue(PresencePenalty);
    }

    private string BuildBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(BaseUrl))
            return BaseUrl.Trim();

        var preset = ProviderSetting.SelectedOption is null
            ? null
            : AiProviderCatalog.Find(ProviderSetting.SelectedOption.Value);
        return preset?.BaseUrl ?? string.Empty;
    }
}

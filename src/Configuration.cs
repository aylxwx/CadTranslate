using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CadTranslate;

public sealed class AppSettings
{
    public ProviderSettings Provider { get; init; } = new();
    public TranslationSettings Translation { get; init; } = new();
    public LayoutSettings Layout { get; init; } = new();
    public PrivacySettings Privacy { get; init; } = new();
    public string GlossaryPath { get; init; } = string.Empty;

    public static string AppDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CadTranslate");

    public static string SettingsPath => Path.Combine(AppDirectory, "settings.json");

    public string ResolveGlossaryPath()
    {
        if (string.IsNullOrWhiteSpace(GlossaryPath))
        {
            return Path.Combine(AppDirectory, "glossary.json");
        }

        var expanded = Environment.ExpandEnvironmentVariables(GlossaryPath.Trim());
        return string.IsNullOrWhiteSpace(expanded)
            ? Path.Combine(AppDirectory, "glossary.json")
            : expanded;
    }

    public static AppSettings Load()
    {
        Directory.CreateDirectory(AppDirectory);
        if (!File.Exists(SettingsPath))
        {
            var defaults = CreateDefault();
            Save(defaults);
            return defaults;
        }

        try
        {
            var raw = AtomicFileStore.ReadAllTextWithRetry(SettingsPath);
            var loaded = JsonSerializer.Deserialize<AppSettings>(raw, JsonOptions);
            return loaded ?? CreateDefault();
        }
        catch (IOException)
        {
            // 瞬态文件锁不备份、不覆写用户 settings.json
            return CreateDefault();
        }
        catch (UnauthorizedAccessException)
        {
            return CreateDefault();
        }
        catch (Exception)
        {
            try
            {
                var backup = Path.Combine(AppDirectory, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
                File.Copy(SettingsPath, backup, true);
            }
            catch
            {
                // Ignore backup failure on corrupt settings.
            }

            var defaults = CreateDefault();
            Save(defaults);
            return defaults;
        }
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDirectory);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        AtomicFileStore.WriteAllTextAtomic(SettingsPath, json, new UTF8Encoding(false));
    }

    /// <summary>
    /// 复制一份设置并只修改语言方向（及可选的输出模式）。
    /// 通过 JSON 节点深拷贝实现，以后新增任何设置项都会被自动保留，不会因手工逐字段复制而遗漏。
    /// </summary>
    public static AppSettings WithLanguagePair(AppSettings current, string sourceLanguage, string targetLanguage, string? outputMode = null)
    {
        var root = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        var provider = root[nameof(Provider)]!.AsObject();
        provider[nameof(ProviderSettings.SourceLanguage)] = sourceLanguage;
        provider[nameof(ProviderSettings.TargetLanguage)] = targetLanguage;
        if (outputMode is not null)
        {
            root[nameof(Translation)]!.AsObject()[nameof(TranslationSettings.OutputMode)] = TranslationOutputModes.Normalize(outputMode);
        }

        return root.Deserialize<AppSettings>(JsonOptions) ?? current;
    }

    /// <summary>
    /// 复制一份设置并只更新图纸标准（国标 GB / 美标 US / 欧标 EU）与可选的美标全大写偏好，其余所有配置自动保留。
    /// </summary>
    public static AppSettings WithDrawingStandard(
        AppSettings current,
        string drawingStandard,
        bool? usUppercaseStyle = null)
    {
        var root = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        var translation = root[nameof(Translation)]!.AsObject();
        translation[nameof(TranslationSettings.DrawingStandard)] = DrawingStandards.Normalize(drawingStandard);
        if (usUppercaseStyle.HasValue)
        {
            translation[nameof(TranslationSettings.UsUppercaseStyle)] = usUppercaseStyle.Value;
        }
        return root.Deserialize<AppSettings>(JsonOptions) ?? current;
    }

    /// <summary>
    /// 复制一份设置并只更新译文字高调节参数（防重叠自适应 / 缩放比例 / 文字高度三选一），其余所有配置自动保留。
    /// </summary>
    public static AppSettings WithTextStyleAdjust(
        AppSettings current,
        string heightMode,
        double heightScale,
        double fixedHeight)
    {
        var normalizedMode = TextHeightModes.Normalize(heightMode);
        var root = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        var layout = root[nameof(Layout)]!.AsObject();
        layout[nameof(LayoutSettings.TranslatedHeightMode)] = normalizedMode;
        layout[nameof(LayoutSettings.TranslatedHeightScale)] = TextStyleAdjustCalculator.ClampHeightScale(heightScale);
        layout[nameof(LayoutSettings.TranslatedFixedHeight)] = TextStyleAdjustCalculator.ClampFixedHeight(fixedHeight);
        if (normalizedMode == TextHeightModes.AutoFit)
        {
            layout[nameof(LayoutSettings.EnableNormalTextAutoFit)] = true;
        }
        return root.Deserialize<AppSettings>(JsonOptions) ?? current;
    }

    /// <summary>
    /// 复制一份设置并切换服务协议类型（在线大模型 / 自定义 REST / 纯本地离线 [灰度]），其余配置完整保留。
    /// </summary>
    public static AppSettings WithProviderType(AppSettings current, string providerType)
    {
        var root = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        root[nameof(Provider)]!.AsObject()[nameof(ProviderSettings.Type)] = ProviderTypes.Normalize(providerType);
        return root.Deserialize<AppSettings>(JsonOptions) ?? current;
    }

    public static AppSettings CreateDefault() => new()
    {
        Provider = new ProviderSettings
        {
            Type = "openai-compatible",
            Endpoint = "https://api.openai.com/v1/chat/completions",
            Model = "gpt-4o-mini"
        },
        GlossaryPath = Path.Combine(AppDirectory, "glossary.json")
    };

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
}

public sealed class ProviderSettings
{
    // openai-compatible：/v1/chat/completions 兼容接口；rest：自定义翻译中转接口；local-offline：非AI词库翻译 [灰度]。
    public string Type { get; init; } = "openai-compatible";
    // 记录最近一次使用的 AI 协议类型（openai-compatible / rest），便于从非AI模式切回时不丢失原协议
    public string LastAiProviderType { get; init; } = "openai-compatible";
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = "";
    public string ApiKeyEnvironmentVariable { get; init; } = "CAD_TRANSLATE_API_KEY";
    public string SourceLanguage { get; init; } = "zh";
    public string TargetLanguage { get; init; } = "en";
    public int TimeoutSeconds { get; init; } = 120;
    public double Temperature { get; init; } = 0;
}

public sealed class TranslationSettings
{
    public int BatchSize { get; init; } = 12;
    public int MaxRetries { get; init; } = 3;
    public int RetryBaseDelayMs { get; init; } = 500;
    // 仅限制网络请求并发数；CAD 数据库写回始终在主线程串行执行。
    public int MaxConcurrentRequests { get; init; } = 4;
    public bool UseGlossaryConstraints { get; init; } = true;
    // prompt-hints（推荐，按命中词条注入提示词）| placeholder-lock（占位符硬锁定）| off
    public string GlossaryMode { get; init; } = GlossaryConstraintModes.PromptHints;
    // 词条完全命中内置/自定义专业词库时（如“办公室”“卫生间”）0ms 本地直译，跳过网络请求。
    public bool UseExactGlossaryFastPath { get; init; } = true;
    // 跨图纸项目级持久翻译记忆库（TM）：相同词句跨图纸 0ms 离线秒出且人工校对结果永久优先。
    public bool UseTranslationMemory { get; init; } = true;
    // 普通文字模式下自动将紧邻的多行断句或拆碎单行文字合并为一个整体语义理解，并转为定宽 MText 防溢出。
    public bool MergeBrokenLinesInNormalMode { get; init; } = true;
    // general | architecture | structure | hvac | plumbing | electrical | site
    public string Discipline { get; init; } = EngineeringDisciplines.General;
    // gb（国标/国际通用）| us（美标 AIA/NCS）| eu（欧标 Eurocode/BS/ISO）
    public string DrawingStandard { get; init; } = DrawingStandards.Gb;
    // 美标英文输出是否遵循 AIA/NCS 传统全大写（ALL CAPS），自动保护 mm/kPa/MPa 等单位大小写
    public bool UsUppercaseStyle { get; init; } = true;
    // replace | bilingual-newline | bilingual-inline | bilingual-layer
    public string OutputMode { get; init; } = TranslationOutputModes.Replace;
    // 自动跳过不含源语言文字的工程编号、尺寸、标高、配筋代号等
    public bool SkipNonTranslatableCodes { get; init; } = true;
    public bool IncludeMLeaders { get; init; } = true;
    public bool IncludeBlockAttributes { get; init; } = true;
    // 免炸块穿透翻译图块定义（BlockTableRecord）内部的普通静态文字（自动跳过外部参照 Xref 与匿名块）
    public bool PenetrateBlockDefinitions { get; init; } = true;
    // 安全局部克隆图块模式：当穿透块定义时若检测到同一块存在未被选中的其他实例，自动克隆派生块定义仅替换所选实例，杜绝误改全图未选图块
    public bool ClonePenetratedBlocksLocally { get; init; } = false;
    public bool IncludeDimensions { get; init; } = true;
    // 图签/专有标识保护关键词白名单（逗号或分号分隔，命中则跳过不翻译，如企业英文简称、固定项目代号）
    public string ProtectedKeywords { get; init; } = "";
    // 纯本地离线模式 [灰度] 遇到词库未完整覆盖的长句时的降级策略：skip-safe（默认安全跳过保原）| preview-draft（草稿弹校对窗）
    public string OfflineUnmatchedPolicy { get; init; } = OfflineUnmatchedPolicies.SkipSafe;
    public bool ShowProgressWindow { get; init; } = true;
    public bool PreviewBeforeApply { get; init; } = false;
}

public sealed class LayoutSettings
{
    // 普通文字翻译后若英文超出原图面宽度，自动压缩单行宽度因子/字号或对长多行设宽防重叠。
    public bool EnableNormalTextAutoFit { get; init; } = true;
    // 启用线框“假表格”（LINE/LWPOLYLINE 围合格子）单元格净宽自动感知，防止文字撞穿表格竖线。
    public bool DetectPseudoTableCells { get; init; } = true;
    // 双语分图层模式下译文专层的 ACI 颜色索引（0 = 继承原图层颜色；1-255 = 指定颜色，如 3 绿色 / 4 青色）
    public int BilingualTranslatedLayerColorIndex { get; init; } = 0;
    // 双语分图层模式下译文实体是否沿法向向下微偏移 1.15 倍字高，避免双语同显时同坐标叠字
    public bool OffsetTranslatedLayerVertically { get; init; } = true;
    // 译文字高调节模式（三选一）："autofit"（防重叠自适应，默认）| "scale"（缩放比例，锁定字高）| "fixed"（文字高度，锁定字高）
    public string TranslatedHeightMode { get; init; } = TextHeightModes.AutoFit;
    // 缩放比例倍数（scale 模式生效，范围 0.1–2.5，默认 1 = 锁定原字高）
    public double TranslatedHeightScale { get; init; } = 1.0;
    // 文字高度（fixed 模式生效，范围 0–999，默认 0 = 锁定原字高）
    public double TranslatedFixedHeight { get; init; } = 0.0;
    public double MTextMinimumScale { get; init; } = 0.72;
    public double DbTextMinimumScale { get; init; } = 0.65;
    public double DbTextMinimumWidthFactorScale { get; init; } = 0.68;
    public bool EnableCollisionDetection { get; init; } = true;
    public bool RequirePreviewForLayoutChanges { get; init; } = false;
    public double TableMinimumTextScale { get; init; } = 0.65;
    public bool TableAllowExpansion { get; init; } = true;
    public double TableMaxColumnExpansionRatio { get; init; } = 1.35;
    public double TableMaxRowExpansionRatio { get; init; } = 2.00;
}

public sealed class PrivacySettings
{
    public bool AllowOnlineTranslation { get; init; } = false;
    public bool StoreTextContentInLog { get; init; } = false;
}

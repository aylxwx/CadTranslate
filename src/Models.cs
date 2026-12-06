namespace CadTranslate;

public enum TranslationItemStatus
{
    Pending,
    Success,
    Failed,
    Skipped,
    Edited,
    Applied
}

public enum TranslationMode
{
    NormalText,
    DesignNote
}

public static class LanguagePairs
{
    public static readonly (string Source, string Target, string ShortLabel, string FullLabel)[] Presets =
    {
        ("zh", "en", "中 → 英", "中文 → 英文 (zh → en)"),
        ("en", "zh", "英 → 中", "英文 → 中文 (en → zh)"),
        ("zh", "ru", "中 → 俄", "中文 → 俄文 (zh → ru)"),
        ("ru", "zh", "俄 → 中", "俄文 → 中文 (ru → zh)"),
        ("en", "ru", "英 → 俄", "英文 → 俄文 (en → ru)"),
        ("ru", "en", "俄 → 英", "俄文 → 英文 (ru → en)")
    };

    public static string ShortName(string? code) => (code ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "zh" => "中",
        "en" => "英",
        "ru" => "俄",
        _ => (code ?? "?").Trim().ToUpperInvariant()
    };

    public static string FullName(string? code) => (code ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "zh" => "中文",
        "en" => "英文",
        "ru" => "俄文",
        _ => (code ?? "?").Trim().ToUpperInvariant()
    };

    public static string FormatShort(string? source, string? target) =>
        $"{ShortName(source)} → {ShortName(target)}";

    public static string FormatFull(string? source, string? target) =>
        $"{FullName(source)} → {FullName(target)}";
}

public static class GlossaryConstraintModes
{
    public const string PromptHints = "prompt-hints";
    public const string PlaceholderLock = "placeholder-lock";
    public const string Off = "off";

    public static string Normalize(string? value, bool legacyUseGlossaryConstraints)
    {
        if (!legacyUseGlossaryConstraints)
        {
            return Off;
        }

        if (string.Equals(value, PlaceholderLock, StringComparison.OrdinalIgnoreCase))
        {
            return PlaceholderLock;
        }

        if (string.Equals(value, Off, StringComparison.OrdinalIgnoreCase))
        {
            return Off;
        }

        return PromptHints;
    }
}

public static class TranslationOutputModes
{
    public const string Replace = "replace";
    public const string BilingualNewLine = "bilingual-newline";
    public const string BilingualInline = "bilingual-inline";
    public const string BilingualSeparateLayer = "bilingual-layer";

    public static string Normalize(string? value)
    {
        if (string.Equals(value, BilingualNewLine, StringComparison.OrdinalIgnoreCase))
        {
            return BilingualNewLine;
        }

        if (string.Equals(value, BilingualInline, StringComparison.OrdinalIgnoreCase))
        {
            return BilingualInline;
        }

        if (string.Equals(value, BilingualSeparateLayer, StringComparison.OrdinalIgnoreCase))
        {
            return BilingualSeparateLayer;
        }

        return Replace;
    }

    public static string GetDisplayName(string? value) => Normalize(value) switch
    {
        BilingualNewLine => "双语换行",
        BilingualInline => "双语同行",
        BilingualSeparateLayer => "双语分图层",
        _ => "替换原文"
    };
}

public static class BilingualLayerViewModes
{
    public const string Both = "both";
    public const string TranslatedOnly = "translated-only";
    public const string SourceOnly = "source-only";
}

public static class TextHeightModes
{
    public const string AutoFit = "autofit";
    public const string Scale = "scale";
    public const string Fixed = "fixed";

    public static string Normalize(string? value)
    {
        if (string.Equals(value, Scale, StringComparison.OrdinalIgnoreCase)) return Scale;
        if (string.Equals(value, Fixed, StringComparison.OrdinalIgnoreCase)) return Fixed;
        return AutoFit;
    }

    public static string GetDisplayName(string? value) => Normalize(value) switch
    {
        Scale => "缩放比例",
        Fixed => "文字高度",
        _ => "防重叠自适应"
    };
}

public static class DrawingStandards
{
    public const string Gb = "gb";
    public const string Us = "us";
    public const string Eu = "eu";

    public static readonly (string Code, string BadgeCode, string ShortName, string DisplayName, string Description)[] All =
    {
        (Gb, "GB", "国标 GB", "国标（GB / 国际通用）",
            "遵循中国国家工程制图标准（GB/T 50001）；中译英输出简洁国际通用英文，英译中输出规范国标中文。"),
        (Us, "US", "美标 US", "美标（US / AIA-NCS）",
            "遵循美国 AIA / NCS / IBC / ACI / ASHRAE 规范；美式拼写、全大写制图习惯与 NCS 简写（VIF/UNO/AFF/OC/GWB/CMU 等），1F=首层。"),
        (Eu, "EU", "欧标 EU", "欧标（EU / Eurocode-BS-ISO）",
            "遵循欧洲 Eurocode / ISO 128 / BS 1192 规范；英式拼写、BS/ISO 简写（FFL/SSL/UON/DPC/C/C/DB 等），GF=首层、1F=二层。")
    };

    public static string Normalize(string? value)
    {
        if (string.Equals(value, Us, StringComparison.OrdinalIgnoreCase)) return Us;
        if (string.Equals(value, Eu, StringComparison.OrdinalIgnoreCase)) return Eu;
        return Gb;
    }

    public static string GetBadgeCode(string? value) => Normalize(value) switch
    {
        Us => "US",
        Eu => "EU",
        _ => "GB"
    };

    public static string GetShortName(string? value) => Normalize(value) switch
    {
        Us => "美标 US",
        Eu => "欧标 EU",
        _ => "国标 GB"
    };

    public static string GetDisplayName(string? value)
    {
        var normalized = Normalize(value);
        return All.First(x => x.Code == normalized).DisplayName;
    }

    public static string GetDescription(string? value)
    {
        var normalized = Normalize(value);
        return All.First(x => x.Code == normalized).Description;
    }
}

public static class EngineeringDisciplines
{
    public const string General = "general";
    public const string Architecture = "architecture";
    public const string Structure = "structure";
    public const string Hvac = "hvac";
    public const string Plumbing = "plumbing";
    public const string Electrical = "electrical";
    public const string Site = "site";

    public static readonly (string Code, string DisplayName, string PromptLabel, string[] CategoryKeywords)[] All =
    {
        (General, "综合建筑工程（自动）", "general architectural, structural, MEP, fire-protection, and site engineering", Array.Empty<string>()),
        (Architecture, "建筑专业", "architectural design, building envelope, doors/windows, finishes, and life-safety plans", new[] { "建筑" }),
        (Structure, "结构专业", "structural engineering, reinforced concrete, steel structures, foundations, and seismic detailing", new[] { "结构" }),
        (Hvac, "暖通空调（HVAC）", "HVAC, ventilation, smoke exhaust, heating, cooling, and ductwork design", new[] { "暖通" }),
        (Plumbing, "给排水与消防", "water supply, drainage, plumbing, sprinkler, and fire-fighting systems", new[] { "给排水", "消防" }),
        (Electrical, "电气与智能化", "electrical power distribution, lighting, grounding, ELV, and fire-alarm systems", new[] { "电气" }),
        (Site, "总图与景观市政", "site planning, grading, roads, outdoor utilities, and landscape design", new[] { "总图", "图面" })
    };

    public static string Normalize(string? code)
    {
        foreach (var item in All)
        {
            if (string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase))
            {
                return item.Code;
            }
        }
        return General;
    }

    public static string GetDisplayName(string? code)
    {
        var normalized = Normalize(code);
        return All.First(x => x.Code == normalized).DisplayName;
    }

    public static string GetPromptLabel(string? code)
    {
        var normalized = Normalize(code);
        return All.First(x => x.Code == normalized).PromptLabel;
    }

    public static string[] GetCategoryKeywords(string? code)
    {
        var normalized = Normalize(code);
        return All.First(x => x.Code == normalized).CategoryKeywords;
    }
}

public sealed record GlossaryTerm(
    string Source,
    string Target,
    int Priority = 100,
    bool Enabled = true,
    string Id = "",
    string CategoryId = "");

public sealed class GlossaryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string BuiltinVersion { get; set; } = "";
    public List<GlossaryCategory> Categories { get; set; } = new();
    public List<GlossaryEntry> Terms { get; set; } = new();
}

public sealed class GlossaryCategory
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string? ParentId { get; set; }
    public string Name { get; set; } = "未分类";
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
    public bool IsBuiltIn { get; set; }
}

public sealed class GlossaryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string CategoryId { get; set; } = "";
    public string Zh { get; set; } = "";
    public string En { get; set; } = "";
    public string EnUs { get; set; } = "";
    public string EnEu { get; set; } = "";
    public string Ru { get; set; } = "";
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }
}

public sealed record TextSpatialInfo(
    string Handle,
    string ObjectType,
    string SourceContent,
    string ProtectedText,
    string Layer,
    string TextStyle,
    bool IsMText,
    double X,
    double Y,
    double TextHeight,
    double Rotation,
    double LayoutWidth = 0,
    double WidthFactor = 1,
    double MeasuredWidth = 0,
    double MeasuredHeight = 0,
    bool HasBounds = false,
    double MinU = 0,
    double MaxU = 0,
    double MinV = 0,
    double MaxV = 0,
    bool IsCentered = false,
    string OwnerKey = "",
    string CellKey = "");

public static class ProviderTypes
{
    public const string OpenAiCompatible = "openai-compatible";
    public const string Rest = "rest";
    public const string LocalOffline = "local-offline";

    public static string Normalize(string? value)
    {
        if (string.Equals(value, LocalOffline, StringComparison.OrdinalIgnoreCase))
        {
            return LocalOffline;
        }
        if (string.Equals(value, Rest, StringComparison.OrdinalIgnoreCase))
        {
            return Rest;
        }
        return OpenAiCompatible;
    }

    public static bool IsLocalOffline(string? value) =>
        string.Equals(Normalize(value), LocalOffline, StringComparison.OrdinalIgnoreCase);

    public static string GetDisplayName(string? value) => Normalize(value) switch
    {
        LocalOffline => "非AI翻译 [灰度]（仅词库与工程短语，不支持长句）",
        Rest => "自定义 REST 中转接口",
        _ => "OpenAI Compatible"
    };
}

public static class OfflineUnmatchedPolicies
{
    public const string SkipSafe = "skip-safe";
    public const string PreviewDraft = "preview-draft";

    public static string Normalize(string? value) =>
        string.Equals(value, PreviewDraft, StringComparison.OrdinalIgnoreCase)
            ? PreviewDraft
            : SkipSafe;

    public static string GetDisplayName(string? value) => Normalize(value) switch
    {
        PreviewDraft => "草稿校对（短语部分命中时进校对窗人工微调，长句仍自动跳过）",
        _ => "安全跳过（默认：仅写回完整命中项，长句与未覆盖词保持原文不动）"
    };
}

public sealed record TranslationRequestItem(
    string Id,
    string Text,
    string? ParagraphContext = null,
    string? Layer = null,
    string? EntityType = null,
    IReadOnlyDictionary<string, string>? GlossaryHints = null);

public sealed record TranslationResultItem(
    string Id,
    string? TranslatedText,
    bool Success,
    string? ErrorCode = null,
    string? ErrorMessage = null);

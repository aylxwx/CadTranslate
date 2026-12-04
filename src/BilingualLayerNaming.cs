using System.Text;

namespace CadTranslate;

/// <summary>
/// 双语独立图层命名与分类规则（零 AutoCAD 依赖，支持单元测试）：
/// - 将原图层剥离已有的 _SRC / _EN / _ZH / _RU 后缀得到干净基准图层名，保证反复执行幂等（绝不产生 NOTE_SRC_SRC）；
/// - 自动清洗 AutoCAD 图层名禁用字符（&lt; &gt; / \ " : ; ? * | = `）。
/// </summary>
public static class BilingualLayerNaming
{
    public const string SourceSuffix = "_SRC";

    private static readonly string[] KnownSuffixes =
    {
        "_SRC", "_EN", "_ZH", "_RU"
    };

    private static readonly char[] InvalidLayerChars =
    {
        '<', '>', '/', '\\', '"', ':', ';', '?', '*', '|', '=', '`'
    };

    public static string StripManagedSuffix(string? layerName)
    {
        var raw = string.IsNullOrWhiteSpace(layerName) ? "0" : layerName!.Trim();
        foreach (var suffix in KnownSuffixes)
        {
            if (raw.Length > suffix.Length && raw.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return raw.Substring(0, raw.Length - suffix.Length);
            }
        }
        return raw;
    }

    public static (string SourceLayer, string TranslatedLayer) BuildLayerPair(string? originalLayer, string targetLanguage)
    {
        var baseLayer = SanitizeLayerBase(StripManagedSuffix(originalLayer));
        var langCode = (targetLanguage ?? "en").Trim().ToUpperInvariant() switch
        {
            "ZH" => "ZH",
            "RU" => "RU",
            _ => "EN"
        };

        return ($"{baseLayer}{SourceSuffix}", $"{baseLayer}_{langCode}");
    }

    public static bool IsSourceTextLayer(string? layerName) =>
        !string.IsNullOrWhiteSpace(layerName) &&
        layerName!.Trim().EndsWith(SourceSuffix, StringComparison.OrdinalIgnoreCase);

    public static bool IsTranslatedTextLayer(string? layerName)
    {
        if (string.IsNullOrWhiteSpace(layerName)) return false;
        var trimmed = layerName!.Trim();
        return trimmed.EndsWith("_EN", StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith("_ZH", StringComparison.OrdinalIgnoreCase) ||
               trimmed.EndsWith("_RU", StringComparison.OrdinalIgnoreCase);
    }

    public static string SanitizeLayerBase(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "CADTRANS";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (ch < 0x20 || Array.IndexOf(InvalidLayerChars, ch) >= 0)
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim();
        if (cleaned.Length == 0) return "CADTRANS";
        // AutoCAD 图层名最长 255 字符，预留后缀空间
        return cleaned.Length > 240 ? cleaned.Substring(0, 240) : cleaned;
    }
}

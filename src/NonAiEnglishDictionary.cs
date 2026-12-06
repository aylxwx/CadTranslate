using System.IO.Compression;
using System.Text;

namespace CadTranslate;

/// <summary>
/// 专为「非AI翻译 [灰度]」独立隔离的综合英文词库（仅支持中↔英，绝不写入或污染专业词库 glossary.default.json）：
/// - 内置嵌入 GZip 资源 CadTranslate.nonai.english.tsv.gz（基于 MIT 开源协议 skywind3000/ECDICT 清洗精选 + 高频工程设施词，共 45,000+ 条）；
/// - 同步支持可选外部扩展文件 %AppData%\CadTranslate\nonai-english-dict.tsv；
/// - 在「非AI翻译」中优先级严格低于 1.持久记忆库 与 2.原专业工程词库（6,189 条），仅用于兜底通用英文词汇（含复数/词尾自动还原）。
/// </summary>
public sealed class NonAiEnglishDictionary
{
    public const string EmbeddedResourceName = "CadTranslate.nonai.english.tsv.gz";

    private static readonly Lazy<NonAiEnglishDictionary> LazyInstance = new(LoadDefault);

    private readonly Dictionary<string, string> _enToZh;
    private readonly Dictionary<string, string> _zhToEn;
    private readonly List<GlossaryTerm> _zhToEnTerms;
    private readonly List<GlossaryTerm> _enToZhTerms;
    private readonly Lazy<GlossaryService.GlossaryMatcher> _zhToEnMatcher;
    private readonly Lazy<GlossaryService.GlossaryMatcher> _enToZhMatcher;

    public static NonAiEnglishDictionary Instance => LazyInstance.Value;

    public int EntryCount { get; }

    private NonAiEnglishDictionary(
        Dictionary<string, string> enToZh,
        Dictionary<string, string> zhToEn,
        int entryCount)
    {
        _enToZh = enToZh;
        _zhToEn = zhToEn;
        EntryCount = entryCount;

        _zhToEnTerms = zhToEn
            .Where(kv => kv.Key.Length >= 1 && !string.IsNullOrWhiteSpace(kv.Value))
            .Select((kv, idx) => new GlossaryTerm(kv.Key, kv.Value, Priority: 40, Enabled: true, Id: $"nonai-zh-{idx}", CategoryId: "nonai-en"))
            .ToList();

        _enToZhTerms = enToZh
            .Where(kv => kv.Key.Length >= 2 && !string.IsNullOrWhiteSpace(kv.Value))
            .Select((kv, idx) => new GlossaryTerm(kv.Key, kv.Value, Priority: 40, Enabled: true, Id: $"nonai-en-{idx}", CategoryId: "nonai-en"))
            .ToList();

        _zhToEnMatcher = new Lazy<GlossaryService.GlossaryMatcher>(() => new GlossaryService.GlossaryMatcher(_zhToEnTerms));
        _enToZhMatcher = new Lazy<GlossaryService.GlossaryMatcher>(() => new GlossaryService.GlossaryMatcher(_enToZhTerms));
    }

    public GlossaryService.GlossaryMatcher GetMatcher(string sourceLang, string targetLang)
    {
        if (string.Equals(sourceLang, "zh", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetLang, "en", StringComparison.OrdinalIgnoreCase))
        {
            return _zhToEnMatcher.Value;
        }

        if (string.Equals(sourceLang, "en", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetLang, "zh", StringComparison.OrdinalIgnoreCase))
        {
            return _enToZhMatcher.Value;
        }

        return new GlossaryService.GlossaryMatcher(Array.Empty<GlossaryTerm>());
    }

    public bool TryExactLookup(string text, string sourceLang, string targetLang, out string translated)
    {
        translated = string.Empty;
        var clean = (text ?? string.Empty).Trim();
        if (clean.Length == 0) return false;

        if (string.Equals(sourceLang, "zh", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetLang, "en", StringComparison.OrdinalIgnoreCase))
        {
            return _zhToEn.TryGetValue(clean, out translated!);
        }

        if (string.Equals(sourceLang, "en", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetLang, "zh", StringComparison.OrdinalIgnoreCase))
        {
            return TryLookupEnglishWordWithMorphology(clean, out translated);
        }

        return false;
    }

    /// <summary>
    /// 英文单词查表（含基础词形还原：复数 -s/-es/-ies、所有格 's、常见 -ed/-ing 形式）。
    /// </summary>
    public bool TryLookupEnglishWordWithMorphology(string word, out string zh)
    {
        zh = string.Empty;
        var clean = (word ?? string.Empty).Trim();
        if (clean.Length == 0) return false;

        if (_enToZh.TryGetValue(clean, out zh!))
        {
            return true;
        }

        // 去掉尾标点后必须先直接查表并保留规范化尾标点（避免 NOTES: 误切 -es 或 CAUTION: 丢失冒号！）
        var stem = clean.TrimEnd('.', ',', ';', ':', '：', '。');
        var tailPunct = stem.Length < clean.Length ? clean.Substring(stem.Length) : string.Empty;
        if (stem.Length > 0 && tailPunct.Length > 0 && _enToZh.TryGetValue(stem, out var stemZh))
        {
            zh = stemZh + tailPunct;
            return true;
        }

        if (stem.EndsWith("'s", StringComparison.OrdinalIgnoreCase) && stem.Length > 3)
        {
            var baseStem = stem.Substring(0, stem.Length - 2);
            if (_enToZh.TryGetValue(baseStem, out var hitZh)) { zh = hitZh + tailPunct; return true; }
        }

        if (stem.Length > 4 && stem.EndsWith("ies", StringComparison.OrdinalIgnoreCase))
        {
            if (_enToZh.TryGetValue(stem.Substring(0, stem.Length - 3) + "y", out var hitZh)) { zh = hitZh + tailPunct; return true; }
        }

        if (stem.Length > 4 &&
            (stem.EndsWith("ches", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("shes", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("xes", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("zes", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("ses", StringComparison.OrdinalIgnoreCase) ||
             stem.EndsWith("oes", StringComparison.OrdinalIgnoreCase)))
        {
            if (_enToZh.TryGetValue(stem.Substring(0, stem.Length - 2), out var hitZh)) { zh = hitZh + tailPunct; return true; }
        }

        if (stem.Length > 2 && stem.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !stem.EndsWith("ss", StringComparison.OrdinalIgnoreCase))
        {
            if (_enToZh.TryGetValue(stem.Substring(0, stem.Length - 1), out var hitZh)) { zh = hitZh + tailPunct; return true; }
        }

        if (stem.Length > 4 && stem.EndsWith("ed", StringComparison.OrdinalIgnoreCase))
        {
            if (_enToZh.TryGetValue(stem.Substring(0, stem.Length - 2), out zh!)) return true;
            if (_enToZh.TryGetValue(stem.Substring(0, stem.Length - 1), out zh!)) return true;
        }

        if (stem.Length > 5 && stem.EndsWith("ing", StringComparison.OrdinalIgnoreCase))
        {
            var baseNoIng = stem.Substring(0, stem.Length - 3);
            if (_enToZh.TryGetValue(baseNoIng, out zh!)) return true;
            if (_enToZh.TryGetValue(baseNoIng + "e", out zh!)) return true;
        }

        return false;
    }

    private static NonAiEnglishDictionary LoadDefault()
    {
        var enToZh = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var zhToEn = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = 0;

        // 1. 先加载程序集内置独立英文大词库 GZip 资源（仅在使用非AI翻译时按需懒加载）
        try
        {
            using var stream = typeof(NonAiEnglishDictionary).Assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (stream is not null)
            {
                using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                using var reader = new StreamReader(gzip, Encoding.UTF8);
                count += ParseTsvStream(reader, enToZh, zhToEn);
            }
        }
        catch
        {
            // Ignore resource read failure and fall back to disk if available.
        }

        // 2. 支持用户可选放置外部扩展词表 %AppData%\CadTranslate\nonai-english-dict.tsv（不污染专业词库）
        try
        {
            var customPath = Path.Combine(AppSettings.AppDirectory, "nonai-english-dict.tsv");
            if (File.Exists(customPath))
            {
                using var reader = new StreamReader(customPath, Encoding.UTF8);
                count += ParseTsvStream(reader, enToZh, zhToEn);
            }
        }
        catch
        {
            // Ignore optional custom dictionary errors.
        }

        return new NonAiEnglishDictionary(enToZh, zhToEn, count);
    }

    private static int ParseTsvStream(
        TextReader reader,
        Dictionary<string, string> enToZh,
        Dictionary<string, string> zhToEn)
    {
        var loaded = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var tab = trimmed.IndexOf('\t');
            if (tab <= 0 || tab >= trimmed.Length - 1)
            {
                continue;
            }

            var en = trimmed.Substring(0, tab).Trim();
            var zhRaw = trimmed.Substring(tab + 1).Trim();
            if (en.Length == 0 || zhRaw.Length == 0)
            {
                continue;
            }

            var zhVariants = zhRaw.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (zhVariants.Length == 0) continue;

            var primaryZh = zhVariants[0].Trim();
            if (primaryZh.Length == 0) continue;

            if (!enToZh.ContainsKey(en))
            {
                enToZh[en] = primaryZh;
            }

            // 双向中->英索引：将全部干净中文释义反向映射到最高频英文词
            foreach (var variant in zhVariants)
            {
                var z = variant.Trim();
                if (z.Length > 0 && !zhToEn.ContainsKey(z))
                {
                    zhToEn[z] = en;
                }
            }
            loaded++;
        }

        return loaded;
    }
}

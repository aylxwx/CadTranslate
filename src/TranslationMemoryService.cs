using System.Text;
using System.Text.Json;

namespace CadTranslate;

public sealed class TranslationMemoryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<TranslationMemoryEntry> Entries { get; set; } = new();
}

public sealed class TranslationMemoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceLanguage { get; set; } = "zh";
    public string TargetLanguage { get; set; } = "en";
    public string DrawingStandard { get; set; } = DrawingStandards.Gb;
    public string Discipline { get; set; } = EngineeringDisciplines.General;
    public string SourceText { get; set; } = "";
    public string TranslatedText { get; set; } = "";
    public bool IsVerified { get; set; }
    public int HitCount { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>
/// 跨图纸项目级持久翻译记忆库服务（Translation Memory，零 AutoCAD 依赖）：
/// - 按 源语言 + 目标语言 + 图纸标准(GB/US/EU) + 规范化原文 精确索引；
/// - 人工校对/回填 Excel/历史修订的结果标记 IsVerified = true，永久优先且不被普通 AI 结果覆盖；
/// - 采用文件时间戳缓存与 .tmp 原子落盘，支持多人团队 JSON 导入导出合并。
/// </summary>
public sealed class TranslationMemoryService
{
    public static readonly TranslationMemoryService Default = new(
        Path.Combine(AppSettings.AppDirectory, "translation-memory.json"),
        maxEntries: 20000);

    private readonly string _filePath;
    private readonly int _maxEntries;
    private readonly object _sync = new();

    private (DateTime LastWriteUtc, long Length) _cachedStamp;
    private Dictionary<string, TranslationMemoryEntry>? _lookup;
    private List<TranslationMemoryEntry>? _entries;
    private bool _loadFailed;

    public TranslationMemoryService(string filePath, int maxEntries = 20000)
    {
        _filePath = filePath;
        _maxEntries = Math.Max(50, maxEntries);
    }

    public string FilePath => _filePath;

    public static bool IsSafePlainSegment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return !RuntimeCompatibility.Contains(text!, "[[CAD_FMT_", StringComparison.Ordinal) &&
               !RuntimeCompatibility.Contains(text!, "[[T", StringComparison.Ordinal) &&
               !RuntimeCompatibility.Contains(text!, "[[G", StringComparison.Ordinal);
    }

    public static string BuildLookupKey(string sourceText, string sourceLang, string targetLang, string? drawingStandard)
    {
        var normalizedText = NormalizeTextForKey(sourceText);
        var src = (sourceLang ?? "zh").Trim().ToLowerInvariant();
        var dst = (targetLang ?? "en").Trim().ToLowerInvariant();
        var std = DrawingStandards.Normalize(drawingStandard);
        return $"{src}|{dst}|{std}|{normalizedText}";
    }

    private static string NormalizeTextForKey(string text)
    {
        var trimmed = (text ?? string.Empty).Trim().Replace("\r\n", "\n");
        var sb = new StringBuilder(trimmed.Length);
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (ch == ' ' || ch == '\t')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
        }
        return sb.ToString();
    }

    public bool TryLookup(
        string sourceText,
        string sourceLang,
        string targetLang,
        string? drawingStandard,
        out string translatedText,
        out bool isVerified)
    {
        translatedText = string.Empty;
        isVerified = false;
        if (!IsSafePlainSegment(sourceText))
        {
            return false;
        }

        var key = BuildLookupKey(sourceText, sourceLang, targetLang, drawingStandard);
        lock (_sync)
        {
            EnsureLoadedNoLock();
            if (_lookup is null || !_lookup.TryGetValue(key, out var entry) || string.IsNullOrWhiteSpace(entry.TranslatedText))
            {
                return false;
            }

            entry.HitCount++;
            isVerified = entry.IsVerified;

            var leadingLen = sourceText.Length - sourceText.TrimStart().Length;
            var trailingLen = sourceText.Length - sourceText.TrimEnd().Length;
            var leading = leadingLen > 0 ? sourceText.Substring(0, leadingLen) : string.Empty;
            var trailing = trailingLen > 0 ? sourceText.Substring(sourceText.Length - trailingLen) : string.Empty;
            translatedText = leading + entry.TranslatedText.Trim() + trailing;
            return true;
        }
    }

    public void RecordBatch(
        IEnumerable<(string SourceText, string TranslatedText)> pairs,
        string sourceLang,
        string targetLang,
        string? drawingStandard,
        string? discipline = null,
        bool isVerified = false,
        string? projectTag = null)
    {
        _ = projectTag;
        var src = (sourceLang ?? "zh").Trim().ToLowerInvariant();
        var dst = (targetLang ?? "en").Trim().ToLowerInvariant();
        var std = DrawingStandards.Normalize(drawingStandard);
        var disc = EngineeringDisciplines.Normalize(discipline);
        var now = DateTimeOffset.Now;

        lock (_sync)
        {
            EnsureLoadedNoLock();
            var changed = false;

            foreach (var (rawSource, rawTarget) in pairs)
            {
                if (!IsSafePlainSegment(rawSource) || !IsSafePlainSegment(rawTarget))
                {
                    continue;
                }

                var cleanSrc = rawSource.Trim();
                var cleanDst = rawTarget.Trim();
                if (cleanSrc.Length == 0 || cleanDst.Length == 0 ||
                    string.Equals(cleanSrc, cleanDst, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var key = BuildLookupKey(cleanSrc, src, dst, std);
                if (_lookup!.TryGetValue(key, out var existing))
                {
                    // 人工确认过的译文绝不被普通 AI 自动译文覆盖
                    if (existing.IsVerified && !isVerified)
                    {
                        continue;
                    }

                    if (!string.Equals(existing.TranslatedText, cleanDst, StringComparison.Ordinal) ||
                        existing.IsVerified != (existing.IsVerified || isVerified))
                    {
                        existing.TranslatedText = cleanDst;
                        existing.IsVerified = existing.IsVerified || isVerified;
                        existing.Discipline = disc;
                        existing.UpdatedAt = now;
                        changed = true;
                    }
                }
                else
                {
                    var created = new TranslationMemoryEntry
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        SourceLanguage = src,
                        TargetLanguage = dst,
                        DrawingStandard = std,
                        Discipline = disc,
                        SourceText = cleanSrc,
                        TranslatedText = cleanDst,
                        IsVerified = isVerified,
                        HitCount = 0,
                        UpdatedAt = now
                    };
                    _entries!.Add(created);
                    _lookup[key] = created;
                    changed = true;
                }
            }

            if (changed)
            {
                TrimCapacityNoLock();
                SaveNoLock();
            }
        }
    }

    public List<TranslationMemoryEntry> LoadAllSnapshot()
    {
        lock (_sync)
        {
            EnsureLoadedNoLock();
            return _entries!
                .Select(CloneEntry)
                .OrderByDescending(x => x.IsVerified)
                .ThenByDescending(x => x.UpdatedAt)
                .ToList();
        }
    }

    public void SaveAllFromEditor(IReadOnlyList<TranslationMemoryEntry> editedEntries)
    {
        lock (_sync)
        {
            _entries = new List<TranslationMemoryEntry>(editedEntries.Count);
            _lookup = new Dictionary<string, TranslationMemoryEntry>(StringComparer.Ordinal);
            foreach (var item in editedEntries)
            {
                if (string.IsNullOrWhiteSpace(item.SourceText) || string.IsNullOrWhiteSpace(item.TranslatedText))
                {
                    continue;
                }
                var copy = CloneEntry(item);
                copy.SourceText = copy.SourceText.Trim();
                copy.TranslatedText = copy.TranslatedText.Trim();
                copy.DrawingStandard = DrawingStandards.Normalize(copy.DrawingStandard);
                var key = BuildLookupKey(copy.SourceText, copy.SourceLanguage, copy.TargetLanguage, copy.DrawingStandard);
                if (!_lookup.TryGetValue(key, out var prev) || (!prev.IsVerified && copy.IsVerified))
                {
                    _lookup[key] = copy;
                }
            }
            _entries = _lookup.Values.ToList();
            TrimCapacityNoLock();
            SaveNoLock();
        }
    }

    public int ClearUnverified()
    {
        lock (_sync)
        {
            EnsureLoadedNoLock();
            var before = _entries!.Count;
            _entries = _entries.Where(x => x.IsVerified).ToList();
            RebuildLookupNoLock();
            var removed = before - _entries.Count;
            if (removed > 0)
            {
                SaveNoLock();
            }
            return removed;
        }
    }

    public void ExportJson(string exportPath)
    {
        var doc = new TranslationMemoryDocument
        {
            SchemaVersion = 1,
            UpdatedAt = DateTimeOffset.Now,
            Entries = LoadAllSnapshot()
        };
        var dir = Path.GetDirectoryName(exportPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir!);
        File.WriteAllText(exportPath, JsonSerializer.Serialize(doc, AppSettings.JsonOptions), Encoding.UTF8);
    }

    public (int Added, int Updated) ImportJson(string importPath)
    {
        var json = File.ReadAllText(importPath, Encoding.UTF8);
        var imported = JsonSerializer.Deserialize<TranslationMemoryDocument>(json, AppSettings.JsonOptions);
        if (imported?.Entries is null || imported.Entries.Count == 0)
        {
            return (0, 0);
        }

        lock (_sync)
        {
            EnsureLoadedNoLock();
            var added = 0;
            var updated = 0;

            foreach (var item in imported.Entries)
            {
                if (string.IsNullOrWhiteSpace(item.SourceText) || string.IsNullOrWhiteSpace(item.TranslatedText))
                {
                    continue;
                }

                var key = BuildLookupKey(item.SourceText, item.SourceLanguage, item.TargetLanguage, item.DrawingStandard);
                if (_lookup!.TryGetValue(key, out var existing))
                {
                    if (existing.IsVerified && !item.IsVerified) continue;
                    existing.TranslatedText = item.TranslatedText.Trim();
                    existing.IsVerified = existing.IsVerified || item.IsVerified;
                    existing.UpdatedAt = DateTimeOffset.Now;
                    updated++;
                }
                else
                {
                    var clone = CloneEntry(item);
                    clone.SourceText = clone.SourceText.Trim();
                    clone.TranslatedText = clone.TranslatedText.Trim();
                    clone.DrawingStandard = DrawingStandards.Normalize(clone.DrawingStandard);
                    _entries!.Add(clone);
                    _lookup[key] = clone;
                    added++;
                }
            }

            if (added > 0 || updated > 0)
            {
                TrimCapacityNoLock();
                SaveNoLock();
            }

            return (added, updated);
        }
    }

    private void EnsureLoadedNoLock()
    {
        var stamp = GetFileStamp(_filePath);
        if (_entries is not null && _lookup is not null && !_loadFailed && stamp == _cachedStamp)
        {
            return;
        }

        _loadFailed = false;
        _entries = new List<TranslationMemoryEntry>();
        if (File.Exists(_filePath))
        {
            try
            {
                var json = AtomicFileStore.ReadAllTextWithRetry(_filePath);
                var doc = JsonSerializer.Deserialize<TranslationMemoryDocument>(json, AppSettings.JsonOptions);
                if (doc?.Entries is not null)
                {
                    _entries = doc.Entries
                        .Where(x => !string.IsNullOrWhiteSpace(x.SourceText) && !string.IsNullOrWhiteSpace(x.TranslatedText))
                        .ToList();
                }
            }
            catch (IOException)
            {
                // 瞬态文件锁/读取失败绝不覆盖磁盘上已有记忆库，标记 _loadFailed 阻止后续 SaveNoLock 清空数据
                _loadFailed = true;
                _entries = new List<TranslationMemoryEntry>();
                RebuildLookupNoLock();
                return;
            }
            catch (UnauthorizedAccessException)
            {
                _loadFailed = true;
                _entries = new List<TranslationMemoryEntry>();
                RebuildLookupNoLock();
                return;
            }
            catch
            {
                // JSON 真正损坏时先备份再重新初始化
                try
                {
                    var backupDir = Path.Combine(AppSettings.AppDirectory, "backups");
                    Directory.CreateDirectory(backupDir);
                    File.Copy(_filePath, Path.Combine(backupDir, $"tm.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
                }
                catch { }
                _entries = new List<TranslationMemoryEntry>();
            }
        }

        RebuildLookupNoLock();
        _cachedStamp = stamp;
    }

    private void RebuildLookupNoLock()
    {
        _lookup = new Dictionary<string, TranslationMemoryEntry>(StringComparer.Ordinal);
        foreach (var entry in _entries!)
        {
            var key = BuildLookupKey(entry.SourceText, entry.SourceLanguage, entry.TargetLanguage, entry.DrawingStandard);
            if (!_lookup.TryGetValue(key, out var prev) ||
                (!prev.IsVerified && entry.IsVerified) ||
                (prev.IsVerified == entry.IsVerified && entry.UpdatedAt > prev.UpdatedAt))
            {
                _lookup[key] = entry;
            }
        }
        _entries = _lookup.Values.ToList();
    }

    private void TrimCapacityNoLock()
    {
        if (_entries!.Count <= _maxEntries) return;

        var verified = _entries.Where(x => x.IsVerified).ToList();
        var unverified = _entries.Where(x => !x.IsVerified)
            .OrderByDescending(x => x.HitCount)
            .ThenByDescending(x => x.UpdatedAt)
            .Take(Math.Max(0, _maxEntries - verified.Count))
            .ToList();

        _entries = verified.Concat(unverified).ToList();
        RebuildLookupNoLock();
    }

    private void SaveNoLock()
    {
        if (_loadFailed)
        {
            return;
        }

        try
        {
            var doc = new TranslationMemoryDocument
            {
                SchemaVersion = 1,
                UpdatedAt = DateTimeOffset.Now,
                Entries = _entries!
            };

            AtomicFileStore.WriteAllTextAtomic(_filePath, JsonSerializer.Serialize(doc, AppSettings.JsonOptions), new UTF8Encoding(false));
            _cachedStamp = GetFileStamp(_filePath);
        }
        catch
        {
            // Ignore transient IO failures during background cache persistence.
        }
    }

    private static (DateTime LastWriteUtc, long Length) GetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, 0);
        }
        catch
        {
            return (DateTime.MinValue, 0);
        }
    }

    private static TranslationMemoryEntry CloneEntry(TranslationMemoryEntry src) => new()
    {
        Id = src.Id,
        SourceLanguage = src.SourceLanguage,
        TargetLanguage = src.TargetLanguage,
        DrawingStandard = src.DrawingStandard,
        Discipline = src.Discipline,
        SourceText = src.SourceText,
        TranslatedText = src.TranslatedText,
        IsVerified = src.IsVerified,
        HitCount = src.HitCount,
        UpdatedAt = src.UpdatedAt
    };
}

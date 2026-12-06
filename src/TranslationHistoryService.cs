using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace CadTranslate;

public static class HistoryEntryKinds
{
    public const string SingleEntity = "single-entity";
    public const string MergedMText = "merged-mtext";
    public const string TableCell = "table-cell";
    public const string BilingualClonedEntity = "bilingual-cloned";
    public const string BilingualClonedTable = "bilingual-cloned-table";
}

public static class HistoryEntryStatuses
{
    public const string Applied = "applied";
    public const string Edited = "edited";
    public const string Reverted = "reverted";

    public static string GetDisplayName(string? status) => (status ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Edited => "已修改",
        Reverted => "已撤销",
        _ => "已生效"
    };
}

public sealed record DrawingIdentity(
    string DrawingKey,
    string DrawingName,
    string DrawingPath,
    string FingerprintGuid);

/// <summary>
/// 被合并为定宽 MText 的原始单行/多行文字实体快照，用于跨 AutoCAD 重启后依然能够准确撤销还原。
/// </summary>
public sealed class MergedSourceEntitySnapshot
{
    public string Handle { get; set; } = string.Empty;
    public string OwnerHandle { get; set; } = string.Empty;
    public string ObjectType { get; set; } = "DBText";
    public string Layer { get; set; } = "0";
    public string TextStyle { get; set; } = string.Empty;
    public short ColorIndex { get; set; } = 256; // ByLayer
    public string SourceContent { get; set; } = string.Empty;
    public double PosX { get; set; }
    public double PosY { get; set; }
    public double PosZ { get; set; }
    public double AlignX { get; set; }
    public double AlignY { get; set; }
    public double AlignZ { get; set; }
    public int HorizontalMode { get; set; }
    public int VerticalMode { get; set; }
    public double Height { get; set; } = 2.5;
    public double Rotation { get; set; }
    public double WidthFactor { get; set; } = 1.0;
    public double LayoutWidth { get; set; }
    public double LineSpacingFactor { get; set; } = 1.0;
    public int Attachment { get; set; } = 1; // TopLeft
}

public sealed class TranslationHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public string Command { get; set; } = "CADTRANSLATE";
    public string SourceLanguage { get; set; } = "zh";
    public string TargetLanguage { get; set; } = "en";
    public string OutputMode { get; set; } = TranslationOutputModes.Replace;

    public string Kind { get; set; } = HistoryEntryKinds.SingleEntity;
    public string EntityType { get; set; } = "DBText";
    public string Layer { get; set; } = string.Empty;

    /// <summary>目标实体的永久十六进制句柄（普通实体、新建合并 MText、克隆译文实体或 TABLE）。</summary>
    public string TargetHandle { get; set; } = string.Empty;
    /// <summary>双语分图层模式下原实体的句柄（撤销时用于移回原图层）。</summary>
    public string SourceEntityHandle { get; set; } = string.Empty;
    /// <summary>双语分图层模式下原实体移入 *_SRC 前的原始图层名称。</summary>
    public string OriginalLayer { get; set; } = string.Empty;
    public int? TableRow { get; set; }
    public int? TableColumn { get; set; }

    /// <summary>翻译前的原始 CAD 文本（合并块为按逻辑段拼装的原文）。</summary>
    public string SourceContent { get; set; } = string.Empty;

    /// <summary>初次翻译写回图纸的 CAD 文本。</summary>
    public string InitialTranslatedContent { get; set; } = string.Empty;

    /// <summary>当前生效的 CAD 译文（用户手动修改后会更新此字段）。</summary>
    public string CurrentTranslatedContent { get; set; } = string.Empty;

    public bool SupportsMultiLine { get; set; }
    public bool IsMText { get; set; }
    public bool IsDimension { get; set; }

    public double OriginalWidthFactor { get; set; } = 1.0;
    public double OriginalHeight { get; set; }
    public double OriginalLayoutWidth { get; set; }

    public List<MergedSourceEntitySnapshot>? MergedSources { get; set; }

    public string Status { get; set; } = HistoryEntryStatuses.Applied;
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? RevertedAt { get; set; }

    public string LocationLabel =>
        string.Equals(Kind, HistoryEntryKinds.TableCell, StringComparison.OrdinalIgnoreCase) &&
        TableRow.HasValue && TableColumn.HasValue
            ? $"{TargetHandle} [R{TableRow.Value + 1},C{TableColumn.Value + 1}]"
            : TargetHandle;
}

public sealed class DrawingHistoryDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string DrawingKey { get; set; } = string.Empty;
    public string DrawingName { get; set; } = string.Empty;
    public string DrawingPath { get; set; } = string.Empty;
    public string FingerprintGuid { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<TranslationHistoryEntry> Entries { get; set; } = new();
}

/// <summary>
/// 按图纸独立本地持久化翻译历史记录（纯 C#，零 AutoCAD 依赖，支持单元测试）：
/// - 每张图纸对应 %AppData%\CadTranslate\history\&lt;安全图名&gt;_&lt;路径哈希&gt;.json；
/// - 原子临时文件替换写入，损坏文件自动备份至 backups 目录；
/// - 写盘后触发 HistoryChanged 事件，驱动已打开的非模态历史窗口实时刷新。
/// </summary>
public sealed class TranslationHistoryService
{
    public const int DefaultMaxEntriesPerDrawing = 5000;

    private static readonly ConcurrentDictionary<string, object> FileLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _historyDirectory;
    private readonly int _maxEntriesPerDrawing;

    public static event Action<string>? HistoryChanged;

    public static string DefaultHistoryDirectory => Path.Combine(AppSettings.AppDirectory, "history");

    public static TranslationHistoryService Default { get; } = new(DefaultHistoryDirectory);

    public TranslationHistoryService(string historyDirectory, int maxEntriesPerDrawing = DefaultMaxEntriesPerDrawing)
    {
        _historyDirectory = string.IsNullOrWhiteSpace(historyDirectory) ? DefaultHistoryDirectory : historyDirectory;
        _maxEntriesPerDrawing = Math.Max(100, maxEntriesPerDrawing);
    }

    public string HistoryDirectory => _historyDirectory;

    public string GetFilePath(DrawingIdentity identity)
    {
        Directory.CreateDirectory(_historyDirectory);
        return Path.Combine(_historyDirectory, identity.DrawingKey + ".json");
    }

    /// <summary>
    /// 为每张图纸生成稳定、互不冲突的本地历史标识：
    /// - 已保存图纸：优先按规范化完整路径生成哈希（区分拷贝出的同名或同 FingerprintGuid 副本图纸）；
    /// - 未保存图纸（如 Drawing1.dwg）：使用图纸 FingerprintGuid 区分。
    /// </summary>
    public static DrawingIdentity ResolveDrawingIdentity(string? drawingPath, string? fingerprintGuid, string? documentName)
    {
        var rawPath = (drawingPath ?? string.Empty).Trim();
        var rawName = (documentName ?? string.Empty).Trim();
        var rawGuid = (fingerprintGuid ?? string.Empty).Trim().Trim('{', '}');

        var hasRootedPath = !string.IsNullOrWhiteSpace(rawPath) && Path.IsPathRooted(rawPath);
        string normalizedPath;
        if (hasRootedPath)
        {
            try
            {
                normalizedPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                normalizedPath = rawPath;
            }
        }
        else
        {
            normalizedPath = string.Empty;
        }

        var displayName = !string.IsNullOrWhiteSpace(normalizedPath)
            ? Path.GetFileName(normalizedPath)
            : (!string.IsNullOrWhiteSpace(rawName) ? Path.GetFileName(rawName) : "未命名图纸.dwg");

        var stem = SanitizeFileNamePrefix(Path.GetFileNameWithoutExtension(displayName)).ToLowerInvariant();
        string key;
        if (!string.IsNullOrWhiteSpace(normalizedPath))
        {
            var hash = AuditLogger.Hash(normalizedPath.ToLowerInvariant());
            key = $"{stem}_{hash}";
        }
        else if (!string.IsNullOrWhiteSpace(rawGuid))
        {
            var hash = AuditLogger.Hash("unsaved:" + rawGuid.ToLowerInvariant());
            key = $"unsaved_{stem}_{hash}";
        }
        else
        {
            var hash = AuditLogger.Hash("unsaved:" + displayName.ToLowerInvariant());
            key = $"unsaved_{stem}_{hash}";
        }

        return new DrawingIdentity(key, displayName, normalizedPath, rawGuid);
    }

    public DrawingHistoryDocument Load(DrawingIdentity identity)
    {
        var path = GetFilePath(identity);
        var gate = FileLocks.GetOrAdd(path, _ => new object());
        lock (gate)
        {
            return LoadUnlocked(identity, path);
        }
    }

    public bool UpdateEntriesBatch(DrawingIdentity identity, IReadOnlyList<TranslationHistoryEntry> updatedEntries)
    {
        if (updatedEntries.Count == 0) return false;
        var path = GetFilePath(identity);
        var gate = FileLocks.GetOrAdd(path, _ => new object());
        var changed = false;
        lock (gate)
        {
            var doc = LoadUnlocked(identity, path);
            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < doc.Entries.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(doc.Entries[i].Id))
                {
                    indexById[doc.Entries[i].Id] = i;
                }
            }

            foreach (var updated in updatedEntries)
            {
                if (indexById.TryGetValue(updated.Id, out var idx))
                {
                    doc.Entries[idx] = updated;
                    changed = true;
                }
            }

            if (changed)
            {
                doc.UpdatedAt = DateTimeOffset.Now;
                SaveUnlocked(doc, path);
            }
        }

        if (changed)
        {
            NotifyChanged(identity.DrawingKey);
        }
        return changed;
    }

    public void AppendEntries(DrawingIdentity identity, IReadOnlyList<TranslationHistoryEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var path = GetFilePath(identity);
        var gate = FileLocks.GetOrAdd(path, _ => new object());
        lock (gate)
        {
            var doc = LoadUnlocked(identity, path);
            doc.DrawingKey = identity.DrawingKey;
            doc.DrawingName = identity.DrawingName;
            doc.DrawingPath = identity.DrawingPath;
            if (!string.IsNullOrWhiteSpace(identity.FingerprintGuid))
            {
                doc.FingerprintGuid = identity.FingerprintGuid;
            }

            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Id))
                {
                    entry.Id = Guid.NewGuid().ToString("N");
                }
                doc.Entries.Add(entry);
            }

            if (doc.Entries.Count > _maxEntriesPerDrawing)
            {
                var overflow = doc.Entries.Count - _maxEntriesPerDrawing;
                doc.Entries.RemoveRange(0, overflow);
            }

            doc.UpdatedAt = DateTimeOffset.Now;
            SaveUnlocked(doc, path);
        }

        NotifyChanged(identity.DrawingKey);
    }

    public bool UpdateEntry(DrawingIdentity identity, TranslationHistoryEntry updated)
    {
        var path = GetFilePath(identity);
        var gate = FileLocks.GetOrAdd(path, _ => new object());
        var changed = false;
        lock (gate)
        {
            var doc = LoadUnlocked(identity, path);
            var idx = doc.Entries.FindIndex(x => string.Equals(x.Id, updated.Id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            doc.Entries[idx] = updated;
            doc.UpdatedAt = DateTimeOffset.Now;
            SaveUnlocked(doc, path);
            changed = true;
        }

        if (changed)
        {
            NotifyChanged(identity.DrawingKey);
        }
        return changed;
    }

    public void Clear(DrawingIdentity identity)
    {
        var path = GetFilePath(identity);
        var gate = FileLocks.GetOrAdd(path, _ => new object());
        lock (gate)
        {
            var empty = CreateEmpty(identity);
            SaveUnlocked(empty, path);
        }

        NotifyChanged(identity.DrawingKey);
    }

    /// <summary>将 CAD 文本中的 \P 段落符转为可读换行，便于在历史列表与 Excel 中阅读和编辑。</summary>
    public static string FormatForDisplay(string? raw, bool supportsMultiLine)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var text = raw!;
        if (!supportsMultiLine)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                var next = text[i + 1];
                if (next == '\\')
                {
                    sb.Append(@"\\");
                    i++;
                    continue;
                }
                if (next == 'P')
                {
                    sb.Append(Environment.NewLine);
                    i++;
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>将用户在列表/编辑框修改的文本还原为合法 CAD 文本（多行转为 \P，单行转为空格）。</summary>
    public static string ConvertDisplayToCadText(string? editedDisplay, bool supportsMultiLine)
    {
        if (string.IsNullOrEmpty(editedDisplay))
        {
            return string.Empty;
        }

        var normalized = editedDisplay!.Replace("\r\n", "\n").Replace("\r", "\n");
        if (supportsMultiLine)
        {
            return normalized.Replace("\n", @"\P");
        }

        return normalized.Replace("\n", " ");
    }

    private DrawingHistoryDocument LoadUnlocked(DrawingIdentity identity, string path)
    {
        if (!File.Exists(path))
        {
            // 若图纸刚从“未命名图纸”执行 SAVEAS 保存为正式路径，自动按 FingerprintGuid 继承未命名阶段的历史记录
            var migrated = TryMigrateUnsavedHistoryUnlocked(identity, path);
            if (migrated is not null)
            {
                return migrated;
            }
            return CreateEmpty(identity);
        }

        try
        {
            var raw = AtomicFileStore.ReadAllTextWithRetry(path);
            var loaded = JsonSerializer.Deserialize<DrawingHistoryDocument>(raw, AppSettings.JsonOptions);
            if (loaded is not null)
            {
                loaded.Entries ??= new List<TranslationHistoryEntry>();
                if (string.IsNullOrWhiteSpace(loaded.DrawingKey)) loaded.DrawingKey = identity.DrawingKey;
                if (string.IsNullOrWhiteSpace(loaded.DrawingName)) loaded.DrawingName = identity.DrawingName;
                if (string.IsNullOrWhiteSpace(loaded.DrawingPath)) loaded.DrawingPath = identity.DrawingPath;
                return loaded;
            }
        }
        catch (IOException)
        {
            // 瞬态文件锁不备份、不覆盖原文件
            return CreateEmpty(identity);
        }
        catch (UnauthorizedAccessException)
        {
            return CreateEmpty(identity);
        }
        catch
        {
            TryBackupCorruptFile(path);
        }

        return CreateEmpty(identity);
    }

    private DrawingHistoryDocument? TryMigrateUnsavedHistoryUnlocked(DrawingIdentity identity, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(identity.DrawingPath) || string.IsNullOrWhiteSpace(identity.FingerprintGuid))
        {
            return null;
        }

        try
        {
            if (!Directory.Exists(_historyDirectory)) return null;
            var expectedHash = AuditLogger.Hash("unsaved:" + identity.FingerprintGuid.Trim().Trim('{', '}').ToLowerInvariant());
            var candidate = Directory.GetFiles(_historyDirectory, $"unsaved_*_{expectedHash}.json", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
            {
                return null;
            }

            var raw = AtomicFileStore.ReadAllTextWithRetry(candidate);
            var loaded = JsonSerializer.Deserialize<DrawingHistoryDocument>(raw, AppSettings.JsonOptions);
            if (loaded is null || loaded.Entries is null || loaded.Entries.Count == 0)
            {
                return null;
            }

            loaded.DrawingKey = identity.DrawingKey;
            loaded.DrawingName = identity.DrawingName;
            loaded.DrawingPath = identity.DrawingPath;
            loaded.FingerprintGuid = identity.FingerprintGuid;
            loaded.UpdatedAt = DateTimeOffset.Now;
            SaveUnlocked(loaded, targetPath);
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    private void SaveUnlocked(DrawingHistoryDocument document, string path)
    {
        Directory.CreateDirectory(_historyDirectory);
        var json = JsonSerializer.Serialize(document, AppSettings.JsonOptions);
        AtomicFileStore.WriteAllTextAtomic(path, json);
    }

    private void TryBackupCorruptFile(string path)
    {
        try
        {
            var backupsDir = Path.Combine(_historyDirectory, "backups");
            Directory.CreateDirectory(backupsDir);
            var fileName = Path.GetFileNameWithoutExtension(path);
            var backupPath = Path.Combine(backupsDir, $"{fileName}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(path, backupPath, overwrite: true);
        }
        catch
        {
            // Ignore backup failures.
        }
    }

    private static DrawingHistoryDocument CreateEmpty(DrawingIdentity identity) => new()
    {
        SchemaVersion = 1,
        DrawingKey = identity.DrawingKey,
        DrawingName = identity.DrawingName,
        DrawingPath = identity.DrawingPath,
        FingerprintGuid = identity.FingerprintGuid,
        UpdatedAt = DateTimeOffset.Now,
        Entries = new List<TranslationHistoryEntry>()
    };

    private static void NotifyChanged(string drawingKey)
    {
        try
        {
            HistoryChanged?.Invoke(drawingKey);
        }
        catch
        {
            // Ignore subscriber errors.
        }
    }

    private static string SanitizeFileNamePrefix(string? name)
    {
        var raw = (name ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return "drawing";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(36, raw.Length));
        foreach (var ch in raw)
        {
            if (sb.Length >= 36) break;
            if (Array.IndexOf(invalid, ch) >= 0 || char.IsControl(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim(' ', '.', '_');
        return string.IsNullOrEmpty(cleaned) ? "drawing" : cleaned;
    }
}

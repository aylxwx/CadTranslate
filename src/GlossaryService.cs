using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CadTranslate;

public sealed class GlossaryService
{
    public const string EmbeddedResourceName = "CadTranslate.glossary.default.json";

    private static readonly string[] BuiltinCandidates =
    {
        "glossary.default.json",
        Path.Combine("Resources", "glossary.default.json")
    };

    private static readonly Regex FormatTokenSpanRegex = new(@"\[\[CAD_FMT_\d{4}\]\]|\[\[[TG]\d+\]\]", RegexOptions.Compiled);

    private static readonly object CacheSync = new();
    private static CachedDocumentEntry? _documentCache;
    private static readonly Dictionary<string, CachedMatcherEntry> MatcherCache = new(StringComparer.OrdinalIgnoreCase);

    public static string ResolvePath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.Combine(AppSettings.AppDirectory, "glossary.json");
        }

        var expanded = Environment.ExpandEnvironmentVariables(configuredPath!.Trim());
        return string.IsNullOrWhiteSpace(expanded)
            ? Path.Combine(AppSettings.AppDirectory, "glossary.json")
            : expanded;
    }

    public static void InvalidateCache()
    {
        lock (CacheSync)
        {
            _documentCache = null;
            MatcherCache.Clear();
        }
    }

    /// <summary>
    /// 最近一次加载词库时产生的警告（例如文件损坏已备份）；加载成功时清空。
    /// </summary>
    public static string? LastLoadWarning { get; private set; }

    private static string? BackupCorruptFile(string resolvedPath)
    {
        try
        {
            if (!File.Exists(resolvedPath)) return null;
            var backupDirectory = Path.Combine(AppSettings.AppDirectory, "backups");
            Directory.CreateDirectory(backupDirectory);
            var backup = Path.Combine(backupDirectory, $"glossary.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(resolvedPath, backup, true);
            return backup;
        }
        catch
        {
            return null;
        }
    }

    public GlossaryDocument LoadDocument(string? path)
    {
        var resolved = ResolvePath(path);
        EnsureUserDocument(resolved);

        var stamp = GetFileStamp(resolved);
        lock (CacheSync)
        {
            if (_documentCache is not null &&
                string.Equals(_documentCache.Path, resolved, StringComparison.OrdinalIgnoreCase) &&
                _documentCache.Stamp == stamp)
            {
                return _documentCache.Document;
            }
        }

        GlossaryDocument document;
        var cacheLoadedDocument = true;
        try
        {
            var json = AtomicFileStore.ReadAllTextWithRetry(resolved);
            document = ParseDocumentJson(json);
            LastLoadWarning = null;

            // 自动修复旧版本遗留的空词库文件：若文件存在但分类与词条均为空，则直接载入内置词库。
            if (document.Categories.Count == 0 && document.Terms.Count == 0)
            {
                var builtin = CreateDefaultDocument();
                if (builtin.Terms.Count > 0)
                {
                    SaveDocument(resolved, builtin);
                    document = builtin;
                    stamp = GetFileStamp(resolved);
                }
            }
            else if (TryMergeBuiltinUpdates(document))
            {
                // 仅对内置衍生词库安全增量合入新增内置分类/词条与 enUs/enEu 差异列，绝不覆盖用户修改或自定义词条
                try
                {
                    SaveDocument(resolved, document);
                    stamp = GetFileStamp(resolved);
                }
                catch
                {
                    // 只读路径落盘失败时保留内存合入结果，不影响本次翻译使用
                }
            }
        }
        catch (IOException ex)
        {
            // 瞬态文件锁失败绝不误判文件损坏，也不把默认词库缓存到真实文件时间戳下
            cacheLoadedDocument = false;
            LastLoadWarning = $"词库文件暂时被占用（{ex.Message}），本次临时使用内置词库。";
            document = CreateDefaultDocument();
        }
        catch (Exception ex)
        {
            // 词库文件真正解析失败：先备份原文件，再在内存中使用内置词库，不覆盖磁盘且不绑定真实文件时间戳
            cacheLoadedDocument = false;
            var backupPath = BackupCorruptFile(resolved);
            LastLoadWarning = backupPath is null
                ? $"词库文件 {resolved} 解析失败（{ex.Message}），本次临时使用内置词库。"
                : $"词库文件解析失败（{ex.Message}），已将原文件备份到 {backupPath}，本次临时使用内置词库。";
            document = CreateDefaultDocument();
        }

        if (cacheLoadedDocument)
        {
            lock (CacheSync)
            {
                _documentCache = new CachedDocumentEntry(resolved, stamp, document);
            }
        }

        return document;
    }

    public IReadOnlyList<GlossaryTerm> Load(
        string? path,
        string sourceLanguage = "zh",
        string targetLanguage = "en",
        bool enabled = true,
        string? discipline = null,
        string? drawingStandard = null)
    {
        if (!enabled)
        {
            return Array.Empty<GlossaryTerm>();
        }

        var document = LoadDocument(path);
        return ExtractActiveTerms(document, sourceLanguage, targetLanguage, discipline, drawingStandard);
    }

    /// <summary>
    /// 获取已按文件时间戳、语言、专业和图纸标准（GB/US/EU）缓存的高速匹配器，避免每次翻译重复解析 5800+ 条词库 JSON。
    /// </summary>
    public GlossaryMatcher LoadMatcherCached(
        string? path,
        string sourceLanguage = "zh",
        string targetLanguage = "en",
        bool enabled = true,
        string? discipline = null,
        string? drawingStandard = null)
    {
        if (!enabled)
        {
            return new GlossaryMatcher(Array.Empty<GlossaryTerm>());
        }

        var resolved = ResolvePath(path);
        EnsureUserDocument(resolved);
        var stamp = GetFileStamp(resolved);
        var normalizedStd = DrawingStandards.Normalize(drawingStandard);
        var cacheKey = $"{resolved}|{sourceLanguage.ToLowerInvariant()}|{targetLanguage.ToLowerInvariant()}|{EngineeringDisciplines.Normalize(discipline)}|{normalizedStd}";

        lock (CacheSync)
        {
            if (MatcherCache.TryGetValue(cacheKey, out var cached) && cached.Stamp == stamp)
            {
                return cached.Matcher;
            }
        }

        var terms = Load(resolved, sourceLanguage, targetLanguage, enabled: true, discipline: discipline, drawingStandard: normalizedStd);
        var matcher = new GlossaryMatcher(terms);
        var updatedStamp = GetFileStamp(resolved);

        lock (CacheSync)
        {
            if (MatcherCache.Count > 32)
            {
                MatcherCache.Clear();
            }
            MatcherCache[cacheKey] = new CachedMatcherEntry(updatedStamp, matcher);
        }

        return matcher;
    }

    public IReadOnlyList<GlossaryTerm> ExtractActiveTerms(
        GlossaryDocument document,
        string sourceLanguage = "zh",
        string targetLanguage = "en",
        string? discipline = null,
        string? drawingStandard = null)
    {
        if (!IsSupportedLanguage(sourceLanguage) || !IsSupportedLanguage(targetLanguage) ||
            string.Equals(sourceLanguage, targetLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return Array.Empty<GlossaryTerm>();
        }

        var std = DrawingStandards.Normalize(drawingStandard);
        var enabledCategoryIds = GetEffectivelyEnabledCategoryIds(document.Categories);
        var disciplineKeywords = EngineeringDisciplines.GetCategoryKeywords(discipline);
        var boostedCategoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usCategoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var euCategoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var categoryById = BuildCategoryLookupSafe(document.Categories);
        foreach (var category in document.Categories)
        {
            if (!enabledCategoryIds.Contains(category.Id))
            {
                continue;
            }

            if (string.Equals(category.Id, "builtin-7", StringComparison.OrdinalIgnoreCase) ||
                RuntimeCompatibility.Contains(category.Name, "美标", StringComparison.OrdinalIgnoreCase))
            {
                usCategoryIds.Add(category.Id);
            }
            else if (string.Equals(category.Id, "builtin-8", StringComparison.OrdinalIgnoreCase) ||
                     RuntimeCompatibility.Contains(category.Name, "欧标", StringComparison.OrdinalIgnoreCase))
            {
                euCategoryIds.Add(category.Id);
            }

            if (disciplineKeywords.Length > 0)
            {
                var current = category;
                var guard = 0;
                while (current is not null && guard++ < 64)
                {
                    if (disciplineKeywords.Any(kw => RuntimeCompatibility.Contains(current.Name, kw, StringComparison.OrdinalIgnoreCase)))
                    {
                        boostedCategoryIds.Add(category.Id);
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(current.ParentId) || !categoryById.TryGetValue(current.ParentId!, out current))
                    {
                        break;
                    }
                }
            }
        }

        var isZhToEn = string.Equals(sourceLanguage, "zh", StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(targetLanguage, "en", StringComparison.OrdinalIgnoreCase);
        var isEnToZh = string.Equals(sourceLanguage, "en", StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(targetLanguage, "zh", StringComparison.OrdinalIgnoreCase);

        var active = new List<GlossaryTerm>();
        foreach (var x in document.Terms)
        {
            if (!x.Enabled || !enabledCategoryIds.Contains(x.CategoryId)) continue;

            // 避免美标与欧标专属缩写/楼层词互相冲突
            if (std == DrawingStandards.Us && euCategoryIds.Contains(x.CategoryId)) continue;
            if (std == DrawingStandards.Eu && usCategoryIds.Contains(x.CategoryId)) continue;
            if (std == DrawingStandards.Gb && isZhToEn && (usCategoryIds.Contains(x.CategoryId) || euCategoryIds.Contains(x.CategoryId)))
            {
                continue;
            }

            var target = GetLanguageField(x, targetLanguage, std).Trim();
            if (string.IsNullOrWhiteSpace(target)) continue;

            var effectivePriority = x.Priority;
            if (boostedCategoryIds.Contains(x.CategoryId)) effectivePriority += 50;
            if ((std == DrawingStandards.Us && usCategoryIds.Contains(x.CategoryId)) ||
                (std == DrawingStandards.Eu && euCategoryIds.Contains(x.CategoryId)))
            {
                effectivePriority += 60;
            }
            if ((std == DrawingStandards.Us && !string.IsNullOrWhiteSpace(x.EnUs)) ||
                (std == DrawingStandards.Eu && !string.IsNullOrWhiteSpace(x.EnEu)))
            {
                effectivePriority += 30;
            }

            var primarySource = GetLanguageField(x, sourceLanguage, std).Trim();
            if (!string.IsNullOrWhiteSpace(primarySource))
            {
                active.Add(new GlossaryTerm(primarySource, target, effectivePriority, true, x.Id, x.CategoryId));
            }

            // 英译中双向增强：除当前标准主英文外，一并索引其余兼容标准英文变体（如 Drawing Title / Sheet Title / Drawn By / Verify in Field）
            if (isEnToZh)
            {
                var seenVariants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(primarySource)) seenVariants.Add(primarySource);

                var extraCandidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(x.En)) extraCandidates.Add(x.En.Trim());
                if (std != DrawingStandards.Eu && !string.IsNullOrWhiteSpace(x.EnUs)) extraCandidates.Add(x.EnUs.Trim());
                if (std != DrawingStandards.Us && !string.IsNullOrWhiteSpace(x.EnEu)) extraCandidates.Add(x.EnEu.Trim());

                foreach (var alt in extraCandidates)
                {
                    if (seenVariants.Add(alt))
                    {
                        active.Add(new GlossaryTerm(alt, target, effectivePriority - 5, true, x.Id, x.CategoryId));
                    }
                }
            }
        }

        return active
            .OrderByDescending(x => x.Source.Length)
            .ThenByDescending(x => x.Priority)
            .ThenBy(x => x.Id, StringComparer.Ordinal)
            .ToList();
    }

    public string? CreateBackup(string? path)
    {
        var resolved = ResolvePath(path);
        if (!File.Exists(resolved))
        {
            return null;
        }

        var backupDirectory = Path.Combine(AppSettings.AppDirectory, "backups");
        Directory.CreateDirectory(backupDirectory);
        var backup = Path.Combine(backupDirectory, $"glossary-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        File.Copy(resolved, backup, true);
        return backup;
    }

    public void SaveDocument(string? path, GlossaryDocument document, bool createBackup = false)
    {
        var resolved = ResolvePath(path);
        var directory = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (createBackup)
        {
            CreateBackup(resolved);
        }

        AtomicFileStore.WriteAllTextAtomic(resolved, JsonSerializer.Serialize(document, AppSettings.JsonOptions), new UTF8Encoding(false));

        InvalidateCache();
    }

    /// <summary>
    /// 读取内置工程专业词库：优先从程序集内嵌资源直接加载（零外部文件依赖），若缺失再回退至磁盘文件。
    /// </summary>
    public GlossaryDocument CreateDefaultDocument()
    {
        try
        {
            using var stream = typeof(GlossaryService).Assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (stream is not null)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var embeddedJson = reader.ReadToEnd();
                var parsed = ParseDocumentJson(embeddedJson);
                if (parsed.Terms.Count > 0)
                {
                    return parsed;
                }
            }
        }
        catch
        {
            // Fallback to disk copy if embedded resource fails.
        }

        var path = FindBuiltinPath();
        if (path is null) return CreateEmptyDocument();
        try
        {
            return ParseDocumentJson(File.ReadAllText(path, Encoding.UTF8));
        }
        catch
        {
            return CreateEmptyDocument();
        }
    }

    public static GlossaryDocument ParseDocumentJson(string json)
    {
        var trimmed = json.TrimStart();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return CreateEmptyDocument();
        }

        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            return MigrateLegacy(trimmed);
        }

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("categories", out var categoriesProp) &&
            categoriesProp.ValueKind == JsonValueKind.Object)
        {
            return ParseCategorizedDictionaryJson(categoriesProp);
        }

        return JsonSerializer.Deserialize<GlossaryDocument>(trimmed, AppSettings.JsonOptions)
               ?? CreateEmptyDocument();
    }

    private static GlossaryDocument ParseCategorizedDictionaryJson(JsonElement categoriesObj)
    {
        var result = new GlossaryDocument { SchemaVersion = 1, BuiltinVersion = DateTime.Now.ToString("yyyy-MM-dd") };
        var catIndex = 0;

        foreach (var prop in categoriesObj.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Array) continue;
            catIndex++;
            var category = new GlossaryCategory
            {
                Id = $"import-{catIndex}",
                Name = string.IsNullOrWhiteSpace(prop.Name) ? $"分类{catIndex}" : prop.Name.Trim(),
                Enabled = true,
                SortOrder = catIndex * 10,
                IsBuiltIn = false
            };
            result.Categories.Add(category);

            var termIndex = 0;
            foreach (var item in prop.Value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var zh = TryReadString(item, "zh");
                var en = TryReadString(item, "en");
                var enUs = TryReadString(item, "enUs");
                var enEu = TryReadString(item, "enEu");
                var ru = TryReadString(item, "ru");
                if (string.IsNullOrWhiteSpace(zh) && string.IsNullOrWhiteSpace(en) &&
                    string.IsNullOrWhiteSpace(enUs) && string.IsNullOrWhiteSpace(enEu) && string.IsNullOrWhiteSpace(ru))
                {
                    continue;
                }

                termIndex++;
                result.Terms.Add(new GlossaryEntry
                {
                    Id = $"{category.Id}-{termIndex:D4}",
                    CategoryId = category.Id,
                    Zh = zh,
                    En = en,
                    EnUs = enUs,
                    EnEu = enEu,
                    Ru = ru,
                    Priority = 100,
                    Enabled = !string.IsNullOrWhiteSpace(zh) &&
                              (!string.IsNullOrWhiteSpace(en) || !string.IsNullOrWhiteSpace(enUs) ||
                               !string.IsNullOrWhiteSpace(enEu) || !string.IsNullOrWhiteSpace(ru)),
                    IsBuiltIn = false
                });
            }
        }

        return result;
    }

    private static string TryReadString(JsonElement obj, string name)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                return (prop.Value.GetString() ?? string.Empty).Trim();
            }
        }
        return string.Empty;
    }

    public string? RestoreDefault(string? path)
    {
        var backup = CreateBackup(path);
        SaveDocument(path, CreateDefaultDocument());
        return backup;
    }

    public GlossaryMatcher BuildMatcher(IReadOnlyList<GlossaryTerm> terms) => new(terms);

    public (string Text, IReadOnlyDictionary<string, string> Tokens) ProtectTerms(string text, IReadOnlyList<GlossaryTerm> terms) =>
        BuildMatcher(terms).ProtectTerms(text);

    public IReadOnlyDictionary<string, string> FindRelevantTerms(
        IEnumerable<string> texts,
        IReadOnlyList<GlossaryTerm> terms,
        int maxTerms = 40) =>
        BuildMatcher(terms).FindRelevantTerms(texts, maxTerms);

    public string RestoreTerms(string text, IReadOnlyDictionary<string, string> tokens)
    {
        if (tokens.Count == 0 || string.IsNullOrEmpty(text))
        {
            return text;
        }

        foreach (var pair in tokens)
        {
            text = RuntimeCompatibility.Replace(text, pair.Key, pair.Value, StringComparison.Ordinal);
        }
        return text;
    }

    public bool ValidateTokens(string text, IReadOnlyDictionary<string, string> tokens) =>
        tokens.Keys.All(x => RuntimeCompatibility.Contains(text, x, StringComparison.Ordinal));

    public static void ExportCsv(string filePath, GlossaryDocument document)
    {
        var categoryMap = BuildCategoryLookupSafe(document.Categories);
        var sb = new StringBuilder();
        sb.AppendLine("分类,中文,通用英文,美标英文,欧标英文,俄文,优先级,启用");
        foreach (var term in document.Terms)
        {
            var categoryName = categoryMap.TryGetValue(term.CategoryId, out var catObj) ? catObj.Name : "未分类";
            sb.Append(EscapeCsv(categoryName)).Append(',');
            sb.Append(EscapeCsv(term.Zh)).Append(',');
            sb.Append(EscapeCsv(term.En)).Append(',');
            sb.Append(EscapeCsv(term.EnUs)).Append(',');
            sb.Append(EscapeCsv(term.EnEu)).Append(',');
            sb.Append(EscapeCsv(term.Ru)).Append(',');
            sb.Append(term.Priority).Append(',');
            sb.AppendLine(term.Enabled ? "true" : "false");
        }
        File.WriteAllText(filePath, sb.ToString(), new UTF8Encoding(true));
    }

    public static GlossaryDocument ImportCsv(string filePath)
    {
        var lines = File.ReadAllLines(filePath, Encoding.UTF8);
        var document = new GlossaryDocument { SchemaVersion = 2 };
        var categoryByName = new Dictionary<string, GlossaryCategory>(StringComparer.OrdinalIgnoreCase);

        var startRow = 0;
        var hasStandardColumns = false;
        if (lines.Length > 0 && (RuntimeCompatibility.Contains(lines[0], "中文", StringComparison.OrdinalIgnoreCase) ||
                                 RuntimeCompatibility.Contains(lines[0], "zh", StringComparison.OrdinalIgnoreCase)))
        {
            startRow = 1;
            hasStandardColumns = RuntimeCompatibility.Contains(lines[0], "美标", StringComparison.OrdinalIgnoreCase) ||
                                 RuntimeCompatibility.Contains(lines[0], "enUs", StringComparison.OrdinalIgnoreCase);
        }

        for (var i = startRow; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = ParseCsvLine(line);
            if (fields.Count < 3) continue;

            var useExtended = hasStandardColumns || fields.Count >= 8;
            var catName = string.IsNullOrWhiteSpace(fields[0]) ? "导入词库" : fields[0].Trim();
            var zh = fields[1].Trim();
            var en = fields[2].Trim();
            string enUs = string.Empty;
            string enEu = string.Empty;
            string ru;
            int priority;
            bool enabled;

            if (useExtended)
            {
                enUs = fields.Count > 3 ? fields[3].Trim() : string.Empty;
                enEu = fields.Count > 4 ? fields[4].Trim() : string.Empty;
                ru = fields.Count > 5 ? fields[5].Trim() : string.Empty;
                priority = fields.Count > 6 && int.TryParse(fields[6].Trim(), out var parsedP) ? parsedP : 100;
                enabled = fields.Count <= 7 || !string.Equals(fields[7].Trim(), "false", StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                ru = fields.Count > 3 ? fields[3].Trim() : string.Empty;
                priority = fields.Count > 4 && int.TryParse(fields[4].Trim(), out var parsedPriority) ? parsedPriority : 100;
                enabled = fields.Count <= 5 || !string.Equals(fields[5].Trim(), "false", StringComparison.OrdinalIgnoreCase);
            }

            if (string.IsNullOrWhiteSpace(zh) && string.IsNullOrWhiteSpace(en) &&
                string.IsNullOrWhiteSpace(enUs) && string.IsNullOrWhiteSpace(enEu) && string.IsNullOrWhiteSpace(ru))
            {
                continue;
            }

            if (!categoryByName.TryGetValue(catName, out var category))
            {
                category = new GlossaryCategory
                {
                    Id = "csv-" + (categoryByName.Count + 1),
                    Name = catName,
                    SortOrder = (categoryByName.Count + 1) * 10,
                    Enabled = true,
                    IsBuiltIn = false
                };
                categoryByName[catName] = category;
                document.Categories.Add(category);
            }

            document.Terms.Add(new GlossaryEntry
            {
                Id = $"{category.Id}-{document.Terms.Count + 1:D4}",
                CategoryId = category.Id,
                Zh = zh,
                En = en,
                EnUs = enUs,
                EnEu = enEu,
                Ru = ru,
                Priority = priority,
                Enabled = enabled && !string.IsNullOrWhiteSpace(zh) &&
                          (!string.IsNullOrWhiteSpace(en) || !string.IsNullOrWhiteSpace(enUs) ||
                           !string.IsNullOrWhiteSpace(enEu) || !string.IsNullOrWhiteSpace(ru))
            });
        }

        return document;
    }

    /// <summary>
    /// 安全增量合并内置词库更新（例如老用户升级后自动补充美标/欧标专项分类及差异词 enUs/enEu）：
    /// - 仅对包含内置词条或 BuiltinVersion 的用户词库生效（不污染独立测试/纯自定义词库）；
    /// - 仅追加尚不存在的内置分类/词条，并为仍为空的内置词条补填 enUs/enEu；
    /// - 绝不覆盖用户手动修改过的内容、禁用状态或自定义词条。
    /// </summary>
    public bool TryMergeBuiltinUpdates(GlossaryDocument userDoc)
    {
        var isBuiltinDerived = !string.IsNullOrWhiteSpace(userDoc.BuiltinVersion) ||
                               userDoc.Categories.Any(c => c.IsBuiltIn) ||
                               userDoc.Terms.Any(t => t.IsBuiltIn) ||
                               (userDoc.Terms.Count >= 1000 &&
                                userDoc.Categories.Any(c => c.Name == "建筑专业") &&
                                userDoc.Categories.Any(c => c.Name == "结构专业"));
        if (!isBuiltinDerived)
        {
            return false;
        }

        var builtin = CreateDefaultDocument();
        if (builtin.Terms.Count == 0 ||
            string.Equals(userDoc.BuiltinVersion, builtin.BuiltinVersion, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var changed = false;
        var existingCatIds = new HashSet<string>(userDoc.Categories.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        var existingCatNames = new HashSet<string>(userDoc.Categories.Select(c => c.Name ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        foreach (var cat in builtin.Categories)
        {
            if (!existingCatIds.Contains(cat.Id) && !existingCatNames.Contains(cat.Name))
            {
                existingCatIds.Add(cat.Id);
                existingCatNames.Add(cat.Name);
                userDoc.Categories.Add(new GlossaryCategory
                {
                    Id = cat.Id,
                    ParentId = cat.ParentId,
                    Name = cat.Name,
                    Enabled = cat.Enabled,
                    SortOrder = cat.SortOrder,
                    IsBuiltIn = true
                });
                changed = true;
            }
        }

        var userTermsById = new Dictionary<string, GlossaryEntry>(StringComparer.OrdinalIgnoreCase);
        var userTermsByZh = new Dictionary<string, GlossaryEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in userDoc.Terms)
        {
            if (!string.IsNullOrWhiteSpace(t.Id) && !userTermsById.ContainsKey(t.Id))
            {
                userTermsById[t.Id] = t;
            }
            var zhKey = (t.Zh ?? string.Empty).Trim();
            if (zhKey.Length > 0 && !userTermsByZh.ContainsKey(zhKey))
            {
                userTermsByZh[zhKey] = t;
            }
        }

        foreach (var bt in builtin.Terms)
        {
            GlossaryEntry? existing = null;
            if (!userTermsById.TryGetValue(bt.Id, out existing))
            {
                var btZh = (bt.Zh ?? string.Empty).Trim();
                if (btZh.Length > 0)
                {
                    userTermsByZh.TryGetValue(btZh, out existing);
                }
            }

            if (existing is not null)
            {
                if (string.IsNullOrWhiteSpace(existing.EnUs) && !string.IsNullOrWhiteSpace(bt.EnUs))
                {
                    existing.EnUs = bt.EnUs;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(existing.EnEu) && !string.IsNullOrWhiteSpace(bt.EnEu))
                {
                    existing.EnEu = bt.EnEu;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(existing.Ru) && !string.IsNullOrWhiteSpace(bt.Ru))
                {
                    existing.Ru = bt.Ru;
                    changed = true;
                }
            }
            else
            {
                var builtinCatName = builtin.Categories.FirstOrDefault(bc => bc.Id == bt.CategoryId)?.Name;
                var matchedCat = !string.IsNullOrWhiteSpace(builtinCatName)
                    ? userDoc.Categories.FirstOrDefault(c => string.Equals(c.Name, builtinCatName, StringComparison.OrdinalIgnoreCase))
                    : null;
                var targetCatId = existingCatIds.Contains(bt.CategoryId)
                    ? bt.CategoryId
                    : matchedCat?.Id ?? bt.CategoryId;
                var added = new GlossaryEntry
                {
                    Id = bt.Id,
                    CategoryId = targetCatId,
                    Zh = bt.Zh ?? string.Empty,
                    En = bt.En,
                    EnUs = bt.EnUs,
                    EnEu = bt.EnEu,
                    Ru = bt.Ru,
                    Priority = bt.Priority,
                    Enabled = bt.Enabled,
                    IsBuiltIn = true
                };
                userDoc.Terms.Add(added);
                userTermsById[bt.Id] = added;
                var addedZh = (added.Zh ?? string.Empty).Trim();
                if (addedZh.Length > 0 && !userTermsByZh.ContainsKey(addedZh))
                {
                    userTermsByZh[addedZh] = added;
                }
                changed = true;
            }
        }

        if (userDoc.SchemaVersion < builtin.SchemaVersion)
        {
            userDoc.SchemaVersion = builtin.SchemaVersion;
            changed = true;
        }

        if (!string.Equals(userDoc.BuiltinVersion, builtin.BuiltinVersion, StringComparison.Ordinal))
        {
            userDoc.BuiltinVersion = builtin.BuiltinVersion;
            changed = true;
        }
        return changed;
    }

    private void EnsureUserDocument(string resolvedPath)
    {
        if (File.Exists(resolvedPath))
        {
            try
            {
                var info = new FileInfo(resolvedPath);
                if (info.Length > 10)
                {
                    return;
                }
            }
            catch
            {
                return;
            }
        }

        var document = CreateDefaultDocument();
        SaveDocument(resolvedPath, document);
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

    internal static string? FindBuiltinPath()
    {
        var baseDirectories = new List<string>();
        var assemblyDir = Path.GetDirectoryName(typeof(GlossaryService).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(assemblyDir))
        {
            baseDirectories.Add(assemblyDir);
        }
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory) &&
            !baseDirectories.Any(d => string.Equals(d, AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase)))
        {
            baseDirectories.Add(AppContext.BaseDirectory);
        }

        foreach (var dir in baseDirectories)
        {
            foreach (var candidate in BuiltinCandidates)
            {
                var path = Path.Combine(dir, candidate);
                if (File.Exists(path)) return path;
            }
        }

        return null;
    }

    private static Dictionary<string, GlossaryCategory> BuildCategoryLookupSafe(IReadOnlyList<GlossaryCategory> categories)
    {
        var map = new Dictionary<string, GlossaryCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in categories)
        {
            if (cat is not null && !string.IsNullOrWhiteSpace(cat.Id) && !map.ContainsKey(cat.Id))
            {
                map[cat.Id] = cat;
            }
        }
        return map;
    }

    private static HashSet<string> GetEffectivelyEnabledCategoryIds(IReadOnlyList<GlossaryCategory> categories)
    {
        var byId = BuildCategoryLookupSafe(categories);
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var category in categories)
        {
            var current = category;
            var allEnabled = true;
            var guard = 0;
            while (current is not null && guard++ < 64)
            {
                if (!current.Enabled)
                {
                    allEnabled = false;
                    break;
                }

                if (string.IsNullOrWhiteSpace(current.ParentId) || !byId.TryGetValue(current.ParentId!, out current))
                {
                    break;
                }
            }

            if (allEnabled)
            {
                enabled.Add(category.Id);
            }
        }

        return enabled;
    }

    private static bool IsSupportedLanguage(string language) =>
        string.Equals(language, "zh", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase);

    private static string GetLanguageField(GlossaryEntry entry, string language, string drawingStandard)
    {
        if (string.Equals(language, "en", StringComparison.OrdinalIgnoreCase))
        {
            if (drawingStandard == DrawingStandards.Us && !string.IsNullOrWhiteSpace(entry.EnUs))
            {
                return entry.EnUs;
            }
            if (drawingStandard == DrawingStandards.Eu && !string.IsNullOrWhiteSpace(entry.EnEu))
            {
                return entry.EnEu;
            }
            return entry.En;
        }
        if (string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase)) return entry.Ru;
        return entry.Zh;
    }

    private static GlossaryDocument MigrateLegacy(string json)
    {
        var old = JsonSerializer.Deserialize<List<GlossaryTerm>>(json, AppSettings.JsonOptions) ?? new();
        var category = new GlossaryCategory { Id = "legacy-import", Name = "未分类/旧版导入", IsBuiltIn = false };
        return new GlossaryDocument
        {
            Categories = new List<GlossaryCategory> { category },
            Terms = old.Select((x, i) => new GlossaryEntry
            {
                Id = $"legacy-{i + 1:0000}",
                CategoryId = category.Id,
                Zh = x.Source,
                En = x.Target,
                Priority = x.Priority,
                Enabled = x.Enabled
            }).ToList()
        };
    }

    private static GlossaryDocument CreateEmptyDocument() => new();

    private static string EscapeCsv(string? value)
    {
        var s = value ?? string.Empty;
        if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
        {
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        return s;
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch == '"')
            {
                inQuotes = true;
            }
            else if (ch == ',')
            {
                result.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        result.Add(current.ToString());
        return result;
    }

    private sealed record CachedDocumentEntry(string Path, (DateTime LastWriteUtc, long Length) Stamp, GlossaryDocument Document);
    private sealed record CachedMatcherEntry((DateTime LastWriteUtc, long Length) Stamp, GlossaryMatcher Matcher);

    /// <summary>
    /// 基于首字符分桶 + 精确命中字典的高速术语匹配器。
    /// 自动跳过格式占位符，防止单字中文误匹配长句，并支持 0ms 本地精确词条秒译。
    /// </summary>
    public sealed class GlossaryMatcher
    {
        private readonly Dictionary<char, List<GlossaryTerm>> _buckets = new();
        private readonly Dictionary<string, GlossaryTerm> _exactLookup = new(StringComparer.OrdinalIgnoreCase);

        public GlossaryMatcher(IReadOnlyList<GlossaryTerm> terms)
        {
            foreach (var term in terms)
            {
                if (!term.Enabled || string.IsNullOrWhiteSpace(term.Source) || string.IsNullOrWhiteSpace(term.Target))
                {
                    continue;
                }

                var trimmedSource = term.Source.Trim();
                if (!_exactLookup.TryGetValue(trimmedSource, out var existingExact) || term.Priority > existingExact.Priority)
                {
                    _exactLookup[trimmedSource] = term;
                }

                var key = char.ToUpperInvariant(trimmedSource[0]);
                if (!_buckets.TryGetValue(key, out var list))
                {
                    list = new List<GlossaryTerm>();
                    _buckets[key] = list;
                }
                list.Add(term);
            }

            foreach (var list in _buckets.Values)
            {
                list.Sort((a, b) =>
                {
                    var lenCompare = b.Source.Length.CompareTo(a.Source.Length);
                    if (lenCompare != 0) return lenCompare;
                    var prioCompare = b.Priority.CompareTo(a.Priority);
                    if (prioCompare != 0) return prioCompare;
                    return string.Compare(a.Id, b.Id, StringComparison.Ordinal);
                });
            }
        }

        public bool IsEmpty => _buckets.Count == 0;

        /// <summary>
        /// 精确词条 0ms 本地快译（仅对无内嵌格式占位符、且整条文本完全命中启用的专业词条时生效，例如“办公室”“卫生间”“配电室”）。
        /// </summary>
        public bool TryExactMatch(string protectedText, out string translated)
        {
            translated = string.Empty;
            if (_exactLookup.Count == 0 || string.IsNullOrWhiteSpace(protectedText))
            {
                return false;
            }

            if (FormatTokenSpanRegex.IsMatch(protectedText) ||
                RuntimeCompatibility.Contains(protectedText, "[[T", StringComparison.Ordinal) ||
                RuntimeCompatibility.Contains(protectedText, "[[G", StringComparison.Ordinal))
            {
                return false;
            }

            var trimmed = protectedText.Trim();
            if (!_exactLookup.TryGetValue(trimmed, out var hit))
            {
                return false;
            }

            // 保留原文首尾空白
            var leadingLen = protectedText.Length - protectedText.TrimStart().Length;
            var trailingLen = protectedText.Length - protectedText.TrimEnd().Length;
            var leading = leadingLen > 0 ? protectedText.Substring(0, leadingLen) : string.Empty;
            var trailing = trailingLen > 0 ? protectedText.Substring(protectedText.Length - trailingLen) : string.Empty;
            translated = leading + hit.Target + trailing;
            return true;
        }

        public (string Text, IReadOnlyDictionary<string, string> Tokens) ProtectTerms(string text)
        {
            var emptyTokens = new Dictionary<string, string>(StringComparer.Ordinal);
            if (_buckets.Count == 0 || string.IsNullOrEmpty(text))
            {
                return (text, emptyTokens);
            }

            var accepted = FindNonOverlappingMatches(text);
            if (accepted.Count == 0)
            {
                return (text, emptyTokens);
            }

            var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
            var result = new StringBuilder(text.Length);
            var cursor = 0;
            var tokenIndex = 0;

            foreach (var match in accepted)
            {
                result.Append(text, cursor, match.Start - cursor);
                var token = $"[[T{tokenIndex++}]]";
                while (RuntimeCompatibility.Contains(text, token, StringComparison.Ordinal))
                {
                    token = $"[[G{tokenIndex++}]]";
                }
                result.Append(token);
                tokens[token] = match.Term.Target;
                cursor = match.Start + match.Length;
            }

            result.Append(text, cursor, text.Length - cursor);
            return (result.ToString(), tokens);
        }

        public IReadOnlyDictionary<string, string> FindRelevantTerms(IEnumerable<string> texts, int maxTerms = 40)
        {
            var hints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_buckets.Count == 0)
            {
                return hints;
            }

            foreach (var text in texts)
            {
                if (string.IsNullOrWhiteSpace(text)) continue;
                foreach (var match in FindNonOverlappingMatches(text))
                {
                    if (!hints.ContainsKey(match.Term.Source))
                    {
                        hints[match.Term.Source] = match.Term.Target;
                        if (hints.Count >= maxTerms)
                        {
                            return hints;
                        }
                    }
                }
            }

            return hints;
        }

        /// <summary>
        /// 供纯本地离线引擎使用的最长词优先非重叠匹配列表（保护 [[CAD_FMT_XXXX]] 格式码不被截断）。
        /// </summary>
        public IReadOnlyList<(int Start, int Length, GlossaryTerm Term)> FindOfflineMatches(string text, bool allowSingleCharCjk = false) =>
            FindNonOverlappingMatches(text, allowSingleCharCjk);

        private List<(int Start, int Length, GlossaryTerm Term)> FindNonOverlappingMatches(string text, bool allowSingleCharCjk = false)
        {
            var blockedSpans = GetProtectedSpans(text);
            var cleanVisible = FormatTokenSpanRegex.Replace(text, string.Empty).Trim();
            var candidates = new List<(int Start, int Length, GlossaryTerm Term)>();

            for (var i = 0; i < text.Length; i++)
            {
                if (IsInsideSpan(i, 1, blockedSpans))
                {
                    continue;
                }

                var key = char.ToUpperInvariant(text[i]);
                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    continue;
                }

                foreach (var term in bucket)
                {
                    var len = term.Source.Length;
                    if (i + len > text.Length)
                    {
                        continue;
                    }

                    // 单字中文词条（如“时/分/米/克/力/水/门”）默认禁止在长句中做子串替换，
                    // 仅当整个可见文字等于该单字（例如孤立标注“梁”“柱”“门”）或离线组合显式放行时才命中。
                    if (!allowSingleCharCjk && len == 1 && CadTextFilter.ContainsCjk(term.Source) &&
                        !string.Equals(cleanVisible, term.Source, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (string.Compare(text, i, term.Source, 0, len, StringComparison.OrdinalIgnoreCase) != 0)
                    {
                        continue;
                    }

                    // 2–3 位全大写英文缩写（如 DB、OC、EW、WC、MH、RC、PC）在长句中要求原文大写匹配，防止误命中 dB(分贝) 或普通英文介词
                    if (IsShortUpperAcronym(term.Source) &&
                        string.Compare(text, i, term.Source, 0, len, StringComparison.Ordinal) != 0)
                    {
                        continue;
                    }

                    if (IsInsideSpan(i, len, blockedSpans))
                    {
                        continue;
                    }

                    if (!HasBoundary(text, i, len))
                    {
                        continue;
                    }

                    candidates.Add((i, len, term));
                }
            }

            if (candidates.Count == 0)
            {
                return candidates;
            }

            var accepted = new List<(int Start, int Length, GlossaryTerm Term)>();
            foreach (var candidate in candidates
                         .OrderByDescending(x => x.Length)
                         .ThenByDescending(x => x.Term.Priority)
                         .ThenBy(x => x.Start))
            {
                if (accepted.Any(x => candidate.Start < x.Start + x.Length && x.Start < candidate.Start + candidate.Length))
                {
                    continue;
                }
                accepted.Add(candidate);
            }

            accepted.Sort((a, b) => a.Start.CompareTo(b.Start));
            return accepted;
        }

        private static List<(int Start, int End)> GetProtectedSpans(string text)
        {
            var spans = new List<(int Start, int End)>();
            foreach (Match match in FormatTokenSpanRegex.Matches(text))
            {
                spans.Add((match.Index, match.Index + match.Length));
            }
            return spans;
        }

        private static bool IsInsideSpan(int start, int length, List<(int Start, int End)> spans)
        {
            var end = start + length;
            foreach (var span in spans)
            {
                if (start < span.End && span.Start < end)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsShortUpperAcronym(string source)
        {
            if (source.Length < 2 || source.Length > 3) return false;
            foreach (var c in source)
            {
                if (c < 'A' || c > 'Z') return false;
            }
            return true;
        }

        private static bool HasBoundary(string text, int start, int length)
        {
            var source = text.Substring(start, length);
            var hasAsciiLetter = source.Any(c => c <= 127 && char.IsLetter(c));
            if (!hasAsciiLetter)
            {
                return true;
            }

            if (IsWordChar(source[0]))
            {
                var left = start == 0 ? '\0' : text[start - 1];
                if (IsWordChar(left)) return false;
            }

            if (IsWordChar(source[source.Length - 1]))
            {
                var right = start + length >= text.Length ? '\0' : text[start + length];
                if (IsWordChar(right)) return false;
            }

            return true;
        }

        // 严格限定 ASCII 字母/数字/下划线作为英文词边界，避免把紧邻汉字（如“采用C30混凝土”、“安装PVC管”）误判为英文单词内部字符
        private static bool IsWordChar(char c) =>
            (c >= 'A' && c <= 'Z') ||
            (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') ||
            c == '_';
    }
}

using Xunit;

namespace CadTranslate.Tests;

public sealed class MTextFormatProtectorTests
{
    [Fact]
    public void Protect_MultiLineMTextWithParagraphBreaks_DoesNotSwallowFollowingLines()
    {
        const string source = @"{\fSimSun|b0|i0;建筑设计总说明\P1.本工程位于济南市\P2.详见图纸}";

        var (protectedText, tokens) = MTextFormatProtector.Protect(source, isMText: true);

        Assert.Contains("建筑设计总说明", protectedText);
        Assert.Contains("1.本工程位于济南市", protectedText);
        Assert.Contains("2.详见图纸", protectedText);
        Assert.Equal(4, tokens.Count); // {\f...; , \P , \P , }

        var simulated = protectedText
            .Replace("建筑设计总说明", "General Architectural Notes")
            .Replace("1.本工程位于济南市", "1. This project is located in Jinan")
            .Replace("2.详见图纸", "2. Refer to drawings");

        Assert.True(MTextFormatProtector.TryRestore(simulated, tokens, out var restored, out var error));
        Assert.Null(error);
        Assert.Equal(@"{\fSimSun|b0|i0;General Architectural Notes\P1. This project is located in Jinan\P2. Refer to drawings}", restored);
    }

    [Fact]
    public void Protect_UnderlineOverlineNonBreakingSpaceAndEscapes_PreservesAllText()
    {
        const string source = @"\L地下室防水等级为一级\l，标高\~12.000m，路径\\测试\{括号\}";

        var (protectedText, tokens) = MTextFormatProtector.Protect(source, isMText: true);

        Assert.Contains("地下室防水等级为一级", protectedText);
        Assert.Contains("，标高", protectedText);
        Assert.Contains("12.000m，路径", protectedText);
        Assert.Contains("测试", protectedText);
        Assert.Contains("括号", protectedText);

        Assert.True(MTextFormatProtector.TryRestore(protectedText, tokens, out var restored, out _));
        Assert.Equal(source, restored);
    }

    [Fact]
    public void Protect_DbTextPercentAndUnicodeCodes_PreservesCodesWithoutTouchingBraces()
    {
        const string source = @"梁底标高%%p0.000，配筋%%13212@200，角度90\U+00B0 {注}";

        var (protectedText, tokens) = MTextFormatProtector.Protect(source, isMText: false);

        Assert.Contains("{注}", protectedText);
        Assert.DoesNotContain("%%p", protectedText);
        Assert.DoesNotContain("%%132", protectedText);
        Assert.DoesNotContain(@"\U+00B0", protectedText);
        Assert.True(MTextFormatProtector.TryRestore(protectedText, tokens, out var restored, out _));
        Assert.Equal(source, restored);
    }

    [Fact]
    public void Protect_DimensionOverride_ProtectsAutoMeasurementToken()
    {
        const string source = @"<>净宽\P(含粉刷)";
        var (protectedText, tokens) = MTextFormatProtector.Protect(source, isMText: true, isDimension: true);

        Assert.DoesNotContain("<>", protectedText);
        Assert.Contains("净宽", protectedText);
        Assert.Contains("(含粉刷)", protectedText);

        var translated = protectedText.Replace("净宽", " Clear Width").Replace("(含粉刷)", "(incl. plaster)");
        Assert.True(MTextFormatProtector.TryRestore(translated, tokens, out var restored, out _));
        Assert.Equal(@"<> Clear Width\P(incl. plaster)", restored);
    }

    [Fact]
    public void TryRestore_MissingToken_ReturnsFalseWithError()
    {
        var (_, tokens) = MTextFormatProtector.Protect(@"第一行\P第二行", isMText: true);
        Assert.False(MTextFormatProtector.TryRestore("Line 1 Line 2", tokens, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void HasUnsupportedSyntax_DetectsFieldsAndStacks()
    {
        Assert.True(MTextFormatProtector.HasUnsupportedSyntax(@"面积：%<\AcObjProp Object(%<\_ObjId 123>%).Area>%"));
        Assert.True(MTextFormatProtector.HasUnsupportedSyntax(@"公差 \S+0.5^-0.2;"));
        Assert.False(MTextFormatProtector.HasUnsupportedSyntax(@"{\fSimSun;普通设计说明\P第二行}"));
    }
}

public sealed class CadTextFilterTests
{
    [Theory]
    [InlineData("±0.000", false)]
    [InlineData("DN150", false)]
    [InlineData("KL-1(3) 300x600", false)]
    [InlineData("C30 / HRB400", false)]
    [InlineData("1:100", false)]
    [InlineData("HVAC ROOM", false)]
    [InlineData("防火门 FM1021", true)]
    [InlineData(@"{\fSimSun;建筑平面图\P比例1:100}", true)]
    public void NeedsTranslation_ZhSource_FiltersPureCodes(string content, bool expected)
    {
        Assert.Equal(expected, CadTextFilter.NeedsTranslation(content, isMText: true, sourceLanguage: "zh", skipCodes: true));
    }

    [Theory]
    [InlineData("DN150", false)]
    [InlineData("C30", false)]
    [InlineData("300x600mm", false)]
    [InlineData("15kW", false)]
    [InlineData("Fire Compartment", true)]
    [InlineData("Shear Wall Details", true)]
    public void NeedsTranslation_EnSource_FiltersPureEngineeringCodes(string content, bool expected)
    {
        Assert.Equal(expected, CadTextFilter.NeedsTranslation(content, isMText: false, sourceLanguage: "en", skipCodes: true));
    }

    [Fact]
    public void EstimateVisualWidth_CjkVsEnglish_ProducesRealisticRatio()
    {
        var zhWidth = CadTextFilter.EstimateVisualWidth("防火门", false);
        var enWidth = CadTextFilter.EstimateVisualWidth("Fire Door", false);
        var ratio = zhWidth / enWidth;
        Assert.InRange(ratio, 0.65, 0.90);
    }

    [Fact]
    public void FormatOutput_SupportsReplaceAndBilingualModes()
    {
        Assert.Equal("Fire Door", CadTextFilter.FormatOutput("防火门", "Fire Door", true, TranslationOutputModes.Replace));
        Assert.Equal(@"防火门\PFire Door", CadTextFilter.FormatOutput("防火门", "Fire Door", true, TranslationOutputModes.BilingualNewLine));
        Assert.Equal("防火门 / Fire Door", CadTextFilter.FormatOutput("防火门", "Fire Door", false, TranslationOutputModes.BilingualNewLine));
        Assert.Equal("防火门 / Fire Door", CadTextFilter.FormatOutput("防火门", "Fire Door", true, TranslationOutputModes.BilingualInline));
    }
}

[Collection("GlossaryStaticState")]
public sealed class GlossaryServiceTests
{
    [Fact]
    public void BuiltinGlossary_LoadsSuccessfullyFromAssemblyDirectory()
    {
        var service = new GlossaryService();
        var doc = service.CreateDefaultDocument();

        Assert.True(doc.Categories.Count >= 6);
        Assert.True(doc.Terms.Count > 5000);
        Assert.DoesNotContain(doc.Terms, t => t.Zh == "锡" && t.En == "Bin");
    }

    [Fact]
    public void Matcher_SingleCharCjkTerm_NeverCorruptsLongSentence()
    {
        var terms = new List<GlossaryTerm>
        {
            new("时", "Hour (h)", 100, true, "t1", "c1"),
            new("分", "Minute (min)", 100, true, "t2", "c1"),
            new("门", "Gate", 100, true, "t3", "c1"),
            new("防火分区", "Fire Compartment", 100, true, "t4", "c1")
        };
        var matcher = new GlossaryService.GlossaryMatcher(terms);

        // 长句中的“时”“分”绝不能被替换，但多字专业术语“防火分区”应准确命中
        var (protectedSentence, tokens) = matcher.ProtectTerms("施工时应按防火分区分别处理");
        Assert.DoesNotContain("Hour", string.Join(" ", tokens.Values));
        Assert.DoesNotContain("Minute", string.Join(" ", tokens.Values));
        Assert.Single(tokens);
        Assert.Equal("Fire Compartment", tokens.Values.Single());
        Assert.Contains("施工时应按[[T0]]分别处理", protectedSentence);

        // 孤立单字标注“门”仍允许命中
        var (_, singleTokens) = matcher.ProtectTerms("门");
        Assert.Single(singleTokens);
        Assert.Equal("Gate", singleTokens.Values.Single());
    }

    [Fact]
    public void ExtractActiveTerms_DisciplineBoostResolvesDuplicatesAndRespectsParentDisabled()
    {
        var doc = new GlossaryDocument
        {
            Categories = new List<GlossaryCategory>
            {
                new() { Id = "arch", Name = "建筑专业", Enabled = true },
                new() { Id = "elec", Name = "电气专业", Enabled = true },
                new() { Id = "elec-sub", ParentId = "elec", Name = "强电子类", Enabled = true },
                new() { Id = "disabled-parent", Name = "停用大类", Enabled = false },
                new() { Id = "disabled-child", ParentId = "disabled-parent", Name = "子类", Enabled = true }
            },
            Terms = new List<GlossaryEntry>
            {
                new() { Id = "a1", CategoryId = "arch", Zh = "瓦", En = "Tile", Priority = 100, Enabled = true },
                new() { Id = "e1", CategoryId = "elec-sub", Zh = "瓦", En = "Watt (W)", Priority = 100, Enabled = true },
                new() { Id = "e2", CategoryId = "elec", Zh = "配电箱", En = "Distribution Box", Ru = "Распределительный щит", Priority = 100, Enabled = true },
                new() { Id = "d1", CategoryId = "disabled-child", Zh = "废弃词条", En = "Deprecated", Priority = 100, Enabled = true }
            }
        };

        var service = new GlossaryService();
        var elecTerms = service.ExtractActiveTerms(doc, "zh", "en", EngineeringDisciplines.Electrical);
        Assert.DoesNotContain(elecTerms, t => t.Source == "废弃词条");
        Assert.Equal("Watt (W)", elecTerms.First(t => t.Source == "瓦").Target);

        // 俄语支持验证
        var ruTerms = service.ExtractActiveTerms(doc, "zh", "ru", EngineeringDisciplines.Electrical);
        Assert.Single(ruTerms);
        Assert.Equal("Распределительный щит", ruTerms[0].Target);
    }

    [Fact]
    public void CsvExportAndImport_RoundTripsCleanly()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cadtranslate-test-{Guid.NewGuid():N}.csv");
        try
        {
            var doc = new GlossaryDocument
            {
                Categories = new List<GlossaryCategory> { new() { Id = "c1", Name = "建筑专业" } },
                Terms = new List<GlossaryEntry>
                {
                    new() { Id = "1", CategoryId = "c1", Zh = "剪力墙", En = "Shear Wall, RC", Ru = "Стена жесткости", Priority = 120, Enabled = true }
                }
            };
            GlossaryService.ExportCsv(tempFile, doc);
            var imported = GlossaryService.ImportCsv(tempFile);

            Assert.Single(imported.Categories);
            Assert.Single(imported.Terms);
            Assert.Equal("Shear Wall, RC", imported.Terms[0].En);
            Assert.Equal("Стена жесткости", imported.Terms[0].Ru);
            Assert.Equal(120, imported.Terms[0].Priority);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ResolvePath_ExpandsEnvironmentVariablesAndHandlesEmpty()
    {
        var expanded = GlossaryService.ResolvePath(@"%AppData%\CadTranslate\glossary.json");
        Assert.DoesNotContain("%AppData%", expanded, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("glossary.json", expanded, StringComparison.OrdinalIgnoreCase);

        var fallback = GlossaryService.ResolvePath(string.Empty);
        Assert.EndsWith("glossary.json", fallback, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class ParagraphTaskBuilderTests
{
    [Fact]
    public void Build_TwoSideBySideColumns_DoesNotInterleave()
    {
        var items = new List<TextSpatialInfo>
        {
            new("L1", "DBText", "第一栏第一行说明", "第一栏第一行说明", "NOTE", "Standard", false, 0, 100, 3.0, 0),
            new("L2", "DBText", "第一栏第二行说明", "第一栏第二行说明", "NOTE", "Standard", false, 0, 95, 3.0, 0),
            new("R1", "DBText", "第二栏第一行说明", "第二栏第一行说明", "NOTE", "Standard", false, 500, 100, 3.0, 0),
            new("R2", "DBText", "第二栏第二行说明", "第二栏第二行说明", "NOTE", "Standard", false, 500, 95, 3.0, 0)
        };

        var batches = new ParagraphTaskBuilder().Build(items, x => x, maxEntitiesPerRequest: 8);

        Assert.Equal(2, batches.Count);
        Assert.Equal(new[] { "L1", "L2" }, batches[0].Items.Select(x => x.Handle).ToArray());
        Assert.Equal(new[] { "R1", "R2" }, batches[1].Items.Select(x => x.Handle).ToArray());
    }

    [Fact]
    public void Build_SameLineWithTinyYJitter_OrdersLeftToRight()
    {
        var items = new List<TextSpatialInfo>
        {
            new("RIGHT", "DBText", "右侧半句", "右侧半句", "A-TEXT", "Standard", false, 20, 100.05, 3.0, 0),
            new("LEFT", "DBText", "左侧半句", "左侧半句", "A-TEXT", "Standard", false, 0, 100.00, 3.0, 0)
        };

        var batches = new ParagraphTaskBuilder().Build(items, x => x, maxEntitiesPerRequest: 8);

        Assert.Single(batches);
        Assert.Equal(new[] { "LEFT", "RIGHT" }, batches[0].Items.Select(x => x.Handle).ToArray());
    }

    [Fact]
    public void Build_RespectsConfiguredBatchSize()
    {
        var items = Enumerable.Range(0, 7)
            .Select(i => new TextSpatialInfo($"H{i}", "DBText", $"说明条目第{i}行", $"说明条目第{i}行", "NOTE", "Standard", false, 0, 100 - i * 5, 3.0, 0))
            .ToList();

        var batches = new ParagraphTaskBuilder().Build(items, x => x, maxEntitiesPerRequest: 3);

        Assert.Equal(3, batches.Count);
        Assert.Equal(3, batches[0].Items.Count);
        Assert.Equal(3, batches[1].Items.Count);
        Assert.Single(batches[2].Items);
    }
}

public sealed class V083LayoutRegressionTests
{
    private static TextSpatialInfo Line(string h, string text, double x, double y, double w, double height = 3.0, string layer = "NOTE") =>
        new(h, "DBText", text, text, layer, "TSSD", false, x, y, height, 0,
            MeasuredWidth: w, HasBounds: true, MinU: x, MaxU: x + w, MinV: y - height, MaxV: y);

    [Theory]
    [InlineData(TranslationMode.DesignNote)]
    [InlineData(TranslationMode.NormalText)]
    public void TwoColumnNotes_SameBaselinesNarrowGutter_StaySeparate(TranslationMode mode)
    {
        var items = new List<TextSpatialInfo>
        {
            Line("L1", "1.本工程结构安全等级为二级，设计使用年限50年；", 0, 100, 85),
            Line("L2", "2.抗震设防烈度7度，设计基本地震加速度0.10g；", 0, 94, 85),
            Line("R1", "5.混凝土强度等级详见各层结构平面图；", 105, 100, 85),
            Line("R2", "6.钢筋采用HRB400级，保护层厚度详见总说明；", 105, 94, 85),
        };

        var clusters = new ParagraphTaskBuilder().BuildClusters(items, x => x, mode);

        Assert.Equal(2, clusters.Count);
        Assert.Equal(new[] { "L1", "L2" }, clusters[0].Items.Select(x => x.Handle).ToArray());
        Assert.Equal(new[] { "R1", "R2" }, clusters[1].Items.Select(x => x.Handle).ToArray());
    }

    [Fact]
    public void TwoColumnNotes_WithSpanningTitle_SplitIntoTitleAndColumns()
    {
        var items = new List<TextSpatialInfo>
        {
            Line("T", "结构设计总说明（一）及构造通用做法", 0, 108, 190, 3.6),
            Line("L1", "1.本工程结构安全等级为二级；", 0, 100, 85),
            Line("L2", "2.抗震设防烈度为7度；", 0, 94, 85),
            Line("R1", "5.混凝土强度等级详见平面图；", 105, 100, 85),
            Line("R2", "6.钢筋采用HRB400级；", 105, 94, 85),
        };

        var clusters = new ParagraphTaskBuilder().BuildClusters(items, x => x, TranslationMode.DesignNote);

        Assert.Equal(3, clusters.Count);
        Assert.Contains(clusters, c => c.Items.Select(x => x.Handle).SequenceEqual(new[] { "T" }));
        Assert.Contains(clusters, c => c.Items.Select(x => x.Handle).SequenceEqual(new[] { "L1", "L2" }));
        Assert.Contains(clusters, c => c.Items.Select(x => x.Handle).SequenceEqual(new[] { "R1", "R2" }));
    }

    [Fact]
    public void NormalMode_StackedShortRoomLabels_AreNotMerged()
    {
        var items = new List<TextSpatialInfo>
        {
            Line("A", "卫生间", 0, 100, 16),
            Line("B", "储藏室", 0, 94, 16),
        };

        var block = ParagraphMerger.TryBuildMergedBlock(items, x => x, TranslationMode.NormalText, mergeBrokenLinesInNormalMode: true);
        Assert.Null(block);
    }

    [Fact]
    public void DesignNotePlan_AbsorbsInColumnNumbersButLeavesOutsideCodes()
    {
        var items = new List<(TextSpatialInfo Info, bool Pending)>
        {
            (Line("N0", "Notes:", 0, 106, 18), false),                      // 栏内英文标题 → 吸收
            (Line("N1", "1.", 0, 100, 5), false),                           // 栏内独立编号 → 吸收
            (Line("B1", "本图应与国标图集配合使用；", 7, 100, 70), true),
            (Line("B2", "未注明处梁顶标高均为结构标高。", 7, 94, 78), true),
            (Line("X1", "3.260", 92, 88, 14), false),                       // 栏外右下角标高 → 不吸收
        };

        var plan = TranslationPlanner.Plan(
            items,
            x => x.Info,
            x => x.Pending,
            TranslationMode.DesignNote,
            mergeBrokenLinesInNormalMode: true);

        var merged = Assert.Single(plan.Clusters, c => c.MergedBlock is not null);
        var absorbed = merged.MergedBlock!.Items.Select(x => x.Info.Handle).ToList();
        Assert.Contains("N0", absorbed);
        Assert.Contains("N1", absorbed);
        Assert.DoesNotContain("X1", absorbed);
        Assert.Equal(1, plan.SkippedCount);
    }
}

[Collection("GlossaryStaticState")]
public sealed class V083RobustnessTests
{
    [Fact]
    public async Task TestConnection_GatewayWithoutJsonObject_SucceedsAfterFallbackEvenWithZeroRetries()
    {
        var port = GetFreePort();
        var prefix = $"http://127.0.0.1:{port}/";
        using var listener = new System.Net.HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        var calls = 0;

        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                System.Net.HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { break; }
                Interlocked.Increment(ref calls);
                var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                string resp;
                if (body.Contains("response_format"))
                {
                    ctx.Response.StatusCode = 400;
                    resp = "{\"error\":{\"message\":\"response_format json_object is not supported\"}}";
                }
                else
                {
                    ctx.Response.StatusCode = 200;
                    resp = "{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"{\\\"results\\\":[{\\\"id\\\":\\\"probe-1\\\",\\\"translatedText\\\":\\\"Architectural Floor Plan\\\",\\\"status\\\":\\\"success\\\"}]}\"}}]}";
                }
                var bytes = System.Text.Encoding.UTF8.GetBytes(resp);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        var settings = new AppSettings
        {
            Provider = new ProviderSettings
            {
                Type = "openai-compatible",
                Endpoint = prefix + "v1/chat/completions",
                Model = "local-model",
                ApiKeyEnvironmentVariable = "CAD_TRANSLATE_TEST_NONEXISTENT"
            },
            Privacy = new PrivacySettings { AllowOnlineTranslation = true }
        };

        var result = await RestTranslationProvider.TestConnectionAsync(settings, null, CancellationToken.None);
        listener.Stop();

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, calls);
        Assert.Equal("Architectural Floor Plan", result.SampleTranslation);
    }

    [Fact]
    public void CorruptUserGlossary_IsBackedUpAndReportedInsteadOfSilentlyReplaced()
    {
        GlossaryService.InvalidateCache();
        var tempFile = Path.Combine(Path.GetTempPath(), $"cadtranslate-corrupt-{Guid.NewGuid():N}.json");
        var backupDir = Path.Combine(AppSettings.AppDirectory, "backups");
        var existingBackups = Directory.Exists(backupDir)
            ? new HashSet<string>(Directory.GetFiles(backupDir), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            File.WriteAllText(tempFile, "{ \"categories\": [ { \"id\": \"broken\" ");  // 截断的 JSON
            var doc = new GlossaryService().LoadDocument(tempFile);

            Assert.True(doc.Terms.Count > 5000);                                  // 本次临时使用内置词库
            Assert.NotNull(GlossaryService.LastLoadWarning);
            Assert.Contains("备份", GlossaryService.LastLoadWarning);
            var newBackups = Directory.GetFiles(backupDir).Where(f => !existingBackups.Contains(f)).ToList();
            Assert.Contains(newBackups, f => Path.GetFileName(f).StartsWith("glossary.corrupt-", StringComparison.OrdinalIgnoreCase));
            Assert.StartsWith("{ \"categories\": [ { \"id\": \"broken\"", File.ReadAllText(tempFile)); // 原文件未被改动
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            if (Directory.Exists(backupDir))
            {
                foreach (var f in Directory.GetFiles(backupDir).Where(f => !existingBackups.Contains(f)))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public void WithLanguagePair_PreservesEveryOtherSetting()
    {
        var original = new AppSettings
        {
            Provider = new ProviderSettings { Endpoint = "https://api.deepseek.com", Model = "deepseek-flash", TimeoutSeconds = 77, Temperature = 0.3 },
            Translation = new TranslationSettings { BatchSize = 17, MaxConcurrentRequests = 6, PreviewBeforeApply = true, MergeBrokenLinesInNormalMode = false, Discipline = EngineeringDisciplines.Structure },
            Layout = new LayoutSettings { EnableNormalTextAutoFit = false, DbTextMinimumScale = 0.55 },
            Privacy = new PrivacySettings { AllowOnlineTranslation = true },
            GlossaryPath = @"D:\custom\glossary.json"
        };

        var switched = AppSettings.WithLanguagePair(original, "en", "zh", TranslationOutputModes.BilingualNewLine);

        Assert.Equal("en", switched.Provider.SourceLanguage);
        Assert.Equal("zh", switched.Provider.TargetLanguage);
        Assert.Equal(TranslationOutputModes.BilingualNewLine, switched.Translation.OutputMode);
        Assert.Equal("deepseek-flash", switched.Provider.Model);
        Assert.Equal(77, switched.Provider.TimeoutSeconds);
        Assert.Equal(0.3, switched.Provider.Temperature);
        Assert.Equal(17, switched.Translation.BatchSize);
        Assert.Equal(6, switched.Translation.MaxConcurrentRequests);
        Assert.True(switched.Translation.PreviewBeforeApply);
        Assert.False(switched.Translation.MergeBrokenLinesInNormalMode);
        Assert.Equal(EngineeringDisciplines.Structure, switched.Translation.Discipline);
        Assert.False(switched.Layout.EnableNormalTextAutoFit);
        Assert.Equal(0.55, switched.Layout.DbTextMinimumScale);
        Assert.True(switched.Privacy.AllowOnlineTranslation);
        Assert.Equal(@"D:\custom\glossary.json", switched.GlossaryPath);
    }

    [Theory]
    [InlineData(@"{\fSimSun;建筑设计说明}", true)]
    [InlineData(@"普通文字 \{字面花括号\}", true)]
    [InlineData(@"{\fSimSun;第一行", false)]
    [InlineData(@"第二行}", false)]
    [InlineData(@"路径\\{a}", true)]
    public void HasBalancedBraces_IgnoresEscapedBraces(string content, bool expected)
    {
        Assert.Equal(expected, MTextFormatProtector.HasBalancedBraces(content));
    }

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}

public sealed class ProviderTests
{
    [Theory]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/chat/completions", "https://api.deepseek.com/chat/completions")]
    [InlineData("https://myres.openai.azure.com/openai/deployments/gpt4/chat/completions?api-version=2024-06-01", "https://myres.openai.azure.com/openai/deployments/gpt4/chat/completions?api-version=2024-06-01")]
    [InlineData("http://127.0.0.1:11434/v1", "http://127.0.0.1:11434/v1/chat/completions")]
    public void NormalizeChatCompletionsEndpoint_HandlesStandardLocalAndAzureUrls(string input, string expected)
    {
        Assert.Equal(expected, OpenAiCompatibleTranslationProvider.NormalizeChatCompletionsEndpoint(input));
    }

    [Fact]
    public void BuildSystemPrompt_ReflectsDirectionDisciplineAndFormatTokens()
    {
        var prompt = OpenAiCompatibleTranslationProvider.BuildSystemPrompt("en", "zh", EngineeringDisciplines.Hvac);
        Assert.Contains("from professional English into concise, accurate, idiomatic Simplified Chinese", prompt);
        Assert.Contains("HVAC", prompt);
        Assert.Contains("[[CAD_FMT_0000]]", prompt);
    }

    [Fact]
    public void ParseResponseText_HandlesFencedJsonAndGatewayErrors()
    {
        const string fencedEnvelope = """
        {
          "choices": [
            {
              "message": {
                "content": "Here is the JSON:\n```json\n{\"results\":[{\"id\":\"1A\",\"translatedText\":\"Shear Wall\",\"status\":\"success\"}]}\n```"
              }
            }
          ]
        }
        """;

        var items = OpenAiCompatibleTranslationProvider.ParseResponseText(fencedEnvelope);
        Assert.Single(items);
        Assert.Equal("1A", items[0].Id);
        Assert.Equal("Shear Wall", items[0].TranslatedText);
        Assert.True(items[0].Success);

        const string errorEnvelope = """{"error":{"message":"Invalid API key"}}""";
        var ex = Assert.Throws<InvalidOperationException>(() => OpenAiCompatibleTranslationProvider.ParseResponseText(errorEnvelope));
        Assert.Contains("Invalid API key", ex.Message);
    }

    [Fact]
    public void ValidateAndGetApiKey_AllowsLoopbackWithoutKey()
    {
        var settings = new AppSettings
        {
            Provider = new ProviderSettings
            {
                Type = "openai-compatible",
                Endpoint = "http://127.0.0.1:11434/v1/chat/completions",
                Model = "qwen2.5:14b",
                ApiKeyEnvironmentVariable = "CAD_TRANSLATE_NONEXISTENT_TEST_KEY"
            },
            Privacy = new PrivacySettings { AllowOnlineTranslation = true }
        };

        var key = ProviderValidation.ValidateAndGetApiKey(settings);
        Assert.Null(key);
    }

    [Fact]
    public void BuildModelsEndpoints_HandlesOpenAiDeepSeekAzureAndOllama()
    {
        var openai = OpenAiCompatibleTranslationProvider.BuildModelsEndpoints("https://api.openai.com/v1/chat/completions");
        Assert.Contains("https://api.openai.com/v1/models", openai);

        var deepseek = OpenAiCompatibleTranslationProvider.BuildModelsEndpoints("https://api.deepseek.com/chat/completions");
        Assert.Contains("https://api.deepseek.com/models", deepseek);
        Assert.Contains("https://api.deepseek.com/v1/models", deepseek);

        var ollama = OpenAiCompatibleTranslationProvider.BuildModelsEndpoints("http://127.0.0.1:11434/v1/chat/completions");
        Assert.Contains("http://127.0.0.1:11434/v1/models", ollama);
        Assert.Contains("http://127.0.0.1:11434/api/tags", ollama);

        var azure = OpenAiCompatibleTranslationProvider.BuildModelsEndpoints("https://demo.openai.azure.com/openai/deployments/gpt4/chat/completions?api-version=2024-06-01");
        Assert.Contains("https://demo.openai.azure.com/openai/deployments/gpt4/models?api-version=2024-06-01", azure);
    }

    [Fact]
    public void ParseModelListJson_ParsesOpenAiAndOllamaAndSortsChatModelsFirst()
    {
        const string openAiJson = """
        {
          "object": "list",
          "data": [
            { "id": "text-embedding-3-large" },
            { "id": "whisper-1" },
            { "id": "gpt-4o-mini" },
            { "id": "deepseek-chat" },
            { "id": "gpt-4o-mini" }
          ]
        }
        """;

        var openAiModels = OpenAiCompatibleTranslationProvider.ParseModelListJson(openAiJson);
        Assert.Equal(4, openAiModels.Count);
        Assert.True(openAiModels.ToList().IndexOf("deepseek-chat") < openAiModels.ToList().IndexOf("text-embedding-3-large"));
        Assert.True(openAiModels.ToList().IndexOf("gpt-4o-mini") < openAiModels.ToList().IndexOf("whisper-1"));

        const string ollamaJson = """
        {
          "models": [
            { "name": "nomic-embed-text:latest" },
            { "name": "qwen2.5:14b" }
          ]
        }
        """;

        var ollamaModels = OpenAiCompatibleTranslationProvider.ParseModelListJson(ollamaJson);
        Assert.Equal(2, ollamaModels.Count);
        Assert.Equal("qwen2.5:14b", ollamaModels[0]);
    }
}

[Collection("GlossaryStaticState")]
public sealed class V081FeaturesTests
{
    [Fact]
    public void EmbeddedGlossary_HydratesEmptyUserFileAndSupportsZhToRu()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"cadtranslate-empty-{Guid.NewGuid():N}.json");
        try
        {
            // 模拟 V0.7.0 遗留的空词库文件
            File.WriteAllText(tempFile, """{"schemaVersion":1,"builtinVersion":"","categories":[],"terms":[]}""");
            var service = new GlossaryService();
            var doc = service.LoadDocument(tempFile);

            Assert.Equal(9, doc.Categories.Count);
            Assert.True(doc.Terms.Count >= 6100);

            // 验证中俄专用词条已启用
            var ruTerms = service.ExtractActiveTerms(doc, "zh", "ru");
            Assert.True(ruTerms.Count > 300);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public void ParseDocumentJson_SupportsUploadedCategoryDictionaryFormat()
    {
        const string json = """
        {
          "categories": {
            "建筑专业": [
              { "zh": "建筑平面图", "en": "Architectural Floor Plan" },
              { "zh": "水泥厂", "en": "", "ru": "цементный завод" }
            ]
          }
        }
        """;

        var doc = GlossaryService.ParseDocumentJson(json);
        Assert.Single(doc.Categories);
        Assert.Equal("建筑专业", doc.Categories[0].Name);
        Assert.Equal(2, doc.Terms.Count);
        Assert.All(doc.Terms, t => Assert.True(t.Enabled));
    }

    [Fact]
    public void GlossaryMatcher_TryExactMatch_ResolvesCleanTermAndSkipsFormattedText()
    {
        var terms = new List<GlossaryTerm>
        {
            new("办公室", "Office", 100, true, "1", "c1"),
            new("消防水泵房", "Fire Pump Room", 150, true, "2", "c2")
        };
        var matcher = new GlossaryService.GlossaryMatcher(terms);

        Assert.True(matcher.TryExactMatch("  办公室  ", out var hit));
        Assert.Equal("  Office  ", hit);

        Assert.False(matcher.TryExactMatch("办公室装修说明", out _));
        Assert.False(matcher.TryExactMatch("[[CAD_FMT_0000]]办公室", out _));
    }

    [Fact]
    public void ParagraphMerger_JoinsBrokenSentenceLinesAndPreservesNumberedItems()
    {
        var lines = new[]
        {
            "注：",
            "1.本图应与国标图集(22G101-1)",
            "配合使用，未注明处梁均居中；",
            "2.未注明处梁顶标高均为3.260，",
            "图中相对标高均以此为准。"
        };

        var merged = ParagraphMerger.MergeLineTexts(lines);
        Assert.Equal(
            @"注：\P1.本图应与国标图集(22G101-1)配合使用，未注明处梁均居中；\P2.未注明处梁顶标高均为3.260，图中相对标高均以此为准。",
            merged);
    }

    [Fact]
    public void ParagraphMerger_DesignNoteColumn_ComputesExactColumnWidthAndRowCount()
    {
        var items = new List<TextSpatialInfo>
        {
            new("H0", "DBText", "注：", "注：", "S-TEXT", "TSSD", false, 0, 100, 3.0, 0, MeasuredWidth: 9, HasBounds: true, MinU: 0, MaxU: 9, MinV: 97, MaxV: 100),
            new("H1", "DBText", "1.本图应与国标图集配合使用；", "1.本图应与国标图集配合使用；", "S-TEXT", "TSSD", false, 0, 94, 3.0, 0, MeasuredWidth: 80, HasBounds: true, MinU: 0, MaxU: 80, MinV: 91, MaxV: 94),
            new("H2", "DBText", "2.未尽事宜详见结构设计总说明。", "2.未尽事宜详见结构设计总说明。", "S-TEXT", "TSSD", false, 0, 88, 3.0, 0, MeasuredWidth: 86, HasBounds: true, MinU: 0, MaxU: 86, MinV: 85, MaxV: 88)
        };

        var block = ParagraphMerger.TryBuildMergedBlock(items, x => x, TranslationMode.DesignNote);

        Assert.NotNull(block);
        Assert.Equal(3, block!.VisualRowCount);
        Assert.InRange(block.ColumnWidth, 86.0, 92.0);
        Assert.Equal(@"注：\P1.本图应与国标图集配合使用；\P2.未尽事宜详见结构设计总说明。", block.MergedRawMText);
    }

    [Fact]
    public void ParagraphMerger_NormalMode_MergesBrokenTwoLineDbTextIntoSingleSentence()
    {
        var items = new List<TextSpatialInfo>
        {
            new("A1", "DBText", "本工程抗震设防烈度为7度，设计", "本工程抗震设防烈度为7度，设计", "S-TEXT", "TSSD", false, 0, 100, 3.0, 0, MeasuredWidth: 70, HasBounds: true, MinU: 0, MaxU: 70, MinV: 97, MaxV: 100),
            new("A2", "DBText", "基本地震加速度值为0.10g。", "基本地震加速度值为0.10g。", "S-TEXT", "TSSD", false, 0, 95, 3.0, 0, MeasuredWidth: 60, HasBounds: true, MinU: 0, MaxU: 60, MinV: 92, MaxV: 95)
        };

        var block = ParagraphMerger.TryBuildMergedBlock(items, x => x, TranslationMode.NormalText, mergeBrokenLinesInNormalMode: true);

        Assert.NotNull(block);
        Assert.Equal("本工程抗震设防烈度为7度，设计基本地震加速度值为0.10g。", block!.MergedRawMText);
    }

    [Fact]
    public void EscapePlainTextForMText_EscapesBracesAndSlashWhileKeepingCadSymbols()
    {
        const string input = @"配筋%%13212@200 {范围\测试} 角度90\U+00B0";
        var escaped = MTextFormatProtector.EscapePlainTextForMText(input);
        Assert.Equal(@"配筋%%13212@200 \{范围\\测试\} 角度90\U+00B0", escaped);
    }

    [Fact]
    public void ApiKeyStore_SaveReadClear_WorksInstantlyWithoutHang()
    {
        var testVar = "CAD_TRANSLATE_UNITTEST_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var isolatedSubKey = @"Software\CadTranslate.Tests\Env-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var originalSubKey = ApiKeyStore.UserEnvSubKey;
        ApiKeyStore.UserEnvSubKey = isolatedSubKey;
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ApiKeyStore.Save(testVar, "sk-test-123456");
            sw.Stop();

            Assert.Equal("sk-test-123456", ApiKeyStore.Read(testVar));
            Assert.True(sw.ElapsedMilliseconds < 500, $"ApiKeyStore.Save took {sw.ElapsedMilliseconds}ms");

            ApiKeyStore.Clear(testVar);
            Assert.Null(ApiKeyStore.Read(testVar));
        }
        finally
        {
            ApiKeyStore.Clear(testVar);
            ApiKeyStore.UserEnvSubKey = originalSubKey;
            try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\CadTranslate.Tests", throwOnMissingSubKey: false); } catch { }
        }
    }

    [Fact]
    public void OpenAiProvider_OmitsMaxTokensByDefaultAndDetectsReasoningLengthTruncation()
    {
        var payload = OpenAiCompatibleTranslationProvider.BuildRequestPayload(
            "deepseek-flash",
            temperature: 0,
            maxTokens: null,
            useJsonResponseFormat: true,
            "sys",
            "{}");
        Assert.False(payload.ContainsKey("max_tokens"));

        const string reasoningExhausted = """
        {
          "choices": [
            {
              "finish_reason": "length",
              "message": {
                "role": "assistant",
                "content": "",
                "reasoning_content": "Thinking about all the CAD format tokens..."
              }
            }
          ]
        }
        """;

        var ex = Assert.Throws<OutputLengthExceededException>(() =>
            OpenAiCompatibleTranslationProvider.ParseResponseText(reasoningExhausted));
        Assert.Contains("finish_reason=length", ex.Message);
    }

    [Fact]
    public void DesignNoteClustering_MergesCrossLayerLargerHeadingAndBlankLineInSingleColumn()
    {
        var items = new List<TextSpatialInfo>
        {
            // 大字标题在另一图层
            new("T0", "DBText", "二层梁施工说明：", "二层梁施工说明：", "TITLE", "Bold", false, 0, 120, 4.5, 0, MeasuredWidth: 45, HasBounds: true, MinU: 0, MaxU: 45, MinV: 115.5, MaxV: 120),
            // 空一行后的正文条文
            new("T1", "DBText", "1.本图应与国标图集(22G101-1)", "1.本图应与国标图集(22G101-1)", "NOTE", "TSSD", false, 0, 102, 3.0, 0, MeasuredWidth: 85, HasBounds: true, MinU: 0, MaxU: 85, MinV: 99, MaxV: 102),
            new("T2", "DBText", "配合使用，未注明处梁均居中；", "配合使用，未注明处梁均居中；", "NOTE", "TSSD", false, 0, 96, 3.0, 0, MeasuredWidth: 82, HasBounds: true, MinU: 0, MaxU: 82, MinV: 93, MaxV: 96),
            new("T3", "DBText", "2.未尽事宜详见结构设计总说明。", "2.未尽事宜详见结构设计总说明。", "NOTE", "TSSD", false, 0, 90, 3.0, 0, MeasuredWidth: 88, HasBounds: true, MinU: 0, MaxU: 88, MinV: 87, MaxV: 90)
        };

        var clusters = new ParagraphTaskBuilder().BuildClusters(items, x => x, TranslationMode.DesignNote);
        Assert.Single(clusters);

        var block = ParagraphMerger.TryBuildMergedBlock(clusters[0].Items, x => x, TranslationMode.DesignNote);
        Assert.NotNull(block);
        Assert.Equal(3, block!.LogicalParagraphs.Count);
        Assert.Equal("二层梁施工说明：", block.LogicalParagraphs[0]);
        Assert.Equal("1.本图应与国标图集(22G101-1)配合使用，未注明处梁均居中；", block.LogicalParagraphs[1]);
        Assert.Equal("2.未尽事宜详见结构设计总说明。", block.LogicalParagraphs[2]);
        // 中位正文锚点必须选中 3.0 正文行，而不是 4.5 大字标题
        Assert.True(block.BodyAnchorIndex >= 1);
        Assert.InRange(block.ParagraphRelativeHeights[0], 1.45, 1.55);
        Assert.InRange(block.ColumnWidth, 88.0, 92.0);
    }
}

public sealed class InstallerEnvironmentCheckerTests
{
    private static CadTranslate.Installer.AutoCadInstallation Cad(int year, string series) =>
        new(year, series, $"AutoCAD {year}", $@"C:\Program Files\Autodesk\AutoCAD {year}");

    [Fact]
    public void Evaluate_AutoCad2018WithNet46Only_FlagsMissingNetFx48AndOfficialLink()
    {
        var snapshot = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2018, "R22.0") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 393295, // .NET Framework 4.6（低于 4.6.2 要求）
            dotNetDesktopVersions: Array.Empty<string>());

        var report = CadTranslate.Installer.EnvironmentChecker.Evaluate(snapshot);

        Assert.False(report.HasHardBlocker);
        Assert.True(report.HasMissingRequiredRuntime);
        var netFx = Assert.Single(report.MissingDownloadItems);
        Assert.Equal("netfx", netFx.Id);
        Assert.Equal(CadTranslate.Installer.RequirementStatus.Missing, netFx.Status);
        Assert.Equal(CadTranslate.Installer.EnvironmentChecker.NetFramework48DownloadUrl, netFx.DownloadUrl);
        // 仅装有 AutoCAD 2018 时不应误报缺少 .NET 8
        var net8 = Assert.Single(report.Items, x => x.Id == "dotnet8");
        Assert.Equal(CadTranslate.Installer.RequirementStatus.NotRequired, net8.Status);
    }

    [Fact]
    public void Evaluate_AutoCad2018To2024WithNet48_PassesWithoutRequiringNet8()
    {
        var snapshot = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2018, "R22.0"), Cad(2020, "R23.1"), Cad(2024, "R24.3") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 528040, // .NET Framework 4.8
            dotNetDesktopVersions: Array.Empty<string>());

        var report = CadTranslate.Installer.EnvironmentChecker.Evaluate(snapshot);

        Assert.False(report.HasHardBlocker);
        Assert.False(report.HasMissingRequiredRuntime);
        Assert.Empty(report.MissingDownloadItems);
        Assert.Equal(CadTranslate.Installer.RequirementStatus.Passed, report.Items.Single(x => x.Id == "netfx").Status);
        Assert.Equal(CadTranslate.Installer.RequirementStatus.NotRequired, report.Items.Single(x => x.Id == "dotnet8").Status);
    }

    [Fact]
    public void Evaluate_AutoCad2025WithoutNet8_FlagsMissingDotNet8AndOfficialLink()
    {
        var snapshot = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2025, "R25.0") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 533320,
            dotNetDesktopVersions: new[] { "6.0.25", "7.0.0" });

        var report = CadTranslate.Installer.EnvironmentChecker.Evaluate(snapshot);

        Assert.False(report.HasHardBlocker);
        Assert.True(report.HasMissingRequiredRuntime);
        var net8 = Assert.Single(report.MissingDownloadItems);
        Assert.Equal("dotnet8", net8.Id);
        Assert.Equal(CadTranslate.Installer.RequirementStatus.Missing, net8.Status);
        Assert.Equal(CadTranslate.Installer.EnvironmentChecker.DotNet8DesktopDownloadUrl, net8.DownloadUrl);
    }

    [Fact]
    public void Evaluate_AutoCad2026AcceptsNet10_WhileAutoCad2025RequiresNet8()
    {
        var snap2026Only = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2026, "R25.1") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 533320,
            dotNetDesktopVersions: new[] { "10.0.2" });

        var rep2026 = CadTranslate.Installer.EnvironmentChecker.Evaluate(snap2026Only);
        Assert.False(rep2026.HasMissingRequiredRuntime);
        Assert.Equal(CadTranslate.Installer.RequirementStatus.Passed, rep2026.Items.Single(x => x.Id == "dotnet8").Status);

        var snap2025And2026 = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2025, "R25.0"), Cad(2026, "R25.1") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 533320,
            dotNetDesktopVersions: new[] { "10.0.2" });

        var rep2025 = CadTranslate.Installer.EnvironmentChecker.Evaluate(snap2025And2026);
        Assert.True(rep2025.HasMissingRequiredRuntime);
        Assert.Single(rep2025.MissingDownloadItems, x => x.Id == "dotnet8");
    }

    [Fact]
    public void Evaluate_Dual2018And2025MissingBothRuntimes_ReportsBothOfficialLinks()
    {
        var snapshot = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2018, "R22.0"), Cad(2025, "R25.0") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 378389, // .NET 4.5
            dotNetDesktopVersions: Array.Empty<string>());

        var report = CadTranslate.Installer.EnvironmentChecker.Evaluate(snapshot);

        Assert.True(report.HasMissingRequiredRuntime);
        Assert.Equal(2, report.MissingDownloadItems.Count);
        Assert.Contains(report.MissingDownloadItems, x => x.DownloadUrl == CadTranslate.Installer.EnvironmentChecker.NetFramework48DownloadUrl);
        Assert.Contains(report.MissingDownloadItems, x => x.DownloadUrl == CadTranslate.Installer.EnvironmentChecker.DotNet8DesktopDownloadUrl);
    }

    [Fact]
    public void Evaluate_NoAutoCadDetected_ShowsAdvisoryDownloadLinksWithoutHardBlock()
    {
        var snapshot = new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: Array.Empty<CadTranslate.Installer.AutoCadInstallation>(),
            runningAutoCadCount: 0,
            netFrameworkRelease: 393295,
            dotNetDesktopVersions: Array.Empty<string>());

        var report = CadTranslate.Installer.EnvironmentChecker.Evaluate(snapshot);

        Assert.False(report.HasHardBlocker);
        Assert.False(report.HasMissingRequiredRuntime);
        Assert.Equal(2, report.MissingDownloadItems.Count);
        Assert.All(report.MissingDownloadItems, x => Assert.Equal(CadTranslate.Installer.RequirementStatus.Warning, x.Status));
    }

    [Fact]
    public void Evaluate_32BitOsOrRunningAutoCad_SetsHardBlocker()
    {
        var x86 = CadTranslate.Installer.EnvironmentChecker.Evaluate(new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: false,
            autoCadInstallations: new[] { Cad(2018, "R22.0") },
            runningAutoCadCount: 0,
            netFrameworkRelease: 528040,
            dotNetDesktopVersions: new[] { "8.0.15" }));
        Assert.True(x86.HasHardBlocker);

        var running = CadTranslate.Installer.EnvironmentChecker.Evaluate(new CadTranslate.Installer.EnvironmentSnapshot(
            is64BitOperatingSystem: true,
            autoCadInstallations: new[] { Cad(2020, "R23.1") },
            runningAutoCadCount: 1,
            netFrameworkRelease: 528040,
            dotNetDesktopVersions: new[] { "8.0.15" }));
        Assert.True(running.HasHardBlocker);
    }

    [Fact]
    public void VersionHelpers_DecodeNetFrameworkReleasesAndPickHighestDotNet8()
    {
        Assert.Equal(".NET Framework 4.6", CadTranslate.Installer.EnvironmentChecker.FormatNetFrameworkRelease(393295));
        Assert.Equal(".NET Framework 4.6.2", CadTranslate.Installer.EnvironmentChecker.FormatNetFrameworkRelease(394802));
        Assert.Equal(".NET Framework 4.8", CadTranslate.Installer.EnvironmentChecker.FormatNetFrameworkRelease(528040));
        Assert.Equal(".NET Framework 4.8.1", CadTranslate.Installer.EnvironmentChecker.FormatNetFrameworkRelease(533320));
        Assert.Equal("8.0.30", CadTranslate.Installer.EnvironmentChecker.FindHighestMajorVersion(
            new[] { "6.0.25", "8.0.9", "8.0.30", "8.0.15", "9.0.1" }, 8));
    }
}

public sealed class TranslationHistoryAndExcelTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CadTranslate-HistoryTests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ResolveDrawingIdentity_SeparatesCopiedDwgsAndNormalizesCase()
    {
        const string sharedGuid = "{11111111-2222-3333-4444-555555555555}";
        var floor1 = TranslationHistoryService.ResolveDrawingIdentity(@"D:\Projects\A101-首层平面.dwg", sharedGuid, @"D:\Projects\A101-首层平面.dwg");
        var floor1Lower = TranslationHistoryService.ResolveDrawingIdentity(@"d:\projects\a101-首层平面.dwg", sharedGuid, @"d:\projects\a101-首层平面.dwg");
        var floor2 = TranslationHistoryService.ResolveDrawingIdentity(@"D:\Projects\A102-二层平面.dwg", sharedGuid, @"D:\Projects\A102-二层平面.dwg");
        var unsavedA = TranslationHistoryService.ResolveDrawingIdentity(string.Empty, "{AAAA}", "Drawing1.dwg");
        var unsavedB = TranslationHistoryService.ResolveDrawingIdentity(string.Empty, "{BBBB}", "Drawing1.dwg");

        Assert.Equal(floor1.DrawingKey, floor1Lower.DrawingKey);
        Assert.NotEqual(floor1.DrawingKey, floor2.DrawingKey);
        Assert.NotEqual(unsavedA.DrawingKey, unsavedB.DrawingKey);
        Assert.Equal("A101-首层平面.dwg", floor1.DrawingName);
    }

    [Fact]
    public void HistoryService_PersistsUpdatesRevertsTrimsAndBacksUpCorruptFile()
    {
        var dir = CreateTempDir();
        try
        {
            var service = new TranslationHistoryService(dir, maxEntriesPerDrawing: 100);
            var id = TranslationHistoryService.ResolveDrawingIdentity(@"C:\Work\Plan.dwg", "{GUID-1}", "Plan.dwg");

            var entry = new TranslationHistoryEntry
            {
                Id = "e1",
                Command = "CADTRANSLATE",
                SourceLanguage = "zh",
                TargetLanguage = "en",
                Kind = HistoryEntryKinds.SingleEntity,
                EntityType = "DBText",
                Layer = "A-TEXT",
                TargetHandle = "1A3F",
                SourceContent = "消防控制室",
                InitialTranslatedContent = "Fire Control Room",
                CurrentTranslatedContent = "Fire Control Room",
                OriginalWidthFactor = 0.8,
                OriginalHeight = 3.0
            };

            service.AppendEntries(id, new[] { entry });
            var loaded = service.Load(id);
            Assert.Single(loaded.Entries);
            Assert.Equal("1A3F", loaded.Entries[0].TargetHandle);

            // 模拟用户手动修改译文
            loaded.Entries[0].CurrentTranslatedContent = "Fire Control Center";
            loaded.Entries[0].Status = HistoryEntryStatuses.Edited;
            Assert.True(service.UpdateEntry(id, loaded.Entries[0]));

            var reloaded = service.Load(id);
            Assert.Equal("Fire Control Center", reloaded.Entries[0].CurrentTranslatedContent);
            Assert.Equal(HistoryEntryStatuses.Edited, reloaded.Entries[0].Status);

            // 模拟损坏 JSON 自动备份而不抛异常
            var filePath = service.GetFilePath(id);
            File.WriteAllText(filePath, "{corrupt json!!!");
            var recovered = service.Load(id);
            Assert.Empty(recovered.Entries);
            var backupsDir = Path.Combine(dir, "backups");
            Assert.True(Directory.Exists(backupsDir));
            Assert.NotEmpty(Directory.GetFiles(backupsDir, "*.corrupt-*.json"));

            // 上限裁剪校验（超过 100 条只保留最新 100 条）
            var batch = Enumerable.Range(1, 120).Select(i => new TranslationHistoryEntry
            {
                Id = "n" + i,
                TargetHandle = i.ToString("X"),
                SourceContent = "原文" + i,
                InitialTranslatedContent = "Target " + i,
                CurrentTranslatedContent = "Target " + i
            }).ToList();
            service.AppendEntries(id, batch);
            var capped = service.Load(id);
            Assert.Equal(100, capped.Entries.Count);
            Assert.Equal("n21", capped.Entries[0].Id);
            Assert.Equal("n120", capped.Entries[^1].Id);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void DisplayTextConversion_HandlesMultiLineAndSingleLineSafely()
    {
        var display = TranslationHistoryService.FormatForDisplay(@"第一行\P第二行\\路径", supportsMultiLine: true);
        Assert.Equal("第一行" + Environment.NewLine + @"第二行\\路径", display);

        var backMulti = TranslationHistoryService.ConvertDisplayToCadText("Line 1\r\nLine 2\nLine 3", supportsMultiLine: true);
        Assert.Equal(@"Line 1\PLine 2\PLine 3", backMulti);

        var backSingle = TranslationHistoryService.ConvertDisplayToCadText("Beam\r\nNote", supportsMultiLine: false);
        Assert.Equal("Beam Note", backSingle);
    }

    [Fact]
    public void ExcelXlsxExporter_ProducesValidStyledOoxmlWorkbookWithEscapingAndMultiline()
    {
        var dir = CreateTempDir();
        try
        {
            var xlsxPath = Path.Combine(dir, "测试图纸_翻译历史.xlsx");
            var entries = new List<TranslationHistoryEntry>
            {
                new()
                {
                    Timestamp = new DateTimeOffset(2026, 12, 2, 9, 30, 0, TimeSpan.FromHours(8)),
                    Status = HistoryEntryStatuses.Applied,
                    EntityType = "设计说明(3行→MText)",
                    Layer = "A-NOTE",
                    TargetHandle = "4B20",
                    SourceLanguage = "zh",
                    TargetLanguage = "en",
                    SupportsMultiLine = true,
                    IsMText = true,
                    SourceContent = @"1.混凝土强度等级<C30> & 抗渗P6\P2.详见图集""22G101""",
                    CurrentTranslatedContent = @"1. Concrete <C30> & Impermeability P6\P2. Refer to ""22G101""" + "\u0007"
                },
                new()
                {
                    Timestamp = new DateTimeOffset(2026, 12, 2, 9, 35, 0, TimeSpan.FromHours(8)),
                    Status = HistoryEntryStatuses.Reverted,
                    Kind = HistoryEntryKinds.TableCell,
                    EntityType = "TABLE [R2,C3]",
                    Layer = "A-TABL",
                    TargetHandle = "9F10",
                    TableRow = 1,
                    TableColumn = 2,
                    SourceLanguage = "zh",
                    TargetLanguage = "ru",
                    SupportsMultiLine = true,
                    SourceContent = "卫生间",
                    CurrentTranslatedContent = "=SUM(A1:A2) Санузел"
                }
            };

            ExcelXlsxExporter.ExportHistory(xlsxPath, entries, "翻译历史");
            Assert.True(File.Exists(xlsxPath));

            using var archive = System.IO.Compression.ZipFile.OpenRead(xlsxPath);
            var entryNames = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("[Content_Types].xml", entryNames);
            Assert.Contains("_rels/.rels", entryNames);
            Assert.Contains("xl/workbook.xml", entryNames);
            Assert.Contains("xl/_rels/workbook.xml.rels", entryNames);
            Assert.Contains("xl/styles.xml", entryNames);
            Assert.Contains("xl/worksheets/sheet1.xml", entryNames);

            // 验证全部 XML 部件语法合法
            foreach (var zipEntry in archive.Entries)
            {
                using var s = zipEntry.Open();
                var xdoc = System.Xml.Linq.XDocument.Load(s);
                Assert.NotNull(xdoc.Root);
            }

            // 验证 sheet1 冻结窗格、筛选范围、表头与单元格内容（含非法控制字符清理、多行换行、inlineStr 文本）
            using var sheetStream = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var sheetDoc = System.Xml.Linq.XDocument.Load(sheetStream);
            var ns = System.Xml.Linq.XNamespace.Get("http://schemas.openxmlformats.org/spreadsheetml/2006/main");

            var pane = sheetDoc.Descendants(ns + "pane").Single();
            Assert.Equal("1", pane.Attribute("ySplit")?.Value);
            Assert.Equal("frozen", pane.Attribute("state")?.Value);

            var autoFilter = sheetDoc.Descendants(ns + "autoFilter").Single();
            Assert.Equal("A1:I3", autoFilter.Attribute("ref")?.Value);

            var rows = sheetDoc.Descendants(ns + "row").ToList();
            Assert.Equal(3, rows.Count); // 1 header + 2 data rows

            var row2Cells = rows[1].Elements(ns + "c").ToDictionary(c => c.Attribute("r")!.Value, c => c.Value);
            Assert.Equal("已生效", row2Cells["C2"]);
            Assert.Equal("1.混凝土强度等级<C30> & 抗渗P6\n2.详见图集\"22G101\"", row2Cells["H2"]);
            Assert.Equal("1. Concrete <C30> & Impermeability P6\n2. Refer to \"22G101\"", row2Cells["I2"]);
            Assert.DoesNotContain("\u0007", row2Cells["I2"], StringComparison.Ordinal);

            var row3CellI3 = rows[2].Elements(ns + "c").Single(c => c.Attribute("r")!.Value == "I3");
            Assert.Equal("inlineStr", row3CellI3.Attribute("t")?.Value);
            Assert.Equal("=SUM(A1:A2) Санузел", row3CellI3.Value);
            var row3CellF3 = rows[2].Elements(ns + "c").Single(c => c.Attribute("r")!.Value == "F3");
            Assert.Equal("9F10 [R2,C3]", row3CellF3.Value);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}

public sealed class TextStyleAdjustCalculatorTests
{
    [Fact]
    public void ResolveFinalHeight_ThreeWayMode_LocksScaleAndFixedWhileAutoFitAllowsAdaptiveShrink()
    {
        // 默认模式为“防重叠自适应”：维持原字高为基准，且 lockHeight = false（允许防重叠自适应缩放）
        var defaultLayout = new LayoutSettings();
        Assert.Equal(TextHeightModes.AutoFit, defaultLayout.TranslatedHeightMode);
        Assert.Equal(1.0, defaultLayout.TranslatedHeightScale);
        Assert.Equal(0.0, defaultLayout.TranslatedFixedHeight);
        Assert.True(TextStyleAdjustCalculator.IsAutoFitMode(defaultLayout));
        Assert.False(TextStyleAdjustCalculator.HasCustomHeightAdjustment(defaultLayout));
        var hAuto = TextStyleAdjustCalculator.ResolveFinalHeight(400.0, defaultLayout, null, out var lockAuto);
        Assert.Equal(400.0, hAuto, precision: 3);
        Assert.False(lockAuto);

        // 回归验证：用户显式设置固定字高 400（即便与原字高相同），必须严格锁定为 400（禁止再乘 0.65 缩为 260）
        var fixedSame = new LayoutSettings
        {
            TranslatedHeightMode = TextHeightModes.Fixed,
            TranslatedHeightScale = 0.5,
            TranslatedFixedHeight = 400.0
        };
        var hFixedSame = TextStyleAdjustCalculator.ResolveFinalHeight(400.0, fixedSame, null, out var lockFixedSame);
        Assert.Equal(400.0, hFixedSame, precision: 3);
        Assert.True(lockFixedSame);
        Assert.True(TextStyleAdjustCalculator.HasCustomHeightAdjustment(fixedSame));

        // 文字高度设为 0 时锁定原字高（不触发防重叠缩小）
        var fixedZero = new LayoutSettings
        {
            TranslatedHeightMode = TextHeightModes.Fixed,
            TranslatedHeightScale = 0.5,
            TranslatedFixedHeight = 0.0
        };
        var hFixedZero = TextStyleAdjustCalculator.ResolveFinalHeight(400.0, fixedZero, null, out var lockFixedZero);
        Assert.Equal(400.0, hFixedZero, precision: 3);
        Assert.True(lockFixedZero);
        Assert.True(TextStyleAdjustCalculator.HasCustomHeightAdjustment(fixedZero));

        // 缩放比例模式：忽略 TranslatedFixedHeight，按原字高 × 比例并严格锁定（含比例为 1 锁定原字高）
        var scaleLayout = new LayoutSettings
        {
            TranslatedHeightMode = TextHeightModes.Scale,
            TranslatedHeightScale = 0.8,
            TranslatedFixedHeight = 350.0
        };
        var hScale = TextStyleAdjustCalculator.ResolveFinalHeight(3.0, scaleLayout, null, out var lockScale);
        Assert.Equal(2.4, hScale, precision: 3);
        Assert.True(lockScale);

        var scaleOne = new LayoutSettings
        {
            TranslatedHeightMode = TextHeightModes.Scale,
            TranslatedHeightScale = 1.0,
            TranslatedFixedHeight = 350.0
        };
        var hScaleOne = TextStyleAdjustCalculator.ResolveFinalHeight(400.0, scaleOne, null, out var lockScaleOne);
        Assert.Equal(400.0, hScaleOne, precision: 3);
        Assert.True(lockScaleOne);

        // 校对窗口手动修改单条字高：即便全局为防重叠自适应模式，也始终优先并严格锁定
        var hOverride = TextStyleAdjustCalculator.ResolveFinalHeight(400.0, defaultLayout, 320.0, out var lockOverride);
        Assert.Equal(320.0, hOverride, precision: 3);
        Assert.True(lockOverride);
    }

    [Fact]
    public void Parsers_EnforceExactScaleFixedAndPreviewHeightBounds()
    {
        // 缩放比例：0.1 ~ 2.5
        Assert.True(TextStyleAdjustCalculator.TryParseHeightScale("0.1", out var sMin));
        Assert.Equal(0.1, sMin, precision: 3);
        Assert.True(TextStyleAdjustCalculator.TryParseHeightScale("1", out var sDef));
        Assert.Equal(1.0, sDef, precision: 3);
        Assert.True(TextStyleAdjustCalculator.TryParseHeightScale("2.5", out var sMax));
        Assert.Equal(2.5, sMax, precision: 3);
        Assert.False(TextStyleAdjustCalculator.TryParseHeightScale("0.09", out _));
        Assert.False(TextStyleAdjustCalculator.TryParseHeightScale("2.51", out _));
        Assert.False(TextStyleAdjustCalculator.TryParseHeightScale("abc", out _));

        // 文字高度：0 ~ 999（0 为锁定原字高）
        Assert.True(TextStyleAdjustCalculator.TryParseFixedHeight("0", out var hZero));
        Assert.Equal(0.0, hZero, precision: 3);
        Assert.True(TextStyleAdjustCalculator.TryParseFixedHeight("3.5", out var hMid));
        Assert.Equal(3.5, hMid, precision: 3);
        Assert.True(TextStyleAdjustCalculator.TryParseFixedHeight("999", out var hMax));
        Assert.Equal(999.0, hMax, precision: 3);
        Assert.False(TextStyleAdjustCalculator.TryParseFixedHeight("-1", out _));
        Assert.False(TextStyleAdjustCalculator.TryParseFixedHeight("1000", out _));
        Assert.False(TextStyleAdjustCalculator.TryParseFixedHeight("", out _));

        // 校对窗口字高输入：0 恢复原字高并锁定，0.05 ~ 9999 有效
        Assert.True(TextStyleAdjustCalculator.TryParsePreviewHeight("0", out var pZero, out var restoreOrig));
        Assert.Equal(0.0, pZero, precision: 3);
        Assert.True(restoreOrig);
        Assert.True(TextStyleAdjustCalculator.TryParsePreviewHeight("400", out var p400, out var restore400));
        Assert.Equal(400.0, p400, precision: 3);
        Assert.False(restore400);
        Assert.True(TextStyleAdjustCalculator.TryParsePreviewHeight("1200.5", out var pLarge, out _));
        Assert.Equal(1200.5, pLarge, precision: 3);
        Assert.False(TextStyleAdjustCalculator.TryParsePreviewHeight("0.01", out _, out _));
        Assert.False(TextStyleAdjustCalculator.TryParsePreviewHeight("-10", out _, out _));
        Assert.False(TextStyleAdjustCalculator.TryParsePreviewHeight("10000", out _, out _));
    }

    [Fact]
    public void WithTextStyleAdjust_PreservesAllUnrelatedSettingsAndReenablesAutoFit()
    {
        var original = new AppSettings
        {
            Provider = new ProviderSettings
            {
                Type = "openai-compatible",
                Endpoint = "https://api.deepseek.com/chat/completions",
                Model = "deepseek-chat",
                SourceLanguage = "zh",
                TargetLanguage = "ru"
            },
            Translation = new TranslationSettings
            {
                BatchSize = 18,
                Discipline = EngineeringDisciplines.Structure
            },
            Layout = new LayoutSettings
            {
                EnableNormalTextAutoFit = false
            }
        };

        var updatedFixed = AppSettings.WithTextStyleAdjust(original, TextHeightModes.Fixed, 1.0, 400.0);
        Assert.Equal("deepseek-chat", updatedFixed.Provider.Model);
        Assert.Equal("ru", updatedFixed.Provider.TargetLanguage);
        Assert.Equal(18, updatedFixed.Translation.BatchSize);
        Assert.Equal(EngineeringDisciplines.Structure, updatedFixed.Translation.Discipline);
        Assert.Equal(TextHeightModes.Fixed, updatedFixed.Layout.TranslatedHeightMode);
        Assert.Equal(400.0, updatedFixed.Layout.TranslatedFixedHeight);
        Assert.Equal(1.0, updatedFixed.Layout.TranslatedHeightScale);

        var switchedAutoFit = AppSettings.WithTextStyleAdjust(updatedFixed, TextHeightModes.AutoFit, 1.0, 400.0);
        Assert.Equal(TextHeightModes.AutoFit, switchedAutoFit.Layout.TranslatedHeightMode);
        Assert.True(switchedAutoFit.Layout.EnableNormalTextAutoFit);
        Assert.Contains("防重叠自适应", TextStyleAdjustCalculator.FormatSummary(switchedAutoFit.Layout));
        Assert.Contains("0.68", TextStyleAdjustCalculator.FormatAutoFitLimits(switchedAutoFit.Layout));
    }
}

[Collection("GlossaryStaticState")]
public sealed class DrawingStandardsTests
{
    [Theory]
    [InlineData("BATHROOM", true)]
    [InlineData("STAIRS", true)]
    [InlineData("ELEVATOR", true)]
    [InlineData("TYP.", true)]
    [InlineData("VIF", true)]
    [InlineData("UNO", true)]
    [InlineData("UON", true)]
    [InlineData("FFL", true)]
    [InlineData("SSL", true)]
    [InlineData("DPC", true)]
    [InlineData("GWB", true)]
    [InlineData("CMU", true)]
    [InlineData("WC", true)]
    [InlineData("DB", true)]
    [InlineData("O.C.", true)]
    [InlineData("C/C", true)]
    [InlineData("T&B", true)]
    [InlineData("DN", true)]
    [InlineData("1ST FLOOR", true)]
    [InlineData("16\" O.C.", true)]
    [InlineData("48\" AFF", true)]
    [InlineData("EI 60", true)]
    [InlineData("REI 120", true)]
    [InlineData("C30 CONCRETE", true)]
    [InlineData("DN150", false)]
    [InlineData("C30", false)]
    [InlineData("C30/37", false)]
    [InlineData("HRB400", false)]
    [InlineData("B500B", false)]
    [InlineData("KL1(2)", false)]
    [InlineData("300x600mm", false)]
    [InlineData("±0.000", false)]
    [InlineData("12'-6\"", false)]
    [InlineData("4,000 psi", false)]
    [InlineData("2.0 kN/m²", false)]
    [InlineData("1:100", false)]
    public void CadTextFilter_EnToZh_AllowsRealWordsAndUsEuAbbreviationsWhileSkippingPureCodes(string input, bool expected)
    {
        Assert.Equal(expected, CadTextFilter.NeedsTranslation(input, isMText: false, sourceLanguage: "en", skipCodes: true));
    }

    [Fact]
    public void DrawingStandardFormatter_UsUppercase_PreservesMTextControlCodesAndLegalSiUnits()
    {
        const string raw = @"{\fArial;Concrete slab 150mm，f'c = 4,000 psi，live load 2.0 kN/m²，air 300 m³/h，pH 7.0。\PVerify in field（VIF）.}";
        var formatted = DrawingStandardFormatter.Format(
            raw,
            targetLanguage: "en",
            drawingStandard: DrawingStandards.Us,
            usUppercaseStyle: true,
            isMText: true);

        Assert.Equal(@"{\fArial;CONCRETE SLAB 150mm, f'c = 4,000 psi, LIVE LOAD 2.0 kN/m², AIR 300 m³/h, pH 7.0.\PVERIFY IN FIELD(VIF).}", formatted);
        Assert.DoesNotContain("150MM", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("KN/M²", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("PH ", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("，", formatted, StringComparison.Ordinal);
    }

    [Fact]
    public void DrawingStandardFormatter_UsUppercaseDisabledAndChinesePunctuationNormalization()
    {
        var usNormal = DrawingStandardFormatter.Format(
            "Concrete slab 150mm，verify in field（VIF）",
            targetLanguage: "en",
            drawingStandard: DrawingStandards.Us,
            usUppercaseStyle: false,
            isMText: false);
        Assert.Equal("Concrete slab 150mm, verify in field(VIF)", usNormal);

        var zhNormalized = DrawingStandardFormatter.Format(
            "梁KL1(2)详图, 比例1:100, 标高±0.000, 按GB 50016-2014执行(典型), 门宽12'-6\"",
            targetLanguage: "zh",
            drawingStandard: DrawingStandards.Us,
            usUppercaseStyle: true,
            isMText: false);
        Assert.Contains("KL1(2)", zhNormalized, StringComparison.Ordinal);
        Assert.Contains("1:100", zhNormalized, StringComparison.Ordinal);
        Assert.Contains("±0.000", zhNormalized, StringComparison.Ordinal);
        Assert.Contains("GB 50016-2014", zhNormalized, StringComparison.Ordinal);
        Assert.Contains("（典型）", zhNormalized, StringComparison.Ordinal);
        Assert.Contains("详图，", zhNormalized, StringComparison.Ordinal);
    }

    [Fact]
    public void BuiltinGlossary_ResolvesGbUsEuTermsAndAvoidsAcronymCollisions()
    {
        var svc = new GlossaryService();
        var builtin = svc.CreateDefaultDocument();
        Assert.True(builtin.SchemaVersion >= 2);
        Assert.True(builtin.Categories.Count >= 8);
        Assert.True(builtin.Terms.Count >= 5900);

        // 中译英：美标 vs 欧标精准分流
        var usZhToEn = svc.BuildMatcher(svc.ExtractActiveTerms(builtin, "zh", "en", drawingStandard: DrawingStandards.Us));
        var euZhToEn = svc.BuildMatcher(svc.ExtractActiveTerms(builtin, "zh", "en", drawingStandard: DrawingStandards.Eu));

        Assert.True(usZhToEn.TryExactMatch("电梯", out var usElev));
        Assert.Equal("ELEVATOR", usElev.ToUpperInvariant());
        Assert.True(euZhToEn.TryExactMatch("电梯", out var euLift));
        Assert.Equal("LIFT", euLift.ToUpperInvariant());

        Assert.True(usZhToEn.TryExactMatch("卫生间", out var usWc));
        Assert.Equal("RESTROOM", usWc.ToUpperInvariant());
        Assert.True(euZhToEn.TryExactMatch("卫生间", out var euWc));
        Assert.Equal("WC", euWc.ToUpperInvariant());

        Assert.True(usZhToEn.TryExactMatch("一层", out var us1F));
        Assert.Contains("1st", us1F, StringComparison.OrdinalIgnoreCase);
        Assert.True(euZhToEn.TryExactMatch("一层", out var eu1F));
        Assert.Contains("Ground", eu1F, StringComparison.OrdinalIgnoreCase);

        // 英译中：美标与欧标楼层、缩写无冲突且 dB(分贝) 不误匹配 DB(配电箱)
        var usEnToZh = svc.BuildMatcher(svc.ExtractActiveTerms(builtin, "en", "zh", drawingStandard: DrawingStandards.Us));
        var euEnToZh = svc.BuildMatcher(svc.ExtractActiveTerms(builtin, "en", "zh", drawingStandard: DrawingStandards.Eu));

        Assert.True(usEnToZh.TryExactMatch("VIF", out var vifZh));
        Assert.Equal("现场核实", vifZh);
        Assert.True(usEnToZh.TryExactMatch("O.C.", out var ocZh));
        Assert.Equal("中心距", ocZh);

        Assert.True(euEnToZh.TryExactMatch("FFL", out var fflZh));
        Assert.Equal("建筑完成面标高", fflZh);
        Assert.True(euEnToZh.TryExactMatch("1st Floor", out var euFirstFloorZh));
        Assert.Equal("二层", euFirstFloorZh);

        var euNoiseHints = euEnToZh.FindRelevantTerms(new[] { "Max noise level 45 dB" });
        Assert.DoesNotContain("DB", euNoiseHints.Keys);
        var euDbHints = euEnToZh.FindRelevantTerms(new[] { "Main DB on Ground Floor" });
        Assert.Contains("DB", euDbHints.Keys);
    }

    [Fact]
    public void GlossaryService_IncrementalBuiltinMerge_PreservesUserEditsAndCustomTerms()
    {
        var svc = new GlossaryService();
        var tempDir = Path.Combine(Path.GetTempPath(), "cadtranslate-std-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var path = Path.Combine(tempDir, "glossary.json");
            var oldDoc = new GlossaryDocument
            {
                SchemaVersion = 1,
                BuiltinVersion = "2026-12-01",
                Categories = new List<GlossaryCategory>
                {
                    new() { Id = "builtin-1", Name = "建筑专业", Enabled = true, SortOrder = 10, IsBuiltIn = true },
                    new() { Id = "user-cat", Name = "项目专用", Enabled = true, SortOrder = 99, IsBuiltIn = false }
                },
                Terms = new List<GlossaryEntry>
                {
                    // 模拟用户手工改过自定义词条与已有内置词条
                    new() { Id = "user-0001", CategoryId = "user-cat", Zh = "同圆研发楼", En = "TongYuan R&D Tower", Priority = 200, Enabled = true, IsBuiltIn = false }
                }
            };
            svc.SaveDocument(path, oldDoc);
            GlossaryService.InvalidateCache();

            var merged = svc.LoadDocument(path);
            Assert.Equal("2026-12-06-rebar", merged.BuiltinVersion);
            Assert.Contains(merged.Categories, c => c.Id == "builtin-7");
            Assert.Contains(merged.Categories, c => c.Id == "builtin-8");
            Assert.Contains(merged.Categories, c => c.Id == "builtin-9");
            Assert.Contains(merged.Terms, t => t.Id == "user-0001" && t.En == "TongYuan R&D Tower");

            // 8列 CSV 导出再导入往返一致
            var csvPath = Path.Combine(tempDir, "roundtrip.csv");
            var miniDoc = new GlossaryDocument
            {
                Categories = new List<GlossaryCategory> { new() { Id = "c1", Name = "建筑", Enabled = true } },
                Terms = new List<GlossaryEntry>
                {
                    new() { Id = "t1", CategoryId = "c1", Zh = "电梯", En = "Elevator", EnUs = "Elevator", EnEu = "Lift", Ru = "Лифт", Priority = 120, Enabled = true }
                }
            };
            GlossaryService.ExportCsv(csvPath, miniDoc);
            var reimported = GlossaryService.ImportCsv(csvPath);
            var item = Assert.Single(reimported.Terms);
            Assert.Equal("电梯", item.Zh);
            Assert.Equal("Elevator", item.EnUs);
            Assert.Equal("Lift", item.EnEu);
            Assert.Equal("Лифт", item.Ru);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void SystemPromptAndSettings_DifferentiateGbUsEuAndPreserveConfig()
    {
        var usPrompt = OpenAiCompatibleTranslationProvider.BuildSystemPrompt("zh", "en", EngineeringDisciplines.Architecture, DrawingStandards.Us, usUppercaseStyle: true);
        Assert.Contains("AIA", usPrompt);
        Assert.Contains("ALL CAPS", usPrompt);
        Assert.Contains("NEVER convert", usPrompt);

        var euPrompt = OpenAiCompatibleTranslationProvider.BuildSystemPrompt("en", "zh", EngineeringDisciplines.Structure, DrawingStandards.Eu);
        Assert.Contains("Eurocode", euPrompt);
        Assert.Contains("1st Floor / First Floor -> 二层", euPrompt);
        Assert.Contains("NEVER convert", euPrompt);

        var original = new AppSettings { Translation = new TranslationSettings { BatchSize = 15 } };
        var updated = AppSettings.WithDrawingStandard(original, DrawingStandards.Eu, usUppercaseStyle: false);
        Assert.Equal(DrawingStandards.Eu, updated.Translation.DrawingStandard);
        Assert.False(updated.Translation.UsUppercaseStyle);
        Assert.Equal(15, updated.Translation.BatchSize);
    }
}

public sealed class V1GrandUpgradeTests
{
    [Fact]
    public void TranslationMemoryService_VerifiedPriority_StandardIsolation_AndJsonRoundtrip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "cadtranslate-tm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tmPath = Path.Combine(tempDir, "tm.json");
            var svc = new TranslationMemoryService(tmPath, maxEntries: 60);

            // 1. 记录 AI 自动译文并验证前后空白保持与图纸标准隔离
            svc.RecordBatch(new[] { ("消防控制室", "Fire Control Room") }, "zh", "en", DrawingStandards.Us, isVerified: false);
            svc.RecordBatch(new[] { ("消防控制室", "Fire Command Centre") }, "zh", "en", DrawingStandards.Eu, isVerified: false);

            Assert.True(svc.TryLookup("  消防控制室  ", "zh", "en", DrawingStandards.Us, out var usVal, out var usVer));
            Assert.Equal("  Fire Control Room  ", usVal);
            Assert.False(usVer);

            Assert.True(svc.TryLookup("消防控制室", "zh", "en", DrawingStandards.Eu, out var euVal, out _));
            Assert.Equal("Fire Command Centre", euVal);

            // 2. 人工确认译文升级后，后续未确认 AI 译文不得覆盖人工确认结果
            svc.RecordBatch(new[] { ("消防控制室", "FIRE COMMAND CENTER") }, "zh", "en", DrawingStandards.Us, isVerified: true);
            svc.RecordBatch(new[] { ("消防控制室", "Wrong AI Overwrite") }, "zh", "en", DrawingStandards.Us, isVerified: false);

            Assert.True(svc.TryLookup("消防控制室", "zh", "en", DrawingStandards.Us, out var lockedVal, out var isLocked));
            Assert.Equal("FIRE COMMAND CENTER", lockedVal);
            Assert.True(isLocked);

            // 3. 含格式占位符的片段拒绝写入，防止污染记忆库
            svc.RecordBatch(new[] { ("[[CAD_FMT_0000]]走廊", "[[CAD_FMT_0000]]Corridor") }, "zh", "en", DrawingStandards.Gb, isVerified: true);
            Assert.False(svc.TryLookup("[[CAD_FMT_0000]]走廊", "zh", "en", DrawingStandards.Gb, out _, out _));

            // 4. JSON 导出与跨团队增量导入合并 + 清理未确认项
            var exportPath = Path.Combine(tempDir, "shared-tm.json");
            svc.ExportJson(exportPath);

            var teammateSvc = new TranslationMemoryService(Path.Combine(tempDir, "teammate-tm.json"));
            var (added, _) = teammateSvc.ImportJson(exportPath);
            Assert.Equal(2, added);

            var removedUnverified = teammateSvc.ClearUnverified();
            Assert.Equal(1, removedUnverified);
            Assert.Single(teammateSvc.LoadAllSnapshot());
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void PseudoTableSpatialIndex_DetectsHorizontalAndRotatedCells_WhileRejectingOpenOrRoomWalls()
    {
        // 1. 水平 4 壁封闭表格格线（宽 40，高 10，文字高 3.0 居中在 (20, 5)）
        var horizSegments = new List<LineSegment2D>
        {
            new(0, 0, 40, 0),
            new(0, 10, 40, 10),
            new(0, 0, 0, 10),
            new(40, 0, 40, 10)
        };
        var horizIndex = new PseudoTableSpatialIndex(horizSegments);
        Assert.True(horizIndex.TryDetectCell(
            centerX: 20, centerY: 5, rotation: 0, textHeight: 3.0,
            textMinU: 12, textMaxU: 28, textMinV: 3.5, textMaxV: 6.5,
            out var hCell));
        Assert.Equal(40.0, hCell.InnerWidth, 2);
        Assert.Equal(10.0, hCell.InnerHeight, 2);

        // 2. 旋转 30° 的封闭表格单元格检测
        var angle = Math.PI / 6.0;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        (double X, double Y) Rot(double u, double v) => (u * cos - v * sin, u * sin + v * cos);
        var p00 = Rot(0, 0);
        var p50 = Rot(50, 0);
        var p51 = Rot(50, 12);
        var p01 = Rot(0, 12);
        var rotSegments = new List<LineSegment2D>
        {
            new(p00.X, p00.Y, p50.X, p50.Y),
            new(p01.X, p01.Y, p51.X, p51.Y),
            new(p00.X, p00.Y, p01.X, p01.Y),
            new(p50.X, p50.Y, p51.X, p51.Y)
        };
        var centerRot = Rot(25, 6);
        var rotIndex = new PseudoTableSpatialIndex(rotSegments);
        Assert.True(rotIndex.TryDetectCell(
            centerRot.X, centerRot.Y, angle, textHeight: 3.5,
            textMinU: 15, textMaxU: 35, textMinV: 4.2, textMaxV: 7.8,
            out var rCell));
        Assert.Equal(50.0, rCell.InnerWidth, 1);
        Assert.Equal(12.0, rCell.InnerHeight, 1);

        // 3. 仅有上下平行走廊线（无左右竖线闭合）绝不误判为表格单元格
        var openCorridor = new PseudoTableSpatialIndex(new List<LineSegment2D>
        {
            new(0, 0, 80, 0),
            new(0, 10, 80, 10)
        });
        Assert.False(openCorridor.TryDetectCell(20, 5, 0, 3.0, 12, 28, 3.5, 6.5, out _));

        // 4. 大房间墙体（宽 300 >> 42 * 字高 3.0）绝不误判为表格单元格
        var hugeRoom = new PseudoTableSpatialIndex(new List<LineSegment2D>
        {
            new(0, 0, 300, 0),
            new(0, 200, 300, 200),
            new(0, 0, 0, 200),
            new(300, 0, 300, 200)
        });
        Assert.False(hugeRoom.TryDetectCell(150, 100, 0, 3.0, 140, 160, 98, 102, out _));
    }

    [Fact]
    public void ParagraphTaskBuilder_PreventsCrossCellAndCrossOwnerBlockMerging()
    {
        var builder = new ParagraphTaskBuilder();

        // 两行文字坐标紧邻，但分别处于相邻上下两个表格格子里（CellKey 不同），绝不能合并成一段
        var row1 = new TextSpatialInfo("H1", "DBText", "门窗编号", "门窗编号", "TEXT", "Standard", false, 10, 20, 3.0, 0, 0, 1.0, 14, 3, true, 10, 24, 20, 23, false, OwnerKey: "BTR_MODEL", CellKey: "10:25");
        var row2 = new TextSpatialInfo("H2", "DBText", "洞口尺寸", "洞口尺寸", "TEXT", "Standard", false, 10, 15, 3.0, 0, 0, 1.0, 14, 3, true, 10, 24, 15, 18, false, OwnerKey: "BTR_MODEL", CellKey: "10:15");
        var clustersCrossCell = builder.BuildClusters(new[] { row1, row2 }, i => i, TranslationMode.DesignNote);
        Assert.Equal(2, clustersCrossCell.Count);

        // 两行文字局部坐标相同，但属于不同图块定义（OwnerKey 不同），绝不能跨图块合并
        var blk1 = new TextSpatialInfo("B1", "DBText", "说明一", "说明一", "0", "Standard", false, 0, 10, 3.0, 0, 0, 1.0, 12, 3, true, 0, 12, 10, 13, false, OwnerKey: "BLK_A", CellKey: "");
        var blk2 = new TextSpatialInfo("B2", "DBText", "说明二", "说明二", "0", "Standard", false, 0, 5, 3.0, 0, 0, 1.0, 12, 3, true, 0, 12, 5, 8, false, OwnerKey: "BLK_B", CellKey: "");
        var clustersCrossBlock = builder.BuildClusters(new[] { blk1, blk2 }, i => i, TranslationMode.DesignNote);
        Assert.Equal(2, clustersCrossBlock.Count);
    }

    [Fact]
    public void ExcelXlsxExporterAndReader_RoundtripsMultilineSpecialCharsAndSharedStrings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "cadtranslate-xlsx-rt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var xlsxPath = Path.Combine(tempDir, "review.xlsx");
            var headers = new[] { "序号", "定位令牌(勿改)", "原文(参考)", "审定译文", "备注" };
            var widths = new double[] { 8, 18, 36, 40, 18 };
            var rows = new List<string[]>
            {
                new[] { "1", "E:2A9F", "混凝土强度 C30 & 抗渗 P6 <地下室>", "Concrete Grade C30 & Impermeability P6 <Basement>", "" },
                new[] { "2", "T:3B10:2:1", "第一行说明\n第二行说明", "Line 1 Note\nLine 2 Note", "多行单元格" }
            };

            ExcelXlsxExporter.ExportTable(xlsxPath, "CAD译文离线审校表", headers, widths, rows);
            var readBack = ExcelXlsxReader.ReadFirstSheet(xlsxPath);

            Assert.Equal("CAD译文离线审校表", readBack.SheetName);
            Assert.Equal(headers, readBack.Headers);
            Assert.Equal(2, readBack.Rows.Count);
            Assert.Equal("E:2A9F", readBack.Rows[0][1]);
            Assert.Equal("混凝土强度 C30 & 抗渗 P6 <地下室>", readBack.Rows[0][2]);
            Assert.Equal("Concrete Grade C30 & Impermeability P6 <Basement>", readBack.Rows[0][3]);
            Assert.Equal("", readBack.Rows[0][4]);
            Assert.Equal("Line 1 Note\nLine 2 Note", readBack.Rows[1][3].Replace("\r\n", "\n"));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("WALL", "en", "WALL_SRC", "WALL_EN")]
    [InlineData("WALL_SRC", "en", "WALL_SRC", "WALL_EN")]
    [InlineData("NOTE_EN", "ru", "NOTE_SRC", "NOTE_RU")]
    [InlineData("A/B:C*D?E", "zh", "A_B_C_D_E_SRC", "A_B_C_D_E_ZH")]
    public void BilingualLayerNaming_IsIdempotentAndSanitizesInvalidCharacters(
        string inputLayer,
        string targetLang,
        string expectedSrc,
        string expectedDst)
    {
        var (src, dst) = BilingualLayerNaming.BuildLayerPair(inputLayer, targetLang);
        Assert.Equal(expectedSrc, src);
        Assert.Equal(expectedDst, dst);
        Assert.True(BilingualLayerNaming.IsSourceTextLayer(src));
        Assert.True(BilingualLayerNaming.IsTranslatedTextLayer(dst));
    }

    [Fact]
    public void DrawingQaAnalyzer_DetectsResidualSourceTextAndShxFontQuestionMarkRisks()
    {
        // 1. 中 -> 英：含汉字判为漏译；同实体双语模式下已含英文对照则不误判
        Assert.True(DrawingQaAnalyzer.HasResidualSourceLanguage("楼梯间", false, "zh", "en", TranslationOutputModes.Replace));
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("STAIRWELL", false, "zh", "en", TranslationOutputModes.Replace));
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("楼梯间 / STAIRWELL", false, "zh", "en", TranslationOutputModes.BilingualInline));
        Assert.True(DrawingQaAnalyzer.HasResidualSourceLanguage("楼梯间", false, "zh", "en", TranslationOutputModes.BilingualInline));

        // 2. 英 -> 中：未译英文词/缩写报漏译，但已译为“配电箱 (DB)”或纯构件代号“DN150”绝不误报
        Assert.True(DrawingQaAnalyzer.HasResidualSourceLanguage("VERIFY IN FIELD", false, "en", "zh", TranslationOutputModes.Replace));
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("配电箱 (DB)", false, "en", "zh", TranslationOutputModes.Replace));
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("DN150", false, "en", "zh", TranslationOutputModes.Replace));

        // 3. 保护词白名单命中不报漏译
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("同圆设计集团", false, "zh", "en", TranslationOutputModes.Replace, protectedKeywords: "同圆设计,TONGYUAN"));

        // 4. SHX 字体 ??? 问号风险诊断
        var cjkSingleByteRisk = DrawingQaAnalyzer.AnalyzeFontStyleRisk("simplex.shx", "", "", sampleHasCjk: true, sampleHasCyrillic: false);
        Assert.NotNull(cjkSingleByteRisk);
        Assert.Equal("cjk-singlebyte-shx", cjkSingleByteRisk!.RiskCode);
        Assert.Equal("Microsoft YaHei", cjkSingleByteRisk.RecommendedTypeFace);

        var cjkWithBigFontSafe = DrawingQaAnalyzer.AnalyzeFontStyleRisk("simplex.shx", "gbcbig.shx", "", sampleHasCjk: true, sampleHasCyrillic: false);
        Assert.Null(cjkWithBigFontSafe);

        var cyrillicInChineseBigFontRisk = DrawingQaAnalyzer.AnalyzeFontStyleRisk("simplex.shx", "gbcbig.shx", "", sampleHasCjk: false, sampleHasCyrillic: true);
        Assert.NotNull(cyrillicInChineseBigFontRisk);
        Assert.Equal("cyrillic-shx-mismatch", cyrillicInChineseBigFontRisk!.RiskCode);
        Assert.Equal("Arial", cyrillicInChineseBigFontRisk.RecommendedTypeFace);

        var ttfSafe = DrawingQaAnalyzer.AnalyzeFontStyleRisk("", "", "Microsoft YaHei", sampleHasCjk: true, sampleHasCyrillic: true);
        Assert.Null(ttfSafe);
    }

    [Theory]
    [InlineData("消防泵房", false, "zh", "en", "replace", true)]
    [InlineData("FIRE PUMP ROOM", false, "zh", "en", "replace", false)]
    [InlineData(@"{\fSimSun;地下一层平面图}", true, "zh", "en", "bilingual-layer", true)]
    [InlineData("Пожарный насос", false, "ru", "zh", "replace", true)]
    [InlineData("消防水泵", false, "ru", "zh", "replace", false)]
    [InlineData("Пожарный насос / 消防水泵", false, "ru", "zh", "bilingual-inline", false)]
    [InlineData("GENERAL NOTES", false, "en", "zh", "replace", true)]
    [InlineData("TYP.", false, "en", "zh", "replace", true)]
    [InlineData("U.O.N.", false, "en", "zh", "replace", true)]
    [InlineData("1ST FLOOR PLAN", false, "en", "zh", "replace", true)]
    [InlineData("建筑完成面标高 (FFL)", false, "en", "zh", "replace", false)]
    [InlineData("300x600mm", false, "en", "zh", "replace", false)]
    [InlineData("C30/37", false, "en", "zh", "replace", false)]
    [InlineData("±0.000", false, "en", "zh", "replace", false)]
    [InlineData(@"1. 施工说明\P2. CONCRETE GRADE C30", true, "en", "zh", "replace", true)]
    public void DrawingQaAnalyzer_ResidualLanguageMatrix(
        string text,
        bool isMText,
        string srcLang,
        string dstLang,
        string outputMode,
        bool expectedResidual)
    {
        var actual = DrawingQaAnalyzer.HasResidualSourceLanguage(text, isMText, srcLang, dstLang, outputMode);
        Assert.Equal(expectedResidual, actual);
    }

    [Theory]
    [InlineData("txt.shx", "", "", true, false, false, false, "cjk-singlebyte-shx")]
    [InlineData("romans.shx", "", "", true, false, false, false, "cjk-singlebyte-shx")]
    [InlineData("simplex.shx", "hztxt.shx", "", true, false, false, true, "missing-bigfont")]
    [InlineData("", "", "RomanS", true, false, false, false, "cjk-proxy-ttf")]
    [InlineData("tssdeng.shx", "hztxt.shx", "", false, true, false, false, "cyrillic-shx-mismatch")]
    [InlineData("txt.shx", "", "", false, true, false, false, "cyrillic-shx-mismatch")]
    [InlineData("custom_arch.shx", "", "", false, false, true, false, "missing-shx-file")]
    [InlineData("", "", "Arial", false, true, false, false, null)]
    [InlineData("", "", "SimSun", true, false, false, false, null)]
    public void DrawingQaAnalyzer_FontRiskMatrix(
        string file,
        string bigFont,
        string typeFace,
        bool hasCjk,
        bool hasCyrillic,
        bool primaryMissing,
        bool bigMissing,
        string? expectedRiskCode)
    {
        var risk = DrawingQaAnalyzer.AnalyzeFontStyleRisk(file, bigFont, typeFace, hasCjk, hasCyrillic, primaryMissing, bigMissing);
        Assert.Equal(expectedRiskCode, risk?.RiskCode);
    }

    [Theory]
    [InlineData("同圆设计集团股份有限公司", "", "同圆设计,TONGYUAN", true)]
    [InlineData("Drawing No. TY-A-101", "", "TY-A-,LOGO", true)]
    [InlineData("标准说明", "BLK_LOGO_TITLE", "LOGO_TITLE", true)]
    [InlineData("普通卫生间", "DOOR_TAG", "TONGYUAN,LOGO", false)]
    public void CadTextFilter_ProtectedKeywordsWhitelistAndSeparateLayerFormatting(
        string content,
        string blockName,
        string whitelist,
        bool expectedProtected)
    {
        Assert.Equal(expectedProtected, CadTextFilter.MatchesProtectedKeywords(content, blockName, whitelist));

        // 验证双语分图层输出模式下克隆实体仅写入纯译文（不拼接原文）
        var formatted = CadTextFilter.FormatOutput("办公室", "OFFICE", supportsMultiLine: true, TranslationOutputModes.BilingualSeparateLayer);
        Assert.Equal("OFFICE", formatted);
        Assert.Equal(TranslationOutputModes.BilingualSeparateLayer, TranslationOutputModes.Normalize("bilingual-layer"));
    }

    [Fact]
    public void TranslationMemoryService_CapacityTrimPreservesVerifiedEntries_AndLayerNameTruncatesSafely()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "tm-cap-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var svc = new TranslationMemoryService(tempPath, maxEntries: 50);
            svc.RecordBatch(new[] { ("关键审定词", "VERIFIED TERM") }, "zh", "en", DrawingStandards.Gb, isVerified: true);

            var unverifiedBatch = Enumerable.Range(1, 70)
                .Select(i => ($"自动词条_{i}", $"AUTO_TERM_{i}"))
                .ToArray();
            svc.RecordBatch(unverifiedBatch, "zh", "en", DrawingStandards.Gb, isVerified: false);

            var all = svc.LoadAllSnapshot();
            Assert.True(all.Count <= 50);
            Assert.True(svc.TryLookup("关键审定词", "zh", "en", DrawingStandards.Gb, out var val, out var ver));
            Assert.Equal("VERIFIED TERM", val);
            Assert.True(ver);

            // 超长图层名安全截断在 AutoCAD 255 字符上限内
            var veryLongLayer = new string('L', 260);
            var (srcLayer, dstLayer) = BilingualLayerNaming.BuildLayerPair(veryLongLayer, "en");
            Assert.True(srcLayer.Length <= 250);
            Assert.True(dstLayer.Length <= 250);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }
}

[Collection("GlossaryStaticState")]
public sealed class NonAiOfflineTranslationTests
{
    [Fact]
    public void NonAiEnglishDictionary_LoadsIsolatedEntriesAndSupportsMorphology_WithoutPollutingProGlossary()
    {
        var dict = NonAiEnglishDictionary.Instance;
        Assert.True(dict.EntryCount >= 40000);

        // 覆盖广泛通用英语词汇（来自独立 MIT ECDICT 词库）+ 复数/词尾还原
        Assert.True(dict.TryLookupEnglishWordWithMorphology("HOSPITAL", out var hospZh));
        Assert.Equal("医院", hospZh);
        Assert.True(dict.TryLookupEnglishWordWithMorphology("Certificate", out var certZh));
        Assert.Equal("证书", certZh);
        Assert.True(dict.TryLookupEnglishWordWithMorphology("ROOMS", out var roomZh));
        Assert.Equal("房间", roomZh);
        Assert.True(dict.TryLookupEnglishWordWithMorphology("Valves", out var valveZh));
        Assert.Equal("阀门", valveZh);
        Assert.True(dict.TryLookupEnglishWordWithMorphology("Installed", out var instZh));
        Assert.Contains("安装", instZh);

        // 确认专业词库未被独立英文词库污染（专业词库只包含 9 个专业内置分类）
        var proDoc = new GlossaryService().CreateDefaultDocument();
        Assert.Equal(9, proDoc.Categories.Count);
        Assert.True(proDoc.Terms.Count >= 6100);
        Assert.DoesNotContain(proDoc.Categories, c => c.Id == "nonai-en");
    }

    [Fact]
    public async Task LocalOfflineProvider_BypassesApiValidation_AndEnforcesEnglishOnly()
    {
        var settings = new AppSettings
        {
            Provider = new ProviderSettings
            {
                Type = ProviderTypes.LocalOffline,
                Endpoint = "",
                Model = "",
                SourceLanguage = "zh",
                TargetLanguage = "en"
            },
            Privacy = new PrivacySettings { AllowOnlineTranslation = false }
        };

        // 无需 API Key、无需 Endpoint、无需开启在线发送权限即可通过校验
        var key = ProviderValidation.ValidateAndGetApiKey(settings, overrideApiKey: null, requireOnlineConsent: true);
        Assert.Null(key);

        var provider = TranslationProviderFactory.Create(settings);
        Assert.IsType<LocalOfflineTranslationProvider>(provider);

        // 俄语方向在非AI模式下明确拒绝并给出清晰提示
        var ruSettings = AppSettings.WithLanguagePair(settings, "zh", "ru");
        var ruResults = await provider.TranslateAsync(new[] { new TranslationRequestItem("1", "办公室") }, ruSettings, CancellationToken.None);
        var ruItem = Assert.Single(ruResults);
        Assert.False(ruItem.Success);
        Assert.Equal("NON_AI_ENGLISH_ONLY", ruItem.ErrorCode);
    }

    [Theory]
    [InlineData("地下二层照明平面图", "zh", "en", DrawingStandards.Gb, "Basement Level 2")]
    [InlineData("一层平面图", "zh", "en", DrawingStandards.Eu, "Ground Floor")]
    [InlineData("二层平面图", "zh", "en", DrawingStandards.Eu, "1st Floor")]
    [InlineData("距地1200mm", "zh", "en", DrawingStandards.Us, "1200mm AFF")]
    [InlineData("距地1200mm", "zh", "en", DrawingStandards.Eu, "1200mm Above FFL")]
    [InlineData("甲级防火门 FM1021", "zh", "en", DrawingStandards.Gb, "Class A Fire Door FM1021")]
    [InlineData("C30防水混凝土", "zh", "en", DrawingStandards.Gb, "C30 Waterproof Concrete")]
    [InlineData("详见建施-05", "zh", "en", DrawingStandards.Gb, "Arch.-05")]
    [InlineData("比例 1:100", "zh", "en", DrawingStandards.Gb, "Scale 1:100")]
    [InlineData("SEE DETAIL A-101", "en", "zh", DrawingStandards.Us, "详见 A-101")]
    [InlineData("1200mm AFF", "en", "zh", DrawingStandards.Us, "距完成面 1200mm")]
    [InlineData("1ST FLOOR PLAN", "en", "zh", DrawingStandards.Eu, "二层平面图")]
    [InlineData("NEW STAINLESS VALVES", "en", "zh", DrawingStandards.Us, "阀门")]
    [InlineData("NOTES:", "en", "zh", DrawingStandards.Gb, "说明")]
    [InlineData("DRAWN BY", "en", "zh", DrawingStandards.Gb, "制图")]
    [InlineData("DRAWING TITLE", "en", "zh", DrawingStandards.Gb, "图纸名称")]
    [InlineData("CONFERENCE ROOM", "en", "zh", DrawingStandards.Us, "会议室")]
    [InlineData("NEW PARTITION WALL", "en", "zh", DrawingStandards.Us, "新建隔墙")]
    [InlineData("Architectural Floor Plan", "en", "zh", DrawingStandards.Gb, "建筑平面图")]
    [InlineData("VERIFY IN FIELD", "en", "zh", DrawingStandards.Us, "现场核实")]
    [InlineData("屋顶水箱间", "zh", "en", DrawingStandards.Gb, "Roof Water Tank Room")]
    [InlineData("消防楼梯间", "zh", "en", DrawingStandards.Gb, "Fire Stairwell")]
    [InlineData("玻璃隔断", "zh", "en", DrawingStandards.Gb, "Glass Partition")]
    [InlineData("HOSPITAL", "en", "zh", DrawingStandards.Gb, "医院")]
    [InlineData("CERTIFICATE", "en", "zh", DrawingStandards.Gb, "证书")]
    [InlineData("医院", "zh", "en", DrawingStandards.Gb, "Hospital")]
    [InlineData("电梯", "zh", "en", DrawingStandards.Eu, "LIFT")]
    [InlineData("电梯", "zh", "en", DrawingStandards.Us, "ELEVATOR")]
    [InlineData("[[CAD_FMT_0000]]配电室/值班室", "zh", "en", DrawingStandards.Gb, "[[CAD_FMT_0000]]")]
    public async Task LocalOfflineProvider_TranslatesEngineeringPhrasesAndPreservesFormatTokens(
        string input,
        string srcLang,
        string dstLang,
        string standard,
        string expectedSubstring)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nonai-tm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempTm = Path.Combine(tempDir, "tm.json");
        var tempGlossary = Path.Combine(tempDir, "glossary.json");
        try
        {
            var provider = new LocalOfflineTranslationProvider(new GlossaryService(), new TranslationMemoryService(tempTm));
            var settings = new AppSettings
            {
                Provider = new ProviderSettings
                {
                    Type = ProviderTypes.LocalOffline,
                    SourceLanguage = srcLang,
                    TargetLanguage = dstLang
                },
                Translation = new TranslationSettings
                {
                    DrawingStandard = standard,
                    UseTranslationMemory = true
                },
                GlossaryPath = tempGlossary
            };

            var results = await provider.TranslateAsync(new[] { new TranslationRequestItem("T1", input) }, settings, CancellationToken.None);
            var res = Assert.Single(results);
            Assert.True(res.Success, $"Expected success for '{input}', got error: {res.ErrorMessage}");
            Assert.NotNull(res.TranslatedText);
            Assert.Contains(expectedSubstring, res.TranslatedText!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public async Task LocalOfflineProvider_SafelySkipsFreeformLongSentences_WhileAllowingVerifiedTmAndExactStandardClauses()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nonai-long-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempTm = Path.Combine(tempDir, "tm.json");
        var tempGlossary = Path.Combine(tempDir, "glossary.json");
        try
        {
            var tm = new TranslationMemoryService(tempTm);
            var provider = new LocalOfflineTranslationProvider(new GlossaryService(), tm);
            var settings = new AppSettings
            {
                Provider = new ProviderSettings
                {
                    Type = ProviderTypes.LocalOffline,
                    SourceLanguage = "zh",
                    TargetLanguage = "en"
                },
                Translation = new TranslationSettings
                {
                    DrawingStandard = DrawingStandards.Gb,
                    OfflineUnmatchedPolicy = OfflineUnmatchedPolicies.SkipSafe
                },
                GlossaryPath = tempGlossary
            };

            // 1. 自由长句施工说明：非AI翻译明确不支持长句，安全返回未命中跳过（不输出半中半英残句）
            const string freeformLongNote = "施工过程中如发现管线交叉碰撞，施工单位应当及时通知设计代表现场协调修改并做好隐蔽验收记录。";
            var longRes = Assert.Single(await provider.TranslateAsync(new[] { new TranslationRequestItem("L1", freeformLongNote) }, settings, CancellationToken.None));
            Assert.False(longRes.Success);
            Assert.Equal("NON_AI_UNMATCHED", longRes.ErrorCode);

            // 2. 内置高频标准条文精确命中：直接 0ms 成功译出
            const string builtinClause = "图中尺寸除标高以米计外，均以毫米计。";
            var clauseRes = Assert.Single(await provider.TranslateAsync(new[] { new TranslationRequestItem("C1", builtinClause) }, settings, CancellationToken.None));
            Assert.True(clauseRes.Success);
            Assert.Contains("millimeters", clauseRes.TranslatedText!, StringComparison.OrdinalIgnoreCase);

            // 3. 人工审定记忆库（TM）中的长句也可 0ms 精确复用
            tm.RecordBatch(new[] { (freeformLongNote, "Verified TM translation for long note.") }, "zh", "en", DrawingStandards.Gb, isVerified: true);
            var tmRes = Assert.Single(await provider.TranslateAsync(new[] { new TranslationRequestItem("L2", freeformLongNote) }, settings, CancellationToken.None));
            Assert.True(tmRes.Success);
            Assert.Equal("Verified TM translation for long note.", tmRes.TranslatedText);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
            GlossaryService.InvalidateCache();
        }
    }

    // ==================== V1.0.2 结构配筋多标准准确转换测试 ====================

    [Theory]
    [InlineData("%%13212@200", DrawingStandards.Us, true, "%%c12-200 O.C.")]
    [InlineData("%%13212@200", DrawingStandards.Eu, false, "%%c12-200 c/c")]
    [InlineData("%%13212@200", DrawingStandards.Gb, false, "%%c12-200 c/c")]
    [InlineData("%%1308@100/200(2)", DrawingStandards.Us, true, "%%c8-100/200 O.C. (2-LEG)")]
    [InlineData("%%1308@100/200(2)", DrawingStandards.Us, false, "%%c8-100/200 O.C. (2-leg)")]
    [InlineData("%%1308@100/200(2)", DrawingStandards.Eu, false, "%%c8-100/200 c/c (2-leg)")]
    [InlineData("%%13210@100(4)/200(2)", DrawingStandards.Us, true, "%%c10-100(4-LEG)/200(2-LEG) O.C.")]
    [InlineData("%%13210@100(4)/200(2)", DrawingStandards.Eu, false, "%%c10-100(4-leg)/200(2-leg) c/c")]
    [InlineData("%%13212/14@200", DrawingStandards.Us, true, "%%c12/14-200 O.C.")]
    [InlineData("%%13212/14@200", DrawingStandards.Eu, false, "%%c12/14-200 c/c")]
    [InlineData("%%1306.5@200", DrawingStandards.Eu, false, "%%c6.5-200 c/c")]
    [InlineData("4%%13222", DrawingStandards.Us, true, "4-%%c22")]
    [InlineData("2%%13225+2%%13222", DrawingStandards.Eu, false, "2-%%c25+2-%%c22")]
    [InlineData("2%%13222+(2%%13212)", DrawingStandards.Us, true, "2-%%c22+(2-%%c12)")]
    [InlineData("G4%%13212", DrawingStandards.Us, true, "4-%%c12 (SIDE)")]
    [InlineData("G4%%13212", DrawingStandards.Eu, false, "4-%%c12 (Side)")]
    [InlineData("N6%%13214", DrawingStandards.Us, true, "6-%%c14 (TORSION)")]
    [InlineData("N6%%13214", DrawingStandards.Eu, false, "6-%%c14 (Torsion)")]
    [InlineData("%%13214", DrawingStandards.Eu, false, "%%c14")]
    [InlineData("C12@200", DrawingStandards.Us, true, "%%c12-200 O.C.")]
    [InlineData("C12@200", DrawingStandards.Eu, false, "%%c12-200 c/c")]
    [InlineData("A8@100/200(2)", DrawingStandards.Us, true, "%%c8-100/200 O.C. (2-LEG)")]
    [InlineData("A8@100/200(2)", DrawingStandards.Eu, false, "%%c8-100/200 c/c (2-leg)")]
    [InlineData("C12/14@150", DrawingStandards.Eu, false, "%%c12/14-150 c/c")]
    [InlineData("4C22", DrawingStandards.Eu, false, "4-%%c22")]
    [InlineData("2C25+2C22", DrawingStandards.Us, true, "2-%%c25+2-%%c22")]
    [InlineData("G4C12", DrawingStandards.Us, true, "4-%%c12 (SIDE)")]
    [InlineData("Φ10@150", DrawingStandards.Us, true, "%%c10-150 O.C.")]
    [InlineData("%%c12@200", DrawingStandards.Eu, false, "%%c12-200 c/c")]
    [InlineData("B:X%%13210@150;Y%%13210@150", DrawingStandards.Eu, false, "B:X%%c10-150 c/c;Y%%c10-150 c/c")]
    public void RebarNotationConverter_ConvertsChineseRebarByDrawingStandard_WithoutAtSign(
        string input,
        string standard,
        bool usUpper,
        string expected)
    {
        var actual = RebarNotationConverter.Convert(input, "zh", "en", standard, usUpper, isMText: false, out var converted);
        Assert.True(converted);
        Assert.Equal(expected, actual);
        Assert.DoesNotContain("@", actual, StringComparison.Ordinal);
        Assert.DoesNotContain("%%13", actual, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("%%13212@200", "%%c12 ш.200")]
    [InlineData("%%1308@100/200(2)", "%%c8 ш.100/200 (2-ветв.)")]
    [InlineData("4%%13222", "4-%%c22")]
    public void RebarNotationConverter_ConvertsChineseRebarToRussianGost(string input, string expected)
    {
        var actual = RebarNotationConverter.Convert(input, "zh", "ru", DrawingStandards.Gb, false, isMText: false, out var converted);
        Assert.True(converted);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("Ø12-200 c/c", "%%c12@200")]
    [InlineData("%%c12-200 O.C.", "%%c12@200")]
    [InlineData("Ø12 @ 200 O.C.", "%%c12@200")]
    [InlineData("Ø8-100/200 c/c (2-leg)", "%%c8@100/200(2)")]
    [InlineData("%%c8-100/200 O.C. (2-LEG)", "%%c8@100/200(2)")]
    [InlineData("%%c10-100(4-LEG)/200(2-LEG) O.C.", "%%c10@100(4)/200(2)")]
    [InlineData("H12-200 c/c", "%%c12@200")]
    [InlineData("R8-100/200 c/c (2-leg)", "%%c8@100/200(2)")]
    [InlineData("4-Ø22", "4%%c22")]
    [InlineData("2-Ø25+2-Ø22", "2%%c25+2%%c22")]
    [InlineData("4H22", "4%%c22")]
    [InlineData("#4 @ 8\" O.C.", "#4@8\"")]
    [InlineData("#5-12\" O.C.", "#5@12\"")]
    [InlineData("4-%%c12 (SIDE)", "G4%%c12")]
    [InlineData("4-Ø14 (TORSION)", "N4%%c14")]
    public void RebarNotationConverter_ConvertsForeignRebarToChineseStandard(string input, string expected)
    {
        var actual = RebarNotationConverter.Convert(input, "en", "zh", DrawingStandards.Gb, false, isMText: false, out var converted);
        Assert.True(converted);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("C30")]
    [InlineData("C30/37")]
    [InlineData("C25")]
    [InlineData("HRB400")]
    [InlineData("B500B")]
    [InlineData("KL1(2)")]
    [InlineData("DN150")]
    [InlineData("%%c100")]
    [InlineData("A1")]
    [InlineData("B2")]
    [InlineData("user12@163.com")]
    [InlineData("±0.000")]
    public void RebarNotationConverter_DoesNotCorruptConcreteGradesAxesOrPipes(string input)
    {
        var zhToEn = RebarNotationConverter.Convert(input, "zh", "en", DrawingStandards.Us, true, isMText: false, out var conv1);
        Assert.False(conv1);
        Assert.Equal(input, zhToEn);

        var enToZh = RebarNotationConverter.Convert(input, "en", "zh", DrawingStandards.Gb, false, isMText: false, out var conv2);
        Assert.False(conv2);
        Assert.Equal(input, enToZh);
    }

    [Fact]
    public void RebarNotationConverter_PreservesMTextControls_AndIntegratesWithFilterAndQa()
    {
        // 1. MText 控制码无损保留
        const string mtext = @"{\fSimSun|b0|i0;%%13212@200\P双层双向}";
        var convertedMText = RebarNotationConverter.Convert(mtext, "zh", "en", DrawingStandards.Us, true, isMText: true, out var changed);
        Assert.True(changed);
        Assert.Equal(@"{\fSimSun|b0|i0;%%c12-200 O.C.\P双层双向}", convertedMText);

        // 2. CadTextFilter 放行纯配筋标注（TSSD / PKPM / 外文配筋），同时仍拦截混凝土等级 C30/37
        Assert.True(CadTextFilter.NeedsTranslation("%%13212@200", isMText: false, "zh", skipCodes: true));
        Assert.True(CadTextFilter.NeedsTranslation("C12@200", isMText: false, "zh", skipCodes: true));
        Assert.True(CadTextFilter.NeedsTranslation("4%%13222", isMText: false, "zh", skipCodes: true));
        Assert.True(CadTextFilter.NeedsTranslation("4-Ø22", isMText: false, "en", skipCodes: true));
        Assert.False(CadTextFilter.NeedsTranslation("C30/37", isMText: false, "zh", skipCodes: true));
        Assert.False(CadTextFilter.NeedsTranslation("KL1(2)", isMText: false, "zh", skipCodes: true));

        // 3. 纯配筋 0ms 直译快路径（纯配筋直接完成；混合文字返回 false 交由主翻译流程继续译中文）
        Assert.True(RebarNotationConverter.TryTranslatePureRebarFastPath("%%1308@100/200(2)", false, "zh", "en", DrawingStandards.Eu, false, out var pureEu));
        Assert.Equal("%%c8-100/200 c/c (2-leg)", pureEu);
        Assert.False(RebarNotationConverter.TryTranslatePureRebarFastPath("板底筋 %%13210@150 双层双向", false, "zh", "en", DrawingStandards.Us, true, out _));

        // 4. 出图质检雷达：残留未转换的 TSSD %%13212@200 判为漏译；已转为 %%c12-200 O.C. 判为通过
        Assert.True(DrawingQaAnalyzer.HasResidualSourceLanguage("%%13212@200", false, "zh", "en", TranslationOutputModes.Replace));
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage("%%c12-200 O.C.", false, "zh", "en", TranslationOutputModes.Replace));
    }

    [Fact]
    public async Task LocalOfflineProvider_TranslatesPureAndMixedRebar_ByDrawingStandard()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CadTranslate_RebarNonAi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempTm = Path.Combine(tempDir, "tm.json");
        var tempGlossary = Path.Combine(tempDir, "glossary.json");
        try
        {
            var provider = new LocalOfflineTranslationProvider(new GlossaryService(), new TranslationMemoryService(tempTm));

            // 1. 美标 zh -> en
            var usSettings = new AppSettings
            {
                Provider = new ProviderSettings { Type = ProviderTypes.LocalOffline, SourceLanguage = "zh", TargetLanguage = "en" },
                Translation = new TranslationSettings { DrawingStandard = DrawingStandards.Us, UsUppercaseStyle = true },
                GlossaryPath = tempGlossary
            };
            var usResp = await provider.TranslateAsync(
                new[]
                {
                    new TranslationRequestItem("R1", "%%1308@100/200(2)"),
                    new TranslationRequestItem("R2", "板底筋 %%13210@150 双层双向")
                },
                usSettings,
                CancellationToken.None);

            Assert.True(usResp[0].Success);
            Assert.Equal("%%c8-100/200 O.C. (2-LEG)", usResp[0].TranslatedText);
            Assert.True(usResp[1].Success);
            Assert.Equal("SLAB BOT. BARS %%c10-150 O.C. T&B E.W.", usResp[1].TranslatedText);

            // 2. 欧标 zh -> en
            var euSettings = new AppSettings
            {
                Provider = new ProviderSettings { Type = ProviderTypes.LocalOffline, SourceLanguage = "zh", TargetLanguage = "en" },
                Translation = new TranslationSettings { DrawingStandard = DrawingStandards.Eu, UsUppercaseStyle = false },
                GlossaryPath = tempGlossary
            };
            var euResp = await provider.TranslateAsync(
                new[]
                {
                    new TranslationRequestItem("R3", "C12@200"),
                    new TranslationRequestItem("R4", "板底筋 %%13210@150 双层双向")
                },
                euSettings,
                CancellationToken.None);

            Assert.True(euResp[0].Success);
            Assert.Equal("%%c12-200 c/c", euResp[0].TranslatedText);
            Assert.True(euResp[1].Success);
            Assert.Equal("Slab Bottom Bars %%c10-150 c/c T&B B/W", euResp[1].TranslatedText);

            // 3. 外图汉化 en -> zh（欧标与美标分别按所选标准准确汉化）
            var euToZhSettings = new AppSettings
            {
                Provider = new ProviderSettings { Type = ProviderTypes.LocalOffline, SourceLanguage = "en", TargetLanguage = "zh" },
                Translation = new TranslationSettings { DrawingStandard = DrawingStandards.Eu },
                GlossaryPath = tempGlossary
            };
            var euToZhResp = await provider.TranslateAsync(
                new[]
                {
                    new TranslationRequestItem("R5", "Ø12-200 c/c"),
                    new TranslationRequestItem("R6", "Ø10-150 c/c T&B B/W")
                },
                euToZhSettings,
                CancellationToken.None);

            Assert.True(euToZhResp[0].Success);
            Assert.Equal("%%c12@200", euToZhResp[0].TranslatedText);
            Assert.True(euToZhResp[1].Success);
            Assert.Contains("%%c10@150", euToZhResp[1].TranslatedText!, StringComparison.Ordinal);
            Assert.Contains("双层双向", euToZhResp[1].TranslatedText!, StringComparison.Ordinal);

            var usToZhSettings = new AppSettings
            {
                Provider = new ProviderSettings { Type = ProviderTypes.LocalOffline, SourceLanguage = "en", TargetLanguage = "zh" },
                Translation = new TranslationSettings { DrawingStandard = DrawingStandards.Us },
                GlossaryPath = tempGlossary
            };
            var usToZhResp = await provider.TranslateAsync(
                new[] { new TranslationRequestItem("R7", "Ø10-150 O.C. T&B E.W.") },
                usToZhSettings,
                CancellationToken.None);

            Assert.True(usToZhResp[0].Success);
            Assert.Contains("%%c10@150", usToZhResp[0].TranslatedText!, StringComparison.Ordinal);
            Assert.Contains("双层双向", usToZhResp[0].TranslatedText!, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public void LocateViewportFraming_PreservesAspectRatioAndHandlesDegenerateExtents()
    {
        // 1. 常规单行工程文字（宽 1200, 高 300）在 16:9 视口下居中留白并保持视口纵横比
        var (w1, h1) = TextStyleAdjustCalculator.ComputeLocateFramedViewSize(1200, 300, 16000, 9000);
        Assert.True(w1 >= 1200 * 3.0);
        Assert.True(h1 >= 300 * 5.5);
        Assert.InRange(w1 / h1, 16.0 / 9.0 - 0.05, 16.0 / 9.0 + 0.05);

        // 2. 退化/零宽高或 NaN 输入不崩溃、返回有效正视口尺寸
        var (w2, h2) = TextStyleAdjustCalculator.ComputeLocateFramedViewSize(0, double.NaN, 0, 0);
        Assert.True(w2 >= 1.0 && !double.IsNaN(w2) && !double.IsInfinity(w2));
        Assert.True(h2 >= 1.0 && !double.IsNaN(h2) && !double.IsInfinity(h2));
    }
}

public sealed class V110FirstPrinciplesAuditRegressionTests
{
    [Fact]
    public void TextTranslationPipeline_ResolvesFastPathBeforePlaceholderLock_AndRestoresAllTokens()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CadTranslate_Pipeline_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tmPath = Path.Combine(tempDir, "tm.json");
        var glossaryPath = Path.Combine(tempDir, "glossary.json");
        try
        {
            var tm = new TranslationMemoryService(tmPath);
            tm.RecordBatch(new[] { ("消防水池", "Verified Fire Cistern") }, "zh", "en", DrawingStandards.Us, isVerified: true);

            var glossarySvc = new GlossaryService();
            var matcher = glossarySvc.LoadMatcherCached(glossaryPath, "zh", "en", true, EngineeringDisciplines.General, DrawingStandards.Us);

            var settings = new AppSettings
            {
                Provider = new ProviderSettings { Type = ProviderTypes.OpenAiCompatible, SourceLanguage = "zh", TargetLanguage = "en" },
                Translation = new TranslationSettings
                {
                    DrawingStandard = DrawingStandards.Us,
                    UsUppercaseStyle = true,
                    GlossaryMode = GlossaryConstraintModes.PlaceholderLock,
                    UseTranslationMemory = true,
                    UseExactGlossaryFastPath = true
                },
                GlossaryPath = glossaryPath
            };

            var ctx = TextPipelineContext.Create(settings, matcher, tm);

            // 1. 纯配筋 0ms 直译（按美标 US，不被默认 GB 覆盖）
            var rebarPrepared = TextTranslationPipeline.Prepare("%%1308@100/200(2)", isMText: false, isDimension: false, ctx);
            Assert.True(TextTranslationPipeline.TryResolveLocalFastPath(rebarPrepared, ctx, out var rebarOut, out var rebarSrc));
            Assert.Equal("rebar", rebarSrc);
            Assert.Equal("%%c8-100/200 O.C. (2-LEG)", rebarOut);

            // 2. 即使开启 PlaceholderLock，人工审定 TM 仍必须在占位符替换前 0ms 命中
            var tmPrepared = TextTranslationPipeline.Prepare("消防水池", isMText: false, isDimension: false, ctx);
            Assert.True(TextTranslationPipeline.TryResolveLocalFastPath(tmPrepared, ctx, out var tmOut, out var tmSrc));
            Assert.Equal("tm-verified", tmSrc);
            Assert.Equal("Verified Fire Cistern", tmOut);

            // 3. 混合文本严格校验并还原 TermTokens + FormatTokens，绝不泄漏 [[T0]] 或 [[CAD_FMT_0000]]
            var mixedPrepared = TextTranslationPipeline.Prepare(@"{\fSimSun;混凝土强度等级 C30}", isMText: true, isDimension: false, ctx);
            Assert.NotEqual(mixedPrepared.CacheKey, TextTranslationPipeline.Prepare(@"{\fArial;混凝土强度等级 C30}", isMText: true, isDimension: false, ctx).CacheKey);

            var simulatedModelOutput = mixedPrepared.FinalProtectedText.Replace("等级", "Grade");
            Assert.True(TextTranslationPipeline.TryRestoreAllTokens(
                simulatedModelOutput,
                mixedPrepared.FormatTokens,
                mixedPrepared.TermTokens,
                glossarySvc,
                out var restored,
                out _));
            Assert.DoesNotContain("[[T", restored, StringComparison.Ordinal);
            Assert.DoesNotContain("[[CAD_FMT_", restored, StringComparison.Ordinal);
            Assert.StartsWith(@"{\fSimSun;", restored, StringComparison.Ordinal);

            // 4. 缺失或残缺占位符必须被拒绝
            Assert.False(TextTranslationPipeline.TryRestoreAllTokens(
                "Corrupted output without tokens",
                mixedPrepared.FormatTokens,
                mixedPrepared.TermTokens,
                glossarySvc,
                out _,
                out _));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public void CadTextFilter_LinearTokenizer_CompletesPathologicalInputsInMilliseconds()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var pathologicalMeasurement = string.Join(" ", Enumerable.Range(1, 35).Select(i => i.ToString("D2"))) + " TOTAL";
        var pathologicalMember = "A1" + string.Concat(Enumerable.Repeat("-1", 35)) + " NOTE";

        Assert.True(CadTextFilter.NeedsTranslation(pathologicalMeasurement, isMText: false, "en", skipCodes: true));
        Assert.True(CadTextFilter.NeedsTranslation(pathologicalMember, isMText: false, "en", skipCodes: true));
        Assert.False(CadTextFilter.NeedsTranslation("2.0 kN/m²", isMText: false, "en", skipCodes: true));
        Assert.False(CadTextFilter.NeedsTranslation("150 kg/m³", isMText: false, "en", skipCodes: true));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 200, $"Expected linear-time filter (<200ms), took {sw.ElapsedMilliseconds}ms");
    }

    [Theory]
    [InlineData("1C16", EngineeringDisciplines.General)]
    [InlineData("2C20", EngineeringDisciplines.General)]
    [InlineData("3C32", EngineeringDisciplines.General)]
    [InlineData("2C20", EngineeringDisciplines.Electrical)]
    [InlineData("4C22", EngineeringDisciplines.Electrical)]
    [InlineData("2-T8", EngineeringDisciplines.General)]
    [InlineData("4-T12", EngineeringDisciplines.Electrical)]
    [InlineData("1-R20", EngineeringDisciplines.Architecture)]
    public void RebarNotationConverter_ProtectsElectricalBreakersLampsAndRValues(string input, string discipline)
    {
        var zhOut = RebarNotationConverter.Convert(input, "zh", "en", DrawingStandards.Us, true, isMText: false, out var zhConv, discipline);
        Assert.False(zhConv);
        Assert.Equal(input, zhOut);

        var enOut = RebarNotationConverter.Convert(input, "en", "zh", DrawingStandards.Gb, false, isMText: false, out var enConv, discipline);
        Assert.False(enConv);
        Assert.Equal(input, enOut);
    }

    [Fact]
    public void RebarNotationConverter_ExplicitStructuralDiscipline_AllowsBareLetterRebar()
    {
        var converted = RebarNotationConverter.Convert("2C20", "zh", "en", DrawingStandards.Eu, false, isMText: false, out var ok, EngineeringDisciplines.Structure);
        Assert.True(ok);
        Assert.Equal("2-%%c20", converted);
    }

    [Fact]
    public void EngineeringPatternTranslator_FixesDoubleFloorAndUnitlessHeights()
    {
        static string? NoSub(string _) => null;
        Assert.True(EngineeringPatternTranslator.TryTranslate("3层平面图", "zh", "en", DrawingStandards.Gb, NoSub, out var floorPlan));
        Assert.Equal("3rd Floor Plan", floorPlan);
        Assert.DoesNotContain("Floor Floor", floorPlan, StringComparison.OrdinalIgnoreCase);

        // 无单位安装高度不再凭空捏造 "mm"
        Assert.True(EngineeringPatternTranslator.TryTranslate("距地1.4", "zh", "en", DrawingStandards.Us, NoSub, out var hNoUnit));
        Assert.DoesNotContain("mm", hNoUnit, StringComparison.OrdinalIgnoreCase);

        // 带显式单位保留原单位
        Assert.True(EngineeringPatternTranslator.TryTranslate("底距地1400mm", "zh", "en", DrawingStandards.Gb, NoSub, out var hWithUnit));
        Assert.Contains("1400mm", hWithUnit, StringComparison.Ordinal);

        // 区分底标高/顶标高语义
        Assert.True(EngineeringPatternTranslator.TryTranslate("底标高-1.500", "zh", "en", DrawingStandards.Gb, NoSub, out var botElev));
        Assert.Contains("Bot.", botElev, StringComparison.OrdinalIgnoreCase);
        Assert.True(EngineeringPatternTranslator.TryTranslate("顶标高+3.600", "zh", "en", DrawingStandards.Gb, NoSub, out var topElev));
        Assert.Contains("Top", topElev, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DrawingStandardFormatter_PreservesMTextControlsAndStartOfStringUnits()
    {
        // \O \o \k \h0.8x; 在 MText 全大写模式下必须完整保留原大小写
        var mtext = @"{\Oconcrete\o \h0.8x;slab \knote\k} 200mm";
        var formatted = DrawingStandardFormatter.Format(mtext, "en", DrawingStandards.Us, usUppercaseStyle: true, isMText: true);
        Assert.Contains(@"\O", formatted, StringComparison.Ordinal);
        Assert.Contains(@"\o", formatted, StringComparison.Ordinal);
        Assert.Contains(@"\h0.8x;", formatted, StringComparison.Ordinal);
        Assert.Contains(@"\k", formatted, StringComparison.Ordinal);
        Assert.Contains("200mm", formatted, StringComparison.Ordinal);
        Assert.Contains("SLAB", formatted, StringComparison.Ordinal);

        // 冒号后及句首的无歧义 SI 单位保持法定大小写，普通英文词转为全大写
        var unitText = DrawingStandardFormatter.Format("unit:kPa / MPa", "en", DrawingStandards.Us, usUppercaseStyle: true, isMText: false);
        Assert.Equal("UNIT:kPa / MPa", unitText);
    }

    [Fact]
    public void MTextFormatProtector_HandlesBackslashPathsStandaloneSymbolsAndRejectsHallucinatedTokens()
    {
        // 单遍扫描不误拆双反斜杠路径
        var strippedPath = MTextFormatProtector.StripForAnalysis(@"C:\\Projects\\Name", isMText: true);
        Assert.Contains(@"C:\Projects\Name", strippedPath, StringComparison.Ordinal);

        // 独立 %%p 与 %%c 控制码在保护阶段被隔离
        var (prot, tokens) = MTextFormatProtector.Protect("%%p0.000 标高", isMText: false);
        Assert.NotEmpty(tokens);
        Assert.True(MTextFormatProtector.TryRestore(prot.Replace("标高", "ELEV."), tokens, out var okRestored, out _));
        Assert.Equal("%%p0.000 ELEV.", okRestored);

        // 模型幻觉编造的未注册占位符必须被拒绝
        Assert.False(MTextFormatProtector.TryRestore("[[CAD_FMT_9999]] ELEV.", tokens, out _, out _));

        // 复制包含花括号的控制符占位符导致括号不平衡必须被拒绝
        var (braceProt, braceTokens) = MTextFormatProtector.Protect(@"{\fSimSun;混凝土}", isMText: true);
        var dupBraceOutput = braceProt + " " + braceTokens.Keys.First();
        Assert.False(MTextFormatProtector.TryRestore(dupBraceOutput, braceTokens, out _, out _));
    }

    [Fact]
    public void ParagraphTaskBuilder_HandlesGeodeticCoordinatesMeterUnitsAndDepthZeroParagraphSplit()
    {
        // 1. 测绘级大坐标 (500000, 3500000) 旋转 37° 且两行略有角度差 0.004 rad 时仍能正确聚簇（不因绕原点旋转产生上千米漂移）
        var rot1 = 37.0 * Math.PI / 180.0;
        var rot2 = rot1 + 0.004;
        var h = 0.25; // 米制图纸（h=0.25m，小于 1.0）
        var dx = Math.Sin(rot1) * (h * 1.6);
        var dy = -Math.Cos(rot1) * (h * 1.6);

        var line1 = new TextSpatialInfo("H1", "DBText", "第一行设计说明内容", "第一行设计说明内容", "NOTE", "Standard", false, 500000.0, 3500000.0, h, rot1, 0, 1.0, 4.0, h);
        var line2 = new TextSpatialInfo("H2", "DBText", "第二行设计说明内容", "第二行设计说明内容", "NOTE", "Standard", false, 500000.0 + dx, 3500000.0 + dy, h, rot2, 0, 1.0, 4.0, h);

        var builder = new ParagraphTaskBuilder();
        var clusters = builder.BuildClusters(new[] { line1, line2 }, x => x, TranslationMode.DesignNote);
        Assert.Single(clusters);
        Assert.Equal(2, clusters[0].Items.Count);

        // 2. 花括号深度 0 处的 \P 拆分，不破坏 {\fArial;Line1\PLine2} 内部括号结构
        var parts = ParagraphMerger.SplitTopLevelParagraphBreaks(@"{\fArial;第一行\P第二行}\P第三行");
        Assert.Equal(2, parts.Count);
        Assert.Equal(@"{\fArial;第一行\P第二行}", parts[0]);
        Assert.Equal("第三行", parts[1]);
    }

    [Fact]
    public void ExcelXlsxReader_SkipsChinesePhoneticRuns_IgnoresFormulaErrors_AndBoundsColumnIndex()
    {
        var tempXlsx = Path.Combine(Path.GetTempPath(), $"CadTranslate_RPh_{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var fs = new FileStream(tempXlsx, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
            {
                void WriteXml(string path, string xml)
                {
                    var e = zip.CreateEntry(path);
                    using var sw = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                    sw.Write(xml);
                }

                WriteXml("xl/workbook.xml",
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
                WriteXml("xl/_rels/workbook.xml.rels",
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
                WriteXml("xl/sharedStrings.xml",
                    "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                    "<si><t>原文</t></si>" +
                    "<si><t>译文</t></si>" +
                    "<si><t>配电室</t><rPh sb=\"0\" eb=\"3\"><t>PEI DIAN SHI</t></rPh><phoneticPr fontId=\"1\"/></si>" +
                    "</sst>");
                WriteXml("xl/worksheets/sheet1.xml",
                    "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" +
                    "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c></row>" +
                    "<row r=\"2\"><c r=\"A2\" t=\"s\"><v>2</v></c><c r=\"B2\" t=\"e\"><v>#N/A</v></c></row>" +
                    "</sheetData></worksheet>");
            }

            var sheet = ExcelXlsxReader.ReadFirstSheet(tempXlsx);
            Assert.Single(sheet.Rows);
            Assert.Equal("配电室", sheet.Rows[0][0]); // 绝不混入 "PEI DIAN SHI"
            Assert.Equal(string.Empty, sheet.Rows[0][1]); // 公式错误 #N/A 过滤为空

            Assert.True(ExcelXlsxReader.TryParseColumnIndex("XFD1", out var maxCol) && maxCol == 16383);
            Assert.False(ExcelXlsxReader.TryParseColumnIndex("ZZZZ1", out _));
        }
        finally
        {
            try { if (File.Exists(tempXlsx)) File.Delete(tempXlsx); } catch { }
        }
    }

    [Fact]
    public void TranslationMemoryAndGlossary_PreserveVerifiedEntries_AndMatchCjkAdjacentAscii()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CadTranslate_TmGloss_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tmPath = Path.Combine(tempDir, "tm.json");
        var glossaryPath = Path.Combine(tempDir, "glossary.json");
        try
        {
            // 1. 人工审定 TM 条目不会被后写入的普通自动缓存覆盖（即便落盘重载）
            var tm = new TranslationMemoryService(tmPath);
            tm.RecordBatch(new[] { ("剪力墙", "Verified Shear Wall") }, "zh", "en", DrawingStandards.Gb, isVerified: true);
            tm.RecordBatch(new[] { ("剪力墙", "Auto Shear Wall") }, "zh", "en", DrawingStandards.Gb, isVerified: false);

            var tmReloaded = new TranslationMemoryService(tmPath);
            Assert.True(tmReloaded.TryLookup("剪力墙", "zh", "en", DrawingStandards.Gb, out var hit, out var isVerified));
            Assert.True(isVerified);
            Assert.Equal("Verified Shear Wall", hit);

            // 2. 词库支持紧邻中文字符的 ASCII 术语匹配（如 "采用C30混凝土" / "安装PVC管"）
            var doc = new GlossaryDocument
            {
                SchemaVersion = 1,
                BuiltinVersion = "999.0",
                Categories = new List<GlossaryCategory> { new() { Id = "test", Name = "测试" } },
                Terms = new List<GlossaryEntry>
                {
                    new() { Id = "1", CategoryId = "test", Zh = "PVC", En = "PVC Conduit" }
                }
            };
            var svc = new GlossaryService();
            svc.SaveDocument(glossaryPath, doc);
            var matcher = svc.LoadMatcherCached(glossaryPath, "zh", "en", true);
            var (prot, tokens) = matcher.ProtectTerms("安装PVC管");
            Assert.Contains("PVC Conduit", tokens.Values);
            Assert.Contains("[[T", prot, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
            GlossaryService.InvalidateCache();
        }
    }

    [Fact]
    public void DrawingQaAnalyzer_FixesBilingualUnitFalseNegative_AndDetectsVisualTextOverlaps()
    {
        // 1. 双语模式下仅有工程单位 mm / C30 不应掩盖未翻译的中文
        Assert.True(DrawingQaAnalyzer.HasResidualSourceLanguage(
            "混凝土强度等级 C30 / 200mm",
            isMText: false,
            sourceLanguage: "zh",
            targetLanguage: "en",
            outputMode: TranslationOutputModes.BilingualInline));

        // 真正包含英文译文单词时判定为已译
        Assert.False(DrawingQaAnalyzer.HasResidualSourceLanguage(
            "混凝土强度等级 C30 / Concrete Grade C30",
            isMText: false,
            sourceLanguage: "zh",
            targetLanguage: "en",
            outputMode: TranslationOutputModes.BilingualInline));

        // 2. 文字压盖碰撞检测：检出真实重叠对，跳过无重叠与跨空间文字
        var boxes = new List<QaTextBox2D>
        {
            new("A1", "MODEL", "模型空间", "Model", "TEXT", "DBText", "MECHANICAL ROOM EQUIPMENT", 0, 0, 120, 10, 10, false, 1.0),
            new("A2", "MODEL", "模型空间", "Model", "TEXT", "DBText", "ELECTRICAL SHAFT", 60, 2, 160, 12, 10, false, 1.0),
            new("A3", "MODEL", "模型空间", "Model", "TEXT", "DBText", "FAR AWAY LABEL", 500, 500, 620, 510, 10, false, 1.0),
            new("B1", "LAYOUT1", "布局:A1", "A1", "TEXT", "DBText", "SAME COORDS OTHER SPACE", 0, 0, 120, 10, 10, false, 1.0)
        };

        var overlaps = DrawingQaAnalyzer.DetectTextOverlaps(boxes);
        Assert.Single(overlaps);
        Assert.Equal("A1", overlaps[0].PrimaryHandle);
        Assert.Equal("A2", overlaps[0].CollidingHandle);
        Assert.True(overlaps[0].OverlapRatio >= 0.35);
        Assert.Equal("严重压盖", overlaps[0].Severity);
    }

    [Fact]
    public void AtomicFileStore_AndHistoryUnsavedMigration_WorkReliably()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "CadTranslate_AtomicHist_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var probeFile = Path.Combine(tempDir, "atomic.json");
            AtomicFileStore.WriteAllTextAtomic(probeFile, "{\"ok\":1}");
            AtomicFileStore.WriteAllTextAtomic(probeFile, "{\"ok\":2}");
            Assert.Equal("{\"ok\":2}", AtomicFileStore.ReadAllTextWithRetry(probeFile));

            // 模拟未保存图纸先产生历史，再 SAVEAS 为正式路径后自动按 FingerprintGuid 迁移继承
            var svc = new TranslationHistoryService(tempDir);
            var guid = "12345678-90AB-CDEF-1234-567890ABCDEF";
            var unsavedId = TranslationHistoryService.ResolveDrawingIdentity(string.Empty, guid, "Drawing1.dwg");
            svc.AppendEntries(unsavedId, new[]
            {
                new TranslationHistoryEntry
                {
                    TargetHandle = "1A2B",
                    SourceContent = "一层平面图",
                    InitialTranslatedContent = "1st Floor Plan",
                    CurrentTranslatedContent = "1st Floor Plan"
                }
            });

            var savedId = TranslationHistoryService.ResolveDrawingIdentity(@"C:\Projects\BuildingA.dwg", guid, "BuildingA.dwg");
            var loaded = svc.Load(savedId);
            Assert.Single(loaded.Entries);
            Assert.Equal("1A2B", loaded.Entries[0].TargetHandle);
            Assert.Equal(savedId.DrawingKey, loaded.DrawingKey);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CadTranslate;

public interface ITranslationProvider
{
    Task<IReadOnlyList<TranslationResultItem>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        CancellationToken cancellationToken);
}

public sealed record ConnectionTestResult(bool Success, string Message, long ElapsedMs, string? SampleTranslation = null);

public sealed record ModelFetchResult(bool Success, IReadOnlyList<string> Models, string Message, long ElapsedMs);

public static class ProviderValidation
{
    public static bool IsLoopbackEndpoint(string endpoint)
    {
        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    public static string? ValidateAndGetApiKey(AppSettings settings, string? overrideApiKey = null, bool requireOnlineConsent = true)
    {
        // 纯本地离线模式 [灰度]：零网络请求，完全免 API Key、免接口地址、免在线发送权限。
        if (ProviderTypes.IsLocalOffline(settings.Provider.Type))
        {
            return null;
        }

        if (requireOnlineConsent && !settings.Privacy.AllowOnlineTranslation)
        {
            throw new InvalidOperationException("在线翻译尚未启用。请点击“翻译设置”开启“允许将选中的图纸文字发送至配置的在线服务”。");
        }

        if (string.IsNullOrWhiteSpace(settings.Provider.Endpoint))
        {
            throw new InvalidOperationException("未配置 API 地址（provider.endpoint）。请先在“翻译设置”中配置。");
        }

        if (!Uri.TryCreate(settings.Provider.Endpoint.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("API 地址格式无效，请填写有效的 http:// 或 https:// 地址。");
        }

        var isOpenAi = string.Equals(settings.Provider.Type, "openai-compatible", StringComparison.OrdinalIgnoreCase);
        if (isOpenAi && string.IsNullOrWhiteSpace(settings.Provider.Model))
        {
            throw new InvalidOperationException("未配置模型名称（provider.model）。请在“翻译设置”中获取或填写服务商模型名。");
        }

        var apiKey = !string.IsNullOrWhiteSpace(overrideApiKey)
            ? overrideApiKey!.Trim()
            : ApiKeyStore.Read(settings.Provider.ApiKeyEnvironmentVariable);

        if (string.IsNullOrWhiteSpace(apiKey) && !uri.IsLoopback)
        {
            throw new InvalidOperationException(
                $"未检测到 API Key（环境变量 {settings.Provider.ApiKeyEnvironmentVariable}）。请点击“翻译设置”填写并保存。");
        }

        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
    }

    public static string GetLanguageName(string code) => code.Trim().ToLowerInvariant() switch
    {
        "zh" => "Simplified Chinese",
        "en" => "professional English",
        "ru" => "professional Russian",
        _ => code
    };
}

internal static class SharedHttpClient
{
    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // 复用静态 HttpClient，开启 GZip/Deflate 响应压缩；
    // 在 .NET Framework 4.8 下突破默认的 2 连接并发上限并关闭 Expect100Continue/Nagle 延迟，大幅提速。
    public static readonly HttpClient Instance = CreateOptimizedClient();

    private static HttpClient CreateOptimizedClient()
    {
#if LEGACY_AUTOCAD
        try
        {
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }
        catch
        {
            // Ignore environment-restricted ServicePointManager adjustments.
        }
#endif
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public static async Task<HttpResponseMessage> SendWithTimeoutAsync(
        Func<HttpRequestMessage> requestFactory,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var clampedSeconds = Math.Max(5, Math.Min(600, timeoutSeconds));
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedSeconds));

        using var request = requestFactory();
        try
        {
            return await Instance.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"请求超时（超过 {clampedSeconds} 秒未返回响应）。");
        }
    }
}

public sealed class RestTranslationProvider : ITranslationProvider
{
    public async Task<IReadOnlyList<TranslationResultItem>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var apiKey = ProviderValidation.ValidateAndGetApiKey(settings);
        var disciplineLabel = EngineeringDisciplines.GetPromptLabel(settings.Translation.Discipline);
        var drawingStandard = DrawingStandards.Normalize(settings.Translation.DrawingStandard);
        var standardInstruction = DrawingStandardProfiles.BuildStandardInstruction(
            drawingStandard,
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            settings.Translation.UsUppercaseStyle);
        var mergedGlossary = MergeGlossaryHints(items);

        var payload = new
        {
            requestId = Guid.NewGuid().ToString("N"),
            sourceLanguage = settings.Provider.SourceLanguage,
            targetLanguage = settings.Provider.TargetLanguage,
            discipline = settings.Translation.Discipline,
            drawingStandard,
            paragraphContext = items.FirstOrDefault()?.ParagraphContext,
            glossary = mergedGlossary.Count > 0 ? mergedGlossary : null,
            texts = items.Select(x => new
            {
                id = x.Id,
                text = x.Text,
                layer = x.Layer,
                entityType = x.EntityType
            }).ToArray(),
            context = $"AutoCAD engineering drawing ({disciplineLabel}). Translate from {ProviderValidation.GetLanguageName(settings.Provider.SourceLanguage)} to {ProviderValidation.GetLanguageName(settings.Provider.TargetLanguage)}. {standardInstruction} Preserve every [[CAD_FMT_xxxx]], [[T<number>]], and [[G<number>]] token verbatim."
        };
        var serializedPayload = JsonSerializer.Serialize(payload, SharedHttpClient.CompactJsonOptions);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await SharedHttpClient.SendWithTimeoutAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, settings.Provider.Endpoint.Trim())
                    {
                        Content = new StringContent(serializedPayload, Encoding.UTF8, "application/json")
                    };
                    if (!string.IsNullOrWhiteSpace(apiKey))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    }
                    return req;
                }, settings.Provider.TimeoutSeconds, cancellationToken).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return await ParseResponseAsync(response, cancellationToken).ConfigureAwait(false);
                }

                var body = await RuntimeCompatibility.ReadAsStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
                if (!IsRetryable(response.StatusCode) || attempt >= settings.Translation.MaxRetries)
                {
                    throw RuntimeCompatibility.CreateHttpRequestException(
                        $"翻译服务返回 {(int)response.StatusCode}：{Truncate(body, 280)}", null, response.StatusCode);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt >= settings.Translation.MaxRetries || !IsRetryable(ex))
            {
                throw;
            }

            var delay = Math.Min(8000, settings.Translation.RetryBaseDelayMs * (1 << Math.Min(attempt, 10)));
            await Task.Delay(delay + RuntimeCompatibility.NextRandom(0, 250), cancellationToken).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, string> MergeGlossaryHints(IReadOnlyList<TranslationRequestItem> items)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.GlossaryHints is null) continue;
            foreach (var pair in item.GlossaryHints)
            {
                if (!merged.ContainsKey(pair.Key))
                {
                    merged[pair.Key] = pair.Value;
                }
            }
        }
        return merged;
    }

    private static async Task<IReadOnlyList<TranslationResultItem>> ParseResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var stream = await RuntimeCompatibility.ReadAsStreamAsync(response.Content, cancellationToken).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var results = new List<TranslationResultItem>();
        if (!json.RootElement.TryGetProperty("results", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("翻译服务响应缺少 results 数组。");
        }

        foreach (var item in array.EnumerateArray())
        {
            var id = OpenAiCompatibleTranslationProvider.ReadJsonStringOrNumber(item, "id") ?? string.Empty;
            var status = OpenAiCompatibleTranslationProvider.ReadJsonStringOrNumber(item, "status") ?? "success";
            var text = OpenAiCompatibleTranslationProvider.ReadJsonStringOrNumber(item, "translatedText");
            var errorMessage = OpenAiCompatibleTranslationProvider.ReadJsonStringOrNumber(item, "errorMessage");
            results.Add(new TranslationResultItem(
                id,
                text,
                string.Equals(status, "success", StringComparison.OrdinalIgnoreCase),
                null,
                errorMessage));
        }

        return results;
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout ||
        statusCode == (HttpStatusCode)429 ||
        (int)statusCode >= 500;

    private static bool IsRetryable(Exception exception) =>
        exception is TimeoutException ||
        (exception is HttpRequestException http &&
         (!RuntimeCompatibility.GetStatusCode(http).HasValue ||
          IsRetryable(RuntimeCompatibility.GetStatusCode(http)!.Value)));

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";

    public static async Task<ConnectionTestResult> TestConnectionAsync(
        AppSettings settings,
        string? overrideApiKey,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var testSettings = new AppSettings
            {
                Provider = new ProviderSettings
                {
                    Type = settings.Provider.Type,
                    Endpoint = settings.Provider.Endpoint,
                    Model = settings.Provider.Model,
                    ApiKeyEnvironmentVariable = settings.Provider.ApiKeyEnvironmentVariable,
                    SourceLanguage = settings.Provider.SourceLanguage,
                    TargetLanguage = settings.Provider.TargetLanguage,
                    TimeoutSeconds = Math.Min(30, settings.Provider.TimeoutSeconds),
                    Temperature = settings.Provider.Temperature
                },
                Translation = new TranslationSettings
                {
                    MaxRetries = 0,
                    Discipline = settings.Translation.Discipline,
                    DrawingStandard = settings.Translation.DrawingStandard,
                    UsUppercaseStyle = settings.Translation.UsUppercaseStyle
                },
                GlossaryPath = settings.GlossaryPath,
                Privacy = new PrivacySettings { AllowOnlineTranslation = true }
            };

            ProviderValidation.ValidateAndGetApiKey(testSettings, overrideApiKey, requireOnlineConsent: false);
            var sampleText = string.Equals(testSettings.Provider.SourceLanguage, "en", StringComparison.OrdinalIgnoreCase)
                ? "Architectural Floor Plan"
                : string.Equals(testSettings.Provider.SourceLanguage, "ru", StringComparison.OrdinalIgnoreCase)
                    ? "Архитектурный план"
                    : "建筑平面图";

            var request = new[] { new TranslationRequestItem("probe-1", sampleText, null, "A-TEXT", "DBText") };
            IReadOnlyList<TranslationResultItem> results;
            if (ProviderTypes.IsLocalOffline(testSettings.Provider.Type))
            {
                var offline = new LocalOfflineTranslationProvider();
                results = await offline.TranslateAsync(request, testSettings, cancellationToken).ConfigureAwait(false);
                sw.Stop();
                var offlineSample = results.FirstOrDefault()?.TranslatedText;
                if (string.IsNullOrWhiteSpace(offlineSample))
                {
                    return new ConnectionTestResult(false, "纯本地离线引擎未返回样例译文，请检查内置词库是否完整。", sw.ElapsedMilliseconds);
                }

                var glossaryCount = new GlossaryService().LoadDocument(testSettings.ResolveGlossaryPath()).Terms.Count(t => t.Enabled);
                var enDictCount = NonAiEnglishDictionary.Instance.EntryCount;
                var tmCount = TranslationMemoryService.Default.LoadAllSnapshot().Count;
                return new ConnectionTestResult(
                    true,
                    $"非AI翻译 [灰度] 就绪（{sw.ElapsedMilliseconds} ms，无需 API，支持中英互译，不支持长句；专业词库 {glossaryCount:N0} 条 + 独立英文词库 {enDictCount:N0} 条 + 记忆库 {tmCount:N0} 条），样例：{sampleText} → {offlineSample}",
                    sw.ElapsedMilliseconds,
                    offlineSample);
            }
            if (string.Equals(testSettings.Provider.Type, "openai-compatible", StringComparison.OrdinalIgnoreCase))
            {
                var openAi = new OpenAiCompatibleTranslationProvider();
                results = await openAi.TranslateWithApiKeyAsync(request, testSettings, overrideApiKey, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var rest = new RestTranslationProvider();
                if (!string.IsNullOrWhiteSpace(overrideApiKey))
                {
                    results = await rest.TranslateWithOverrideAsync(request, testSettings, overrideApiKey, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    results = await rest.TranslateAsync(request, testSettings, cancellationToken).ConfigureAwait(false);
                }
            }

            sw.Stop();
            var sample = results.FirstOrDefault()?.TranslatedText;
            if (string.IsNullOrWhiteSpace(sample))
            {
                return new ConnectionTestResult(false, "服务响应成功，但未返回有效译文。", sw.ElapsedMilliseconds);
            }

            return new ConnectionTestResult(true, $"连接成功（{sw.ElapsedMilliseconds} ms），样例：{sampleText} → {sample}", sw.ElapsedMilliseconds, sample);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ConnectionTestResult(false, $"连接失败（{sw.ElapsedMilliseconds} ms）：{ex.Message}", sw.ElapsedMilliseconds);
        }
    }

    internal async Task<IReadOnlyList<TranslationResultItem>> TranslateWithOverrideAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        string? overrideApiKey,
        CancellationToken cancellationToken)
    {
        var apiKey = ProviderValidation.ValidateAndGetApiKey(settings, overrideApiKey, requireOnlineConsent: false);
        var payload = new
        {
            requestId = Guid.NewGuid().ToString("N"),
            sourceLanguage = settings.Provider.SourceLanguage,
            targetLanguage = settings.Provider.TargetLanguage,
            texts = items.Select(x => new { id = x.Id, text = x.Text }).ToArray(),
            context = "Connection probe for AutoCAD engineering translation."
        };
        using var response = await SharedHttpClient.SendWithTimeoutAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, settings.Provider.Endpoint.Trim())
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, SharedHttpClient.CompactJsonOptions), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }
            return req;
        }, settings.Provider.TimeoutSeconds, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await RuntimeCompatibility.ReadAsStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
            throw RuntimeCompatibility.CreateHttpRequestException($"翻译服务返回 {(int)response.StatusCode}：{Truncate(body, 240)}", null, response.StatusCode);
        }

        return await ParseResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }
}

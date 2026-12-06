using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CadTranslate;

public sealed class OpenAiCompatibleTranslationProvider : ITranslationProvider
{
    public Task<IReadOnlyList<TranslationResultItem>> TranslateAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        CancellationToken cancellationToken) =>
        TranslateWithApiKeyAsync(items, settings, null, cancellationToken);

    internal async Task<IReadOnlyList<TranslationResultItem>> TranslateWithApiKeyAsync(
        IReadOnlyList<TranslationRequestItem> items,
        AppSettings settings,
        string? overrideApiKey,
        CancellationToken cancellationToken)
    {
        var apiKey = ProviderValidation.ValidateAndGetApiKey(
            settings,
            overrideApiKey,
            requireOnlineConsent: overrideApiKey is null);
        var endpoint = NormalizeChatCompletionsEndpoint(settings.Provider.Endpoint);
        var systemPrompt = BuildSystemPrompt(
            settings.Provider.SourceLanguage,
            settings.Provider.TargetLanguage,
            settings.Translation.Discipline,
            settings.Translation.DrawingStandard,
            settings.Translation.UsUppercaseStyle);
        var glossaryHints = MergeGlossaryHints(items);

        var userPayload = new Dictionary<string, object?>
        {
            ["sourceLanguage"] = settings.Provider.SourceLanguage,
            ["targetLanguage"] = settings.Provider.TargetLanguage,
            ["discipline"] = settings.Translation.Discipline,
            ["drawingStandard"] = DrawingStandards.Normalize(settings.Translation.DrawingStandard),
            ["texts"] = items.Select(x => new
            {
                id = x.Id,
                text = x.Text,
                layer = string.IsNullOrWhiteSpace(x.Layer) ? null : x.Layer,
                entityType = string.IsNullOrWhiteSpace(x.EntityType) ? null : x.EntityType
            }).ToArray()
        };

        var context = items.FirstOrDefault()?.ParagraphContext;
        if (!string.IsNullOrWhiteSpace(context))
        {
            userPayload["paragraphContext"] = context;
        }

        if (glossaryHints.Count > 0)
        {
            userPayload["glossary"] = glossaryHints;
        }

        var serializedUserPayload = JsonSerializer.Serialize(userPayload, SharedHttpClient.CompactJsonOptions);
        var useJsonResponseFormat = true;
        var includeTemperature = true;
        // 默认不人为限制 max_tokens，彻底避免思考/推理模型（如 deepseek-flash/deepseek-reasoner/qwen3/o3/gpt-5）
        // 在输出正文前耗尽小额 token 配额而返回 message.content 为空（finish_reason=length）。
        int? explicitMaxTokens = null;
        Exception? lastError = null;

        // attempt 只统计“真正的失败重试”（网络错误、5xx、429、截断等）；
        // 参数降级（json_object / temperature / max_tokens）属于协商而非失败，不占用重试名额，
        // 因此即使 MaxRetries = 0（测试连接）也能完成降级后的那次请求。
        var attempt = 0;
        var parameterFallbacks = 0;
        var timeoutCount = 0;
        const int maxParameterFallbacks = 4;
        const int maxTimeoutRetries = 1;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var retryable = false;
            try
            {
                var payload = BuildRequestPayload(
                    settings.Provider.Model,
                    includeTemperature ? settings.Provider.Temperature : null,
                    explicitMaxTokens,
                    useJsonResponseFormat,
                    systemPrompt,
                    serializedUserPayload);
                var serializedBody = JsonSerializer.Serialize(payload, SharedHttpClient.CompactJsonOptions);

                using var response = await SharedHttpClient.SendWithTimeoutAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new StringContent(serializedBody, Encoding.UTF8, "application/json")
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
                    var isBadRequest = response.StatusCode == HttpStatusCode.BadRequest;

                    if (isBadRequest && parameterFallbacks < maxParameterFallbacks)
                    {
                        // 兼容不支持 response_format: json_object 的网关或推理模型
                        if (useJsonResponseFormat &&
                            (RuntimeCompatibility.Contains(body, "response_format", StringComparison.OrdinalIgnoreCase) ||
                             RuntimeCompatibility.Contains(body, "json_object", StringComparison.OrdinalIgnoreCase)))
                        {
                            useJsonResponseFormat = false;
                            parameterFallbacks++;
                            continue;
                        }

                        // 兼容拒绝 temperature 参数的推理模型（如部分 o1/o3/gpt-5/reasoner 网关）
                        if (includeTemperature &&
                            RuntimeCompatibility.Contains(body, "temperature", StringComparison.OrdinalIgnoreCase))
                        {
                            includeTemperature = false;
                            parameterFallbacks++;
                            continue;
                        }

                        // 兼容极少数强制要求传 max_tokens 的中转网关
                        if (!explicitMaxTokens.HasValue &&
                            RuntimeCompatibility.Contains(body, "max_tokens", StringComparison.OrdinalIgnoreCase))
                        {
                            explicitMaxTokens = 8192;
                            parameterFallbacks++;
                            continue;
                        }
                    }

                    var message = $"大模型 API 返回 {(int)response.StatusCode}：{Truncate(body, 280)}";
                    lastError = RuntimeCompatibility.CreateHttpRequestException(message, null, response.StatusCode);
                    if (!IsRetryable(response.StatusCode))
                    {
                        throw lastError;
                    }
                    retryable = true;
                    if (response.StatusCode == (HttpStatusCode)429 && response.Headers.RetryAfter is { } retryAfter)
                    {
                        var serverWaitMs = retryAfter.Delta.HasValue
                            ? (int)Math.Max(500, Math.Min(30000, retryAfter.Delta.Value.TotalMilliseconds))
                            : retryAfter.Date.HasValue
                                ? (int)Math.Max(500, Math.Min(30000, (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalMilliseconds))
                                : 0;
                        if (serverWaitMs > 0)
                        {
                            attempt++;
                            if (attempt > settings.Translation.MaxRetries)
                            {
                                throw lastError;
                            }
                            await Task.Delay(serverWaitMs, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                    }
                }
                else
                {
                    var parsed = await ParseResponseAsync(response, cancellationToken).ConfigureAwait(false);
                    if (parsed.Count == 0)
                    {
                        throw new InvalidOperationException("大模型 API 返回空结果。");
                    }

                    return parsed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OutputLengthExceededException lengthEx)
            {
                // 未设 max_tokens 仍触及输出上限：不原地重复失败，立即交给协调器拆小分片
                lastError = lengthEx;
                if (!explicitMaxTokens.HasValue || explicitMaxTokens.Value >= 32768)
                {
                    throw;
                }
                explicitMaxTokens = Math.Min(32768, explicitMaxTokens.Value * 2);
                retryable = true;
            }
            catch (TimeoutException timeoutEx)
            {
                // 思考模型超时：同样大小的请求最多再试 1 次，之后交给协调器折半，避免同尺寸反复等待数分钟
                lastError = timeoutEx;
                timeoutCount++;
                if (timeoutCount > maxTimeoutRetries)
                {
                    throw;
                }
                retryable = true;
            }
            catch (HttpRequestException httpEx) when (RuntimeCompatibility.GetStatusCode(httpEx) is { } code && !IsRetryable(code))
            {
                throw;
            }
            catch (Exception exception) when (IsRetryable(exception))
            {
                lastError = exception;
                retryable = true;
            }

            if (!retryable || attempt >= settings.Translation.MaxRetries)
            {
                throw lastError ?? new InvalidOperationException("翻译服务未返回可用结果。");
            }

            var delay = Math.Min(8000, settings.Translation.RetryBaseDelayMs * (1 << Math.Min(attempt, 10)));
            attempt++;
            await Task.Delay(delay + RuntimeCompatibility.NextRandom(0, 250), cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task<ModelFetchResult> FetchModelsAsync(
        string configuredEndpoint,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(configuredEndpoint) ||
            !Uri.TryCreate(configuredEndpoint.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new ModelFetchResult(false, Array.Empty<string>(), "请先填写有效的 http:// 或 https:// API 地址。", 0);
        }

        var trimmedKey = apiKey?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedKey) && !uri.IsLoopback)
        {
            return new ModelFetchResult(false, Array.Empty<string>(), "请先填写 API Key 后再自动获取模型列表（本机地址可留空）。", 0);
        }

        var candidates = BuildModelsEndpoints(configuredEndpoint);
        string? lastError = null;

        foreach (var candidateUrl in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await SharedHttpClient.SendWithTimeoutAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    if (!string.IsNullOrWhiteSpace(trimmedKey))
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", trimmedKey);
                    }
                    return req;
                }, timeoutSeconds: 15, cancellationToken).ConfigureAwait(false);

                var body = await RuntimeCompatibility.ReadAsStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)response.StatusCode}：{Truncate(body, 160)}";
                    continue;
                }

                var models = ParseModelListJson(body);
                sw.Stop();
                if (models.Count > 0)
                {
                    return new ModelFetchResult(true, models, $"已自动获取 {models.Count} 个模型（{sw.ElapsedMilliseconds} ms），可下拉选择或手动输入。", sw.ElapsedMilliseconds);
                }

                lastError = "接口返回成功，但模型列表为空。";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        sw.Stop();
        return new ModelFetchResult(
            false,
            Array.Empty<string>(),
            $"未能自动获取模型列表（{lastError ?? "未知错误"}），仍可手动输入模型名称。",
            sw.ElapsedMilliseconds);
    }

    public static IReadOnlyList<string> BuildModelsEndpoints(string configuredEndpoint)
    {
        var raw = configuredEndpoint.Trim();
        var list = new List<string>();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return list;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        string modelsPath;
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            modelsPath = path.Substring(0, path.Length - "/chat/completions".Length) + "/models";
        }
        else if (path.EndsWith("/completions", StringComparison.OrdinalIgnoreCase))
        {
            modelsPath = path.Substring(0, path.Length - "/completions".Length) + "/models";
        }
        else if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
        {
            modelsPath = path;
        }
        else
        {
            modelsPath = path + "/models";
        }

        list.Add(BuildUriWithPath(uri, modelsPath, keepQuery: true));

        if (!RuntimeCompatibility.Contains(modelsPath, "/v1/", StringComparison.OrdinalIgnoreCase) &&
            !modelsPath.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
        {
            var v1Path = path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                ? path.Substring(0, path.Length - "/chat/completions".Length) + "/v1/models"
                : "/v1/models";
            var alt = BuildUriWithPath(uri, v1Path, keepQuery: true);
            if (!list.Contains(alt, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(alt);
            }
        }

        if (uri.IsLoopback || uri.Port == 11434)
        {
            var ollamaUrl = BuildUriWithPath(uri, "/api/tags", keepQuery: false);
            if (!list.Contains(ollamaUrl, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(ollamaUrl);
            }
        }

        return list;
    }

    public static IReadOnlyList<string> ParseModelListJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                CollectModelsFromArray(data, models);
            }

            if (root.TryGetProperty("models", out var ollamaModels) && ollamaModels.ValueKind == JsonValueKind.Array)
            {
                CollectModelsFromArray(ollamaModels, models);
            }
        }
        else if (root.ValueKind == JsonValueKind.Array)
        {
            CollectModelsFromArray(root, models);
        }

        return models
            .OrderBy(GetModelSortRank)
            .ThenBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void CollectModelsFromArray(JsonElement array, HashSet<string> target)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var id = (item.GetString() ?? string.Empty).Trim();
                if (!string.IsNullOrWhiteSpace(id)) target.Add(id);
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                string? id = null;
                if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    id = idProp.GetString();
                }
                else if (item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                {
                    id = nameProp.GetString();
                }
                else if (item.TryGetProperty("model", out var modelProp) && modelProp.ValueKind == JsonValueKind.String)
                {
                    id = modelProp.GetString();
                }

                if (!string.IsNullOrWhiteSpace(id))
                {
                    target.Add(id!.Trim());
                }
            }
        }
    }

    private static int GetModelSortRank(string id)
    {
        var lower = id.ToLowerInvariant();
        if (lower.Contains("embed") || lower.Contains("rerank") || lower.Contains("whisper") ||
            lower.Contains("tts") || lower.Contains("dall-e") || lower.Contains("moderation") ||
            lower.Contains("audio") || lower.Contains("realtime") || lower.Contains("flux") ||
            lower.Contains("stable-diffusion") || lower.Contains("bge-"))
        {
            return 2;
        }
        if (lower.Contains("chat") || lower.Contains("gpt-4") || lower.Contains("qwen") ||
            lower.Contains("deepseek") || lower.Contains("claude") || lower.Contains("gemini") ||
            lower.Contains("glm") || lower.Contains("llama") || lower.Contains("mistral"))
        {
            return 0;
        }
        return 1;
    }

    private static string BuildUriWithPath(Uri uri, string newPath, bool keepQuery)
    {
        var builder = new UriBuilder(uri)
        {
            Path = newPath
        };
        if (!keepQuery)
        {
            builder.Query = string.Empty;
        }
        if ((builder.Scheme == Uri.UriSchemeHttps && builder.Port == 443) ||
            (builder.Scheme == Uri.UriSchemeHttp && builder.Port == 80))
        {
            builder.Port = -1;
        }
        return builder.Uri.AbsoluteUri;
    }

    public static string BuildSystemPrompt(
        string sourceLanguage,
        string targetLanguage,
        string? discipline,
        string? drawingStandard = null,
        bool usUppercaseStyle = true)
    {
        var sourceName = ProviderValidation.GetLanguageName(sourceLanguage);
        var targetName = ProviderValidation.GetLanguageName(targetLanguage);
        var disciplineLabel = EngineeringDisciplines.GetPromptLabel(discipline);
        var standardInstruction = DrawingStandardProfiles.BuildStandardInstruction(
            drawingStandard,
            sourceLanguage,
            targetLanguage,
            usUppercaseStyle);

        return
            $"You are a senior AEC (Architecture, Engineering, and Construction) technical translator specializing in {disciplineLabel}. " +
            $"Translate AutoCAD engineering drawing text from {sourceName} into concise, accurate, idiomatic {targetName} suitable for construction blueprints and engineering specifications. " +
            standardInstruction + " " +
            "BLUEPRINT CONCISENESS & COHERENCE: CAD drawing space is tight. Prefer compact, standard blueprint phrasing and recognized engineering abbreviations for short tags/titles, while keeping design notes as natural complete sentences. " +
            "Each item in `texts` is a CAD entity or a logical paragraph of a design note (DesignNoteParagraph). When multiple paragraphs appear in the same batch, keep terminology, numbering, and tone 100% consistent across them. " +
            "Use `paragraphContext`, `layer` (AutoCAD layer name indicating discipline/system), `drawingStandard`, and `entityType` to disambiguate meaning; do NOT translate `paragraphContext` itself. " +
            "If `glossary` is provided, strictly prefer those domain-approved translations for matching terms while keeping natural grammar, singular/plural agreement, and concise drawing style. " +
            "CRITICAL TOKEN RULES: " +
            "1. Every token matching [[CAD_FMT_0000]] (AutoCAD formatting codes, font/height overrides, \\P line breaks, <> dimension measurements, %% symbols) is an OPAQUE LITERAL: preserve every single token verbatim in the proper position; NEVER delete, translate, renumber, split, or alter brackets. " +
            "2. Every token matching [[T<number>]] or [[G<number>]] is an OPAQUE GLOSSARY LITERAL: copy verbatim without translating, deleting, spacing, or reordering. " +
            "3. Preserve all numbers, dimensions, units, elevations, grid axes, rebar/pipe codes, material grades, standard codes, and abbreviations accurately. Never invent design specifications or add explanations. " +
            "Return one result entry for every item in `texts` with the exact original `id`. " +
            "Output valid JSON ONLY using this exact schema: " +
            "{\"results\":[{\"id\":\"entity-handle\",\"translatedText\":\"translated text\",\"status\":\"success\"}]}. " +
            "Do not output markdown fences or any commentary outside the JSON object.";
    }

    public static string NormalizeChatCompletionsEndpoint(string configuredEndpoint)
    {
        var raw = configuredEndpoint.Trim();
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            var trimmed = raw.TrimEnd('/');
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return trimmed;
            return trimmed + "/chat/completions";
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        return BuildUriWithPath(uri, path + "/chat/completions", keepQuery: true);
    }

    internal static Dictionary<string, object> BuildRequestPayload(
        string model,
        double? temperature,
        int? maxTokens,
        bool useJsonResponseFormat,
        string systemPrompt,
        string serializedUserPayload)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = model,
            ["stream"] = false,
            ["messages"] = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = "Translate the following CAD drawing items and return valid json only.\n" + serializedUserPayload }
            }
        };

        if (temperature.HasValue)
        {
            payload["temperature"] = temperature.Value;
        }

        if (maxTokens.HasValue)
        {
            payload["max_tokens"] = maxTokens.Value;
        }

        if (useJsonResponseFormat)
        {
            payload["response_format"] = new { type = "json_object" };
        }

        return payload;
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

    internal static IReadOnlyList<TranslationResultItem> ParseResponseText(string rawEnvelopeJson)
    {
        using var envelope = JsonDocument.Parse(rawEnvelopeJson);
        if (envelope.RootElement.TryGetProperty("error", out var errorNode))
        {
            var errMsg = errorNode.ValueKind == JsonValueKind.Object && errorNode.TryGetProperty("message", out var msg)
                ? msg.GetString()
                : errorNode.ToString();
            throw new InvalidOperationException($"大模型网关返回错误：{Truncate(errMsg ?? "未知错误", 240)}");
        }

        if (!envelope.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
        {
            throw new InvalidOperationException("大模型 API 未返回 choices。");
        }

        var firstChoice = choices[0];
        var finishReason = firstChoice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String
            ? finish.GetString()
            : "unknown";
        if (!firstChoice.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"大模型 API 返回的 choice 缺少 message 对象（finish_reason={finishReason}）。");
        }
        var content = ExtractMessageText(message);
        if (string.IsNullOrWhiteSpace(content))
        {
            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
            {
                var hasReasoning = message.TryGetProperty("reasoning_content", out var rc) &&
                                   rc.ValueKind == JsonValueKind.String &&
                                   !string.IsNullOrWhiteSpace(rc.GetString());
                var detail = hasReasoning
                    ? "推理模型思考过程耗尽了输出上限（finish_reason=length），将自动拆小段落重试。"
                    : "大模型 API 返回的 message.content 为空（finish_reason=length）。";
                throw new OutputLengthExceededException(detail);
            }

            throw new InvalidOperationException($"大模型 API 返回的 message.content 为空（finish_reason={finishReason}）。");
        }

        try
        {
            using var resultDocument = JsonDocument.Parse(ExtractJsonObject(content!));
            if (!resultDocument.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("大模型返回内容缺少 results 数组。");
            }

            return results.EnumerateArray().Select(item => new TranslationResultItem(
                ReadJsonStringOrNumber(item, "id") ?? string.Empty,
                ReadJsonStringOrNumber(item, "translatedText"),
                !item.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String || string.Equals(status.GetString(), "success", StringComparison.OrdinalIgnoreCase),
                ReadJsonStringOrNumber(item, "errorCode"),
                ReadJsonStringOrNumber(item, "errorMessage"))).ToArray();
        }
        catch (JsonException exception)
        {
            if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase))
            {
                throw new OutputLengthExceededException("大模型输出被截断（finish_reason=length），将自动拆小段落重试。", exception);
            }
            throw new InvalidOperationException("大模型返回的 JSON 不完整或已截断。插件将自动重试更小的任务。", exception);
        }
    }

    private static string? ExtractMessageText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var contentProperty))
        {
            return null;
        }
        if (contentProperty.ValueKind == JsonValueKind.String)
        {
            return contentProperty.GetString();
        }
        if (contentProperty.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in contentProperty.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.String)
                {
                    sb.Append(part.GetString());
                }
                else if (part.ValueKind == JsonValueKind.Object &&
                         part.TryGetProperty("text", out var textNode) &&
                         textNode.ValueKind == JsonValueKind.String)
                {
                    sb.Append(textNode.GetString());
                }
            }
            return sb.ToString();
        }
        return null;
    }

    internal static string? ReadJsonStringOrNumber(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static async Task<IReadOnlyList<TranslationResultItem>> ParseResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var raw = await RuntimeCompatibility.ReadAsStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        return ParseResponseText(raw);
    }

    private static readonly Regex ThinkBlockRegex = new(@"<think>[\s\S]*?</think>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static string ExtractJsonObject(string content)
    {
        var trimmed = ThinkBlockRegex.Replace(content ?? string.Empty, string.Empty).Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewLine = trimmed.IndexOf('\n');
            var lastFence = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (firstNewLine >= 0 && lastFence > firstNewLine)
            {
                trimmed = trimmed.Substring(firstNewLine + 1, lastFence - firstNewLine - 1).Trim();
            }
        }

        // 优先定位包含 "results" 的外层平衡 JSON 对象，防止思考残留中的花括号干扰
        var resultsMarker = trimmed.LastIndexOf("\"results\"", StringComparison.Ordinal);
        if (resultsMarker > 0)
        {
            var openBefore = trimmed.LastIndexOf('{', resultsMarker);
            var endAfter = trimmed.LastIndexOf('}');
            if (openBefore >= 0 && endAfter > openBefore)
            {
                return trimmed.Substring(openBefore, endAfter - openBefore + 1);
            }
        }

        var start = trimmed.IndexOf('{');
        var end = trimmed.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            return trimmed.Substring(start, end - start + 1);
        }

        return trimmed;
    }

    private static bool IsRetryable(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout || statusCode == (HttpStatusCode)429 || (int)statusCode >= 500;

    private static bool IsRetryable(Exception exception) =>
        exception is TimeoutException or JsonException ||
        (exception is HttpRequestException http &&
         (!RuntimeCompatibility.GetStatusCode(http).HasValue ||
          IsRetryable(RuntimeCompatibility.GetStatusCode(http)!.Value))) ||
        (exception is InvalidOperationException invalid &&
         (RuntimeCompatibility.Contains(invalid.Message, "message.content 为空", StringComparison.Ordinal) ||
          RuntimeCompatibility.Contains(invalid.Message, "JSON 不完整", StringComparison.Ordinal) ||
          RuntimeCompatibility.Contains(invalid.Message, "空结果", StringComparison.Ordinal)));

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
}

public sealed class OutputLengthExceededException : InvalidOperationException
{
    public OutputLengthExceededException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

public static class TranslationProviderFactory
{
    public static ITranslationProvider Create(AppSettings settings) =>
        ProviderTypes.Normalize(settings.Provider.Type) switch
        {
            ProviderTypes.LocalOffline => new LocalOfflineTranslationProvider(),
            ProviderTypes.OpenAiCompatible => new OpenAiCompatibleTranslationProvider(),
            _ => new RestTranslationProvider()
        };
}
